using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

/// <summary>Only a program explicitly headed by the multi-shot trigger owns this session.</summary>
internal sealed class MultiShotSession
{
    internal const string Trigger = "ES Multi Shot Trigger";
    internal const string Policy = "ES Shot Policy";
    internal const string Check = "ES Shot Check";
    internal const string Summary = "ES Shot Summary";
    private const int RequestWords = 3, ReplyWords = 9;
    private const int Incomplete = 0, Ok = 1, Ng = 2;
    private readonly Dictionary<int, string[]> _results = new();
    private readonly List<string> _defects = new();
    private readonly Settings _settings;
    private long _started;
    private int _part, _requestPart, _position, _checks, _shot, _whole, _error;
    private bool _ready, _captured, _responded, _canWrite;
    private int _command;
    private object _readyEpoch;
    private string _message, _lastSummary;
    internal string Message => _message;
    internal bool Pending { get; private set; }
    internal string CaptureId { get; private set; }
    internal string SummaryId { get; private set; }
    internal bool IsCaptured => _captured;
    internal record Settings(string Operation, string Device, string Host, int Port, int Unit,
        int Input, int Output, int Total, bool AllowRepeat);
    internal MultiShotSession(Settings settings) => _settings = settings;
    internal bool Matches(Settings settings) => _settings == settings;

    internal static Settings Validate(DeviceProfile device, IList<Operation> operations)
    {
        var op = operations[0];
        var p = ParamBag.FromYaml(op.ParametersRaw as YamlNode);
        if (p.Bindings.Count != 0 || p.Globals.Count != 0)
            throw new ArgumentException("多拍触发的设备、地址和拍数必须固定");
        int output = p.Int("Reply Address", -1), total = p.Int("Shots", 0);
        if (total is < 1 or > 65535 || device.Register < 0 || device.Register > 65536 - RequestWords ||
            output < 0 || output + (long)ReplyWords > 65536)
            throw new ArgumentException("请设置有效的多拍总数、请求区（3 字）和应答区（9 字）");
        if (device.Register < output + ReplyWords && output < device.Register + RequestWords ||
            device.MonitorsHeartbeat && (InBlock(device.HeartbeatRegister, device.Register, RequestWords)
                || InBlock(device.HeartbeatRegister, output, ReplyWords)))
            throw new ArgumentException("多拍请求、应答及心跳地址不能重叠");
        return new(op.Uuid, device.Id, device.Host, device.Port, device.UnitId, device.Register, output, total, p.Bool("Allow Repeat"));
    }

    private static bool InBlock(int value, int start, int size) => value >= start && value < start + size;
    internal bool Overlaps(int address, int count) =>
        address < _settings.Input + RequestWords && _settings.Input < address + count ||
        address < _settings.Output + ReplyWords && _settings.Output < address + count;

    internal void Prepare(IList<Operation> operations)
    {
        ValidateFlow(operations);
        CaptureId = operations.Where(o => o.Enabled).Skip(1).First().Uuid;
        SummaryId = operations.Last(o => o.Enabled).Uuid;
        _canWrite = false;
        Pending = false;
    }

    internal static void ValidateFlow(IList<Operation> operations)
    {
        var enabled = operations.Where(o => o.Enabled).ToArray();
        if (enabled.Length < 3 || enabled[1].Driver is not ("ES Device Acquire" or "Capture" or SerialLightOp.DriverName) ||
            enabled[1].Driver == SerialLightOp.DriverName &&
                ParamBag.FromYaml(enabled[1].ParametersRaw as YamlNode).Str("Light Mode") != SerialLightOp.Linked ||
            enabled.Count(o => o.Driver is "ES Device Acquire" or "Capture" or SerialLightOp.DriverName) != 1 ||
            enabled.Count(InspectionCycle.IsTrigger) != 1 || enabled.Count(o => o.Driver == Summary) != 1 ||
            enabled[^1].Driver != Summary)
            throw new ArgumentException("多拍流程须以多拍触发、一次采集（或联动取图）开始，最后放一个单拍记录与整件汇总");
        if (!enabled.Any(o => o.Driver is Policy or Check))
            throw new ArgumentException("至少需要一个多拍点位策略或判定记录");
        for (int i = 0; i < operations.Count; i++)
        {
            var op = operations[i];
            if (!op.Enabled || op.Driver is not (Policy or Check)) continue;
            var p = ParamBag.FromYaml(op.ParametersRaw as YamlNode);
            if (op.Driver == Check)
            {
                if (!p.Bindings.TryGetValue("Pass", out var binding) ||
                    !operations.Take(i).Any(o => o.Enabled && o.Uuid == binding.Uuid))
                    throw new ArgumentException("多拍判定记录须绑定本拍上游工具的布尔结果");
                continue;
            }
            if (i + 1 >= operations.Count || !operations[i + 1].Enabled ||
                operations[i + 1].Driver is not ("Basic Circle Find" or "Basic Blob Detect" or "Basic Shape Match"))
                throw new ArgumentException("多拍点位策略后须紧跟已启用的查找圆、Blob 分析或形状匹配");
            if (p.Bindings.Count != 0 || p.Globals.Count != 0 ||
                p.Str("On Miss") is not ("记NG并继续" or "记NG并跳转" or "停止并报警" or "重试后记NG"))
                throw new ArgumentException("请选择固定的多拍点位处理策略");
            if (p.Str("On Miss") == "重试后记NG" && p.Int("Retries", 1) is < 1 or > 5)
                throw new ArgumentException("同图复检次数须为 1–5");
            if (p.Str("On Miss") == "记NG并跳转" && !FlowLabels.Positions(operations).Any(x =>
                    x.Index > i + 1 && !FlowLabels.IsBound(x.Mark) && FlowLabels.Name(x.Mark) == p.TextValue("Target")))
                throw new ArgumentException("多拍跳转目标必须是检测点之后的固定标记");
        }
    }

    // Request: command, workpiece ID, view. Zero must actually be observed between requests.
    internal bool Poll(OpContext ctx, InspectionCycle cycle, DeviceProfile device)
    {
        device.CheckInspectionConnection();
        var read = device.Copy();
        read.RegisterCount = RequestWords;
        var words = DeviceService.ReadRegistersAsync(read, ctx.CancellationToken, ctx.DeviceRuntime).GetAwaiter().GetResult();
        if (!cycle.SampleHeartbeat(ctx))
        {
            _ready = false;
            _message = "等待首次心跳变化";
            return false;
        }
        if (_ready && device.MonitorsHeartbeat &&
            !ReferenceEquals(_readyEpoch, ctx.DeviceRuntime.GetHeartbeatEpoch(device)))
        {
            _ready = _responded = false;
        }
        _canWrite = true;
        if (words[0] == 0)
        {
            if (!_ready)
            {
                _captured = false;
                Send(ctx, cycle, device, ready: true);
                _ready = true;
                _readyEpoch = device.MonitorsHeartbeat ? ctx.DeviceRuntime.GetHeartbeatEpoch(device) : null;
            }
            _responded = false;
            _message = _error != 0 ? $"已回零 · 上次异常码 {_error} · 等待 PLC 重新请求"
                : _lastSummary == null ? $"多拍已就绪 · {_results.Count}/{_settings.Total}" : _lastSummary + " · 已就绪";
            return false;
        }
        if (!_ready)
        {
            if (!_responded || _command != words[0] || _requestPart != words[1] || _position != words[2])
            {
                _command = words[0];
                _requestPart = words[1];
                _position = words[2];
                _captured = false;
                _shot = 0;
                _error = 1;
                Send(ctx, cycle, device);
                _responded = true;
            }
            _message = _error == 1 ? "请求未回零或提前改变拍位，请回零并等待就绪后重新请求"
                : (_lastSummary ?? "多拍") + " · 等待 PLC 请求回零";
            return false;
        }

        _ready = false;
        _responded = true;
        _command = words[0];
        _requestPart = words[1];
        _position = words[2];
        _shot = _checks = 0;
        _captured = false;
        _lastSummary = null;
        _defects.Clear();
        _error = 2;
        if (words[0] == 2 && _part != 0 && _requestPart == _part && _position == 0)
        {
            _results.Clear();
            _part = _whole = _error = 0;
            _message = "已按工件号清除多拍记录，等待回零";
            Send(ctx, cycle, device);
            return false;
        }
        if (words[0] != 1 || _requestPart == 0 || _position < 1 || _position > _settings.Total)
            throw new InvalidOperationException("多拍指令、工件号或拍位无效");
        if (_requestPart != _part)
        {
            if (_part != 0 && _whole == Incomplete)
                throw new InvalidOperationException($"工件 {_part} 未完成，禁止覆盖。待拍 {Missing()}");
            _results.Clear();
            _part = _requestPart;
            _whole = Incomplete;
            _started = Stopwatch.GetTimestamp();
        }
        if (_results.ContainsKey(_position) && !_settings.AllowRepeat)
            throw new InvalidOperationException($"工件 {_part} 第 {_position} 拍重复");
        // A replacement invalidates the old result before the new exposure.
        _results.Remove(_position);
        _whole = _error = 0;
        Pending = true;
        _message = $"工件 {_part} · 第 {_position}/{_settings.Total} 拍";
        Send(ctx, cycle, device);
        return true;
    }

    internal void PublishRequest(VarPool vars)
    {
        vars.Set("Triggered", Pending);
        vars.Set("Part", Pending ? _requestPart : 0);
        vars.Set("Position", Pending ? _position : 0);
        vars.Set("Shots", _settings.Total);
        vars.Set("Ready", _ready);
        vars.Set("Response", Message);
    }

    internal void Captured(OpContext ctx, InspectionCycle cycle, DeviceProfile device)
    {
        if (!Pending || _captured || ctx.OperationUuid != CaptureId)
            throw new InvalidOperationException("多拍采集与请求不匹配");
        _captured = true;
        try { Send(ctx, cycle, device); }
        catch { _captured = false; throw; }
    }

    internal void Record(bool pass, string defect)
    {
        if (!Pending || !_captured) throw new InvalidOperationException("请先完成本拍采集");
        _checks++;
        if (!pass) _defects.Add(string.IsNullOrWhiteSpace(defect) ? "检测 NG" : defect);
    }

    private string Missing() => string.Join(",", Enumerable.Range(1, _settings.Total).Where(i => !_results.ContainsKey(i)));

    internal void Complete(OpContext ctx, InspectionCycle cycle, DeviceProfile device)
    {
        if (!Pending || !_captured || ctx.OperationUuid != SummaryId || _checks == 0)
            throw new InvalidOperationException("本拍缺少采集或有效点位判定，禁止汇总");
        _shot = _defects.Count == 0 ? Ok : Ng;
        _results[_position] = _defects.ToArray();
        var failed = _results.Where(pair => pair.Value.Length > 0).OrderBy(pair => pair.Key).ToArray();
        _whole = _results.Count != _settings.Total ? Incomplete : failed.Length == 0 ? Ok : Ng;
        try { Send(ctx, cycle, device); }
        catch
        {
            _results.Remove(_position);
            _whole = _shot = 0;
            throw;
        }
        Pending = false;
        string state = _whole == Incomplete ? "未完成" : _whole == Ok ? "OK" : "NG";
        _message = $"工件 {_part} · 第 {_position} 拍 {(_shot == Ok ? "OK" : "NG")} · {_results.Count}/{_settings.Total} · 整件{state}";
        _lastSummary = _message;
        ctx.OperationSummary = _message;
        var v = ctx.Vars;
        v.Set("Part", _part);
        v.Set("Position", _position);
        v.Set("Result", _shot == Ok);
        v.Set("Count", _results.Count);
        v.Set("Completed", _whole != Incomplete);
        v.Set("Part Result", state);
        v.Set("Missing", Missing());
        v.Set("NG Positions", string.Join(",", failed.Select(pair => pair.Key)));
        v.Set("Defects", string.Join("；", failed.SelectMany(pair => pair.Value.Select(d => $"第{pair.Key}拍 {d}"))));
        v.Set("Elapsed Ms", Stopwatch.GetElapsedTime(_started).TotalMilliseconds);
    }

    internal void Fault(OpContext ctx, InspectionCycle cycle, DeviceProfile device)
    {
        _ready = false;
        Pending = false;
        if (!_canWrite || ctx.CancellationToken.IsCancellationRequested) return;
        _canWrite = false;
        if (_error == 0) _error = _captured ? 4 : 3;
        try { Send(ctx, cycle, device); }
        catch (Exception ex) { ctx.Log("多拍异常应答未确认：" + ex.Message, true); }
    }

    internal void EndContinuous(OpContext ctx, InspectionCycle cycle, DeviceProfile device)
    {
        bool notify = _ready || Pending;
        if (Pending) _error = 5;
        _ready = _responded = Pending = false;
        if (!notify || !_canWrite) return;
        _captured = false;
        // A stopped loop must not leave a ready bit set. Never send a capture ACK on shutdown.
        Send(ctx, cycle, device, stopping: true);
    }

    private void Send(OpContext ctx, InspectionCycle cycle, DeviceProfile device, bool ready = false, bool stopping = false)
    {
        // Use a single FC16 transaction. Never accept a partial or mismatched acknowledgement.
        int[] words = [ready ? 1 : 0, _requestPart, _position, _captured ? 1 : 0,
            _shot, _results.Count, _settings.Total, _error == 0 ? _whole : 0, _error];
        var pdu = new byte[6 + ReplyWords * 2];
        pdu[0] = 16;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1), (ushort)_settings.Output);
        pdu[4] = ReplyWords;
        pdu[5] = ReplyWords * 2;
        for (int i = 0; i < words.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(6 + i * 2), checked((ushort)words[i]));
        void Verify() => cycle.CheckEpoch(ctx);
        Verify();
        var token = stopping ? CancellationToken.None : ctx.CancellationToken;
        var reply = ctx.DeviceRuntime.ExchangeModbusAsync(device, pdu, token, Verify).GetAwaiter().GetResult();
        Verify();
        if (!reply.AsSpan().SequenceEqual(pdu.AsSpan(0, 5))) throw new IOException("多拍寄存器写入应答不匹配");
    }
}

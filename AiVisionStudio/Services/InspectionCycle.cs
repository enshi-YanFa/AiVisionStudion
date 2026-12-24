using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

/// <summary>One zero-rearmed PLC request per inspection. Only flows beginning with
/// this action opt in. State survives ConfigurePrograms and continuous run restarts.</summary>
internal sealed class InspectionCycle
{
    internal const string ActionName = "读取检测触发（回零复位）";
    internal const int DefaultPollDelayMs = 30;
    public int PollDelayMs { get; private set; } = DefaultPollDelayMs;
    private bool _latched;
    private DeviceProfile _device;
    private object _epoch;
    private string _fault;
    private bool _configuring;
    private string _statusVariable;
    public bool Accepted { get; private set; }
    public bool Rearmed { get; private set; }
    public string Message { get; private set; }

    internal MultiShotSession Multi { get; private set; }
    public static bool IsTrigger(Operation op) => op?.Driver == MultiShotSession.Trigger || op?.Driver == "ES Device Exchange" &&
        op.ParametersRaw is YamlMappingNode p && p.Children.TryGetValue("value", out var values) &&
        values is YamlMappingNode map && map.Children.TryGetValue("Action", out var action) &&
        action is YamlScalarNode { Value: ActionName };

    private void Status(OpContext context, string message)
    {
        Message = message;
        if (!string.IsNullOrWhiteSpace(_statusVariable)) context.Globals.Set(_statusVariable, message);
    }

    public void Fault(OpContext context, string reason)
    {
        Multi?.Fault(context, this, _device);
        _latched = true;
        Accepted = false;
        _fault = (_configuring ? "启动校验未通过，请检查配置：" : "检测报警，等待触发回零：") + reason;
        Status(context, _fault);
    }

    public void Begin(OpContext context, IList<Operation> ops)
    {
        PollDelayMs = DefaultPollDelayMs;
        _configuring = true;
        Rearmed = false;
        Accepted = false;
        _epoch = null;
        var previous = Multi;
        // Keep the unfinished part on a preflight failure, without writing to a changed device.
        previous?.SuspendWrites();
        var parameters = ParamBag.FromYaml(ops[0].ParametersRaw as YamlNode);
        _statusVariable = parameters.Str("Status Variable");
        ValidateLayout(context.Devices, ops);
        if (ops[0].Driver == MultiShotSession.Trigger)
        {
            var settings = _multiSettings;
            if (previous?.ProtectedPartActive == true && !previous.Matches(settings))
                throw new InvalidOperationException("存在未完成工件，请恢复原多拍配置，完成或确认清件后再切换");
            var session = previous?.Matches(settings) == true ? previous : new MultiShotSession(settings);
            session.Prepare(ops);
            Multi = session;
            session.InitializeGuards(context);
        }
        _configuring = false;
    }

    private MultiShotSession.Settings _multiSettings;

    public void ValidateLayout(IReadOnlyList<DeviceProfile> devices, IList<Operation> ops)
    {
        DeviceProfile Find(ParamBag bag)
        {
            string key = bag.Str("Device");
            return devices.SingleOrDefault(d => d.Id == key || d.Name == key)
                ?? throw new ArgumentException("未配置检测设备：" + key);
        }
        _device = Find(ParamBag.FromYaml(ops[0].ParametersRaw as YamlNode));
        if (_device.Protocol != "Modbus TCP") throw new ArgumentException("检测触发需要 Modbus TCP 客户端");
        _device.Validate();
        if (ops[0].Driver == MultiShotSession.Trigger)
        {
            if (devices.Any(d => d.IsCaptureSignalSource))
                throw new ArgumentException("多拍触发不能同时启用服务器拍照指令源");
            _multiSettings = MultiShotSession.Validate(_device, ops);
        }
        if (_device.MonitorsHeartbeat && _device.HeartbeatRegister == _device.Register)
            throw new ArgumentException("心跳与检测触发寄存器不能相同");
        foreach (var write in ops.Where(o => o.Enabled && o.Driver == "ModbusWriteRegister"))
        {
            var p = ParamBag.FromYaml(write.ParametersRaw as YamlNode);
            if (p.Str("Format") == "String" && p.Int("String Registers") > 0)
                CheckAddress(Find(p), p.Int("Slave Address", 1),
                    p.Int("Address"), p.Int("String Registers") * p.StringList("_input_list").Count());
        }
    }

    private void CheckAddress(DeviceProfile device, int unit, int address, int length)
    {
        if (_device.Id != device.Id || _device.UnitId != unit || _device.Protocol != device.Protocol ||
            _device.Port != device.Port || !string.Equals(_device.Host, device.Host, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("检测触发和回传的 Modbus 设备与站号须一致");
        bool Overlap(int register) => register >= address && register - address < length;
        if (Overlap(_device.Register) || _device.MonitorsHeartbeat && Overlap(_device.HeartbeatRegister))
            throw new ArgumentException("回传区域与触发或心跳地址重叠，请检查零起始地址");
    }

    private sealed record SavedCloud(string Path, long Length, DateTime Written, byte[] Hash);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SavedCloud> _resetFiles =
        new(StringComparer.OrdinalIgnoreCase);

    internal void TrackSavedCloud(string file)
    {
        if (!Accepted) return;
        string path = Path.GetFullPath(file);
        using var stream = File.OpenRead(path);
        _resetFiles[path] = new SavedCloud(path, stream.Length, File.GetLastWriteTimeUtc(stream.SafeFileHandle),
            System.Security.Cryptography.SHA256.HashData(stream));
    }

    private void ClearSavedClouds(OpContext context)
    {
        foreach (var saved in _resetFiles.Values)
        {
            try
            {
                // Verify and truncate through one exclusive handle so another writer cannot swap the file.
                using var stream = File.Open(saved.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                if (stream.Length == 0) continue;
                if (stream.Length != saved.Length || File.GetLastWriteTimeUtc(stream.SafeFileHandle) != saved.Written ||
                    !System.Security.Cryptography.SHA256.HashData(stream).AsSpan().SequenceEqual(saved.Hash))
                {
                    context.Log($"回零时点云文件已变更，跳过清空：{saved.Path}", true);
                    continue;
                }
                stream.SetLength(0);
                context.Log($"回零已清空点云文件：{saved.Path}", false);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                context.Log($"回零清空点云失败：{saved.Path}，{ex.Message}", true);
                throw;
            }

        }
        _resetFiles.Clear();
    }

    public bool Poll(OpContext context, int trigger, int pollDelayMs = DefaultPollDelayMs)
    {
        if (trigger is < 1 or > 65535) throw new ArgumentException("检测触发值须在 1–65535，0 用于复位");
        var read = _device.Copy();
        read.RegisterCount = 1;
        var runtime = context.DeviceRuntime;
        int value = DeviceService.ReadRegistersAsync(read, context.CancellationToken, runtime).GetAwaiter().GetResult()[0];
        PollDelayMs = Math.Clamp(pollDelayMs, 1, 1000);
        context.Vars.Set("Value", value);
        if (!SampleHeartbeat(context))
        {
            Status(context, _fault ?? "等待首次心跳变化");
            return false;
        }
        if (value == 0)
        {
            if (_latched && !_resetFiles.IsEmpty) ClearSavedClouds(context);
            Rearmed = _latched;
            _latched = false;
            _fault = null;
        }
        if (_latched || value != trigger)
        {
            Status(context, _fault ?? (_latched ? "等待触发回零" : "等待检测触发"));
            return false;
        }
        _latched = Accepted = true;
        Status(context, "检测中");
        return true;
    }

    internal bool SampleHeartbeat(OpContext context)
    {
        var runtime = context.DeviceRuntime;
        if (_device.MonitorsHeartbeat)
        {
            _epoch = runtime.GetHeartbeatEpoch(_device);
            if (_epoch == null)
            {
                if (runtime.GetHeartbeatStatus(_device.Id)?.State == HeartbeatState.Waiting)
                {
                    return false;
                }
                throw new InvalidOperationException("心跳未启动或超时");
            }
        }
        return true;
    }

    internal void PollMulti(OpContext ctx)
    {
        Accepted = Multi.Poll(ctx, this, _device);
        Multi.PublishRequest(ctx.Vars);
        Rearmed = ctx.Vars.Get("Ready") is true && _latched;
        if (Rearmed) _latched = false;
        if (Accepted) _latched = true;
        Status(ctx, Multi.Message);
    }

    internal void ConfirmCapture(OpContext ctx) => Multi.Captured(ctx, this, _device);

    internal void EndMultiShot(OpContext ctx) => Multi?.EndContinuous(ctx, this, _device);

    internal void CompleteShot(OpContext ctx)
    {
        Multi.Complete(ctx, this, _device);
        Status(ctx, Multi.Message);
    }

    public void VerifyHeartbeat(OpContext context)
    {
        if (!Accepted) throw new InvalidOperationException("本次触发已失效或检测期间心跳中断，禁止回传");
        CheckEpoch(context);
    }

    internal void CheckEpoch(OpContext context)
    {
        if (_device.MonitorsHeartbeat &&
            (_epoch == null || !ReferenceEquals(_epoch, context.DeviceRuntime.GetHeartbeatEpoch(_device))))
            throw new InvalidOperationException("本次触发已失效或检测期间心跳中断，禁止回传");
    }

    public byte[] Write(OpContext context, DeviceProfile device, byte[] pdu, int address, int count)
    {
        CheckAddress(device, device.UnitId, address, count);
        if (Multi?.Overlaps(address, count) == true)
            throw new ArgumentException("普通回传不能覆盖多拍握手寄存器");
        device.Validate();
        VerifyHeartbeat(context);
        // Validate again after waiting for other transactions and establishing the socket.
        var reply = context.DeviceRuntime.ExchangeModbusAsync(device, pdu,
            context.CancellationToken, () => VerifyHeartbeat(context)).GetAwaiter().GetResult();
        VerifyHeartbeat(context);
        return reply;
    }
}

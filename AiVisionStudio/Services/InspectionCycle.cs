using System.Diagnostics;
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
    private bool _verifyTrigger, _pauseOnFault, _writeStarted;
    private ushort _expected;
    private int _timeoutMs;
    private long _acceptedAt;
    private ReplyDeadline _deadline;
    private ProductTraceOptions _traceOptions;
    private string _checkedRoot, _review, _acknowledged;
    internal ProductTrace Product { get; private set; }
    internal string PendingAlarm { get; private set; }
    internal bool Expired => _deadline?.Expired == true;
    internal string TimeoutMessage => $"整件检测已超过 {_timeoutMs} ms，未发送本次写请求";

    internal void Acknowledge(OpContext context)
    {
        if (PendingAlarm == null) return;
        _acknowledged = _review;
        _review = null;
        PendingAlarm = _fault = null;
        // Confirmation does not rearm the station. A later PLC sample must be zero.
        Status(context, "已确认报警，等待触发回零");
    }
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
        if ((_pauseOnFault || Product?.StorageFault == true || PendingAlarm != null) && !_configuring)
        {
            PendingAlarm ??= "检测暂停，等待人工确认。" + reason +
                (_writeStarted ? " 已尝试回传，请核对 PLC 收件及计数，禁止自动补发。" : "");
            _fault = PendingAlarm;
        }
        else _fault = (_configuring ? "启动校验未通过，请检查配置：" : "检测报警，等待触发回零：") + reason;
        Status(context, _fault);
    }

    public void Begin(OpContext context, IList<Operation> ops)
    {
        PollDelayMs = DefaultPollDelayMs;
        _configuring = true;
        Rearmed = false;
        Accepted = false;
        _writeStarted = false;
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
        var parameters = ParamBag.FromYaml(ops[0].ParametersRaw as YamlNode);
        _device = Find(parameters);
        if (_device.Protocol != "Modbus TCP") throw new ArgumentException("检测触发需要 Modbus TCP 客户端");
        _device.Validate();
        if (ops[0].Driver == MultiShotSession.Trigger)
        {
            if (devices.Any(d => d.IsCaptureSignalSource))
                throw new ArgumentException("多拍触发不能同时启用服务器拍照指令源");
            _multiSettings = MultiShotSession.Validate(_device, ops);
        }
        else
        {
            _traceOptions = ProductTraceOptions.Read(parameters, _device);
            const string verify = "Verify Trigger Before Reply", pause = "Pause On Fault", timeout = "Inspection Timeout Ms";
            foreach (var key in new[] { verify, pause, timeout })
                if (parameters.Bindings.ContainsKey(key) || parameters.Globals.ContainsKey(key))
                    throw new ArgumentException("检测保护参数须设置固定值：" + key);
            _verifyTrigger = Flag(verify);
            _pauseOnFault = Flag(pause);
            _timeoutMs = parameters.Int(timeout, parameters.Has(timeout) ? -1 : 0);
            if (_timeoutMs is < 0 or > 3600000) throw new ArgumentException("整件回传时限须为 0–3600000 ms");

            bool Flag(string key) => !parameters.Has(key) ? false : bool.TryParse(parameters.Str(key), out var value)
                ? value : throw new ArgumentException("检测保护参数无效：" + key);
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

    internal void CheckAddress(DeviceProfile device, int unit, int address, int length)
    {
        if (_device.Id != device.Id || _device.UnitId != unit || _device.Protocol != device.Protocol ||
            _device.Port != device.Port || !string.Equals(_device.Host, device.Host, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("检测触发和回传的 Modbus 设备与站号须一致");
        bool Overlap(int register) => register >= address && register - address < length;
        if (Overlap(_device.Register) || _device.MonitorsHeartbeat && Overlap(_device.HeartbeatRegister))
            throw new ArgumentException("回传区域与触发或心跳地址重叠，请检查零起始地址");
        if (_traceOptions?.Overlaps(address, length) == true)
            throw new ArgumentException("回传区域与工件编码寄存器重叠");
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
        if (PendingAlarm != null) throw new InvalidOperationException(PendingAlarm);
        if (trigger is < 1 or > 65535) throw new ArgumentException("检测触发值须在 1–65535，0 用于复位");
        if (_traceOptions != null) RecoverLogs(context);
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
        _expected = (ushort)trigger;
        _acceptedAt = Stopwatch.GetTimestamp();
        runtime.RunHealth?.StartFrame();
        if (_traceOptions != null)
        {
            Product = new ProductTrace(_traceOptions, context);
            Product.Bind(context, _device);
        }
        Status(context, "检测中");
        return true;
    }

    private void RecoverLogs(OpContext context)
    {
        string root = Path.GetDirectoryName(context.ResolveOutputPath(ProductTraceJournal.Folder(_traceOptions.Directory)))!;
        if (string.Equals(root, _checkedRoot, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            _review = ProductTraceJournal.Recover(root, _acknowledged, file =>
            {
                // Even a successful repair never consumes a trigger still held by the old request.
                _latched = true;
                context.Log("已核对并恢复本地追溯日志，未补发 PLC：" + file, false);
            }, context.CancellationToken);
            _acknowledged = null;
            if (_review != null)
                throw new IOException("上次回传未完全确认，请核对 PLC 收件和计数，勿重发。追溯ID " +
                    Path.GetFileNameWithoutExtension(_review));
            _checkedRoot = root;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _pauseOnFault = true;
            throw new IOException("追溯恢复暂停。" + ex.Message, ex);
        }
    }

    internal string FinishProduct(OpContext context, string status, string error)
    {
        var item = Product;
        Product = null;
        try
        {
            string final = item.Publish(status, error);
            if (item.ReviewPath != null)
            {
                _checkedRoot = null;
                _review = item.ReviewPath;
                _pauseOnFault = true;
                string reason = $"工件 {item.Code} 的回传未完全确认，追溯ID {item.Id}。";
                if (PendingAlarm != null) PendingAlarm += " " + reason;
                Fault(context, reason);
            }
            return final;
        }
        catch
        {
            _checkedRoot = null;
            _pauseOnFault = true;
            throw;
        }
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

    public byte[] Write(OpContext context, DeviceProfile device, byte[] pdu, int address, int count, string[] text = null)
    {
        // Keep a multi-block draft consistent even when two child programs request a write.
        if (Product is { } item)
            lock (item.WriteGate) return WriteCore(context, device, pdu, address, count, text);
        return WriteCore(context, device, pdu, address, count, text);
    }

    private byte[] WriteCore(OpContext context, DeviceProfile device, byte[] pdu, int address, int count, string[] text)
    {
        CheckAddress(device, device.UnitId, address, count);
        if (Multi?.Overlaps(address, count) == true)
            throw new ArgumentException("普通回传不能覆盖多拍握手寄存器");
        device.Validate();
        VerifyHeartbeat(context);
        var product = Product;
        product?.PrepareWrite(address, count, pdu, text);
        var verifyCode = product?.Options.Verify == true ? product : null;
        TriggerCheck? check = _verifyTrigger || verifyCode != null
            ? new((ushort)_device.Register, _expected, verifyCode, _verifyTrigger) : null;
        // Check again after any queue wait, reconnect and trigger read, before handing the write to TCP.
        bool started = false, confirmed = false;
        try
        {
            var reply = context.DeviceRuntime.ExchangeModbusAsync(device, pdu,
                context.CancellationToken, BeforeSend, check).GetAwaiter().GetResult();
            confirmed = reply.AsSpan().SequenceEqual(pdu.AsSpan(0, 5));
            VerifyHeartbeat(context);
            return reply;
        }
        finally
        {
            if (started) product?.RecordWrite(address, count, pdu, text, confirmed);
        }

        void BeforeSend()
        {
            VerifyHeartbeat(context);
            context.CancellationToken.ThrowIfCancellationRequested();
            if (_timeoutMs > 0 && (Stopwatch.GetElapsedTime(_acceptedAt).TotalMilliseconds >= _timeoutMs ||
                _deadline?.TryDisarm() == false))
                throw new IOException(TimeoutMessage); // Local deadline, not a transport timeout.
            started = _writeStarted = true;
        }
    }

    internal void ArmDeadline(CancellationTokenSource execution)
    {
        if (_timeoutMs == 0 || !Accepted || _writeStarted || _deadline != null) return;
        var left = _timeoutMs - Stopwatch.GetElapsedTime(_acceptedAt).TotalMilliseconds;
        _deadline = new ReplyDeadline(execution, Math.Max(0, (int)Math.Ceiling(left)));
    }

    internal void ReleaseDeadline()
    {
        _deadline?.Dispose();
        _deadline = null;
    }

    // The deadline may cancel cooperative work only until the write starts. Never abandon an
    // outstanding receipt because the pre-send budget ran out, and never cancel the next run.
    private sealed class ReplyDeadline : IDisposable
    {
        private readonly CancellationTokenSource _clock = new();
        private readonly CancellationTokenRegistration _registration;
        private int _state; // 0 running, 1 write started or finished, 2 expired
        internal bool Expired => Volatile.Read(ref _state) == 2;
        internal bool TryDisarm() => Interlocked.CompareExchange(ref _state, 1, 0) != 2;

        internal ReplyDeadline(CancellationTokenSource execution, int remainingMs)
        {
            _registration = _clock.Token.Register(() =>
            {
                if (Interlocked.CompareExchange(ref _state, 2, 0) != 0) return;
                // A device cancellation callback must not crash the timer thread. The
                // execution thread still handles the expired condition and blocks the write.
                try { execution.Cancel(); }
                catch (AggregateException ex) { Trace.TraceError("整件超时取消回调失败：" + ex); }
            });
            if (remainingMs == 0) _clock.Cancel();
            else _clock.CancelAfter(remainingMs);
        }

        public void Dispose()
        {
            TryDisarm();
            _registration.Dispose();
            _clock.Dispose();
        }
    }
}

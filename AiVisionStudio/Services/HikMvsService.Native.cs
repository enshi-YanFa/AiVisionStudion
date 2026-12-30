using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using OpenCvSharp;
#if HIK_MVS
using MvCameraControl;
#endif

namespace AiVisionStudio.Services;

public static partial class HikMvsService
{
#if false // EI400H 已停用
    // 临时只读核对：按唯一序列号打开，仅读当前节点，不配置、不取流、不触发。
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static Ei400Trigger ReadPassiveTrigger(DeviceProfile profile)
    {
#if HIK_MVS
        Ei400CameraGuard.Validate(profile, true);
        if (!profile.KeepCameraParameters || profile.Protocol != "海康 MVS")
            throw new InvalidOperationException("只支持原机参数保护下的海康相机。");
        using var sdk = new SdkLease();
        var info = Devices().SingleOrDefault(i => i.SerialNumber == profile.SerialNumber)
            ?? throw new IOException("未找到对应序列号。");
        using var device = DeviceFactory.CreateDevice(info);
        Check(device.Open(), "只读打开相机");
        try { return Ei400Trigger.Read(key => ReadEnumNode(device, key), () => ReadBurstCount(device)); }
        finally { Check(device.Close(), "结束核对"); }
#else
        throw new InvalidOperationException("此版本未包含海康 MVS SDK。");
#endif
    }
#endif

#if HIK_MVS
    private static readonly object SdkLifecycleGate = new();
    private static readonly ConcurrentDictionary<string, CameraSlot> Cameras = new(StringComparer.Ordinal);
    private sealed record CameraAddress(string DeviceIp, string InterfaceIp);
    private static readonly ConcurrentDictionary<string, CameraAddress> KnownAddresses = new(StringComparer.Ordinal);
    private static int _sdkUsers;

    /// <summary>SDK 全局初始化使用引用计数；等待硬触发时不占全局锁，其他相机仍可独立工作。</summary>
    private sealed class SdkLease : IDisposable
    {
        private bool _disposed;

        public SdkLease()
        {
            lock (SdkLifecycleGate)
            {
                if (_sdkUsers == 0)
                {
                    try
                    {
                        Check(SDKSystem.Initialize(), "初始化 MVS SDK");
                    }
                    catch (Exception error) when (error.GetBaseException() is DllNotFoundException
                        or BadImageFormatException or EntryPointNotFoundException)
                    {
                        throw new InvalidOperationException(
                            "无法加载海康 x64 运行库。请在本机安装或修复与发布包配套的 MVS x64 运行组件和相机驱动，然后重新启动程序。"
                            + Environment.NewLine + error.GetBaseException().Message, error);
                    }
                }
                _sdkUsers++;
            }
        }

        public void Dispose()
        {
            lock (SdkLifecycleGate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                if (--_sdkUsers == 0)
                    SDKSystem.Finalize();
            }
        }
    }

    /// <summary>保留 SDK 原始错误码，便于区别参数、连接和传输故障。</summary>
    private static void Check(int code, string operation)
    {
        if (code != MvError.MV_OK)
            throw new IOException($"海康{operation}失败：0x{code:X8}");
    }

    /// <summary>仅枚举本机 SDK 支持的 GigE 与 USB3 工业相机。</summary>
    private static List<IDeviceInfo> Devices()
    {
        Check(DeviceEnumerator.EnumDevices(
            DeviceTLayerType.MvGigEDevice | DeviceTLayerType.MvUsbDevice, out var devices), "枚举相机");
        foreach (var info in devices)
            if (info is IGigEDeviceInfo { VirtualDevice: false, GenTLDevice: false } gige
                && gige.CurrentIp != 0 && gige.NetExport != 0 && !string.IsNullOrWhiteSpace(info.SerialNumber))
                KnownAddresses[info.SerialNumber] = new(FormatIp(gige.CurrentIp), FormatIp(gige.NetExport));
        return devices;
    }

    private static string FormatIp(uint ip) => $"{ip >> 24}.{(ip >> 16) & 255}.{(ip >> 8) & 255}.{ip & 255}";

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IReadOnlyList<HikCameraInfo> EnumerateCore()
    {
        using var sdk = new SdkLease();
        return Devices().Select(info => new HikCameraInfo(
            info.SerialNumber, info.ModelName,
            info is IGigEDeviceInfo gige
                ? FormatIp(gige.CurrentIp)
                : "USB")).ToArray();
    }

    private enum CameraRequest { Capture, Preview, PrepareStream, Connect, Manual }

    /// <summary>同一批次复用设备枚举、硬触发流以及每条软触发命令只产生一帧的相机流。</summary>
    internal sealed class CaptureBatch : IDisposable
    {
        private readonly object _gate = new();
        private readonly HashSet<CameraSlot> _used = new();
        private readonly object _devicesGate = new();
        private SdkLease _sdk;
        private List<IDeviceInfo> _devices;
        private readonly object _lifetime = new();
        private int _active;
        private volatile bool _closing;
        internal bool IsClosing => _closing;
        private volatile bool _manualRun;
        private bool _manualFailed;
        private readonly HashSet<CameraSlot> _manualCaptured = new();
        internal bool ReuseFreeRunDevice { get; set; }
        internal bool ExplicitConnection { get; init; }
        internal Action<CaptureBatch> ConnectionFailed { get; init; }
        private volatile CameraSlot _connectedSlot;
        private bool _disarmWhenIdle;
        internal bool IsCameraConnected => _connectedSlot?.IsConnected(this) == true;

        internal bool HasConnectedCamera(DeviceProfile profile) => FindCamera(profile)?.IsConnected(this) == true;

        internal T UseLines<T>(DeviceProfile profile, Func<CameraLines, T> action, CancellationToken token)
            => (FindCamera(profile) ?? throw new IOException("海康相机未连接")).UseLines(this, profile, action, token);

        private CameraSlot FindCamera(DeviceProfile profile)
        {
            var key = profile.SerialNumber;
            if (string.IsNullOrWhiteSpace(key))
            {
                // An index belongs to the enumeration used by this batch. The status
                // display must never discover devices or open a second SDK session.
                IDeviceInfo info;
                lock (_devicesGate) info = _devices?.ElementAtOrDefault(profile.CameraIndex);
                if (info == null) return null;
                key = string.IsNullOrWhiteSpace(info.SerialNumber) ? $"{info.ModelName}:{profile.CameraIndex}" : info.SerialNumber;
            }
            return Cameras.GetValueOrDefault(key);
        }

        internal void EndExplicitCycle()
        {
            if (!ExplicitConnection) return;
            lock (_lifetime)
            {
                ReuseFreeRunDevice = false;
                if (_closing) return;
                if (_active != 0) { _disarmWhenIdle = true; return; }
            }
            StopExplicitCycleStream();
        }

        private void StopExplicitCycleStream()
        {
            var slot = _connectedSlot;
            slot?.StopCycleStream(this);
            if (slot != null && !slot.IsOwnedBy(this)) ConnectionFailed?.Invoke(this);
        }

        // Assign true at the start of each manual run, including consecutive clicks.
        internal bool ManualRun
        {
            get => _manualRun;
            set
            {
                if (!value && !_manualRun) return;
                lock (_lifetime)
                {
                    _manualRun = value;
                    _manualFailed = false;
                    lock (_gate) _manualCaptured.Clear();
                }
            }
        }

        internal bool CanRetainForManualRun
        {
            get
            {
                lock (_lifetime)
                {
                    if (!_manualRun || _closing || _active != 0 || _manualFailed) return false;
                    lock (_gate)
                    {
                        return _manualCaptured.Any(slot => slot.IsOwnedBy(this)) &&
                            _used.All(slot => !slot.IsOwnedBy(this) || _manualCaptured.Contains(slot));
                    }
                }
            }
        }

        internal DeviceFrame Capture(DeviceProfile profile, CancellationToken token, IProgress<string> progress, bool prepareOnly = false)
            => Execute(profile, token, progress, prepareOnly ? CameraRequest.PrepareStream : CameraRequest.Capture);

        internal DeviceFrame CapturePreview(DeviceProfile profile, CancellationToken token)
            => Execute(profile, token, null, CameraRequest.Preview);

        internal DeviceFrame CaptureManual(DeviceProfile profile, CancellationToken token)
            => Execute(profile, token, null, CameraRequest.Manual);
        internal void EndManualStandby() => _connectedSlot?.EndManualStandby(this);
        internal bool IsManualStandby => _connectedSlot?.IsManualStandby(this) == true;

        internal DeviceFrame Connect(DeviceProfile profile, CancellationToken token)
            => Execute(profile, token, null, CameraRequest.Connect);

        private DeviceFrame Execute(DeviceProfile profile, CancellationToken token, IProgress<string> progress, CameraRequest request)
        {
#if false // EI400H 已停用
            Ei400CameraGuard.Validate(profile, true);
#endif
            lock (_lifetime)
            {
                if (_closing || token.IsCancellationRequested)
                {
                    if (_manualRun) _manualFailed = true;
                    return DeviceFrame.Canceled();
                }
                _active++;
            }
            bool succeeded = false;
            try
            {
                var frame = CaptureCore(profile, token, progress, request);
                // A user stopping a preview can leave the explicit connection open.
                // EndExplicitCycle disarms it once this last request has finished.
                // 只取消尚未取得相机锁的软触发请求时，不能拆除前一条请求正在使用的连接。
                bool canceledWhileQueued = frame.IsCanceled && ExplicitConnection &&
                    (profile.TriggerMode == "软触发" || request == CameraRequest.Manual && profile.TriggerMode == "连续") &&
                    _connectedSlot?.IsOwnedBy(this) == true;
                succeeded = frame.FailureMessage == null && (!frame.IsCanceled || request == CameraRequest.Preview || canceledWhileQueued);
                return frame;
            }
            finally
            {
                bool close, disarm;
                lock (_lifetime)
                {
                    if (_manualRun && !succeeded) _manualFailed = true;
                    close = --_active == 0 && _closing;
                    disarm = _active == 0 && _disarmWhenIdle;
                    if (disarm) _disarmWhenIdle = false;
                }
                if (close) CloseBatch();
                else if (ExplicitConnection && (!succeeded || _connectedSlot?.IsOwnedBy(this) != true)) ConnectionFailed?.Invoke(this);
                else if (disarm) StopExplicitCycleStream();
            }
        }

        private DeviceFrame CaptureCore(DeviceProfile profile, CancellationToken token, IProgress<string> progress, CameraRequest request)
        {
            if (token.IsCancellationRequested) return DeviceFrame.Canceled();
            IDeviceInfo info = null;
            CameraSlot slot;
            lock (_gate)
            {
                _sdk ??= new SdkLease();
                var key = profile.SerialNumber;
                if (string.IsNullOrWhiteSpace(key))
                {
                    info = SelectDevice(profile, out var warning);
                    if (info == null)
                        return new DeviceFrame { FailureMessage = warning, ConnectionFailed = true };
                    key = string.IsNullOrWhiteSpace(info.SerialNumber)
                        ? $"{info.ModelName}:{profile.CameraIndex}"
                        : info.SerialNumber;
                }
                slot = Cameras.GetOrAdd(key, _ => new CameraSlot());
                _used.Add(slot);
                if (ExplicitConnection) _connectedSlot = slot;
            }
            try
            {
                var frame = slot.Capture(this, info, profile, token, progress, request);
                if (_manualRun)
                {
                    lock (_gate)
                    {
                        if (frame.Image != null && slot.IsOwnedBy(this)) _manualCaptured.Add(slot);
                        else _manualCaptured.Remove(slot);
                    }
                }
                return frame;
            }
            catch
            {
                lock (_devicesGate) _devices = null;
                throw;
            }
        }

        internal IDeviceInfo SelectDevice(DeviceProfile profile, out string warning)
        {
            lock (_devicesGate)
            {
                _devices ??= Devices();
                var selected = string.IsNullOrWhiteSpace(profile.SerialNumber)
                    ? _devices.ElementAtOrDefault(profile.CameraIndex)
                    : _devices.SingleOrDefault(device => device.SerialNumber == profile.SerialNumber);
                warning = selected == null
                    ? $"没有找到所选海康相机（序列号 {profile.SerialNumber}，索引 {profile.CameraIndex}，发现 {_devices.Count} 台）。请重新搜索并选择相机。"
                    : null;
                if (selected == null)
                    _devices = null;
                return selected;
            }
        }

        public void Dispose()
        {
            lock (_lifetime)
            {
                if (_closing) return;
                _closing = true;
                if (_active > 0) return;
            }
            CloseBatch();
        }

        private void CloseBatch()
        {
            lock (_gate)
            {
                foreach (var slot in _used) slot.CloseIfOwned(this);
                _used.Clear();
                _devices = null;
                _sdk?.Dispose();
                _sdk = null;
            }
        }
    }

    private sealed class CameraSlot
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private volatile CaptureBatch _owner;
        private IDevice _device;
        private volatile bool _opened;
        private bool _grabbing, _reuseStream, _manualHardwareCanRestart, _clearOnRestart, _reopenBeforeFrame;
        private DeviceProfile _settings;
        private ulong _lastTimestamp;
        private SoftTriggerSession _soft;
        private volatile ManualCameraTrigger _temporaryTrigger;

        internal bool IsManualStandby(CaptureBatch batch) => _owner == batch && _temporaryTrigger != null;

        private void ArmManualTrigger(DeviceProfile profile)
        {
            if (_temporaryTrigger != null) return;
            if (!SingleFrameTrigger(_device, profile.TriggerSelector))
                throw new IOException("海康单次采集需要 FrameStart 或每次仅一帧的 FrameBurstStart。");
            if (_grabbing && !StopAndClearBetweenShots())
                throw new IOException("海康未能停止上一次采集，无法切换单次软触发。");
            string Read(string key) => _device.Parameters.GetEnumValue(key, out var node) == MvError.MV_OK
                ? node?.CurEnumEntry?.Symbolic : null;
            _temporaryTrigger = ManualCameraTrigger.Arm(Read, (key, value) => SetEnum(_device, key, value));
            _soft = new SoftTriggerSession(_device, profile);
            _reuseStream = true;
            _clearOnRestart = false;
        }

        private void RestoreManualTrigger()
        {
            if (_temporaryTrigger == null) return;
            if (_grabbing) Check(_device.StreamGrabber.StopGrabbing(), "停止单次软触发取流");
            _grabbing = false;
            _temporaryTrigger.Restore();
            _temporaryTrigger = null;
            _soft = null;
            _reuseStream = false;
        }

        internal void EndManualStandby(CaptureBatch batch)
        {
            if (!IsManualStandby(batch)) return;
            _gate.Wait();
            try { if (_owner == batch) RestoreManualTrigger(); }
            catch { Close(); throw; }
            finally { _gate.Release(); }
        }

        internal T UseLines<T>(CaptureBatch batch, DeviceProfile profile, Func<CameraLines, T> action, CancellationToken token)
        {
            if (!_gate.Wait(profile.TimeoutMs, token)) throw new TimeoutException("海康相机正在采集，I/O 访问超时");
            try
            {
                token.ThrowIfCancellationRequested();
                if (_owner != batch || !_opened || !_device.IsConnected) throw new IOException("海康相机已断开");
                var api = _device.Parameters;
                return action(new CameraLines(name => ReadTriggerNode(_device, name),
                    (name, value) => SetEnum(_device, name, value),
                    name => { Check(api.GetBoolValue(name, out var bit), "读取 " + name); return bit; },
                    (name, bit) => Check(api.SetBoolValue(name, bit), "写入 " + name)));
            }
            finally { _gate.Release(); }
        }

        internal bool IsOwnedBy(CaptureBatch batch) => _owner == batch;
        internal bool IsConnected(CaptureBatch batch)
        {
            if (_owner != batch || !_opened) return false;
            if (!_gate.Wait(0)) return _owner == batch && _opened;
            try { return _owner == batch && _opened && _device.IsConnected; }
            catch (MvException) { return false; }
            finally { _gate.Release(); }
        }

        internal void StopCycleStream(CaptureBatch batch)
        {
            while (_owner == batch)
            {
                if (!_gate.Wait(HikFrameWait.PollIntervalMs)) continue;
                try
                {
                    if (_owner != batch || batch.ReuseFreeRunDevice || !_grabbing ||
                        _settings?.TriggerMode is not ("硬触发" or "连续")) return;
                    var canRestart = _settings.TriggerMode == "连续" || _manualHardwareCanRestart;
                    if (!(canRestart && StopAndClearBetweenShots()) && !StopForFreshOpen()) Close();
                }
                finally { _gate.Release(); }
                return;
            }
        }

        public DeviceFrame Capture(CaptureBatch batch, IDeviceInfo info, DeviceProfile profile, CancellationToken token, IProgress<string> progress, CameraRequest request)
        {
            long requestedAt = Stopwatch.GetTimestamp();
            if (!HikFrameWait.EnterCamera(_gate, token)) return DeviceFrame.Canceled();
            long acquiredAt = Stopwatch.GetTimestamp();
            var keepDevice = false;
            Mat destination = null;
            var preview = request == CameraRequest.Preview && batch.ReuseFreeRunDevice && profile.TriggerMode == "连续";
            DeviceFrame Cancel()
            {
                // Stop can race a buffer purge or StartGrabbing, not just the frame wait.
                // Leave only a fully configured explicit connection for EndExplicitCycle.
                keepDevice = preview && batch.ExplicitConnection && _owner == batch && _opened && SameTriggerSettings(profile);
                return DeviceFrame.Canceled();
            }
            try
            {
                var hardware = profile.TriggerMode == "硬触发";
                var software = profile.TriggerMode == "软触发";
                bool temporary = request == CameraRequest.Manual && profile.TriggerMode == "连续" && !profile.IsLineScan;
                if (!temporary && _owner == batch) RestoreManualTrigger();
                if ((software || temporary) && (batch.IsClosing || token.IsCancellationRequested))
                {
                    keepDevice = true;
                    return DeviceFrame.Canceled();
                }
                if ((software || temporary) && batch.ExplicitConnection && request != CameraRequest.Connect && _owner != batch)
                {
                    // 等待相机锁时，上一条请求可能已失败或连接已被替换。不能重开或关闭别人的连接。
                    keepDevice = true;
                    throw new DeviceDisconnectedException("海康软触发连接已失效，请先重新连接相机。");
                }
                if (request == CameraRequest.Connect && _owner == batch && _opened && !_device.IsConnected) Close();
                if (request != CameraRequest.Connect && _reopenBeforeFrame) Close();
                // During a free-running preview, discard frames queued during a slow UI
                // refresh without restarting the sensor. Never use a queued frame on resume.
                if (!temporary && request != CameraRequest.Connect && (_clearOnRestart || (preview && _grabbing))
                    && _owner == batch && SameTriggerSettings(profile))
                {
                    if (token.IsCancellationRequested) return Cancel();
                    StartStream();
                    if (token.IsCancellationRequested) return Cancel();
                    if (!ClearStreamBuffer()) Close();
                    // A failed purge falls through to the regular cold-open path exactly once.
                }
                // 同一软触发连接只更新成像参数时，先停流，保留原设备时钟的校验基准。
                if (software && _owner == batch && _opened && SameTriggerInputs(profile) &&
                    !SameTriggerSettings(profile) && _device.IsConnected)
                {
                    profile.Strobe.Validate(profile);
                    StopBurstStream();
                    ApplyImagingSettings(_device, profile, _settings);
                    _settings = profile.Copy();
                }
                if (_owner != batch || !SameTriggerSettings(profile))
                {
                    Close();
                    _owner = batch;
                    if (token.IsCancellationRequested) return DeviceFrame.Canceled();
                    // EI400H 已停用，原只读核验模式会跳过按地址打开。
                    if (info == null && KnownAddresses.TryGetValue(profile.SerialNumber, out var address))
                    {
                        _device = TryOpenByAddress(address, profile.SerialNumber);
                        if (_device == null)
                            KnownAddresses.TryRemove(new KeyValuePair<string, CameraAddress>(profile.SerialNumber, address));
                    }
                    if (_device == null)
                    {
                        if (token.IsCancellationRequested) return DeviceFrame.Canceled();
                        if (info == null)
                        {
                            info = batch.SelectDevice(profile, out var selectionWarning);
                            if (info == null)
                                return new DeviceFrame { FailureMessage = selectionWarning, ConnectionFailed = true };
                        }
                        _device = DeviceFactory.CreateDevice(info);
                        var openCode = _device.Open();
                        if (openCode != MvError.MV_OK)
                        {
                            var reason = openCode == MvError.MV_E_ACCESS_DENIED
                                ? "访问被拒绝。请检查 MVS 客户端或其他程序是否正在占用相机。"
                                : "请检查相机连接和设备选择。";
                            return new DeviceFrame
                            {
                                ConnectionFailed = true,
                                FailureMessage = $"无法打开 {info.ModelName}（{info.SerialNumber}），错误码 0x{openCode:X8}。\n{reason}"
                            };
                        }
                    }
                    _opened = true;
                    if (token.IsCancellationRequested) return DeviceFrame.Canceled();
                    if (!ConfigureCamera(_device, profile, request == CameraRequest.Connect && profile.InspectTriggerOnConnect))
                    {
                        // 设备窗口可以保留句柄显示能力提示；未核验的配置不能直接开始取流。
                        if (token.IsCancellationRequested) return DeviceFrame.Canceled();
                        keepDevice = true;
                        return new DeviceFrame();
                    }
                    _settings = profile.Copy();
                    if (token.IsCancellationRequested) return Cancel();
                    if (software) _soft = new SoftTriggerSession(_device, profile);
                    _reuseStream = hardware || (software && SingleFrameTrigger(_device, profile.TriggerSelector));
                    _manualHardwareCanRestart = hardware && (batch.ManualRun || batch.ExplicitConnection) && SingleFrameTrigger(_device, profile.TriggerSelector);
                }
#if false // EI400H 已停用
                else if (profile.KeepCameraParameters && request is CameraRequest.Connect or CameraRequest.PrepareStream)
                {
                    VerifyCurrentTrigger(_device, profile);
                }
#endif
                else if (request == CameraRequest.Connect && profile.Strobe.Mode != HikStrobeSettings.Keep)
                {
                    // 再次点击连接核验时读取现有节点，正常复用取流不增加逐帧 SDK 调用。
                    VerifyStrobe(_device.Parameters, profile);
                }
                if (token.IsCancellationRequested) return Cancel();
                if (request == CameraRequest.Connect)
                {
                    // 仅已核验为单帧的软件触发流可在连接时等待命令。这里不曝光、也不取图。
                    if (software && _reuseStream)
                    {
                        StartStream();
                        if (token.IsCancellationRequested || batch.IsClosing) return Cancel();
                    }
                    keepDevice = true;
                    return new DeviceFrame();
                }
                if (temporary)
                {
                    ArmManualTrigger(profile);
                    software = true;
                }
                if (hardware && !profile.IsLineScan && profile.TriggerSelector == "FrameBurstStart" &&
                    !SingleFrameTrigger(_device, profile.TriggerSelector))
                    throw new InvalidOperationException("硬触发仅支持单帧，请将相机连拍帧数设为 1。");
                DeviceFrame ReadFrame(long waitStarted)
                {
                    var waitMs = profile.TimeoutMs;
                    if (profile.CaptureStarted != 0)
                    {
                        var remaining = software
                            ? profile.CaptureBudgetMs - Stopwatch.GetElapsedTime(profile.CaptureStarted, waitStarted).TotalMilliseconds
                            : profile.CaptureRemaining.TotalMilliseconds;
                        waitMs = Math.Clamp((int)Math.Ceiling(remaining), 1, hardware ? int.MaxValue : waitMs);
                    }
                    return HikFrameWait.Acquire(
                        timeout =>
                        {
                            var code = _device.StreamGrabber.GetImageBuffer(timeout, out var frame);
                            return new HikFramePoll<IFrameOut>(code, frame);
                        },
                        frame => Check(_device.StreamGrabber.FreeImageBuffer(frame), "释放图像缓存"),
                        frame =>
                        {
                            long bufferReady = Stopwatch.GetTimestamp();
                            var image = software ? _soft.VerifyFrame(frame, waitStarted, bufferReady, waitMs) : frame?.Image;
                            if (image == null || frame.FrameLen < image.ImageSize)
                                throw new InvalidDataException($"海康第 {frame?.FrameNum} 帧不完整。");
                            // 软触发由命令两侧锁存值校验，硬触发队列按帧号归属，其他流检查设备时间递增。
                            ulong timestamp = frame.DevTimeStamp;
                            if (!software)
                                HikFrameWait.ValidateFrame(frame.LostPacket, timestamp,
                                    hardware && profile.FrameQueueEnabled ? 0 : _lastTimestamp, 0);
                            var triggerIndex = frame.TriggerIndex;
                            var copied = CopyImage(_device, image, destination);
                            _lastTimestamp = timestamp;
                            copied.FrameId = frame.FrameNum;
                            copied.DeviceTimestamp = timestamp;
                            copied.TriggerIndex = triggerIndex;
                            copied.LostPackets = frame.LostPacket;
                            if (ReferenceEquals(copied.Image, destination)) destination = null;
                            copied.Timing = new AcquisitionTiming(waitStarted, bufferReady, Stopwatch.GetTimestamp());
                            return copied;
                        },
                        () => _device.IsConnected, hardware && profile.CaptureStarted == 0, waitMs, token, software ? waitStarted : 0);
                }

                // 仅允许面阵软触发进入相机连拍。原连拍帧数不是 1 时，单拍也要临时设为 1 并恢复。
                if ((profile.HikBurstCount > 1 || software && profile.TriggerSelector == "FrameBurstStart" && !_reuseStream)
                    && request is CameraRequest.Capture or CameraRequest.Manual)
                {
                    if (profile.TriggerMode != "软触发" || profile.TriggerSelector != "FrameBurstStart" ||
                        profile.FrameQueueEnabled || profile.IsLineScan)
                        throw new InvalidOperationException("海康相机连拍需要面阵软触发和 FrameBurstStart，不能使用后台图像队列。");
                    // 预先开启的单帧流可能锁定连拍帧数节点，必须停流后配置并在整组结束后恢复。
                    StopBurstStream();
                    var frequency = profile.ReadHikClock &&
                        _device.Parameters.GetIntValue("GevTimestampTickFrequency", out var clock) == MvError.MV_OK
                            ? clock.CurValue : 0;
                    long waitStartedAt = 0, triggerAt = 0;
                    void TriggerBurst()
                    {
                        _soft.Prepare(_device);
                        if (token.IsCancellationRequested || batch.IsClosing) throw new OperationCanceledException(token);
                        if (profile.CaptureStarted != 0 && profile.CaptureRemaining <= TimeSpan.Zero)
                            throw new TimeoutException($"{profile.Name} 取图预算已耗尽，已跳过本次触发");
                        triggerAt = waitStartedAt = Stopwatch.GetTimestamp();
                        _soft.Trigger(_device, reuseStream: false, count: profile.HikBurstCount);
                    }
                    DeviceFrame NextFrame()
                    {
                        if (batch.IsClosing) throw new OperationCanceledException(token);
                        var frame = ReadFrame(waitStartedAt);
                        waitStartedAt = Stopwatch.GetTimestamp();
                        return frame;
                    }
                    DeviceFrame frames;
                    try
                    {
                        frames = HikBurst.Capture(profile.HikBurstCount, ReadBurstCount, SetBurstCount, StartStream,
                            TriggerBurst, NextFrame, StopBurstStream, token);
                    }
                    catch (OperationCanceledException) when (batch.IsClosing || token.IsCancellationRequested)
                    {
                        return Cancel();
                    }
                    if (frames.IsCanceled || token.IsCancellationRequested || batch.IsClosing)
                    {
                        frames.Dispose();
                        return Cancel();
                    }
                    frames.TimestampFrequency = frequency;
                    TraceSlowCapture(profile, frames, requestedAt, acquiredAt, triggerAt);
                    keepDevice = true;
                    return frames;
                }
                StartStream();
                if (token.IsCancellationRequested) return Cancel();
                if (request == CameraRequest.PrepareStream)
                {
                    // 开始新队列时清除上次运行可能残留的 SDK 帧。就绪后逐帧读取，绝不逐张清缓存。
                    if (hardware && profile.FrameQueueEnabled)
                        Check(_device.StreamGrabber.ClearImageBuffer(), "清除队列启动前的旧图");
                    keepDevice = true;
                    return new DeviceFrame();
                }
                if (software)
                {
                    _soft.Prepare(_device);
                    if (token.IsCancellationRequested || batch.IsClosing) return Cancel();
                }
                if (profile.CaptureStarted != 0 && profile.CaptureRemaining <= TimeSpan.Zero)
                    throw new TimeoutException($"{profile.Name} 取图预算已耗尽，已跳过本次触发");
                long singleWaitStarted = Stopwatch.GetTimestamp();
                if (software)
                {
                    _soft.Trigger(_device, _reuseStream);
                    if (token.IsCancellationRequested || batch.IsClosing) return Cancel();
                    destination = _soft.PrepareDestination();
                }

                progress?.Report(hardware
                    ? $"等待硬触发：{profile.TriggerSelector} / {profile.TriggerSource} / {profile.TriggerActivation}；点击停止退出"
                    : "正在等待图像");
                var result = ReadFrame(singleWaitStarted);
                if (result.IsCanceled) return Cancel();
                if (software) TraceSlowCapture(profile, result, requestedAt, acquiredAt, singleWaitStarted);
                if (preview) keepDevice = true;
                else if (!token.IsCancellationRequested)
                {
                    if (hardware && (batch.ManualRun || (batch.ExplicitConnection && !batch.ReuseFreeRunDevice)))
                        keepDevice = _manualHardwareCanRestart && StopAndClearBetweenShots();
                    else if (!software && profile.TriggerMode == "连续" && (batch.ManualRun || batch.ReuseFreeRunDevice || batch.ExplicitConnection))
                        keepDevice = StopAndClearBetweenShots();
                    else
                        keepDevice = _reuseStream;
                    if (batch.ExplicitConnection && !keepDevice) keepDevice = StopForFreshOpen();
                }
                if (token.IsCancellationRequested || (software && batch.IsClosing))
                {
                    result.Dispose();
                    return Cancel();
                }
                return result;
            }
            finally
            {
                try
                {
                    destination?.Dispose();
                    if (!keepDevice) Close();
                }
                finally { _gate.Release(); }
            }
        }

        private static void TraceSlowCapture(DeviceProfile profile, DeviceFrame first, long requested, long acquired, long trigger)
        {
            // 只记录慢采集，不给正常帧分配日志字符串，也不更改用户设置的超时。
            var elapsed = Stopwatch.GetElapsedTime(requested).TotalMilliseconds;
            if (elapsed < 500 || first.Timing is not { } t) return;
            static double Ms(long a, long b) => Stopwatch.GetElapsedTime(a, b).TotalMilliseconds;
            double wait = Ms(t.WaitStarted, t.BufferReady), copy = Ms(t.BufferReady, t.CopyFinished);
            foreach (var frame in first.AdditionalFrames)
                if (frame.Timing is { } next)
                {
                    wait += Ms(next.WaitStarted, next.BufferReady);
                    copy += Ms(next.BufferReady, next.CopyFinished);
                }
            Trace.TraceInformation($"海康 {profile.Name} ×{profile.HikBurstCount} 总计 {elapsed:F1} ms，锁等待 {Ms(requested, acquired):F1}，准备 {Ms(acquired, trigger):F1}，触发 {Ms(trigger, t.WaitStarted):F1}，取帧 {wait:F1}，复制 {copy:F1}");
        }

        private long ReadBurstCount()
        {
            Check(_device.Parameters.GetIntValue("AcquisitionBurstFrameCount", out var value),
                "读取 AcquisitionBurstFrameCount（请确认机型支持多帧触发）");
            return value.CurValue;
        }

        private void SetBurstCount(long value) =>
            Check(_device.Parameters.SetIntValue("AcquisitionBurstFrameCount", value),
                $"设置 AcquisitionBurstFrameCount={value}（请检查节点是否可写及帧数范围）");

        private void StopBurstStream()
        {
            if (!_grabbing) return;
            Check(_device.StreamGrabber.StopGrabbing(), "停止连拍取流");
            _soft.EndStream();
            _grabbing = false;
        }

        private void StartStream()
        {
            if (_grabbing) return;
            Check(_device.StreamGrabber.StartGrabbing(), "开始采集");
            _lastTimestamp = 0;
            _grabbing = true;
        }

        private bool ClearStreamBuffer()
        {
            try { return _device.StreamGrabber.ClearImageBuffer() == MvError.MV_OK; }
            catch (Exception error)
            {
                Trace.TraceWarning("海康取流缓存清理失败，将重新打开相机：" + error.Message);
                return false;
            }
        }

        // Keep an explicitly opened camera idle and reserve a fresh stream/device for the
        // next frame when the prior burst or driver queue cannot safely be reused.
        private bool StopForFreshOpen()
        {
            try
            {
                if (_grabbing && _device.StreamGrabber.StopGrabbing() != MvError.MV_OK) return false;
                _grabbing = false;
                _reopenBeforeFrame = true;
                return true;
            }
            catch (Exception error)
            {
                Trace.TraceWarning("海康无法停止旧的采集，将关闭相机：" + error.Message);
                return false;
            }
        }

        private bool StopAndClearBetweenShots()
        {
            try
            {
                var stream = _device.StreamGrabber;
                if (stream.StopGrabbing() != MvError.MV_OK) return false;
                _grabbing = false;
                if (_clearOnRestart) return true;
                var code = stream.ClearImageBuffer();
                // Some MVS devices permit ClearImageBuffer only while grabbing. For free run,
                // purge immediately after the next Start, before accepting any queued frame.
                _clearOnRestart = code == MvError.MV_E_CALLORDER && _settings.TriggerMode == "连续";
                return code == MvError.MV_OK || _clearOnRestart;
            }
            catch (Exception error)
            {
                Trace.TraceWarning("海康取流缓存重置失败，将关闭相机：" + error.Message);
                return false;
            }
        }

        private bool SameTriggerInputs(DeviceProfile profile) => _settings != null
            && _settings.LineScan == profile.LineScan && _settings.Strobe == profile.Strobe
            && _settings.TriggerMode == profile.TriggerMode && _settings.TriggerSelector == profile.TriggerSelector
            && _settings.TriggerSource == profile.TriggerSource && _settings.TriggerActivation == profile.TriggerActivation;

        private bool SameTriggerSettings(DeviceProfile profile) => SameTriggerInputs(profile)
            && _settings.ExposureUs == profile.ExposureUs && _settings.Gain == profile.Gain
            && _settings.Adjustments == profile.Adjustments;

        public void CloseIfOwned(CaptureBatch owner)
        {
            while (_owner == owner)
            {
                if (!_gate.Wait(HikFrameWait.PollIntervalMs)) continue;
                try { if (_owner == owner) Close(); }
                finally { _gate.Release(); }
                return;
            }
        }

        private void Close()
        {
            ReleaseDevice(_device, _opened, _grabbing, _settings?.Strobe, _temporaryTrigger);
            _temporaryTrigger = null;
            _device = null;
            _soft = null;
            _settings = null;
            _opened = _grabbing = _reuseStream = _manualHardwareCanRestart = _clearOnRestart = _reopenBeforeFrame = false;
            _owner = null;
        }
    }

    private static bool SingleFrameTrigger(IDevice device, string selector)
    {
        if (selector == "FrameStart") return true;
        if (selector != "FrameBurstStart") return false;
        // Clearing queued frames cannot discard a later frame still being exposed by the last burst.
        // Multi-frame bursts and models without a readable burst count use a fresh stream per command.
        try
        {
            return device.Parameters.GetIntValue("AcquisitionBurstFrameCount", out var burst) == MvError.MV_OK
                && burst?.CurValue == 1;
        }
        catch (MvException)
        {
            return false;
        }
    }

    // DHCP or a NIC change can invalidate either address. Verify identity before writing camera nodes.
    private static IDevice TryOpenByAddress(CameraAddress address, string serial)
    {
        IDevice device = null;
        var opened = false;
        try
        {
            device = DeviceFactory.CreateDeviceByIp(address.DeviceIp, address.InterfaceIp);
            opened = device != null && device.Open() == MvError.MV_OK;
            if (opened && device.Parameters.GetStringValue("DeviceSerialNumber", out var actual) == MvError.MV_OK
                && actual.CurValue == serial)
            {
                var verified = device;
                device = null;
                return verified;
            }
        }
        catch (MvException error)
        {
            Trace.TraceInformation("海康按地址连接失败，将重新枚举：" + error.Message);
        }
        finally
        {
            ReleaseDevice(device, opened, false);
        }
        return null;
    }

#if false // EI400H 已停用
    private static string ReadEnumNode(IDevice device, string key)
    {
        try { return device.Parameters.GetEnumValue(key, out var node) == MvError.MV_OK ? node?.CurEnumEntry?.Symbolic : null; }
        catch (MvException) { return null; }
    }

    private static long? ReadBurstCount(IDevice device)
    {
        try { return device.Parameters.GetIntValue("AcquisitionBurstFrameCount", out var node) == MvError.MV_OK ? node?.CurValue : null; }
        catch (MvException) { return null; }
    }

    private static void VerifyCurrentTrigger(IDevice device, DeviceProfile profile) =>
        Ei400CameraGuard.Verify(profile, key => ReadEnumNode(device, key), () => ReadBurstCount(device));
#endif

    private static bool ConfigureCamera(IDevice device, DeviceProfile profile, bool inspectOnlyOnMismatch)
    {
#if false // EI400H 已停用
        if (profile.KeepCameraParameters)
        {
            VerifyCurrentTrigger(device, profile);
            return true;
        }
#endif
        profile.Strobe.Validate(profile);
        if (device is IGigEDevice gige &&
            gige.GetOptimalPacketSize(out var packetSize) == MvError.MV_OK && packetSize > 0)
            Check(device.Parameters.SetIntValue("GevSCPSPacketSize", packetSize), "设置 GigE 包大小");

        if (!CameraTriggerManager.Apply(profile, name => ReadTriggerNode(device, name),
            (name, value) => Check(device.Parameters.SetEnumValueByString(name, value), $"设置 {name}={value}"),
            configureLine: true, number: key => ReadScanValue(device, key), inspectOnlyOnMismatch: inspectOnlyOnMismatch)) return false;

        bool Writable(string name) => device.Parameters.GetNodeAccessMode(name, out var mode) == MvError.MV_OK
            && mode == XmlAccessMode.RW;
        CameraAdjustments.Probe(profile, Writable, name => ReadTriggerNode(device, name));
        ApplyImagingSettings(device, profile, null);
        ConfigureStrobe(device.Parameters, profile);
        return true;
    }

    private static void ApplyImagingSettings(IDevice device, DeviceProfile profile, DeviceProfile previous)
    {
        var changes = profile.Adjustments.ChangesSince(previous?.Adjustments);
        changes.Apply((name, value) => SetEnum(device, name, value),
            (name, value) => Check(device.Parameters.SetFloatValue(name, (float)value), $"设置 {name}"),
            enabled =>
            {
                if (previous?.Adjustments.FrameRate is double oldRate && (oldRate > 0) == enabled) return;
                if (!enabled || (device.Parameters.GetNodeAccessMode("AcquisitionFrameRateEnable", out var access) == MvError.MV_OK &&
                    access == XmlAccessMode.RW))
                    Check(device.Parameters.SetBoolValue("AcquisitionFrameRateEnable", enabled), "设置帧率限制");
            });
        if (profile.ExposureUs > 0 && profile.Adjustments.ExposureAuto != "Continuous" &&
            (previous?.ExposureUs != profile.ExposureUs || previous?.Adjustments.ExposureAuto == "Continuous"))
        {
            DisableAutoIfActive(device, "ExposureAuto");
            Check(device.Parameters.SetFloatValue("ExposureTime", (float)profile.ExposureUs), "设置曝光时间");
        }
        if (profile.Gain is { } gain && profile.Adjustments.GainAuto != "Continuous" &&
            (previous?.Gain != gain || previous?.Adjustments.GainAuto == "Continuous"))
        {
            DisableAutoIfActive(device, "GainAuto");
            Check(device.Parameters.SetFloatValue("Gain", (float)gain), "设置增益");
        }
    }
    private static void DisableAutoIfActive(IDevice device, string node)
    {
        if (device.Parameters.GetEnumValue(node, out var current) == MvError.MV_OK
            && current.CurEnumEntry.Symbolic != "Off")
            SetEnum(device, node, "Off");
    }

    private static ScanValue ReadScanValue(IDevice device, string key)
    {
        var api = device.Parameters;
        var result = api.GetNodeAccessMode(key, out var mode);
        if (result == MvError.MV_E_GC_NODE_NOT_FOUND) return null;
        Check(result, $"读取 {key} 权限");
        if (mode == XmlAccessMode.NI) return null;
        bool writable = mode == XmlAccessMode.RW;
        if (key == "AcquisitionBurstFrameCount" && !writable && mode != XmlAccessMode.RO) return null;
        if (key == "AcquisitionLineRateEnable")
        {
            Check(api.GetBoolValue(key, out var enabled), $"读取 {key}");
            return new(enabled ? 1 : 0, writable, v => Check(api.SetBoolValue(key, v != 0), $"写入 {key}"));
        }
        if (key.StartsWith("AcquisitionLineRate") && api.GetFloatValue(key, out var rate) == MvError.MV_OK)
            return new(rate.CurValue, writable, v => Check(api.SetFloatValue(key, (float)v), $"写入 {key}={v}"));
        Check(api.GetIntValue(key, out var value), $"读取 {key}");
        return new(value.CurValue, writable, v =>
        {
            if (v != Math.Truncate(v)) throw new ArgumentException($"{key} 必须为整数");
            Check(api.SetIntValue(key, checked((long)v)), $"写入 {key}={v}");
        });
    }

    private static TriggerNode ReadTriggerNode(IDevice device, string name)
    {
        var code = device.Parameters.GetNodeAccessMode(name, out var access);
        if (code == MvError.MV_E_GC_NODE_NOT_FOUND) return null;
        Check(code, $"读取 {name} 权限");
        if (access == XmlAccessMode.NI) return null;
        if (access is not (XmlAccessMode.RO or XmlAccessMode.RW))
            throw new IOException($"海康 {name} 当前不可读（{access}），无法验证设置");
        Check(device.Parameters.GetEnumValue(name, out var node), $"读取 {name}");
        var current = node?.CurEnumEntry?.Symbolic;
        if (string.IsNullOrEmpty(current)) throw new IOException($"海康 {name} 未返回当前值");
        return new(current, access == XmlAccessMode.RW, (node.SupportEnumEntries ?? [])
            .Select(entry => entry?.Symbolic).Where(v => !string.IsNullOrEmpty(v)).ToArray());
    }

    /// <summary>设置失败时附带该相机实际支持的枚举项，便于修正机型相关配置。</summary>
    private static void SetEnum(IDevice device, string node, string value)
    {
        var code = device.Parameters.SetEnumValueByString(node, value);
        if (code == MvError.MV_OK)
            return;

        var choices = device.Parameters.GetEnumValue(node, out var current) == MvError.MV_OK
            ? string.Join(", ", current.SupportEnumEntries.Select(entry => entry.Symbolic))
            : "节点当前不可读或此机型不提供该节点";
        throw new IOException($"海康设置 {node}={value} 失败：0x{code:X8}；相机可用值：{choices}");
    }

    /// <summary>保留原尺寸和单色位深。交付的 Mat 自有像素内存，取流缓存可立即归还 SDK。</summary>
    private static DeviceFrame CopyImage(IDevice device, IImage image, Mat prepared = null)
    {
        var source = image.PixelDataPtr;
        if (source == IntPtr.Zero || image.Width == 0 || image.Height == 0 || image.ImageSize == 0)
            throw new InvalidDataException("海康返回了空像素缓存或无效的图像尺寸。");

        int width = checked((int)image.Width), height = checked((int)image.Height);
        var destination = image.PixelType switch
        {
            MvGvspPixelType.PixelType_Gvsp_Mono8 or MvGvspPixelType.PixelType_Gvsp_Mono16
                or MvGvspPixelType.PixelType_Gvsp_BGR8_Packed => image.PixelType,
            _ when image.PixelType.ToString().Contains("Mono", StringComparison.Ordinal) => MvGvspPixelType.PixelType_Gvsp_Mono16,
            _ => MvGvspPixelType.PixelType_Gvsp_BGR8_Packed
        };
        var (type, bytesPerPixel) = destination switch
        {
            MvGvspPixelType.PixelType_Gvsp_Mono8 => (MatType.CV_8UC1, 1),
            MvGvspPixelType.PixelType_Gvsp_Mono16 => (MatType.CV_16UC1, 2),
            _ => (MatType.CV_8UC3, 3)
        };
        long rowBytes = (long)width * bytesPerPixel;
        ulong pixelBytes = checked((ulong)rowBytes * (ulong)height);
        if (destination == image.PixelType)
        {
            if (image.ImageSize < pixelBytes)
                throw new InvalidDataException("海康原始像素缓存长度小于图像所需字节数。");
            using var view = Mat.FromPixelData(height, width, type, source, rowBytes);
            if (prepared != null && prepared.Width == width && prepared.Height == height && prepared.Type() == type)
            {
                SoftTriggerSession.FillMono8(prepared, view);
                return new DeviceFrame { Image = prepared };
            }
            return new DeviceFrame { Image = view.Clone() };
        }

        var sourceInfo = new ImageInfo
        {
            Width = image.Width, Height = image.Height, PixelType = image.PixelType, ImageSize = image.ImageSize
        };
        var converted = new Mat(height, width, type);
        try
        {
            // MVS writes packed rows with no stride argument. A newly allocated 2D Mat has that layout.
            if (converted.Step() != rowBytes)
                throw new InvalidDataException("海康转换目标图像的行距与紧凑像素格式不符。");
            Check(device.PixelTypeConverter.ConvertPixelType(source, sourceInfo, converted.Data, pixelBytes,
                destination, out var result), "转换像素格式");
            if (result == null || result.Width != image.Width || result.Height != image.Height ||
                result.PixelType != destination || result.ImageSize != pixelBytes)
                throw new InvalidDataException("海康转换结果的尺寸、格式或字节数不符合目标图像。");
            return new DeviceFrame { Image = converted };
        }
        catch
        {
            converted.Dispose();
            throw;
        }
    }

    /// <summary>即使某一步清理失败也继续关闭其他资源；清理诊断不会覆盖原始采集异常或正常停止。</summary>
    private static void ReleaseDevice(IDevice device, bool opened, bool grabbing, HikStrobeSettings strobe = null,
        ManualCameraTrigger temporaryTrigger = null)
    {
        if (device == null)
            return;
        void Cleanup(Action action)
        {
            try { action(); }
            catch (Exception error) { Trace.TraceWarning("海康资源清理：" + error.Message); }
        }
        if (grabbing)
            Cleanup(() =>
            {
                Check(device.StreamGrabber.StopGrabbing(), "停止取流");
                grabbing = false;
            });
        if (!grabbing && opened && temporaryTrigger != null)
            Cleanup(temporaryTrigger.Restore);
        if (opened && strobe?.Mode == HikStrobeSettings.On)
            Cleanup(() => DisableStrobe(device.Parameters, strobe.Line));
        if (opened)
            Cleanup(() => Check(device.Close(), "关闭相机"));
        Cleanup(device.Dispose);
    }
#else
    private static IReadOnlyList<HikCameraInfo> EnumerateCore()
        => throw new InvalidOperationException("此构建未找到海康 MVS SDK，请安装 SDK 后重新编译或使用 SDK 适配器。");

    internal sealed class CaptureBatch : IDisposable
    {
        internal bool ExplicitConnection { get; init; }
        internal Action<CaptureBatch> ConnectionFailed { get; init; }
        internal T UseLines<T>(DeviceProfile profile, Func<CameraLines, T> action, CancellationToken token)
            => throw new InvalidOperationException("此构建未包含海康 MVS SDK");
        internal bool IsCameraConnected => false;
        internal bool IsManualStandby => false;
        internal void EndManualStandby() { }
        internal DeviceFrame CaptureManual(DeviceProfile profile, CancellationToken token) => Capture(profile, token, null);
        internal bool HasConnectedCamera(DeviceProfile profile) => false;
        internal void EndExplicitCycle() { }
        internal DeviceFrame Connect(DeviceProfile profile, CancellationToken token)
            => Capture(profile, token, null);
        internal bool ReuseFreeRunDevice { get; set; }
        internal bool ManualRun { get; set; }
        internal bool CanRetainForManualRun => false;
        internal DeviceFrame CapturePreview(DeviceProfile profile, CancellationToken token) => Capture(profile, token, null);
        internal DeviceFrame Capture(DeviceProfile profile, CancellationToken token, IProgress<string> progress, bool prepareOnly = false)
            => token.IsCancellationRequested ? DeviceFrame.Canceled()
                : throw new InvalidOperationException("此构建未包含海康 MVS SDK 接口。");
        public void Dispose() { }
    }
#endif
}

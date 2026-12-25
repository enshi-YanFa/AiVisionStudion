using System.Diagnostics;
using System.IO;
using OpenCvSharp;
#if OPT_SCICAM
using System.Runtime.InteropServices;
using SciCamera.Net;
using Pixel = SciCamera.Net.SciCam.SciCamPixelType;
#endif

namespace AiVisionStudio.Services;

internal sealed record AreaCameraInfo(string Serial, string Model, string Address, string HardwareId = null, int Index = -1, OptNetwork Network = null)
{
    public string DisplayName => string.Join(" · ", new[] { Model,
        string.IsNullOrWhiteSpace(Serial) && Index >= 0 ? $"索引 {Index}" : Serial, Address,
        Network?.Mismatch == true ? $"网段不匹配（本机 {Network.Local}）" : null }.Where(s => !string.IsNullOrWhiteSpace(s)));
}

/// <summary>每台奥普特面阵相机独占一个句柄。串行操作同一设备，不阻塞其他相机等待触发。</summary>
internal sealed partial class OptCameraSession : IDisposable
{
    internal OptCameraStatus Status { get; init; } = new();
    internal Action<string> Warning { get; init; }
    internal string CleanupError { get; private set; }
#if OPT_SCICAM
    static OptCameraSession()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "Drivers", "OPT");
        var sdk = Path.Combine(directory, "SciCamSDK.dll");
        if (!File.Exists(sdk)) return; // Support workstations with a system-installed SDK.

        var assembly = typeof(SciCam).Assembly;
        var native = new Lazy<IntPtr>(() => NativeLibrary.Load(sdk, assembly,
            DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32));
        NativeLibrary.SetDllImportResolver(assembly, (name, _, _) =>
            name.Equals("SciCamSDK.dll", StringComparison.OrdinalIgnoreCase) ? native.Value : IntPtr.Zero);
    }

    private const SciCam.SciCamDeviceXmlType Camera = SciCam.SciCamDeviceXmlType.SciCam_DeviceXml_Camera;
    private static readonly object DiscoveryGate = new();
    private static Lazy<SciCam.SCI_DEVICE_INFO[]> _discovery;
    private readonly object _gate = new();
    private SciCam _camera;
    private OptCameraLease _lease;
    private DeviceProfile _configured;
    private volatile DeviceProfile _connection;
    private volatile bool _disposed;

    // UI 和重连监视器只读取快照，SDK 查询始终在后台执行。
    internal DeviceProfile Connection => !_disposed && Status.Link is { Offline: false } ? _connection : null;
    private System.Threading.Timer _poll;
    private int _probeErrors;

    private void PollConnection(object tag)
    {
        if (_disposed || !Monitor.TryEnter(_gate)) return;
        try
        {
            if (_disposed || tag is not OptCameraLink link || Status.Link != link || link.Offline) return;
            try { IsOnline(); _probeErrors = 0; }
            catch (Exception error)
            {
                if (++_probeErrors < 2) return;
                Status.Error = $"连续查询相机连接失败：{error.Message}";
                link.Offline = true;
            }
        }
        finally { Monitor.Exit(_gate); }
    }

    private bool IsOnline()
    {
        if (Status.Link is not { } link || link.Offline || _camera == null) return false;
        if (!_camera.IsDeviceOpen()) link.Offline = true;
        return !link.Offline;
    }

    private static void Check(uint result, string operation)
    {
        if (result == SciCam.SCI_CAMERA_OK) return;
        string message = $"奥普特{operation}失败（0x{result:X8}）";
        if (result is SciCam.SCI_ERR_CAMERA_OFFLINE or SciCam.SCI_ERR_CAMERA_ROMOVED or
            SciCam.SCI_ERR_CAMERA_NOT_OPEN or SciCam.SCI_ERR_CAMERA_NOT_FOUND)
            throw new DeviceDisconnectedException(message);
        throw new IOException(message);
    }

    private static SciCam.SCI_DEVICE_INFO[] Discover()
    {
        // 并发打开多台相机时共用正在执行的枚举，下一次搜索仍重新检测插拔。
        Lazy<SciCam.SCI_DEVICE_INFO[]> search;
        lock (DiscoveryGate)
            search = _discovery ??= new(DiscoverCore);
        try { return search.Value; }
        finally
        {
            lock (DiscoveryGate)
                if (ReferenceEquals(_discovery, search)) _discovery = null;
        }
    }

    private static SciCam.SCI_DEVICE_INFO[] DiscoverCore()
    {
        try
        {
            var list = new SciCam.SCI_DEVICE_INFO_LIST();
            const uint transports = (uint)(SciCam.SciCamTLType.SciCam_TLType_Gige | SciCam.SciCamTLType.SciCam_TLType_Usb3);
            Check(SciCam.DiscoveryDevices(ref list, transports), "搜索 GigE / USB3 相机");
            return list.count == 0 ? [] : list.pDevInfo[..checked((int)list.count)];
        }
        catch (Exception error) when (error.GetBaseException() is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            throw new InvalidOperationException("请安装或修复奥普特 OPT Camera Viewer x64 运行库及相机驱动，重启程序后再搜索。", error);
        }
    }

    private static AreaCameraInfo Describe(SciCam.SCI_DEVICE_INFO device)
    {
        if (device.tlType == SciCam.SciCamTLType.SciCam_TLType_Gige)
        {
            var gige = (SciCam.SCI_DEVICE_GIGE_INFO)SciCam.ByteToStruct(device.info.gigeInfo, typeof(SciCam.SCI_DEVICE_GIGE_INFO));
            var mac = gige.mac?.Any(b => b != 0) == true ? "MAC " + Convert.ToHexString(gige.mac) : null;
            var network = new OptNetwork(gige.ip, gige.mask, gige.adapterIp, gige.adapterMask);
            return new(gige.serialNumber?.Trim(), gige.modelName, network.Address, mac, Network: network);
        }
        var usb = (SciCam.SCI_DEVICE_USB3_INFO)SciCam.ByteToStruct(device.info.usb3Info, typeof(SciCam.SCI_DEVICE_USB3_INFO));
        return new(usb.serialNumber?.Trim(), usb.modelName, "USB3",
            string.IsNullOrWhiteSpace(usb.guid) ? null : "USB " + usb.guid.Trim());
    }

    internal static IReadOnlyList<AreaCameraInfo> Enumerate() =>
        Discover().Select((device, index) => Describe(device) with { Index = index }).ToArray();

    private void Open(DeviceProfile profile, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_camera != null && DeviceRuntime.SameAreaCamera(_configured, profile))
        {
            // 待命流已有离线事件和定时探测，下面还会读取触发就绪信号。避免逐张争用 SDK 取流锁。
            if (Status.Link?.Offline != false || _singleFrames == null && !IsOnline())
                throw new DeviceDisconnectedException("奥普特相机已掉线");
            return;
        }
        Close();
        Status.Begin(profile);
        var devices = Discover();
        token.ThrowIfCancellationRequested();
        string serial = string.IsNullOrWhiteSpace(profile.SerialNumber) ? Status.Serial : profile.SerialNumber.Trim();
        var index = !string.IsNullOrEmpty(serial)
            ? Array.FindIndex(devices, d => string.Equals(Describe(d).Serial, serial, StringComparison.OrdinalIgnoreCase))
            : Status.HardwareId != null
                ? Array.FindIndex(devices, d => string.Equals(Describe(d).HardwareId, Status.HardwareId, StringComparison.OrdinalIgnoreCase))
                : profile.CameraIndex;
        if (index < 0 || index >= devices.Length)
            throw new DeviceDisconnectedException($"未找到奥普特相机（{(string.IsNullOrEmpty(serial) ? $"索引 {index}" : $"序列号 {serial}")}），共发现 {devices.Length} 台。");

        ObjectDisposedException.ThrowIf(_disposed, this);
        var info = devices[index];
        // 即使配置只写了索引，也按本次枚举得到的实际序列号检查占用。
        var actual = Describe(info);
        _network = actual.Network;
        Status.Adapter = _network?.Local;
        Status.Detail = actual.DisplayName;
        _lease = new OptCameraLease(profile.Name, actual.Serial, index, Warning, actual.HardwareId);
        CleanupError = null;
        var camera = new SciCam();
        Check(camera.CreateDevice(ref info), "创建设备");
        _lease.DeleteDevice = camera.DeleteDevice;
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        Check(camera.OpenDevice(), _network?.Mismatch == true
            ? $"打开相机（相机 {_network.Address} 与网卡 {_network.Local} 网段不匹配）"
            : "打开相机（请确认 OPT Camera Viewer 已释放设备）");
        _lease.CloseDevice = camera.CloseDevice;
        _camera = camera;
        Status.Serial = actual.Serial;
        Status.HardwareId = actual.HardwareId;
        Status.Link = new OptCameraLink();
        RegisterEvents(false);
        _probeErrors = 0;
        _poll = new System.Threading.Timer(PollConnection, Status.Link, 1500, 1500);
    }

    private void SetEnum(string name, string value) =>
        Check(_camera.SetEnumValueByStringEx(Camera, name, value), $"设置 {name} = {value}");

    private bool Writable(string name)
    {
        var mode = SciCam.SciCamNodeAccessMode.SciCam_NodeAccessMode_Unknown;
        return _camera.GetNodeAccessModeEx(Camera, name, ref mode) == SciCam.SCI_CAMERA_OK &&
            mode is SciCam.SciCamNodeAccessMode.SciCam_NodeAccessMode_RW or SciCam.SciCamNodeAccessMode.SciCam_NodeAccessMode_WO;
    }

    private void SetNumber(double value, params string[] names)
    {
        foreach (var name in names)
        {
            if (!Writable(name)) continue;
            var result = _camera.SetFloatValueEx(Camera, name, value);
            if (result != SciCam.SCI_CAMERA_OK && value == Math.Truncate(value))
                result = _camera.SetIntValueEx(Camera, name, checked((long)value));
            Check(result, $"设置 {name} = {value}");
            return;
        }
        throw new IOException($"奥普特相机没有可写的 {names[0]} 节点");
    }

    private void Configure(DeviceProfile profile)
    {
        if (!_lease.Stop()) throw new IOException(_lease.LastError);
        if (profile.KeepCameraParameters)
            Ei400CameraGuard.Verify(profile, EnumValue);
        else
            ApplyCameraParameters(profile);
        // 仅配置本进程的 SDK 收帧策略。保留相机参数时不触碰设备节点。
        Check(_camera.SetGrabTimeout(50), "设置取帧轮询时间");
        Check(_camera.SetGrabStrategy(profile.TriggerMode == "连续"
            ? SciCam.SciCamGrabStrategy.SciCam_GrabStrategy_Latest
            : SciCam.SciCamGrabStrategy.SciCam_GrabStrategy_OneByOne), "设置取帧策略");
        _configured = profile;
    }

    private void ApplyCameraParameters(DeviceProfile profile)
    {
        if (_configured == null || _configured.OptPacketSize != profile.OptPacketSize ||
            _configured.KeepCameraParameters || _configured.OptPacketDelay != profile.OptPacketDelay) ConfigureNetwork(profile);
        if (Writable("AcquisitionMode")) SetEnum("AcquisitionMode", "Continuous");
        // 部分机型只有 FrameStart，没有可写的 TriggerSelector。
        if (profile.TriggerSelector != "FrameStart" || Writable("TriggerSelector"))
            SetEnum("TriggerSelector", profile.TriggerSelector);
        SetEnum("TriggerMode", profile.TriggerMode == "连续" ? "Off" : "On");
        if (profile.TriggerMode != "连续")
            SetEnum("TriggerSource", profile.TriggerMode == "软触发" ? "Software" : profile.TriggerSource);
        if (profile.TriggerMode == "硬触发") SetEnum("TriggerActivation", profile.TriggerActivation);
        if (profile.ExposureUs > 0)
        {
            if (Writable("ExposureAuto")) SetEnum("ExposureAuto", "Off");
            SetNumber(profile.ExposureUs, "ExposureTime", "ExposureTimeAbs", "ExposureTimeRaw");
        }
        if (profile.Gain is { } gain)
        {
            if (Writable("GainAuto")) SetEnum("GainAuto", "Off");
            SetNumber(gain, "Gain", "GainRaw");
        }
    }

    internal bool Connect(DeviceProfile profile, CancellationToken token)
    {
        lock (_gate)
        {
            if (token.IsCancellationRequested) return false;
            try
            {
                if (_camera != null && !IsOnline()) Close();
                EnsureConfigured(profile, token, recheck: true);
                _connection = profile;
                Status.State = _singleFrames != null ? "软触发待命" : _lease.Streaming ? "取流中" : "已连接";
                return true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { Close(); return false; }
            catch (Exception error) { Close(error); throw; }
        }
    }

    private void EnsureConfigured(DeviceProfile profile, CancellationToken token, bool recheck = false)
    {
        token.ThrowIfCancellationRequested();
        Ei400CameraGuard.Validate(profile, true);
        Open(profile, token);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_configured == null || !DeviceRuntime.SameAreaConfiguration(_configured, profile))
        {
            EndManualStandby();
            Configure(profile);
        }
        else if (recheck && profile.KeepCameraParameters)
            Ei400CameraGuard.Verify(profile, EnumValue);
        if (Status.Link.Offline) throw new DeviceDisconnectedException("奥普特相机配置期间掉线");
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    internal void Prepare(DeviceProfile profile, CancellationToken token, bool manual = false, bool queueStart = false)
    {
        lock (_gate)
        {
            try
            {
                EnsureConfigured(profile, token, recheck: queueStart);
                if (manual) ArmSingleFrame(profile);
                else EndManualStandby();
                if (_lease.Streaming)
                {
                    if (queueStart) Check(_camera.ClearPayloadBuffer(), "清除队列启动前的旧图");
                    return;
                }
                Check(_camera.StartGrabbing(), "开始取流");
                _lease.StopGrabbing = _camera.StopGrabbing;
                if (_singleFrames != null || queueStart) Check(_camera.ClearPayloadBuffer(), "清除切换模式前的缓存");
                RegisterEvents(true);
                Status.State = "取流中";
            }
            catch (Exception error)
            {
                bool offline = Status.Link?.Offline == true;
                Close(error);
                if (offline && error is not OperationCanceledException) throw new DeviceDisconnectedException(error.Message);
                throw;
            }
        }
    }

    internal DeviceFrame Capture(DeviceProfile profile, CancellationToken token, bool manual = false)
    {
        while (!Monitor.TryEnter(_gate, 50))
            if (token.IsCancellationRequested || _disposed) return DeviceFrame.Canceled();
        Mat destination = null;
        try
        {
            if (token.IsCancellationRequested || _disposed) return DeviceFrame.Canceled();
            try
            {
                Prepare(profile, token, manual);
                Status.State = profile.TriggerMode == "硬触发" ? "等待硬触发" : "采集中";
                if (Status.Link.Offline) throw new DeviceDisconnectedException("奥普特相机已掉线");
                if (_singleFrames != null) WaitForTriggerReady(profile.TimeoutMs, token);
                var started = Stopwatch.GetTimestamp();
                if (_singleFrames != null || profile.TriggerMode == "软触发")
                {
                    if (_singleFrames == null) Check(_camera.ClearPayloadBuffer(), "清除上次触发缓存");
                    token.ThrowIfCancellationRequested();
                    _singleFrames?.Begin();
                    Check(_camera.SetCommandValueEx(Camera, "TriggerSoftware"), "发送软触发");
                    if (_singleFrames != null)
                    {
                        // SDK 的归还动作会阻塞下一条触发命令。在本次新帧传输期间完成归还和内存准备。
                        if (!_lease.ReturnBuffer()) throw new IOException(_lease.LastError);
                        token.ThrowIfCancellationRequested();
                        VerifySingleFrame(profile);
                        if (_bayerWidth > 0) destination = new Mat(_bayerHeight, _bayerWidth, MatType.CV_8UC3, Scalar.Black);
                    }
                }
                while (!token.IsCancellationRequested && !_disposed)
                {
                    var payload = IntPtr.Zero;
                    uint result = _camera.Grab(ref payload);
                    if (result == SciCam.SCI_ERR_CAMERA_GRAB_TIMEOUT)
                    {
                        if (!IsOnline()) throw new DeviceDisconnectedException("奥普特相机已断开");
                        if (profile.TriggerMode != "硬触发" && Stopwatch.GetElapsedTime(started).TotalMilliseconds >= profile.TimeoutMs)
                            throw new TimeoutException($"奥普特等待图像超时（{profile.TimeoutMs} ms），请检查触发、曝光和传输设置。");
                        continue;
                    }
                    Check(result, "取图");
                    long ready = Stopwatch.GetTimestamp();
                    ulong frameId = 0, deviceTimestamp = 0;
                    var image = _lease.CopyPayload(payload, source =>
                    {
                        if (_singleFrames != null && Stopwatch.GetElapsedTime(started, ready).TotalMilliseconds >= profile.TimeoutMs)
                            throw new TimeoutException($"奥普特软触发超时（{profile.TimeoutMs} ms），已丢弃迟到帧。");
                        return ReadImage(source, destination, out frameId, out deviceTimestamp);
                    }, _camera.FreePayload, _singleFrames != null && _multipleBuffers);
                    if (ReferenceEquals(image, destination)) destination = null;
                    if (Status.Link.Offline)
                    {
                        image.Dispose();
                        throw new DeviceDisconnectedException("奥普特相机掉线，本帧已丢弃");
                    }
                    if (!token.IsCancellationRequested && !_disposed)
                    {
                        if (manual) _connection = profile;
                        Status.State = _singleFrames == null ? "取流中" : "软触发待命";
                        return new DeviceFrame { Image = image, FrameId = frameId, DeviceTimestamp = deviceTimestamp,
                            Timing = new(started, ready, Stopwatch.GetTimestamp()) };
                    }
                    image.Dispose();
                    break;
                }
                if (_singleFrames != null) Close();
                else StopStream();
                return DeviceFrame.Canceled();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (_singleFrames != null) Close();
                else StopStream();
                return DeviceFrame.Canceled();
            }
            catch (Exception error)
            {
                if (_lease == null) throw;
                bool offline = Status.Link?.Offline == true;
                if (!offline && _camera != null)
                {
                    try { offline = !IsOnline(); }
                    catch (Exception probe) { Trace.TraceWarning(probe.Message); }
                }
                Close(error);
                if (offline && error is not DeviceDisconnectedException)
                    throw new DeviceDisconnectedException("奥普特采集期间掉线：" + error.Message);
                throw;
            }
        }
        finally
        {
            destination?.Dispose();
            Monitor.Exit(_gate);
        }
    }

    private Mat ReadImage(IntPtr payload, Mat prepared, out ulong frameId, out ulong deviceTimestamp)
    {
        var frame = new SciCam.SCI_CAM_PAYLOAD_ATTRIBUTE();
        Check(SciCam.PayloadGetAttribute(payload, ref frame), "读取帧信息");
        frameId = frame.frameID;
        deviceTimestamp = frame.timeStamp;
        RecordFrame(payload, frame);
        if (!frame.isComplete || frame.payloadMode != SciCam.SciCamPayloadMode.SciCam_PayloadMode_2D)
            throw new InvalidDataException($"奥普特第 {frame.frameID} 帧不完整或非二维图像");
        _singleFrames?.Accept(frame.frameID, frame.timeStamp);
        IntPtr source = IntPtr.Zero;
        Check(SciCam.PayloadGetImage(payload, ref source), "获取图像数据");
        return CopyImage(frame.imgAttr, source, prepared);
    }

    // SDK 缓冲区只在 FreePayload 前有效。返回独立的灰度或 OpenCV BGR 图像。
    internal static Mat CopyImage(SciCam.SCI_CAM_IMAGE_ATTRIBUTE attr, IntPtr source) => CopyImage(attr, source, null);

    private static Mat CopyImage(SciCam.SCI_CAM_IMAGE_ATTRIBUTE attr, IntPtr source, Mat prepared)
    {
        int width = checked((int)attr.width), height = checked((int)attr.height);
        if (source == IntPtr.Zero || width == 0 || height == 0)
            throw new InvalidDataException("奥普特相机返回空图像");
        if (attr.pixelType is Pixel.Mono8 or Pixel.BGR8 or Pixel.RGB8)
        {
            bool mono8 = attr.pixelType == Pixel.Mono8;
            var step = checked((long)width * (mono8 ? 1 : 3) + (long)attr.paddingX);
            using var view = Mat.FromPixelData(height, width, mono8 ? MatType.CV_8UC1 : MatType.CV_8UC3, source, step);
            return attr.pixelType == Pixel.RGB8 ? view.CvtColor(ColorConversionCodes.RGB2BGR) : view.Clone();
        }

        bool mono = attr.pixelType.ToString().StartsWith("Mono", StringComparison.Ordinal);
        // 直接写到 OpenCV 的 BGR 缓冲区，省去整幅彩色图的原地换序及其临时副本。
        bool bayer8 = attr.pixelType is Pixel.BayerRG8 or Pixel.BayerGR8 or Pixel.BayerGB8 or Pixel.BayerBG8;
        var target = mono ? Pixel.Mono8 : bayer8 ? Pixel.BGR8 : Pixel.RGB8;
        long bytes = 0;
        var result = SciCam.PayloadConvertImageEx(ref attr, source, target, IntPtr.Zero, ref bytes, true, 0);
        if (result != SciCam.SCI_CAMERA_OK && target == Pixel.BGR8)
        {
            target = Pixel.RGB8;
            bytes = 0;
            result = SciCam.PayloadConvertImageEx(ref attr, source, target, IntPtr.Zero, ref bytes, true, 0);
        }
        Check(result, $"查询像素转换大小 {attr.pixelType}");
        long expected = checked((long)width * height * (mono ? 1 : 3));
        if (bytes != expected) throw new InvalidDataException($"奥普特图像转换长度异常：{bytes} / {expected}");
        var output = prepared != null && bayer8 && prepared.Width == width && prepared.Height == height
            ? prepared : new Mat(height, width, mono ? MatType.CV_8UC1 : MatType.CV_8UC3);
        try
        {
            int bands = target == Pixel.BGR8 && attr.paddingX == 0 && attr.paddingY == 0 &&
                attr.offsetX == 0 && attr.offsetY == 0 && width % 2 == 0 && height % 2 == 0 && expected <= int.MaxValue
                ? Math.Min(Math.Min(8, Environment.ProcessorCount / 2), Math.Min(height / 64, width * height / (2 * 1024 * 1024)))
                : 0;
            if (bands > 1) ConvertBayerBands(attr, source, output, bands);
            else ConvertPixels(attr, source, target, output.Data, expected);
            if (target == Pixel.RGB8) Cv2.CvtColor(output, output, ColorConversionCodes.RGB2BGR);
            return output;
        }
        catch { output.Dispose(); throw; }
    }

    private static void ConvertPixels(SciCam.SCI_CAM_IMAGE_ATTRIBUTE attr, IntPtr source, Pixel target,
        IntPtr output, long expected)
    {
        long bytes = expected;
        Check(SciCam.PayloadConvertImageEx(ref attr, source, target, output, ref bytes, true, 0),
            $"转换像素格式 {attr.pixelType}");
        if (bytes != expected) throw new InvalidDataException("奥普特像素转换结果不完整");
    }

    private static void ConvertBayerBands(SciCam.SCI_CAM_IMAGE_ATTRIBUTE attr, IntPtr source, Mat output, int count)
    {
        int width = output.Width, height = output.Height, stride = width * 3;
        // 偶数行起点保持 Bayer 相位。各段直接写入独立区域，全部完成后才归还 SDK 帧。
        int Row(int i) => (int)((long)(height / 2) * i / count) * 2;
        void Convert(int first, int rows, IntPtr destination)
        {
            var part = attr;
            part.height = (ulong)rows;
            ConvertPixels(part, source + first * width, Pixel.BGR8, destination, rows * stride);
        }
        Parallel.For(0, count, i =>
        {
            int first = Row(i);
            Convert(first, Row(i + 1) - first, output.Ptr(first));
        });
        // SDK 会特殊处理图像首尾行。用交界处真实的上下文重新插值，避免分段边缘色差。
        using var border = new Mat(16, width, MatType.CV_8UC3);
        for (int i = 1; i < count; i++)
        {
            int middle = Row(i);
            Convert(middle - 8, 16, border.Data);
            border.AsSpan<byte>().Slice(4 * stride, 8 * stride).CopyTo(output.AsSpan<byte>()[((middle - 4) * stride)..]);
        }
    }

    internal void StopStream()
    {
        lock (_gate)
        {
            if (_lease == null) return;
            if (!_lease.Stop()) Close(new IOException(_lease.LastError));
            else Status.State = "已连接";
        }
    }

    private void Close(Exception error = null)
    {
        var lease = _lease;
        var link = Status.Link;
        bool wasStreaming = lease?.Streaming == true;
        _poll?.Dispose();
        _poll = null;
        if (_singleFrames != null || _temporaryTrigger != null)
        {
            try
            {
                lease?.Stop();
                // 停流失败时不能把运行中的相机切到自由曝光。归还图像失败仍应尝试恢复参数。
                if (lease?.StopFailed == true) throw new IOException(lease.LastError);
                RestoreTrigger();
            }
            catch (Exception restoreError)
            {
                CleanupError = "奥普特恢复触发设置失败：" + restoreError.Message;
                Trace.TraceWarning(CleanupError);
                try { Warning?.Invoke(CleanupError); }
                catch (Exception warning) { Trace.TraceWarning(warning.Message); }
            }
            _temporaryTrigger = null;
            _singleFrames = null;
        }
        if (error is DeviceDisconnectedException || link?.Offline == true) Status.State = "已离线";
        else if (error != null && error is not OperationCanceledException)
            Status.State = wasStreaming ? "采集异常" : "连接失败";
        else if (lease != null || Status.State is "连接中" or "重连中") Status.State = "未连接";
        if (error != null && error is not OperationCanceledException) Status.Error = error.Message;
        link?.Dispose();
        Status.Link = null;
        _registered = false;
        _network = null;
        _lease = null;
        _connection = null;
        _camera = null;
        _configured = null;
        if (lease == null) return;
        lease.Dispose();
        CleanupError ??= lease.LastError;
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_gate) Close();
    }
#else
    private static Exception MissingSdk() => new InvalidOperationException(
        "此构建未找到奥普特 SDK，请安装 OPT Camera Viewer 后重新编译，或通过 OptSdkRoot 指定 SDK 的 Development\\Windows 目录。");
    internal DeviceProfile Connection => null;
    internal static IReadOnlyList<AreaCameraInfo> Enumerate() => throw MissingSdk();
    internal bool Connect(DeviceProfile profile, CancellationToken token) => throw MissingSdk();
    internal void Prepare(DeviceProfile profile, CancellationToken token, bool manual = false, bool queueStart = false) => throw MissingSdk();
    internal DeviceFrame Capture(DeviceProfile profile, CancellationToken token, bool manual = false) => throw MissingSdk();
    internal void StopStream() { }
    public void Dispose() { }
#endif
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;

namespace AiVisionStudio.Services;

/// <summary>深视设备会话。临时设置不写掉电存储，退出时恢复修改过的参数。</summary>
internal sealed partial class SsznNativeSession(string sdkPath) : ISsznContinuousSession, ISsznParameterSession
{
    private static readonly ConcurrentDictionary<int, SsznNativeSession> Active = new();

    private readonly object _callbackGate = new();
    private SsznBatchSettings _batchSettings;
    private SsznNativeApi _api;
    private DeviceProfile _profile;
    private bool _opened, _started, _starting, _accepting, _disposed, _claimed;
    private int _expectedRows;
    private SsznScanAssembler _scan;
    // The SDK owns its buffers only until the callback returns. Our copies are
    // consumed under CaptureSeries' lock and never escape into the output cloud.
    private int[] _heights, _encoders;
    private byte[] _intensities;
    private Exception _connectionError;
    private DeviceRuntime _standbyOwner;
    private Action<SsznBatchData> _completed;
    private Action<Exception> _failed;

    string ISsznParameterSession.ConnectionFailure
    {
        get { lock (_callbackGate) return _connectionError?.Message; }
    }

    internal void SetStandby(DeviceRuntime owner)
    {
        lock (_callbackGate)
        {
            if (_connectionError != null) throw new IOException("深视控制器已断开", _connectionError);
            _standbyOwner = owner;
        }
    }

    private bool Matches(DeviceProfile p) => p.Enabled && p.Protocol == "深视3D" &&
        p.Id == _profile.Id && p.Host == _profile.Host && p.SsznDeviceId == _profile.SsznDeviceId &&
        p.SsznSdkPath == _profile.SsznSdkPath;

    internal static bool IsStandby(DeviceRuntime owner, DeviceProfile profile)
    {
        if (!Active.TryGetValue(profile.SsznDeviceId, out var session)) return false;
        lock (session._callbackGate)
            return session._standbyOwner == owner && session._connectionError == null && session.Matches(profile);
    }

    // 首次采集、连续运行或参数访问接管预连接，之后仍由原有会话生命周期负责关闭。
    internal static SsznNativeSession TakeOrCreate(DeviceProfile profile, string path)
    {
        if (Active.TryGetValue(profile.SsznDeviceId, out var session))
        {
            lock (session._callbackGate)
            {
                if (session._standbyOwner == null || session._profile.Id != profile.Id)
                    return new SsznNativeSession(path);
                session._standbyOwner = null;
                if (session._connectionError == null && session.Matches(profile) &&
                    string.Equals(session.SdkPath, path, StringComparison.OrdinalIgnoreCase))
                    return session;
            }
            session.Dispose();
        }
        return new SsznNativeSession(path);
    }

    private string SdkPath => sdkPath;

    internal static void ReleaseStandby(DeviceRuntime owner, string id = null,
        IReadOnlyDictionary<string, DeviceProfile> keep = null)
    {
        foreach (var session in Active.Values)
        {
            lock (session._callbackGate)
            {
                if (session._standbyOwner != owner || id != null && id != session._profile.Id) continue;
                if (keep != null && keep.TryGetValue(session._profile.Id, out var profile) && session.Matches(profile)) continue;
                session._standbyOwner = null;
            }
            session.Dispose();
        }
    }

    /// <summary>只打开控制器通信。厂家响应失败时返回诊断，允许调用方释放设备号后重试。</summary>
    public string TryConnect(DeviceProfile profile)
    {
        _profile = profile;
        if (_opened) return ((ISsznParameterSession)this).ConnectionFailure;
        _api = SsznNativeApi.Load(sdkPath);
        _route = CallbackRoute.Next(profile.SsznDeviceId, out _connection);
        if (!Active.TryAdd(profile.SsznDeviceId, this))
            throw new InvalidOperationException("深视设备号仍被占用或上次关闭失败，请恢复控制器连接后重启软件");
        _claimed = true;
        var config = new SsznNativeApi.EthernetConfig { Address = IPAddress.Parse(profile.Host).GetAddressBytes() };
        var result = _api.Open(profile.SsznDeviceId, ref config, profile.TimeoutMs, _route.Error);
        if (result != 0) return SsznConnectionDiagnostics.DescribeFailure(profile.Host, result);
        _opened = true;
        return null;
    }

    /// <summary>仅在实际采集时准备32位批处理，保留已有曝光、逐行触发和编码器设定。</summary>
    public void Prepare()
    {
        // Only acquisition connections register a callback. Parameter reads and
        // connection tests also use TryConnect and must not arm a receiver.
        SsznNativeApi.Check(_api.Register(_profile.SsznDeviceId, _route.Batch), "注册整批回调");
        _batchSettings = new SsznBatchSettings(this);
        _expectedRows = _batchSettings.Prepare(_profile.SsznUseEncoder);
        if (_profile.SsznScanRows != 0)
            _scan = new SsznScanAssembler(_profile, _expectedRows);
    }

    /// <summary>立即启动与外部启动均可能在原生调用返回前交付数据，先就绪再开始采集。</summary>
    public void Start(SsznBatchArming arming, Action<SsznBatchData> completed, Action<Exception> failed)
    {
        lock (_callbackGate)
        {
            if (_disposed || _completed != null) throw new InvalidOperationException("深视会话未就绪");
            if (_connectionError != null) throw new IOException("深视控制器已断开", _connectionError);
            _completed = completed;
            _failed = failed;
            _request++;
            // SR_DEMO2.0 OneTimeCallback: arm once per connection and trigger
            // each subsequent batch without a native Stop / Start cycle.
            if (_started)
            {
                if (arming != SsznBatchArming.WaitForTrigger || _profile.SsznBatchStartMode != "软触发")
                    throw new InvalidOperationException("切换触发模式需要重新连接深视控制器");
                return;
            }
            _starting = true;
            _armedAt = Stopwatch.GetTimestamp();
            _accepting = _profile.SsznBatchStartMode != "软触发";
            _started = true;
        }
        try { SsznNativeApi.Check(_api.Start(_profile.SsznDeviceId, (int)arming), "准备批处理"); }
        finally { lock (_callbackGate) _starting = false; }
    }

    /// <summary>软件触发只启动整批；外部/编码器逐行采样仍由控制器配置及机械运动提供。</summary>
    public void Trigger()
    {
        lock (_callbackGate)
        {
            if (_disposed || !_started || _completed == null || _accepting)
                throw new InvalidOperationException("深视尚未准备接收新批次");
            if (_connectionError != null) throw new IOException("深视控制器已断开", _connectionError);
            _armedAt = Stopwatch.GetTimestamp();
            _accepting = true;
        }
        SsznNativeApi.Check(_api.Trigger(_profile.SsznDeviceId), "软件触发整批");
    }

    public string GetModel() => _api.GetModelName(_profile.SsznDeviceId);

    public int GetSetting(int recipe, int category, int item, int head, byte[] data)
        => _api.GetSetting(_profile.SsznDeviceId, recipe, category, item, [head, 0, 0, 0], data, data.Length);

    public int SetSetting(int depth, int recipe, int category, int item, int head, byte[] data)
        => _api.SetSetting(_profile.SsznDeviceId, depth, recipe, category, item, [head, 0, 0, 0], data, data.Length);

    /// <summary>原生回调内必须复制内存；所有异常转换成等待结果，不跨越 native 回调边界。</summary>
    private void Receive(CallbackRoute origin, IntPtr infoPointer, IntPtr data, long arrived)
    {
        lock (_callbackGate)
        {
            if (!_accepting || _disposed) return;
            try
            {
                // 旧连接的内存已经不属于本轮。不得解引用，也不能等待下一个回调覆盖异常。
                if (!ReferenceEquals(origin, _route))
                    throw new InvalidDataException($"深视收到旧连接回调，已拒绝本批（连接 {_connection}，请求 {_request}）");
                if (arrived < _armedAt) return;
                if (infoPointer == IntPtr.Zero) throw new InvalidDataException("深视回调信息为空");
                var info = Marshal.PtrToStructure<SsznNativeApi.CallbackInfo>(infoPointer);
                // 切换启动方式时 SDK 的内部 Stop 可在 Start 中回调 -100；新批次仍待接收。
                if (_starting && info.Status == -100) return;
                SsznNativeApi.Check(info.Status, "批处理回调");
                if (data == IntPtr.Zero) throw new InvalidDataException("深视回调数据为空");
                if (info.Width <= 0 || info.Rows != _expectedRows || info.HeadCount is < 1 or > 2
                    || _profile.SsznHead >= info.HeadCount || !double.IsFinite(info.XPitch) || info.XPitch <= 0)
                    throw new InvalidDataException("深视返回的批处理尺寸、头号或X间距无效/不完整");
                var count = checked((long)info.Width * info.Rows);
                if (count > _profile.SsznMaxPoints)
                    throw new InvalidDataException($"深视单批 {count:N0} 点超过配置上限 {_profile.SsznMaxPoints:N0}");
                var heightPointer = _api.Heights(data, _profile.SsznHead);
                if (heightPointer == IntPtr.Zero) throw new InvalidDataException("深视选定相机头没有高度数据");
                var receipt = CopyHeights(info, heightPointer, (int)count, arrived);
                var intensityPointer = _api.Intensities(data, _profile.SsznHead);
                byte[] intensities = null;
                if (intensityPointer != IntPtr.Zero)
                {
                    intensities = Buffer(ref _intensities, (int)count);
                    Marshal.Copy(intensityPointer, intensities, 0, intensities.Length);
                }
                int[] encoders = null;
                if (_profile.SsznUseEncoder)
                {
                    var encoderPointer = _api.Encoders(data, _profile.SsznHead);
                    if (encoderPointer != IntPtr.Zero)
                    {
                        encoders = Buffer(ref _encoders, info.Rows);
                        Marshal.Copy(encoderPointer, encoders, 0, encoders.Length);
                    }
                }
                var part = new SsznBatchData(info.Width, info.Rows, info.XPitch, unchecked((int)info.BatchNumber),
                    _heights, intensities, encoders) { Receipt = receipt };
                if (_scan != null)
                {
                    part = _scan.Append(part);
                    if (part == null) return; // 保持接收，超时、断线和停止仍由同一个请求处理。
                }
                _completed(part);
            }
            catch (Exception error) { _failed?.Invoke(error); }
            _accepting = false;
        }
    }

    private void Disconnected(int command)
    {
        lock (_callbackGate)
        {
            if (_disposed) return;
            _connectionError = new DeviceDisconnectedException($"深视连接异常，命令/状态：{command}");
            if (!_accepting) return;
            _accepting = false;
            _failed?.Invoke(_connectionError);
        }
    }

    private static T[] Buffer<T>(ref T[] storage, int count)
    {
        if (storage == null || storage.Length != count)
            storage = GC.AllocateUninitializedArray<T>(count);
        return storage;
    }

    public void FinishBatch()
    {
        // Drain any copy in progress before conversion. Ignore callbacks until the
        // next Trigger. On failure CaptureSeries disposes the whole session.
        lock (_callbackGate)
        {
            _accepting = false;
            _completed = null;
            _failed = null;
            if (_connectionError != null) throw new IOException("深视控制器已断开", _connectionError);
        }
    }

    /// <summary>先屏蔽并等待复制中的回调，再Stop、恢复临时参数、Close；关闭失败保留占用防止误复用。</summary>
    public void Dispose()
    {
        lock (_callbackGate)
        {
            if (_disposed) return;
            _disposed = true;
            _accepting = false;
            _scan = null;
        }
        var failures = new List<string>();
        var closed = !_opened;
        if (_opened)
        {
            if (_started)
            {
                try { SsznNativeApi.Check(_api.Stop(_profile.SsznDeviceId), "停止测量"); }
                catch (Exception error) { failures.Add(error.Message); }
            }
            _batchSettings?.Restore(failures);
            try
            {
                var result = _api.Close(_profile.SsznDeviceId);
                closed = result == 0;
                if (!closed) failures.Add($"断开失败 {result}，该设备号已隔离，请恢复控制器后重启软件");
            }
            catch (Exception error) { failures.Add("断开失败：" + error.Message); }
        }
        if (_claimed && closed) Active.TryRemove(_profile.SsznDeviceId, out _);
        if (failures.Count != 0) throw new IOException("深视采集清理异常：" + string.Join("；", failures));
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.ExceptionServices;

namespace AiVisionStudio.Services;

/// <summary>深视 SR7Link 整批采集。每次只交付一份完整点云；停止不会交付半批或上一批数据。</summary>
public static partial class Sszn3DService
{
    private static readonly SemaphoreSlim[] DeviceGates = Enumerable.Range(0, 4).Select(_ => new SemaphoreSlim(1)).ToArray();
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> HostGates = new(StringComparer.Ordinal);

    /// <summary>使用工程内的 SDK 路径或随程序部署的 x64 SDK；运行期间使用配置快照。</summary>
    public static Task<DeviceFrame> AcquireAsync(DeviceProfile profile, string directory, CancellationToken token = default)
        => WithDeviceAsync(profile, p => AcquireCore(p, () => CreateSession(p, directory), token), DeviceFrame.Canceled, token);

    /// <summary>验证 SDK 能否打开控制器并立即断开。与采集共享设备锁，不改参数或启动测量。</summary>
    public static Task<(bool Connected, string Message)> TestConnectionAsync(DeviceProfile profile, string directory, CancellationToken token = default)
        => TestWithSessionAsync(profile, p => CreateSession(p, directory), token);

    private static SsznNativeSession CreateSession(DeviceProfile profile, string directory)
        => SsznNativeSession.TakeOrCreate(profile, ResolveSdkPath(profile.SsznSdkPath, directory));

    // 只打开控制器通信，实际采集时才准备批处理、注册回调和触发。
    internal static Task ConnectStandbyAsync(DeviceRuntime owner, DeviceProfile profile, string directory, CancellationToken token)
        => WithDeviceAsync(profile, p =>
        {
            if (SsznNativeSession.IsStandby(owner, p)) return true;
            SsznNativeSession.ReleaseStandby(owner, p.Id);
            var session = new SsznNativeSession(ResolveSdkPath(p.SsznSdkPath, directory));
            try
            {
                if (session.TryConnect(p) is { } error) throw new IOException(error);
                token.ThrowIfCancellationRequested();
                session.SetStandby(owner);
                return true;
            }
            catch { session.Dispose(); throw; }
        }, () => false, token, requireCaptureSettings: false);

    internal static Task<(bool Connected, string Message)> TestWithSessionAsync(DeviceProfile profile,
        Func<DeviceProfile, ISsznBatchSession> createSession, CancellationToken token)
        => WithDeviceAsync(profile, p =>
        {
            using var session = createSession(p);
            var error = session.TryConnect(p);
            if (token.IsCancellationRequested) return (false, "连接测试已停止");
            return error == null ? (true, $"深视 {p.Host} 连接成功（测试后已断开）") : (false, error);
        }, () => (false, "连接测试已停止"), token);

    /// <summary>搜索在线控制器。搜索不打开控制器，也不启动激光或批处理。</summary>
    public static Task<IReadOnlyList<string>> SearchAsync(int timeoutMs = 2000, CancellationToken token = default)
        => SearchAsync("", AppContext.BaseDirectory, timeoutMs, token);

    /// <summary>允许设备配置页使用指定 SDK，避免搜索和采集加载不同版本。</summary>
    public static Task<IReadOnlyList<string>> SearchAsync(string sdkPath, string directory, int timeoutMs, CancellationToken token = default)
    {
        if (timeoutMs < 500 || timeoutMs > 10000)
            throw new ArgumentOutOfRangeException(nameof(timeoutMs), "深视搜索时间须为 500..10000 ms");
        return Task.Run<IReadOnlyList<string>>(() => token.IsCancellationRequested
            ? Array.Empty<string>()
            : SsznNativeApi.Load(ResolveSdkPath(sdkPath, directory)).Search(timeoutMs, token));
    }

    /// <summary>仅接受显式路径或已部署驱动，不依赖开发机 Downloads 的绝对路径。</summary>
    internal static string ResolveSdkPath(string configured, string directory)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var path = DeviceService.ResolveFile(directory ?? AppContext.BaseDirectory, configured);
            if (Directory.Exists(path)) path = Path.Combine(path, "SR7Link.dll");
            if (!File.Exists(path)) throw new FileNotFoundException("深视 SDK 不存在，请选择 x64 SR7Link.dll", path);
            return path;
        }
        foreach (var path in new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Drivers", "SSZN", "SR7Link.dll"),
            Path.Combine(AppContext.BaseDirectory, "SR7Link.dll")
        })
            if (File.Exists(path)) return path;
        throw new FileNotFoundException("未部署深视 SDK。请将厂家 x64 SR7Link.dll 放入 Drivers/SSZN，或在设备配置中指定 SDK 路径。");
    }

    internal static Task<DeviceFrame> AcquireWithSessionAsync(DeviceProfile profile,
        Func<ISsznBatchSession> createSession, CancellationToken token)
        => WithDeviceAsync(profile, p => AcquireCore(p, createSession, token), DeviceFrame.Canceled, token);

    /// <summary>同一 IP 或同一 SDK 设备号共享通信使用权，独立控制器可并行执行。</summary>
    private static async Task<T> WithDeviceAsync<T>(DeviceProfile profile, Func<DeviceProfile, T> operation,
        Func<T> canceled, CancellationToken token, bool requireCaptureSettings = true, bool onCaptureWorker = false)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (token.IsCancellationRequested) return canceled();
        var snapshot = profile.Copy();
        if (!snapshot.Enabled || snapshot.Protocol != "深视3D")
            throw new InvalidOperationException("请选择启用的深视3D设备");
        if (requireCaptureSettings) snapshot.Validate();
        else snapshot.ValidateSsznConnection();
        snapshot.Host = IPAddress.Parse(snapshot.Host).ToString();
        var hostGate = HostGates.GetOrAdd(snapshot.Host, _ => new SemaphoreSlim(1));
        if (!await EnterAsync(hostGate, token).ConfigureAwait(false)) return canceled();
        try
        {
            var deviceGate = DeviceGates[snapshot.SsznDeviceId];
            if (!await EnterAsync(deviceGate, token).ConfigureAwait(false)) return canceled();
            try
            {
                if (onCaptureWorker) return token.IsCancellationRequested ? canceled() : operation(snapshot);
                // 不传 Task.Run 取消令牌，保证停止返回状态而不是取消异常任务。
                return await Task.Run(() => token.IsCancellationRequested ? canceled() : operation(snapshot)).ConfigureAwait(false);
            }
            finally { deviceGate.Release(); }
        }
        finally { hostGate.Release(); }
    }

    /// <summary>短间隔等待设备使用权；取消不产生 first-chance OperationCanceledException。</summary>
    private static async Task<bool> EnterAsync(SemaphoreSlim gate, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
            if (await gate.WaitAsync(25).ConfigureAwait(false))
            {
                if (!token.IsCancellationRequested) return true;
                gate.Release();
                return false;
            }
        return false;
    }
    
    /// <summary>每次触发独占接收器。转换前先关接收，连续软触发在整个会话结束时停测。</summary>
    private static DeviceFrame AcquireCore(DeviceProfile profile, Func<ISsznBatchSession> createSession, CancellationToken token,
        ISsznContinuousSession prepared = null)
    {
        if (token.IsCancellationRequested) return DeviceFrame.Canceled();
        using var received = new BatchReceiver();
        ISsznBatchSession session = null;
        Exception failure = null;
        string connectionError = null;
        SsznBatchData batch = null;
        long waitStarted = 0, batchReady = 0;
        try
        {
            session = prepared ?? createSession();
            if (prepared == null) connectionError = session.TryConnect(profile);
            if (connectionError == null && !token.IsCancellationRequested)
            {
                if (prepared == null) session.Prepare();
                if (!token.IsCancellationRequested)
                {
                    var mode = profile.SsznBatchStartMode;
                    var arming = mode == "立即启动" ? SsznBatchArming.Immediate : SsznBatchArming.WaitForTrigger;
                    waitStarted = Stopwatch.GetTimestamp();
                    session.Start(arming, received.Accept, received.Fail);
                    if (!token.IsCancellationRequested && mode == "软触发") session.Trigger();
                    if (received.Wait(profile.SsznBatchTimeoutMs, token))
                    {
                        failure = received.Error;
                        batch = received.Batch;
                        batchReady = Stopwatch.GetTimestamp();
                    }
                    else if (!token.IsCancellationRequested)
                        throw new TimeoutException($"深视整批采集超时（{profile.SsznBatchTimeoutMs} ms）。请检查批处理触发、逐行采样/编码器、运动和批处理行数。");
                }
            }
        }
        catch (Exception error) { failure = error; }
        finally
        {
            received.Close();
            try
            {
                if (prepared == null) session?.Dispose();
                else prepared.FinishBatch();
            }
            catch (Exception cleanupError)
            {
                if (failure == null) failure = cleanupError;
                else failure.Data["SsznCleanupError"] = cleanupError.Message;
            }
        }
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        if (token.IsCancellationRequested) return DeviceFrame.Canceled();
        if (connectionError != null) return new DeviceFrame { FailureMessage = connectionError, ConnectionFailed = true };
        if (batch == null) return new DeviceFrame { FailureMessage = "深视未返回完整批处理数据" };
        if (profile.SsznScanRows != 0 && (batch.RowsPerBatch == 0 || batch.Height != profile.SsznScanRows))
            return new DeviceFrame { FailureMessage = "深视未收齐多批扫描数据" };
        var frame = SsznPointCloudConverter.ConvertFrame(batch, profile, token);
        if (!frame.IsCanceled && batch.Receipt is { } receipt)
            frame.SsznDetails = receipt.Describe(batch, frame);
        if (batch.RowsPerBatch > 0)
            frame.SsznDetails += $" · 连续 {batch.Height / batch.RowsPerBatch} 批，共 {batch.Height} 行";
        frame.Timing = new AcquisitionTiming(waitStarted, batchReady, Stopwatch.GetTimestamp());
        return token.IsCancellationRequested ? DeviceFrame.Canceled() : frame;
    }

    /// <summary>只接收本次首个完成/失败事件；迟到回调不得唤醒已释放的等待句柄。</summary>
    private sealed class BatchReceiver : IDisposable
    {
        private readonly object _gate = new();
        private readonly ManualResetEventSlim _ready = new();
        private bool _closed;
        public SsznBatchData Batch { get; private set; }
        public Exception Error { get; private set; }
        public void Accept(SsznBatchData batch)
        {
            lock (_gate)
            {
                if (_closed || _ready.IsSet) return;
                Batch = batch;
                _ready.Set();
            }
        }
        public void Fail(Exception error)
        {
            lock (_gate)
            {
                if (_closed || _ready.IsSet) return;
                Error = error;
                _ready.Set();
            }
        }
        // 0 表示一直等待外部触发；停止和批次到达都由信号唤醒等待线程。
        public bool Wait(int timeoutMs, CancellationToken token)
        {
            int timeout = timeoutMs == 0 ? Timeout.Infinite : timeoutMs;
            return token.CanBeCanceled
                ? WaitHandle.WaitAny([token.WaitHandle, _ready.WaitHandle], timeout) == 1
                : _ready.Wait(timeout);
        }
        public void Close() { lock (_gate) _closed = true; }
        public void Dispose() { lock (_gate) { _closed = true; _ready.Dispose(); } }
    }
}

/// <summary>将原生 SDK 生命周期与等待状态机分开，便于无硬件验证停止、失败和迟到回调。</summary>
internal interface ISsznContinuousSession : ISsznBatchSession
{
    void FinishBatch();
}

internal interface ISsznBatchSession : IDisposable
{
    string TryConnect(DeviceProfile profile);
    void Prepare();
    void Start(SsznBatchArming arming, Action<SsznBatchData> completed, Action<Exception> failed);
    void Trigger();
}

/// <summary>SR7IF_StartMeasureWithCallback 的 ImmediateBatch 参数。逐行采样由当前配方另行配置。</summary>
internal enum SsznBatchArming { Immediate = 0, WaitForTrigger = 1 }

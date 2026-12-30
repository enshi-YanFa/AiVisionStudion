using System.Diagnostics;
using System.IO;

namespace AiVisionStudio.Services;

public sealed partial class DeviceRuntime
{
    private CameraQueueSession _frameQueues;
    private FrameQueueStatus[] _lastQueueStatus = [];
    internal CameraQueueSession FrameQueues => Volatile.Read(ref _frameQueues);
    internal FrameQueueStatus[] GetQueueStatus() => FrameQueues?.Snapshot() ?? Volatile.Read(ref _lastQueueStatus);

    internal Task StartFrameQueuesAsync(IReadOnlyList<DeviceProfile> cameras, CancellationToken token,
        Action abort, Action<string> warn, string independentCall = null /*, Ei400Session sorter = null */)
    {
        if (cameras.Count == 0) return Task.CompletedTask;
        if (FrameQueues != null) throw new InvalidOperationException("图像队列尚未停止。");
        if (cameras.Any(d => d.Protocol == "海康 MVS"))
        {
            BeginCameraBatch();
            HikCameras.ReuseFreeRunDevice = true;
        }
        ManualCameraCapture = false;
        var session = new CameraQueueSession(cameras, token, abort, warn /*, sorter */) { IndependentCall = independentCall };
        Volatile.Write(ref _frameQueues, session);
        return session.StartAsync(QueueSource ?? CaptureQueuedFrame);
    }

    // 队列线程独占物理相机。使用设备管理已打开的连接，不经过流程的取图入口。
    internal CameraQueueSession.Source QueueSource { get; set; }
    private DeviceFrame CaptureQueuedFrame(DeviceProfile device, bool prepare, CancellationToken token)
    {
        if (device.Protocol == DeviceProfile.OptProtocol)
        {
            var camera = OptCamera(device);
            if (!prepare) return camera.Capture(device, token);
            camera.Prepare(device, token, queueStart: true);
            return new DeviceFrame();
        }
        return CameraBatchFor(device).Capture(device, token, null, prepareOnly: prepare);
    }

    internal async Task StopFrameQueuesAsync()
    {
        if (FrameQueues is not { } session) return;
        try { await session.StopAsync().ConfigureAwait(false); }
        finally
        {
            Volatile.Write(ref _lastQueueStatus, session.Snapshot());
            Interlocked.CompareExchange(ref _frameQueues, null, session);
        }
    }
}

/// <summary>仅存活于一次连续运行。每条流使用独立的阻塞 SDK 线程，故障会唤醒其他正在等图的分支。</summary>
internal sealed class CameraQueueSession
{
    internal delegate DeviceFrame Source(DeviceProfile camera, bool prepare, CancellationToken token);
    private sealed record Stream(DeviceProfile Camera, CameraFrameQueue Queue)
    {
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Dictionary<string, Stream> _streams = new();
    private readonly List<Task> _workers = [];
    private readonly CancellationTokenSource _lifetime;
    private readonly CancellationToken _stop;
    private readonly Action _abort;
    private string _error;
    private long _taken;
    private Task _shutdown;
    internal string Error => Volatile.Read(ref _error);
    internal string IndependentCall { get; init; }
#if false // EI400H 已停用
    internal Ei400Session Sorter { get; }
#endif
    internal long Taken => Interlocked.Read(ref _taken);

    internal CameraQueueSession(IReadOnlyList<DeviceProfile> profiles, CancellationToken token, Action abort, Action<string> warn
        /*, Ei400Session sorter = null */)
    {
#if false // EI400H 已停用
        Sorter = sorter?.Sorting == true ? sorter : null;
#endif
        _abort = abort;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        _stop = _lifetime.Token;
        foreach (var profile in profiles)
        {
            var device = profile.Copy();
            _streams.Add(device.Id, new Stream(device, new CameraFrameQueue(device, _stop, Fail, warn)
            {
#if false // EI400H 已停用
                PictureReady = sorter is { Sorting: true } or { CaptureOnly: true }
                    ? (frame, ready, image) => sorter.Picture(device.Id, frame, ready, image) : null
#endif
            }));
        }
    }

    internal FrameQueueStatus[] Snapshot()
    {
        var states = _streams.Values.Select(s => s.Queue.Status()).ToArray();
        // 局部错误标在对应相机上。调度、算法等整组故障也要能在停止后查到。
        if (Error is { } failure && states.All(s => s.Error == null))
            for (int i = 0; i < states.Length; ++i)
                states[i] = states[i] with { Error = "本组停止：" + failure };
        return states;
    }
    internal void Completed(string deviceId, ulong frameId) => _streams[deviceId].Queue.Completed(frameId);

    internal void Fail(string message)
    {
        if (_stop.IsCancellationRequested || Interlocked.CompareExchange(ref _error, message, null) != null) return;
        // 先取消外层流程，避免被唤醒的算子将一次中止误作普通 NG 继续执行后续步骤。
        try { _abort(); }
        finally { _lifetime.Cancel(); }
    }

    internal Task StartAsync(Source capture)
    {
        foreach (var stream in _streams.Values)
        {
            var current = stream;
            _workers.Add(Task.Factory.StartNew(() => Run(current, capture), CancellationToken.None,
                TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default));
        }
        var limits = _streams.Values.Where(s => s.Camera.FrameQueueMaxAgeMs > 0).ToArray();
        if (limits.Length != 0) _workers.Add(MonitorAgeAsync(limits));
        return Task.WhenAll(_streams.Values.Select(s => s.Ready.Task));
    }

    private void Run(Stream stream, Source capture)
    {
        try
        {
            _stop.ThrowIfCancellationRequested();
            using (var setup = capture(stream.Camera, true, _stop))
            {
                _stop.ThrowIfCancellationRequested();
                if (setup == null || setup.IsCanceled || setup.FailureMessage != null)
                    throw new IOException(setup?.FailureMessage ?? "相机取流未就绪。");
            }
            stream.Ready.TrySetResult();
            while (!_stop.IsCancellationRequested)
            {
                long started = Stopwatch.GetTimestamp();
                var frame = capture(stream.Camera, false, _stop);
                stream.Queue.Enqueue(frame, started);
            }
        }
        catch (Exception error)
        {
            if (!_stop.IsCancellationRequested) stream.Queue.Fault(error.Message);
        }
        finally { stream.Ready.TrySetCanceled(_stop); }
    }

    private async Task MonitorAgeAsync(Stream[] streams)
    {
        // 即便流程卡在另一台相机上，也要及时阻止积压的旧图进入检测。
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(
            Math.Clamp(streams.Min(s => s.Camera.FrameQueueMaxAgeMs) / 4, 1, 100)));
        try
        {
            while (await timer.WaitForNextTickAsync(_stop).ConfigureAwait(false))
                foreach (var stream in streams) stream.Queue.CheckOldest();
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (TimeoutException) when (_stop.IsCancellationRequested) { }
    }

    internal Task<DeviceFrame> TryReadAsync(DeviceProfile device, CancellationToken token)
    {
        if (_streams.TryGetValue(device.Id, out var stream))
        {
            if (device.FrameQueueEnabled && DeviceRuntime.SameAreaConfiguration(stream.Camera, device))
                return TakeAsync(stream, token);
            Fail($"{device.Name}：队列取图配置发生变化或同一相机混用了直接采集。");
            throw new InvalidOperationException(Error);
        }
        if (device.FrameQueueEnabled || _streams.Values.Any(s => DeviceRuntime.SameAreaCamera(s.Camera, device)))
        {
            Fail($"{device.Name}：相机未在当前流程中独立配置队列，请检查设备绑定。");
            throw new InvalidOperationException(Error);
        }
        return null;
    }

    private async Task<DeviceFrame> TakeAsync(Stream stream, CancellationToken token)
    {
        var frame = await stream.Queue.ReadAsync(token, IndependentCall != null).ConfigureAwait(false);
        if (!frame.IsCanceled) Interlocked.Increment(ref _taken);
        return frame;
    }

    internal Task StopAsync()
    {
        lock (_workers) return _shutdown ??= ShutdownAsync();
    }

    private async Task ShutdownAsync()
    {
        _lifetime.Cancel();
        try { await Task.WhenAll(_workers).ConfigureAwait(false); }
        finally
        {
            foreach (var stream in _streams.Values) stream.Queue.Drain();
            _lifetime.Dispose();
        }
    }
}

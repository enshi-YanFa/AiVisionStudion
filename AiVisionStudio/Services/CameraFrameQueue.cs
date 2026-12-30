using System.Diagnostics;
using System.IO;
using System.Threading.Channels;

namespace AiVisionStudio.Services;

internal sealed record FrameQueueStatus(string DeviceId, string Name, int Capacity, int Depth, int Peak,
    long Received, long Taken, long Discarded, ulong? LastFrame, long Missing, double LastWaitMs,
    double OldestMs, bool Warning, string Error, bool Stopped, long Processed, double LastLatencyMs, double MaxLatencyMs)
{
    internal string Description =>
        $"{Name} · {(Error != null ? "异常" : Stopped ? "已停止" : Warning ? "积压" : "运行中")}  {Depth}/{Capacity} 张，峰值 {Peak}\n" +
        $"接收 {Received}，取出 {Taken}，清理或拒收 {Discarded}，帧号缺口 {Missing}\n" +
        $"最新帧号 {LastFrame?.ToString() ?? "—"}，上次排队 {LastWaitMs:F1} ms，队首图龄 {OldestMs:F1} ms" +
        (Processed > 0 ? $"\n分支完成 {Processed}，收图至完成 {LastLatencyMs:F1} ms，最长 {MaxLatencyMs:F1} ms" : "") +
        (Error == null ? "" : "\n" + Error);
}

internal sealed record QueueDelivery(CameraFrameQueue Owner, long CaptureStarted, long BufferReady,
    double WaitMs, int Depth, int Peak, long Received, long Taken, long Missing);

/// <summary>每台硬触发相机一条有界 FIFO。只传递已脱离 SDK 的图像，入队后由队列或唯一取图者负责释放。</summary>
internal sealed class CameraFrameQueue
{
    private readonly record struct Entry(DeviceFrame Frame, long Started, long Ready, long Enqueued);
#if false // EI400H 已停用
    internal Action<ulong, long, OpenCvSharp.Mat> PictureReady { get; init; }
#endif
    private readonly DeviceProfile _device;
    private readonly Channel<Entry> _frames;
    private readonly object _gate = new();
    private readonly Action<string> _fail, _warn;
    private readonly CancellationToken _stop;
    private int _reading, _peak;
    private long _received, _taken, _discarded, _missing;
    private ulong? _last;
    private double _lastWait;
    private long _processed, _lastReady;
    private ulong? _lastTaken;
    private double _latency, _maxLatency;
    private bool _stopped;
    private string _error;

    internal CameraFrameQueue(DeviceProfile device, CancellationToken stop, Action<string> fail, Action<string> warn)
    {
        _device = device;
        _stop = stop;
        _fail = fail;
        _warn = warn;
        _frames = Channel.CreateBounded<Entry>(new BoundedChannelOptions(device.FrameQueueCapacity)
        {
            SingleWriter = true,
            SingleReader = true,
            // TryWrite 必须在满时返回 false。禁止丢旧图、覆盖或阻塞 SDK 取流线程。
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false
        });
    }

    internal FrameQueueStatus Status()
    {
        lock (_gate)
        {
            int depth = _frames.Reader.Count;
            double oldest = _frames.Reader.TryPeek(out var head) ? Stopwatch.GetElapsedTime(head.Ready).TotalMilliseconds : 0;
            return new(_device.Id, _device.Name, _device.FrameQueueCapacity, depth, _peak, _received,
                _taken, _discarded, _last, _missing, _lastWait, oldest, depth >= _device.QueueWarningDepth, _error, _stopped,
                _processed, _latency, _maxLatency);
        }
    }

    internal void Completed(ulong frameId)
    {
        lock (_gate)
        {
            if (_lastTaken != frameId || _taken != _processed + 1)
                throw new InvalidDataException("独立分支未按每次取图一帧完成处理，请检查循环或跳转。");
            _latency = Stopwatch.GetElapsedTime(_lastReady).TotalMilliseconds;
            _maxLatency = Math.Max(_maxLatency, _latency);
            _processed++;
        }
    }

    internal void Fault(string reason)
    {
        if (_stop.IsCancellationRequested) return;
        lock (_gate) _error ??= reason;
        _fail($"{_device.Name}：{reason}");
    }

    // 所有路径均接管 frame，包括停止与入队失败。帧号仅用于同一数据流的连续性检查。
    internal void Enqueue(DeviceFrame frame, long started)
    {
        bool warn = false;
        try
        {
            if (frame == null || frame.IsCanceled) throw new IOException("相机取流意外结束。");
            if (frame.FailureMessage != null) throw new IOException(frame.FailureMessage);
            lock (_gate)
            {
                if (_stopped || _stop.IsCancellationRequested) return;
                _received++;
                try
                {
                    if (frame.Image == null || frame.Image.Empty()) throw new InvalidDataException("收到空图像。");
                    if (frame.FrameId is not ulong id) throw new InvalidDataException("缺少相机帧号。");
                    if (_last is ulong last && !IsNext(last, id))
                    {
                        if (id > last) _missing += (long)Math.Min((ulong)long.MaxValue, id - last - 1);
                        throw new InvalidDataException($"帧号不连续（{last} → {id}），请检查漏帧、重复帧或相机重启。");
                    }
                    _last = id;
                    long now = Stopwatch.GetTimestamp();
                    var entry = new Entry(frame, started, frame.Timing?.BufferReady ?? now, now);
#if false // EI400H 已停用
                    PictureReady?.Invoke(id, entry.Ready, frame.Image);
#endif
                    if (!_frames.Writer.TryWrite(entry))
                        throw new IOException($"图像队列已满（{_device.FrameQueueCapacity} 张），未覆盖旧帧。");
                    frame = null;
                    int depth = _frames.Reader.Count;
                    warn = depth == _device.QueueWarningDepth && _peak < depth;
                    _peak = Math.Max(_peak, depth);
                }
                catch { _discarded++; throw; }
            }
        }
        finally { frame?.Dispose(); }
        if (warn) _warn?.Invoke($"{_device.Name}：图像队列积压达到 {_device.QueueWarningDepth}/{_device.FrameQueueCapacity} 张。");
    }

    // 常见相机使用 16/32/64 位计数器，回绕后可能跳过 0。
    private static bool IsNext(ulong last, ulong current) =>
        current == unchecked(last + 1) || (last is ushort.MaxValue or uint.MaxValue or ulong.MaxValue && current <= 1);

    internal void CheckOldest()
    {
        long ready, now;
        lock (_gate)
        {
            if (!_frames.Reader.TryPeek(out var head)) return;
            ready = head.Ready;
            now = Stopwatch.GetTimestamp();
        }
        CheckAge(ready, now);
    }

    internal void CheckAge(long ready, long now)
    {
        if (_device.FrameQueueMaxAgeMs <= 0) return;
        double age = Stopwatch.GetElapsedTime(ready, now).TotalMilliseconds;
        if (age >= _device.FrameQueueMaxAgeMs)
        {
            var error = $"图像已过期（{age:F1} ms，时限 {_device.FrameQueueMaxAgeMs} ms）。";
            Fault(error);
            throw new TimeoutException(error);
        }
    }

    internal async Task<DeviceFrame> ReadAsync(CancellationToken token, bool independent = false)
    {
        if (Interlocked.Exchange(ref _reading, 1) != 0)
        {
            const string error = "同一图像队列不能被多个分支同时取图。";
            Fault(error);
            throw new InvalidOperationException(error);
        }
        DeviceFrame result = null;
        try
        {
            if (independent)
            {
                bool alreadyTaken;
                lock (_gate) alreadyTaken = _taken != _processed;
                if (alreadyTaken)
                {
                    const string error = "本帧尚未处理完毕，独立分支不能跳回采集步骤重复取图。";
                    Fault(error);
                    throw new InvalidOperationException(error);
                }
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _stop);
            int limit = _device.FrameQueueReadTimeoutMs;
            long requested = Stopwatch.GetTimestamp();
            if (limit > 0) timeout.CancelAfter(limit);
            if (!await _frames.Reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false))
                return DeviceFrame.Canceled();
            long ready, now;
            lock (_gate)
            {
                if (_stopped || token.IsCancellationRequested || _stop.IsCancellationRequested) return DeviceFrame.Canceled();
                now = Stopwatch.GetTimestamp();
                if (limit > 0 && (timeout.IsCancellationRequested || Stopwatch.GetElapsedTime(requested, now).TotalMilliseconds >= limit))
                    throw new OperationCanceledException();
                if (!_frames.Reader.TryRead(out var item)) throw new InvalidOperationException("图像队列读写状态不一致。");
                result = item.Frame;
                ready = item.Ready;
                _lastReady = ready;
                _lastTaken = result.FrameId;
                _lastWait = Stopwatch.GetElapsedTime(item.Enqueued, now).TotalMilliseconds;
                result.Delivery = new(this, item.Started, ready, _lastWait, _frames.Reader.Count, _peak, _received, ++_taken, _missing);
            }
            CheckAge(ready, now);
            var delivered = result;
            result = null;
            return delivered;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || _stop.IsCancellationRequested)
        {
            return DeviceFrame.Canceled();
        }
        catch (OperationCanceledException)
        {
            string reason = $"队列取图超时（{_device.FrameQueueReadTimeoutMs} ms），未收到新帧。";
            Fault(reason);
            throw new TimeoutException(reason);
        }
        finally
        {
            result?.Dispose();
            Volatile.Write(ref _reading, 0);
        }
    }

    internal void Drain()
    {
        lock (_gate)
        {
            _stopped = true;
            _frames.Writer.TryComplete();
            while (_frames.Reader.TryRead(out var item))
            {
                _discarded++;
                item.Frame.Dispose();
            }
        }
    }
}

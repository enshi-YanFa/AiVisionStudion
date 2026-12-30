using System.Diagnostics;
using System.IO;

namespace AiVisionStudio.Services;

/// <summary>一次 SDK 轮询的结果；仅 Code=0 时 Frame 的所有权交给调用方。</summary>
public readonly record struct HikFramePoll<T>(int Code, T Frame);

/// <summary>
/// 与厂商程序集无关的取帧等待策略。官方 MvErrorDefine.h 将 0x80000007 定义为超时未收到数据，
/// 它在外部触发尚未到来时属于正常状态，不能按连接错误处理。
/// </summary>
public static class HikFrameWait
{
    public const int NoData = unchecked((int)0x80000007);
    public const int PollIntervalMs = 100;

    // 时间戳为 0 的机型不提供设备时钟。已获得有效基准后不再接受缺失的时间戳。
    internal static void ValidateFrame(uint lost, ulong timestamp, ulong previous, ulong triggerFloor, int position = 1)
    {
        if (lost != 0)
            throw new InvalidDataException($"海康第 {position} 帧丢包 {lost}，本次采集已丢弃");
        var floor = Math.Max(previous, triggerFloor);
        if (floor != 0 && timestamp <= floor)
            throw new InvalidDataException($"海康第 {position} 帧时间戳异常（当前 {timestamp}，须晚于 {floor}），本次采集已丢弃");
    }

    /// <summary>等待同一台相机的前一个操作释放句柄；停止等待不抛取消异常。</summary>
    public static bool EnterCamera(SemaphoreSlim gate, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(gate);
        try
        {
            gate.Wait(token);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// 短超时轮询 SDK。只有连续/软触发使用总超时；硬触发持续等待，外层通道仍可用令牌设置截止时间。
    /// 成功缓存始终释放一次，即使停止恰好发生在取帧或复制期间。
    /// </summary>
    public static DeviceFrame Acquire<T>(
        Func<uint, HikFramePoll<T>> poll,
        Action<T> release,
        Func<T, DeviceFrame> copyFrame,
        Func<bool> isConnected,
        bool waitForHardwareTrigger,
        int timeoutMs,
        CancellationToken token)
        => Acquire(poll, release, copyFrame, isConnected, waitForHardwareTrigger, timeoutMs, token, 0);

    // 软触发从实际发令开始计时，包含传图期间做的时钟核验和缓冲准备。
    internal static DeviceFrame Acquire<T>(
        Func<uint, HikFramePoll<T>> poll,
        Action<T> release,
        Func<T, DeviceFrame> copyFrame,
        Func<bool> isConnected,
        bool waitForHardwareTrigger,
        int timeoutMs,
        CancellationToken token,
        long waitStarted)
    {
        ArgumentNullException.ThrowIfNull(poll);
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(copyFrame);
        ArgumentNullException.ThrowIfNull(isConnected);
        if (!waitForHardwareTrigger && timeoutMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(timeoutMs), "连续/软件触发取帧超时必须大于零。");

        if (waitStarted == 0) waitStarted = Stopwatch.GetTimestamp();
        long ElapsedMs() => Stopwatch.GetElapsedTime(waitStarted).Ticks / TimeSpan.TicksPerMillisecond;
        while (!token.IsCancellationRequested)
        {
            long started = ElapsedMs();
            var remaining = waitForHardwareTrigger ? PollIntervalMs : timeoutMs - started;
            if (remaining <= 0)
                throw new TimeoutException($"海康等待图像超时（{timeoutMs} ms，0x80000007 未收到数据）；请检查曝光、触发和传输设置。");

            var wait = (uint)Math.Min(PollIntervalMs, remaining);
            var result = poll(wait);
            if (result.Code == 0)
                return CopyAndRelease(result.Frame, release, copyFrame, token);

            // 用户停止优先于同一次轮询的错误返回，避免停止后再弹“获取图像失败”。
            if (token.IsCancellationRequested)
                return DeviceFrame.Canceled();
            if (!isConnected())
                throw new DeviceDisconnectedException("海康相机已断开，已结束触发等待；请检查网络、USB 和相机电源。");
            if (result.Code != NoData)
                throw new IOException($"海康获取图像失败：0x{result.Code:X8}");

            // 部分驱动立即返回无数据。软触发和连续采集短暂退让，避免空转或额外等待整轮 100 ms。
            var backoff = waitForHardwareTrigger ? wait : Math.Min(wait, 2u);
            var rest = (int)Math.Max(0, backoff - (ElapsedMs() - started));
            if (rest > 0 && token.WaitHandle.WaitOne(rest))
                return DeviceFrame.Canceled();
        }
        return DeviceFrame.Canceled();
    }

    /// <summary>先复制 SDK 内存，再释放厂家缓存；停止后不发布已过期图像。</summary>
    private static DeviceFrame CopyAndRelease<T>(
        T frame,
        Action<T> release,
        Func<T, DeviceFrame> copyFrame,
        CancellationToken token)
    {
        DeviceFrame result = null;
        Exception copyError = null;
        try
        {
            if (token.IsCancellationRequested)
                return DeviceFrame.Canceled();

            result = copyFrame(frame);
            if (!token.IsCancellationRequested)
                return result;

            result.Dispose();
            result = null;
            return DeviceFrame.Canceled();
        }
        catch (Exception error)
        {
            copyError = error;
            throw;
        }
        finally
        {
            try
            {
                release(frame);
            }
            catch (Exception error) when (copyError != null || token.IsCancellationRequested)
            {
                // 保留转换故障或正常停止的原始语义；关闭设备仍会回收流缓存。
                Trace.TraceWarning("海康释放图像缓存：" + error.Message);
            }
            catch
            {
                // SDK 缓存释放失败时不能把已复制、但调用方收不到的 Mat 留在内存中。
                result?.Dispose();
                throw;
            }
           
        }
    }
}

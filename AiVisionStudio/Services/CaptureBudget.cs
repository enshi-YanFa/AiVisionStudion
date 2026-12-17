using System.Collections.Concurrent;
using System.Diagnostics;

namespace AiVisionStudio.Services;

internal static class CaptureBudget
{
    // An uninterruptible native call retains its slot until its frame and driver resources are released.
    private static readonly ConcurrentDictionary<string, TaskCompletionSource> Active = new();

    private static string CameraKey(DeviceProfile profile)
        => profile.Protocol == "USB / DirectShow" ? "USB:" + profile.CameraIndex :
            string.IsNullOrWhiteSpace(profile.SerialNumber) ? "#" + profile.CameraIndex : profile.SerialNumber;

    internal static Task WaitForIdleAsync(DeviceProfile profile, CancellationToken token)
        => Active.TryGetValue(CameraKey(profile), out var idle) ? idle.Task.WaitAsync(token) : Task.CompletedTask;

    internal static double ConfirmFrameReady(DeviceProfile profile, long requestedAt, long readyAt)
    {
        double ms = Stopwatch.GetElapsedTime(requestedAt, readyAt).TotalMilliseconds;
        if (profile.CaptureBudgetMs > 0 && ms >= profile.CaptureBudgetMs)
            throw new TimeoutException($"{profile.Name} 图像就绪耗时 {ms:F2} ms，超过单次采集预算 {profile.CaptureBudgetMs} ms");
        return ms;
    }

    internal static async Task<DeviceFrame> RunAsync(DeviceProfile profile,
        Func<CancellationToken, Task<DeviceFrame>> acquire, CancellationToken stop)
    {
        var budget = profile.CaptureRemaining;
        if (budget <= TimeSpan.Zero) throw BudgetExceeded();
        var key = CameraKey(profile);
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Active.TryAdd(key, idle))
            throw new InvalidOperationException($"{profile.Name} 上一次取图尚未结束，本次取图已跳过");

        var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
        cancel.CancelAfter((int)Math.Ceiling(budget.TotalMilliseconds));
        Task<DeviceFrame> worker = null;
        var delivered = false;
        try
        {
            worker = acquire(cancel.Token);
            var frame = await worker.WaitAsync(cancel.Token).ConfigureAwait(false);
            var elapsed = Stopwatch.GetElapsedTime(profile.CaptureStarted);
            if (stop.IsCancellationRequested || elapsed.TotalMilliseconds >= profile.CaptureBudgetMs || cancel.IsCancellationRequested)
            {
                if (stop.IsCancellationRequested) return DeviceFrame.Canceled();
                throw BudgetExceeded();
            }
            frame.CaptureElapsedMs = elapsed.TotalMilliseconds;
            delivered = true;
            return frame;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return DeviceFrame.Canceled();
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw BudgetExceeded();
        }
        finally
        {
            if (delivered || worker == null)
                Release();
            else
                _ = DrainAsync();
        }

        TimeoutException BudgetExceeded() => new($"{profile.Name} 取图超出 {profile.CaptureBudgetMs} ms 预算");

        async Task DrainAsync()
        {
            try
            {
                (await worker.ConfigureAwait(false))?.Dispose();
            }
            catch (Exception error) { Trace.TraceInformation("取图结束：" + error.Message); }
            finally { Release(); }
        }

        void Release()
        {
            cancel.Dispose();
            Active.TryRemove(key, out _);
            idle.TrySetResult();
        }
    }
}

namespace AiVisionStudio.Services;

/// <summary>在同一相机锁内完成一次软触发和整组取图，停流后恢复原来的帧数。</summary>
internal static class HikBurst
{
    internal static DeviceFrame Capture(int count, Func<long> readCount, Action<long> writeCount,
        Action start, Action trigger, Func<DeviceFrame> next, Action stop, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long original = readCount();
        bool changed = false;
        DeviceFrame first = null;
        try
        {
            try
            {
                if (original != count)
                {
                    writeCount(count);
                    changed = true;
                    if (readCount() != count)
                        throw new InvalidOperationException($"海康 AcquisitionBurstFrameCount 未生效，期望 {count} 帧，未发送触发");
                }
                token.ThrowIfCancellationRequested();
                start();
                try
                {
                    token.ThrowIfCancellationRequested();
                    trigger();
                    ReadFrames(count, next, token, ref first);
                }
                finally { stop(); }
            }
            finally
            {
                if (changed)
                {
                    writeCount(original);
                    if (readCount() != original)
                        throw new InvalidOperationException($"海康连拍后未能恢复 AcquisitionBurstFrameCount={original}，请检查相机配置");
                }
            }
            token.ThrowIfCancellationRequested();
            return first;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            first?.Dispose();
            return DeviceFrame.Canceled();
        }
        catch
        {
            first?.Dispose();
            throw;
        }
    }

    private static void ReadFrames(int count, Func<DeviceFrame> next, CancellationToken token, ref DeviceFrame first)
    {
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            DeviceFrame frame;
            try { frame = next(); }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"海康连拍第 {i + 1}/{count} 帧超时：{ex.Message}", ex);
            }
            if (i == 0)
            {
                first = frame;
                first.AdditionalFrames = new DeviceFrame[count - 1];
            }
            else first.AdditionalFrames[i - 1] = frame;
            token.ThrowIfCancellationRequested();
            if (frame.IsCanceled || frame.FailureMessage != null || frame.Image == null || frame.Image.Empty())
                throw new InvalidOperationException(frame.FailureMessage ?? $"海康连拍第 {i + 1}/{count} 帧无效");
        }
    }
}

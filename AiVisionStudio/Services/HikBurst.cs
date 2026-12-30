using System.IO;

namespace AiVisionStudio.Services;

// 仅供同一海康软触发连接在持有相机锁时使用。切换组大小时不经过中间帧数。
internal sealed class HikBurstSetting
{
    private long? _original;
    internal int? Active { get; private set; }

    internal void Select(int count, Action stop, Func<long> read, Action<long> write)
    {
        if (count < 1) throw new ArgumentOutOfRangeException(nameof(count));
        if (Active == count) return;
        stop();
        long current = Active ?? read();
        _original ??= current;
        if (current != count)
        {
            Active = null;
            write(count);
            if (read() != count)
                throw new InvalidOperationException($"连拍帧数回读不为 {count}，已跳过触发");
        }
        Active = count;
    }

    internal void Restore(Action stop, Func<long> read, Action<long> write)
    {
        if (_original is not long original) return;
        stop();
        if (Active != original)
        {
            write(original);
            if (read() != original) throw new InvalidOperationException($"未能恢复原连拍帧数 {original}");
        }
        Active = null;
        _original = null;
    }
}

/// <summary>海康和奥普特在同一相机锁内完成软触发或等待外部触发并整组取图，停流后恢复原来的帧数。</summary>
internal static class HikBurst
{
    // 取流及帧数由相机连接维护。一次命令只消费本组，失败时不交付部分图像。
    internal static DeviceFrame ReadGroup(int count, Func<DeviceFrame> next, CancellationToken token)
    {
        DeviceFrame first = null;
        try
        {
            ReadFrames(count, next, token, ref first);
            token.ThrowIfCancellationRequested();
            return first;
        }
        catch
        {
            first?.Dispose();
            throw;
        }
    }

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
                        throw new InvalidOperationException($"AcquisitionBurstFrameCount 未生效，期望 {count} 帧，未发送触发");
                }
                token.ThrowIfCancellationRequested();
                try
                {
                    start();
                    token.ThrowIfCancellationRequested();
                    trigger?.Invoke();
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
                        throw new InvalidOperationException($"连拍后未能恢复 AcquisitionBurstFrameCount={original}，请检查相机配置");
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
        DeviceFrame previous = null;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            DeviceFrame frame;
            try { frame = next(); }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"连拍第 {i + 1}/{count} 帧超时：{ex.Message}", ex);
            }
            if (i == 0)
            {
                first = frame;
                first.AdditionalFrames = new DeviceFrame[count - 1];
            }
            else first.AdditionalFrames[i - 1] = frame;
            token.ThrowIfCancellationRequested();
            if (frame.IsCanceled || frame.FailureMessage != null || frame.Image == null || frame.Image.Empty())
                throw new InvalidOperationException(frame.FailureMessage ?? $"连拍第 {i + 1}/{count} 帧无效");
            if (frame.LostPackets != 0)
                throw new InvalidDataException($"第 {i + 1} 帧丢包 {frame.LostPackets}，已丢弃整组");
            if (previous != null)
            {
                bool contiguous = frame.FrameNumber == unchecked(previous.FrameNumber + 1)
                    || previous.FrameNumber == uint.MaxValue && frame.FrameNumber is 0 or 1
                    || previous.FrameNumber == ushort.MaxValue && frame.FrameNumber == 1;
                if (!contiguous || (previous.DeviceTimestamp is > 0 && frame.DeviceTimestamp.GetValueOrDefault() <= previous.DeviceTimestamp.Value)
                    || frame.TriggerIndex != first.TriggerIndex || frame.Image.Size() != first.Image.Size()
                    || frame.Image.Type() != first.Image.Type())
                    throw new InvalidDataException($"多帧组不完整或触发编号变化（帧 {previous.FrameNumber} → {frame.FrameNumber}，触发 {first.TriggerIndex} → {frame.TriggerIndex}），已丢弃整组");
            }
            previous = frame;
        }
    }
}

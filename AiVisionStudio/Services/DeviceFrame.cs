using AiVisionStudio.Algorithm;
using System.Diagnostics;
using OpenCvSharp;

namespace AiVisionStudio.Services;

internal readonly record struct AcquisitionTiming(long WaitStarted, long BufferReady, long CopyFinished);

/// <summary>一次采集的独立结果。图像所有权交给接收方，停止状态不携带图像或点云。</summary>
public sealed class DeviceFrame : IDisposable
{
    /// <summary>用户停止了本次等待；调用方不得把此状态发布为新帧或 NG。</summary>
    public bool IsCanceled
    {
        get; init;
    }
    /// <summary>设备连接或本批数据校验失败的原因，供界面和流程报告。</summary>
    public string FailureMessage { get; init; }
    internal bool ConnectionFailed { get; init; }
    public double? CaptureElapsedMs { get; internal set; }
    public ulong? FrameId { get; internal set; }
    public ulong? DeviceTimestamp { get; internal set; }
    internal QueueDelivery Delivery { get; set; }
    internal ulong FrameNumber { get => FrameId ?? 0; set => FrameId = value; }
    internal uint TriggerIndex { get; set; }
    internal long TimestampFrequency { get; set; }
    internal uint LostPackets { get; set; }
    internal AcquisitionTiming? Timing { get; set; }
    internal string SsznDetails { get; set; }

    internal string WithCaptureDetails(string message)
        => SsznDetails == null ? message : message + " · " + SsznDetails;

    internal void LabelQueuedImage(OpContext context, DeviceProfile device, int slot)
    {
        if (Delivery is { } item)
            context.InputSourceLabels[slot] = $"{device.Name} · 帧 {FrameId} · 排队 {item.WaitMs:F1} ms";
    }

    internal void ConfirmReady(DeviceProfile device, long requestedAt, long readyAt)
    {
        // 多通道算子需等待最后一个通道，到整批发布时再校验一次先到的帧。
        if (Delivery is { } delivery) delivery.Owner.CheckAge(delivery.BufferReady, readyAt);
        if (device.TimesCaptureRequest)
            CaptureElapsedMs = CaptureBudget.ConfirmFrameReady(device, requestedAt, readyAt);
        else CaptureElapsedMs ??= Stopwatch.GetElapsedTime(requestedAt, readyAt).TotalMilliseconds;
    }

    internal void WriteTimings(DeviceProfile device, DeviceRuntime runtime, string operation,
        long requestedAt, long readyAt, Action<string, object> set)
    {
        if (CaptureElapsedMs is not double elapsed) return;
        set("CaptureElapsedMs", elapsed);
        if (FrameId is ulong id) set("FrameID", id);
        if (DeviceTimestamp is ulong timestamp) set("DeviceTimestamp", timestamp);
        if (Delivery is { } delivery)
        {
            set("QueueWaitMs", delivery.WaitMs);
            set("FrameAgeMs", Stopwatch.GetElapsedTime(delivery.BufferReady, readyAt).TotalMilliseconds);
            set("QueueCount", delivery.Depth);
            set("QueuePeak", delivery.Peak);
            set("QueueReceived", delivery.Received);
            set("QueueTaken", delivery.Taken);
            set("LostFrameCount", delivery.Missing);
        }
        if (Timing is { } timing)
        {
            set("CameraPrepareMs", Stopwatch.GetElapsedTime(Delivery?.CaptureStarted ?? requestedAt, timing.WaitStarted).TotalMilliseconds);
            set("FrameWaitMs", Stopwatch.GetElapsedTime(timing.WaitStarted, timing.BufferReady).TotalMilliseconds);
            set("FrameCopyMs", Stopwatch.GetElapsedTime(timing.BufferReady, timing.CopyFinished).TotalMilliseconds);
            set("FrameHandoffMs", Stopwatch.GetElapsedTime(timing.CopyFinished, readyAt).TotalMilliseconds);
        }
        if (device.TimesCaptureRequest && runtime.TracksCaptureSeries)
        {
            var stats = runtime.RecordElapsedTime(operation, elapsed);
            set("MaxCaptureElapsedMs", stats.MaxMs);
            set("TimedCaptureCount", stats.Count);
        }
    }
    public Mat Image
    {
        get; set;
    }
    public PointCloud Cloud
    {
        get; set;
    }
    /// <summary>创建正常停止结果，避免把设备等待取消转换为异常控制流。</summary>
    public static DeviceFrame Canceled() => new() { IsCanceled = true };
    internal DeviceFrame[] AdditionalFrames { get; set; } = [];
    /// <summary>释放尚未交给图像池的帧；成功发布后调用方须把 Image 置空。</summary>
    public void Dispose()
    {
        Image?.Dispose();
        foreach (var frame in AdditionalFrames) frame?.Dispose();
    }
}


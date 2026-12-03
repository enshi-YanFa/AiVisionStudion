using System.Diagnostics;

namespace AiVisionStudio.Services;

/// <summary>同一次来料的两个截止时间，共用接收指令时的单调时钟。</summary>
internal sealed record ShotTiming(long Started, int InspectionMs, int ReplyMs)
{
    internal double ElapsedMs => Stopwatch.GetElapsedTime(Started).TotalMilliseconds;

    internal CancellationTokenSource ArmReplyDeadline()
    {
        var deadline = new CancellationTokenSource();
        var remaining = ReplyMs - ElapsedMs;
        if (remaining <= 0) deadline.Cancel();
        else deadline.CancelAfter((int)Math.Ceiling(remaining));
        return deadline;
    }

    internal void CheckInspection()
    {
        if (ElapsedMs >= InspectionMs)
            throw new TimeoutException($"从触发到读码超过 {InspectionMs} ms，本件未通过检测");
    }

    internal TimeSpan RemainingForReply()
    {
        var remaining = TimeSpan.FromMilliseconds(ReplyMs) - Stopwatch.GetElapsedTime(Started);
        if (remaining <= TimeSpan.Zero)
            throw new TimeoutException($"从触发到回传超过 {ReplyMs} ms");
        return remaining;
    }
}

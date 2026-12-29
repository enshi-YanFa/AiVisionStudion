using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;

namespace AiVisionStudio.Services;

/// <summary>本轮只读了触发状态。保留原有轮询通知，图像使用方无需重新取帧。</summary>
internal sealed class InspectionIdleEventArgs : EventArgs
{
    internal static readonly InspectionIdleEventArgs Instance = new();
    private InspectionIdleEventArgs() { }
}

public partial class MainViewModel
{
    // 仅供界面恢复使用。检测引擎每轮仍从空的输出表和标注列表开始。
    // 仅保存标注引用、文字和标量，不额外复制图像、点云或整个算子输出表。
    internal sealed class InspectionPresentation
    {
        internal readonly Dictionary<string, object> Scalars = new(StringComparer.Ordinal);
        internal readonly IReadOnlyList<Box3> Boxes;
        internal readonly IReadOnlyList<Text3D> Texts;
        internal readonly IReadOnlyList<NativeOverlay3D> Native;
        internal readonly string DrawText;

        internal InspectionPresentation(OpContext context, string triggerId)
        {
            Boxes = context.Boxes.ToArray();
            Texts = context.Texts.ToArray();
            Native = context.NativeOverlays.ToArray();
            DrawText = string.Join(Environment.NewLine, context.DrawTexts);
            foreach (var (id, outputs) in context.OpOutputs)
            {
                if (id == triggerId) continue;
                foreach (var (name, value) in outputs.All)
                    if (IsScalar(value)) Scalars[id + "&" + name] = value;
            }
        }

        internal static bool IsScalar(object value) => value is null or string or decimal or DateTime
            or DateTimeOffset or TimeSpan or Guid || value.GetType().IsPrimitive || value.GetType().IsEnum;
    }

    private InspectionPresentation _lastInspection;
    internal InspectionPresentation WaitingPresentation { get; private set; }
    private bool IsSingleInspectionCycle => IsCycling && !UseNativeKernel &&
        Operations.FirstOrDefault() is { Enabled: true, Driver: "ES Device Exchange" } trigger &&
        InspectionCycle.IsTrigger(trigger);

    private void ClearInspectionPresentation() => WaitingPresentation = _lastInspection = null;

    private bool PublishInspectionWait()
    {
        WaitingPresentation = null;
        if (IsSingleInspectionCycle && _engine.IsCompleted && !_engine.IsPaused &&
            _engine.LastFailCount == 0 && _interactiveCancellation?.IsCancellationRequested != true &&
            _engine.Context.Inspection is { Multi: null, PendingAlarm: null } cycle)
        {
            if (!cycle.Accepted && _engine.LastOkCount == 1 && Operations[0].State == OpState.Ok)
            {
                WaitingPresentation = _lastInspection;
                DeviceRuntime.RunHealth?.RecordIdlePoll();
                Status = cycle.Message;
                ImageChanged?.Invoke(this, InspectionIdleEventArgs.Instance);
                return true;
            }
            if (cycle.Accepted)
            {
                _lastInspection = new InspectionPresentation(_engine.Context, Operations[0].Uuid);
                return false;
            }
        }
        _lastInspection = null;
        return false;
    }
}

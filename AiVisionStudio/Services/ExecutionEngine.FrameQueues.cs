using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public partial class ExecutionEngine
{
    internal Action<Action, IReadOnlyCollection<int>> QueuePreviewReady { get; set; }

    // 每个工作线程只处理一台相机，复用本分支的模型、设备配置与局部变量。
    // 取图阻塞、推理延时和 UI 刷新不构成工位间的同步点。
    private void RunQueueBranch(ParallelBranch branch, CameraQueueSession queues,
        QueuePreview[] previews, int index, Action<string, bool> log)
    {
        var engine = branch.Engine;
        var child = engine.Context;
        var token = Context.CancellationToken;
        var first = branch.Program.First(op => op.Enabled);
        var camera = DeviceAcquireOp.CaptureProfile(child.Devices, ParamBag.FromYaml(first.ParametersRaw as YamlNode));
#if false // EI400H 已停用
        var decisionId = queues.Sorter?.OperationId(camera.Id);
        var decisionStep = decisionId == null ? null : branch.Program.Single(op => op.Uuid == decisionId);
#endif
        void Report(string message, bool error)
        {
            if (error && !token.IsCancellationRequested) log($"{camera.Name}：{message}", true);
        }
        while (true)
        {
            token.ThrowIfCancellationRequested();
            foreach (int slot in branch.Writes) child.ClearCaptureSlot(slot);
            child.DrawTexts.Clear();
            child.Boxes.Clear();
            child.Texts.Clear();
            child.NativeOverlays.Clear();
            child.FrameStartedAt = DateTimeOffset.Now;
#if false // EI400H 已停用
            // 本帧若跳过判定步骤，不得沿用上一件结果。
            if (decisionId != null) child.OpOutputs.Remove(decisionId);
#endif
            engine.Run(branch.Program, Report, token);
            token.ThrowIfCancellationRequested();
            if (!engine.IsCompleted || first.State != OpState.Ok ||
                !child.OpOutputs.TryGetValue(first.Uuid, out var result) || result.Get("FrameID") is not ulong id)
                throw new InvalidOperationException(first.ErrorMessage ?? "子程序未完成本帧取图。");
#if false // EI400H 已停用
            if (decisionId != null)
            {
                child.OpOutputs.TryGetValue(decisionId, out var verdict);
                queues.Sorter.Verdict(camera.Id, id, decisionStep, verdict, engine.LastFailCount);
            }
#endif
            queues.Completed(camera.Id, id);
            if (QueuePreviewReady == null) continue;
            // 此时本帧算法已全部执行结束。仅显示快照合并为最新一张，采集 FIFO 从不覆盖。
            var next = QueuePreview.Capture(branch, token);
            Interlocked.Exchange(ref previews[index], next)?.Dispose();
        }
    }

    private void PublishQueuePreviews(string callId, QueuePreview[] previews, Task joined)
    {
        Task[] wait = [joined];
        var batch = new QueuePreview[previews.Length];
        while (!Context.CancellationToken.IsCancellationRequested && Task.WaitAny(wait, 40) < 0)
        {
            try
            {
                for (int i = 0; i < previews.Length; ++i)
                    batch[i] = Interlocked.Exchange(ref previews[i], null);
                if (batch.All(item => item == null)) continue;
                var slots = batch.Where(item => item != null).SelectMany(item => item.Images.Keys).ToArray();
                QueuePreviewReady?.Invoke(() =>
                {
                    for (int i = 0; i < batch.Length; ++i)
                        batch[i]?.Publish(Context, $"parallel-summary:{callId}/queue{i}");
                }, slots);
            }
            finally
            {
                foreach (var item in batch) item?.Dispose();
                Array.Clear(batch);
            }
        }
    }

    // UI 只接收脱离工作线程的结果副本。同一快照内的图像引用保持一致。
    private sealed class QueuePreview : IDisposable
    {
        private sealed record Row(Operation Original, OpState State, double Milliseconds, string Error,
            string Summary, bool Failed, IReadOnlyList<string> Reasons, VarPool Output);

        private readonly ExecutionValueSnapshot _snapshot;
        private readonly List<Row> _rows = [];
        private readonly Dictionary<int, string> _labels = [];
        internal Dictionary<int, Mat> Images { get; } = new();

        private QueuePreview(CancellationToken token) => _snapshot = new(token);

        internal static QueuePreview Capture(ParallelBranch branch, CancellationToken token)
        {
            var preview = new QueuePreview(token);
            try
            {
                var ctx = branch.Engine.Context;
                foreach (int slot in branch.Writes)
                {
                    preview.Images[slot] = preview._snapshot.Copy(ctx.Images.Get(slot));
                    if (ctx.InputSourceLabels.TryGetValue(slot, out var label))
                        preview._labels[slot] = label;
                }
                foreach (var op in branch.Program)
                {
                    var output = ctx.OpOutputs.TryGetValue(op.Uuid, out var pool) ? preview._snapshot.Pool(pool) : null;
                    preview._rows.Add(new(branch.Originals[op.Uuid], op.State, op.ElapsedMs, op.ErrorMessage,
                        op.RuntimeSummary, op.JudgmentFailed, op.FailureReasons.ToArray(), output));
                }
                return preview;
            }
            catch { preview.Dispose(); throw; }
        }

        internal void Publish(OpContext context, string owner)
        {
            foreach (var (slot, image) in Images)
            {
                context.ClearCaptureSlot(slot);
                if (image != null) context.SetImage(slot, image);
                if (_labels.TryGetValue(slot, out var label)) context.InputSourceLabels[slot] = label;
            }
            OutputImages(context).Replace(owner, _snapshot.TakeImages(), context.Images.All.Values);
            foreach (var row in _rows)
            {
                var op = row.Original;
                if (row.Output == null) context.OpOutputs.Remove(op.Uuid);
                else context.OpOutputs[op.Uuid] = row.Output;
                op.State = row.State;
                op.ElapsedMs = row.Milliseconds;
                op.ErrorMessage = row.Error;
                op.RuntimeSummary = row.Summary;
                op.JudgmentFailed = row.Failed;
                op.FailureReasons = row.Reasons;
            }
        }

        public void Dispose() => _snapshot.Dispose();
    }
}

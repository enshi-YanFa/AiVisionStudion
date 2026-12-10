using System;
using System.Collections.Generic;
using System.IO;
using AiVisionStudio.Dl;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>
/// 深度学习缺陷分割算子（DL Weld Gap Segmentation）：2D 外观辅助判据，输出候选框与标注图。
/// 结论固定为 REVIEW —— 2D 外观不能替代 3D 深度结论。
/// </summary>
public sealed class DlWeldGapOp : IInspectionOperator
{
    public string Driver => "DL Weld Gap Segmentation";

    public bool Run(OpContext ctx, ParamBag p)
    {
        int input = p.Int("IM In", 0), output = p.Int("IM Out", 1);
        WeldInspectionDisplay.ValidateSlots(input, output, null);
        WeldInspectionDisplay.Reset(ctx, "DL.", output, null);
        var src = ctx.Images.Get(input) ?? throw new InvalidOperationException("深度学习分割：输入图像为空");

        string modelDir = ctx.ResolvePath(p.Str("Model Dir", @"D:\AIVisionWPF\models\gap_bootstrap_v1"));
        bool useCuda = p.Bool("Use CUDA", true);
        bool useTrt = p.Bool("Use TensorRT", false);
        var mode = useTrt ? DeviceMode.TensorRt : useCuda ? DeviceMode.Cuda : DeviceMode.Cpu;
        double threshold = p.Dbl("Threshold", 0.75);
        double outer = p.Dbl("Outer Radius", 0);
        double inner = p.Dbl("Inner Radius", 0);
        double cx = p.Dbl("Center X", 0), cy = p.Dbl("Center Y", 0);
        if (outer <= 0) outer = Math.Min(src.Width, src.Height) * 0.35;
        if (inner <= 0) inner = outer * 0.85;
        if (cx <= 0) cx = src.Width / 2.0;
        if (cy <= 0) cy = src.Height / 2.0;
        WeldInspectionDisplay.Range(threshold, .01, 1, "置信度门限");
        WeldInspectionDisplay.Range(inner, 1, Math.Max(src.Width, src.Height), "内半径");
        WeldInspectionDisplay.Range(outer, inner + 1, Math.Max(src.Width, src.Height) * 2, "外半径");

        var session = ctx.GetOrCreateModelResource("dl-weld-gap/" + (string.IsNullOrEmpty(ctx.OperationUuid) ? Driver : ctx.OperationUuid), () => new OwnedDlWeldSession());
        using var result = session.Detect(modelDir, mode, src, cx, cy, outer, inner, threshold, ctx.CancellationToken);
        var candidates = result.Candidates; var overlay = result.Overlay;
        ctx.SetImage(output, overlay);
        result.TransferOverlay();

        ctx.Vars.Set("DL.State", "REVIEW");
        ctx.Vars.Set("DL.Candidates", candidates.Count);
        ctx.Vars.Set("DL.MaxScore", candidates.Count == 0 ? 0 : candidates[0].Score);
        ctx.Vars.Set("DL.AngleDeg", candidates.Count == 0 ? -1 : candidates[0].AngleDeg);
        ctx.Vars.Set("DL.Device", result.Provider);
        ctx.Vars.Set("DL.InferMs", result.InferenceMs);
        ctx.Vars.Set("DL.Candidates1", candidates.Select(c => new Dictionary<string, object>
        {
            ["Id"] = c.Id, ["Label"] = c.Label, ["Score"] = c.Score, ["AngleDeg"] = c.AngleDeg,
            ["Radius"] = c.RadiusPx, ["X"] = c.X, ["Y"] = c.Y, ["W"] = c.W, ["H"] = c.H, ["Area"] = c.AreaPx
        }).ToArray());
        ctx.Vars.Set("DL.Message", candidates.Count == 0
            ? $"2D 外观未见缺口候选（{result.Provider} {result.InferenceMs:F0}ms）"
            : $"2D 外观 {candidates.Count} 个候选，最高 {candidates[0].Score * 100:F1}% @ {candidates[0].AngleDeg:F1}°（{result.Provider}）；仅作辅助，不替代 3D 结论");
        WeldInspectionDisplay.Complete(ctx, "DL.", false, true, p.Str("Message", ""));

        var save = p.Str("Save Overlay");
        if (!string.IsNullOrWhiteSpace(save))
        {
            string path = ctx.ResolveOutputPath(save);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            Cv2.ImWrite(path, overlay);
        }
        ctx.Log($"深度学习分割：{result.Provider} {result.InferenceMs:F0}ms，{candidates.Count} 个候选" +
                (result.CudaError != null ? $"（CUDA 未启用：{result.CudaError}）" : ""), false);
        return true;
    }
}

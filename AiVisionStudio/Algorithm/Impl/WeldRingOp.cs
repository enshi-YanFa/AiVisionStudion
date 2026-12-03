using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>2D ring inspection, raw image, annotated result and polar view in separate IM slots.</summary>
public sealed class WeldRingOp : IInspectionOperator
{
    public string Driver => "Ring Weld Inspection";
    public bool Run(OpContext ctx, ParamBag p)
    {
        int input = p.Int("IM In", 0), output = p.Int("IM Out", 1), polar = p.Int("IM Polar", 4);
        bool showPolar = p.Bool("Show Polar");
        WeldInspectionDisplay.ValidateSlots(input, output, showPolar ? polar : null);
        WeldInspectionDisplay.Reset(ctx, "Weld.", output, showPolar ? polar : null);
        var src = ctx.Images.Get(input);
        if (src == null || src.Empty()) throw new InvalidOperationException("环形焊缝检测：输入图像为空");
        using var gray = Img.ToGray8(src);
        var options = new WeldRingInspect.Options
        {
            BandInner = p.Dbl("Band Inner", 1), BandOuter = p.Dbl("Band Outer", 1.62),
            GapContrastRatio = p.Dbl("Gap Contrast Ratio", .5), GapBrightRatio = p.Dbl("Gap Bright Ratio", .62),
            GapBrightLow = p.Dbl("Gap Bright Low", .45), GapBrightHigh = p.Dbl("Gap Bright High", 1.25),
            RidgeWindow = p.Int("Ridge Window", 25), MinSegmentDeg = p.Dbl("Min Segment Deg", 12),
            MinCoveragePercent = p.Dbl("Min Coverage", 95)
        };
        WeldInspectionDisplay.Range(options.BandInner, .01, 10, "环带内径比");
        WeldInspectionDisplay.Range(options.BandOuter, options.BandInner + .001, 10, "环带外径比");
        WeldInspectionDisplay.Range(options.GapContrastRatio, 0, 5, "对比度比例");
        WeldInspectionDisplay.Range(options.GapBrightRatio, 0, 5, "亮度比例");
        WeldInspectionDisplay.Range(options.GapBrightLow, 0, 5, "亮度下限");
        WeldInspectionDisplay.Range(options.GapBrightHigh, options.GapBrightLow, 5, "亮度上限");
        WeldInspectionDisplay.Range(options.RidgeWindow, 3, 120, "脊线窗口");
        WeldInspectionDisplay.Range(options.MinSegmentDeg, .25, 360, "最短缺陷弧长");
        WeldInspectionDisplay.Range(options.MinCoveragePercent, 0, 100, "覆盖率下限");
        Point2d? center = null; double radius = 0;
        if (p.Bool("Use Fixed Circle"))
        {
            double cx = p.Dbl("Center X"), cy = p.Dbl("Center Y"); radius = p.Dbl("Radius");
            WeldInspectionDisplay.Range(cx, 0, gray.Width - 1, "圆心 X");
            WeldInspectionDisplay.Range(cy, 0, gray.Height - 1, "圆心 Y");
            WeldInspectionDisplay.Range(radius, 1, Math.Max(gray.Width, gray.Height), "半径");
            center = new(cx, cy);
        }
        ctx.CancellationToken.ThrowIfCancellationRequested();
        var report = WeldRingInspect.Inspect(gray, options, "inline", fixedCenter: center, fixedRadius: radius);
        if (report.Radius <= 0) throw new InvalidOperationException(report.Message);
        ctx.CancellationToken.ThrowIfCancellationRequested();
        ctx.SetImage(output, WeldRingInspect.RenderOverlay(gray, report, options));
        if (showPolar) ctx.SetImage(polar, WeldRingInspect.Unwrap(gray, report.CenterX, report.CenterY, report.Radius, options));
        ctx.Vars.Set("Weld.State", report.Ok ? "OK" : "NG");
        ctx.Vars.Set("Weld.Ok", report.Ok);
        ctx.Vars.Set("Weld.Coverage", report.CoveragePercent);
        ctx.Vars.Set("Weld.Black", report.BlackPercent);
        ctx.Vars.Set("Weld.Radius", report.Radius);
        ctx.Vars.Set("Weld.CenterX", report.CenterX); ctx.Vars.Set("Weld.CenterY", report.CenterY);
        ctx.Vars.Set("Weld.Gaps", string.Join(";", report.Gaps));
        ctx.Vars.Set("Weld.GapSegments", report.Gaps.Select(s => WeldInspectionDisplay.Arc(s.FromDeg, s.ToDeg, s.Length)).ToArray());
        ctx.Vars.Set("Weld.BlackSegments", report.Blacks.Select(s => WeldInspectionDisplay.Arc(s.FromDeg, s.ToDeg, s.Length)).ToArray());
        ctx.Vars.Set("Weld.Message", report.Message);
        WeldInspectionDisplay.Complete(ctx, "Weld.", report.Ok, false, report.Message);
        ctx.Log($"2D 环形焊缝：{(report.Ok ? "OK" : "NG")}，覆盖 {report.CoveragePercent:0.0}%，焊黑 {report.BlackPercent:0.0}%", false);
        return report.Ok || !p.Bool("Fail On NG", true);
    }
}

using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

public sealed class WeldRing3DOp : IInspectionOperator
{
    public string Driver => "Ring Weld 3D Inspection";
    public bool Run(OpContext ctx, ParamBag p)
    {
        int input = p.Int("IM In", 0), output = p.Int("IM Out", 1), profile = p.Int("IM Profile", 5);
        bool showProfile = p.Bool("Show Profile");
        WeldInspectionDisplay.ValidateSlots(input, output, showProfile ? profile : null);
        WeldInspectionDisplay.Reset(ctx, "Weld3D.", output, showProfile ? profile : null);
        var cloud = ctx.Clouds.Get(input) ?? throw new InvalidOperationException("环形焊道 3D：输入点云为空");
        var options = new WeldRing3DInspect.Options
        {
            ProminenceMm = p.Dbl("Prominence Mm", .08), ShoulderLevelMm = p.Dbl("Shoulder Level Mm", .15),
            ShoulderRoughnessMm = p.Dbl("Shoulder Roughness Mm", .08), MinGapArcDeg = p.Dbl("Min Gap Arc Deg", 15),
            MinWeldCoverage = p.Dbl("Min Coverage", .85), MinObservedPercent = p.Dbl("Min Observed Percent", 65),
            MinValidRayFraction = p.Dbl("Min Valid Ray Fraction", .8), MaxGapFillSamples = p.Int("Max Gap Fill Samples", 4),
            RefineCenter = p.Bool("Refine Center"), AutoFlipRoi = p.Bool("Auto Flip ROI")
        };
        WeldInspectionDisplay.Range(options.ProminenceMm, .0001, 100, "焊道凸起门限");
        WeldInspectionDisplay.Range(options.ShoulderLevelMm, 0, 100, "肩面高差");
        WeldInspectionDisplay.Range(options.ShoulderRoughnessMm, 0, 100, "肩面粗糙度");
        WeldInspectionDisplay.Range(options.MinGapArcDeg, 1, 360, "最短缺口角度");
        WeldInspectionDisplay.Range(options.MinWeldCoverage, 0, 1, "覆盖率下限");
        WeldInspectionDisplay.Range(options.MinObservedPercent, 1, 100, "可测角度比例");
        WeldInspectionDisplay.Range(options.MinValidRayFraction, .1, 1, "射线有效比例");
        WeldInspectionDisplay.Range(options.MaxGapFillSamples, 0, 100, "缺测插值上限");
        if (p.Bool("使用配方 ROI"))
        {
            options.FixedCx = p.Dbl("Center X"); options.FixedCy = p.Dbl("Center Y");
            options.FixedInner = p.Dbl("Inner Radius", 3.05); options.FixedOuter = p.Dbl("Outer Radius", 4.2);
            WeldInspectionDisplay.Range(options.FixedCx, -1e6, 1e6, "圆心 X"); WeldInspectionDisplay.Range(options.FixedCy, -1e6, 1e6, "圆心 Y");
            WeldInspectionDisplay.Range(options.FixedInner, .001, 10000, "内半径");
            WeldInspectionDisplay.Range(options.FixedOuter, options.FixedInner + .001, 10000, "外半径");
            options.UseFixedAnnulus = options.UseFixedCircle = true; options.FixedR = (options.FixedInner + options.FixedOuter) / 2;
        }
        var result = WeldRing3DInspect.Inspect(cloud, options, out var overlay, ctx.CancellationToken);
        if (overlay == null) throw new InvalidOperationException("环形焊道 3D：" + result.Message);
        ctx.SetImage(output, overlay);
        if (showProfile) ctx.SetImage(profile, WeldInspectionDisplay.ProfileChart(result, options.ProminenceMm));
        if (p.Bool("Show Cloud Overlay", true)) WeldInspectionDisplay.AddCloudOverlays(ctx, input, result);
        bool hasHeight = double.IsFinite(result.MedianProminence);
        ctx.Vars.Set("Weld3D.State", result.State); ctx.Vars.Set("Weld3D.Ok", result.Ok);
        ctx.Vars.Set("Weld3D.Coverage", result.CoveragePercent); ctx.Vars.Set("Weld3D.Observed", result.ObservedPercent);
        ctx.Vars.Set("Weld3D.Missing", result.MissingPercent); ctx.Vars.Set("Weld3D.HasHeight", hasHeight);
        ctx.Vars.Set("Weld3D.Prominence", hasHeight ? result.MedianProminence : null);
        ctx.Vars.Set("Weld3D.Gaps", string.Join(";", result.Gaps));
        ctx.Vars.Set("Weld3D.GapSegments", result.Gaps.Select(a => WeldInspectionDisplay.Arc(a.FromDeg, a.ToDeg, a.Span)).ToArray());
        ctx.Vars.Set("Weld3D.DarkSegments", result.DarkArcs.Select(a => WeldInspectionDisplay.Arc(a.FromDeg, a.ToDeg, a.Span)).ToArray());
        ctx.Vars.Set("Weld3D.Radius", result.Radius); ctx.Vars.Set("Weld3D.CenterX", result.Cx); ctx.Vars.Set("Weld3D.CenterY", result.Cy);
        ctx.Vars.Set("Weld3D.Rays", result.RayStates.Select((state, i) => new Dictionary<string, object> {
            ["AngleDeg"] = i + .5, ["State"] = state, ["ValidFraction"] = result.RayValidFractions[i],
            ["ProminenceMm"] = double.IsFinite(result.RayProminences[i]) ? result.RayProminences[i] : null }).ToArray());
        ctx.Vars.Set("Weld3D.Message", result.Message);
        WeldInspectionDisplay.Complete(ctx, "Weld3D.", result.Ok, result.State == "REVIEW", result.Message);
        var save = p.Str("Save Overlay");
        if (!string.IsNullOrWhiteSpace(save))
        {
            string path = ctx.ResolveOutputPath(save);
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            if (!Cv2.ImWrite(path, overlay)) throw new System.IO.IOException("标注图保存失败：" + path);
        }
        ctx.Log($"3D 环形焊道：{result.State}，覆盖 {result.CoveragePercent:0.0}%，可测 {result.ObservedPercent:0.0}%；{result.Message}", false);
        return !(p.Bool("Fail On NG", true) && result.State == "NG") && !(p.Bool("Fail On Review") && result.State == "REVIEW");
    }
}

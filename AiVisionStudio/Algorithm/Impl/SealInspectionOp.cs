using System.IO;
using System.Text.Json;
using OpenCvSharp;
using SealInspection.Contracts;
using SealInspection.DeepLearning;
using SealInspection.Geometry;
using SealInspection.Fusion;
using SealCircle = SealInspection.Contracts.Circle;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Adapters for the source-identical SealInspection kernel. CPU inference is
/// used by default so deployed projects do not depend on the reference's CUDA venv.</summary>
public sealed class SealInspectionOp(string mode, SealInferenceSession inference = null) : IInspectionOperator
{
    public string Driver => $"Seal {mode} Inspection";
    public bool Run(OpContext ctx, ParamBag p)
    {
        bool imageEnabled = mode != "3D", scanEnabled = mode != "2D", jointEnabled = mode == "Joint";
        int photoSlot = p.Int("IM In", 0), photoResult = p.Int("IM Out", mode == "3D" ? 3 : 1);
        int cloudSlot = p.Int("IM Cloud", 2), cloudResult = mode == "3D" ? photoResult : p.Int("IM Cloud Out", 3);
        int polarSlot = p.Int("IM Polar", 4), profileSlot = p.Int("IM Profile", 5);
        var slots = new List<int>();
        if (imageEnabled) slots.AddRange([photoSlot, photoResult]);
        if (scanEnabled) slots.AddRange([cloudSlot, cloudResult, polarSlot, profileSlot]);
        if (slots.Any(s => s < 0 || s > 31) || slots.Distinct().Count() != slots.Count) throw new ArgumentException("原图、点云、结果、展开图和截面图需要使用不同的 IM 窗口（0~31）");
        foreach (int slot in slots.Where(s => s != photoSlot && s != cloudSlot)) WeldInspectionDisplay.Reset(ctx, "Seal.", slot, null);
        var token = ctx.CancellationToken;
        string photoFile = p.Str("Photo File"), scanFile = p.Str("File");
        if (jointEnabled && (string.IsNullOrWhiteSpace(photoFile) || string.IsNullOrWhiteSpace(scanFile)))
            throw new ArgumentException("联合复核需要绑定原始照片和 ECD 文件，以校验配准记录的内容指纹");
        var cameraRoi = new Annulus(p.Dbl("Camera X", 2568), p.Dbl("Camera Y", 1560), p.Dbl("Camera Inner", 425), p.Dbl("Camera Outer", 520));
        var scanRoi = new Annulus(p.Dbl("Center X", 6.7), p.Dbl("Center Y", 6.6), p.Dbl("Inner Radius", 3.05), p.Dbl("Outer Radius", 4.2));
        var options = Options(p); options.Validate();
        AppearanceResult appearance = null; GeometryResult geometry = null; JointInspectionResult joint = null;
        SealCircle step = null, opening = null;
        ImageRgb rgb = null; Mat photo = null;
        string modelPath = null;
        if (imageEnabled)
        {
            cameraRoi.Validate();
            if (!string.IsNullOrWhiteSpace(photoFile))
            {
                photoFile = ctx.ResolvePath(photoFile);
                var loaded = Cv2.ImRead(photoFile, ImreadModes.Color);
                if (loaded.Empty()) { loaded.Dispose(); throw new IOException("相机图像无法读取：" + photoFile); }
                ctx.SetImage(photoSlot, loaded);
            }
            photo = ctx.Images.Get(photoSlot); rgb = SealInspectionData.ToRgb(photo);
            if (p.Bool("Auto Camera ROI"))
            {
                using var gray = Img.ToGray8(photo);
                if (!WeldRingInspect.FindBossCircle(gray, out double x, out double y, out double radius)) throw new InvalidOperationException("自动焊环定位失败，请设置相机圆心及半径");
                cameraRoi = new Annulus(x, y, radius * p.Dbl("Camera Band Inner", 1), radius * p.Dbl("Camera Band Outer", 1.62));
                cameraRoi.Validate();
            }
            modelPath = ctx.ResolvePath(p.Str("Model File"));
            if (!System.IO.File.Exists(modelPath)) throw new FileNotFoundException("未找到 ONNX 分割模型，请配置模型文件", modelPath);
            // Keep the reference's preprocessing, softmax, ROI and component filtering unchanged.
            ctx.Log("密封钉 2D：ONNX CPU 分割推理", false);
            if (inference != null) appearance = inference.Detect(modelPath, rgb, cameraRoi, token);
            else
            {
                using var detector = new SealInferenceSession();
                appearance = detector.Detect(modelPath, rgb, cameraRoi, token);
            }
        }
        if (scanEnabled)
        {
            scanRoi.Validate(); ScanGrid scan;
            if (!string.IsNullOrWhiteSpace(scanFile))
            {
                scanFile = ctx.ResolvePath(scanFile); scan = EcdReader.Read(scanFile);
                ctx.Images.Remove(cloudSlot); ctx.Profiles.Remove(cloudSlot); ctx.Clouds.Set(cloudSlot, SealInspectionData.ToCloud(scan));
            }
            else scan = SealInspectionData.FromCloud(ctx.Clouds.Get(cloudSlot) ?? throw new ArgumentException("输入点云为空"));
            if (scanRoi.Cx - scanRoi.OuterRadius < 0 || scanRoi.Cy - scanRoi.OuterRadius < 0 || scanRoi.Cx + scanRoi.OuterRadius > (scan.Width - 1) * scan.Dx || scanRoi.Cy + scanRoi.OuterRadius > (scan.Height - 1) * scan.Dy)
                throw new ArgumentException("扫描环带 ROI 超出点云物理范围，请核对圆心、半径和单位 mm");
            step = p.Bool("Use Step Center") ? new SealCircle(p.Dbl("Step X"), p.Dbl("Step Y"), p.Dbl("Step Radius", 3.2)) : null;
            opening = p.Bool("Use Opening") ? new SealCircle(p.Dbl("Opening X"), p.Dbl("Opening Y"), p.Dbl("Opening Radius", .3)) : null;
            geometry = new GeometricDetector().Detect(scan, scanRoi, opening, step, options, token, new InlineProgress(s => ctx.Log(s, false)));
        }
        SampleRecipe sample = null;
        if (jointEnabled)
        {
            sample = new SampleRecipe { Id = p.Str("Sample Id"), EcdPath = scanFile, PhotoPath = photoFile, ScanRoi = scanRoi, CameraRoi = cameraRoi, StepCenter = step, Opening = opening, PairingStatus = p.Str("Pairing Status", "APPROXIMATE_REVIEW_ONLY") };
            string root = ctx.ResolvePath(p.Str("Registration Root", "."));
            var mapping = RegistrationLoader.Load(root, sample);
            joint = new JointInspector().Inspect(appearance, rgb.Width, rgb.Height, cameraRoi, geometry, options, mapping.Registration, mapping.Message, token);
        }
        token.ThrowIfCancellationRequested();
        bool hasCandidates = appearance?.Candidates.Count > 0 || geometry?.Candidates.Count > 0 || geometry?.GapArcs.Count > 0 || geometry?.LeakWeldCandidate == true;
        bool localizationValidated = !imageEnabled || !p.Bool("Auto Camera ROI") || p.Bool("Auto ROI Validated");
        bool detectedNg = localizationValidated && hasCandidates;
        string state = detectedNg ? "NG" : "REVIEW";
        if (appearance != null)
        {
            ctx.SetImage(photoResult, SealInspectionDisplay.Photo(photo, cameraRoi, appearance, state));
            ctx.Vars.Set("Seal.Appearance", SealInspectionData.Output(appearance));
            ctx.Vars.Set("Seal.AppearanceCount", appearance.Candidates.Count);
            ctx.Vars.Set("Seal.ModelSha256", appearance.ModelSha256);
            ctx.Vars.Set("Seal.CameraRoi", SealInspectionData.Output(cameraRoi));
        }
        if (geometry != null)
        {
            SealInspectionDisplay.Surface(ctx, cloudResult, geometry, joint, state);
            ctx.SetImage(polarSlot, SealInspectionDisplay.Polar(geometry));
            var measurements = geometry.Candidates.Concat(joint?.Candidates.Where(c => c.GuidedMeasurement != null).Select(c => c.GuidedMeasurement) ?? []).ToArray();
            int selected = p.Int("Profile Index", 0);
            ctx.SetImage(profileSlot, SealInspectionDisplay.Profiles(selected >= 0 && selected < measurements.Length ? measurements[selected] : null));
            ctx.Vars.Set("Seal.Geometry", SealInspectionData.Output(geometry));
            ctx.Vars.Set("Seal.GeometryCount", geometry.Candidates.Count);
            ctx.Vars.Set("Seal.Coverage", geometry.WeldCoveragePercent);
            ctx.Vars.Set("Seal.Observed", geometry.ContinuityObservedPercent);
            ctx.Vars.Set("Seal.Evaluable", geometry.EvaluablePercent);
        }
        if (joint != null) { ctx.Vars.Set("Seal.Joint", SealInspectionData.Output(joint)); ctx.Vars.Set("Seal.FusionState", joint.Status); }
        string message = detectedNg ? "NG：当前阈值下检出缺陷区域或焊峰缺失，详见候选和截面测量。" : "未检出足够缺陷证据；尚不能判 OK。";
        if (!localizationValidated) message = "定位评估：自动环带尚未确认，可能包含手绘标记；候选已显示，暂不作质量判定。";
        message += (appearance != null ? " 2D 模型为实验版本。" : "") + (joint != null ? " " + joint.RegistrationMessage : "");
        var report = new Dictionary<string, object> { ["Status"] = state, ["DetectedNg"] = detectedNg, ["LocalizationValidated"] = localizationValidated, ["DecisionPolicy"] = "ValidatedRoiAndAnyAppearanceOrGeometryCandidateOrWeldGap", ["AccuracyValidated"] = false, ["GeometryOptions"] = options,
            ["Sample"] = sample, ["CameraRoi"] = imageEnabled ? cameraRoi : null, ["StepCenter"] = step, ["Opening"] = opening, ["TwoD"] = appearance, ["ThreeD"] = geometry, ["Joint"] = joint };
        string export = p.Str("Report File");
        if (!string.IsNullOrWhiteSpace(export))
        {
            string path = ctx.ResolveOutputPath(export); Directory.CreateDirectory(Path.GetDirectoryName(path));
            System.IO.File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            if (jointEnabled) System.IO.File.WriteAllLines(Path.ChangeExtension(path, ".csv"), ReportCsv.Lines(new InspectionReport { Sample = sample, GeometryOptions = options, TwoD = appearance, ThreeD = geometry, Joint = joint, FusionState = joint.Status }));
        }
        ctx.Vars.Set("Seal.State", state); ctx.Vars.Set("Seal.DetectedNg", detectedNg); ctx.Vars.Set("Seal.AccuracyValidated", false); ctx.Vars.Set("Seal.Message", message);
        ctx.Vars.Set("Seal.HasCandidates", hasCandidates); ctx.Vars.Set("Seal.LocalizationValidated", localizationValidated);
        WeldInspectionDisplay.Complete(ctx, "Seal.", false, true, message);
        ctx.Log($"密封钉 {mode}：完成，2D 候选 {appearance?.Candidates.Count ?? 0}，3D 候选 {geometry?.Candidates.Count ?? 0}；{state}", false);
        return !(detectedNg ? p.Bool("Fail On NG") : p.Bool("Fail On Review"));
    }
    public static GeometryOptions Options(ParamBag p) => new()
    {
        GridMm = p.Dbl("Grid Mm", .02), SurfaceDirection = p.Int("Surface Direction", -1), MissingGuardMm = p.Dbl("Missing Guard Mm", .12), StepSlope = p.Dbl("Step Slope", .85),
        DepthMm = p.Dbl("Depth Mm", .06), HeightMm = p.Dbl("Height Mm", .06), SeedMm = p.Dbl("Seed Mm", .018), MinAreaMm2 = p.Dbl("Min Area Mm2", .005), MaxSpanMm = p.Dbl("Max Span Mm", 1.4),
        ShoulderLevelMm = p.Dbl("Shoulder Level Mm", .08), ShoulderRoughnessMm = p.Dbl("Shoulder Roughness Mm", .04), PinholeWidthMm = p.Dbl("Pinhole Width Mm", .45), PinholeDepthMm = p.Dbl("Pinhole Depth Mm", .08),
        BaseGateMm = p.Dbl("Base Gate Mm", .18), BaseRingGapMm = p.Dbl("Base Ring Gap Mm", .6), WeldProminenceMm = p.Dbl("Prominence Mm", .08), MinGapArcDeg = p.Dbl("Min Gap Arc Deg", 15), MinWeldCoverage = p.Dbl("Min Coverage", .85)
    };
    private sealed class InlineProgress(Action<string> action) : IProgress<string> { public void Report(string value) => action(value); }
}

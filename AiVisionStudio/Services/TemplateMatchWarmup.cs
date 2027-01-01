using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public static class TemplateMatchWarmup
{
    // Exercise the same multiscale, interior verification and SIMD paths as a
    // multi-target job. Keep all synthetic data local to this disposable context.
    public static void Run()
    {
        var ctx = new OpContext();
        using var images = ctx.Images;
        using var runtime = ctx.DeviceRuntime;
        using var part = new Mat(80, 80, MatType.CV_8UC1, Scalar.All(16));
        Cv2.Rectangle(part, new Rect(5, 6, 70, 68), Scalar.All(210), -1);
        foreach (int x in new[] { 25, 55 })
            foreach (int y in new[] { 25, 55 })
                Cv2.Circle(part, new Point(x, y), 7, Scalar.All(16), -1);
        using var masked = new Mat();
        Cv2.CvtColor(part, masked, ColorConversionCodes.GRAY2BGRA);
        Cv2.ImEncode(".png", masked, out var bytes);
        var frame = new Mat(512, 544, MatType.CV_8UC1, Scalar.All(16));
        ctx.SetImage(0, frame);
        using (var view = new Mat(frame, new Rect(56, 40, part.Width, part.Height)))
            part.CopyTo(view);
        var options = ParamBag.FromYaml(new YamlMappingNode
        {
            { "Match Method", "Shape" }, { "Search Profile", "Fast" },
            { "Outline Mode", "AllEdges" }, { "Shape Filter", "Adaptive" },
            { "Shape Start Angle", "-15" }, { "Shape End Angle", "15" },
            { "Shape Num Matches", "8" }, { "Shape Min Score", "0.56" },
            { "Scale Search", "true" }, { "Joint Scale Search", "true" },
            { "Scale Minimum", "0.75" }, { "Scale Maximum", "1.05" }, { "Scale Increment", "0.05" }
        });
        try
        {
            if (!new ShapeMatchOp().RunCore(ctx, options, bytes))
                throw new InvalidOperationException("模板匹配预热样本定位失败");
        }
        finally { ctx.DisposeResources(); }
    }
}

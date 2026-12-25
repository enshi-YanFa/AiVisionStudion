using System.IO;
using AiVisionStudio.Models;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public static class TemplateMatchWarmup
{
    // Exercise the production matcher without reading a project or acquiring a frame.
    public static void Run()
    {
        var engine = new ExecutionEngine();
        using var devices = engine.Context.DeviceRuntime;
        using var part = new Mat(180, 200, MatType.CV_8UC1, Scalar.All(16));
        Cv2.Rectangle(part, new Rect(14, 12, 45, 154), Scalar.All(210), -1);
        Cv2.Rectangle(part, new Rect(14, 120, 172, 46), Scalar.All(210), -1);
        Cv2.Circle(part, new Point(36, 40), 10, Scalar.All(16), -1);
        Cv2.ImEncode(".bmp", part, out var bytes);
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, bytes);
            var frame = new Mat(600, 800, MatType.CV_8UC3, Scalar.All(16));
            engine.Context.SetImage(0, frame);
            using (var view = new Mat(frame, new Rect(280, 200, part.Width, part.Height)))
                Cv2.CvtColor(part, view, ColorConversionCodes.GRAY2BGR);
            var values = new YamlMappingNode
            {
                { "Model File", path }, { "Match Method", "Shape" },
                { "Shape Start Angle", "-180" }, { "Shape End Angle", "180" },
                { "Scale Search", "true" }, { "Scale Minimum", "0.95" }, { "Scale Maximum", "1.05" }
            };
            var op = new Operation
            {
                Driver = "Basic Shape Match",
                ParametersRaw = new YamlMappingNode { { "value", values } }
            };
            engine.Run([op], null);
            if (op.State != OpState.Ok)
                throw new InvalidOperationException("模板匹配预热样本定位失败");
        }
        finally
        {
            try { engine.Reset(); }
            finally { File.Delete(path); }
        }
    }
}

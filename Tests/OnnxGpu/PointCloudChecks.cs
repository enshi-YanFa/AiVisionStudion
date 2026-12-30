using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using YamlDotNet.RepresentationModel;

internal static class PointCloudChecks
{
    // ONNX opset 13，Concat(points[2,4], tail[2,5], axis=1) → detections[2,9]。
    // 用输入强度作框长，尾列为宽、高、偏航、置信度和类别，验证实际传入的 XYZI 顺序。
    private const string Model =
        "CAg6qAEKLwoGcG9pbnRzCgR0YWlsEgpkZXRlY3Rpb25zIgZDb25jYXQqCwoEYXhpcxgBoAECEgVjbG91ZCo2CAIIBRABQgR0" +
        "YWlsSigAAKBAAADAQNsPyT8AAAA/AADgQAAAgD8AAIA/AAAAAAAAgD4AAABBWhgKBnBvaW50cxIOCgwIARIICgIIAgoCCARi" +
        "HAoKZGV0ZWN0aW9ucxIOCgwIARIICgIIAgoCCAlCAhAN";

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    private static void Reject<T>(Action run, string reason) where T : Exception
    {
        try { run(); }
        catch (T) { return; }
        throw new InvalidOperationException(reason);
    }

    public static void Run()
    {
        var ctx = new OpContext();
        using var images = ctx.Images;
        var detector = new PointCloudInferenceOp();
        var roi = new CreateRoi3DOp();
        var source = new PointCloud();
        source.Add(11, 2, 3, 4);
        source.Add(11, 2, 30, 40);
        source.Add(12, 1, 2, 8);
        ctx.Clouds.Set(0, source);
        var box = new YamlMappingNode
        {
            { "Start", new YamlMappingNode { { "X", "0" }, { "Y", "0" }, { "Z", "0" } } },
            { "End", new YamlMappingNode { { "X", "3" }, { "Y", "3" }, { "Z", "4" } } }
        };
        ParamBag Crop(string offset, string output = "1") => ParamBag.FromYaml(new YamlMappingNode
        {
            { "Region", box }, { "Reference", new YamlMappingNode { { "X", offset } } },
            { "Output Selected Cloud", "true" }, { "IM Out", output }
        });
        Reject<ArgumentException>(() => roi.Run(ctx, Crop("10", "0")), "ROI 不应覆盖源点云");
        Check(roi.Run(ctx, Crop("10")), "平移后的 ROI 应选中两点");
        var selected = ctx.Clouds.Get(1);
        Check(selected.Count == 2 && selected.X.SequenceEqual([11f, 12f]) && selected.I.SequenceEqual([4f, 8f]),
            "ROI 深度裁剪、原始坐标、强度或点顺序错误");

        var temp = Directory.CreateTempSubdirectory("cloud-onnx-");
        var path = Path.Combine(temp.FullName, "points.onnx");
        bool Detect(string threshold = "0.5") => detector.Run(ctx, ParamBag.FromYaml(new YamlMappingNode
        {
            { "IM In", "1" }, { "IM Out", "2" }, { "Inference Device", "CPU" },
            { "Model File", path }, { "Min Confidence", threshold }
        }));
        try
        {
            Reject<FileNotFoundException>(() => Detect(), "未拒绝缺失模型");
            File.WriteAllBytes(path, Convert.FromBase64String(Model));
            foreach (var invalid in new[] { "-1", "2", "NaN" })
                Reject<ArgumentException>(() => Detect(invalid), "未拒绝无效置信度 " + invalid);
            Check(Detect() && ctx.Vars.GetDouble("PointCount") == 2 && ctx.Vars.GetDouble("Count") == 1,
                "应保留等于阈值的框并过滤低分框");
            var hit = (Dictionary<string, object>)((List<object>)ctx.Vars.Get("Detections")).Single();
            Check((float)hit["X"] == 11 && (float)hit["Y"] == 2 && (float)hit["Z"] == 3 &&
                (float)hit["Length"] == 4 && (float)hit["Confidence"] == .5f && (int)hit["ClassId"] == 7,
                "点云推理结果与输入不符");
            Check(ctx.NativeOverlays.Single().ViewIndex == 2 && ctx.Clouds.Get(2)?.Count == 2 &&
                !ReferenceEquals(ctx.Clouds.Get(2), selected), "检测框或输出点云未独立发布到 IM2");
            Check(!roi.Run(ctx, Crop("100")) && ctx.Clouds.Get(1) == null && source.Count == 3,
                "移出点云后应清空旧裁剪结果，并保留原图");
            Reject<ArgumentException>(() => Detect(), "未拒绝空点云");
            Console.WriteLine("3D ROI 平移、深度裁剪、点云 CPU ONNX 推理与异常输入检查通过");
        }
        finally
        {
            File.Delete(path);
            temp.Delete();
        }
    }
}

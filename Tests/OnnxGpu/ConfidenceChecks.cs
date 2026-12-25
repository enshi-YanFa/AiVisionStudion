using System;
using System.IO;
using System.Linq;
using SealInspection.Contracts;
using SealInspection.DeepLearning;

internal static class ConfidenceChecks
{
    // 32×32 Identity 模型。三个 RGB 通道直接给出背景、缺陷 1、缺陷 2 的概率。
    private const string Semantic =
        "CAg6ZhIIaWRlbnRpdHlaIAoGaW1hZ2VzEhYKFAgBEhAKAggBCgIIAwoCCCAKAgggChgKBmltYWdlcxIEaGVhZCIISWRlbnRp" +
        "dHliHgoEaGVhZBIWChQIARIQCgIIAQoCCAMKAgggCgIIIEICEA0=";

    // 单类别 YOLO 常量输出。1 像素框得分 0.8，8×8 框得分 0.6，掩膜原型恒为 1。
    private const string Instance =
        "CAg6/gESCGluc3RhbmNlWiAKBmltYWdlcxIWChQIARIQCgIIAQoCCAMKAgggCgIIICpCCAEIBggCEAFCBmhlYWRfdEowAAAI" +
        "QQAAsEEAAAhBAACwQQAAgD8AAABBAACAPwAAAEHNzEw/mpkZPwAAgD8AAIA/ChgKBmhlYWRfdBIEaGVhZCIISWRlbnRpdHli" +
        "GgoEaGVhZBISChAIARIMCgIIAQoCCAYKAggCKhkIAQgBCAEIARABQgdwcm90b190SgQAAIA/ChoKB3Byb3RvX3QSBXByb3Rv" +
        "IghJZGVudGl0eWIfCgVwcm90bxIWChQIARIQCgIIAQoCCAEKAggBCgIIAUICEA0=";

    public static void Run()
    {
        var contract = new ModelContract
        {
            InputName = "images", OutputName = "head", InputWidth = 32, InputHeight = 32,
            Labels = ["背景", "A", "B"], Mean = [0, 0, 0], Std = [1, 1, 1],
            OutputIsLogits = false, Confidence = .8f, MinAreaPixels = 20, CropMarginPixels = 0
        };
        Check(Semantic, contract);
        Check(Instance, contract with { Task = "instance_segmentation", PrototypeName = "proto", Labels = ["背景", "A"] });
        Console.WriteLine("整图和 ROI 验证通过：YOLO 按实例置信度筛选，语义分割保留面积过滤");
    }

    private static void Check(string model, ModelContract contract)
    {
        var image = new ImageRgb(32, 32, new byte[32 * 32 * 3]);
        void Set(int x, int y, byte score)
        {
            int i = 3 * (y * 32 + x);
            image.Pixels[i] = (byte)(255 - score);
            image.Pixels[i + 1] = score;
        }
        for (int y = 0; y < 32; y++)
            for (int x = 0; x < 32; x++)
                Set(x, y, (byte)(x >= 18 && x < 26 && y >= 18 && y < 26 ? 153 : 0));
        Set(8, 8, 204);
        var mask = Enumerable.Repeat((byte)255, 32 * 32).ToArray();

        void Expect(AppearanceResult result, params int[] areas)
        {
            if (!result.Candidates.Select(c => c.AreaPixels).Order().SequenceEqual(areas) ||
                result.Labels.Count(b => b != 0) != areas.Sum() || result.Status != (areas.Length > 0 ? "NG" : "OK"))
                throw new Exception($"{contract.Task} 置信度筛选异常，预期面积 [{string.Join(",", areas)}]，实际 {result.Message}");
        }

        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, Convert.FromBase64String(model));
            using var detector = new OnnxSegmentation(path, contract);
            void Both(SegmentationOptions options, params int[] areas)
            {
                Expect(detector.DetectFullFrame(image, default, options), areas);
                Expect(detector.DetectRegion(image, mask, default, options), areas);
            }

            if (contract.Task == "semantic_segmentation")
            {
                // 同样的分数与面积，语义分割应继续滤掉小于 20 像素的区域。
                Both(null);
                Both(new(.6, ""), 64);
                return;
            }

            Both(null, 1);             // 模型阈值 0.8，仅保留得分达标的小实例。
            Both(new(.81, ""));
            Both(new(.6, ""), 1, 64);
            mask[8 * 32 + 8] = 0;
            Expect(detector.DetectRegion(image, mask, default));

            // ROI 在大框内只保留两个不相邻的像素。仍应输出一个实例，保留框的原始类别分数。
            Array.Clear(mask);
            mask[0] = mask[^1] = mask[18 * 32 + 18] = mask[25 * 32 + 25] = 255;
            var clipped = detector.DetectRegion(image, mask, default, new(.6, "1"));
            Expect(clipped, 2);
            var candidate = clipped.Candidates.Single();
            if (candidate.Confidence != .6f || candidate.ClassName != "A" || candidate.ClassId != 1)
                throw new Exception("ROI 裁剪不应改变 YOLO 实例的类别和置信度");

            if (detector.Detect(image, new Annulus(16, 16, 2, 16), default).Candidates.Count != 0)
                throw new Exception("焊道检测应保留最小面积限制");
        }
        finally { File.Delete(path); }
    }
}

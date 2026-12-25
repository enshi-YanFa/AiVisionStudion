using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

public sealed class ImageFrameMeanOp : IOperator
{
    public const string DriverName = "2D Image Frame Mean";
    public string Driver => DriverName;

    internal static string Input(int index) => index == 0 ? "IM In" : $"IM In{index + 1}";

    internal static (int[] Inputs, int Output) Layout(ParamBag p)
    {
        int count = p.Int("FrameCount", 2);
        if (count is < 2 or > 31)
            throw new ArgumentException("平均帧数应为 2~31");
        var inputs = Enumerable.Range(0, count).Select(i => p.Int(Input(i), i)).ToArray();
        int output = p.Int("IM Out", count);
        if (inputs.Any(i => i is < 0 or > 31) || output is < 0 or > 31)
            throw new ArgumentException("图像槽位应在 IM0~IM31 之间");
        if (inputs.Distinct().Count() != count || inputs.Contains(output))
            throw new ArgumentException("帧平均的输入和输出图像槽位不能重复");
        return (inputs, output);
    }

    public bool Run(OpContext ctx, ParamBag p)
    {
        p.Context ??= ctx;
        var (inputs, output) = Layout(p);
        ctx.Images.CheckWrite?.Invoke(output);
        ctx.Clouds.CheckWrite?.Invoke(output);
        ctx.ClearCaptureSlot(output);
        Mat[] images = inputs.Select(slot => ctx.Images.Get(slot) is { } image && !image.Empty()
            ? image : throw new ArgumentException($"帧平均缺少输入图像 IM{slot}")).ToArray();
        var first = images[0];
        for (int i = 1; i < images.Length; i++)
            if (images[i].Size() != first.Size() || images[i].Type() != first.Type())
                throw new ArgumentException($"IM{inputs[i]} 与 IM{inputs[0]} 的尺寸、通道数或像素类型不一致");

        var result = new Mat();
        try
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            if (images.Length == 2)
                Cv2.AddWeighted(first, 0.5, images[1], 0.5, 0, result);
            else
            {
                using var sum = new Mat();
                first.ConvertTo(sum, MatType.CV_64F);
                foreach (var image in images.Skip(1))
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    Cv2.Add(sum, image, sum, dtype: MatType.CV_64F);
                }
                sum.ConvertTo(result, first.Type(), 1.0 / images.Length);
            }
            ctx.CancellationToken.ThrowIfCancellationRequested();
            if (p.Bool("SuppressHighlights") || p.Bool("CorrectLighting") || p.Bool("EnhanceDefects"))
            {
                if (result.Type() != MatType.CV_8UC1 && result.Type() != MatType.CV_16UC1)
                    throw new ArgumentException("帧平均的增强选项仅支持 8 位或 16 位灰度图");
                int scale = result.Type() == MatType.CV_8UC1 ? 1 : 257;
                if (p.Bool("SuppressHighlights")) Compress(ctx, p, result, result, scale);
                if (p.Bool("CorrectLighting")) Correct(ctx, p, result, result, scale);
                if (p.Bool("EnhanceDefects"))
                {
                    // Every tile must read the same unmodified pixels, including overlapping borders.
                    using var source = result.Clone();
                    Enhance(ctx, p, source, result, scale);
                }
                ctx.CancellationToken.ThrowIfCancellationRequested();
            }
            ctx.SetImage(output, result);
        }
        catch
        {
            result.Dispose();
            throw;
        }
        ctx.PublishImageOutput(result);
        ctx.Vars.Set("FrameCount", images.Length);
        ctx.Vars.Set("IM Out", output);
        ctx.Vars.Set("Width", result.Width);
        ctx.Vars.Set("Height", result.Height);
        ctx.Log($"帧平均完成：{images.Length} 张 → IM{output}，{result.Width} × {result.Height}", false);
        return true;
    }

    private static double Number(ParamBag p, string key, double fallback, double min, double max)
    {
        double value = p.Has(key) ? p.Dbl(key, double.NaN) : fallback;
        if (!double.IsFinite(value) || value < min || value > max)
            throw new ArgumentException($"{key} 应在 {min}~{max} 之间");
        return value;
    }

    private static void Compress(OpContext ctx, ParamBag p, Mat src, Mat dst, int scale)
    {
        double threshold = Number(p, "Threshold", 220, 1, 254) * scale;
        double strength = Number(p, "Compression", 50, 0, 100) / 100;
        using var mask = new Mat();
        Cv2.InRange(src, Scalar.All(255 * scale), Scalar.All(255 * scale), mask);
        ctx.Vars.Set("SaturatedPercent", 100.0 * Cv2.CountNonZero(mask) / src.Total());
        Cv2.InRange(src, Scalar.All(threshold), Scalar.All(255 * scale), mask);
        ctx.Vars.Set("HighlightPercent", 100.0 * Cv2.CountNonZero(mask) / src.Total());
        // Unsigned subtraction clamps to zero below the threshold.
        using var excess = new Mat();
        Cv2.Subtract(src, Scalar.All(threshold), excess);
        Cv2.AddWeighted(src, 1, excess, -strength, 0, dst);
    }

    private static void Correct(OpContext ctx, ParamBag p, Mat src, Mat dst, int scale)
    {
        double sigma = Number(p, "Sigma", 120, 4, 1024);
        double target = Number(p, "Target", 128, 1, 255) * scale;
        double blend = Number(p, "Strength", 65, 0, 100) / 100;
        double limit = Number(p, "MaxGain", 2, 1, 8);
        // Estimate slow illumination changes on a reduced grid; apply the gain at full resolution.
        int factor = Math.Clamp((int)(sigma / 4), 1, 64);
        using var small = new Mat();
        Cv2.Resize(src, small, new Size(Math.Max(1, src.Width / factor), Math.Max(1, src.Height / factor)),
            0, 0, InterpolationFlags.Area);
        using var gain = new Mat();
        small.ConvertTo(gain, MatType.CV_32F);
        Cv2.GaussianBlur(gain, gain, new Size(0, 0), sigma / factor);
        ctx.CancellationToken.ThrowIfCancellationRequested();
        Cv2.Max(gain, target / limit, gain);
        Cv2.Divide(target, gain, gain);
        gain.ConvertTo(gain, MatType.CV_32F, blend, 1 - blend);
        using var full = new Mat();
        Cv2.Resize(gain, full, src.Size());
        Cv2.Multiply(src, full, dst, dtype: src.Depth());
    }

    private static void Enhance(OpContext ctx, ParamBag p, Mat src, Mat dst, int scale)
    {
        int[] sizes = [p.Int("Small", 5), p.Int("Medium", 15), p.Int("Large", 31)];
        if (sizes.Any(k => k is < 3 or > 151 || k % 2 == 0) || sizes[0] >= sizes[1] || sizes[1] >= sizes[2])
            throw new ArgumentException("请按从小到大的顺序填写三个 3~151 之间的奇数核尺寸");
        double strength = Number(p, "Gain", 1.5, 0, 8);
        double noise = Number(p, "Noise", 3, 0, 255) * scale;
        string mode = p.Str("Polarity", "亮暗同时");
        if (mode is not ("亮暗同时" or "亮缺陷" or "暗缺陷")) throw new ArgumentException("缺陷极性无效");
        var roi = new Rect(0, 0, src.Width, src.Height);
        if (p.Bool("UseROI"))
        {
            roi = new Rect(p.Int("X"), p.Int("Y"), p.Int("Width", 256), p.Int("Height", 256));
            if (roi.X < 0 || roi.Y < 0 || roi.Width <= 0 || roi.Height <= 0 ||
                roi.X > src.Width - roi.Width || roi.Y > src.Height - roi.Height)
                throw new ArgumentException("缺陷增强区域超出输入图像范围");
        }
        src.CopyTo(dst);

        // Opening and closing each use two kernel passes. Include both radii around every tile.
        using var region = new Mat(src, roi);
        const int tileWidth = 1024, tileHeight = 512;
        int columns = (roi.Width + tileWidth - 1) / tileWidth;
        int rows = (roi.Height + tileHeight - 1) / tileHeight;
        int halo = sizes[^1] - 1;
        var options = new ParallelOptions { CancellationToken = ctx.CancellationToken, MaxDegreeOfParallelism = 8 };
        Parallel.For(0, columns * rows, options, index =>
        {
            int x = index % columns * tileWidth, y = index / columns * tileHeight;
            int w = Math.Min(tileWidth, roi.Width - x), h = Math.Min(tileHeight, roi.Height - y);
            int left = Math.Max(0, x - halo), top = Math.Max(0, y - halo);
            var expanded = new Rect(left, top, Math.Min(roi.Width, x + w + halo) - left,
                Math.Min(roi.Height, y + h + halo) - top);
            var core = new Rect(x - left, y - top, w, h);
            var target = new Rect(roi.X + x, roi.Y + y, w, h);
            using var view = new Mat(region, expanded);
            using var input = view.Clone(); // isolate the ROI from surrounding pixels
            using var original = new Mat(input, core);
            using var output = new Mat(dst, target);

            using var response = new Mat();
            using var sum = new Mat();
            using var signed = new Mat(original.Size(), MatType.CV_32F, Scalar.All(0));
            foreach (bool bright in new[] { true, false })
            {
                bool enabled = bright ? mode != "暗缺陷" : mode != "亮缺陷";
                if (!enabled) continue;
                for (int i = 0; i < sizes.Length; i++)
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(sizes[i], sizes[i]));
                    Cv2.MorphologyEx(input, response, bright ? MorphTypes.TopHat : MorphTypes.BlackHat, kernel);
                    using var center = new Mat(response, core);
                    Cv2.Subtract(center, Scalar.All(noise), center);
                    if (i == 0) center.ConvertTo(sum, MatType.CV_32F);
                    else Cv2.Add(sum, center, sum, dtype: MatType.CV_32F);
                }
                Cv2.AddWeighted(signed, 1, sum, (bright ? strength : -strength) / sizes.Length, 0, signed);
            }
            Cv2.Add(original, signed, output, dtype: src.Depth());
        });
    }
}

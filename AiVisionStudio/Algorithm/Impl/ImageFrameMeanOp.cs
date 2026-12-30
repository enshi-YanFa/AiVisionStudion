using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

public sealed partial class ImageFrameMeanOp : IOperator
{
    public const string DriverName = "2D Image Frame Mean";
    public string Driver => DriverName;
    // Compare only the actual first frame of this result, without retaining full-size camera buffers.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<VarPool,WeakReference<Mat>> Sources = new();
    internal static Mat ComparisonSource(VarPool report) =>
        Sources.TryGetValue(report, out var source) && source.TryGetTarget(out var image) && !image.IsDisposed ? image : null;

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
        if (p.Bool("CorrectLighting") && p.Str("LightingMode","动态背景") == "标准平场")
        {
            int w = p.Int("WhiteSlot",30), b = p.Int("DarkSlot",31);
            if (w is < 0 or > 31 || b is < 0 or > 31 || w == b || inputs.Contains(w) ||
                inputs.Contains(b) || w == output || b == output)
                throw new ArgumentException("白场、暗场、输入和输出必须使用互不重复的 IM0~31");
        }
        return (inputs, output);
    }

    public bool Run(OpContext ctx, ParamBag p)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var times = new StageTimes();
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
        int valid;
        try
        {
            Interlocked.Increment(ref running);
            try
            {
                bool reconstruct = p.Str("Fusion") == ReconstructionMode;
                ctx.Vars.Set("ReconstructionScale",reconstruct ? 2 : 1);
                valid = reconstruct ? Reconstruct(ctx,p,images,result,times) : Process(ctx,p,images,result,times);
            }
            finally { Interlocked.Decrement(ref running); }
            ctx.CancellationToken.ThrowIfCancellationRequested();
            ctx.SetImage(output, result);
        }
        catch
        {
            result.Dispose();
            throw;
        }
        ctx.PublishImageOutput(result);
        Sources.AddOrUpdate(ctx.Vars, new WeakReference<Mat>(first));
        if (p.Str("Fusion")==DefectMode) ctx.Vars.Set("PairOutput",p.Str("PairOutput","增强图像"));
        ctx.Vars.Set("InputSlot", inputs[0]);
        ctx.Vars.Set("RequestedCount", inputs.Length);
        bool enhance = !WeightPreview(p) && (p.Str("Fusion") != DefectMode || p.Str("PairOutput","增强图像")=="增强图像") && p.Bool("OutputSharpen");
        ctx.Vars.Set("SharpenApplied",enhance && p.Int("SharpenAmount",135)>0);
        ctx.Vars.Set("OutputContrastApplied",enhance && p.Bool("OutputContrast"));
        times.Mark(10);
        var detail = times.Publish(ctx);
        ctx.Vars.Set("FrameCount", valid);
        ctx.Vars.Set("ValidCount", valid);
        ctx.Vars.Set("RejectedCount", images.Length - valid);
        ctx.Vars.Set("ElapsedMs", timer.Elapsed.TotalMilliseconds);
        ctx.Vars.Set("IM Out", output);
        ctx.Vars.Set("Width", result.Width);
        ctx.Vars.Set("Height", result.Height);
        ctx.Log($"帧平均完成：有效 {valid}/{images.Length} 张，{timer.Elapsed.TotalMilliseconds:F2} ms → IM{output}，{result.Width} × {result.Height}，分项(ms)：{detail}", false);
        return true;
    }

    private static double Number(ParamBag p, string key, double fallback, double min, double max)
    {
        double value = p.Has(key) ? p.Dbl(key, double.NaN) : fallback;
        if (!double.IsFinite(value) || value < min || value > max)
            throw new ArgumentException($"{key} 应在 {min}~{max} 之间");
        return value;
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
        var full = Buffers(ctx).A;
        Cv2.Resize(gain, full, src.Size());
        int width=src.Width,height=src.Height,depth=src.Depth();
        Parallel.For(0,(height+63)/64,Options(ctx,p),i=>
        {
            var rect=new Rect(0,i*64,width,Math.Min(64,height-i*64));
            using var pixels=new Mat(dst,rect);
            using var map=new Mat(full,rect);
            if(scale==1 && System.Runtime.Intrinsics.X86.Avx2.IsSupported && System.Runtime.Intrinsics.X86.Sse41.IsSupported)
                ApplyGain(pixels,map);
            else Cv2.Multiply(pixels,map,pixels,dtype:depth);
        });
    }

    private static void Enhance(OpContext ctx, ParamBag p, Mat src, Mat dst, int scale, Rect area, Rect full)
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
                roi.X > full.Width - roi.Width || roi.Y > full.Height - roi.Height)
                throw new ArgumentException("缺陷增强区域超出输入图像范围");
            roi = roi.Intersect(area);
            if (roi.Width<=0 || roi.Height<=0) return;
            roi.X-=area.X;
            roi.Y-=area.Y;
        }


        // Opening and closing each use two kernel passes. Include both radii around every tile.
        using var viewOfRoi = new Mat(src, roi);
        var region = Buffers(ctx).Snapshot;
        viewOfRoi.CopyTo(region);
        bool fast=scale==1 && System.Runtime.Intrinsics.X86.Avx2.IsSupported && noise==Math.Truncate(noise);
        int tileWidth = 1024, tileHeight = sizes[^1] > 63 ? 1024 : 512;
        int columns = (roi.Width + tileWidth - 1) / tileWidth;
        int rows = (roi.Height + tileHeight - 1) / tileHeight;
        int halo = sizes[^1] - 1;
        var options = Options(ctx, p);
        using var small = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(sizes[0], sizes[0]));
        using var medium = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(sizes[1], sizes[1]));
        using var large = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(sizes[2], sizes[2]));
        Mat[] kernels = [small, medium, large];
        Parallel.For(0, columns * rows, options, () => new Tile(), (index, _, tile) =>
        {
            int x = index % columns * tileWidth, y = index / columns * tileHeight;
            int w = Math.Min(tileWidth, roi.Width - x), h = Math.Min(tileHeight, roi.Height - y);
            int left = Math.Max(0, x - halo), top = Math.Max(0, y - halo);
            var expanded = new Rect(left, top, Math.Min(roi.Width, x + w + halo) - left,
                Math.Min(roi.Height, y + h + halo) - top);
            var core = new Rect(x - left, y - top, w, h);
            var target = new Rect(roi.X + x, roi.Y + y, w, h);
            using var input = new Mat(region, expanded);
            using var original = new Mat(input, core);
            using var output = new Mat(dst, target);

            var response=tile.Response;
            var sum=tile.Sum;
            var signed=tile.Signed;
            signed.Create(original.Size(),MatType.CV_32F);
            signed.SetTo(Scalar.All(0));
            for (int pass=0;pass<2;pass++)
            {
                bool bright=pass==0;
                bool enabled = bright ? mode != "暗缺陷" : mode != "亮缺陷";
                if (!enabled) continue;
                if (fast)
                {
                    for (int i=0;i<3;i++)
                    {
                        ctx.CancellationToken.ThrowIfCancellationRequested();
                        FastResponse(region,new Rect(x,y,w,h),sizes[i]/2,kernels[i],bright,response,tile.Bands[i]);
                    }
                    CombineResponses(tile.Bands,sum,w,h,(byte)noise);
                }
                else for (int i = 0; i < sizes.Length; i++)
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    var kernel = kernels[i];
                    Cv2.MorphologyEx(input, response, bright ? MorphTypes.TopHat : MorphTypes.BlackHat, kernel);
                    using var center = new Mat(response, core);
                    Cv2.Subtract(center, Scalar.All(noise), center);
                    if (i == 0) center.ConvertTo(sum, MatType.CV_32F);
                    else Cv2.Add(sum, center, sum, dtype: MatType.CV_32F);
                }
                Cv2.AddWeighted(signed, 1, sum, (bright ? strength : -strength) / sizes.Length, 0, signed);
            }
            Cv2.Add(original, signed, output, dtype: src.Depth());
            return tile;
        },tile=>tile.Dispose());
    }
}

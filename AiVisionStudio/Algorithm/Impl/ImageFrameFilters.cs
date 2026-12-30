using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

public sealed partial class ImageFrameMeanOp
{
    // Soft-threshold the high-pass residual and limit overshoot to the local input range.
    private static unsafe void SharpenOutput(OpContext ctx, ParamBag p, Mat image)
    {
        double amount=Number(p,"SharpenAmount",135,0,200)/100;
        double sigma=Number(p,"SharpenRadius",2.2,0.5,5);
        bool wide=image.Type()==MatType.CV_16UC1;
        double threshold=Number(p,"SharpenThreshold",2,0,255)*(wide ? 257 : 1);
        if (amount==0) return;
        int width=image.Width,height=image.Height,halo=(int)Math.Ceiling(3*sigma);
        using var source=image.Clone();
        using var kernel=Cv2.GetStructuringElement(MorphShapes.Rect,new Size(5,5));
        Parallel.For(0,(height+127)/128,Options(ctx,p),block=>
        {
            int start=128*block,end=Math.Min(start+128,height),top=Math.Max(0,start-halo);
            using var strip=new Mat(source,new Rect(0,top,width,Math.Min(end+halo,height)-top));
            using var low=new Mat();
            using var high=new Mat();
            using var blur=new Mat();
            Cv2.Erode(strip,low,kernel);
            Cv2.Dilate(strip,high,kernel);
            strip.ConvertTo(blur,MatType.CV_32F);
            Cv2.GaussianBlur(blur,blur,new Size(2*halo+1,2*halo+1),sigma);
            for (int y=start;y<end;y++)
            {
                var row=(byte*)image.Ptr(y);
                var smooth=(float*)blur.Ptr(y-top);
                var lo=(byte*)low.Ptr(y-top);
                var hi=(byte*)high.Ptr(y-top);
                for (int x=0;x<width;x++)
                {
                    int v=wide ? ((ushort*)row)[x] : row[x];
                    double residual=v-smooth[x];
                    if (Math.Abs(residual)<=threshold) continue;
                    int enhanced=v+(int)Math.Round(amount*(residual-Math.CopySign(threshold,residual)));
                    if (wide) ((ushort*)row)[x]=(ushort)Math.Clamp(enhanced,((ushort*)lo)[x],((ushort*)hi)[x]);
                    else row[x]=(byte)Math.Clamp(enhanced,lo[x],hi[x]);
                }
            }
        });
    }

    internal const string ExposureDriver = "2D Exposure Fusion";
    internal static bool HasFrameInputs(string driver) => driver is DriverName or ExposureDriver;

    private static void EnhanceOutput(OpContext ctx, ParamBag p, Mat image, StageTimes times)
    {
        if (!p.Bool("OutputSharpen")) return;
        SharpenOutput(ctx,p,image);
        times.Mark(3);
        if (!p.Bool("OutputContrast")) return;
        ctx.CancellationToken.ThrowIfCancellationRequested();
        Contrast(p,image,output:true);
        times.Mark(8);
    }

    private static void Contrast(ParamBag p, Mat image, bool output=false)
    {
        int grid = output ? p.Int("OutputGrid",16) : p.Int("Grid",8);
        if (grid is < 2 or > 32) throw new ArgumentException("CLAHE 分块数应为 2~32");
        double limit = output ? Number(p,"OutputClipLimit",1.8,0.1,40) : Number(p,"ClipLimit",2,0.1,40);
        using var clahe = Cv2.CreateCLAHE(limit, new Size(grid,grid));
        clahe.Apply(image,image);
    }

    // Standalone operators share the same kernels as saved recipes with inline post-processing.
    internal sealed class Filter(string driver) : IOperator
    {
        internal static readonly string[] Drivers =
        [
            "2D Highlight Suppression", "2D Lighting Correction", "2D Adaptive Denoising",
            "2D Local Contrast", "2D Defect Enhancement", ExposureDriver
        ];
        public string Driver => driver;

        public bool Run(OpContext ctx, ParamBag p)
        {
            p.Context ??= ctx;
            bool exposure = Driver == ExposureDriver;
            bool flat = Driver == "2D Lighting Correction" && p.Str("LightingMode") == "标准平场";
            int[] inputs = exposure ? Layout(p).Inputs : [p.Int("IM In")];
            int input = inputs[0], output = p.Int("IM Out",inputs.Length);
            var slots = new List<int> { input, output };
            if (flat) slots.AddRange([p.Int("WhiteSlot",30),p.Int("DarkSlot",31)]);
            if (slots.Any(i => i is < 0 or > 31) || slots.Distinct().Count() != slots.Count)
                throw new ArgumentException("请选择互不重复的 IM0~31 图像槽位");
            ctx.Images.CheckWrite?.Invoke(output);
            ctx.Clouds.CheckWrite?.Invoke(output);
            ctx.ClearCaptureSlot(output);
            var src = ctx.Images.Get(input);
            if (src == null || src.Empty() || src.Type() != MatType.CV_8UC1 && src.Type() != MatType.CV_16UC1)
                throw new ArgumentException($"IM{input} 需要 8 位或 16 位灰度图");
            int scale = src.Type() == MatType.CV_8UC1 ? 1 : 257;
            var full = new Rect(0,0,src.Width,src.Height);
            var dst = exposure ? new Mat() : src.Clone();
            try
            {
                switch (Driver)
                {
                    case "2D Highlight Suppression": ApplyTable(ctx,p,dst,scale); break;
                    case "2D Lighting Correction":
                        if (flat) FlatField(ctx,p,dst,scale,full,full);
                        else Correct(ctx,p,dst,dst,scale);
                        break;
                    case "2D Adaptive Denoising":
                        double sigma = EstimateNoise(ctx,dst,scale);
                        if (sigma > 0) FilterNoise(ctx,p,dst,sigma);
                        break;
                    case "2D Local Contrast": Contrast(p,dst); break;
                    case "2D Defect Enhancement": Enhance(ctx,p,dst,dst,scale,full,full); break;
                    case ExposureDriver:
                        var frames = inputs.Select(ctx.Images.Get).ToArray();
                        if (frames.Any(m => m == null || m.Empty() || m.Size() != src.Size() || m.Type() != src.Type()))
                            throw new ArgumentException("所有曝光图像的尺寸和位深必须相同");
                        switch (p.Str("ExposureMode","传统加权"))
                        {
                            case "传统加权":
                                Fuse(frames,[],"多曝光融合",dst,scale,Options(ctx,p));
                                break;
                            case HighlightMode:
                                RepairHighlights(ctx,p,frames,dst,scale);
                                break;
                            default: throw new ArgumentException("未知曝光融合模式");
                        }
                        break;
                    default: throw new ArgumentException("未知图像处理工具");
                }
                ctx.CancellationToken.ThrowIfCancellationRequested();
                ctx.SetImage(output,dst);
            }
            catch { dst.Dispose(); throw; }
            ctx.PublishImageOutput(dst);
            ctx.Vars.Set("IM Out",output);
            return true;
        }
    }
}

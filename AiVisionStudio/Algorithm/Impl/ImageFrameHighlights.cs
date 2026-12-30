using OpenCvSharp;
using OpenCvSharp.XImgProc;

namespace AiVisionStudio.Algorithm.Impl;

public sealed partial class ImageFrameMeanOp
{
    internal const string HighlightMode = "自适应高光修复";
    private static bool WeightPreview(ParamBag p) => p.Str("Fusion") == HighlightMode && p.Bool("ShowWeights");

    // Median of paired samples avoids letting the background or clipped labels set the gain.
    private static unsafe float EstimateExposure(Mat reference, Mat other, int scale)
    {
        int step = Math.Max(1, (int)Math.Sqrt(reference.Total() / 65536.0));
        var ratios = new List<float>();
        int width = reference.Width, height = reference.Height;
        for (int y = 0; y < height; y += step)
        {
            var a = (byte*)reference.Ptr(y);
            var b = (byte*)other.Ptr(y);
            for (int x = 0; x < width; x += step)
            {
                int v = scale == 1 ? a[x] : ((ushort*)a)[x];
                int d = scale == 1 ? b[x] : ((ushort*)b)[x];
                if (v >= 24*scale && v < 245*scale && d >= 6*scale && d < 245*scale)
                    ratios.Add((float)v/d);
            }
        }
        if (ratios.Count < Math.Min(32,reference.Total())) return 0;
        ratios.Sort();
        return Math.Min(16, ratios[ratios.Count/2]);
    }

    private static float SmoothWeight(float t)
    {
        t = Math.Clamp(t, 0, 1);
        return t*t*(3-2*t);
    }

    private static unsafe void RepairHighlights(OpContext ctx, ParamBag p, Mat[] frames, Mat dst, int scale, int? referenceIndex = null)
    {
        int index = referenceIndex ?? (p.Int("ReferenceFrame",1)-1);
        if ((uint)index >= frames.Length) throw new ArgumentException("基准图像序号超出曝光帧数");
        var reference = frames[index];
        float start = (float)Number(p,"HighlightStart",200,0,254);
        float end = (float)Number(p,"HighlightEnd",250,1,255);
        if (end <= start) throw new ArgumentException("高光结束阈值必须大于起始阈值");
        float strength = (float)Number(p,"RepairStrength",100,0,100)/100;
        int radius = (int)Number(p,"WeightRadius",15,0,64);
        bool preview = p.Bool("ShowWeights"), auto = p.Bool("AutoCompensate",true);
        float noise = p.Str("DarkDenoise","弱") switch
        {
            "关闭" => 0, "弱" => 2, "强" => 4,
            _ => throw new ArgumentException("未知暗图降噪模式")
        };
        var options = Options(ctx,p);
        var sources = frames.Where((_,i) => i != index)
            .Select(m => (Image:m, Gain:auto ? EstimateExposure(reference,m,scale) : 1f))
            .Where(s => !auto || s.Gain > 1.01f).OrderBy(s => s.Gain).ToArray();
        dst.Create(reference.Size(),reference.Type());
        if (strength == 0 || sources.Length == 0)
        {
            if (preview) dst.SetTo(Scalar.All(0));
            else reference.CopyTo(dst);
            return;
        }

        // Two box-filter passes in the guided filter require 2r overlap on each side.
        int width = reference.Width, height = reference.Height, halo = Math.Max(2,2*radius);
        for (int first = 0; first < height; first += 384)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            int last = Math.Min(height,first+384), top = Math.Max(0,first-halo);
            var area = new Rect(0,top,width,Math.Min(height,last+halo)-top);
            using var roi = new Mat(reference,area);
            using var guide = new Mat();
            roi.ConvertTo(guide,MatType.CV_32F,1.0/scale);
            using var mask = new Mat(area.Size,MatType.CV_32FC1);
            Parallel.For(0,area.Height,options,y =>
            {
                float* g = (float*)guide.Ptr(y), w = (float*)mask.Ptr(y);
                for (int x=0;x<width;x++) w[x] = SmoothWeight((g[x]-start)/(end-start));
            });
            using var filtered = new Mat();
            if (radius > 0) CvXImgProc.GuidedFilter(guide,mask,filtered,radius,64);
            var weights = radius > 0 ? filtered : mask;
            using var result = new Mat(guide.Size(),MatType.CV_32FC1);
            using var used = new Mat(guide.Size(),MatType.CV_8UC1,Scalar.All(0));
            if (preview) result.SetTo(Scalar.All(0));
            else guide.CopyTo(result);

            // Prefer the longest usable exposure at each pixel for better signal-to-noise.
            foreach (var source in sources)
            {
                using var crop = new Mat(source.Image,area);
                using var dark = new Mat();
                using var low = new Mat();
                crop.ConvertTo(dark,MatType.CV_32F,1.0/scale);
                Cv2.GaussianBlur(dark,low,new Size(5,5),1);
                float gain = source.Gain;
                Parallel.For(first-top,last-top,options,y =>
                {
                    float* g = (float*)guide.Ptr(y), d = (float*)dark.Ptr(y);
                    float* w = (float*)weights.Ptr(y), blur = (float*)low.Ptr(y);
                    float* output = (float*)result.Ptr(y);
                    byte* done = (byte*)used.Ptr(y);
                    for (int x=0;x<width;x++)
                    {
                        if (done[x]!=0 || g[x]<=start || d[x]<3 || d[x]>=Math.Min(g[x],249)) continue;
                        float residual = d[x]-blur[x];
                        float edge = SmoothWeight(Math.Abs(residual)/Math.Max(2,noise*2));
                        float sample = d[x]-residual*(1-edge)*noise/5;
                        float value = sample*gain;
                        // Soft shoulder preserves differences above white after gain correction.
                        if (auto && value>225) value = 225+30*(value-225)/(value-195);
                        float clipped = SmoothWeight((g[x]-end+10)/10);
                        float confidence = Math.Max(edge,clipped);
                        float weight = strength*Math.Clamp(w[x],0,1)*confidence*SmoothWeight((d[x]-3)/5);
                        output[x] = preview ? 255*weight : g[x]+weight*(value-g[x]);
                        done[x]=1;
                    }
                });
            }
            using var center = new Mat(result,new Rect(0,first-top,width,last-first));
            using var target = new Mat(dst,new Rect(0,first,width,last-first));
            center.ConvertTo(target,reference.Type(),scale);
        }
    }
}

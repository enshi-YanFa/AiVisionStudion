using OpenCvSharp;
using System.Globalization;

namespace AiVisionStudio.Algorithm.Impl;

public sealed partial class ImageFrameMeanOp
{
    private static ParallelOptions Options(OpContext ctx, ParamBag p)
    {
        int workers = p.Int("Workers", 0);
        if (workers is < 0 or > 32) throw new ArgumentException("并行数须为 0~32");
        return new ParallelOptions { CancellationToken = ctx.CancellationToken,
            MaxDegreeOfParallelism = workers == 0 ? Math.Clamp(Environment.ProcessorCount / 2 / Math.Max(1, Volatile.Read(ref running)), 1, 8) : workers };
    }

    private static int Process(OpContext ctx, ParamBag p, Mat[] frames, Mat dst, StageTimes times)
    {
        var token = ctx.CancellationToken;
        token.ThrowIfCancellationRequested();
        var first = frames[0];
        string mode = p.Str("Fusion", "普通平均");
        if (mode is not ("普通平均" or "去极值平均" or "加权平均" or "中值融合" or "多曝光融合" or HighlightMode or DefectMode))
            throw new ArgumentException("未知融合模式");
        bool defect = mode == DefectMode;
        if (defect && frames.Length != 2) throw new ArgumentException("双帧缺陷增强需要两张图像");
        bool map = defect && p.Str("PairOutput") == "缺陷响应图";
        bool automatic = p.Str("AlignmentMode") == "自动";
        bool align = p.Bool("Align"), reject = p.Bool("Reject"), stats = p.Bool("Quality");
        bool gray = first.Type() == MatType.CV_8UC1 || first.Type() == MatType.CV_16UC1;
        if (automatic && !gray) align = stats = false;
        if (automatic && !p.Bool("FrameROI") && (first.Width < 8 || first.Height < 8)) align = false;
        if (!gray && (mode != "普通平均" || align || reject || stats || p.Bool("Denoise") || p.Bool("OutputSharpen") ||
            p.Bool("LocalContrast") || p.Bool("SuppressHighlights") || p.Bool("CorrectLighting") || p.Bool("EnhanceDefects")))
            throw new ArgumentException("高级融合与增强仅支持 8/16 位灰度图");
        int scale = first.Type() == MatType.CV_16UC1 ? 257 : 1;
        int minimum = reject ? p.Int("MinValid", 2) : 2;
        if (minimum < 2 || minimum > frames.Length) throw new ArgumentException("最少有效帧数超出范围");
        if (mode == "去极值平均") minimum = Math.Max(3, minimum);
        var weights = Enumerable.Repeat(1d, frames.Length).ToArray();
        if (mode == "加权平均")
        {
            string[] values = (p.Has("Weights") ? p.TextValue("Weights") : "1,1").Split(',', '，');
            if (values.Length != frames.Length) throw new ArgumentException("每帧请填写一个权重，以逗号分隔");
            for (int i = 0; i < values.Length; i++)
                if (!double.TryParse(values[i], NumberStyles.Float, CultureInfo.InvariantCulture, out weights[i])
                    || !double.IsFinite(weights[i]) || weights[i] is <= 0 or > 1000000 || weights[i] < 1e-9)
                    throw new ArgumentException("权重应为 1e-9 到 1000000 的正数");
        }
        var full = new Rect(0, 0, first.Width, first.Height);
        var region = full;
        string usage = p.Str("FrameUse", "帧平均＋图像配准");
        if (p.Bool("FrameROI"))
        {
            region = new Rect(p.Int("FrameX"), p.Int("FrameY"), p.Int("FrameWidth",256), p.Int("FrameHeight",256));
            if (region.Width < 1 || region.Height < 1 || region.X < 0 || region.Y < 0 ||
                region.X > full.Width-region.Width || region.Y > full.Height-region.Height)
                throw new ArgumentException("帧平均 ROI 超出输入图像范围");
            if (usage is not ("仅帧平均" or "仅图像配准" or "帧平均＋图像配准"))
                throw new ArgumentException("未知 ROI 用途");
            if (usage == "仅图像配准" && !align) throw new ArgumentException("仅图像配准 ROI 需要开启自动对齐");
        }
        var area = usage == "仅图像配准" ? full : region;
        var search = usage == "仅帧平均" ? full : region;
        int duplicates = 0;
        bool geometry=align && IsGeometric(p.Str("AlignmentMode"));
        bool fallback=align && p.Str("AlignFailure")=="输出较清晰帧";
        if (mode == HighlightMode && (geometry || fallback))
            throw new ArgumentException("高光修复请在「对齐与区域」中选择「自动」配准，失败处理选择「直接报错」或「剔除失败帧」，固定相机也可关闭自动对齐");
        if ((geometry || fallback) && (frames.Length!=2 || (!defect && mode!="普通平均")))
            throw new ArgumentException("几何配准和输出较清晰帧仅适用于两帧普通平均或双帧缺陷增强");
        int selected=0;
        ctx.Vars.Set("RegistrationError",-1d);
        ctx.Vars.Set("RotationDeg",0d);
        ctx.Vars.Set("ScaleRatio",1d);
        bool dropFailed = align && (p.Str("AlignFailure","跟随剔除异常帧") switch
        {
            "剔除失败帧" => true, "直接报错" or "输出较清晰帧" => false, "跟随剔除异常帧" => reject,
            _ => throw new ArgumentException("未知配准失败处理方式")
        });
        using var reference = new Mat(first,search);
        using var baseArea = new Mat(first,area);
        var accepted = new List<Mat> { baseArea };
        var bounds = new List<Rect> { new Rect(0,0,area.Width,area.Height) };
        double lastX=0, lastY=0, lastResponse=-1;
        var factors = new List<double> { weights[0] };
        double maxOffset = 0;
        try
        {
            double limit = align ? Number(p,"MaxShift",3,0.1,5000) : 0;
            double confidence = align ? Number(p,"MinResponse",0.2,0,1) : 0;
            bool compare = reject && mode is not ("多曝光融合" or HighlightMode);
            times.Mark(0);
            double baseline = compare || align ? Cv2.Mean(reference).Val0 : 0;
            double brightness = compare && area!=search ? Cv2.Mean(baseArea).Val0 : baseline;
            double delta = compare ? Number(p,"MaxDelta",30,0,255) * scale : 0;
            if (align && (search.Width<8 || search.Height<8)) throw new ArgumentException("配准区域至少需要 8×8 像素");
            using var registration=align && !geometry ? new Registration(ctx,reference,baseline,p) : null;
            times.Mark(compare ? 1 : align ? 2 : 0);
            for (int i = 1; i < frames.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var frame = frames[i];
                using var moving = new Mat(frame,search);
                double mean=compare || align ? Cv2.Mean(moving).Val0 : 0;
                double x=0, y=0, response=-1;
                double current=mean;
                if (compare && area!=search)
                {
                    using var sample=new Mat(frame,area);
                    current=Cv2.Mean(sample).Val0;
                }
                string reason = compare && Math.Abs(current - brightness) > delta ? "亮度异常" : null;
                if(compare) times.Mark(1);
                bool same = reason == null && Cv2.Norm(first, frame, NormTypes.INF) == 0;
                if (same) duplicates++;
                bool registering = align && reason == null && !same;
                if (same && align) response = 1;
                if (registering && geometry)
                {
                    reason=RegisterPair(ctx,p,first,frame,search,area,limit,confidence,out var warped,
                        out lastX,out lastY,out lastResponse);
                    maxOffset=Math.Sqrt(lastX*lastX+lastY*lastY);
                    if (reason==null)
                    {
                        accepted.Add(warped);
                        bounds.Add(bounds[0]);
                        factors.Add(weights[i]);
                        times.Mark(2);
                        continue;
                    }
                }
                else if (registering)
                {
                    var offset=registration.Estimate(ctx,moving,mean,limit,confidence,times,out response,out var ambiguous);
                    x = offset.X; y = offset.Y; double distance = Math.Sqrt(x*x + y*y);
                    if (double.IsFinite(distance)) maxOffset = Math.Max(maxOffset, distance);
                    if (ambiguous)
                        reason = $"配准失败，ROI 内位移无法可靠确认（初估 {distance:F2}px，响应 {response:F3}）。请缩小 ROI，框选二维码和附近清晰边缘";
                    else if (!double.IsFinite(response) || !double.IsFinite(distance) || response <= 0 || response < confidence || distance > limit)
                        reason = $"配准失败，位移 {distance:F2}px，响应 {response:F3}";
                    else
                    {
                        // Match the 1/32-pixel interpolation grid used by WarpAffine.
                        double steps=p.Bool("SubPixel",true) ? 32 : 1;
                        // Avoid resampling for a stationary part or near-integral translations.
                        if (automatic && Math.Abs(x - Math.Round(x)) < 0.08) x = Math.Round(x);
                        if (automatic && Math.Abs(y - Math.Round(y)) < 0.08) y = Math.Round(y);
                        x=Math.Round(x*steps)/steps;
                        y=Math.Round(y*steps)/steps;
                    }
                }
                if (registering) times.Mark(2);
                if (reason != null)
                {
                    if (registering && fallback)
                    {
                        if (map) throw new ArgumentException(reason+"，单帧无法生成双帧响应图");
                        selected=Measure(ctx,p,moving,scale,true).Sharpness > Measure(ctx,p,reference,scale,true).Sharpness ? 2 : 1;
                        using var chosen=new Mat(frames[selected-1],area);
                        chosen.CopyTo(dst);
                        string message=$"{reason}。未融合，已选用第 {selected} 帧，位置以该帧为准";
                        ctx.Vars.Set("Warning",true);
                        ctx.Vars.Set("Message",message);
                        ctx.Log(message,false);
                        break;
                    }
                    if (registering ? !dropFailed : !reject) throw new ArgumentException($"第 {i+1} 帧{reason}");
                    ctx.Log($"剔除第 {i+1} 帧，{reason}", true);
                    continue;
                }
                // Work in output coordinates. Only samples inside the source are real pixels.
                int left=Math.Max(area.X,(int)Math.Ceiling(-x)), top=Math.Max(area.Y,(int)Math.Ceiling(-y));
                int right=Math.Min(area.Right,(int)Math.Floor(full.Width-x));
                int bottom=Math.Min(area.Bottom,(int)Math.Floor(full.Height-y));
                if (right<=left || bottom<=top)
                {
                    if (!dropFailed) throw new ArgumentException($"第 {i+1} 帧与处理区域无重叠");
                    ctx.Log($"剔除第 {i+1} 帧，与处理区域无重叠",true);
                    continue;
                }
                var valid = new Rect(left-area.X,top-area.Y,right-left,bottom-top);
                if (x==Math.Round(x) && y==Math.Round(y))
                    accepted.Add(new Mat(frame,new Rect(left+(int)x,top+(int)y,valid.Width,valid.Height)));
                else
                {
                    using var matrix = Mat.Eye(2,3,MatType.CV_64F).ToMat();
                    matrix.Set(0,2,-x-left);
                    matrix.Set(1,2,-y-top);
                    var aligned = new Mat();
                    try { Cv2.WarpAffine(frame,aligned,matrix,valid.Size,InterpolationFlags.Linear); }
                    catch { aligned.Dispose(); throw; }
                    accepted.Add(aligned);
                }
                lastX=x; lastY=y; lastResponse=response;
                bounds.Add(valid);
                if (registering) times.Mark(2);
                factors.Add(weights[i]);
            }
            if (selected==0 && accepted.Count < minimum) throw new ArgumentException($"有效帧不足，至少需要 {minimum} 帧");
            if (selected!=0) { /* Single frame already copied; apply the same output filters below. */ }
            else if (defect) FuseDefects(ctx,p,baseArea,accepted[1],bounds[1],dst,scale);
            else if (mode == HighlightMode)
            {
                // A zero sample is excluded by both exposure estimation and repair.
                for (int i=1;i<accepted.Count;i++)
                {
                    if (bounds[i]==bounds[0]) continue;
                    var valid = bounds[i];
                    var cropped = accepted[i];
                    var padded = new Mat(area.Size,first.Type(),Scalar.All(0));
                    accepted[i] = padded;
                    using (cropped)
                    using (var overlap = new Mat(padded,valid)) cropped.CopyTo(overlap);
                }
                RepairHighlights(ctx,p,accepted.ToArray(),dst,scale,referenceIndex:0);
            }
            else if (bounds.Any(b=>b!=bounds[0]))
                Fuse(accepted.ToArray(), factors.ToArray(), mode, dst, scale, Options(ctx,p), bounds.ToArray());
            else if (mode == "普通平均" && (!gray || accepted.Count==2)) Average(ctx, p, accepted, dst);
            else Fuse(accepted.ToArray(), factors.ToArray(), mode, dst, scale, Options(ctx,p));
        }
        finally
        {
            foreach (var image in accepted.Skip(1)) image.Dispose();
        }
        token.ThrowIfCancellationRequested();
        times.Mark(3);
        ctx.Vars.Set("DuplicateCount", duplicates);
        ctx.Vars.Set("FallbackFrame",selected);
        ctx.Vars.Set("FusionStatus",selected!=0 ? $"未融合 · 第 {selected} 帧" : duplicates>0 ? "含重复帧" : "已融合");
        if (duplicates > 0)
        {
            string warning=$"有 {duplicates} 张输入与首帧像素完全相同，重复帧无法提供额外细节。请检查取图文件名或连拍帧号。";
            ctx.Vars.Set("Warning",true);
            ctx.Vars.Set("Message",warning);
            ctx.Log(warning,false);
        }
        ctx.Vars.Set("OffsetX",lastX);
        ctx.Vars.Set("OffsetY",lastY);
        ctx.Vars.Set("AlignResponse",lastResponse);
        ctx.Vars.Set("MaxOffset", align ? maxOffset : -1d);
        bool preview = WeightPreview(p) || map;
        ctx.Vars.Set("QualityMeasured",stats && !preview);
        foreach (string key in new[]{"SaturatedPercent","HighlightPercent","DarkPercent","NoiseEstimate","Sharpness"})
            ctx.Vars.Set(key,-1d);
        if (preview)
        {
            ctx.Vars.Set("FusionStatus",map ? "缺陷响应图" : "权重图");
            if (area != full)
                Cv2.CopyMakeBorder(dst,dst,area.Y,full.Height-area.Bottom,area.X,full.Width-area.Right,BorderTypes.Constant,Scalar.All(0));
            return accepted.Count;
        }
        bool rawPair=defect && p.Str("PairOutput")=="融合原图";
        bool suppress=p.Bool("SuppressHighlights"),denoise=p.Bool("Denoise"),lighting=p.Bool("CorrectLighting");
        bool flat=lighting && p.Str("LightingMode","动态背景")=="标准平场";
        times.Mark(-1);
        if (stats)
        {
            ctx.Vars.Set("InputSharpness",Measure(ctx,p,baseArea,scale,true).Sharpness);
            ctx.Vars.Set("InputNoise",EstimateNoise(ctx,baseArea,scale)/scale);
            ctx.Vars.Set("InputMean",Cv2.Mean(baseArea).Val0);
        }
        if (rawPair) suppress=denoise=lighting=flat=false;
        if (stats || suppress)
        {
            var measured = Measure(ctx,p,dst,scale,stats);
            ctx.Vars.Set("SaturatedPercent",measured.Saturated);
            ctx.Vars.Set("DarkPercent",measured.Dark);
            ctx.Vars.Set("HighlightPercent",measured.Highlights);
            if (stats) ctx.Vars.Set("Sharpness",measured.Sharpness);
            times.Mark(stats ? 4 : 6);
        }
        if (stats || denoise)
        {
            double sigma=EstimateNoise(ctx,dst,scale);
            ctx.Vars.Set("NoiseEstimate",sigma/scale);
            times.Mark(stats ? 4 : 5);
            if(denoise && sigma>0) { FilterNoise(ctx,p,dst,sigma); times.Mark(5); }
        }
        token.ThrowIfCancellationRequested();
        if (flat) { FlatField(ctx,p,dst,scale,area,full); times.Mark(7); }
        if (suppress) { ApplyTable(ctx,p,dst,scale); times.Mark(6); }
        if (lighting && !flat) { Correct(ctx,p,dst,dst,scale); times.Mark(7); }
        token.ThrowIfCancellationRequested();
        // Existing recipes apply CLAHE before defect enhancement. Never run it twice.
        if (!rawPair && p.Bool("LocalContrast") && !(p.Bool("OutputSharpen") && p.Bool("OutputContrast"))) { Contrast(p,dst); times.Mark(8); }
        if (!rawPair && p.Bool("EnhanceDefects")) { Enhance(ctx,p,dst,dst,scale,area,full); times.Mark(9); }
        if (!rawPair) EnhanceOutput(ctx,p,dst,times);
        if (stats)
        {
            // Preserve the legacy pre-processing metrics and report final pixels separately.
            bool processed = !rawPair && (denoise || suppress || lighting || p.Bool("LocalContrast") || p.Bool("EnhanceDefects") || p.Bool("OutputSharpen"));
            ctx.Vars.Set("OutputSharpness",processed ? Measure(ctx,p,dst,scale,true).Sharpness : ctx.Vars.Get("Sharpness"));
            ctx.Vars.Set("OutputNoise",processed ? EstimateNoise(ctx,dst,scale)/scale : ctx.Vars.Get("NoiseEstimate"));
            ctx.Vars.Set("OutputMean",Cv2.Mean(dst).Val0);
            times.Mark(4);
        }
        times.Mark(-1);
        if (area != full)
        {
            using var result = dst.Clone();
            frames[Math.Max(0,selected-1)].CopyTo(dst);
            using var target = new Mat(dst,area);
            result.CopyTo(target);
        }
        return accepted.Count;
    }

    private static void Average(OpContext ctx, ParamBag p, List<Mat> images, Mat dst)
    {
        if (images.Count==2 && images[0].Type()==MatType.CV_8UC1 && images[0].Total()>=2000000)
        {
            var size=images[0].Size();
            dst.Create(size,MatType.CV_8UC1);
            Parallel.For(0,(size.Height+127)/128,Options(ctx,p),i=>
            {
                var rect=new Rect(0,i*128,size.Width,Math.Min(128,size.Height-i*128));
                using var a=new Mat(images[0],rect);
                using var b=new Mat(images[1],rect);
                using var target=new Mat(dst,rect);
                Cv2.AddWeighted(a,0.5,b,0.5,0,target);
            });
            return;
        }
        if (images.Count == 2) { Cv2.AddWeighted(images[0],0.5,images[1],0.5,0,dst); return; }
        var first = images[0];
        var depth = first.Depth() == MatType.CV_8U || first.Depth() == MatType.CV_16U ? MatType.CV_32F : MatType.CV_64F;
        using var sum = new Mat();
        first.ConvertTo(sum,depth);
        for (int i=1; i<images.Count; i++)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            Cv2.Add(sum,images[i],sum,dtype:depth);
        }
        sum.ConvertTo(dst,first.Type(),1.0/images.Count);
    }

    // Row pointers respect ROI strides. Inputs are validated single-channel unsigned mats.
    private static unsafe void Fuse(Mat[] frames, double[] weights, string mode, Mat dst, int scale, ParallelOptions options, Rect[] bounds=null)
    {
        int n = frames.Length, width = frames[0].Width, max = scale*255;
        dst.Create(frames[0].Size(), frames[0].Type());
        int kind = mode switch { "中值融合"=>0, "去极值平均"=>1, "加权平均"=>2, "普通平均"=>4, _=>3 };
        Parallel.For(0,dst.Height,options,y =>
        {
            byte** rows = stackalloc byte*[n];
            int left=0,right=width;
            for (int i=0;i<n;i++)
            {
                if (bounds==null)
                {
                    rows[i]=(byte*)frames[i].Ptr(y);
                    continue;
                }
                var b=bounds[i];
                rows[i]=y>=b.Y && y<b.Bottom ? (byte*)frames[i].Ptr(y-b.Y) : null;
                left=Math.Max(left,b.X);
                right=rows[i]==null ? 0 : Math.Min(right,b.Right);
            }
            byte* output=(byte*)dst.Ptr(y);
            Span<int> values=stackalloc int[n];
            // Vectorize only the common overlap. Outside it each pixel has its own sample count.
            int end=left;
            if (right>left)
            {
                int bytes=scale==1 ? 1 : 2;
                byte** center=stackalloc byte*[n];
                for(int i=0;i<n;i++) center[i]=rows[i]+(left-(bounds?[i].X ?? 0))*bytes;
                end+=VectorRow(center,output+left*bytes,right-left,n,scale!=1,kind);
            }
            for (int x=0;x<width;x++)
            {
                if (x==left && end>left) { x=end-1; continue; }
                int min=max, high=0, count=0;
                double sum=0, total=0;
                for (int i=0;i<n;i++)
                {
                    int column=x;
                    if (bounds!=null)
                    {
                        column-=bounds[i].X;
                        if (rows[i]==null || (uint)column>=(uint)bounds[i].Width) continue;
                    }
                    int v=scale==1 ? rows[i][column] : ((ushort*)rows[i])[column];
                    count++;
                    if (kind==0) values[count-1]=v;
                    else if (kind==4) sum+=v;
                    else if (kind==1) { min=Math.Min(min,v); high=Math.Max(high,v); sum+=v; }
                    else
                    {
                        // Triangular exposure weight peaks at mid-gray. Retain fully clipped pixels if all are clipped.
                        double w=kind==2 ? weights[i] : Math.Max(1e-6,Math.Min(v,max-v));
                        sum+=v*w;
                        total+=w;
                    }
                }
                if (kind==0) values[..count].Sort();
                double value=kind switch {
                    0 => (values[(count-1)/2]+values[count/2])*0.5,
                    // At a shifted border fewer than three samples cannot be trimmed.
                    1 => count<3 ? sum/count : (sum-min-high)/(count-2),
                    4 => (float)sum*(1f/count),
                    _ => sum/total };
                if (scale==1) output[x]=(byte)Math.Round(value);
                else ((ushort*)output)[x]=(ushort)Math.Round(value);
            }
        });
        GC.KeepAlive(frames);
    }

    private static void FilterNoise(OpContext ctx,ParamBag p,Mat src,double sigma)
    {
        double blend=Number(p,"DenoiseStrength",50,0,100)/100;
        if (blend==0) return;
        var input=Buffers(ctx).A;
        var filtered=Buffers(ctx).B;
        src.ConvertTo(input,MatType.CV_32F);
        Cv2.BilateralFilter(input,filtered,5,2*sigma,1.5);
        Cv2.AddWeighted(input,1-blend,filtered,blend,0,src,src.Depth());
    }

    private static void FlatField(OpContext ctx, ParamBag p, Mat src, int scale, Rect area, Rect full)
    {
        Mat Read(int slot)
        {
            var mat=ctx.Images.Get(slot);
            if (mat==null || mat.Empty() || mat.Type()!=src.Type() || mat.Size()!=full.Size)
                throw new ArgumentException($"平场标定图 IM{slot} 缺失或规格不一致");
            return new Mat(mat,area);
        }
        using var white=Read(p.Int("WhiteSlot",30));
        using var dark=Read(p.Int("DarkSlot",31));
        double target=Number(p,"Target",128,1,255)*scale;
        double blend=Number(p,"Strength",65,0,100)/100;
        double limit=Number(p,"MaxGain",2,1,8);
        var gain=Buffers(ctx).A;
        var corrected=Buffers(ctx).B;
        Cv2.Subtract(white,dark,gain,dtype:MatType.CV_32F);
        Cv2.MinMaxLoc(gain,out double min,out double max);
        if (min<=0) throw new ArgumentException("平场标定无效，白场必须逐像素高于暗场");
        Cv2.Max(gain,target/limit,gain);
        Cv2.Divide(target,gain,gain);
        Cv2.Subtract(src,dark,corrected,dtype:MatType.CV_32F);
        Cv2.Max(corrected,0,corrected);
        Cv2.Multiply(corrected,gain,corrected);
        Cv2.AddWeighted(src,1-blend,corrected,blend,0,src,src.Depth());
    }
}


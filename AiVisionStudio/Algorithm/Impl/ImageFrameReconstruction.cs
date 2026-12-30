using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

public sealed partial class ImageFrameMeanOp
{
    internal const string ReconstructionMode = "运动工件超分辨率";
    private readonly record struct Observation(Mat Frame, int X, int Y, double Dx, double Dy);

    private static int Reconstruct(OpContext ctx, ParamBag p, Mat[] frames, Mat dst, StageTimes times)
    {
        var first = frames[0];
        if (first.Type()!=MatType.CV_8UC1 && first.Type()!=MatType.CV_16UC1)
            throw new ArgumentException("运动工件重建需要 8 位或 16 位灰度图");
        var roi = new Rect(p.Int("FrameX"),p.Int("FrameY"),p.Int("FrameWidth"),p.Int("FrameHeight"));
        if (!p.Bool("FrameROI") || roi.Width<32 || roi.Height<32 || roi.X<0 || roi.Y<0 ||
            roi.X>first.Width-roi.Width || roi.Y>first.Height-roi.Height)
            throw new ArgumentException("请用顶部 ROI 框选首帧工件上的稳定纹理，至少 32 × 32 像素，避开静止背景");
        if ((long)roi.Width*roi.Height>int.MaxValue/8)
            throw new ArgumentException("重建区域过大，请缩小 ROI");
        using var model = new Mat(first,roi);
        Cv2.MeanStdDev(model,out _,out Scalar deviation);
        if (deviation.Val0<1) throw new ArgumentException("选区缺少纹理，请框选二维码、刻字或工件轮廓");
        double minScore=Number(p,"TrackScore",0.75,0.5,1);
        int iterations=p.Int("RebuildIterations",5);
        if (iterations is <1 or >12) throw new ArgumentException("重建迭代次数应为 1~12");
        times.Mark(0);
        var samples = new List<Observation> { new(first,roi.X,roi.Y,0,0) };
        bool horizontal=false, vertical=false;
        double maxOffset=0, response=0;
        for (int i=1;i<frames.Length;i++)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            var position = TrackPart(ctx,model,frames[i],i+1,minScore,out response);
            int x=(int)Math.Round(position.X), y=(int)Math.Round(position.Y);
            double dx=position.X-x, dy=position.Y-y;
            horizontal |= Math.Abs(dx)>=0.12;
            vertical |= Math.Abs(dy)>=0.12;
            maxOffset=Math.Max(maxOffset,Math.Sqrt(Math.Pow(position.X-roi.X,2)+Math.Pow(position.Y-roi.Y,2)));
            samples.Add(new(frames[i],x,y,dx,dy));
        }
        if (!horizontal && !vertical)
            throw new ArgumentException($"各帧接近整数像素平移，最大亚像素偏差 {samples.Max(s=>Math.Max(Math.Abs(s.Dx),Math.Abs(s.Dy))):F3} px，低于 0.12 px。请调整连拍间隔或改用普通平均");
        times.Mark(2);
        BackProject(ctx,p,model,samples,dst,iterations);
        times.Mark(3);
        EnhanceOutput(ctx,p,dst,times);
        var last=samples[^1];
        ctx.Vars.Set("OffsetX",last.X+last.Dx-roi.X);
        ctx.Vars.Set("OffsetY",last.Y+last.Dy-roi.Y);
        ctx.Vars.Set("MaxOffset",maxOffset);
        ctx.Vars.Set("AlignResponse",response);
        ctx.Vars.Set("ReconstructionX",roi.X);
        ctx.Vars.Set("ReconstructionY",roi.Y);
        ctx.Vars.Set("SamplingAxes",horizontal && vertical ? "X、Y" : horizontal ? "仅 X" : "仅 Y");
        // Laplacian variance on different pixel grids is not directly comparable.
        ctx.Vars.Set("QualityMeasured",false);
        return samples.Count;
    }

    // Locate the moving template across the whole frame, then refine on native pixels.
    // Each level uses the same integer reduction for both images to avoid scale drift.
    private static Point2d TrackPart(OpContext ctx,Mat model,Mat frame,int index,double minScore,out double response)
    {
        int factor=1;
        int shorter=Math.Min(model.Width,model.Height);
        while (factor<16 && shorter>=factor*96) factor*=2;
        int x=0,y=0;
        response=0;
        for (bool initial=true;;initial=false,factor/=2)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            int maxX=frame.Width-model.Width,maxY=frame.Height-model.Height;
            int left=initial ? 0 : Math.Max(0,x-5*factor);
            int top=initial ? 0 : Math.Max(0,y-5*factor);
            int right=initial ? maxX : Math.Min(maxX,x+5*factor);
            int bottom=initial ? maxY : Math.Min(maxY,y+5*factor);
            int w=model.Width/factor,h=model.Height/factor;
            using var pattern=Reduce(model,0,0,w,h,factor);
            using var search=Reduce(frame,left,top,w+(right-left)/factor,h+(bottom-top)/factor,factor);
            using var scores=new Mat();
            Cv2.MatchTemplate(search,pattern,scores,TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores,out _,out response,out _,out var peak);
            x=left+peak.X*factor;
            y=top+peak.Y*factor;
            if (!double.IsFinite(response) || response < (factor==1 ? minScore : 0.45))
                throw new ArgumentException($"第 {index} 帧未可靠定位工件，请确认同一工件完整可见且没有明显旋转或拖影");
            if (initial)
            {
                using var alternatives=scores.Clone();
                Cv2.Rectangle(alternatives,new Rect(peak.X-3,peak.Y-3,7,7),Scalar.All(-1),-1);
                Cv2.MinMaxLoc(alternatives,out double _,out double other);
                if (other>=response-0.015)
                    throw new ArgumentException($"第 {index} 帧存在多个相似位置，请在 ROI 中包含独特标记");
            }
            if (factor!=1) continue;
            if (peak.X==0 || peak.Y==0 || peak.X==scores.Width-1 || peak.Y==scores.Height-1)
                throw new ArgumentException($"第 {index} 帧选区靠近搜索边界，请缩小 ROI 并保留移动余量");
            double center=response;
            double Fraction(int i,int j)
            {
                double a=scores.At<float>(peak.Y-j,peak.X-i), b=scores.At<float>(peak.Y+j,peak.X+i);
                double curvature=2*center-a-b;
                if (curvature<=1e-6) throw new ArgumentException($"第 {index} 帧纹理不足，无法确定亚像素位移");
                return (b-a)/(2*curvature);
            }
            return new Point2d(x+Fraction(1,0),y+Fraction(0,1));
        }

        static Mat Reduce(Mat src,int x,int y,int w,int h,int step)
        {
            using var crop=new Mat(src,new Rect(x,y,w*step,h*step));
            using var small=new Mat();
            if (step>1) Cv2.Resize(crop,small,new Size(w,h),0,0,InterpolationFlags.Area);
            var result=new Mat();
            (step==1 ? crop : small).ConvertTo(result,MatType.CV_32F);
            return result;
        }
    }

    // A sensor pixel integrates a 2 x 2 area of the reconstruction. At fractional
    // translations its footprint spans three cells per axis. Apply the forward
    // model and its transpose to the original observations, without pre-warping.
    private static unsafe void BackProject(OpContext ctx,ParamBag p,Mat model,List<Observation> samples,Mat dst,int iterations)
    {
        int width=model.Width*2,height=model.Height*2;
        bool wide=model.Type()==MatType.CV_16UC1;
        dst.Create(height,width,model.Type());
        const int rows=64;
        int halo=iterations+1;
        Parallel.For(0,(model.Height+rows-1)/rows,Options(ctx,p),block =>
        {
            int start=block*rows,end=Math.Min(model.Height,start+rows);
            int top=Math.Max(0,start-halo),bottom=Math.Min(model.Height,end+halo);
            using var strip=new Mat(model,new Rect(0,top,model.Width,bottom-top));
            using var seed=new Mat();
            using var estimate=new Mat();
            Cv2.Resize(strip,seed,new Size(width,2*strip.Height),0,0,InterpolationFlags.Linear);
            seed.ConvertTo(estimate,MatType.CV_32F);
            using var correction=new Mat(estimate.Size(),MatType.CV_32F);
            for (int pass=0;pass<iterations;pass++)
            {
                correction.SetTo(Scalar.All(0));
                foreach (var sample in samples)
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    int sx=sample.Dx>0 ? -1 : 0, sy=sample.Dy>0 ? -1 : 0;
                    float a=(float)(sample.Dx>0 ? sample.Dx : 0.5+sample.Dx);
                    float b=(float)(sample.Dy>0 ? sample.Dy : 0.5+sample.Dy);
                    for (int y=1;y<bottom-top-1;y++)
                    {
                        var input=(byte*)sample.Frame.Ptr(sample.Y+top+y);
                        var e=(float*)estimate.Ptr(2*y+sy);
                        var c=(float*)correction.Ptr(2*y+sy);
                        for (int x=1;x<width/2-1;x++)
                        {
                            int k=2*x+sx, col=sample.X+x;
                            float actual=wide ? ((ushort*)input)[col] : input[col];
                            float predicted=b*Sum(e+k,a)+0.5f*Sum(e+k+width,a)+(0.5f-b)*Sum(e+k+2*width,a);
                            float residual=actual-predicted;
                            Add(c+k,a,b*residual);
                            Add(c+k+width,a,0.5f*residual);
                            Add(c+k+2*width,a,(0.5f-b)*residual);
                        }
                    }
                }
                Cv2.AddWeighted(estimate,1,correction,3.2/samples.Count,0,estimate);
            }
            using var core=new Mat(estimate,new Rect(0,2*(start-top),width,2*(end-start)));
            using var output=new Mat(dst,new Rect(0,2*start,width,core.Height));
            core.ConvertTo(output,model.Type());
        });
        static float Sum(float* r,float a) => a*r[0]+0.5f*r[1]+(0.5f-a)*r[2];
        static void Add(float* r,float a,float v)
        {
            r[0]+=a*v; r[1]+=0.5f*v; r[2]+=(0.5f-a)*v;
        }
    }
}

using OpenCvSharp;
using V = System.Numerics.Vector<float>;
using Vec = System.Numerics.Vector;

namespace AiVisionStudio.Algorithm.Impl;

public sealed partial class ImageFrameMeanOp
{
    internal const string DefectMode = "双帧缺陷增强";

    // Work in floating point, normalized to 0..255 even for 16-bit sensors.
    // Tiles include the full support of both the focus and background filters.
    private static unsafe void FuseDefects(OpContext ctx, ParamBag p, Mat first, Mat second,
        Rect overlap, Mat dst, int scale)
    {
        string output = p.Str("PairOutput","增强图像");
        if (output is not ("融合原图" or "增强图像" or "缺陷响应图"))
            throw new ArgumentException("未知双帧输出类型");
        bool map = output=="缺陷响应图";
        int radius = (int)Number(p,"PairRadius",9,2,64);
        float gain = output=="融合原图" ? 0 : (float)Number(p,"PairGain",135,0,300)/100;
        using var reference = new Mat(first,overlap);
        float noiseA = (float)(EstimateNoise(ctx,reference,scale)/scale);
        float noiseB = (float)(EstimateNoise(ctx,second,scale)/scale);
        float threshold = (float)Number(p,"PairNoise",1.5,0,6) *
            MathF.Max(0.5f/scale,MathF.Sqrt(noiseA*noiseA+noiseB*noiseB)*0.5f);
        // Compensate small exposure drift only. Preserve the first frame's black level.
        double bias = Math.Clamp((Cv2.Mean(reference).Val0-Cv2.Mean(second).Val0)/scale,-12,12);
        if (map)
        {
            dst.Create(first.Size(),first.Type());
            dst.SetTo(Scalar.All(0));
        }
        else first.CopyTo(dst);
        const int tile = 256;
        int halo = Math.Max(radius,6);
        int cols = (second.Width+tile-1)/tile, rows = (second.Height+tile-1)/tile;
        Parallel.For(0,cols*rows,Options(ctx,p),i =>
        {
            int x=i%cols*tile, y=i/cols*tile;
            int w=Math.Min(tile,overlap.Width-x), h=Math.Min(tile,overlap.Height-y);
            int left=Math.Max(0,x-halo), top=Math.Max(0,y-halo);
            var window=new Rect(left,top,Math.Min(overlap.Width,x+w+halo)-left,
                Math.Min(overlap.Height,y+h+halo)-top);
            using var a=new PairBand(reference,window,scale,0,radius);
            using var b=new PairBand(second,window,scale,bias,radius);
            using var result=new Mat(h,w,MatType.CV_32F);
            for (int j=0;j<h;j++)
            {
                int row=y-top+j, start=x-left;
                float* av=(float*)a.Value.Ptr(row)+start, bv=(float*)b.Value.Ptr(row)+start;
                float* af=(float*)a.Focus.Ptr(row)+start, bf=(float*)b.Focus.Ptr(row)+start;
                float* ad=(float*)a.Detail.Ptr(row)+start, bd=(float*)b.Detail.Ptr(row)+start;
                float* line=(float*)result.Ptr(j);
                int k=0;
                for (;k<=w-V.Count;k+=V.Count)
                {
                    var fa=Vec.Max(V.Zero,Vec.Load(af+k)-new V(0.64f*noiseA*noiseA));
                    var fb=Vec.Max(V.Zero,Vec.Load(bf+k)-new V(0.64f*noiseB*noiseB));
                    var balance=(fa-fb)/(fa+fb+new V(noiseA*noiseA+noiseB*noiseB+1e-5f));
                    var weight=new V(0.5f)+0.30f*balance*Vec.Abs(balance);
                    var value=Vec.Load(av+k)*weight+Vec.Load(bv+k)*(V.One-weight);
                    var da=Vec.Load(ad+k);
                    var db=Vec.Load(bd+k);
                    var common=Vec.ConditionalSelect(Vec.GreaterThan(da*db,V.Zero),
                        Vec.Min(Vec.Abs(da),Vec.Abs(db)),V.Zero);
                    var strength=Vec.Max(V.Zero,common-new V(threshold));
                    var boost=Vec.Min(new V(24),gain*strength);
                    var enhanced=value+Vec.ConditionalSelect(Vec.LessThan(da,V.Zero),-boost,boost);
                    Vec.Store(map ? 8*strength : enhanced,line+k);
                }
                for (;k<w;k++)
                {
                    // Noise-corrected local focus. Keep equal weights in flat or ambiguous areas.
                    float fa=MathF.Max(0,af[k]-0.64f*noiseA*noiseA);
                    float fb=MathF.Max(0,bf[k]-0.64f*noiseB*noiseB);
                    float balance=(fa-fb)/(fa+fb+noiseA*noiseA+noiseB*noiseB+1e-5f);
                    float weight=0.5f+0.30f*balance*MathF.Abs(balance);
                    float value=av[k]*weight+bv[k]*(1-weight);
                    // Only boost signed, spatially coincident structure. Single-frame
                    // evidence remains in the base image without extra amplification.
                    float common=ad[k]*bd[k]>0 ? MathF.Min(MathF.Abs(ad[k]),MathF.Abs(bd[k])) : 0;
                    float strength=MathF.Max(0,common-threshold);
                    float boost=MathF.Min(24,gain*strength);
                    line[k]=map ? 8*strength : value+MathF.CopySign(boost,ad[k]);
                }
            }
            using var target=new Mat(dst,new Rect(overlap.X+x,overlap.Y+y,w,h));
            result.ConvertTo(target,first.Type(),scale);
        });
    }

    private sealed class PairBand : IDisposable
    {
        internal readonly Mat Value=new(), Focus=new(), Detail=new();

        internal PairBand(Mat image,Rect window,int scale,double offset,int radius)
        {
            try
            {
                using var roi=new Mat(image,window);
                roi.ConvertTo(Value,MatType.CV_32F,1d/scale,offset);
                using var smooth=new Mat();
                Cv2.GaussianBlur(Value,smooth,new Size(3,3),0);
                Cv2.Subtract(Value,smooth,Focus);
                Cv2.Multiply(Focus,Focus,Focus);
                Cv2.Blur(Focus,Focus,new Size(11,11));
                Cv2.Blur(Value,Detail,new Size(2*radius+1,2*radius+1));
                Cv2.Subtract(smooth,Detail,Detail);
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            Value.Dispose();
            Focus.Dispose();
            Detail.Dispose();
        }
    }
}

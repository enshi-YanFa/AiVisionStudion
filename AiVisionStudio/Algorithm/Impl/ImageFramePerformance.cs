using OpenCvSharp;
using System.Diagnostics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;


namespace AiVisionStudio.Algorithm.Impl;

public sealed partial class ImageFrameMeanOp
{
    // One cache per execution scope. Never retain any input or published output.
    private sealed class Scratch : IDisposable
    {
        public readonly Mat A = new(), B = new(), Snapshot = new(), Lut = new(), Window = new();
        public (int Scale, double Threshold, double Strength) TableKey;
        public readonly int[] Histogram = new int[131071];
        public void Dispose() { A.Dispose(); B.Dispose(); Snapshot.Dispose(); Lut.Dispose(); Window.Dispose(); }
    }
    private static Scratch Buffers(OpContext ctx) =>
        ctx.GetOrCreateScopedResource("frame-mean/scratch", () => new Scratch());

    // Share the automatic worker budget among active frame-mean calls, without
    // changing process-wide OpenCV settings used by other operators.
    private static int running;
    private sealed class StageTimes
    {
        private static readonly string[] Names = ["Check","Reject","Align","Fusion","Quality","Denoise",
            "Highlights","Lighting","Contrast","Defects","Output"];
        private readonly long[] elapsed = new long[Names.Length];
        private long last = Stopwatch.GetTimestamp();
        public int Fallbacks;
        public void Mark(int stage)
        {
            long now = Stopwatch.GetTimestamp();
            if (stage >= 0) elapsed[stage] += now - last;
            last = now;
        }
        public string Publish(OpContext ctx)
        {
            string[] labels = ["检查","剔除","对齐","融合","统计","降噪","抑光","光照","对比度","缺陷","输出"];
            var parts = new List<string>();
            for (int i=0;i<Names.Length;i++)
            {
                double ms = elapsed[i] * 1000d / Stopwatch.Frequency;
                ctx.Vars.Set(Names[i]+"Ms",ms);
                if (elapsed[i]>0) parts.Add($"{labels[i]} {ms:F2}");
            }
            ctx.Vars.Set("AlignFallbacks",Fallbacks);
            if (Fallbacks>0) parts.Add($"原分辨率回退 {Fallbacks} 帧");
            return string.Join("，",parts);
        }
    }

    // AVX2 lanes widen before accumulation. 31 * 65535 fits exactly in int and float.
    private static unsafe int VectorRow(byte** rows, byte* dst, int width, int n, bool wide, int kind)
    {
        if (!Avx2.IsSupported || !Sse41.IsSupported) return 0;
        int x=0;
        if (kind==0 && n==5)
        {
            for (;x<=width-(wide?16:32);x+=wide?16:32)
            {
                if (wide)
                    Median5<ushort>((ushort**)rows,(ushort*)dst,x);
                else Median5<byte>(rows,dst,x);
            }
            return x;
        }
        if (kind!=1 && kind!=4) return 0;
        var divisor=Vector256.Create((float)(kind==1?n-2:n));
        for (;x<=width-8;x+=8)
        {
            var sum=Vector256<int>.Zero;
            var low=Vector256.Create(65535);
            var high=Vector256<int>.Zero;
            for (int i=0;i<n;i++)
            {
                var v=wide ? Avx2.ConvertToVector256Int32((ushort*)rows[i]+x)
                           : Avx2.ConvertToVector256Int32(rows[i]+x);
                sum=Avx2.Add(sum,v);
                if (kind==1) { low=Avx2.Min(low,v); high=Avx2.Max(high,v); }
            }
            if (kind==1) sum-=low+high;
            // Match OpenCV ConvertTo reciprocal multiplication for ordinary averages.
            var floats=Avx.ConvertToVector256Single(sum);
            var rounded=Avx.ConvertToVector256Int32(kind==4 ? floats*Vector256.Create(1f/n) : floats/divisor);
            var words=Sse41.PackUnsignedSaturate(rounded.GetLower(),rounded.GetUpper());
            if (wide) words.Store((ushort*)dst+x);
            else Sse2.PackUnsignedSaturate(words.AsInt16(),Vector128<short>.Zero).GetLower().Store(dst+x);
        }
        return x;
    }

    private static unsafe void Median5<T>(T** r,T* dst,int x) where T:unmanaged
    {
        static void Pair(ref Vector256<T> a,ref Vector256<T> b)
        {
            var min=Vector256.Min(a,b);
            b=Vector256.Max(a,b);
            a=min;
        }
        var a=Vector256.Load(r[0]+x);
        var b=Vector256.Load(r[1]+x);
        var c=Vector256.Load(r[2]+x);
        var d=Vector256.Load(r[3]+x);
        var e=Vector256.Load(r[4]+x);
        Pair(ref a,ref b); Pair(ref c,ref d); Pair(ref a,ref c); Pair(ref b,ref d);
        Pair(ref b,ref c); Pair(ref b,ref e); Pair(ref c,ref e); Pair(ref b,ref c);
        c.Store(dst+x);
    }

    private static unsafe void ApplyTable(OpContext ctx,ParamBag p,Mat src,int scale)
    {
        double threshold=Number(p,"Threshold",220,1,254)*scale;
        double strength=Number(p,"Compression",50,0,100)/100;
        if (strength==0) return;
        var cache=Buffers(ctx);
        var table=cache.Lut;
        if (cache.TableKey!=(scale,threshold,strength))
        {
            cache.TableKey=default;
            using var ramp=new Mat(1,255*scale+1,src.Type());
            byte* data=(byte*)ramp.Ptr(0);
            for (int i=0;i<=255*scale;i++)
                if (scale==1) data[i]=(byte)i; else ((ushort*)data)[i]=(ushort)i;
            using var excess=new Mat();
            Cv2.Subtract(ramp,Scalar.All(threshold),excess);
            Cv2.AddWeighted(ramp,1,excess,-strength,0,table);
            cache.TableKey=(scale,threshold,strength);
        }
        int width=src.Width;
        Parallel.For(0,src.Height,Options(ctx,p),y=>
        {
            byte* row=(byte*)src.Ptr(y);
            byte* lut=(byte*)table.Ptr(0);
            if (scale==1) for(int x=0;x<width;x++) row[x]=lut[row[x]];
            else for(int x=0;x<width;x++) ((ushort*)row)[x]=((ushort*)lut)[((ushort*)row)[x]];
        });
    }

    // Same four-neighbour Laplacian as ksize=1 with REFLECT_101 borders.
    // Accumulate integer moments; widen the squared terms before overflow.
    private readonly record struct FrameStatistics(double Saturated, double Dark, double Highlights, double Sharpness);

    private static unsafe FrameStatistics ByteStatistics(OpContext ctx,ParamBag p,Mat src,double threshold,bool stats)
    {
        int width=src.Width,height=src.Height;
        long zeros=0,clipped=0,bright=0,sum=0,squares=0;
        var floor=Vector128.Create((byte)Math.Ceiling(threshold));
        var white=Vector128.Create((byte)255);
        Parallel.For(0,(height+63)/64,Options(ctx,p),block=>
        {
            long z=0,c=0,b=0,s=0,q=0;
            int end=Math.Min(height,block*64+64);
            for(int y=block*64;y<end;y++)
            {
                var row=(byte*)src.Ptr(y);
                var up=(byte*)src.Ptr(y==0?1:y-1);
                var down=(byte*)src.Ptr(y+1==height?height-2:y+1);
                var sums=Vector256<int>.Zero;
                var sq=Vector256<long>.Zero;
                int x=1;
                for(;x<=width-17;x+=16)
                {
                    var pixels=Vector128.Load(row+x);
                    z+=System.Numerics.BitOperations.PopCount((uint)Sse2.MoveMask(Sse2.CompareEqual(pixels,Vector128<byte>.Zero)));
                    c+=System.Numerics.BitOperations.PopCount((uint)Sse2.MoveMask(Sse2.CompareEqual(pixels,white)));
                    b+=System.Numerics.BitOperations.PopCount((uint)Sse2.MoveMask(Sse2.CompareEqual(Sse2.Max(pixels,floor),pixels)));
                    if (!stats) continue;
                    var lap=Avx2.ConvertToVector256Int16(row+x-1)+Avx2.ConvertToVector256Int16(row+x+1)
                        +Avx2.ConvertToVector256Int16(up+x)+Avx2.ConvertToVector256Int16(down+x)
                        -Avx2.ShiftLeftLogical(Avx2.ConvertToVector256Int16(pixels),2);
                    sums+=Avx2.MultiplyAddAdjacent(lap,Vector256.Create((short)1));
                    var pairs=Avx2.MultiplyAddAdjacent(lap,lap);
                    sq+=Avx2.ConvertToVector256Int64(pairs.GetLower())+Avx2.ConvertToVector256Int64(pairs.GetUpper());
                }
                s+=Vector256.Sum(sums);
                q+=Vector256.Sum(sq);
                // First column plus remaining tail, including last column.
                for(int i=0;i<width;i=i==0?x:i+1)
                {
                    int v=row[i];
                    if(v==0)z++;
                    if(v==255)c++;
                    if(v>=threshold)b++;
                    if (!stats) continue;
                    int lap=up[i]+down[i]+row[i==0?1:i-1]+row[i==width-1?width-2:i+1]-4*v;
                    s+=lap;
                    q+=lap*lap;
                }
            }
            Interlocked.Add(ref zeros,z);
            Interlocked.Add(ref clipped,c);
            Interlocked.Add(ref bright,b);
            Interlocked.Add(ref sum,s);
            Interlocked.Add(ref squares,q);
        });
        double total=src.Total(),unit=100/total,mean=sum/total;
        return new(clipped*unit,zeros*unit,bright*unit,Math.Max(0,squares/total-mean*mean));
    }


    private static unsafe FrameStatistics Measure(OpContext ctx,ParamBag p,Mat src,int scale,bool stats)
    {
        double threshold=(p.Bool("SuppressHighlights")?Number(p,"Threshold",220,1,254):220)*scale;
        int width=src.Width,height=src.Height,max=255*scale;
        if(scale==1 && Avx2.IsSupported && width>=18 && height>=2 && width<=1000000)
        {
            return ByteStatistics(ctx,p,src,threshold,stats);
        }
        long dark=0,bright=0,saturated=0;
        double sum=0,squares=0;
        var gate=new object();
        int step=stats ? 128 : 256;
        Parallel.For(0,(height+step-1)/step,Options(ctx,p),block=>
        {
            int top=block*step,end=Math.Min(height,top+step);
            long d=0,s=0,b=0;
            for(int y=top;y<end;y++)
            {
                byte* row=(byte*)src.Ptr(y);
                for(int x=0;x<width;x++)
                {
                    int v=scale==1 ? row[x] : ((ushort*)row)[x];
                    if(v==0)d++;
                    if(v==max)s++;
                    if(v>=threshold)b++;
                }
            }
            double mean=0,var=0;
            if(stats)
            {
                // Explicit one-row halo keeps Laplacian identical at strip boundaries.
                int start=Math.Max(0,top-1);
                using var strip=new Mat(src,new Rect(0,start,width,Math.Min(height,end+1)-start));
                using var lap=new Mat();
                Cv2.Laplacian(strip,lap,MatType.CV_32F,1,1.0/scale);
                using var core=new Mat(lap,new Rect(0,top-start,width,end-top));
                Cv2.MeanStdDev(core,out Scalar m,out Scalar sd);
                mean=m.Val0;
                var=sd.Val0*sd.Val0;
            }
            lock(gate)
            {
                dark+=d; saturated+=s; bright+=b;
                double count=(double)width*(end-top);
                sum+=mean*count;
                squares+=(var+mean*mean)*count;
            }
        });
        double total=src.Total(),unit=100/total;
        return new(saturated*unit,dark*unit,bright*unit,Math.Max(0,squares/total-sum/total*(sum/total)));
    }

    private static unsafe double EstimateNoise(OpContext ctx,Mat src,int scale)
    {
        int width=src.Width,height=src.Height;
        int step=Math.Max(2,(int)Math.Sqrt(src.Total()/50000.0));
        int[] hist=Buffers(ctx).Histogram;
        Array.Clear(hist,0,510*scale+1);
        int count=0;
        for(int y=0;y+1<height;y+=step)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            byte* a=(byte*)src.Ptr(y),b=(byte*)src.Ptr(y+1);
            for(int x=0;x+1<width;x+=step)
            {
                int diff=scale==1 ? a[x]-b[x]-a[x+1]+b[x+1] :
                    ((ushort*)a)[x]-((ushort*)b)[x]-((ushort*)a)[x+1]+((ushort*)b)[x+1];
                hist[Math.Abs(diff)]++;
                count++;
            }
        }
        if (count==0) return 0;
        int remaining=count/2,median=0;
        while(remaining>=hist[median]) remaining-=hist[median++];
        return median/1.34898;
    }


    // Pyramid translation only. All samples are spread across the full field of view.
    private sealed class Registration : IDisposable
    {
        private readonly Mat reference=new(),moving=new(),prepared=new(),small=new(),reduced=new(),taper=new();
        private readonly Mat fullWindow,first;
        private readonly double baseline;
        private readonly int factor;
        private readonly bool verify, automatic, defectPair;
        private readonly Size coarse;
        public Registration(OpContext ctx,Mat source,double mean,ParamBag p)
        {
            first=source;
            defectPair=p.Str("Fusion")==DefectMode;
            verify=p.Bool("FrameROI") && p.Str("FrameUse","帧平均＋图像配准")!="仅帧平均";
            baseline=mean;
            fullWindow=Buffers(ctx).Window;
            var mode = p.Str("AlignmentMode","原始全图配准");
            automatic = mode == "自动";
            if (mode == "金字塔快速配准" || mode == "自动" && first.Total() >= 1000000)
            {
                factor=mode == "自动" ? 4 : p.Int("AlignScale",4);
                if(factor is not (2 or 4 or 8)) throw new ArgumentException("配准缩小倍数须为 2、4 或 8");
                coarse=new Size(first.Width/factor/2*2,first.Height/factor/2*2);
            }
        }

        public Point2d Estimate(OpContext ctx,Mat frame,double mean,double limit,double confidence,
            StageTimes times,out double response,out bool ambiguous)
        {
            ambiguous=false;
            // Small burst motion can be measured on native pixels without a full-frame FFT.
            // Require a distinct, high-confidence peak. Otherwise retain the phase-correlation fallback.
            if (automatic && limit <= 6 && first.Width >= 128 && first.Height >= 128 &&
                Refine(ctx,first,frame,0,0,2*(int)Math.Ceiling(limit),out var local,
                    out response,Math.Max(0.9,confidence),true))
                return local;
            // Low-frequency metal surfaces can have a broad intensity peak even when
            // signed edges yield an unambiguous translation. Avoid a 20 MP FFT in that case.
            if (defectPair && automatic && limit<=6 && first.Width>=128 && first.Height>=128 &&
                Refine(ctx,first,frame,0,0,2*(int)Math.Ceiling(limit),out var edgeShift,
                    out response,Math.Max(0.85,confidence),true,edges:true,edgeSamples:96))
                return edgeShift;
            if(factor!=0)
            {
                if(coarse.Width>=64 && coarse.Height>=64)
                {
                    if(prepared.Empty())
                    {
                        Cv2.CreateHanningWindow(taper,coarse,MatType.CV_32F);
                        Cv2.Resize(first,small,coarse,0,0,InterpolationFlags.Area);
                        small.ConvertTo(prepared,MatType.CV_32F,1,-baseline);
                    }
                    prepared.CopyTo(reference);
                    Cv2.Resize(frame,reduced,coarse,0,0,InterpolationFlags.Area);
                    reduced.ConvertTo(moving,MatType.CV_32F,1,-mean);
                    var coarseOffset=Cv2.PhaseCorrelate(reference,moving,taper,out response);
                    double x=coarseOffset.X*first.Width/coarse.Width;
                    double y=coarseOffset.Y*first.Height/coarse.Height;
                    if(double.IsFinite(response) && response>=Math.Max(0.12,confidence) &&
                        Math.Abs(x)<=limit+factor && Math.Abs(y)<=limit+factor &&
                        Refine(ctx,first,frame,(int)Math.Round(x),(int)Math.Round(y),factor,out var refined,out _,jitter:automatic)
                        && Math.Sqrt(refined.X*refined.X+refined.Y*refined.Y)<=limit)
                        return refined;
                }
                times.Fallbacks++;
            }
            ctx.CancellationToken.ThrowIfCancellationRequested();
            if(fullWindow.Empty() || fullWindow.Size()!=first.Size())
                Cv2.CreateHanningWindow(fullWindow,first.Size(),MatType.CV_32F);
            first.ConvertTo(reference,MatType.CV_32F,1,-baseline);
            frame.ConvertTo(moving,MatType.CV_32F,1,-mean);
            var offset=Cv2.PhaseCorrelate(reference,moving,fullWindow,out response);
            // The DFT peak center of an odd-sized transform is half a pixel off.
            double dx=offset.X-(Cv2.GetOptimalDFTSize(first.Width)%2)*0.5;
            double dy=offset.Y-(Cv2.GetOptimalDFTSize(first.Height)%2)*0.5;
            if (verify && double.IsFinite(response) && response>=confidence &&
                Math.Abs(dx)<=limit+1 && Math.Abs(dy)<=limit+1 &&
                first.Width>=24 && first.Height>=24)
            {
                // Verify the phase peak on original pixels with zero-mean normalized
                // correlation. Reject ambiguous peaks, including repetitive patterns.
                if (Refine(ctx,first,frame,(int)Math.Round(dx),(int)Math.Round(dy),2,out var precise,out _,0.45,automatic))
                    return precise;
                // A large smooth part gives almost identical intensity scores at adjacent offsets.
                // Check the signed edge directions independently and require phase agreement.
                if (automatic && Refine(ctx,first,frame,(int)Math.Round(dx),(int)Math.Round(dy),2,
                        out var edge,out _,0.65,true,edges:true) &&
                    Math.Abs(edge.X-dx)<=0.5 && Math.Abs(edge.Y-dy)<=0.5)
                    // Sparse edge samples verify the peak but can bias the subpixel fit.
                    return new Point2d(dx,dy);
                ambiguous=true;
            }
            return new Point2d(dx,dy);
        }

        private static unsafe bool Refine(OpContext ctx,Mat a,Mat b,int cx,int cy,int factor,out Point2d result,
            out double response,double minScore=0.6,bool jitter=false,bool edges=false,int edgeSamples=256)
        {
            result=default;
            response=0;
            int radius=factor/2+1, side=2*radius+1;
            int pad=Math.Max(Math.Abs(cx),Math.Abs(cy))+radius+(edges ? 2 : 1);
            int w=a.Width-pad,h=a.Height-pad;
            if(w<=pad || h<=pad)return false;
            int samples=edges ? edgeSamples : 80;
            int dx=Math.Max(1,(w-pad)/samples),dy=Math.Max(1,(h-pad)/samples);
            bool wide=a.Type()==MatType.CV_16UC1;
            long strideA=2*a.Step(), strideB=2*b.Step();
            static int Read(byte* row,int x,bool wide) => wide ? ((ushort*)row)[x] : row[x];
            Span<double> scores=stackalloc double[side*side];
            double best=-2;
            int peak=0;
            for(int j=0;j<side;j++)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                for(int i=0;i<side;i++)
                {
                    double sa=0,sb=0,aa=0,bb=0,ab=0;
                    int count=0;
                    // Stagger sampling so periodic textures do not always hit the same edge.
                    int rowIndex = 0;
                    for(int y=pad;y<h;y+=dy,rowIndex++)
                    {
                        int sampleY = jitter ? Math.Min(h-1,y+(rowIndex*37)%dy) : y;
                        int startX = jitter ? pad+(rowIndex*31)%dx : pad;
                        byte* u=(byte*)a.Ptr(sampleY),v=(byte*)b.Ptr(sampleY+cy+j-radius);
                        for(int x=startX;x<w;x+=dx)
                        {
                            int xx=x+cx+i-radius;
                            if (edges)
                            {
                                double ax=Read(u,x+2,wide)-Read(u,x-2,wide);
                                double ay=Read(u+strideA,x,wide)-Read(u-strideA,x,wide);
                                double bx=Read(v,xx+2,wide)-Read(v,xx-2,wide);
                                double by=Read(v+strideB,xx,wide)-Read(v-strideB,xx,wide);
                                aa+=ax*ax+ay*ay;
                                bb+=bx*bx+by*by;
                                ab+=ax*bx+ay*by;
                                count++;
                                continue;
                            }
                            double l=wide ? ((ushort*)u)[x] : u[x];
                            double r=wide ? ((ushort*)v)[xx] : v[xx];
                            sa+=l;sb+=r;aa+=l*l;bb+=r*r;ab+=l*r;count++;
                        }
                    }
                    double denom=Math.Sqrt(Math.Max(0,aa-sa*sa/count)*Math.Max(0,bb-sb*sb/count));
                    double score=denom>0 ? (ab-sa*sb/count)/denom : -1;
                    scores[j*side+i]=score;
                    if(score>best){best=score;peak=j*side+i;}
                }
            }
            int px=peak%side,py=peak/side;
            if(best<minScore || px==0 || px==side-1 || py==0 || py==side-1)return false;
            for(int i=0;i<scores.Length;i++)
                if((Math.Abs(i%side-px)>1 || Math.Abs(i/side-py)>1) && scores[i]>best-0.025)return false;
            static double Sub(double l,double m,double r) => (r-l)/(2*(2*m-r-l));
            double sx=Sub(scores[peak-1],best,scores[peak+1]);
            double sy=Sub(scores[peak-side],best,scores[peak+side]);
            if(!double.IsFinite(sx) || !double.IsFinite(sy))return false;
            result=new Point2d(cx+px-radius+sx,cy+py-radius+sy);
            response=best;
            return true;
        }
        public void Dispose()
        {
            reference.Dispose();moving.Dispose();prepared.Dispose();small.Dispose();reduced.Dispose();taper.Dispose();
        }
    }

    private static unsafe void ApplyGain(Mat pixels,Mat map)
    {
        int width=pixels.Width,height=pixels.Height;
        for(int y=0;y<height;y++)
        {
            byte* row=(byte*)pixels.Ptr(y);
            float* gain=(float*)map.Ptr(y);
            int x=0;
            for(;x<=width-8;x+=8)
            {
                var values=Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(row+x));
                var scaled=Avx.ConvertToVector256Int32(values*Vector256.Load(gain+x));
                var words=Sse41.PackUnsignedSaturate(scaled.GetLower(),scaled.GetUpper());
                Sse2.PackUnsignedSaturate(words.AsInt16(),Vector128<short>.Zero).GetLower().Store(row+x);
            }
            for(;x<width;x++) row[x]=(byte)Math.Clamp((int)MathF.Round(row[x]*gain[x]),0,255);
        }
    }


    // Three unsigned byte responses fit in 10 bits. Keep the original OpenCV
    // signed blending/rounding, including non-integer gain and either polarity.
    private static unsafe void CombineResponses(Mat[] response, Mat sum, int width, int height, byte noise)
    {
        sum.Create(new Size(width,height),MatType.CV_32F);
        var threshold=Vector128.Create(noise);
        for(int y=0;y<height;y++)
        {
            var a=(byte*)response[0].Ptr(y);
            var b=(byte*)response[1].Ptr(y);
            var c=(byte*)response[2].Ptr(y);
            var output=(float*)sum.Ptr(y);
            int x=0;
            for(;x<=width-16;x+=16)
            {
                var u=Avx2.ConvertToVector256Int16(Sse2.SubtractSaturate(Vector128.Load(a+x),threshold));
                var v=Avx2.ConvertToVector256Int16(Sse2.SubtractSaturate(Vector128.Load(b+x),threshold));
                var w=Avx2.ConvertToVector256Int16(Sse2.SubtractSaturate(Vector128.Load(c+x),threshold));
                var total=u+v+w;
                Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(total.GetLower())).Store(output+x);
                Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(total.GetUpper())).Store(output+x+8);
            }
            for(;x<width;x++) output[x]=Math.Max(0,a[x]-noise)+Math.Max(0,b[x]-noise)+Math.Max(0,c[x]-noise);
        }
    }

    // Each erosion/dilation can read through its submatrix into the isolated
    // snapshot. Only the intermediate half-kernel halo is needed for pass two.
    private static void FastResponse(Mat region,Rect block,int radius,Mat kernel,bool bright,Mat temp,Mat result)
    {
        int left=Math.Max(0,block.X-radius),top=Math.Max(0,block.Y-radius);
        var padded=new Rect(left,top,Math.Min(region.Width,block.Right+radius)-left,
            Math.Min(region.Height,block.Bottom+radius)-top);
        using var input=new Mat(region,padded);
        using var pixels=new Mat(region,block);
        if(bright) Cv2.Erode(input,temp,kernel);
        else Cv2.Dilate(input,temp,kernel);
        using var core=new Mat(temp,new Rect(block.X-left,block.Y-top,block.Width,block.Height));
        if(bright)
        {
            Cv2.Dilate(core,result,kernel);
            Cv2.Subtract(pixels,result,result);
        }
        else
        {
            Cv2.Erode(core,result,kernel);
            Cv2.Subtract(result,pixels,result);
        }
    }



    private sealed class Tile : IDisposable
    {
        public readonly Mat[] Bands=[new(),new(),new()];
        public readonly Mat Response=new(),Sum=new(),Signed=new();
        public void Dispose(){foreach(var mat in Bands)mat.Dispose();Response.Dispose();Sum.Dispose();Signed.Dispose();}
    }
}



using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

internal static partial class TemplateSearch
{
    // Verify on the unenhanced search frame, even when a retry supplied the pose.
    internal sealed class Presence
    {
        readonly Sample[] samples;
        readonly Pixel[] pixels;
        readonly int width, height, mw, mh;
        readonly string polarity;
        readonly bool keys;
        internal readonly int Minimum, Frames;
        internal readonly bool Light, Motion;
        internal readonly string Quality;
        internal readonly bool Unusable;
        internal readonly record struct Evidence(double Coverage, double Regions, double Confidence, double Error);
        internal readonly Dictionary<Hit,Evidence> Accepted = new();
        internal Evidence Rejected;
        internal bool Retried;

        internal Presence(Mat image, Mat model, Mat valid, Mat region, Point[][] paths, ParamBag p)
        {
            Minimum = p.Int("Presence Coverage",60);
            Frames = p.Int("Presence Frames",1);
            if (Minimum is <30 or >100 || Frames is <1 or >10)
                throw new ArgumentException("特征覆盖率应为 30～100%，连续确认帧数应为 1～10");
            keys = p.Bool("Presence Keys",true);
            Light = p.Bool("Presence Light",true);
            Motion = p.Bool("Presence Motion",true);
            polarity = p.Str("Polarity");
            width=image.Width; height=image.Height; mw=model.Width; mh=model.Height;
            using var clipped = new Mat();
            Cv2.InRange(image,Scalar.All(250),Scalar.All(255),clipped);
            if(region!=null) Cv2.BitwiseAnd(clipped,region,clipped);
            double saturated = Cv2.CountNonZero(clipped)/(double)(region==null ? image.Total() : Cv2.CountNonZero(region));
            Cv2.MeanStdDev(image,out var avg,out var deviation,region);
            using var lap = new Mat();
            Cv2.Laplacian(image,lap,MatType.CV_32F);
            Cv2.MeanStdDev(lap,out _,out var sharp,region);
            Unusable = saturated>.98 || avg.Val0<3 || deviation.Val0<2;
            Quality = saturated>.98 ? "严重过曝" : avg.Val0<3 ? "严重欠曝" : deviation.Val0<2 ? "画面缺少对比度" :
                saturated>.18 ? "存在高光饱和" : avg.Val0<25 ? "画面偏暗" : sharp.Val0<4 ? "可能模糊" : "正常";
            pixels=Pixels(image,true,p.Int("Search Contrast"));
            samples=Features(model,paths,true,valid);
        }

        internal string Confirm(OpContext ctx, ParamBag p, List<Hit> hits, string modelPath)
        {
            bool present = hits.Count > 0;
            bool uncertain = Unusable || !present && Quality != "正常";
            int frames = uncertain ? 0 : 1;
            if (Frames > 1)
            {
                var sequence = ctx.GetOrCreateScopedResource("presence/" + ctx.OperationUuid, () => new Confirmation());
                var signature = $"{modelPath}/{width}/{height}/{Frames}/{Minimum}/{string.Join("|",p.LiteralValues)}";
                frames = sequence.Update(signature, ctx.FrameStartedAt, present, uncertain, Frames);
            }
            string state = uncertain ? "无法判定" : frames < Frames ? "等待确认" : present ? "存在" : "不存在";
            if (state is "无法判定" or "等待确认") hits.Clear();
            ctx.Vars.Set("PresenceState", state);
            ctx.Vars.Set("ConfirmedFrames", frames);
            ctx.Vars.Set("ImageQuality", Quality);
            ctx.Vars.Set("EnhancedRetry", Retried);
            return state;
        }

        internal void Enhance(Mat image, Mat output)
        {
            Retried=true;
            if(Light)
            {
                using var clahe=Cv2.CreateCLAHE(2,new Size(8,8));
                clahe.Apply(image,output);
            }
            else image.CopyTo(output);
            if(Motion)
            {
                using var soft=new Mat();
                Cv2.GaussianBlur(output,soft,new Size(0,0),2);
                Cv2.AddWeighted(output,1.8,soft,-.8,0,output);
            }
        }

        internal bool Verify(Hit hit)
        {
            if(Accepted.ContainsKey(hit)) return true;
            var (s,c)=Math.SinCos(hit.Angle*Math.PI/180);
            Span<int> total=stackalloc int[20], pos=stackalloc int[20], neg=stackalloc int[20];
            total.Clear();pos.Clear();neg.Clear();
            int positive=0,negative=0;
            double directError=0, inverseError=0;
            int measured=0;
            foreach(var f in samples)
            {
                int cell=((int)f.X+mw/2)*4/mw+4*(((int)f.Y+mh/2)*4/mh);
                total[cell]++;
                int direction = Math.Abs(f.U)>Math.Abs(f.V) ? (f.U>0?16:17) : (f.V>0?18:19);
                total[direction]++;
                double dx=f.X-(mw%2)*.5,dy=f.Y-(mh%2)*.5;
                int x=(int)Math.Round(hit.X+dx*c*hit.Scale-dy*s*hit.ScaleY);
                int y=(int)Math.Round(hit.Y+dx*s*hit.Scale+dy*c*hit.ScaleY);
                if((uint)x>=width || (uint)y>=height) continue;
                var v=pixels[y*width+x];
                double dot=(c*f.U-s*f.V)*v.U+(s*f.U+c*f.V)*v.V;
                if(polarity=="Ignore Local Polarity") dot=Math.Abs(dot);
                // Distance to coherent edge support along the rotated template normal.
                // Cap misses at three pixels, including absent or opposite edges.
                int direct = dot >= .75 ? 0 : 3, inverse = dot <= -.75 ? 0 : 3;
                bool global = polarity == "Ignore Global Polarity";
                for (int d=1; d<=2 && (direct==3 || global && inverse==3); d++)
                {
                    int du=(int)Math.Round(d*(c*f.U-s*f.V)), dv=(int)Math.Round(d*(s*f.U+c*f.V));
                    for (int sign=-1;sign<=1;sign+=2)
                    {
                        int u=x+sign*du, w=y+sign*dv;
                        if ((uint)u>=width || (uint)w>=height) continue;
                        var neighbor=pixels[w*width+u];
                        double similarity=(c*f.U-s*f.V)*neighbor.U+(s*f.U+c*f.V)*neighbor.V;
                        if (polarity=="Ignore Local Polarity") similarity=Math.Abs(similarity);
                        if (similarity>=.75) direct=Math.Min(direct,d);
                        if (similarity<=-.75) inverse=Math.Min(inverse,d);
                    }
                }
                directError+=direct;
                inverseError+=inverse;
                measured++;
                if(dot>=.75){pos[cell]++;pos[direction]++;positive++;}
                if(dot<=-.75){neg[cell]++;neg[direction]++;negative++;}
            }
            bool flip=polarity=="Ignore Global Polarity" && negative>positive;
            double coverage=(flip?negative:positive)/(double)Math.Max(1,samples.Length);
            // Give spatially separate feature groups equal votes, independent of edge density.
            int active=0,supported=0;
            for(int i=0;i<16;i++)
            {
                if(total[i]<Math.Max(1,samples.Length/100)) continue;
                active++;
                if((flip?neg[i]:pos[i])>=.45*total[i]) supported++;
            }
            double regions=supported/(double)Math.Max(1,active);
            double error=measured==0 ? 3 : (flip?inverseError:directError)/measured;
            var evidence=new Evidence(coverage,regions,.5*hit.Score+.25*coverage+.15*regions+.1*(1-error/3),error);
            // Missing a whole edge orientation often indicates a similar but different part.
            bool missingDirection=false;
            for(int i=16;i<20;i++)
                if(total[i]>=samples.Length*.1 && (flip?neg[i]:pos[i])<.3*total[i]) missingDirection=true;
            if(coverage*100<Minimum || keys && (regions<.6 || missingDirection))
            {
                if(evidence.Confidence>Rejected.Confidence) Rejected=evidence;
                return false;
            }
            Accepted[hit]=evidence;
            return true;
        }
    }

    internal sealed class Confirmation : IDisposable
    {
        string signature;
        DateTimeOffset last;
        bool value;
        int count;
        internal int Update(string settings, DateTimeOffset frame, bool present, bool uncertain, int needed)
        {
            lock(this)
            {
                if(uncertain || settings!=signature || value!=present || frame<last || frame-last>TimeSpan.FromSeconds(10))
                    count=0;
                if(!uncertain && (frame!=last || count==0)) count=Math.Min(needed,count+1);
                last=frame;signature=settings;value=present;
                return count;
            }
        }
        public void Dispose() { }
    }
}

using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Services;
using OpenCvSharp;
using System.Diagnostics;
using System.IO;
using YamlDotNet.RepresentationModel;

internal static class PairTest
{
    public static void Run(string folder,string source)
    {
        Directory.CreateDirectory(folder);
        var ctx=new ExecutionEngine().Context;
        using var pool=ctx.Images;
        using var runtime=ctx.DeviceRuntime;
        var op=new ImageFrameMeanOp();
        const string enhanced="增强图像", response="缺陷响应图", raw="融合原图";
        Mat Apply(string output,bool align=false,bool roi=false)
        {
            var values=new YamlMappingNode {{"Fusion",output=="mean" ? "普通平均" : ImageFrameMeanOp.DefectMode},
                {"PairOutput",output},{"Align",align.ToString()},{"AlignmentMode","自动"},{"SubPixel","true"}};
            if (output=="guard")
            {
                values.Children[new YamlScalarNode("PairOutput")]=new YamlScalarNode(enhanced);
                values.Add("PairNoise","5.5");
            }
            if (output=="part")
            {
                values.Children[new YamlScalarNode("PairOutput")]=new YamlScalarNode(enhanced);
                values.Add("FrameROI","true"); values.Add("FrameX","704"); values.Add("FrameY","544");
                values.Add("FrameWidth","4192"); values.Add("FrameHeight","1856");
            }
            if (roi) { values.Add("FrameROI","true"); values.Add("FrameWidth","48"); values.Add("FrameHeight","48"); }
            op.Run(ctx,ParamBag.FromYaml(values));
            return pool.Get(2);
        }
        void Require(bool ok,string name)
        {
            if (!ok) throw new InvalidOperationException(name);
        }
        void Save(Mat image,string name) => Require(Cv2.ImWrite(Path.Combine(folder,name+".png"),image),name);
        foreach (int scale in new[]{1,257})
        {
            var type=scale==1 ? MatType.CV_8UC1 : MatType.CV_16UC1;
            var a=new Mat(80,600,type,Scalar.All(120*scale));
            var b=a.Clone();
            ctx.SetImage(0,a); ctx.SetImage(1,b);
            Cv2.Circle(a,new Point(20,20),3,Scalar.All(105*scale),-1);
            Cv2.Circle(b,new Point(20,20),3,Scalar.All(105*scale),-1);
            Cv2.Line(a,new Point(200,40),new Point(550,40),Scalar.All(150*scale),2);
            Cv2.Line(b,new Point(200,40),new Point(550,40),Scalar.All(150*scale),2);
            Cv2.Circle(a,new Point(80,20),2,Scalar.All(90*scale),-1);
            double Sample(Mat m,int x,int y) => scale==1 ? m.At<byte>(y,x) : m.At<ushort>(y,x)/257d;
            var e=Apply(enhanced);
            Require(Sample(e,20,20)<100 && Sample(e,512,40)>160 && Sample(e,511,40)==Sample(e,512,40),"polarity/seam");
            Require(Sample(Apply(raw),20,20)>104,"raw");
            var r=Apply(response);
            Require(Sample(r,80,20)==0 && Sample(r,20,20)>40,"single frame impulse");
            Require(Sample(Apply(response,false,true),512,40)==0 && Sample(Apply(enhanced,false,true),512,40)==150,"roi");
        }
        var rng=new Random(124);
        for(int i=0;i<2;i++)
        {
            var m=new Mat(256,640,MatType.CV_8UC1);
            for(int y=0;y<256;y++) for(int x=0;x<640;x++)
            {
                int signal=x>70 && x<570 && Math.Abs(y-80)<=1 ? -10 :
                    (x-320)*(x-320)+(y-180)*(y-180)<=25 ? 12 : 0;
                double noise=Math.Sqrt(-2*Math.Log(1-rng.NextDouble()))*Math.Cos(2*Math.PI*rng.NextDouble());
                m.Set(y,x,(byte)Math.Round(128+signal+noise*3));
            }
            ctx.SetImage(i,m);
        }
        foreach(string mode in new[]{"input","mean",enhanced,response})
        {
            var m=mode=="input" ? pool.Get(0) : Apply(mode);
            Save(m,"sim-"+mode);
            using var bg=new Mat(m,new Rect(80,15,480,40));
            using var line=new Mat(m,new Rect(80,79,480,3));
            using var spot=new Mat(m,new Rect(318,178,5,5));
            Cv2.MeanStdDev(bg,out var mean,out var std);
            double Cnr(Mat region)=>Math.Abs(Cv2.Mean(region).Val0-mean.Val0)/std.Val0;
            if(mode==response) continue;
            Console.WriteLine($"{mode} noise={std.Val0:F3} line={Cnr(line):F2} spot={Cnr(spot):F2}");
            if(mode==enhanced) Require(Cnr(line)>5 && Cnr(spot)>6,"CNR");
        }
        using var pattern=new Mat(640,960,MatType.CV_8UC1,Scalar.All(130));
        for(int j=0;j<120;j++) Cv2.Circle(pattern,new Point(rng.Next(960),rng.Next(640)),rng.Next(3,16),Scalar.All(rng.Next(50,220)),-1);
        Cv2.GaussianBlur(pattern,pattern,new Size(5,5),1);
        foreach(var (dx,dy) in new[]{(0.5,-0.25),(-1.25,1.75),(2d,1d)})
        {
            using var affine=Mat.Eye(2,3,MatType.CV_64F).ToMat();
            affine.Set(0,2,dx); affine.Set(1,2,dy);
            var moved=new Mat();
            Cv2.WarpAffine(pattern,moved,affine,pattern.Size(),borderMode:BorderTypes.Reflect);
            ctx.SetImage(0,pattern.Clone()); ctx.SetImage(1,moved);
            Apply(enhanced,true);
            double ex=(double)ctx.Vars.Get("OffsetX")-dx, ey=(double)ctx.Vars.Get("OffsetY")-dy;
            Console.WriteLine($"translation ({dx},{dy}) error ({ex},{ey})");
            Require(Math.Abs(ex)<=0.125 && Math.Abs(ey)<=0.125,"subpixel alignment");
        }
        Console.WriteLine("Synthetic checks passed");
        if(source=="-") return;
        foreach(var file in Directory.GetFiles(folder,"*.aivs"))
        {
            var program=ProjectFile.Parse(File.ReadAllText(file)).First();
            ExecutionEngine.CheckFlow(program,[program],[]);
            Console.WriteLine($"Preflight passed: {Path.GetFileName(file)}");
        }
        var files=Directory.GetFiles(source,"*.bmp").Order().ToArray();
        Require(files.Length>0 && files.Length%2==0,"expected pairs");
        using var report=new StreamWriter(Path.Combine(folder,"times.csv"));
        report.WriteLine("pair,mode,round,ms,dx,dy");
        for(int i=0;i<files.Length;i+=2)
        {
            int pair=i/2+1;
            for(int j=0;j<2;j++) ctx.SetImage(j,Cv2.ImRead(files[i+j],ImreadModes.Grayscale));
            foreach(var mode in new[]{"mean",enhanced,"aligned","part","guard",response})
            {
                bool align=mode is "aligned" or "part" or "guard" or response;
                var times=new List<double>();
                int rounds=mode==response ? 1 : mode is "part" or "aligned" or "guard" ? 25 : 10;
                for(int j=-2;j<rounds;j++)
                {
                    var sw=Stopwatch.StartNew();
                    var image=Apply(mode=="aligned" ? enhanced : mode,align);
                    sw.Stop();
                    if(j<0) continue;
                    times.Add(sw.Elapsed.TotalMilliseconds);
                    report.WriteLine(FormattableString.Invariant($"{pair},{mode},{j},{times.Last():F2},{ctx.Vars.Get("OffsetX")},{ctx.Vars.Get("OffsetY")}"));
                    if(j==0) Save(image,$"{pair}-{mode}");
                }
                Console.WriteLine($"{pair} {mode} avg={times.Average():F1} max={times.Max():F1} dx={ctx.Vars.Get("OffsetX")} dy={ctx.Vars.Get("OffsetY")}");
            }
        }
    }
}

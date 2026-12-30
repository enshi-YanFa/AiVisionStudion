using System.Diagnostics;
using System.Globalization;
using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

// Offline only. The injected capture callback copies precomputed images, never opens a device.
internal static class FrameBenchmark
{
    internal static void Run(string report)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        using var file = new StreamWriter(Path.GetFullPath(report));
        file.WriteLine("scenario,round,ok,total_ms,capture_ms,engine_ms,align_ms,fusion_ms,fallbacks,error");
        Console.WriteLine($"CPU threads={Environment.ProcessorCount}, OpenCV threads={Cv2.GetNumThreads()}");
        using var source = new Mat(1080,1920,MatType.CV_8UC1);
        var rng = new Random(42);
        var pixels = new byte[1920*1080];
        for(int j=0;j<pixels.Length;j++) pixels[j]=(byte)rng.Next(10,230);
        System.Runtime.InteropServices.Marshal.Copy(pixels,0,source.Data,pixels.Length);
        using var brighter = new Mat();
        Cv2.Add(source,Scalar.All(4),brighter);
        using var transform = Mat.Eye(2,3,MatType.CV_64F).ToMat();
        var roi = new Rect(704,284,512,512);
        var device = new DeviceProfile { Name="Offline", Protocol=DeviceProfile.OptProtocol,
            TriggerMode="软触发", TriggerSelector="FrameStart" };
        var burst=ParamBag.FromYaml(new YamlMappingNode { {"BurstCount","2"} });
        foreach (var (label,rounds,usage,align,fast) in new[]{
            ("plain",500,"",false,false), ("full",100,"",true,false),
            ("pyramid",300,"",true,true), ("roi_align",1000,"仅图像配准",true,false),
            ("roi_both",1000,"帧平均＋图像配准",true,false),
            ("roi_fast_align",1000,"仅图像配准",true,true),
            ("roi_fast",10000,"帧平均＋图像配准",true,true) })
        {
            var vm=new MainViewModel();
            vm.NewProject();
            vm.AddTool(new ToolNode{ Label=ImageFrameMeanOp.DriverName });
            void Set(string key,string value) => vm.Params.Single(p=>p.Name==key).Value=value;
            Set("Fusion","普通平均");
            Set("Align",align ? "true" : "false");
            Set("Quality","false");
            Set("AlignmentMode",fast ? "金字塔快速配准" : "原始全图配准");
            if (usage!="") { vm.SetFrameRegion(roi); Set("FrameUse",usage); }
            var program=ProjectFile.Parse(ProjectFile.Serialize(vm.Programs)).First();
            vm.Dispose();
            ExecutionEngine.CheckFlow(program,[program],[]);
            var engine=new ExecutionEngine();
            var ctx=engine.Context;
            using var runtime=ctx.DeviceRuntime;
            using var pool=ctx.Images;
            var samples=new List<double>();
            var pairs=new List<(Mat input, Mat expected,int dx,int dy)>();
            try
            {
                foreach(var (x,y) in new[]{(2,1),(-1,2),(-2,-1),(1,-2),(0,0)})
                {
                    int dx=align?x:0, dy=align?y:0;
                    transform.Set(0,2,(double)dx);
                    transform.Set(1,2,(double)dy);
                    var input=new Mat();
                    Cv2.WarpAffine(brighter,input,transform,source.Size());
                    var expected=source.Clone();
                    var overlap=new Rect(Math.Max(0,-dx),Math.Max(0,-dy),1920-Math.Abs(dx),1080-Math.Abs(dy));
                    using var inside=new Mat(expected,usage=="帧平均＋图像配准"?roi:overlap);
                    Cv2.Add(inside,Scalar.All(2),inside);
                    pairs.Add((input,expected,dx,dy));
                }
                int failed=0;
                var op=program.Operations.Single();
                for(int i=-10;i<rounds;i++)
                {
                    var pair=pairs[(i+10)%pairs.Count];
                    int calls=0;
                    ctx.OperationUuid="offline";
                    var start=Stopwatch.GetTimestamp();
                    var capture=NativeCaptureOp.RunBurst(ctx,device,0,burst,start,_=>Task.FromResult(
                        new DeviceFrame { Image=(calls++==0?source:pair.input).Clone(), FrameNumber=(ulong)calls }));
                    var split=Stopwatch.GetTimestamp();
                    if (capture) engine.Run(program.Operations,(_,_)=>{});
                    var stop=Stopwatch.GetTimestamp();
                    if (!capture || calls!=2 || op.State!=OpState.Ok || !pool.Has(2))
                        throw new InvalidOperationException($"{label} round {i}: capture={capture}, calls={calls}, {op.ErrorMessage}");
                    var result=ctx.OpOutputs[op.Uuid];
                    double Get(string key)=>Convert.ToDouble(result.Get(key));
                    double error=Cv2.Norm(pool.Get(2),pair.expected,NormTypes.INF);
                    bool ok=error==0 && Get("ValidCount")==2 && Get("OffsetX")==pair.dx && Get("OffsetY")==pair.dy;
                    if (i<0) continue;
                    if (!ok) failed++;
                    var total=Stopwatch.GetElapsedTime(start,stop).TotalMilliseconds;
                    samples.Add(total);
                    file.WriteLine($"{label},{i+1},{(ok?1:0)},{total:F5},{Stopwatch.GetElapsedTime(start,split).TotalMilliseconds:F5},{Stopwatch.GetElapsedTime(split,stop).TotalMilliseconds:F5},{Get("AlignMs"):F5},{Get("FusionMs"):F5},{Get("AlignFallbacks")},{error}");
                    if (i%50==0) file.Flush();
                    if (label=="roi_fast" && (i+1)%1000==0)
                    {
                        using var proc=Process.GetCurrentProcess();
                        Console.WriteLine($"round {i+1}, private MiB={proc.PrivateMemorySize64/1048576d:F1}, handles={proc.HandleCount}");
                    }
                }
                file.Flush();
                samples.Sort();
                Console.WriteLine($"{label} n={rounds} mismatches={failed} avg={samples.Average():F3} p95={samples[(int)Math.Ceiling(rounds*.95)-1]:F3} max={samples[^1]:F3} ms");
            }
            finally
            {
                foreach(var pair in pairs) {pair.input.Dispose();pair.expected.Dispose();}
                ctx.DisposeResources();
            }
        }
    }
}

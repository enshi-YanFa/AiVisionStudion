using System.Diagnostics;
using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

// Exercises the real Parallel Call scheduler and archive writer without touching hardware or a model.
internal static class DualFrameBenchmark
{
    private sealed class Stage(string name,Action<OpContext,int> action) : IOperator
    {
        public string Driver=>name;
        public bool Run(OpContext ctx,ParamBag p) {action(ctx,p.Int("Index"));return true;}
    }
    internal static void Run(string folder)
    {
        var target=Directory.CreateTempSubdirectory("DualFrame-");
        Directory.CreateDirectory(folder);
        using var csv=new StreamWriter(Path.Combine(folder,"dual-frame-times.csv"));
        csv.WriteLine("mode,round,total_ms,capture1_ms,mean1_ms,save1_ms,capture2_ms,mean2_ms,save2_ms,peak");
        using var source=new Mat(1080,1920,MatType.CV_8UC1);
        using var moved=new Mat();
        Cv2.Randu(source,10,230);
        using var transform=Mat.Eye(2,3,MatType.CV_64F).ToMat();
        transform.Set(0,2,2d);
        Cv2.WarpAffine(source,moved,transform,source.Size());
        var device=new DeviceProfile { Name="Offline", Protocol=DeviceProfile.OptProtocol,TriggerMode="软触发",TriggerSelector="FrameStart" };
        string mode="none";
        bool queue=false;
        var dispatch=new double[4];
        string FileFor(int i)=>Path.Combine(target.FullName,i+(mode=="png"?".png":".jpg"));
        OperatorRegistry.Register(new Stage("OfflineBurst",(ctx,i)=>{
            int n=0;
            var burst=ParamBag.FromYaml(new YamlMappingNode{{"BurstCount","2"}});
            if (!NativeCaptureOp.CanRunOnBranch(device,1) || NativeCaptureOp.CanRunOnBranch(device,2))
                throw new Exception("Unexpected camera dispatch policy");
            Task<DeviceFrame> Acquire(CancellationToken token)
            {
                var submitted=Stopwatch.GetTimestamp();
                DeviceFrame CopyFrame()
                {
                    dispatch[2*i+n]=Stopwatch.GetElapsedTime(submitted).TotalMilliseconds;
                    return new DeviceFrame{Image=(n++==0?source:moved).Clone(),FrameNumber=(ulong)n};
                }
                // Emulate the SDK scheduling choice, with the same buffer copy for both arms.
                return !queue && NativeCaptureOp.CanRunOnBranch(device,1)
                    ? Task.FromResult(CopyFrame()) : Task.Run(CopyFrame,token);
            }
            if(!NativeCaptureOp.RunBurst(ctx,device,3*i,burst,Stopwatch.GetTimestamp(),Acquire))
                throw new Exception("offline burst failed");
        }));
        OperatorRegistry.Register(new Stage("OfflineArchive",(ctx,i)=>{
            if(mode=="none")return;
            ResultImageWriter2D.Write(ctx.Images.Get(3*i+2),[],FileFor(i),75,ctx.CancellationToken,
                mode=="caption"?new ProductionImageCaption(false,"离线测试"):null);
        }));
        var values=new YamlMappingNode{{"Target Count","2"}};
        var programs=new List<ProgramModel>();
        for(int i=0;i<2;i++)
        {
            var branch=new ProgramModel{Name="Branch"+i};
            var slots=new YamlMappingNode();
            for(int k=0;k<3;k++) slots.Add("IM"+(3*i+k),"true");
            values.Add("Target"+(i+1),new YamlMappingNode{{"Program",branch.Name},{"IM Write Permission",slots}});
            void Add(string driver,YamlMappingNode settings)=>branch.Operations.Add(new Operation{
                Name=driver+i,Driver=driver,ParametersRaw=new YamlMappingNode{{"value",settings}}});
            Add("OfflineBurst",new YamlMappingNode{{"Index",i.ToString()}});
            Add(ImageFrameMeanOp.DriverName,new YamlMappingNode{
                {"IM In",(3*i).ToString()},{"IM In2",(3*i+1).ToString()},{"IM Out",(3*i+2).ToString()},
                {"FrameROI","true"},{"FrameUse","仅图像配准"},{"FrameX","704"},{"FrameY","284"},
                {"FrameWidth","512"},{"FrameHeight","512"},{"Align","true"},{"AlignmentMode","金字塔快速配准"}});
            Add("OfflineArchive",new YamlMappingNode{{"Index",i.ToString()}});
            programs.Add(branch);
        }
        var call=new Operation{Driver="Parallel Call",Name="Dual",ParametersRaw=new YamlMappingNode{{"value",values}}};
        var engine=new ExecutionEngine();
        engine.ConfigurePrograms(programs);
        try
        {
            using (var ab=new StreamWriter(Path.Combine(folder,"dispatch-ab.csv")))
            {
                ab.WriteLine("policy,round,slowest_dispatch_ms,total_ms");
                for(int round=-10;round<500;round++)
                for(int arm=0;arm<2;arm++)
                {
                    queue=(round&1)==arm;
                    long begin=Stopwatch.GetTimestamp();
                    engine.Run([call],(_,_)=>{});
                    double elapsed=Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
                    if(call.State!=OpState.Ok || engine.Context.OpOutputs[call.Uuid].GetDouble("Peak Concurrency")!=2)
                        throw new Exception("Dual capture failed: "+call.ErrorMessage);
                    for(int i=0;i<2;i++)
                        if(Cv2.Norm(engine.Context.Images.Get(i*3+2),source,NormTypes.INF)!=0)
                            throw new Exception("Dual dispatch pixel mismatch");
                    if(round>=0) ab.WriteLine(FormattableString.Invariant($"{(queue?"pool":"branch")},{round},{dispatch.Max():F6},{elapsed:F5}"));
                }
            }
            queue=false;
            foreach(var label in new[]{"none","jpg","caption","png"})
            {
                mode=label;
                int rounds=mode=="none"?300:50;
                for(int n=-3;n<rounds;n++)
                {
                    var start=Stopwatch.GetTimestamp();
                    engine.Run([call],(s,err)=>{if(err)Console.Error.WriteLine(s);});
                    double ms=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if(call.State!=OpState.Ok)throw new Exception(call.ErrorMessage);
                    for(int i=0;i<2;i++)
                    {
                        if(Cv2.Norm(engine.Context.Images.Get(i*3+2),source,NormTypes.INF)!=0)
                            throw new Exception("Pixel mismatch");
                        if(mode!="none" && new FileInfo(FileFor(i)).Length==0) throw new Exception("Empty archive");
                    }
                    var peak=engine.Context.OpOutputs[call.Uuid].Get("Peak Concurrency");
                    var times=programs.SelectMany(p=>p.Operations).Select(o=>o.ElapsedMs.ToString("F4",System.Globalization.CultureInfo.InvariantCulture));
                    csv.WriteLine(FormattableString.Invariant($"{mode},{n},{ms:F4},{string.Join(",",times)},{peak}"));
                }
                csv.Flush();
                Console.WriteLine($"{mode} {rounds} passed");
            }
        }
        finally
        {
            engine.Reset();
            foreach(string entry in new[]{"0.jpg","1.jpg","0.png","1.png"}) File.Delete(Path.Combine(target.FullName,entry));
            target.Delete();
        }
    }
}

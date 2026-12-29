using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using AiVisionStudio.Views;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

// Build with -p:TriggerMatrix=true. No device discovery, SDK session or external I/O.
internal static class TriggerMatrix
{
    private const int Runs = 1000;
    [STAThread]
    private static void Main()
    {
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        var app = new Application();
        foreach (var path in new[] { "Themes/Navy.xaml", "Views/ToolEditorResources.xaml" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri("/AiVisionStudio;component/" + path, UriKind.Relative) });
        using (var log = new StreamWriter("matrix.tsv"))
        {
            log.WriteLine("case\tmode\tframes\tselector\ttriggerMode\tsource\tsoftCommands\tsimulatedEdges\toutput\tpasses\tverifiedFrames\telapsedMs");
            int id = 0;
            foreach (string mode in new[] { "连续", "软触发", "硬触发" })
            foreach (int count in new[] { 1, 2 })
            {
                try { Run(++id, mode, count, log); }
                catch (Exception e) { log.WriteLine($"{id}\tFAIL\t{e}"); }
            }
        }
        if (app.Windows.Count > 0) app.Run();
    }

    private static void Run(int id, string mode, int count, TextWriter log)
    {
        var profile = new DeviceProfile { Name = $"离线模拟 {id:00} · 非实机", Protocol = "海康 MVS",
            SerialNumber = "SIMULATED", TriggerMode = mode, TriggerSource = "Line0", TriggerActivation = "RisingEdge",
            TriggerSelector = count == 1 ? "FrameStart" : "FrameBurstStart" };
        var vm = new MainViewModel();
        vm.NewProject();
        vm.ApplyDevices([profile]);
        vm.AddDeviceOperation(profile);
        vm.Params.Single(x => x.Name == "BurstCount").Value = count.ToString();
        if (!vm.ApplyParameters()) throw new Exception(vm.Status);
        var op = vm.SelectedOperation;
        var bag = ParamBag.FromYaml((YamlNode)op.ParametersRaw);
        var camera = DeviceAcquireOp.CaptureProfile(vm.ReadDevices(), bag);
        var nodes = new Dictionary<string,string>
        {
            ["TriggerMode"]="On", ["TriggerSource"]="Line1", ["TriggerActivation"]="FallingEdge",
            ["TriggerSelector"]="FrameBurstStart"
        };
        long setting = 3;
        TriggerNode Read(string key) => nodes.TryGetValue(key, out var current)
            ? new(current, true, key switch {
                "TriggerMode" => ["Off","On"], "TriggerSource" => ["Software","Line0","Line1"],
                "TriggerActivation" => ["RisingEdge","FallingEdge"], _ => ["FrameBurstStart"] }) : null;
        void Write(string key,string value)
        {
            if (!Read(key).Allows(value)) throw new Exception(key);
            nodes[key]=value;
        }
        bool free = mode == "连续", hard = mode == "硬触发";
        int round = 0;
        var ctx = new OpContext { OperationUuid = op.Uuid };
        using var runtime = ctx.DeviceRuntime;
        using var images = ctx.Images;
        int soft = 0, edges = 0, frames = 0, pending = 0;
        bool stream = false;
        void Signal(bool external)
        {
            if (!stream || nodes["TriggerMode"] != "On" || nodes["TriggerSource"] != (external ? "Line0" : "Software"))
                throw new Exception("Invalid signal");
            if (external) edges++; else soft++;
            pending = (int)setting;
        }
        DeviceFrame Next()
        {
            if (hard && frames == 0) Signal(true);
            if (!stream || !free && pending-- <= 0) throw new Exception("No frame available");
            int n = ++frames;
            var image = Pattern(id,n,count,free ? "FREE RUN" : hard ? "LINE 0" : "SOFTWARE");
            image.Set<byte>(0,1,(byte)(round >> 8));
            image.Set<byte>(0,2,(byte)(round & 255));
            return new DeviceFrame { Image = image,
                FrameNumber=(ulong)n, DeviceTimestamp=(ulong)n*100, TriggerIndex=(uint)(soft+edges) };
        }
        Task<DeviceFrame> Acquire(CancellationToken token)
        {
            if (!free && count > 1)
                return Task.FromResult(HikBurst.Capture(count,()=>setting,n=>setting=n,()=>stream=true,
                    hard ? null : ()=>Signal(false),Next,()=>stream=false,token));
            stream=true;
            if (!free && !hard) Signal(false);
            return Task.FromResult(Next());
        }
        int received = 0;
        var timer = Stopwatch.StartNew();
        for (round = 1; round <= Runs; round++)
        {
            soft = edges = frames = pending = 0;
            stream = false;
            setting = 3;
            nodes["TriggerMode"] = "On";
            nodes["TriggerSource"] = "Line1";
            nodes["TriggerActivation"] = "FallingEdge";
            bool connected = CameraTriggerManager.Apply(camera, Read, Write, number: key =>
                key == "AcquisitionBurstFrameCount" ? new ScanValue(setting,true,n=>setting=checked((long)n)) : null,
                inspectOnlyOnMismatch:true);
            if (!connected || nodes["TriggerMode"] != (free ? "Off" : "On") ||
                !free && (nodes["TriggerSource"] != (hard ? "Line0" : "Software") || count == 1 && setting != 1) ||
                hard && nodes["TriggerActivation"] != "RisingEdge") throw new Exception("Trigger verification failed");
            if (!NativeCaptureOp.RunBurst(ctx,camera,0,bag,Stopwatch.GetTimestamp(),Acquire) ||
                frames != count || pending != 0 || soft != (mode=="软触发"?1:0) || edges != (hard?1:0) ||
                ctx.Vars.Get("BurstCount") is not int actual || actual != count || images.Has(count))
                throw new Exception("Wrong outputs or trigger count");
            for (int i=0;i<count;i++)
            {
                var m=images.Get(i);
                if (m == null || m.Empty() || m.At<byte>(0,0) != id*10+i+1 ||
                    m.At<byte>(0,1)*256+m.At<byte>(0,2) != round) throw new Exception("Frame order");
                received++;
            }
            if (count == 2 && setting != 3) throw new Exception("Burst setting not restored");
        }
        timer.Stop();
        for (int i=0;i<count;i++)
        {
            var m=images.Get(i);
            vm.Images.Set(i,m.Clone());
            m.SaveImage($"case-{id:00}-IM{i}.png");
        }
        op.State = OpState.Ok;
        var window = new ParamsWindow(vm) { Width=1060, Height=720, Title=$"TriggerMatrix {id:00} · 离线模拟",
            WindowStartupLocation=WindowStartupLocation.CenterScreen };
        string label = free ? "连续采集" : hard ? "硬件触发" : "软件触发";
        string source = free ? "无触发" : hard ? $"模拟上升沿 {edges} 次" : $"软件指令 {soft} 次";
        string slots = count == 1 ? "IM0" : "IM0、IM1";
        string effective = free ? "TriggerMode = Off" : $"FrameBurstStart × {count}";
        ((TextBlock)window.FindName("OutputTitle")).Text = $"离线模拟  {id:00} / 06    ·    {label}    ·    {effective}";
        ((TextBlock)window.FindName("TestStatus")).Text = $"{Runs} 轮通过";
        ((Button)window.FindName("TestButton")).IsEnabled = false;
        window.PreviewKeyDown += (_,e)=> { if (e.Key==System.Windows.Input.Key.Enter) e.Handled=true; };
        ((FrameworkElement)window.FindName("ParameterGroupItems")).IsEnabled=false;
        vm.SelectedOutputs.Clear();
        vm.SelectedOutputs.Add(VarRow.FromOwned("触发配置回读","模拟连接通过"));
        vm.SelectedOutputs.Add(VarRow.FromOwned("触发统计",source));
        vm.SelectedOutputs.Add(VarRow.FromOwned("已校验输出",slots));
        vm.SelectedOutputs.Add(VarRow.FromOwned("累计验证帧数",received));
        window.Closed += (_,_)=>vm.Dispose();
        window.Show();
        window.SetBurstPreview(0,count);
        window.RefreshPreview();
        if (!((ImageView)window.FindName("Preview")).HasImage) throw new Exception("Preview missing");
        log.WriteLine($"{id}\t{mode}\t{frames}\t{effective}\t{nodes["TriggerMode"]}\t{(free?"-":nodes["TriggerSource"])}\t{soft}\t{edges}\t{slots} PASS\t{Runs}\t{received}\t{timer.ElapsedMilliseconds}");
    }

    private static Mat Pattern(int id,int n,int total,string source)
    {
        var m=new Mat(600,960,MatType.CV_8UC1,Scalar.All(32));
        for(int row=0;row<6;row++) for(int col=0;col<10;col++)
            Cv2.Rectangle(m,new OpenCvSharp.Rect(80+80*col,60+80*row,80,80),Scalar.All((row+col)%2==0?230:75),-1);
        int x= n==1 ? 360 : 600;
        foreach(int r in new[]{115,90,60,30}) Cv2.Circle(m,new OpenCvSharp.Point(x,300),r,Scalar.All(r==115||r==60?15:255),-1,LineTypes.AntiAlias);
        Cv2.PutText(m,$"SIMULATION    /    {source}",new OpenCvSharp.Point(80,41),HersheyFonts.HersheySimplex,0.9,Scalar.White,2);
        Cv2.PutText(m,$"CASE {id:00}                                     IM{n-1}",new OpenCvSharp.Point(80,582),HersheyFonts.HersheySimplex,0.9,Scalar.White,2);
        m.Set<byte>(0,0,(byte)(id*10+n));
        return m;
    }
}

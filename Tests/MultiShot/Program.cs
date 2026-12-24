using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows.Threading;
using AiVisionStudio.Services;
using AiVisionStudio.Models;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

internal static partial class Program
{
    static void Expect(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    // Test-only Modbus server. It accepts requests only on an ephemeral loopback port.
    private sealed class Plc : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly Task work;
        public volatile int[] Input = [0, 0, 0];
        public readonly ConcurrentQueue<int[]> Writes = new();
        public volatile bool ShortZero;
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public Plc()
        {
            listener.Start();
            work = Task.Run(Serve);
        }
        private void Serve()
        {
            using var client = listener.AcceptTcpClient();
            client.NoDelay = true;
            using var stream = client.GetStream();
            var h = new byte[7];
            while (true)
            {
                if (stream.Read(h, 0, 1) == 0) break;
                stream.ReadExactly(h.AsSpan(1));
                var p = new byte[h[5] - 1];
                stream.ReadExactly(p);
                int address = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(1));
                int count = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(3));
                byte[] reply;
                if (p[0] == 3 && address == 10 && count is 1 or 3)
                {
                    reply = new byte[2 + count * 2];
                    reply[0] = 3;
                    reply[1] = (byte)(count * 2);
                    var input = Input;
                    for (int i = 0; i < count; i++)
                        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2 + 2 * i), (ushort)input[i]);
                }
                else
                {
                    Expect(p[0] == 16 && address == 20 && count == 9, "unexpected PLC write");
                    var values = Enumerable.Range(0, count).Select(i => (int)BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(6 + 2 * i))).ToArray();
                    Writes.Enqueue(values);
                    if (ShortZero && values[3] == 1)
                        Input = values[4] == 0 ? [0,0,0] : [1,values[1],values[2]+1];
                    reply = p[..5];
                }
                h[5] = (byte)(reply.Length + 1);
                stream.Write(h.Concat(reply).ToArray());
            }
        }
        public void Dispose()
        {
            listener.Stop();
            work.Wait(TimeSpan.FromSeconds(3));
        }
    }

    private static YamlMappingNode Data(string s)
    {
        var y = new YamlStream();
        y.Load(new StringReader(s));
        return (YamlMappingNode)y.Documents[0].RootNode;
    }
    static Operation Op(string driver, string values) => new()
    {
        Driver = driver, Name = driver, ParametersRaw = Data("{value: " + values + "}")
    };

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length > 1)
        {
            foreach (var name in new[] { "SealInspection.Kernel.dll", "AiVisionStudio.dll" })
                System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(args[1], name));
        }
        Execute(args);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void Execute(string[] args)
    {
        var app = new System.Windows.Application();
        Console.WriteLine("Engine: " + typeof(ExecutionEngine).Assembly.Location);
        string example = null;
        if (args.Length > 0)
        {
            var paths = Directory.GetFiles(Path.Combine(args[0],"Examples"),"*.aivs")
                .Concat(Directory.GetFiles(args[0],"*.aivs")).ToArray();
            foreach (var path in paths)
                Expect(ProjectFile.Load(path).Count > 0, "load " + path);
            Console.WriteLine($"PASS {paths.Length} existing and example recipes parsed read-only");
            example = paths.Single(p => p.EndsWith("多拍检测-采集应答与整件汇总.aivs"));
        }
        var vm = new MainViewModel();
        vm.NewProject();
        var category = vm.Tools.Single(t => t.Label == "Multi Shot");
        Expect(category.Children.Count == 4, "toolbox");
        foreach (var tool in category.Children)
        {
            Expect(OperatorRegistry.Get(tool.Label) != null && DriverCatalog.Get(tool.Label) != null, "register");
            vm.AddTool(tool);
            Expect(vm.SelectedOperation.Driver == tool.Label, "editor");
            if (tool.Label == "ES Shot Check")
                Expect(vm.ParameterGroups.SelectMany(g => g.Items).Single(n => n.Name == "Pass").CanBind, "Pass binding");
        }
        Console.WriteLine("PASS toolbox, editable schema, binding and registry");
        var file = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N") + ".png");
        try { Run(file); Continuous(file, example); GuardedShots(); }
        finally { if (File.Exists(file)) File.Delete(file); }
    }

    static void Continuous(string file, string example)
    {
        using var plc = new Plc();
        var vm = new MainViewModel(AppContext.BaseDirectory) { UseNativeKernel = false };
        if (example == null) vm.NewProject();
        else vm.OpenProject(example);
        vm.ApplyDevices([new DeviceProfile { Name = "File", Protocol = "图像文件", File = file },
            new DeviceProfile { Name = "PLC", Category = "Modbus", Protocol = "Modbus TCP", Port = plc.Port, Register = 10 }]);
        void Add(string driver, string args)
        {
            vm.AddTool(new ToolNode {Label = driver});
            vm.SelectedOperation = null;
            vm.Operations.Last().ParametersRaw = Op(driver,args).ParametersRaw;
        }
        if (example == null)
        {
            Add("ES Multi Shot Trigger", "{Device: PLC, Reply Address: 20, Shots: 12}");
            Add("ES Device Acquire", "{Device: File, IM Out: 0}");
            Add("Crop Image", "{Region: {Center: {X: 2500, Y: 2500}, Size: {Width: 160, Height: 160}}}");
            Add("ES Shot Policy", "{On Miss: 记NG并继续}");
            Add("Basic Circle Find", "{IM In: 1, Region: {circle_caliper: {Center: {X: 80, Y: 80}, Radius: 32}}}");
            Add("ES Shot Summary","{}");
        }
        else
        {
            vm.SelectedOperation = null;
            vm.Operations[0].ParametersRaw = Data("{value: {Device: PLC, Reply Address: 20, Shots: 12}}");
            vm.Operations[1].ParametersRaw = Data("{value: {Device: File, IM Out: 0}}");
        }
        var recipe = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N") + ".aivs");
        try
        {
            Expect(vm.SaveProject(recipe), "save");
            vm.OpenProject(recipe);
            Expect(vm.Operations.Count == 6, "reopen");
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer {Interval=TimeSpan.FromSeconds(15)};
            timer.Tick += (_,_)=>vm.StopCommand.Execute(null);
            int results=0, acknowledgements=0;
            vm.ImageChanged += (_,evt) =>
            {
                if (evt is ImageUpdateEventArgs) return;
                while (plc.Writes.TryDequeue(out var w))
                {
                    if (w[0]==1 && results < 12) plc.Input=[1,175,results+1];
                    if (w[0]!=0 || w[3]!=1) continue;
                    if (w[4]==0) { acknowledgements++;plc.Input=[0,0,0]; }
                    else if (w[4]==1 && w[5]==results+1 && w[2]==results+1 && w[7]==(results==11?1:0))
                        results++;
                }
                if (results==12 && plc.Input[0]==0 && vm.LastOpOutputs.TryGetValue(vm.Operations[0].Uuid, out var state)
                    && state.Get("Ready") is true) vm.StopCommand.Execute(null);
            };
            timer.Start();
            var task = Dispatcher.CurrentDispatcher.InvokeAsync(async () =>
            {
                try { await vm.RunContinuouslyAsync(); }
                finally { frame.Continue = false; }
            }).Task.Unwrap();
            Dispatcher.PushFrame(frame);
            timer.Stop();
            task.GetAwaiter().GetResult();
            Expect(results==12 && acknowledgements==12, $"continuous results={results} captured={acknowledgements}: {vm.Status}");
            Expect(plc.Writes.TryDequeue(out var stopped) && stopped[0]==0 && stopped[3]==0, "stop clears ready and ACK");
            Console.WriteLine("PASS saved/reopened recipe, continuous UI loop, 12 capture ACKs, 12 circle results, whole OK");
        }
        finally { vm.Dispose(); File.Delete(recipe); }
    }

    static void Run(string file)
    {
        using var plc = new Plc();
        var e = new ExecutionEngine();
        using var images = e.Context.Images;
        using var runtime = e.Context.DeviceRuntime;
        var camera = new DeviceProfile { Name = "File", Protocol = "图像文件", File = file };
        var device = new DeviceProfile { Name = "PLC", Category = "Modbus", Protocol = "Modbus TCP", Port = plc.Port, Register = 10 };
        e.Context.Devices = [camera, device];
        var trigger = Op("ES Multi Shot Trigger", "{Device: PLC, Reply Address: 20, Shots: 12}");
        var capture = Op("ES Device Acquire", "{Device: File, IM Out: 0}");
        var crop = Op("Crop Image", "{Region: {Center: {X: 2500, Y: 2500}, Size: {Width: 160, Height: 160}}}");
        var policy = Op("ES Shot Policy", "{On Miss: 记NG并继续, Defect: 铆钉缺失}");
        var blob = Op("Basic Blob Detect", "{IM In: 1}");
        var delay = Op("Delay", "{Time: 30}");
        var summary = Op("ES Shot Summary", "{}");
        var mark = Op("Mark","{Mark: done}");
        List<Operation> ops = [trigger, capture, crop, policy, blob, delay, mark, summary];
        int frames = 0;
        e.OperationCompleted += op =>
        {
            if (op != capture || op.State != OpState.Ok || ops[0] != trigger) return;
            frames++;
            Expect(plc.Writes.Last()[3] == 1 && plc.Writes.Last()[4] == 0, "ACK must precede processing");
            Expect(images.Get(0).Width == 5000 && images.Get(0).Height == 5000, "25MP input");
        };
        List<string> messages = [];
        int[][] Cycle(int command = 0, int part = 0, int pos = 0, bool fail = false)
        {
            int start = plc.Writes.Count;
            plc.Input = [command, part, pos];
            messages.Clear();
            e.Run(ops,(s,err)=>messages.Add(s));
            Expect(fail ? e.LastFailCount > 0 : e.LastFailCount == 0, $"unexpected outcome {part}/{pos} " + string.Join(" | ", messages));
            return plc.Writes.Skip(start).ToArray();
        }
        void Ready() => Expect(Cycle().Single()[0] == 1, "missing Ready");
        object Output(string name) => e.Context.OpOutputs[summary.Uuid].Get(name);
        void Image(int index, bool missing)
        {
            using var m = new Mat(5000,5000,MatType.CV_8UC1,new Scalar(index));
            if (!missing) Cv2.Circle(m,new Point(2500,2500),32,Scalar.White,-1);
            File.WriteAllBytes(file,m.ImEncode(".png"));
        }

        Expect(Cycle(1,81,1).Single()[8] == 1 && frames == 0, "startup requires zero");
        Ready();
        for (int i = 1; i <= 12; i++)
        {
            bool ng = i is 3 or 10;
            Image(i, ng);
            plc.ShortZero = i == 4;
            var w = Cycle(1,81,i);
            Expect(w.Length == 3 && w[0][0] == 0 && w[0][3] == 0 && w[1][3] == 1 && w[1][4] == 0, "handshake");
            Expect(w[2].SequenceEqual(new[]{0,81,i,1,ng?2:1,i,12,i==12?2:0,0}), "summary packet");
            Expect(images.Get(0).At<byte>(0,0)==i && delay.State==OpState.Ok && (bool)Output("Result")==!ng, "frame or continue");
            Expect((bool)Output("Completed")== (i==12) && (string)Output("Part Result")== (i==12?"NG":"未完成"), "premature completion");
            Console.WriteLine($"81/{i:00} 5000x5000  busy -> captured -> {(ng?"NG":"OK")}  count={Output("Count")} missing=[{Output("Missing")}] part={Output("Part Result")}");
            if (i == 12)
                Expect((string)Output("NG Positions")=="3,10" && ((string)Output("Defects")).Contains("铆钉缺失") && (double)Output("Elapsed Ms")>0, "NG detail");
            var extra=Cycle(1,81,i==4?5:i);
            Expect(frames==i && (i==4 ? extra.Single()[8]==1 && extra.Single()[3]==0 : extra.Length==0),
                "short zero or held high retriggered");
            plc.ShortZero = false;
            Ready();
        }
        Expect(frames==12, "total");
        Console.WriteLine("PASS 12 distinct frames, held request, missed short zero, NG collection and summary");
        Expect(Cycle(1,81,12,true).Single()[8]==2 && frames==12,"duplicate"); Ready();
        Expect(Cycle(1,82,13,true).Single()[8]==2,"range"); Ready();
        Expect(Cycle(1,82,4).Last()[5]==1 && (string)Output("NG Positions")=="","new part"); Ready();
        Expect(Cycle(1,83,1,true).Single()[8]==2,"unfinished overwrite"); Ready();
        Expect(Cycle(2,82,0).Single()[5]==0,"clear"); Ready();
        camera.File = file + ".missing";
        var bad = Cycle(1,83,1,true);
        Expect(bad.All(r=>r[3]==0) && bad.Last()[8]==3 && !images.Has(0),"no ack on acquisition failure");
        camera.File=file; Ready();
        blob.ParametersRaw=Data("{value: {IM In: 31}}");
        Expect(Cycle(1,83,1,true).Last()[8]==4, "empty input treated as miss"); Ready();
        blob.ParametersRaw=Data("{value: {IM In: 1}}");
        Image(3,true);
        policy.ParametersRaw=Data("{value: {On Miss: 记NG并跳转, Target: done}}");
        Expect(Cycle(1,83,1).Last()[4]==2 && delay.State!=OpState.Ok, "jump"); Ready();
        policy.ParametersRaw=Data("{value: {On Miss: 停止并报警}}");
        Expect(Cycle(1,83,2,true).Last()[8]==4, "alarm"); Ready();
        policy.ParametersRaw=Data("{value: {On Miss: 重试后记NG, Retries: 2}}");
        Expect(Cycle(1,83,2).Last()[4]==2 && messages.Count(t=>t.Contains("Blob分析"))==3,"retry"); Ready();
        Console.WriteLine("PASS duplicate, invalid position, new part, unfinished guard, clear, acquisition error, invalid input, jump, alarm, retry");
        var judge = Op("Judge","{Type: Number, Target Number: 1, Expect Number: {Number: 1, Tolerance: {}}}");
        var check = Op("ES Shot Check","{}");
        check.ParametersRaw=Data("{value: {Defect: test}, bind: {Pass: {_binded: true, _target: {_uuid: "+judge.Uuid+", _variable: [{_name: Result}]}}}}");
        trigger.ParametersRaw=Data("{value: {Device: PLC, Reply Address: 20, Shots: 2, Allow Repeat: true}}");
        ops = [trigger,capture,judge,check,summary];
        Ready();
        Cycle(1,90,1);Ready();
        Expect(Cycle(1,90,1).Last()[5]==1,"repeat");Ready();
        Expect(Cycle(1,90,2).Last()[7]==1 && (string)Output("Part Result")=="OK","whole OK");Ready();
        judge.ParametersRaw=Data("{value: {Type: Number, Target Number: 2, Expect Number: {Number: 1, Tolerance: {}}}}");
        Expect(Cycle(1,90,1).Last()[7]==2 && (string)Output("NG Positions")=="1", "bound NG re-evaluates whole");
        Ready();
        judge.ParametersRaw=Data("{value: {Type: Number, Target Number: 1, Expect Number: {Number: 1, Tolerance: {}}}}");
        Expect(Cycle(1,90,1).Last()[7]==1 && (string)Output("Defects")=="", "replacement clears old defects");
        Ready();
        Console.WriteLine("PASS 2 shots, repeat replaces, upstream binding, all OK");
        var circle=Op("Basic Circle Find","{IM In: 1, Min Contrast: 2000, Region: {circle_caliper: {Center: {X: 80, Y: 80}, Radius: 32}}}");
        policy.ParametersRaw=Data("{value: {On Miss: 记NG并继续, Defect: 圆缺失}}");
        ops=[trigger,capture,crop,policy,circle,delay,summary];
        Expect(Cycle(1,91,1).Last()[4]==2 && delay.State==OpState.Ok, "circle NG"); Ready();
        var shape=Op("Basic Shape Match","{IM In: 1, Model File: missing-test-fixture.aiv2dmodel}");
        ops=[trigger,capture,crop,policy,shape,delay,summary];
        Expect(Cycle(1,91,2,true).Last()[8]==4 && delay.State!=OpState.Ok, "missing model must fault"); Ready();
        var temp = Directory.CreateTempSubdirectory("aivs-multishot-match-");
        var modelPath = Path.Combine(temp.FullName, "target.png");
        try
        {
            using var model = new Mat(32, 32, MatType.CV_8UC1, Scalar.Black);
            Cv2.Circle(model, new Point(16, 16), 9, Scalar.White, -1);
            File.WriteAllBytes(modelPath, model.ImEncode(".png"));
            shape.ParametersRaw = new YamlMappingNode
            {
                { "value", new YamlMappingNode { { "IM In", "1" }, { "Model File", modelPath }, { "Match Method", "Gray" } } }
            };
            Image(0, true);
            var reply = Cycle(1,91,2).Last();
            var match = e.Context.OpOutputs[shape.Uuid];
            Expect(reply[4] == 2 && delay.State == OpState.Ok && match.Get("Result") is false &&
                match.Get("MatchStatus") is false && match.Get("MatchCount") is 0 &&
                match.Get("X") == null && match.Get("Y") == null && match.Get("Center") == null &&
                match.Get("ShapeMatch.X") == null && match.Get("ShapeMatch.Y") == null && match.Get("FiducialPoint") == null,
                "template miss must continue as NG without publishing coordinates");
            Ready();
        }
        finally { File.Delete(modelPath); temp.Delete(); }
        Console.WriteLine("PASS bound false, NG replacement, circle and template misses continue, missing model aborts");
        trigger.ParametersRaw=Data("{value: {Device: PLC, Reply Address: 12, Shots: 2}}");
        Expect(Cycle(fail:true).Length==0,"overlapping addresses");
        var old = Op("ES Device Exchange","{Device: PLC, Action: 读取检测触发（回零复位）, Value: 1}");
        ops = [old,capture,crop,blob,delay];
        Expect(Cycle(1,0,0,true).Length==0 && delay.State!=OpState.Ok,"legacy miss must stop");
        Cycle(0);
        Image(12,false);
        Expect(Cycle(1).Length==0 && delay.State==OpState.Ok, "legacy capture");
        Expect(Cycle(1).Length==0 && e.LastOkCount==1,"legacy latch");
        Console.WriteLine("PASS address guard and original trigger success/miss/held request (no new writes)");
    }
}

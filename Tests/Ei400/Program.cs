using System.IO;
using System.Text.Json;
using System.Windows;
using AiVisionStudio.Services;

internal static partial class Program
{
    static void Check(bool ok, string why)
    {
        if (!ok) throw new InvalidOperationException(why);
    }

    static void Reject(Action action, string contains)
    {
        try { action(); }
        catch (Exception e) when (e.Message.Contains(contains)) { return; }
        throw new Exception("Expected rejection: " + contains);
    }

    [STAThread]
    static void Main(string[] args)
    {
        if (args is ["--images", var file]) { TestReplayImages(file); return; }
        TestDriverFile();
        TestSettings();
        TestTracker();
        TestVotes();
        TestTimingAndRecords();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (var path in new[] { "Themes/Navy.xaml", "Views/ToolEditorResources.xaml" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri("/AiVisionStudio;component/" + path, UriKind.Relative) });
        if (args is ["--five-queue", var inputs]) { TestFiveLine(50, Ei400ReplayRecipe.Load(inputs)); return; }
        if (args is ["--five-line", var n]) { TestFiveLine(int.Parse(n)); return; }
        if (args is ["--five", var config, var target]) { TestFive(config, int.Parse(target)); return; }
        if (args is ["--replay-ui", var profile]) { TestViews(profile);return; }
        if (args is ["--capture-ui", var raw]) { TestViews(raw, only: true); return; }
        if (args is ["--unknown-ui", var demo]) { TestViews(demo, missing: true); return; }
        if (args is ["--passive", var local, var count]) { TestPassive(local, int.Parse(count)); return; }
        if (args is ["--site-replay", var site, var qty]) { TestDeliveredReplay(site, int.Parse(qty)); return; }
        TestViews();
        if (!args.Contains("--views")) TestPipeline(args.Contains("--minute"), args.Contains("--gpu"));
        Console.WriteLine("EI400H offline tests passed.");
    }

    static void TestSettings()
    {
        var board = Ei400Settings.NewDevice();
        board.Validate();
        var other = board.Copy();
        other.Ei400.Cameras[0].Output = 7;
        Check(board.Ei400.Cameras[0].Output == -1, "Leaked draft");
        var s = board.Ei400 = Ei400Simulation.Example();
        var round = JsonSerializer.Deserialize<DeviceProfile>(JsonSerializer.Serialize(board));
        Check(round.Ei400.Cameras.SequenceEqual(s.Cameras) && round.Ei400.Blowers.SequenceEqual(s.Blowers), "JSON");
        Reject(() => Ei400Settings.Address("10.0.167.120"), "192.168");
        Reject(() => Ei400Settings.Address("192.168.167.0"), "192.168");
        Reject(() => Ei400Settings.Address("192.168.167.256"), "192.168");
        board.Enabled = s.Sort = true;
        Reject(board.Validate, "FPGA");
        s.FpgaVersion = s.FirmwareVersion = 42;
        Reject(board.Validate, "逐站");
        s.Blowers[0].Output = 1;
        Reject(board.Validate, "重复");
        s.Blowers[0].Output = 6;
        s.Cameras[0].Position = 7000;
        Reject(board.Validate, "位置之后");
        var roles = new Ei400Settings();
        roles.Cameras.Add(new Ei400Camera());
        roles.Cameras[1].ResultKey = "Measured";
        var sample = Ei400Simulation.Example(roles);
        var sim = Ei400Simulation.Run(sample, new());
        Check(sim.Fault == null && sim.Confirmed == 400 && sim.Good == 240 &&
              sim.History.All(d => d.Frames.Length == 5 && (d.NgMask & 2) == 0) &&
              sim.History.Aggregate(0,(mask,d)=>mask|d.NgMask)==29, "CCD2 cannot vote in timing trial");
        Console.WriteLine("Settings, deep copies, JSON, 1/3/4/5-only timing votes and invalid parameter checks passed.");
    }

    static void TestTimingAndRecords()
    {
        var s = Ei400Simulation.Example();
        var t = new Ei400Travel(s, 19980, 0);
        t.Observe(42, 6, 7);
        Check(t.Origin(19990) == 10 && t.Position == 62, "Turn rollover");
        t = new Ei400Travel(s, int.MaxValue-5, 0);
        t.Observe(int.MinValue+4, 1, 1);
        Check(t.Position==10, "Signed counter rollover");
        Reject(() => t.Observe(int.MinValue+3, 2, 2), "反向");
        t = new Ei400Travel(s, 0, 0);
        Reject(() => t.Observe(3000, 5, 5), "转速");
        t = new Ei400Travel(s, 0, 0);
        t.Observe(1500, 150, 150);
        Reject(() => t.Origin(null), "中心");
        Reject(() => t.Origin(0), "中心");
        Reject(() => t.Verify(1, 0, 1000, 0, 450), "不唯一");
        s.AckMs = s.DecisionMs;
        Reject(s.ValidatePolicy, "收令");
        s = Ei400Simulation.Example();
        Reject(() => s.ValidateTiming(90), "容差");
        var result = Ei400Simulation.Run(s, new(20, Scenario:2));
        Check(result.History[0] is { CommandCount:1, Frames:[1,10001,20001,30001], Output:6, AckMs:5 } &&
            result.History[1] is { CommandCount:2, Ok:false, NgStations:"3", Output:7 } &&
            result.History[2].CommandCount==null, "Trace records");
        using var csv = new StringWriter();
        Ei400Report.Write(csv,true,result.History);
        string[] lines = csv.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Check(lines.Length==4 && lines.All(l => l.Split(',').Length==15) &&
            lines[1].StartsWith("离线模拟,1,OK,,1,6,否,已确认,1,") && lines[3].Contains("未确认"), "CSV");
        s.CountMode = 1;
        s.BoxLimit = 50;
        Reject(s.ValidatePolicy, "双盒");
        s.NgOutlet = 0;
        result = Ei400Simulation.Run(s, new(4));
        Check(result.History[0] is { Alternating:true, Output:null, Outlet:1 } &&
            result.History[1] is { Alternating:false, Output:null, Outlet:0 }, "Dual box and explicit no-blow");
        Console.WriteLine("Position wraps, ambiguity, speed, time budget, per-piece traces, CSV and dual box passed.");
    }

    static void TestTracker()
    {
        var s = Ei400Simulation.Example();
        foreach (int n in new[] { 1, 4, 6 })
        {
            var profile = s.Copy();
            profile.Cameras = Enumerable.Range(0,n).Select(i=>new Ei400Camera
                { Output=i, Hold=5, Position=500+500*i }).ToList();
            var run = Ei400Simulation.Run(profile, new());
            Check(run.Fault == null && run.Confirmed == 400 && run.Rejected == 160 &&
                run.History.Count == 400 && run.Peak == (n==1 ? 1 : n==4 ? 2 : 3), run.Fault ?? $"count {run.Confirmed}, NG {run.Rejected}, peak {run.Peak}");
            for (int i=0; i<400; i++)
            {
                bool good = (i+1)%5 is not (2 or 3);
                Check(run.History[i].Part==i+1 && run.History[i].Ok==good && run.History[i].Outlet==(good?1:2), "order");
            }
            Console.WriteLine($"Simulation {n} x 400: {run.Good} OK / {run.Rejected} NG, peak {run.Peak}.");
        }
        s.OkOutlet = 0;
        Check(Ei400Simulation.Run(s, new(10)).History.Count(d=>d.Outlet==0)==6,"zero is a command");
        for (int scenario=1; scenario<Ei400Simulation.Scenarios.Length; scenario++)
        {
            var run = Ei400Simulation.Run(s, new(20, Scenario:scenario));
            Check(run.Fault != null && run.Confirmed <= 2 && run.History.Count <= 3,"No fault " + scenario);
            Console.WriteLine($"Stopped: {Ei400Simulation.Scenarios[scenario]} / {run.Fault}");
        }
        Ei400Counts C(uint n, uint ack=0) => new(n,n,ack,0,[n,n,n,n]);
        void Frames(Ei400Tracker t, int id, double at)
        {
            for (int i=0;i<4;i++) t.Accept(new(i,(ulong)(id+i*100),at,null));
        }
        void Results(Ei400Tracker t, int id, double at)
        {
            for(int i=3;i>=0;i--) t.Accept(new(i,(ulong)(id+i*100),at,i!=1));
        }
        var q = new Ei400Tracker(s,C(uint.MaxValue,uint.MaxValue),0);
        q.Observe(C(0,uint.MaxValue),5,5);
        Frames(q,1,7);
        Results(q,1,9);
        Check(q.Take(9)==null,"guard next poll");
        q.Observe(C(0,uint.MaxValue),10,10);
        Check(q.Take(10)?.Outlet==2 && q.Take(11)==null,"repeat send");
        q.Observe(C(0,0),15,15);
        Check(q.Confirmed==1 && q.Rejected==1,"uint wrap");
        Reject(()=>q.Observe(C(0,1),20,20),"收令计数");
        Reject(()=>q.Take(25),"收令计数");
        q = new(s,C(0),0);
        Frames(q,1,1);
        Reject(()=>q.Observe(C(0),3,4),"无相应");
        q=new(s,C(0),0);
        q.Observe(C(1),4,5);
        Frames(q,1,10);
        Reject(()=>q.Accept(new(0,99,15,true)),"帧号");
        q=new(s,C(0),0);
        q.Observe(C(1),4,5);
        Frames(q,1,10);
        Reject(()=>q.Observe(C(2),15,16),"重叠");
        q=new(s,C(0),0);
        q.Observe(C(1),4,5);
        q.Observe(C(1),10,10);
        Reject(()=>Frames(q,1,51),"窗口");
        Reject(()=>new Ei400Tracker(s,C(2),0),"起始计数");
        Console.WriteLine("Rollover, association, ack, extra frame, stale result and overlap guards passed.");
    }
}

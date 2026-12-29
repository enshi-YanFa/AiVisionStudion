using System.IO;
using System.Windows.Threading;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using AiVisionStudio.Views;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

internal static partial class Program
{
    private static void ArchiveMarkers()
    {
        var folder = Directory.CreateTempSubdirectory("MarkedImages-");
        try
        {
            FileInfo Image(string name, string contents)
            {
                var path = Path.Combine(folder.FullName, name);
                File.WriteAllText(path, contents);
                return new FileInfo(path);
            }
            var stamp = DateTime.Today.AddHours(8);
            var a = Image("A_2D_NG.jpg", "one");
            var b = Image("B_2D_NG.jpg", "two");
            var c = Image("C_2D_NG.jpg", "three");
            var first = new ProductionArchive.MarkerInventory(null);
            var leaf = first.BeginLeaf(folder.FullName);
            leaf.Record(c, stamp.AddMinutes(2));
            leaf.Record(a, stamp);
            leaf.Record(b, stamp.AddMinutes(1));
            leaf.Seal();
            first.Finish();
            var second = new ProductionArchive.MarkerInventory(first);
            Check(!second.BeginLeaf("3D").Match(a, out _), "marker escaped its folder");
            leaf = second.BeginLeaf(folder.FullName);
            Check(leaf.Match(a, out var same) && same.Stamp == stamp, "missed known marker");
            b = Image(b.Name, "six");
            b.LastWriteTimeUtc = DateTime.UtcNow.AddHours(-2);
            Check(!leaf.Match(new FileInfo(b.FullName), out _), "same length replacement");
            Check(leaf.Match(c, out var moved) && moved.Stamp == stamp.AddMinutes(2), "removed neighbor");
            leaf.Seal();
            second.Finish();
            var third = new ProductionArchive.MarkerInventory(second);
            leaf = third.BeginLeaf(folder.FullName);
            Check(!leaf.Match(b, out _) && leaf.Match(c, out _) && leaf.Match(a, out _), "deleted marker or reordered files");
            leaf.Seal();
            third.Finish();
            var fourth = new ProductionArchive.MarkerInventory(third);
            leaf = fourth.BeginLeaf(folder.FullName);
            Check(leaf.Match(a, out _) && leaf.Match(c, out _), "stale marker order");
            leaf.Seal();
            fourth.Finish();
        }
        finally { folder.Delete(true); }
        Console.WriteLine("PASS MAS marker reuse, folder isolation, replacement, removal and enumeration order");
    }

    private static void ArchivePolicies()
    {
        var folder = Directory.CreateTempSubdirectory("ArchivePolicy-");
        try
        {
            var scope = new OpContext { ProjectDir = folder.FullName, WriteRoot = folder.FullName };
            const string shared = "Retention Mode: Capacity, Use Shared Capacity: true";
            static ParamBag Bag(string values) => ParamBag.FromYaml((YamlNode)Op("Production Archive", values).ParametersRaw);
            var plan = new ProductionArchivePlan();
            plan.CheckStatic(scope, Bag("Directory: './images', Mode: 2D, " + shared));
            plan.CheckStatic(scope, Bag("Directory: 'IMAGES/../images/', Mode: 3D, " + shared + ", Retention Days: 7"));
            var single = plan.SharedDirectories().Single();
            Check(!single.Direct && single.Limit == 800L << 30, "expected one 800 GiB shared directory");
            plan.CheckStatic(scope, Bag("Directory: images, Direct Directory: true, Retention Mode: Time"));
            plan.CheckStatic(scope, Bag("Directory: other, Retention Mode: Time"));
            void Reject(Action attempt)
            {
                try { attempt(); throw new Exception("incompatible retention accepted"); }
                catch (ArgumentException ex) when (ex.Message.Contains("保留策略冲突")) { }
            }
            Reject(() => plan.CheckStatic(scope, Bag("Directory: IMAGES, Retention Mode: Time, Retention Days: 10")));
            Reject(() => plan.CheckStatic(scope, Bag("Directory: images, Retention Mode: Capacity, Max Size GB: 40")));
            var dynamic = Bag("Directory: images, Retention Mode: Time");
            dynamic.Globals["Directory"] = "base";
            plan.CheckStatic(scope, dynamic);
            Reject(() => plan.Register(single.Directory, false, new("Time", false, 0, 10)));
            var root = ProjectFile.Create().First();
            var second = ProjectFile.Create().First();
            root.Name = "main";
            second.Name = "3D";
            root.Operations.Add(Op("Production Archive", "Directory: images, " + shared));
            root.Operations.Add(Op("Call", "Target: 3D"));
            var conflict = Op("Production Archive", "Directory: images, Retention Mode: Time");
            second.Operations.Add(conflict);
            void Validate() => ExecutionEngine.CheckFlow(root, [root, second], [], checkArchive: p => plan.CheckStatic(scope, p));
            try { Validate(); throw new Exception("nested policy not checked"); }
            catch (FlowConfigurationError ex) when (ex.Operation == conflict && ex.Message.Contains("冲突")) { }
            conflict.Enabled = false;
            Validate();
            Check(!folder.EnumerateFileSystemInfos().Any(), "preflight changed the archive");
        }
        finally { folder.Delete(true); }
        Console.WriteLine("PASS shared quota, mixed and bound policies, nested and disabled tools, preflight has no disk effects");
    }

    private sealed class FixtureFrame : IOperator
    {
        public string Driver => "Inspection test frame";
        public bool Run(OpContext context, ParamBag parameters)
        {
            Check(context.Texts.Count == 0 && !context.OpOutputs.ContainsKey(context.OperationUuid), "display leaked into inspection");
            var id = Convert.ToInt32(context.Globals.Get("fixture")) + 1;
            context.Globals.Set("fixture", id);
            context.Vars.Set("DefectCount", id);
            context.SetImage(1, new Mat(8, 12, MatType.CV_8UC1, Scalar.All(id)));
            var cloud = new PointCloud();
            cloud.Add(1, 2, id);
            context.Clouds.Set(3, cloud);
            context.Texts.Add(new Text3D { ViewIndex = 3, Text = id.ToString() });
            return true;
        }
    }

    private static void IdlePresentation()
    {
        using var plc = new Plc();
        var vm = new MainViewModel(AppContext.BaseDirectory) { UseNativeKernel = false };
        try { CheckPresentation(vm, plc); }
        finally { vm.Dispose(); }
    }

    private static void CheckPresentation(MainViewModel vm, Plc plc)
    {
        vm.NewProject();
        vm.ApplyDevices([plc.Device]);
        OperatorRegistry.Register(new FixtureFrame());
        foreach (var op in new[] { Trigger(), Op("LoadImage", "IM Out: 1"), Write() })
        {
            vm.AddTool(new ToolNode { Label = op.Driver });
            vm.SelectedOperation = null;
            vm.Operations.Last().ParametersRaw = op.ParametersRaw;
        }
        var fixture = vm.Operations[1];
        fixture.Driver = "Inspection test frame";
        var output = fixture.Uuid + "&DefectCount";
        using var hmi = new HmiRuntimeBridge(vm);
        using var minimized = new HmiRuntimeBridge(vm, false);
        int idle = 0, published = 0;
        Mat image = null;
        PointCloud cloud = null;
        string failure = null;
        vm.ImageChanged += (_, ev) =>
        {
            if (ev is ImageUpdateEventArgs || !vm.IsCycling) return;
            try
            {
                if (ev is InspectionIdleEventArgs)
                {
                    idle++;
                    Check(!vm.LastOpOutputs.ContainsKey(fixture.Uuid), "engine reused previous outputs");
                    Check(ReferenceEquals(image, hmi.Image(1)) && ReferenceEquals(cloud, hmi.Cloud(3)), "poll cloned a frame");
                    if (idle == 2) plc.Input = 0;
                    if (idle == 4) plc.Input = 100;
                    if (idle == 6)
                    {
                        minimized.SetSnapshotPolicy(true, null);
                        Check(minimized.Image(1) == null, "read a live pool while running");
                        vm.StopCommand.Execute(null);
                    }
                }
                else
                {
                    published++;
                    Check(!ReferenceEquals(image, hmi.Image(1)) && !ReferenceEquals(cloud, hmi.Cloud(3)), "missed next result");
                    image = hmi.Image(1);
                    cloud = hmi.Cloud(3);
                    Check(image.Data != vm.Images.Get(1).Data && !ReferenceEquals(cloud.X, vm.Clouds.Get(3).X), "live pool escaped");
                }
                Check(Equals(hmi.Read(output), published) && hmi.TextOverlays(3).Single().Text == published.ToString(), "lost result");
            }
            catch (Exception ex) { failure = ex.ToString(); vm.StopCommand.Execute(null); }
        };
        var frame = new DispatcherFrame();
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        timeout.Tick += (_, _) => vm.StopCommand.Execute(null);
        timeout.Start();
        var task = Dispatcher.CurrentDispatcher.InvokeAsync(async () =>
        {
            try { await vm.RunContinuouslyAsync(); }
            finally { frame.Continue = false; }
        }).Task.Unwrap();
        Dispatcher.PushFrame(frame);
        timeout.Stop();
        task.GetAwaiter().GetResult();
        Check(failure == null && idle == 6 && published == 2 && plc.Writes == 2, failure ?? vm.Status);
        Check(Equals(minimized.Read(output), 2) && minimized.TextOverlays(3).Single().Text == "2"
            && minimized.Image(1).At<byte>(0, 0) == 2, "hidden frame lost at the safe boundary");
        Check(vm.LastRunHealth.Snapshot() is { Runs: 2, IdlePolls: 6, WaitIntervals.Samples: 4 }, "poll metrics include a part");
        vm.ClearHmiResults();
        Check(hmi.Image(1) == null && hmi.Cloud(3) == null && hmi.Read(output) == null
            && !hmi.TextOverlays(3).Any() && !minimized.TextOverlays(3).Any()
            && vm.WaitingPresentation == null, "stale inspection after clear");
        vm.NewProject();
        Check(hmi.Image(1) == null && hmi.Cloud(3) == null && hmi.Read(output) == null, "old project data retained");
        Console.WriteLine("PASS held and zero polls, HMI snapshot reuse, restore, next part and project reset");
    }

    private static void PreviewOwnership()
    {
        var view = new ImageView();
        try
        {
            using (var snapshot = new Mat(9, 12, MatType.CV_8UC1, Scalar.All(41)))
            {
                view.ShowMat(snapshot, fromHmiSnapshot: true);
                using var reference = view.RetainPreviewFrame();
                Check(reference?.Data == snapshot.Data, "second HMI pixel buffer");
            }
            using var retained = view.RetainPreviewFrame();
            Check(retained?.At<byte>(0, 0) == 41, "view lost released HMI snapshot");
            using var source = new Mat(9, 12, MatType.CV_8UC1, Scalar.All(72));
            view.ShowMat(source);
            source.SetTo(Scalar.All(83));
            using var standalone = view.RetainPreviewFrame();
            Check(standalone != null && standalone.Data != source.Data && standalone.At<byte>(0, 0) == 72
                && retained.At<byte>(0, 0) == 41, "mutable algorithm image escaped to preview");
        }
        finally { view.Clear(); }
        Console.WriteLine("PASS immutable HMI buffer reuse, lifetime after bridge swap and mutable pool isolation");
    }

    private static void TimingWindows()
    {
        var metric = new RunHealth("timings", true);
        const int count = RunHealth.Capacity;
        for (int i = 0; i < 10000; i++)
        {
            metric.RecordIdlePoll();
            metric.RecordArchive(AppContext.BaseDirectory, 2, mode: "2D", elapsedMs: 1234);
        }
        for (int i = 1; i <= count; i++)
            metric.RecordArchive(AppContext.BaseDirectory, 2, mode: "2D", elapsedMs: i);
        metric.RecordArchive(AppContext.BaseDirectory, 3, mode: "3D", elapsedMs: 18);
        metric.Stop();
        metric.RecordIdlePoll();
        var result = metric.Snapshot();
        Check(result is { Runs: 0, IdlePolls: 10000, WaitIntervals.Samples: 9999 }
            && result.Archive2D == new RunHealth.Timing(10000 + count, count, Math.Ceiling(count * .95), 1234)
            && result.Archive3D == new RunHealth.Timing(1, 18, 18, 18), "stale metrics outside timing window");
        Console.WriteLine("PASS per-camera rolling P95, lifetime peak, independent metering and idle counters");
    }
}

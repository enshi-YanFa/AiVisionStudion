using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using System.IO;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

// dotnet run --project Tests/ParallelCall
internal static class Program
{
    private static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Contains("--idle-timeout")) { CheckWorkerLifetime(true); return; }
        if (args.Contains("--engine-only")) { CheckEngine(); return; }
        var app = new System.Windows.Application();
        foreach (var path in new[] { "Themes/Navy.xaml", "Views/ToolEditorResources.xaml" })
            app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                { Source = new Uri("/AiVisionStudio;component/" + path, UriKind.Relative) });
        var vm = new MainViewModel();
        vm.NewProject();
        vm.AddTool(new ToolNode { Label = "Parallel Call" });
        ParameterNode Row(string name) => vm.ParameterGroups.SelectMany(g => g.Items).Single(n => n.Name == name);
        CheckCountButtons(Row("Target Count"), 400, add: true);
        Check(Row("Target Count").Value == "3" && Row("Target3").IsVisible, "Add target");
        CheckCountButtons(Row("Target Count"), 1180, add: false);
        Check(Row("Target Count").Value == "2", "Remove target");
        Row("Target Count").Value = "30";
        Check(vm.Params.All(p => p.Name != "Max Concurrency"), "Manual concurrency in editor");
        Row("Target30").ParallelProgram.Value = "P30";
        Row("Target Count").Value = "2";
        Row("Target Count").Value = "30";
        Check(Row("Target30").ParallelProgram.Value == "P30", "Shrinking lost target 30");
        var editor = new AiVisionStudio.Views.ParameterEditor { DataContext = Row("Target30") };
        editor.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        editor.Measure(new System.Windows.Size(400, double.PositiveInfinity));
        var selector = (System.Windows.Controls.Primitives.ToggleButton)editor.FindName("ParallelTarget");
        Check(selector.Visibility == System.Windows.Visibility.Visible && selector.IsEnabled &&
            selector.Content is System.Windows.Controls.TextBlock { Text: "P30" }, "Collapsed target selector");
        Row("Target30").IsExpanded = true;
        editor.Measure(new System.Windows.Size(400, double.PositiveInfinity));
        Check(((System.Windows.Controls.ItemsControl)editor.FindName("GroupChildren")).Items.Count == 3, "Target permissions");
        editor.DataContext = null;
        var serialized = ProjectFile.Serialize(vm.Programs);
        Check(!serialized.Contains("Max Concurrency"), "New project contains a manual limit");
        var legacy = ProjectFile.Parse(serialized);
        var raw = (YamlMappingNode)legacy.SelectMany(program => program.Operations).Single().ParametersRaw;
        ((YamlMappingNode)raw["value"]).Add("Max Concurrency", "1");
        if (!raw.Children.ContainsKey("bind")) raw.Add("bind", new YamlMappingNode());
        ((YamlMappingNode)raw["bind"]).Add("Max Concurrency", new YamlMappingNode
            { { "_global", "true" }, { "_variable", "OldLimit" } });
        var upgraded = ProjectFile.Parse(ProjectFile.Serialize(legacy));
        Check(!ProjectFile.Serialize(upgraded).Contains("Max Concurrency"), "Stale manual limit or binding");
        var saved = upgraded.SelectMany(program => program.Operations).Single();
        var p = ParamBag.FromYaml((YamlNode)saved.ParametersRaw);
        Check(p.Int("Target Count") == 30 && Equals(p.Group("Target30")["Program"], "P30"), "Round trip");
        Row("Target Count").Value = "128";
        Check(Row("Target128").ParallelProgram != null, "Missing last selector");
        Row("Target Count").Value = "30";
        var main = vm.SelectedProgram;
        vm.CreateProgram("Shared");
        vm.SelectedProgram = main;
        var parameters = (YamlMappingNode)main.Operations.Single().ParametersRaw;
        ((YamlMappingNode)parameters["value"]).Add("Max Concurrency", "-1");
        vm.SelectedOperation = main.Operations.Single();
        for (int i = 1; i <= 30; i++)
            Row("Target" + i).ParallelProgram.Value = "Shared";
        Check(vm.Params.All(item => item.Name != "Max Concurrency") &&
            !vm.SelectedOperation.RowSummary.Contains("并发"), "Legacy limit visible");
        vm.RunAll();
        Check(main.Operations.Single().State == OpState.Ok, "Editor preflight/run failed: " + vm.Status);
        vm.Dispose();
        Console.WriteLine("Editor and project round trip passed");
        CheckWarmupSettings();
        CheckImageSequence();
        CheckEngine();
    }

    private static void CheckWarmupSettings()
    {
        var legacy = System.Text.Json.JsonSerializer.Deserialize<StudioSettings>("{}");
        Check(!legacy.KeepTensorRtWarm, "Legacy settings enabled GPU warmup");
        legacy.KeepTensorRtWarm = true;
        var saved = System.Text.Json.JsonSerializer.Serialize(legacy.Copy());
        Check(System.Text.Json.JsonSerializer.Deserialize<StudioSettings>(saved).KeepTensorRtWarm, "Lost explicit GPU warmup");
        Console.WriteLine("TensorRT warmup opt-in and settings round trip passed");
    }

    private static void CheckImageSequence()
    {
        string folder = Directory.CreateTempSubdirectory("studio-sequence-").FullName;
        var vm = new MainViewModel();
        try
        {
            void Save(string name, int pixel)
            {
                using var mat = new Mat(8, 8, MatType.CV_16UC1, Scalar.All(pixel));
                // Uncompressed PNG keeps the file length fixed across pixel changes.
                Check(Cv2.ImWrite(Path.Combine(folder, name), mat,
                    new ImageEncodingParam(ImwriteFlags.PngCompression, 0)), "Write image");
            }
            Save("b.png", 500);
            Save("a.png", 400);
            vm.NewProject();
            var values = new YamlMappingNode { { "Target Count", "2" } };
            var call = new Operation { Driver = "Parallel Call", Name = "Images",
                ParametersRaw = new YamlMappingNode { { "value", values } } };
            vm.Operations.Add(call);
            var loaders = new List<Operation>();
            for (int i = 0; i < 2; i++)
            {
                var branch = new ProgramModel { Name = "Image" + i };
                var op = new Operation { Driver = "LoadImage", Name = "Read" + i,
                    ParametersRaw = new YamlMappingNode { { "value", new YamlMappingNode {
                        { "Type", "Directory" }, { "Directory", folder }, { "IM Out", i.ToString() } } } } };
                loaders.Add(op);
                branch.Operations.Add(op);
                vm.Programs.Add(branch);
                values.Add("Target" + (i + 1), new YamlMappingNode { { "Program", branch.Name },
                    { "IM Write Permission", new YamlMappingNode { { "IM" + i, "true" } } } });
            }
            int updates = 0;
            vm.ImageChanged += (_, _) => updates++;
            void Frame(int pixel, int index, int count, bool wrapped = false)
            {
                updates = 0;
                vm.RunAll();
                Check(call.State == OpState.Ok, "Load failed: " + vm.Status + call.ErrorMessage);
                Check(updates == 1, $"Expected one final image update, got {updates}");
                for (int i = 0; i < loaders.Count; i++)
                {
                    var output = vm.LastOpOutputs[loaders[i].Uuid];
                    Check(output.GetDouble("FileIndex") == index && output.GetDouble("FileCount") == count &&
                        Equals(output.Get("Looped"), wrapped), "Incorrect cursor");
                    Check(vm.Images.Get(i).At<ushort>(0, 0) == pixel, "Stale or incorrect pixels");
                }
            }
            Frame(400, 1, 2);
            Frame(500, 2, 2);
            Frame(400, 1, 2, true);
            Save("b.png", 600);
            File.SetLastWriteTimeUtc(Path.Combine(folder, "b.png"), DateTime.UtcNow.AddMinutes(1));
            var directoryStamp = Directory.GetLastWriteTimeUtc(folder);
            Frame(600, 2, 2);
            Save("c.png", 700);
            // Some shares expose the same directory timestamp across multiple writes.
            Directory.SetLastWriteTimeUtc(folder, directoryStamp);
            Frame(700, 3, 3);
            File.Delete(Path.Combine(folder, "a.png"));
            Directory.SetLastWriteTimeUtc(folder, directoryStamp);
            Frame(600, 1, 2, true);
            // A new file precedes the already prefetched c.png. It must be read first.
            Save("bb.png", 650);
            Directory.SetLastWriteTimeUtc(folder, directoryStamp);
            Frame(650, 2, 3);
            Frame(700, 3, 3);
            foreach (var op in loaders)
                ((YamlMappingNode)((YamlMappingNode)op.ParametersRaw)["value"]).Add("File Filter", "c*");
            Frame(700, 1, 1, true);
            // The single-file loop has queued c.png again on both branches.
            string path = Path.Combine(folder, "c.png");
            var stamp = File.GetLastWriteTimeUtc(path);
            long size = new FileInfo(path).Length;
            Thread.Sleep(200); // Allow speculative decoding to finish before overwriting.
            Save("c.png", 800);
            File.SetLastWriteTimeUtc(path, stamp);
            Check(new FileInfo(path).Length == size && File.GetLastWriteTimeUtc(path) == stamp,
                "Replacement must preserve length and timestamp");
            Frame(800, 1, 1, true);
            Console.WriteLine("Parallel directory sequence and single frame publication passed");
        }
        finally
        {
            vm.Dispose();
            Directory.Delete(folder, true);
        }
    }

    private static void CheckEngine()
    {
        CheckWorkerLifetime(false);
        CheckFaultCleanup();
        CheckPipeline(2);
        CheckPipeline(6);
        CheckPipeline(24);
        Run(1);
        Run(2);
        Run(6);
        Run(8);
        Run(9);
        Run(20);
        Run(25);
        Run(30);
        Run(30, legacyLimit: 1, keepImage: false);
        Run(30, legacyLimit: 30, waitForIo: true);
        Run(128);
        Run(30, conflict: true);
        Run(30, cancel: true);
        Run(129);
        Run(30, legacyLimit: -1);
    }

    private sealed class FaultProbe : IOperator, IDisposable
    {
        public string Driver => "TestParallelFault";
        public DeviceRuntime Runtime;
        public Mat Input;
        public Mat Image;
        public Mat ResultImage;
        public int Disposals;
        public void Dispose() => Disposals++;

        public bool Run(OpContext context, ParamBag parameters)
        {
            Runtime = context.DeviceRuntime;
            Input = context.Images.Get(0);
            int slot = parameters.Int("Slot");
            Image = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(slot));
            context.SetImage(slot, Image);
            if (slot == 1) context.Vars.Set("Bad output", BrokenSequence());
            ResultImage = Image.Clone();
            context.Vars.Set("Separate output", ResultImage);
            return true;
        }

        private static IEnumerable<int> BrokenSequence()
        {
            yield return 1;
            throw new InvalidDataException("Injected output error");
        }
    }

    private static void CheckFaultCleanup()
    {
        var probes = new System.Collections.Concurrent.ConcurrentBag<FaultProbe>();
        OperatorRegistry.RegisterFactory("TestParallelFault", () =>
        {
            var probe = new FaultProbe();
            probes.Add(probe);
            return probe;
        });
        var values = new YamlMappingNode { { "Target Count", "2" } };
        var call = new Operation { Driver = "Parallel Call", Name = "Fault",
            ParametersRaw = new YamlMappingNode { { "value", values } } };
        var programs = new List<ProgramModel>();
        for (int i = 1; i <= 2; i++)
        {
            var child = new ProgramModel { Name = "Fault" + i };
            child.Operations.Add(new Operation { Name = "Fail", Driver = "TestParallelFault",
                ParametersRaw = new YamlMappingNode { { "Slot", i.ToString() } } });
            programs.Add(child);
            values.Add("Target" + i, new YamlMappingNode { { "Program", child.Name },
                { "IM Read Permission", new YamlMappingNode { { "IM0", "true" } } },
                { "IM Write Permission", new YamlMappingNode { { "IM" + i, "true" } } } });
        }
        var engine = new ExecutionEngine();
        engine.ConfigurePrograms(programs);
        engine.Context.SetImage(0, new Mat(4, 4, MatType.CV_8UC1, Scalar.All(17)));
        try
        {
            for (int frame = 0; frame < 20; ++frame)
            {
                engine.Run([call], (_, _) => { });
                Check(call.State == OpState.Fail && call.ErrorMessage.Contains("Injected output error"),
                    "Original branch error lost: " + call.ErrorMessage);
                Check(probes.Count == 2 && probes.All(p => p.Runtime == engine.Context.DeviceRuntime &&
                    p.Disposals == 1 && p.Image.IsDisposed && p.Input.IsDisposed), "Branch resources leaked after an output error");
                Check(probes.All(p => p.ResultImage.IsDisposed), "Independent result after bad output was leaked");
                Check(engine.Context.Images.All.Count == 1 && engine.Context.Images.Get(0).At<byte>(0, 0) == 17,
                    "Failed batch replaced the parent input or published a partial image");
                probes.Clear();
            }
            Console.WriteLine("Both branches released operator instances and images on output errors");
        }
        finally { engine.Reset(); }
    }

    private static void CheckWorkerLifetime(bool waitForTimeout)
    {
        var threads = new Thread[4];
        var engine = new ExecutionEngine();
        bool stop = false;
        OperatorRegistry.Register(new Stage("TestWorkerLifetime", (index, _) =>
        {
            threads[index] = Thread.CurrentThread;
            if (stop && index == 0) engine.Stop();
        }));
        var values = new YamlMappingNode();
        var call = new Operation { Driver = "Parallel Call", Name = "Lifetime",
            ParametersRaw = new YamlMappingNode { { "value", values } } };
        var programs = new List<ProgramModel>();
        for (int i = 0; i < threads.Length; i++)
        {
            var program = new ProgramModel { Name = "Worker" + i };
            program.Operations.Add(new Operation { Name = "Record", Driver = "TestWorkerLifetime",
                ParametersRaw = new YamlMappingNode { { "Index", i.ToString() } } });
            programs.Add(program);
            values.Add("Target" + (i + 1), new YamlMappingNode { { "Program", program.Name } });
        }
        engine.ConfigurePrograms(programs);
        void Frame(int count)
        {
            values.Children["Target Count"] = new YamlScalarNode(count.ToString());
            engine.Run([call], (_, _) => { });
            if (!stop) Check(call.State == OpState.Ok, "Worker run failed: " + call.ErrorMessage);
        }
        try
        {
            Frame(4);
            var original = threads.ToArray();
            if (waitForTimeout)
            {
                Thread.Sleep(15000);
                Frame(4);
                Check(original.SequenceEqual(threads), "Workers retired too early");
                Thread.Sleep(17000);
                Check(original.All(t => t.IsAlive), "Reuse did not restart idle timeout");
                Check(SpinWait.SpinUntil(() => original.All(t => !t.IsAlive), 16000), "Idle workers leaked");
                Frame(4);
                Check(threads.All(t => t.IsAlive && !original.Contains(t)), "Workers did not restart");
                Console.WriteLine("30-second idle timeout, renewal and restart passed");
                return;
            }
            Frame(2);
            Check(original.Take(2).SequenceEqual(threads.Take(2)) && original.Skip(2).All(t => !t.IsAlive),
                "Shrinking should retire only unused workers");
            Frame(1);
            Check(threads[0] == Thread.CurrentThread && original.All(t => !t.IsAlive), "Inline worker leak");
            Frame(4);
            engine.Stop();
            Check(threads.All(t => !t.IsAlive), "Stop left idle workers");
            Frame(4);
            stop = true;
            Frame(4);
            Check(threads.All(t => !t.IsAlive), "Stop during execution left workers");
            stop = false;
            Frame(4);
            engine.Reset();
            Check(threads.All(t => !t.IsAlive), "Reset left workers");
            Console.WriteLine("Worker resize, stop, cancellation, restart and reset passed");
        }
        finally { engine.Reset(); }
    }

    private sealed class Stage(string driver, Action<int, CancellationToken> execute) : IOperator
    {
        public string Driver => driver;
        public bool Run(OpContext context, ParamBag parameters)
        {
            execute(parameters.Int("Index"), context.CancellationToken);
            return true;
        }
    }

    private static void CheckPipeline(int count)
    {
        using var captures = new CountdownEvent(count);
        using var firstDetection = new ManualResetEventSlim();
        using var detections = new CountdownEvent(count);
        var captured = new bool[count];
        var workers = new int[count];
        OperatorRegistry.Register(new Stage("TestCapture", (index, token) =>
        {
            int thread = Environment.CurrentManagedThreadId;
            Check(workers[index] == 0 || workers[index] == thread, "Branch worker was replaced");
            workers[index] = thread;
            Check(TaskScheduler.Current == TaskScheduler.Default, "Branch scheduler leaked to operator");
            captures.Signal();
            Check(captures.Wait(5000, token), "Captures queued in batches");
            // The last camera only returns once another branch is detecting.
            if (index == count - 1) Check(firstDetection.Wait(5000, token), "Cross-camera wait");
            captured[index] = true;
        }));
        OperatorRegistry.Register(new Stage("TestDetect", (index, token) =>
        {
            Check(captured[index], "Detection before local capture");
            firstDetection.Set();
            detections.Signal();
            Check(detections.Wait(5000, token), "Detections queued in batches");
        }));
        var values = new YamlMappingNode { { "Target Count", count.ToString() } };
        var programs = new List<ProgramModel>();
        for (int i = 0; i < count; i++)
        {
            var program = new ProgramModel { Name = "Camera" + i };
            foreach (string stage in new[] { "TestCapture", "TestDetect" })
                program.Operations.Add(new Operation { Name = stage, Driver = stage,
                    ParametersRaw = new YamlMappingNode { { "Index", i.ToString() } } });
            programs.Add(program);
            values.Add("Target" + (i + 1), new YamlMappingNode { { "Program", program.Name } });
        }
        var call = new Operation { Driver = "Parallel Call", Name = "Pipeline",
            ParametersRaw = new YamlMappingNode { { "value", values } } };
        var engine = new ExecutionEngine();
        engine.ConfigurePrograms(programs);
        try
        {
            for (int frame = 0; frame < 20; frame++)
            {
                captures.Reset();
                firstDetection.Reset();
                detections.Reset();
                Array.Clear(captured);
                engine.Run([call], (s, error) => { if (error) Console.WriteLine(s); });
                Check(call.State == OpState.Ok && detections.IsSet, "Pipeline failed: " + call.ErrorMessage);
            }
            Console.WriteLine($"Capture and detection overlap passed: {count} branches");
        }
        finally { engine.Reset(); }
    }

    private static void CheckCountButtons(ParameterNode count, int width, bool add)
    {
        var editor = new AiVisionStudio.Views.ParameterEditor { DataContext = count };
        editor.Background = (System.Windows.Media.Brush)editor.FindResource("Panel");
        editor.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        editor.Measure(new System.Windows.Size(width, double.PositiveInfinity));
        editor.Arrange(new System.Windows.Rect(0, 0, width, editor.DesiredSize.Height));
        editor.UpdateLayout();
        var panel = (System.Windows.Controls.DockPanel)editor.FindName("ParallelCount");
        var buttons = panel.Children.OfType<System.Windows.Controls.Button>().ToArray();
        Check(buttons.Length == 2 && panel.Visibility == System.Windows.Visibility.Visible, "Count buttons missing");
        foreach (var button in buttons)
        {
            Check(button.IsEnabled && button.Content is System.Windows.Shapes.Path { ActualWidth: >= 12, ActualHeight: >= 12 },
                "Count icon clipped");
        }
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, 48, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(editor);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = System.IO.File.Create(System.IO.Path.Combine(AppContext.BaseDirectory, $"count-{width}.png"));
        encoder.Save(stream);
        var command = add ? count.IncrementCommand : count.DecrementCommand;
        buttons.Single(b => b.Command == command).Command.Execute(null);
        editor.DataContext = null;
    }

    private static void Run(int count, int? legacyLimit = null, bool conflict = false, bool cancel = false,
        bool waitForIo = false, bool keepImage = true)
    {
        using var stop = new CancellationTokenSource();
        int limit = count;
        var probe = new Probe(cancel ? stop : null, waitForIo, keepImage);
        OperatorRegistry.Register(probe);
        var values = new YamlMappingNode { { "Target Count", count.ToString() } };
        if (legacyLimit.HasValue) values.Add("Max Concurrency", legacyLimit.ToString());
        var call = new Operation { Driver = "Parallel Call", Name = "Group",
            ParametersRaw = new YamlMappingNode { { "value", values } } };
        var programs = new List<ProgramModel>();
        for (int i = 1; i <= count; i++)
        {
            var child = new ProgramModel { Name = "P" + i };
            child.Operations.Add(new Operation { Name = "Probe", Driver = probe.Driver,
                ParametersRaw = new YamlMappingNode { { "Index", i.ToString() } } });
            programs.Add(child);
            var target = new YamlMappingNode { { "Program", child.Name },
                { "IM Read Permission", new YamlMappingNode { { "IM0", "true" } } } };
            if (i == 1 || conflict && i == count)
                target.Add("IM Write Permission", new YamlMappingNode { { "IM1", "true" } });
            values.Add("Target" + i, target);
        }
        var engine = new ExecutionEngine();
        engine.ConfigurePrograms(programs);
        engine.Context.Images.Set(0, new Mat(64, 64, MatType.CV_8UC1, Scalar.All(7)));
        try
        {
            engine.Run([call], (_, _) => { }, stop.Token);
            Console.WriteLine($"count={count}, limit={limit}, io={waitForIo}, started={probe.Started}, peak={probe.Peak}, time={call.ElapsedMs:F1} ms, {call.State} {call.ErrorMessage}");
            if (conflict || count > 128)
            {
                Check(probe.Started == 0 && call.State == OpState.Fail, "Invalid group started");
                return;
            }
            if (cancel)
            {
                Check(stop.IsCancellationRequested && probe.Started <= limit && !engine.Context.Images.Has(1), "Cancelled group committed");
                return;
            }
            Check(call.State == OpState.Ok && probe.Started == count, "Some branches failed");
            Check(probe.Peak <= limit, "Concurrency exceeded");
            if (!keepImage) Check(probe.PreviousInputs.Values.All(m => m.IsDisposed), "Read-only input retained");
            Check(engine.Context.Images.Get(0).At<byte>(0, 0) == 7 && engine.Context.Images.Get(1).At<byte>(0, 0) == 1, "IM isolation");
            var summary = engine.Context.OpOutputs[call.Uuid];
            Check(summary.GetDouble("Concurrency Limit") == limit, "Incorrect automatic limit");
            Check(summary.GetDouble("Peak Concurrency") >= probe.Peak &&
                summary.GetDouble("Peak Concurrency") <= summary.GetDouble("Concurrency Limit"), "Peak reporting");
            Check(call.RowSummary.Contains("峰值"), "Runtime summary");
            Mat last = null;
            for (int i = 1; i <= count; i++)
            {
                var group = (IReadOnlyDictionary<string, object>)summary.Get("Target" + i);
                var output = (IReadOnlyDictionary<string, object>)group["0-Probe"];
                Check(Equals(output["Index"], i), "Incorrect target order");
                if (keepImage)
                {
                    last = (Mat)output["Image"];
                    Check(last.At<byte>(0, 0) == i, "Output image released early");
                    var direct = (Mat)engine.Context.OpOutputs[programs[i - 1].Operations[0].Uuid].Get("Image");
                    direct.Set(0, 0, (byte)0);
                    Check(last.At<byte>(0, 0) == i, "Target snapshot shares pixels with direct output");
                }
            }
            if (count == 128)
            {
                values.Children["Target Count"] = new YamlScalarNode("2");
                engine.Run([call], (_, _) => { });
                Check(call.State == OpState.Ok && last.IsDisposed &&
                    engine.Context.OpOutputs[call.Uuid].Get("Target128") == null, "Stale batch after shrinking");
            }
        }
        finally { engine.Reset(); }
    }

    private sealed class Probe(CancellationTokenSource stop, bool waitForIo, bool keepImage) : IOperator
    {
        public string Driver => "TestParallelProbe";
        private int active;
        public int Started, Peak;
        public readonly Dictionary<int, Mat> PreviousInputs = new();
        public bool Run(OpContext ctx, ParamBag p)
        {
            lock (this) { Started++; Peak = Math.Max(Peak, ++active); }
            try
            {
                stop?.Cancel();
                int i = p.Int("Index");
                var image = ctx.Images.Get(0);
                image.Set(0, 0, (byte)i);
                if (i == 1) ctx.SetImage(1, image.Clone());
                if (waitForIo) Task.Delay(250, ctx.CancellationToken).GetAwaiter().GetResult();
                else Thread.Sleep(i % 2 == 0 ? 10 : 15);
                ctx.Vars.Set("Index", i);
                if (keepImage) ctx.Vars.Set("Image", image);
                else
                {
                    lock (this)
                    {
                        int worker = Environment.CurrentManagedThreadId;
                        Check(!PreviousInputs.TryGetValue(worker, out var previous) || previous.IsDisposed,
                            "Previous input outlived worker slot");
                        PreviousInputs[worker] = image;
                    }
                }
                return true;
            }
            finally { lock (this) active--; }
        }
    }
}

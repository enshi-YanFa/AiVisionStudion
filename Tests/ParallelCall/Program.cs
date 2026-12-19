using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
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
        CheckEngine();
    }

    private static void CheckEngine()
    {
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
        OperatorRegistry.Register(new Stage("TestCapture", (index, token) =>
        {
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
            engine.Run([call], (s, error) => { if (error) Console.WriteLine(s); });
            Check(call.State == OpState.Ok && detections.IsSet, "Pipeline failed: " + call.ErrorMessage);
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

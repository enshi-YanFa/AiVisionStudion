using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

// No device enumeration or network I/O. --minute uses the real dispatcher and five simulated Mono8 cameras.
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Console.Error.WriteLine(e.ExceptionObject);
        Task.Run(async () =>
        {
            await TestQueue();
            await TestFaults();
            await TestBatch();
            await TestBatch(expire: true);
        }).WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (var path in new[] { "Themes/Navy.xaml", "Views/ToolEditorResources.xaml" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri("/AiVisionStudio;component/" + path, UriKind.Relative) });
        TestSettings();
        TestExample(args.Contains("--minute"));
        string[] samples = null;
        if (args is ["--samples", var folder])
        {
            samples = Directory.GetFiles(folder, "*.bmp", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
            Check(samples.Length >= 5, "Need at least five BMP samples");
        }
        TestIndependent(args.Contains("--minute"), samples);
        if (args is ["--onnx", var model, var provider]) TestOnnx(model, provider);
        Console.WriteLine("FrameQueue tests passed.");
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    private static void Reject<T>(Action action, string contains) where T : Exception
    {
        try { action(); }
        catch (T ex) when (ex.Message.Contains(contains)) { return; }
        throw new InvalidOperationException("Expected rejection: " + contains);
    }

    private static DeviceProfile Camera(int index = 0) => new()
    {
        Name = "CCD" + (index + 1), SerialNumber = "SIM-" + index, ImageSlot = index,
        Protocol = index % 2 == 0 ? "海康 MVS" : DeviceProfile.OptProtocol,
        TriggerMode = "硬触发", FrameQueueEnabled = true
    };

    private static DeviceFrame Frame(ulong id, bool large = false, int index = 0)
    {
        long now = Stopwatch.GetTimestamp();
        return new DeviceFrame
        {
            Image = new Mat(large ? (index == 4 ? 1944 : 1024) : 4, large ? (index == 4 ? 2592 : 1280) : 4,
                MatType.CV_8UC1, Scalar.All(id % 251)),
            FrameId = id, DeviceTimestamp = 100 * id,
            Timing = new AcquisitionTiming(now, now, Stopwatch.GetTimestamp())
        };
    }

    private static async Task TestQueue()
    {
        var c = Camera();
        c.FrameQueueCapacity = 3;
        int warnings = 0;
        var q = new CameraFrameQueue(c, default, _ => { }, _ => warnings++);
        foreach (ulong id in new ulong[] { 65534, 65535, 1 }) q.Enqueue(Frame(id), Stopwatch.GetTimestamp());
        Check(q.Status() is { Peak: 3, Depth: 3, Warning: true } && warnings == 1, "High water mark");
        var overflow = Frame(2);
        Reject<IOException>(() => q.Enqueue(overflow, 0), "已满");
        Check(overflow.Image.IsDisposed, "Rejected frame leaked");
        foreach (ulong id in new ulong[] { 65534, 65535, 1 })
        {
            using var read = await q.ReadAsync(default);
            Check(read.FrameId == id && read.Image.At<byte>(0, 0) == id % 251, "FIFO overwrite");
        }
        var pending = q.ReadAsync(default);
        q.Drain();
        Check((await pending).IsCanceled && q.Status() is { Discarded: 1, Taken: 3, Stopped: true }, "Drain wakes reader");
        Check(warnings == 1, "Warning repeated");
        var exclusive = new CameraFrameQueue(c, default, _ => { }, null);
        exclusive.Enqueue(Frame(1), Stopwatch.GetTimestamp());
        exclusive.Enqueue(Frame(2), Stopwatch.GetTimestamp());
        using var one = await exclusive.ReadAsync(default, independent: true);
        Reject<InvalidOperationException>(() => exclusive.ReadAsync(default, independent: true).GetAwaiter().GetResult(), "重复取图");
        Check(exclusive.Status() is { Taken: 1, Depth: 1 }, "A loop consumed another part");
        exclusive.Drain();
        Console.WriteLine("FIFO, rollover, high-water alarm, ownership and blocked read passed.");
    }

    private static DeviceFrame WaitForStop(CancellationToken token)
    {
        token.WaitHandle.WaitOne();
        return DeviceFrame.Canceled();
    }

    private static async Task TestFaults()
    {
        foreach (var reason in new[] { "已满", "不连续", "重复", "过期", "等图", "断线", "启动失败", "空图像", "停止" })
        {
            using var runtime = new DeviceRuntime();
            using var stop = new CancellationTokenSource();
            DeviceProfile a = Camera(), b = Camera(1);
            a.FrameQueueCapacity = 2;
            if (reason == "过期") a.FrameQueueMaxAgeMs = 40;
            if (reason == "等图") a.FrameQueueReadTimeoutMs = 40;
            var images = new ConcurrentBag<Mat>();
            using var gate = new ManualResetEventSlim();
            int sent = 0;
            runtime.QueueSource = (device, prepare, token) =>
            {
                if (prepare) return new DeviceFrame { FailureMessage = reason == "启动失败" && device.Id == a.Id ? reason : null };
                if (device.Id == b.Id) return WaitForStop(token);
                gate.Wait(token);
                if (reason == "断线") throw new IOException("断线");
                if (reason == "空图像") return new DeviceFrame();
                if (reason == "等图" || sent == 1 && reason is "过期" or "停止") return WaitForStop(token);
                int id = ++sent;
                var frame = Frame((ulong)(reason == "不连续" ? id * 3 : reason == "重复" ? 7 : id));
                images.Add(frame.Image);
                return frame;
            };
            Task ready = runtime.StartFrameQueuesAsync([a, b], stop.Token, stop.Cancel, null);
            var session = runtime.FrameQueues;
            if (reason == "启动失败")
            {
                try { await ready; throw new Exception("Failure during preparation ignored"); }
                catch (OperationCanceledException) { }
            }
            else
            {
                await ready;
                var other = session.TryReadAsync(b, default);
                gate.Set();
                if (reason == "等图")
                {
                    try { await session.TryReadAsync(a, default); throw new Exception("Empty queue did not time out"); }
                    catch (TimeoutException) { }
                }
                if (reason == "停止")
                {
                    Check(SpinWait.SpinUntil(() => session.Snapshot()[0].Depth == 1, 2000), "Queue not ready");
                    stop.Cancel();
                }
                Check((await other.WaitAsync(TimeSpan.FromSeconds(3))).IsCanceled, "Sibling did not exit on " + reason);
            }
            await runtime.StopFrameQueuesAsync();
            await runtime.StopFrameQueuesAsync();
            var status = runtime.GetQueueStatus();
            Check(images.All(m => m.IsDisposed) && status.All(s => s.Depth == 0 && s.Stopped), "Leaked frame on " + reason);
            string expected = reason switch { "等图" => "取图超时", "重复" => "不连续", _ => reason };
            Check(reason == "停止" ? session.Error == null : session.Error?.Contains(expected) == true,
                $"Session error on {reason}: {session.Error}");
            if (reason == "不连续") Check(status[0].Missing == 2, "Missing count");
            Check(stop.IsCancellationRequested, "Did not cancel run");
        }
        Console.WriteLine("Overflow, missing/duplicate frames, age, timeout, disconnect, startup failure, empty and stop passed.");
    }

    private static async Task TestBatch(bool expire = false)
    {
        DeviceProfile[] cams = [Camera(), Camera(1)];
        if (expire) cams[0].FrameQueueMaxAgeMs = 200;
        var ctx = new OpContext { Devices = cams };
        using var runtime = ctx.DeviceRuntime;
        using var stop = new CancellationTokenSource();
        using var gate = new ManualResetEventSlim();
        var input = new YamlMappingNode();
        int[] calls = new int[2];
        foreach (var c in cams)
            input.Add("Channel " + c.ImageSlot, new YamlMappingNode { { "Enable", "true" }, { "Sensor", c.Name }, { "IM Out", c.ImageSlot.ToString() } });
        runtime.QueueSource = (d, prepare, token) =>
        {
            if (prepare) return new DeviceFrame();
            if (++calls[d.ImageSlot] > 1) return WaitForStop(token);
            if (d.ImageSlot == 1) gate.Wait(token);
            return Frame((ulong)(100 + d.ImageSlot));
        };
        await runtime.StartFrameQueuesAsync(cams, stop.Token, stop.Cancel, null);
        var task = Task.Run(() => new NativeCaptureOp().Run(ctx, ParamBag.FromYaml(input)));
        Check(SpinWait.SpinUntil(() => runtime.FrameQueues?.Taken == 1, 3000), "First channel waiting");
        Check(!task.IsCompleted && !ctx.Images.Has(0), "Partial batch was published");
        if (expire)
        {
            await Task.Delay(250);
            gate.Set();
            try { await task; throw new Exception("Stale batch published"); }
            catch (TimeoutException ex) when (ex.Message.Contains("过期")) { }
            Check(stop.IsCancellationRequested && runtime.FrameQueues.Error.Contains("过期") &&
                ctx.Images.All.Count == 0 && ctx.Vars.All.Count == 0 && ctx.InputSourceLabels.Count == 0,
                "Partial batch or stale output remained after timeout");
            await runtime.StopFrameQueuesAsync();
            ctx.Images.Dispose();
            Console.WriteLine("Already dequeued image expired while waiting for the other channel. No partial output.");
            return;
        }
        gate.Set();
        Check(await task, "Multi-channel capture failed");
        foreach (var c in cams)
        {
            var output = (Dictionary<string, object>)ctx.Vars.Get("Channel " + c.ImageSlot);
            Check((ulong)output["FrameID"] == (ulong)(100 + c.ImageSlot) && (int)output["QueueCount"] == 0 &&
                (double)output["CameraPrepareMs"] >= 0 && ctx.Images.Has(c.ImageSlot), "Channel metadata");
        }
        await runtime.StopFrameQueuesAsync();
        ctx.Images.Dispose();
        Console.WriteLine("Multi-channel acquisition and atomic handoff passed.");
    }

    private static void TestSettings()
    {
        var legacy = JsonSerializer.Deserialize<DeviceProfile>("{}");
        Check(!legacy.FrameQueueEnabled && legacy.FrameQueueCapacity == 8, "Legacy queue auto-enabled");
        var c = Camera();
        c.TriggerMode = "软触发";
        Reject<ArgumentException>(c.Validate, "硬触发");
        c.TriggerMode = "硬触发";
        c.FrameQueueCapacity = 0;
        Reject<ArgumentException>(c.Validate, "容量");
        c.FrameQueueCapacity = 4;
        c.FrameQueueWarningDepth = 5;
        Reject<ArgumentException>(c.Validate, "预警");
        c.FrameQueueWarningDepth = 2;
        c.FrameQueueReadTimeoutMs = 470;
        c.FrameQueueMaxAgeMs = 250;
        c.Validate();
        var vm = new MainViewModel { UseNativeKernel = false };
        try
        {
            vm.ApplyDevices([c, Camera(1)]);
            vm.AddDeviceOperation(c);
            var config = new DeviceConfigWindow(vm);
            config.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var option = (CheckBox)config.FindName("_frameQueueEnabled");
            Check(option.IsChecked == true, "Queue checkbox");
            option.SetCurrentValue(CheckBox.IsCheckedProperty, false);
            Check(!config.Devices[0].FrameQueueEnabled && vm.ReadDevices()[0].FrameQueueEnabled, "Queue editor changed saved project");
            config.Close();
            var parsed = ProjectFile.Parse(ProjectFile.Serialize(vm.Programs));
            var saved = NativeDeviceConfiguration.Read(parsed.First().Root)[0];
            Check(saved.FrameQueueEnabled && saved.FrameQueueCapacity == 4 && saved.FrameQueueWarningDepth == 2 &&
                saved.FrameQueueMaxAgeMs == 250 && saved.FrameQueueReadTimeoutMs == 470, "Queue project round trip");
            var field = vm.AllParameterNodes.Single(n => n.Name == "AcquisitionMode");
            Check(field.Value == "跟随设备" && field.Options.Count == 3, "Queue options missing");
            Check(vm.PlanFrameQueues(vm.ReadDevices()).Length == 1, "Unreferenced camera started");
            field.SelectedOption = field.Options.Single(o => o.Value == "直接采集");
            Check(vm.PlanFrameQueues(vm.ReadDevices()).Length == 0, "Direct override");
            field.SelectedOption = field.Options.Single(o => o.Value == "队列取图");
            Check(vm.PlanFrameQueues(vm.ReadDevices()).Length == 1, "Queue override");
            vm.Params.Single(p => p.Name == "BurstCount").Value = "2";
            Reject<ArgumentException>(() => vm.PlanFrameQueues(vm.ReadDevices()), "队列取图不支持连拍");
            vm.Params.Single(p => p.Name == "BurstCount").Value = "1";
            vm.SelectedOperation.Breakpoint = true;
            Reject<InvalidOperationException>(() => vm.PlanFrameQueues(vm.ReadDevices()), "断点");
            vm.SelectedOperation.Breakpoint = false;
            vm.UseNativeKernel = true;
            Reject<InvalidOperationException>(() => vm.PlanFrameQueues(vm.ReadDevices()), "自有源码内核");
            vm.UseNativeKernel = false;
            vm.AddDeviceOperation(c);
            Reject<ArgumentException>(() => vm.PlanFrameQueues(vm.ReadDevices()), "取图入口");
        }
        finally { vm.Dispose(); }
        Console.WriteLine("WPF configuration, validation, selectors, project round trip and duplicate guards passed.");
    }

    private static void TestExample(bool minute)
    {
        var vm = new MainViewModel(Path.Combine(AppContext.BaseDirectory, "TestSettings")) { UseNativeKernel = false };
        try
        {
            vm.OpenProject(Path.Combine(AppContext.BaseDirectory, "QueueExample.aivs"));
            vm.SelectedOperation = vm.Operations.Single();
            var mode = vm.AllParameterNodes.Single(n => n.Name == "Independent Queues");
            Check(mode.BoolValue, "Sample should use independent queues");
            mode.BoolValue = false;
            var plan = vm.PlanFrameQueues(vm.ReadDevices()).OrderBy(d => d.ImageSlot).ToArray();
            Check(plan.Length == 5 && plan.All(x => x.FrameQueueEnabled), "Five-camera sample preflight");
            Check(vm.IndependentQueueCall(vm.ReadDevices(), plan) == null, "Batch mode not restored");
            for (int round = 0; round < 2; round++)
            {
                int total = minute && round == 1 ? 400 : 5;
                int[] sequence = new int[plan.Length];
                long offset = round == 0 ? 100 : 10000;
                int completed = 0;
                var clock = Stopwatch.StartNew();
                long start = 0;
                using var ready = new Barrier(plan.Length, _ => Interlocked.Exchange(ref start, clock.ElapsedMilliseconds));
                vm.DeviceRuntime.QueueSource = (device, prepare, token) =>
                {
                    if (prepare)
                    {
                        ready.SignalAndWait(token);
                        return new DeviceFrame();
                    }
                    int i = device.ImageSlot;
                    int n = ++sequence[i];
                    if (n > total) return WaitForStop(token);
                    long due = Interlocked.Read(ref start) + (total == 400 ? 150L * n : 0);
                    while (clock.ElapsedMilliseconds < due)
                        if (token.WaitHandle.WaitOne((int)Math.Max(1, due - clock.ElapsedMilliseconds))) return DeviceFrame.Canceled();
                    return Frame((ulong)(offset + i * 1000 + n), total == 400, i);
                };
                string error = null;
                void OnCompleted(object _, EventArgs e)
                {
                    if (e is ImageUpdateEventArgs) { error = "Queued intermediate display"; vm.StopCommand.Execute(null); return; }
                    completed++;
                    foreach (var d in plan)
                    {
                        var op = vm.Programs.Single(p => p.Name == d.Name).Operations.Single();
                        var expected = (ulong)(offset + d.ImageSlot * 1000 + completed);
                        if (op.State != OpState.Ok || vm.Images.Get(d.ImageSlot)?.At<byte>(0, 0) != expected % 251 ||
                            !vm.LastOpOutputs.TryGetValue(op.Uuid, out var output) ||
                            !Equals(output.Get("FrameID"), expected) || !Equals(output.Get("DeviceTimestamp"), expected * 100) ||
                            output.GetDouble("QueueWaitMs", -1) < 0 || output.GetDouble("FrameAgeMs", -1) < 0)
                            error = $"{d.Name} frame {expected}, {vm.Status}, {op.ErrorMessage}";
                    }
                    if (completed >= total || error != null) vm.StopCommand.Execute(null);
                }
                vm.ImageChanged += OnCompleted;
                Pump(vm, total == 400 ? 90 : 10);
                vm.ImageChanged -= OnCompleted;
                var status = vm.DeviceRuntime.GetQueueStatus();
                Check(error == null && completed == total && status.Length == 5 &&
                    status.All(q => q.Error == null && q.Stopped && q.Received == total && q.Taken == total && q.Discarded == 0),
                    $"{completed}/{total} {vm.Status} {error}\n" + string.Join("\n", status.Select(s => s.Description)));
                Console.WriteLine($"5 parallel cameras × {total} simulated images, {clock.Elapsed.TotalSeconds:F2} s, peak depths " +
                    string.Join(",", status.Select(s => s.Peak)) + ", FIFO and pixel identity passed.");
            }
            int published = 0, issued = 0;
            vm.ImageChanged += (_, e) => { if (e is not ImageUpdateEventArgs) published++; };
            vm.DeviceRuntime.QueueSource = (d, prep, token) => prep ? new DeviceFrame() :
                d.ImageSlot == 0 && ++issued == 1 ? Frame(4444) : WaitForStop(token);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) =>
            {
                if (vm.DeviceRuntime.FrameQueues?.Taken == 1) vm.StopCommand.Execute(null);
            };
            timer.Start();
            try { Pump(vm, 10); }
            finally { timer.Stop(); }
            Check(published == 0 && vm.DeviceRuntime.GetQueueStatus().Sum(s => s.Taken) == 1 &&
                vm.DeviceRuntime.GetQueueStatus().All(s => s.Stopped && s.Error == null),
                "Stopping a partial batch emitted a completed inspection");
            vm.DeviceRuntime.QueueSource = (d, prep, token) => prep ? new DeviceFrame() :
                d.ImageSlot == 2 ? throw new IOException("injected DMA failure") : WaitForStop(token);
            Pump(vm, 10);
            Check(!vm.IsCycling && vm.Status.Contains("injected DMA failure") && vm.DeviceRuntime.FrameQueues == null, "Error invisible: " + vm.Status);
            Check(published == 0, "Failed queue published a completed inspection");
            Console.WriteLine("Continuous cycle fault propagation and cleanup passed.");
        }
        finally { vm.Dispose(); }
    }

    // Files are distributed across five simulated streams only for transport verification.
    // Neither the filenames nor matching sequence numbers imply a real product association.
    private sealed record Replay(string[] Files)
    {
        public Mat Read(int index, int sequence) => Cv2.ImDecode(
            File.ReadAllBytes(Files[5 * (sequence - 1) + index]), ImreadModes.Unchanged);

        public bool Matches(Mat image, int index, int sequence)
        {
            using var source = Read(index, sequence);
            return image != null && image.Size() == source.Size() && image.Type() == source.Type() &&
                Cv2.Norm(image, source, NormTypes.INF) == 0;
        }
    }

    private sealed class Probe : IOperator
    {
        public string Driver => "FrameQueueProbe";
        public int[] Counts { get; } = new int[5];
        public int FailAt { get; set; } = -1;
        public Replay Samples { get; set; }
        public bool Run(OpContext ctx, ParamBag p)
        {
            int i = p.Int("Index");
            int n = Interlocked.Increment(ref Counts[i]);
            ulong expected = (ulong)(i * 1000 + n);
            if (i == 1 && n == FailAt) throw new IOException("injected operator failure");
            var image = ctx.Images.Get(i);
            Check((Samples?.Matches(image, i, n) ?? (image?.At<byte>(0, 0) == expected % 251)) &&
                ctx.OpOutputs.Values.Any(v => Equals(v.Get("FrameID"), expected)), $"Probe {i}: expected frame {n}");
            ctx.Vars.Set("Checked", expected);
            // A completed negative decision must not stop the remaining inputs.
            ctx.Vars.Set("Result", n % 3 != 0);
            return true;
        }
    }

    private static void TestIndependent(bool minute, string[] samples)
    {
        var vm = new MainViewModel(Path.Combine(AppContext.BaseDirectory, "TestSettings")) { UseNativeKernel = false };
        try { ExerciseIndependent(vm, minute, samples); }
        finally { vm.Dispose(); }
    }

    private static void ExerciseIndependent(MainViewModel vm, bool minute, string[] samples)
    {
        vm.OpenProject(Path.Combine(AppContext.BaseDirectory, "QueueExample.aivs"));
        var plan = vm.PlanFrameQueues(vm.ReadDevices()).OrderBy(d => d.ImageSlot).ToArray();
        Check(vm.IndependentQueueCall(vm.ReadDevices(), plan) == vm.Operations.Single().Uuid, "Independent mode missing");
        var probe = new Probe();
        OperatorRegistry.Register(probe);
        var programs = plan.Select(d => vm.Programs.Single(p => p.Name == d.Name)).ToArray();
        for (int i = 0; i < plan.Length; ++i)
            programs[i].Operations.Add(new Operation { Name = "检查帧号", Driver = probe.Driver,
                ParametersRaw = new YamlMappingNode { { "Index", i.ToString() } } });

        for (int round = 0; round < 2; ++round)
        {
            probe.Samples = round == 1 && samples != null ? new Replay(samples) : null;
            int total = round == 0 ? 5 : samples != null ? samples.Length / 5 : minute ? 400 : 7;
            bool paced = round == 1 && (minute || samples != null);
            Array.Clear(probe.Counts);
            int[] sent = new int[5], displayed = new int[5];
            var clock = Stopwatch.StartNew();
            using var delayed = new ManualResetEventSlim();
            long start = 0;
            using var ready = new Barrier(plan.Length, _ => Interlocked.Exchange(ref start, clock.ElapsedMilliseconds));
            vm.DeviceRuntime.QueueSource = (d, prepare, token) =>
            {
                if (prepare)
                {
                    ready.SignalAndWait(token);
                    return new DeviceFrame();
                }
                int i = d.ImageSlot, n = ++sent[i];
                if (n > total) return WaitForStop(token);
                if (i == 4 && round == 0) delayed.Wait(token);
                if (paced)
                {
                    long due = Interlocked.Read(ref start) + 150L * n + i * 22;
                    while (clock.ElapsedMilliseconds < due)
                        if (token.WaitHandle.WaitOne((int)Math.Max(1, due - clock.ElapsedMilliseconds))) return DeviceFrame.Canceled();
                }
                ulong id = (ulong)(i * 1000 + n);
                if (probe.Samples == null) return Frame(id, paced, i);
                return new DeviceFrame { Image = probe.Samples.Read(i, n), FrameId = id, DeviceTimestamp = id * 100 };
            };
            string error = null;
            void Preview(object sender, EventArgs e)
            {
                if (e is not ImageUpdateEventArgs update) { error = "Published a false whole-part result"; vm.StopCommand.Execute(null); return; }
                int i = update.Slot;
                if (update.IsCleared)
                {
                    if (vm.Images.Has(i) || displayed[i] != 0) error = $"Stale IM{i} at restart";
                    return;
                }
                var ops = programs[i].Operations;
                if (!vm.LastOpOutputs.TryGetValue(ops[0].Uuid, out var image) ||
                    image.Get("FrameID") is not ulong id || !vm.LastOpOutputs.TryGetValue(ops[1].Uuid, out var output) ||
                    !Equals(output.Get("Checked"), id) || !vm.GetImageSourceLabel(i).Contains($"帧 {id} ·") ||
                    !(probe.Samples?.Matches(vm.Images.Get(i), i, (int)id - 1000 * i) ?? (vm.Images.Get(i)?.At<byte>(0, 0) == id % 251)) ||
                    id <= (ulong)(1000 * i + displayed[i]))
                    error = $"Inconsistent branch {i} display";
                else displayed[i] = (int)id - i * 1000;
                if (round == 0 && displayed.Take(4).All(n => n == total)) delayed.Set();
                if (displayed.All(n => n == total) || error != null) vm.StopCommand.Execute(null);
            }
            vm.ImageChanged += Preview;
            Pump(vm, paced ? 30 + total / 5 : 10);
            vm.ImageChanged -= Preview;
            var statuses = vm.DeviceRuntime.GetQueueStatus();
            Check(error == null && probe.Counts.All(n => n == total) && statuses.Length == 5 &&
                statuses.All(s => s.Stopped && s.Error == null && s.Processed == total && s.Taken == total &&
                    s.Discarded == 0 && s.Missing == 0 && s.MaxLatencyMs >= s.LastLatencyMs),
                $"Independent {total}: {error} {vm.Status}\n" + string.Join("\n", statuses.Select(s => s.Description)));
            Console.WriteLine($"Independent 5 × {total} simulated images, {clock.Elapsed.TotalSeconds:F2}s, peak depths " +
                string.Join(",", statuses.Select(s => s.Peak)) + $", max receive to probe {statuses.Max(s => s.MaxLatencyMs):F2} ms.");
            if (probe.Samples != null)
                Console.WriteLine($"{total * 5} decoded BMP files passed exact pixel, size, type and frame-ID checks.");
        }
        probe.Samples = null;
        Array.Clear(probe.Counts);
        probe.FailAt = 1;
        int delivered = 0;
        vm.DeviceRuntime.QueueSource = (d, prepare, token) => prepare ? new DeviceFrame() :
            d.ImageSlot == 1 && ++delivered == 1 ? Frame(1001) : WaitForStop(token);
        Pump(vm, 10);
        Check(!vm.IsCycling && vm.DeviceRuntime.FrameQueues == null && vm.Status.Contains("injected operator failure"),
            "Branch failure was not surfaced: " + vm.Status);
        Check(vm.DeviceRuntime.GetQueueStatus().All(s => s.Stopped && s.Processed == 0), "Incomplete branch counted");
        Console.WriteLine("Independent delay, restart, preview isolation and operator failure passed.");
        int opens = 0;
        vm.DeviceRuntime.QueueSource = (_, _, _) =>
        {
            Interlocked.Increment(ref opens);
            throw new Exception("Model preflight opened a stream");
        };
        programs[4].Operations.Add(Segmentation(4, Path.Combine(AppContext.BaseDirectory, Guid.NewGuid() + ".onnx"), "CPU"));
        Pump(vm, 10);
        Check(opens == 0 && vm.DeviceRuntime.FrameQueues == null && vm.Status.Contains("预热失败"),
            "Unavailable model must fail before opening any camera: " + vm.Status);
        Console.WriteLine("Missing ONNX model failed before opening any stream.");
    }

    private static Operation Segmentation(int i, string file, string provider) => new()
    {
        Name = "分割 " + (i + 1), Driver = "ONNX Segmentation",
        ParametersRaw = new YamlMappingNode { { "value", new YamlMappingNode {
            { "IM In", i.ToString() }, { "IM Out", (i + 5).ToString() },
            { "Model File", file }, { "Inference Device", provider } } } }
    };

    // Optional smoke test. Use one local model in five isolated sessions, with no live camera or PLC.
    private static void TestOnnx(string model, string provider)
    {
        const int total = 6;
        var vm = new MainViewModel(Path.Combine(AppContext.BaseDirectory, "TestSettings")) { UseNativeKernel = false };
        try
        {
            vm.OpenProject(Path.Combine(AppContext.BaseDirectory, "QueueExample.aivs"));
            vm.SelectedOperation = null;
            var main = vm.Operations.Single();
            var parameters = (YamlMappingNode)((YamlMappingNode)main.ParametersRaw)["value"];
            var programs = Enumerable.Range(1, 5).Select(i => vm.Programs.Single(p => p.Name == "CCD" + i)).ToArray();
            var sessions = new SealInferenceSession[5];
            for (int i = 0; i < 5; i++)
            {
                var branch = (YamlMappingNode)parameters["Target" + (i + 1)];
                ((YamlMappingNode)branch["IM Write Permission"]).Add("IM" + (i + 5), "true");
                var op = Segmentation(i, Path.GetFullPath(model), provider);
                programs[i].Operations.Add(op);
                var scope = new OpContext();
                scope.UseParallelModelScope(vm.HmiContext, main.Uuid, i + 1);
                sessions[i] = OnnxSegmentationOp.SessionFor(scope, op.Uuid);
            }
            var watch = Stopwatch.StartNew();
            long start = 0;
            using var ready = new Barrier(5, _ => Interlocked.Exchange(ref start, watch.ElapsedMilliseconds));
            int[] sent = new int[5], displayed = new int[5];
            vm.DeviceRuntime.QueueSource = (d, prepare, token) =>
            {
                int i = d.ImageSlot;
                if (prepare)
                {
                    Check(sessions[i].ModelLoads == 1 && sessions[i].LastInferenceMs > 0, "Camera armed before warmup");
                    ready.SignalAndWait(token);
                    return new DeviceFrame();
                }
                int n = ++sent[i];
                if (n > total) return WaitForStop(token);
                long due = Interlocked.Read(ref start) + n * 150L;
                while (watch.ElapsedMilliseconds < due)
                    if (token.WaitHandle.WaitOne((int)Math.Max(1, due - watch.ElapsedMilliseconds))) return DeviceFrame.Canceled();
                return Frame((ulong)(1000 * i + n), true, i);
            };
            vm.ImageChanged += (_, e) =>
            {
                if (e is not ImageUpdateEventArgs { Slot: >= 5, IsCleared: false } update) return;
                int i = update.Slot - 5;
                var ops = programs[i].Operations;
                ulong id = (ulong)vm.LastOpOutputs[ops[0].Uuid].Get("FrameID");
                var output = vm.LastOpOutputs[ops[1].Uuid];
                Check(output.Get("InspectionCompleted") is true && Equals(output.Get("Provider"), provider.ToUpperInvariant()) &&
                    output.Get("Image") is Mat marked && !marked.IsDisposed && marked.Size() == vm.Images.Get(i).Size() &&
                    vm.Images.Get(i).At<byte>(0, 0) == id % 251 && Cv2.Norm(marked, vm.Images.Get(i + 5), NormTypes.INF) == 0,
                    "Preview and inference mismatch: " + i);
                displayed[i] = (int)id - 1000 * i;
                if (displayed.All(n => n == total)) vm.StopCommand.Execute(null);
            };
            Pump(vm, 300);
            var stats = vm.DeviceRuntime.GetQueueStatus();
            Check(stats.Length == 5 && displayed.All(n => n == total) && sessions.All(s => s.ModelLoads == 1) &&
                stats.All(q => q.Error == null && q.Discarded == 0 && q.Processed == total), "ONNX failed: " + vm.Status);
            Console.WriteLine($"ONNX {provider}: 5 × {total}, simulated 150 ms interval, ready in {start} ms, " +
                $"start to last preview {watch.ElapsedMilliseconds - start} ms, one model load per branch.");
            foreach (var q in stats)
                Console.WriteLine($"{q.Name}: {q.Processed} processed, peak {q.Peak}, last/max receive-to-end {q.LastLatencyMs:F1}/{q.MaxLatencyMs:F1} ms");
        }
        finally { vm.Dispose(); }
    }

    private static void Pump(MainViewModel vm, int seconds)
    {
        var frame = new DispatcherFrame();
        var watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        bool timedOut = false;
        watchdog.Tick += (_, _) => { timedOut = true; vm.StopCommand.Execute(null); };
        watchdog.Start();
        var cycle = Dispatcher.CurrentDispatcher.InvokeAsync(async () =>
        {
            try { await vm.RunContinuouslyAsync(); }
            finally { frame.Continue = false; }
        }).Task.Unwrap();
        Dispatcher.PushFrame(frame);
        watchdog.Stop();
        cycle.GetAwaiter().GetResult();
        Check(!timedOut, "Cycle stuck: " + vm.Status);
    }
}

using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;
#if OPT_SCICAM
using SciCamera.Net;
using Pixel = SciCamera.Net.SciCam.SciCamPixelType;
#endif

// dotnet run --project Tests/OptCamera [-- <serial> [<second-serial>]]
// Without a serial this never opens a physical camera.
internal static class Program
{
    private static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    [STAThread]
    private static void Main(string[] args)
    {
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        if (args is ["--verify-hik", var serial])
        {
            HikVerification.Run(serial);
            return;
        }
        var app = new System.Windows.Application();
        foreach (var path in new[] { "Themes/Navy.xaml", "Views/ToolEditorResources.xaml" })
            app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                { Source = new Uri("/AiVisionStudio;component/" + path, UriKind.Relative) });

        if (args is ["--surface"])
        {
            SurfaceTest.Run();
            return;
        }

        var device = new DeviceProfile
        {
            Name = "奥普特1", Protocol = DeviceProfile.OptProtocol, ImageSlot = 3,
            SerialNumber = args.Length == 0 ? Guid.NewGuid().ToString("N") : args[0],
            TriggerMode = "软触发"
        };
        Check(args.Length <= 2 && !args.Any(string.IsNullOrWhiteSpace), "Pass one or two camera serials");
        device.Validate();
        var vm = new MainViewModel();
        vm.NewProject();
        TestFrameMean(device);
        TestMultiCamera(vm);
        TestCleanup();
        TestStandby();
        TestNetwork();
        Task.Run(TestLinkRecovery).GetAwaiter().GetResult();
        vm.ApplyDevices([device]);
        var window = new DeviceConfigWindow(vm);
        window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        var list = (System.Windows.Controls.ListBox)window.FindName("_list");
        Check(list.Items.Count == 1, $"Bound devices: {list.Items.Count}, draft: {window.Devices.Count}");
        list.SelectedIndex = 0;
        Check(window.CatalogGroups.Single(g => g.Name == "相机").Entries.Any(e => e.Protocol == device.Protocol), "Camera catalog");
        Check(((System.Windows.Controls.GroupBox)window.FindName("AreaCameraSection")).Visibility == System.Windows.Visibility.Visible, "Area camera editor");
        Check(((System.Windows.Controls.Button)window.FindName("_searchCameras")).Content.ToString().Contains("奥普特"), "Search button");
        Check(((System.Windows.Controls.StackPanel)window.FindName("OptNetworkSection")).Visibility == System.Windows.Visibility.Visible, "OPT network editor");
        var strobe = (System.Windows.Controls.GroupBox)window.FindName("HikStrobeSection");
        Check(strobe.Visibility == System.Windows.Visibility.Collapsed, "Hik strobe shown for OPT");
        window.Devices[0].Protocol = "海康 MVS";
        window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Check(strobe.Visibility == System.Windows.Visibility.Visible &&
            ((System.Windows.Controls.StackPanel)window.FindName("OptNetworkSection")).Visibility == System.Windows.Visibility.Collapsed &&
            ((System.Windows.Controls.Button)window.FindName("_searchCameras")).Content.ToString().Contains("海康"), "Hik camera editor");
        window.Close();
        vm.AddDeviceOperation(device);
        var program = ProjectFile.Parse(ProjectFile.Serialize(vm.Programs)).First();
        vm.Dispose();
        var op = program.Operations.Single();
        var parameters = ParamBag.FromYaml((YamlNode)op.ParametersRaw);
        var devices = NativeDeviceConfiguration.Read(program.Root);
        var saved = DeviceAcquireOp.CaptureProfile(devices, parameters);
        Check(op.Driver == "ES Device Acquire" && saved.SerialNumber == device.SerialNumber &&
            saved.Protocol == device.Protocol && saved.TriggerMode == "软触发" && parameters.Int("IM Out") == 3, "Project round trip");
        var overrides = ParamBag.FromYaml(new YamlMappingNode
        {
            { "Channel 0", new YamlMappingNode {
                { "Sensor", device.Name }, { "Enable", "true" }, { "IM Out", "4" },
                { "Exposure", new YamlMappingNode { { "Enable", "true" }, { "Value", "1200" } } },
                { "Gain", new YamlMappingNode { { "Enable", "true" }, { "Value", "3" } } }
            } }
        });
        var channel = NativeCaptureOp.CaptureProfiles(devices, overrides).Single();
        Check(channel.ExposureUs == 1200 && channel.Gain == 3 && devices.Single().ExposureUs == 0, "Channel overrides");
        var context = new OpContext { Devices = devices, CancellationToken = new CancellationToken(true) };
        using var runtime = context.DeviceRuntime;
        using var images = context.Images;
        context.SetImage(3, new Mat(1, 1, MatType.CV_8UC1));
        var acquire = new DeviceAcquireOp();
        Check(!acquire.Run(context, parameters) && images.Get(3) == null, "Canceled acquisition left a stale frame");
        Console.WriteLine("Editor, project, acquisition routing and cancellation passed.");
#if OPT_SCICAM
        var cameras = OptCameraSession.Enumerate();
        Console.WriteLine($"OPT GigE/USB3 count: {cameras.Count}");
        TestPixels();
        context.CancellationToken = default;
        if (args.Length == 0)
        {
            try { acquire.Run(context, parameters); throw new Exception("Missing camera accepted"); }
            catch (DeviceDisconnectedException ex) when (ex.Message.Contains(device.SerialNumber)) { }
            Check(images.Get(3) == null, "Published missing camera");
            Check(runtime.OptStatus(saved).State == "已离线", "Missing camera not marked offline");
            Check(runtime.InterruptedDevices(devices, (_, _) => { }).Single().Id == saved.Id, "Disconnect not reported");
            Check(runtime.OfflineDevices().Single().Id == saved.Id, "Offline camera not watched");
            runtime.Stop(saved.Id);
            Check(runtime.OfflineDevices().Length == 0 && runtime.OptSummary().Summary == "", "Manual disconnect must stop automatic retries");
            Console.WriteLine("Missing camera, recovery queue and manual disconnect passed.");
            return;
        }

        Check(runtime.ConnectAreaCameraAsync(saved, default).GetAwaiter().GetResult(), "Open failed");
        if (args.Length == 2)
        {
            var second = saved.Copy();
            second.Name = "奥普特2";
            second.Id = Guid.NewGuid().ToString("N");
            second.SerialNumber = args[1];
            Check(runtime.ConnectAreaCameraAsync(second, default).GetAwaiter().GetResult(), "Second open failed");
            void Grab(DeviceProfile profile)
            {
                using var frame = DeviceService.AcquireAsync(profile, "", default, runtime).GetAwaiter().GetResult();
                Check(frame.Image?.Empty() == false, $"Missing frame: {profile.Name}");
            }
            Parallel.Invoke(() => Grab(saved), () => Grab(second));
            runtime.Stop(second.Id);
            Check(!runtime.IsConnected(second) && runtime.IsConnected(saved), "Disconnect affected another camera");
        }
        foreach (var mode in new[] { "软触发", "连续" })
        {
            devices.Single().TriggerMode = mode;
            for (int i = 0; i < 3; i++)
            {
                Check(acquire.Run(context, parameters), mode);
                var image = images.Get(3);
                Check(image != null && !image.Empty(), "Empty IM3");
                Console.WriteLine($"{mode} IM3 {image.Width}x{image.Height} {image.Type()}");
            }
        }
        runtime.Stop(saved.Id);
        Check(!runtime.IsConnected(saved), "Disconnect failed");
#else
        Console.WriteLine("Built without OPT SDK. SDK tests skipped.");
#endif
    }

    private static void TestNetwork()
    {
        static uint Ip(string address) => BitConverter.ToUInt32(System.Net.IPAddress.Parse(address).GetAddressBytes());
        var mask = Ip("255.255.255.0");
        var network = new OptNetwork(Ip("192.168.2.12"), mask, Ip("192.168.2.3"), mask);
        Check(network.Address == "192.168.2.12" && !network.Mismatch, "GigE address byte order");
        Check((network with { AdapterIp = Ip("192.168.3.10") }).Mismatch, "Mismatched subnet");
        Check(OptNetwork.PacketSize(0, 1500, 9000, 576, 9000, 8) == 1496, "MTU alignment");
        Check(OptNetwork.PacketSize(0, 9000, 1500, 576, 9000, 4) == 1500, "Do not enable jumbo automatically");
        Check(OptNetwork.PacketSize(-1, 1500, 9000, 576, 9000, 4) == 9000, "Preserve packet size");
        foreach (var invalid in new[] { 575, 1499, 9000 })
        {
            try { OptNetwork.PacketSize(invalid, 1500, 1024, 576, 9000, 4); throw new Exception("Invalid packet size accepted"); }
            catch (ArgumentException) { }
        }
        var status = new OptCameraStatus();
        status.Begin(new DeviceProfile());
        status.Adapter = network.Local;
        status.LinkSpeed = 1_000_000_000;
        status.Record(true, 4096, 3, 4, 2);
        status.Record(false, 0, 5, 2, 1);
        var text = status.Describe(820);
        Check(text.Contains("丢包 8") && text.Contains("请求重发 6") && text.Contains("已重发 3") &&
            text.Contains("不完整帧 1") && text.Contains("80%"), "Network counters and capacity warning");
        Check(!status.Describe(500).Contains("80%"), "Spurious capacity warning");
        Console.WriteLine("GigE subnet, MTU, packet statistics and bandwidth warnings passed.");
    }

    private static async Task TestLinkRecovery()
    {
        using var runtime = new DeviceRuntime();
        var device = new DeviceProfile { Name = "OPT", Protocol = DeviceProfile.OptProtocol };
        Check(!runtime.IsReadyForInspection(device), "Unconnected camera passed startup check");
        var active = new HashSet<string> { device.Id };
        bool Interrupted() => runtime.CheckOptInterrupts(active);
        var status = runtime.OptCamera(device).Status;
        status.Begin(device);
        status.Serial = "Pinned";
        using var first = new OptCameraLink();
        status.Link = first;
        status.State = "等待硬触发";
        OptCameraLink.Notify(first.Tag, false);
        Check(first.Skipped == 1 && !Interrupted(), "Skip notification is not disconnection");
        var gate = new CaptureSignalGate(new DeviceProfile { Protocol = "TCP 服务器" });
        using var timeout = new CancellationTokenSource(3000);
        var waiting = gate.WaitForShotAsync(_ => Task.FromResult(true), _ => { }, timeout.Token, Interrupted);
        OptCameraLink.Notify(first.Tag, true);
        Check((await waiting).ReceivedAt == 0, "Offline event should interrupt waiting without issuing a shot");
        Check(runtime.OptStatus(device).State == "已离线", "Offline state");
        Check(runtime.InterruptedDevices([device], (_, _) => { }).Single() == device, "Recovery target");
        Check(!runtime.CheckOptInterrupts(new HashSet<string> { "other" }), "Excluded camera interrupted remaining devices");
        new CaptureSignalGate.Decoder(gate).Feed("1\n"u8);
        gate.DiscardPendingShots();
        first.Dispose();
        status.Link = null;
        status.State = "已离线";
        status.Begin(device.Copy());
        Check(status.State == "重连中" && status.Serial == "Pinned", "Reconnect must preserve resolved serial");
        using var next = new OptCameraLink();
        status.Link = next;
        status.State = "已连接";
        OptCameraLink.Notify(first.Tag, true);
        Check(!Interrupted() && runtime.OptSummary().Summary.Contains("已连接"), "Late callback affected new connection");
        var pending = gate.WaitForShotAsync(_ => Task.FromResult(true), _ => { }, timeout.Token, Interrupted);
        Check(!pending.IsCompleted, "Old command replayed on reconnect");
        new CaptureSignalGate.Decoder(gate).Feed("1\n"u8);
        Check((await pending).ReceivedAt > 0, "Fresh shot not accepted");
        gate.Close();
        Console.WriteLine("Offline notification, shot wait, serial pinning, stale callback and fresh-trigger recovery passed.");
    }

    private static void TestFrameMean(DeviceProfile device)
    {
        var vm = new MainViewModel();
        vm.NewProject();
        vm.ApplyDevices([device]);
        vm.AddDeviceOperation(device);
        vm.Params.Single(p => p.Name == "BurstCount").Value = "2";
        vm.AddTool(new AiVisionStudio.Models.ToolNode { Label = ImageFrameMeanOp.DriverName });
        vm.Params.Single(p => p.Name == "FrameCount").Value = "3";
        Check(vm.Params.Single(p => p.Name == "IM Out").Value == "3", "Default output collided with third frame");
        vm.Params.Single(p => p.Name == "IM In3").Value = "4";
        vm.Params.Single(p => p.Name == "IM Out").Value = "5";
        var ops = ProjectFile.Parse(ProjectFile.Serialize(vm.Programs)).First().Operations;
        vm.Dispose();
        var burst = ParamBag.FromYaml((YamlNode)ops.First().ParametersRaw);
        var three = ParamBag.FromYaml((YamlNode)ops.Last().ParametersRaw);
        Check(burst.Int("BurstCount") == 2 && three.Int("IM In3") == 4, "Burst/mean project round trip");

        var ctx = new OpContext { OperationUuid = "mean" };
        using var runtime = ctx.DeviceRuntime;
        using var images = ctx.Images;
        var mean = new ImageFrameMeanOp();
        var two = ParamBag.FromYaml(new YamlMappingNode());
        bool Capture(Func<CancellationToken, Task<DeviceFrame>> acquire) =>
            NativeCaptureOp.RunBurst(ctx, device, 0, burst, System.Diagnostics.Stopwatch.GetTimestamp(), acquire);
        static DeviceFrame Frame(int pixel) => new() { Image = new Mat(4, 4, MatType.CV_16UC1, Scalar.All(pixel)) };
        foreach (bool queued in new[] { false, true })
        {
            var invalid = device.Copy();
            invalid.FrameQueueEnabled = queued;
            invalid.TriggerMode = queued ? "软触发" : "硬触发";
            try
            {
                NativeCaptureOp.RunBurst(ctx, invalid, 0, burst, System.Diagnostics.Stopwatch.GetTimestamp(),
                    _ => throw new Exception("Attempted incompatible acquisition"));
                throw new Exception("Accepted incompatible burst");
            }
            catch (ArgumentException ex) when (ex.Message.Contains(queued ? "队列" : "硬触发")) { }
        }
        for (int i = 0; i < 100; i++)
        {
            int calls = 0;
            Check(Capture(_ => Task.FromResult(Frame(60000 + i + 2 * calls++))) && calls == 2, "Burst");
            Check(mean.Run(ctx, two) && images.Get(2).At<ushort>(0, 0) == 60001 + i, "16-bit average");
            Check(images.Get(0).At<ushort>(0, 0) == 60000 + i, "Source preserved");
        }
        ctx.SetImage(4, Frame(60102).Image);
        Check(mean.Run(ctx, three) && images.Get(5).At<ushort>(0, 0) == 60101, "Three-frame mean");
        ctx.SetImage(4, new Mat(1, 1, MatType.CV_8UC3));
        try { mean.Run(ctx, three); throw new Exception("Accepted mismatched frame"); }
        catch (ArgumentException) { Check(!images.Has(5), "Stale average"); }
        var hik = device.Copy();
        hik.Protocol = "海康 MVS";
        hik.TriggerSelector = "FrameBurstStart";
        long setting = 1;
        int triggers = 0, reads = 0, requests = 0;
        bool streaming = false;
        DeviceFrame RunHik(CancellationToken token, Func<DeviceFrame> next) =>
            HikBurst.Capture(2, () => setting, n => { Check(!streaming, "Count write while streaming"); setting = n; },
                () => streaming = true, () => { Check(streaming && setting == 2, "Wrong burst setup"); triggers++; },
                next, () => streaming = false, token);
        Check(NativeCaptureOp.RunBurst(ctx, hik, 0, burst, System.Diagnostics.Stopwatch.GetTimestamp(), token =>
        {
            requests++;
            return Task.FromResult(RunHik(token, () => Frame(100 * ++reads)));
        }), "FrameBurstStart routing");
        Check(requests == 1 && triggers == 1 && reads == 2 && !streaming && setting == 1 &&
            images.Get(0).At<ushort>(0, 0) == 100 && images.Get(1).At<ushort>(0, 0) == 200 &&
            mean.Run(ctx, two) && images.Get(2).At<ushort>(0, 0) == 150, "Single trigger two-frame average");
        var partial = Frame(1);
        reads = 0;
        try
        {
            RunHik(default, () => ++reads == 1 ? partial : throw new TimeoutException("lost"));
            throw new Exception("Missing second frame accepted");
        }
        catch (TimeoutException) { Check(!streaming && setting == 1 && partial.Image.IsDisposed, "Timeout cleanup"); }
        using var interrupted = new CancellationTokenSource();
        using var canceled = RunHik(interrupted.Token, () => { interrupted.Cancel(); return Frame(1); });
        Check(canceled.IsCanceled && !streaming && setting == 1, "Canceled burst leaked camera settings");
        int before = triggers;
        try
        {
            HikBurst.Capture(2, () => 1, _ => { }, () => streaming = true, () => triggers++,
                () => Frame(1), () => streaming = false, default);
            throw new Exception("Ignored rejected count");
        }
        catch (InvalidOperationException) { Check(triggers == before && !streaming, "Triggered without verified count"); }
        Console.WriteLine("Hik FrameBurstStart simulation: single trigger, ordered frames, average, timeout, cancellation and readback passed.");
        int step = 0;
        Check(!Capture(_ => Task.FromResult(step++ == 0 ? Frame(42) : new DeviceFrame { FailureMessage = "lost" }))
            && !images.Has(0) && !images.Has(1), "Partial capture leaked");
        using var cancel = new CancellationTokenSource();
        ctx.CancellationToken = cancel.Token;
        Check(!Capture(_ => { cancel.Cancel(); return Task.FromResult(Frame(123)); })
            && !images.Has(0) && !images.Has(1), "Canceled burst");
        ctx.CancellationToken = default;
        try { NativeCaptureOp.CheckSlots(ParamBag.FromYaml(new YamlMappingNode { { "BurstCount", "2" }, { "IM Out", "31" } }), false);
            throw new Exception("Accepted slot overflow"); }
        catch (ArgumentException) { }
        try { ImageFrameMeanOp.Layout(ParamBag.FromYaml(new YamlMappingNode { { "IM Out", "1" } }));
            throw new Exception("Accepted output overlap"); }
        catch (ArgumentException) { }
        ctx.SetImage(0, new Mat(2, 2, MatType.CV_8UC3, new Scalar(10, 100, 250)));
        ctx.SetImage(1, new Mat(2, 2, MatType.CV_8UC3, new Scalar(30, 200, 250)));
        Check(mean.Run(ctx, two) && images.Get(2).At<Vec3b>(0, 0).Equals(new Vec3b(20, 150, 250)), "Color average");
        var engine = new ExecutionEngine();
        using var engineRuntime = engine.Context.DeviceRuntime;
        using var engineImages = engine.Context.Images;
        engine.Run(ops, (_, _) => { });
        Check(ops.First().State == AiVisionStudio.Models.OpState.Fail && ops.Last().State == AiVisionStudio.Models.OpState.None,
            "Failed burst must skip downstream");
        ctx.DisposeResources();
        Console.WriteLine("Burst, cancellation, project round trip and 100 frame means passed.");
    }

    private static void TestMultiCamera(MainViewModel vm)
    {
        DeviceProfile Camera(string name, string serial) => new()
        {
            Protocol = DeviceProfile.OptProtocol, Name = name, SerialNumber = serial
        };
        var left = Camera("Left", " ABC123 ");
        var right = Camera("Right", "abc123");
        Check(DeviceRuntime.SameAreaCamera(left, right), "Serial normalization");
        void RejectDuplicate()
        {
            try { vm.ApplyDevices([left, right]); throw new Exception("Accepted duplicate OPT camera"); }
            catch (ArgumentException ex) when (ex.Message.Contains("Left") && ex.Message.Contains("Right")) { }
        }
        RejectDuplicate();
        right.Enabled = false;
        vm.ApplyDevices([left, right]);
        right.Enabled = true;
        left.SerialNumber = right.SerialNumber = "";
        RejectDuplicate();
        right.CameraIndex = 1;
        right.OptPacketSize = 1440;
        right.OptPacketDelay = 300;
        vm.ApplyDevices([left, right]);
        Check(vm.ReadDevices().Count == 2, "Distinct indexes");
        var stored = vm.ReadDevices().Single(d => d.Id == right.Id);
        Check(stored.OptPacketSize == 1440 && stored.OptPacketDelay == 300, "Network settings round trip");
        stored.OptPacketDelay = 301;
        Check(!DeviceRuntime.SameAreaConfiguration(stored, right), "Changed packet delay must reconfigure the camera");
        stored.OptPacketDelay = -2;
        try { stored.Validate(); throw new Exception("Invalid delay accepted"); }
        catch (ArgumentException) { }
        using var noSerial = new OptCameraLease("USB", "", 0, null, "USB guid1");
        try { using var again = new OptCameraLease("USB", null, 1, null, "USB guid1"); throw new Exception("Lost hardware ID"); }
        catch (ArgumentException ex) when (ex.Message.Contains("占用")) { }

        // Two logical devices resolved to the same serial, even with different fallback indices.
        var owners = new System.Collections.Concurrent.ConcurrentBag<OptCameraLease>();
        Parallel.For(0, 32, i =>
        {
            try { owners.Add(new OptCameraLease($"Device{i}", i % 2 == 0 ? " ABC123 " : "abc123", i, null)); }
            catch (ArgumentException ex) when (ex.Message.Contains("占用")) { }
        });
        Check(owners.Count == 1, "Concurrent opens must have a single owner");
        using var other = new OptCameraLease("Right", "DEF456", 0, null);
        var winner = owners.Single();
        winner.Dispose();
        using var replacement = new OptCameraLease("Left", "ABC123", 1, null);
        winner.Dispose();
        foreach (string serial in new[] { "ABC123", "DEF456" })
        {
            try { using var duplicate = new OptCameraLease("Duplicate", serial, 0, null); throw new Exception("Lost camera owner"); }
            catch (ArgumentException ex) when (ex.Message.Contains("占用")) { }
        }
        Console.WriteLine("Multi-camera configuration, concurrent ownership and independent disconnect passed.");
    }

    private static void TestCleanup()
    {
        var order = new List<string>();
        var warnings = new List<string>();
        var camera = new OptCameraLease("Test", "F01", 0, warnings.Add)
        {
            StopGrabbing = () => { order.Add("stop"); return 9; },
            CloseDevice = () => { order.Add("close"); throw new IOException("close exception"); },
            DeleteDevice = () => { order.Add("delete"); return 11; }
        };
        using var copy = new Mat(1, 1, MatType.CV_8UC1);
        try
        {
            camera.CopyPayload(1, _ => copy, _ => { order.Add("free"); return 8; });
            throw new Exception("Published a frame after failed FreePayload");
        }
        catch (IOException ex) when (ex.Message.Contains("0x00000008")) { }
        Check(copy.IsDisposed, "Mat leaked after failed FreePayload");
        try
        {
            camera.CopyPayload(2, _ => throw new InvalidDataException("bad image"),
                _ => { order.Add("free"); throw new IOException("free exception"); });
            throw new Exception("Missing image error");
        }
        catch (InvalidDataException ex) when (ex.Message == "bad image") { }
        camera.Dispose();
        camera.Dispose();
        Check(order.SequenceEqual(["free", "free", "stop", "close", "delete"]), "Release order / duplicate release");
        Check(camera.StopFailed, "Failed stop must prevent a change to free run");
        Check(warnings.Count == 5 && warnings.All(w => w.Contains("F01")) && warnings.Last().Contains("0x0000000B"), "Cleanup diagnostics");
        order.Clear();
        using (var partial = new OptCameraLease("Retry", "F01", 0, _ => throw new IOException("log failure")))
        {
            partial.DeleteDevice = () => { order.Add("delete"); return 7; };
        }
        Check(order.SequenceEqual(["delete"]), "Failed open must only release acquired resources");
        using var reopened = new OptCameraLease("Retry", "F01", 0, null);
        reopened.StopGrabbing = () => { order.Add("stop"); return 0; };
        Check(reopened.Stop() && reopened.Stop() && !reopened.Streaming && order.Count == 2, "Double stop");
        Console.WriteLine("Payload, stop, close, delete and partial-open failure handling passed.");
    }

    private static void TestStandby()
    {
        static void Reject(Action action, string message)
        {
            try { action(); }
            catch (IOException) { return; }
            throw new InvalidOperationException(message);
        }
        var nodes = new Dictionary<string, string> { ["TriggerMode"] = "Off", ["TriggerSource"] = "Line1" };
        var trigger = ManualCameraTrigger.Arm(key => nodes[key], (key, value) => nodes[key] = value);
        Check(nodes["TriggerMode"] == "On" && nodes["TriggerSource"] == "Software", "Manual trigger not armed");
        trigger.Restore();
        Check(nodes["TriggerMode"] == "Off" && nodes["TriggerSource"] == "Line1", "Lost original source");
        Reject(() => ManualCameraTrigger.Arm(key => nodes[key], (key, value) =>
        {
            if (value != "On") nodes[key] = value;
        }), "Accepted unconfirmed trigger mode");
        Check(nodes["TriggerSource"] == "Line1" && nodes["TriggerMode"] == "Off", "Failed arm did not roll back");
        using (var runtime = new DeviceRuntime { ManualCameraCapture = true })
        {
            var timed = new DeviceProfile
            {
                Protocol = "海康 MVS", SerialNumber = "NOT-A-CAMERA-" + Guid.NewGuid().ToString("N"),
                TriggerMode = "连续", CaptureBudgetFromRequest = true, CaptureBudgetMs = 100
            };
            long expired = System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency;
            try
            {
                using var unexpected = DeviceService.AcquireAsync(timed, "", default, runtime, expired).GetAwaiter().GetResult();
                throw new InvalidOperationException("Expired manual capture entered SDK");
            }
            catch (TimeoutException ex) when (ex.Message.Contains("预算")) { }
            var draft = new DeviceProfile { Protocol = DeviceProfile.OptProtocol, SerialNumber = "DRAFT" };
            runtime.WatchConnection(timed);
            runtime.WatchConnection(draft);
            runtime.ReleaseDraftCameras(new HashSet<string> { draft.Id, timed.Id }, [timed.Copy()]);
            Check(runtime.OfflineDevices().Single().Id == timed.Id, "Discarded camera remained in the recovery queue");
        }

        var sequence = new OptCameraSession.SingleFrameSequence();
        Reject(() => sequence.Accept(1, 1), "Unsolicited frame");
        sequence.Begin();
        Reject(sequence.Begin, "Two commands outstanding");
        sequence.Accept(ushort.MaxValue, 12);
        sequence.Begin();
        sequence.Accept(1, 13);
        foreach (var (id, time) in new[] { (1UL, 21UL), (3UL, 21UL), (2UL, 19UL), (2UL, 20UL) })
        {
            var stream = new OptCameraSession.SingleFrameSequence();
            stream.Begin();
            stream.Accept(1, 20);
            stream.Begin();
            Reject(() => stream.Accept(id, time), "Duplicate, skipped or stale frame");
        }

        foreach (bool fail in new[] { false, true })
        {
            var events = new List<string>();
            using (var lease = new OptCameraLease("Standby", "F02", 0, null)
            {
                StopGrabbing = () => { events.Add("stop"); return 0; },
                CloseDevice = () => { events.Add("close"); return 0; },
                DeleteDevice = () => { events.Add("delete"); return 0; }
            })
            {
                Mat Copy(IntPtr payload) => new(1, 1, MatType.CV_8UC1, Scalar.All(payload.ToInt32()));
                uint Free(IntPtr payload)
                {
                    events.Add($"free{payload}");
                    return fail && payload == 2 ? 9u : 0u;
                }
                using var first = lease.CopyPayload(1, Copy, Free, true);
                Check(events.Count == 0 && lease.ReturnBuffer() && lease.ReturnBuffer(), "Early or duplicate free");
                using var second = lease.CopyPayload(2, Copy, Free, true);
                Check(first.At<byte>(0, 0) == 1 && second.At<byte>(0, 0) == 2, "Reused old pixels");
                Check(lease.Stop() == !fail && !lease.StopFailed && !lease.Streaming, "Free and stop errors conflated");
            }
            Check(events.SequenceEqual(["free1", "free2", "stop", "close", "delete"]), "Standby release order");
        }
        Console.WriteLine("Standby, trigger rollback, frame identity and buffer lifetime passed.");
    }

#if OPT_SCICAM
    private static void TestPixels()
    {
        var attr = new SciCam.SCI_CAM_IMAGE_ATTRIBUTE { width = 64, height = 48, pixelType = Pixel.Mono8, paddingX = 4 };
        using var raw = new Mat(48, 68, MatType.CV_8UC1, Scalar.All(23));
        raw.Set<byte>(1, 0, 77);
        using var mono = OptCameraSession.CopyImage(attr, raw.Data);
        raw.SetTo(Scalar.All(0));
        Check(mono.At<byte>(1, 0) == 77, "Mono8 stride or ownership");
        attr.paddingX = 0;
        attr.pixelType = Pixel.RGB8;
        using var rgb = new Mat(48, 64, MatType.CV_8UC3, new Scalar(5, 25, 255));
        using var bgr = OptCameraSession.CopyImage(attr, rgb.Data);
        Check(bgr.At<Vec3b>(0, 0) == new Vec3b(255, 25, 5), "RGB order");
        attr.pixelType = Pixel.Mono12;
        using var gray12 = new Mat(48, 64, MatType.CV_16UC1, Scalar.All(2048));
        using var gray8 = OptCameraSession.CopyImage(attr, gray12.Data);
        Check(gray8.Type() == MatType.CV_8UC1 && gray8.At<byte>(16, 16) is >= 127 and <= 129, "Mono12 scaling");
        attr.pixelType = Pixel.BayerRG8;
        using var bayer = new Mat(48, 64, MatType.CV_8UC1, Scalar.All(42));
        using var color = OptCameraSession.CopyImage(attr, bayer.Data);
        Check(color.Type() == MatType.CV_8UC3 && color.At<Vec3b>(16, 16).Item0 == 42, "Bayer conversion");
        foreach (var pixel in new[] { Pixel.BayerRG8, Pixel.BayerBG8, Pixel.BayerGR8, Pixel.BayerGB8 })
        {
            var (w, h) = pixel == Pixel.BayerRG8 ? (5120, 5120) : (2560, 2050);
            attr = new SciCam.SCI_CAM_IMAGE_ATTRIBUTE { width = (ulong)w, height = (ulong)h, pixelType = pixel };
            using var input = new Mat(h, w, MatType.CV_8UC1);
            new Random(17).NextBytes(input.AsSpan<byte>());
            using var legacy = new Mat(h, w, MatType.CV_8UC3);
            long bytes = (long)w * h * 3;
            Check(SciCam.PayloadConvertImageEx(ref attr, input.Data, Pixel.RGB8, legacy.Data, ref bytes, true, 0) ==
                SciCam.SCI_CAMERA_OK && bytes == (long)w * h * 3, $"Reference conversion {pixel}");
            Cv2.CvtColor(legacy, legacy, ColorConversionCodes.RGB2BGR);
            using var actual = OptCameraSession.CopyImage(attr, input.Data);
            Check(actual.AsSpan<byte>().SequenceEqual(legacy.AsSpan<byte>()), $"Changed pixels or band seams: {pixel}");
        }
        Console.WriteLine("Mono8, RGB8, SDK Mono12 and all Bayer8 conversions passed.");
    }
#endif
}

using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows.Threading;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using AiVisionStudio.Views;
using YamlDotNet.RepresentationModel;

// Exercise the real Modbus client and continuous dispatcher without opening any configured equipment.
internal static partial class Program
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private sealed class Plc : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly Task worker;
        public volatile int Reads, Writes, Input = 100, NextValue = -1, AckDelay;
        public volatile bool DropAck, BadRead, CorruptVerification;
        public DeviceProfile Device => new()
        {
            Name = "PLC", Protocol = "Modbus TCP", Category = "Modbus", Host = "127.0.0.1",
            Register = 100, Port = ((IPEndPoint)listener.LocalEndpoint).Port, UnitId = 1, TimeoutMs = 1200
        };

        public Plc()
        {
            listener.Start();
            worker = Task.Run(Serve);
        }

        private async Task Serve()
        {
            var token = stop.Token;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var client = await listener.AcceptTcpClientAsync(token);
                    client.NoDelay = true;
                    using var io = client.GetStream();
                    byte[] header = new byte[7];
                    while (!token.IsCancellationRequested)
                    {
                        await io.ReadExactlyAsync(header, token);
                        Check(header[6] == 1, "wrong unit");
                        byte[] request = new byte[header[5] - 1];
                        await io.ReadExactlyAsync(request, token);
                        byte[] reply;
                        if (request is [3, 0, 100, 0, 1])
                        {
                            Reads++;
                            reply = BadRead ? [3, 1, 0] : [3, 2, 0, (byte)Input];
                            BadRead = CorruptVerification;
                            CorruptVerification = false;
                            if (NextValue >= 0) { Input = NextValue; NextValue = -1; }
                        }
                        else
                        {
                            Check(request is [16, 0, 120, 0, 1, 2, 0, 7], "unexpected write");
                            Writes++;
                            if (DropAck) { DropAck = false; break; }
                            if (AckDelay > 0) await Task.Delay(AckDelay, token);
                            reply = request[..5];
                        }
                        header[5] = (byte)(reply.Length + 1);
                        await io.WriteAsync(header.Concat(reply).ToArray(), token);
                    }
                }
                catch (IOException) { }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            }
        }

        public void Dispose()
        {
            stop.Cancel();
            // AcceptTcpClientAsync observes the token. Do not close its socket mid-accept.
            try { worker.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); }
            finally { listener.Stop(); stop.Dispose(); }
        }
    }

    private static Operation Op(string driver, string values)
    {
        var y = new YamlStream();
        y.Load(new StringReader("{value: {" + values + "}}"));
        return new Operation { Driver = driver, Name = driver, ParametersRaw = y.Documents[0].RootNode };
    }

    private static Operation Trigger(int ms = 0, bool legacy = false) => Op("ES Device Exchange",
        "Device: PLC, Action: 读取检测触发（回零复位）, Value: 100, Poll Delay Ms: 3" +
        (legacy ? "" : $", Verify Trigger Before Reply: true, Pause On Fault: true, Inspection Timeout Ms: {ms}"));

    private static Operation Write() => Op("ModbusWriteRegister",
        "Device: PLC, Address: 120, Slave Address: 1, Format: Signed, _input_list: [column0], column0: {Int Value: 7}");

    private static void Protocol()
    {
        using var plc = new Plc();
        var e = new ExecutionEngine();
        e.Context.Devices = [plc.Device];
        void Run(params Operation[] ops) => e.Run(ops, (s, err) => { if (err) Console.WriteLine(s); });
        void Reset()
        {
            e.Context.Inspection.Acknowledge(e.Context);
            plc.Input = 0;
            Run(Trigger(), Write());
            Check(e.Context.Inspection.Rearmed, "did not rearm on zero");
            plc.Input = 100;
        }

        try
        {
            Run(Trigger(legacy: true), Write());
            Check(plc.Reads == 1 && plc.Writes == 1, "legacy request changed");
            Reset();
            Run(Trigger(), Write());
            Check(plc.Reads == 4 && plc.Writes == 2, "missing verification");
            Run(Trigger(), Write());
            Check(plc.Reads == 5 && plc.Writes == 2, "repeated held trigger");
            foreach (int invalid in new[] { 0, 99 })
            {
                Reset();
                plc.NextValue = invalid;
                Run(Trigger(), Write());
                Check(e.Context.Inspection.PendingAlarm?.Contains("作废") == true && plc.Writes == 2, "stale write");
                Check(e.Context.DeviceRuntime.IsConnected(e.Context.Devices.Single()), "withdrawal disconnected the PLC");
                int before = plc.Reads;
                plc.Input = 0;
                Run(Trigger(), Write());
                Check(before == plc.Reads && e.Context.Inspection.PendingAlarm != null, "unconfirmed poll");
                e.Context.Inspection.Acknowledge(e.Context);
                plc.Input = 100;
                Run(Trigger(), Write());
                Check(plc.Writes == 2 && !e.Context.Inspection.Accepted, "replayed after confirmation");
            }
            Reset();
            plc.CorruptVerification = true;
            Run(Trigger(), Write());
            Check(plc.Writes == 2 && e.Context.Inspection.PendingAlarm?.Contains("回执无效") == true, "malformed read");
            Reset();
            Run(Trigger(35), Op("Delay", "Time: 300"), Write());
            Check(e.Context.Inspection.PendingAlarm?.Contains("35 ms") == true && plc.Writes == 2, "deadline");
            Check(e.Context.DeviceRuntime.InterruptedDevices(e.Context.Devices, (_, _) => { }).Length == 0, "local timeout treated as disconnect");
            Reset();
            plc.AckDelay = 350;
            Run(Trigger(250), Write());
            Check(e.LastFailCount == 0 && plc.Writes == 3, "deadline must not cancel outstanding ACK");
            plc.AckDelay = 0;
            Reset();
            plc.DropAck = true;
            Run(Trigger(), Write());
            Check(plc.Writes == 4 && e.Context.Inspection.PendingAlarm?.Contains("核对 PLC") == true, "lost ACK");
            Reset();
            Run(Trigger(), Write());
            Check(plc.Writes == 5 && e.LastFailCount == 0, "recovery");
        }
        finally { e.Reset(); }
        Console.WriteLine("PASS legacy, verified, held, withdrawn and changed requests, timeout, delayed and missing ACK");
    }

    private static void Continuous()
    {
        using var plc = new Plc { NextValue = 0 };
        var vm = new MainViewModel(AppContext.BaseDirectory) { UseNativeKernel = false };
        try
        {
            vm.NewProject();
            vm.ApplyDevices([plc.Device]);
            foreach (var op in new[] { Trigger(), Write() })
            {
                vm.AddTool(new ToolNode { Label = op.Driver });
                vm.SelectedOperation = null;
                vm.Operations.Last().ParametersRaw = op.ParametersRaw;
            }
            string file = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N") + ".aivs");
            try
            {
                Check(vm.SaveProject(file), vm.Status);
                vm.OpenProject(file);
                int prompts = 0;
                bool held = false, zero = false, blocked = false;
                vm.ConfirmInspectionFault = async (message, token) =>
                {
                    prompts++;
                    int reads = plc.Reads;
                    plc.Input = 100;
                    await Task.Delay(100, token);
                    blocked = message.Contains("作废") && reads == plc.Reads && plc.Writes == 0;
                    return true;
                };
                vm.ImageChanged += (_, ev) =>
                {
                    if (ev is ImageUpdateEventArgs || prompts == 0) return;
                    if (plc.Writes > 0) { vm.StopCommand.Execute(null); return; }
                    if (!held) { held = true; plc.Input = 0; }
                    else { zero = true; plc.Input = 100; }
                };
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
                timer.Tick += (_, _) => vm.StopCommand.Execute(null);
                timer.Start();
                var task = Dispatcher.CurrentDispatcher.InvokeAsync(async () =>
                {
                    try { await vm.RunContinuouslyAsync(); }
                    finally { frame.Continue = false; }
                }).Task.Unwrap();
                Dispatcher.PushFrame(frame);
                timer.Stop();
                task.GetAwaiter().GetResult();
                Check(prompts == 1 && blocked && held && zero && plc.Writes == 1, "pause/confirm/rearm: " + vm.Status);
                Check(vm.LastRunHealth.Snapshot() is { Runs: 1, Errors: 1, Running: false },
                    "stop during result display lost the completed frame or the fault history");
                var monitor = new RunHealthWindow(vm);
                monitor.Refresh();
                Check(monitor.Errors.Text == "1" && monitor.LastFault.Text.Contains("作废"), "monitor lost alarm");
                monitor.Close();
            }
            finally { File.Delete(file); }
        }
        finally { vm.Dispose(); }
        Console.WriteLine("PASS saved/reopened recipe, no polling during alarm, explicit resume, zero required");
    }

    private static void ArchiveStartup()
    {
        var folder = Directory.CreateTempSubdirectory("ArchiveQuota-");
        try
        {
            var stamp = DateTimeOffset.Now.AddDays(-1);
            var options = new ProductionArchiveOptions(folder.FullName, RetentionMode: "Capacity") { UseSharedCapacity = true };
            var files = Enumerable.Range(0, 12).Select(i => ProductionArchive.Save(options, stamp.AddMinutes(i),
                "", i % 2 == 0 ? "2D" : "3D", true, "结果图.jpg",
                path => File.WriteAllBytes(path, [0xff, 0xd8, 0xff, 0xd9]))).ToArray();
            var bytes = new FileInfo(files[0]).Length;
            // Unmarked standard-looking files never authorize deletion. A custom camera
            // filename retains its marker and timestamp across inventory rebuilds.
            var foreign = Path.Combine(Path.GetDirectoryName(files[0])!,
                stamp.AddMinutes(-1).ToString("yyyyMMdd_HHmmssfff") + "_无条码_OK_结果图.jpg");
            File.WriteAllText(foreign, "protected");
            var custom = Path.Combine(Path.GetDirectoryName(files[11])!, "产品_123.jpg");
            File.Move(files[11], custom);
            files[11] = custom;
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try { ProductionArchive.PrepareCapacity(folder.FullName, false, cancelled.Token, 2 * bytes); throw new Exception("cancel"); }
            catch (OperationCanceledException) { }
            Check(files.All(File.Exists), "Cancelled startup modified the archive");
            ProductionArchive.PrepareCapacity(folder.FullName, false, default, 2 * bytes);
            Check(!files.Take(10).Any(File.Exists) && files.TakeLast(2).All(File.Exists) &&
                File.ReadAllText(foreign) == "protected", "Startup trim or marker protection");
            var run = new RunHealth("archive", false);
            run.RecordArchive(folder.FullName, bytes, traced: true);
            Check(run.SpaceAlert.Contains("同码复检"), "missing trace archive rotation alert");
            run.Sample();
            var capacity = run.Snapshot().Capacity;
            Check(capacity is { Files: 2, Indexing: false } && capacity.Bytes == bytes * 2 && capacity.Limit == bytes * 2,
                "Monitor directory usage");
            run.Stop();
        }
        finally { folder.Delete(true); }
        Console.WriteLine("PASS startup shrink, cancellation, marked custom name, foreign image and inventory snapshot");
    }

    private static void Health()
    {
        var run = new RunHealth("main", true);
        for (int i = 0; i < 10000; i++) run.EndFrame(null, false);
        Check(run.Snapshot().Runs == 0, "idle polls counted");
        for (int i = 0; i < 500; i++) { run.StartFrame(); run.EndFrame(null, false); }
        Parallel.For(0, 1000, _ => run.RecordArchive(AppContext.BaseDirectory, 500));
        run.Sample();
        run.Stop();
        var sample = run.Snapshot();
        Check(sample is { Runs: 500, Images: 1000, Bytes: 500000 } && sample.MaxMs >= sample.P95Ms, "counter mismatch");
        Check(sample.Current?.Handles > 0 && sample.Current.ManagedBytes > 0 &&
            sample.Peak.ManagedBytes >= sample.Current.ManagedBytes && sample.Available > 0, "resource and capacity sampling");
        var quota = new ProductionArchive.CapacityUsage(30, 100, 2, false, null);
        Check(RunHealth.DiskBeforeQuota(quota, 79, 10) && !RunHealth.DiskBeforeQuota(quota, 80, 10) &&
            !RunHealth.DiskBeforeQuota(quota with { Indexing = true }, 12, 10), "archive capacity warning");
        var old = System.Text.Json.JsonSerializer.Deserialize<StudioSettings>("{}");
        Check(old is { ArchiveWarningGiB: 10, ArchiveReserveGiB: 1, SharedArchiveCapacityGiB: 800 }, "legacy settings");
        foreach (double bad in new[] { 0d, -1, 1e-13, double.NaN, double.PositiveInfinity, double.MaxValue })
        {
            old.SharedArchiveCapacityGiB = bad;
            try { old.Validate(); throw new InvalidOperationException("invalid quota accepted"); }
            catch (ArgumentException) { }
        }
        old.SharedArchiveCapacityGiB = 123.5;
        old.Validate();
        Check(ProductionArchive.CapacityBytes(old.SharedArchiveCapacityGiB) == 247L << 29, "GiB conversion");
        old.ArchiveReserveGiB = 11;
        try { old.Validate(); throw new InvalidOperationException("invalid reserve accepted"); }
        catch (ArgumentException) { }
        Console.WriteLine("PASS health counters and legacy settings");
    }

    [STAThread]
    private static int Main()
    {
        try
        {
            var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                { Source = new Uri("/AiVisionStudio;component/Themes/Navy.xaml", UriKind.Relative) });
            app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                { Source = new Uri("/AiVisionStudio;component/Views/ToolEditorResources.xaml", UriKind.Relative) });
            var settings = new StudioSettingsWindow();
            settings.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Check(settings.ArchiveReserveBox.Text == "1" && settings.ArchiveWarningBox.Text == "10" && settings.SharedCapacityBox.Text == "800",
                $"settings UI defaults: [{settings.ArchiveReserveBox.Text}] [{settings.ArchiveWarningBox.Text}]");
            settings.Close();
            CloseAfterStop();
            Protocol();
            DirectCloudCapture();
            MultiBatchCloudCapture();
            CloudFirstRun();
            Continuous();
            IdlePresentation();
            PreviewOwnership();
            TimingWindows();
            ArchivePolicies();
            ArchiveStartup();
            ArchiveMarkers();
            Health();
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}

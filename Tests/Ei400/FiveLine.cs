using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using YamlDotNet.RepresentationModel;
using AiVisionStudio.Services;
using OpenCvSharp;
using System.IO;

internal static partial class Program
{
    private static void TestFiveLine(int count, Ei400ReplayRecipe real = null)
    {
        string root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, real == null ? "FiveStationTest" : "FiveLocalTest")).FullName;
        TestPlate(root);
        TestArchive(root);
        var vm = new MainViewModel(Path.Combine(root, "Settings")) { UseNativeKernel = false };
        try
        {
            if (real == null) WriteModels(root, true);
            else
            {
                foreach (int i in new[] { 1, 3, 4, 5 })
                {
                    string dir = Directory.CreateDirectory(Path.Combine(root, "模型", $"CCD{i}")).FullName;
                    foreach (string ext in new[] { "onnx", "json" })
                        File.Copy(Path.ChangeExtension(real.DemoModel, ext), Path.Combine(dir, "model." + ext), true);
                }
            }
            string fixture = Path.Combine(root, "Line.aivs");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Five.aivs"), fixture, true);
            vm.OpenProject(fixture);
            vm.WriteRoot = root;
            var devices = vm.ReadDevices().ToList();
            var board = devices.Single(d => d.IsEi400);
            var s = Ei400Simulation.Example();
            s.Cameras.Add(new Ei400Camera { Output = 4, Hold = 4 });
            s.FpgaVersion = 42; s.FirmwareVersion = 43;
            s.PositionTolerance = 25; s.FrameWindowMs = 100;
            s.DecisionMs = 550; s.AckMs = 160; s.TransitMs = 4000;
            s.Blowers[0].Position = 10000; s.Blowers[1].Position = 11500;
            s.Archive = board.Ei400.Archive with { };
            s.Sort = true;
            for (int k = 0; k < 5; k++)
            {
                var camera = board.Ei400.Cameras[k];
                s.Cameras[k] = s.Cameras[k] with
                {
                    Position = 1000 + k * 550,
                    DeviceId = camera.DeviceId,
                    OperationId = camera.OperationId,
                    ResultKey = camera.ResultKey
                };
            }
            foreach (var device in devices) device.Enabled = true;
            board.Ei400 = s;
            vm.ApplyDevices(devices);
            Check(vm.SaveProject(fixture), vm.Status);
            vm.OpenProject(fixture);
            vm.WriteRoot = root;
            devices = vm.ReadDevices().ToList();
            board = devices.Single(d => d.IsEi400);
            var cameras = vm.PlanFrameQueues(devices);
            string call = vm.IndependentQueueCall(devices, cameras);
            Check(vm.PlanEi400(devices, cameras, call) == board && board.Ei400.Archive == s.Archive, "five-station plan/round trip");
            board.Ei400.Cameras[1].ResultKey = "Result";
            Reject(() => vm.PlanEi400(devices, cameras, call), "Measured");
            board.Ei400.Cameras[1].ResultKey = "Measured";
            vm.ConfirmEi400 = _ => true;
            foreach (var fault in new[] { Fault.None, Fault.MissedResult, Fault.MissingAck })
            {
                var line = new Line(fault == Fault.None ? count : 1, fault, 5) { Local = real?.Lanes };
                vm.DeviceRuntime.Ei400Factory = line.Open;
                vm.DeviceRuntime.QueueSource = line.Capture;
                RunCycle(vm, () => Volatile.Read(ref line.Confirmed) >= count, 50 + count / 5);
                double elapsed = line.Elapsed;
                var status = vm.DeviceRuntime.Ei400Status;
                var q = vm.DeviceRuntime.GetQueueStatus();
                string error = q.FirstOrDefault(x => x.Error != null)?.Error ?? status?.Error;
                Check(status?.ArchivePath != null && line.Opened == 1 && line.Closed == 1 && line.Stopped == 1 &&
                    line.Writes == 0, $"Open/close {fault}: {vm.Status}, {error}");
                var shots = File.ReadAllLines(Path.Combine(status.ArchivePath, "逐拍结果.csv")).Skip(1).Select(x => x.Split(',')).ToArray();
                var parts = File.ReadAllLines(Path.Combine(status.ArchivePath, "分选结果.csv")).Skip(1).Select(x => x.Split(',')).ToArray();
                if (real != null)
                {
                    Check(error == null && line.Commands.Count == count && status.Recent.Length == count &&
                        q.Length == 5 && q.All(r => r.Processed == count && r.Discarded == 0 && r.Missing == 0),
                        $"Real inputs on mock card: {error}, {vm.Status}");
                    var records = status.Recent.ToList();
                    Check(records.All(d => d.SizeStation == 1 && d.Size != null && (d.NgMask & 2) == 0 && d.Ok == (d.NgMask == 0)
                        && d.Outlet == line.Commands[(int)d.Part - 1] && d.Frames.Select((id, k) => id == (ulong)(k * 1000 + d.Part)).All(x => x)),
                        "Local frames and card receipts");
                    CheckFiles(status.ArchivePath, records, real);
                    Console.WriteLine($"GPU model, local pictures, independent queues, simulated PLT and separate images: {count} parts, {status.Good} OK / {status.Rejected} NG, max cross-to-ack {status.WorstMs:F2} ms.");
                    break;
                }
                if (fault != Fault.None)
                {
                    Check(error != null && line.Commands.Count == (fault == Fault.MissingAck ? 1 : 0) && parts.Length == 0,
                        $"Unexpected command, ack, missing fault {fault}: {vm.Status}, {error}");
                    if (fault == Fault.MissedResult) Check(shots.Any(r => r[2] == "CCD2" && r[5] == "测量异常" && r[8] == "" &&
                        File.Exists(Path.Combine(status.ArchivePath, r[12]))), "blank CCD2 not archived as exception");
                    Console.WriteLine($"{fault}: {line.Commands.Count} commands, {parts.Length} receipts, no invented judgment. {error}");
                    continue;
                }
                Check(error == null && q.Length == 5 && q.All(r => r.Processed == count && r.Discarded == 0 && r.Missing == 0) &&
                    line.Commands.SequenceEqual(Enumerable.Range(1, count).Select(p => IsNg(p) ? 2 : 1)),
                    $"Five-station run failed: {vm.Status} {error}; {line.Commands.Count} sent. {string.Join(" ", q.Select(x => x.Description))}");
                Check(status.Saved == count * 5 && shots.Length == count * 5 && parts.Length == count && status.Pending == 0 &&
                    status.Recent.All(d => d.SizeStation == 1 && d.Size != null && d.NgMask == (IsNg((int)d.Part) ? 1 << Face((int)d.Part) : 0) &&
                        Math.Abs(d.Size.LengthPx - 1640 - d.Part % 300) < 1 && Math.Abs(d.Size.WidthPx - 650 - d.Part % 120) < 1), "ledger or measurement");
                var paths = new HashSet<string>();
                foreach (var r in shots)
                {
                    int p = int.Parse(r[1]), k = int.Parse(r[2][3..]) - 1;
                    var part = parts[p - 1];
                    string expected = k == 1 ? "测量成功" : (IsNg(p) && k == Face(p)) ? "NG" : "OK";
                    string raw = Path.Combine(status.ArchivePath, r[12]), marked = Path.Combine(status.ArchivePath, r[13]);
                    Check(r[5] == expected && int.Parse(r[3]) == 1000 * k + p && part[2] == (IsNg(p) ? "NG" : "OK") &&
                        part[11 + 2 * k] == expected && part[12 + 2 * k] == r[3] && paths.Add(raw) && paths.Add(marked) &&
                        File.Exists(raw) && File.Exists(marked), "frame ID, paths or receipt mismatch");
                    using var pixels = ReplayImage.Decode(raw);
                    Check(pixels.At<byte>(0, 0) == (byte)(p % 128) && pixels.Width == (k == 1 ? 2448 : 1280) && pixels.Height == (k == 1 ? 2048 : 1024), "raw pixels or dimensions");
                }
                Console.WriteLine($"4 × 1280x1024 + CCD2 2448x2048, simulated board: {count} parts in {elapsed:F2}s including setup and flush; {status.Good} OK / {status.Rejected} NG. " +
                    $"All {shots.Length} frames, {paths.Count} distinct files. Image buffer peak {status.ArchivePeakMiB:F1} MiB. Poll avg/max {status.MeanPollMs:F1}/{status.MaxPollMs:F1}ms, max cross-to-ack {status.WorstMs:F1}ms.");
                foreach (var r in q)
                    Console.WriteLine($"{r.Name}: {r.Processed} processed, peak {r.Peak}, max latency {r.MaxLatencyMs:F1}ms, missing {r.Missing}, discarded {r.Discarded}.");
            }
        }
        finally { vm.Dispose(); }
    }

    private static void TestPlate(string root)
    {
        var calibration = new LengthCalibration("ES-Vision.DotGrid.Length/1", 800, 500, 8, 6, 5, 2, 100, 100, 100, 0, 0, 0);
        string localFile = Path.Combine(root, "test-scale.escal");
        calibration.Save(localFile);
        var ctx = new OpContext { ProjectDir = root, WriteRoot = root, OperationUuid = "calibrated-plate" };
        try
        {
            var plate = new Mat(500, 800, MatType.CV_8UC1, Scalar.Black);
            Cv2.Rectangle(plate, new Rect(155, 160, 480, 180), Scalar.White, -1);
            ctx.SetImage(1, plate);
            var p = ParamBag.FromYaml(new YamlMappingNode { { "File", "test-scale.escal" } }, null, ctx);
            var op = new PartDimensionsOp();
            Check(op.Run(ctx, p), "measurement did not execute");
            var mm = PartSize.Read(ctx.Vars);
            Check(Math.Abs(mm.LengthMm.Value - 24) < .05 && Math.Abs(mm.WidthMm.Value - 9) < .05 &&
                mm.Unit == "mm" && ctx.Images.Get(6) != null, "loaded scale");
            ctx.SetImage(1, new Mat(500, 800, MatType.CV_8UC1, Scalar.Black));
            Reject(() => op.Run(ctx, p), "唯一完整");
            Reject(() => PartSize.Read(ctx.Vars), "未完成");
            Check(ctx.Images.Get(6) == null, "stale dimension image");
        }
        finally
        {
            ctx.DisposeResources();
            ctx.Images.Dispose();
            ctx.DeviceRuntime.Dispose();
        }
        foreach (bool invert in new[] { false, true })
            foreach (var angle in new[] { 0f, 13f, -16f, 90f })
            {
                using var source = new Mat(500, 800, MatType.CV_8UC1, Scalar.Black);
                var box = new RotatedRect(new Point2f(400, 250), new Size2f(392, 118), angle);
                Cv2.FillConvexPoly(source, box.Points().Select(p => new Point((int)Math.Round(p.X), (int)Math.Round(p.Y))).ToArray(), Scalar.White);
                if (invert) Cv2.BitwiseNot(source, source);
                var dims = PartDimensionsOp.Measure(source, "自动", -1, 5, calibration, out var preview);
                using (preview) Check(Math.Abs(dims.LengthPx - 393) < 2 && Math.Abs(dims.WidthPx - 119) < 2 &&
                    Math.Abs(dims.LengthMm.Value - 19.65) < .1 && Math.Abs(dims.WidthMm.Value - 5.95) < .1, $"rotation {angle}: {dims.Display}");
                Reject(() => PartDimensionsOp.Measure(source, "自动", -1, 5, calibration with { Width = 801 }, out _), "分辨率");
            }
        using var blank = new Mat(500, 800, MatType.CV_8UC1, Scalar.Black);
        Reject(() => PartDimensionsOp.Measure(blank, "自动", -1, 5, null, out _), "唯一完整");
        Cv2.Rectangle(blank, new Rect(0, 100, 480, 185), Scalar.White, -1);
        Reject(() => PartDimensionsOp.Measure(blank, "自动", -1, 5, null, out _), "边界");
        Console.WriteLine("CCD2 rotated/vertical, both polarities, pixel/mm conversion, missing/truncated plates, size mismatch passed.");
    }

    private static void TestArchive(string root)
    {
        var s = Ei400Simulation.Example();
        s.Archive.Enabled = true;
        Check(s.Copy().Archive == s.Archive && !ReferenceEquals(s.Copy().Archive, s.Archive), "shared archive settings");
        s.Archive.Directory = "../outside";
        Reject(() => Ei400Archive.Open(s, root, root, true), "超出验证目录");
        s.Archive.Directory = "./check";
        s.Archive.ReserveGB = 1000000;
        Reject(() => Ei400Archive.Open(s, root, root, true), "空间不足");
        s.Archive.ReserveGB = 0;
        s.Archive.Marked = s.Archive.Original = false;
        Reject(() => s.Archive.Validate(), "至少");
        s.Archive.Original = true;
        using var mat = new Mat(100, 200, MatType.CV_8UC1, Scalar.White);
        using (var a = Ei400Archive.Open(s, root, root, true))
        {
            a.Capture(0, 5, mat);
            Reject(() => a.Finish(0, 6, true, null, 0, mat), "不匹配");
        }
        foreach (bool includeRaw in new[] { false, true })
        {
            s.Archive.Original = includeRaw;
            s.Archive.Marked = !includeRaw;
            var single = Ei400Archive.Open(s, root, root, true);
            using (single)
            {
                single.Capture(0, 17, mat);
                single.Finish(0, 17, true, null, 0, mat);
            }
            string[] item = File.ReadAllLines(Path.Combine(single.Root, "逐拍结果.csv"))[1].Split(',');
            Check(single.Written == 1 && item[includeRaw ? 13 : 12] == "" &&
                  File.Exists(Path.Combine(single.Root, item[includeRaw ? 12 : 13])), "single image option");
        }
        var writer = Ei400Archive.Open(s, root, root, true);
        File.WriteAllText(Path.Combine(writer.Root, "CCD1", "NG", writer.Prefix(1) + "_CCD1_NG_F1_原图.png"), "path collision");
        writer.Capture(0, 1, mat);
        writer.Finish(0, 1, false, null, 1, mat);
        Reject(writer.Dispose, "存图失败");
        Console.WriteLine("Archive path isolation, low space, invalid options, wrong frame and writer failure passed.");
    }
}

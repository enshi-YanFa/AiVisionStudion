using System.IO;
using System.Diagnostics;
using AiVisionStudio.Services;
using OpenCvSharp;

internal static partial class Program
{
    private static string[][] Csv(string root, string file) =>
        File.ReadAllLines(Path.Combine(root, file)).Skip(1).Select(x => x.Split(',')).ToArray();

    private static void CheckRawPhotos(string root, int count, Ei400ReplayRecipe recipe, bool board)
    {
        var photos = Csv(root, "采图记录.csv");
        var groups = Csv(root, "采图索引.csv");
        Check(photos.Length == count * 5 && groups.Length == count, $"capture incomplete {photos.Length} / {groups.Length}");
        Check(!File.Exists(Path.Combine(root, "分选结果.csv")) && !File.Exists(Path.Combine(root, "逐拍结果.csv")) &&
              !Directory.EnumerateFiles(root, "*.jpg", SearchOption.AllDirectories).Any(), "capture only wrote results");
        var files = new HashSet<string>();
        var byId = groups.ToDictionary(g => int.Parse(g[0]));
        foreach (var row in photos)
        {
            int i = int.Parse(row[1]), k = int.Parse(row[2][3..]) - 1;
            var group = byId[i];
            Check(i >= 1 && i <= count && group.Length == 12 && group[1] == $"P{i:D9}_{Path.GetFileName(root)}" &&
                  group[k * 2 + 2] == row[3] && group[k * 2 + 3] == row[4], "index does not match shot");
            int frame = board ? k * 1000 + i : i;
            string expect = Path.Combine(row[2], "仅存图", $"{group[1]}_{row[2]}_仅存图_F{frame}_原图.png");
            Check(row[3] == frame.ToString() && files.Add(row[4]) && row[4] == expect && row.Length == 8 && (board
                ? row[5] == row[1] && row[6] == row[1] && row[7] == "触发匹配"
                : row[5] == "" && row[6] == "" && row[7] == "离线"), "shot ID, board counts, duplicate filename or mode");
            var lane = recipe.Lanes[k].Files;
            using var input = ReplayImage.Decode(lane[(i - 1) % lane.Length], ImreadModes.Unchanged);
            using var saved = ReplayImage.Decode(Path.Combine(root, row[4]), ImreadModes.Unchanged);
            Check(input.Size() == saved.Size() && Cv2.Norm(input, saved, NormTypes.INF) == 0, "non-identical original");
        }
        Console.WriteLine($"Verified {count} groups, {files.Count} unique original files, all five common prefixes, pixel equality, frame IDs, trigger columns, no results.");
    }

    private static void TestDeliveredReplay(string file, int count)
    {
        var vm = new MainViewModel(Path.Combine(AppContext.BaseDirectory, "SiteReplaySettings")) { UseNativeKernel = false };
        try
        {
            var recipe = Ei400ReplayRecipe.Load(Path.ChangeExtension(file, ".回放.json"));
            vm.OpenProject(file);
            vm.WriteRoot = Path.GetDirectoryName(Path.GetFullPath(file));
            var devices = vm.ReadDevices();
            Check(devices.All(d => !d.Enabled) && devices.Count(d => d.IsEi400) == 1, "delivery must have no enabled devices");
            vm.DeviceRuntime.Ei400Factory = _ => throw new Exception("offline display attempted to open the card");
            vm.DeviceRuntime.QueueSource = (_, _, _) => throw new Exception("offline display touched camera");
            var replay = vm.PrepareReplay(recipe);
            var decisions = new List<Ei400Decision>();
            long first = 0, last = 0;
            int n = 0, late = 0;
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90 + count * .3));
            try
            {
                replay.Run(batch =>
                {
                    last = Stopwatch.GetTimestamp();
                    if (n == 0) first = last;
                    late = batch.Overruns;
                    n++;
                    Check(batch.Result.Part == n && batch.UnknownMask == 0 && batch.Images.Length == 5, "site batch order");
                    if (replay.CaptureOnly)
                        Check(batch.Images.All(f => f.Provider == null && f.Size == null) && batch.Result.CommandCount == null &&
                            batch.Result.Outlet == 0 && batch.Good + batch.Rejected == 0, "capture-only ran analysis");
                    else
                    {
                        Check(batch.Result.SizeStation == 1 && batch.Result.Size != null && batch.Images.Count(x => x.Provider != null) == 4, "defect roles");
                        decisions.Add(batch.Result);
                    }
                    if (n == count) stop.Cancel();
                }, stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Check(n == count && replay.Archive.Photos == count * 5 && replay.Archive.LastRecorded == count &&
                !vm.IsDirty, "failed to finish site replay");
            Console.WriteLine($"Project {file}");
            Console.WriteLine($"Batch {replay.Archive.Root}");
            Console.WriteLine($"Replayed {n}, rate {(n - 1) * 60 / Stopwatch.GetElapsedTime(first, last).TotalSeconds:F2}/min, {late} missed intervals, peak {replay.Archive.PeakMiB:F1} MiB.");
            if (replay.CaptureOnly) CheckRawPhotos(replay.Archive.Root, count, recipe, false);
            else
            {
                CheckFiles(replay.Archive.Root, decisions, recipe);
                Console.WriteLine($"OK {decisions.Count(d => d.Ok)}, NG {decisions.Count(d => !d.Ok)}, CCD2 measured {decisions.Count(d => d.Size != null)}");
            }
        }
        finally { vm.Dispose(); }
    }

    private static void TestCameraParameterGuard(List<DeviceProfile> devices)
    {
        var cameras = devices.Where(d => d.IsAreaCamera).ToArray();
        Check(cameras.Length == 5 && cameras.All(c => c.KeepCameraParameters), "pure capture parameter scope");
        var c = cameras.First().Copy();
        c.Enabled = true;
        Reject(c.Validate, "序列号");
        c.SerialNumber = "";
        Reject(c.Validate, "序列号");
        c.SerialNumber = "SIMULATED-CAMERA-01";
        c.Validate();
        foreach (var protocol in new[] { "海康 MVS", DeviceProfile.OptProtocol })
        {
            c.Protocol = protocol;
            var nodes = new Dictionary<string, string> { ["TriggerSelector"]="FrameStart", ["TriggerMode"]="On",
                ["TriggerSource"]="Line0", ["TriggerActivation"]="RisingEdge" };
            var reads = new List<string>();
            Ei400CameraGuard.Verify(c, key => { reads.Add(key); return nodes[key]; });
            Check(reads.SequenceEqual(nodes.Keys), "unexpected trigger verification");
            foreach (var node in nodes.Keys)
            {
                Reject(() => Ei400CameraGuard.Verify(c, key => key == node ? null : nodes[key]), "无法读取");
                Reject(() => Ei400CameraGuard.Verify(c, key => key == node ? "different" : nodes[key]), node);
            }
            var altered = c.Copy();
            altered.TriggerMode = "软触发";
            Reject(altered.Validate, "硬触发");
            altered = c.Copy();
            altered.ExposureUs = 20;
            Reject(altered.Validate, "曝光");
            altered = c.Copy();
            altered.Gain = 1;
            Reject(altered.Validate, "增益");
            altered = c.Copy();
            altered.Strobe.Mode = HikStrobeSettings.On;
            Reject(altered.Validate, "频闪");
            var other = c.Copy();
            Ei400CameraGuard.Bind([other]);
            Check(!other.KeepCameraParameters && !DeviceRuntime.SameAreaConfiguration(c,other), "unprotected stream reused");
        }
        Console.WriteLine("Verified pure capture guards for MVS and OPT: serial, hard trigger, four exact node reads, missing/mismatched nodes, exposure, gain, strobe, stream isolation.");
    }

    private static void TestPassive(string file, int count)
    {
        var recipe = Ei400ReplayRecipe.Load(file);
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "ObserverTest")).FullName;
        var vm = new MainViewModel(Path.Combine(root, "Settings")) { UseNativeKernel = false };
        try
        {
            string fixture = Path.Combine(root, "Passive.aivs");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "CaptureOnly.aivs"), fixture, true);
            vm.OpenProject(fixture);
            vm.WriteRoot = root;
            var devices = vm.ReadDevices().ToList();
            var board = devices.Single(d => d.IsEi400);
            Check(devices.All(d => !d.Enabled) && board.Ei400.Archive.CaptureOnly && !board.Ei400.Sort && recipe.DemoModel == null, "fixture initial mode");
            TestCameraParameterGuard(devices);
            foreach (var d in devices.Where(d => d.IsAreaCamera)) d.SerialNumber = "SIMULATED-" + d.Id;
            foreach (var d in devices) d.Enabled = true;
            var s = board.Ei400;
            s.FrameWindowMs = 100;
            vm.ApplyDevices(devices);
            Check(vm.SaveProject(fixture), vm.Status);
            vm.OpenProject(fixture);
            vm.WriteRoot = root;
            devices = vm.ReadDevices().ToList();
            board = devices.Single(d => d.IsEi400);
            s = board.Ei400;
            var cameras = vm.PlanFrameQueues(devices);
            string call = vm.IndependentQueueCall(devices, cameras);
            Check(vm.PlanEi400(devices, cameras, call) == board && s.Archive.CaptureOnly, "capture-only round trip");
            cameras[0].KeepCameraParameters = false;
            Reject(() => vm.PlanEi400(devices, cameras, call), "沿用现场");
            cameras[0].KeepCameraParameters = true;
            board.Enabled = false;
            Reject(() => vm.PlanEi400(devices, cameras, call), "只读");
            board.Enabled = true;
            s.Sort = true;
            Reject(() => vm.PlanEi400(devices, cameras, call), "只读");
            s.Sort = false;
            s.FrameWindowMs = 0;
            Reject(() => vm.PlanEi400(devices, cameras, call), "窗口");
            s.FrameWindowMs = 100;
            vm.ConfirmEi400 = _ => true;
            foreach (var fault in new[] {Fault.None, Fault.DropFrame})
            {
                var mock = new Line(fault == Fault.None ? count : 2, fault, 5) { Local = recipe.Lanes };
                vm.DeviceRuntime.Ei400Factory = mock.Open;
                vm.DeviceRuntime.QueueSource = mock.Capture;
                RunCycle(vm, () => vm.DeviceRuntime.Ei400Status is { } t && t.Saved == count * 5 && t.Counts?.Crossed == count &&
                    vm.DeviceRuntime.GetQueueStatus().All(q => q.Processed == count), 45 + count / 5);
                var status = vm.DeviceRuntime.Ei400Status;
                Check(mock.Opened == 1 && mock.Closed == 1 && mock.Reads > 1 && mock.Started == 0 && mock.Stopped == 0 &&
                    mock.Writes == 0 && mock.Commands.Count == 0 && status != null && !status.Sort &&
                    status.Good + status.Rejected == 0 && status.Recent.Length == 0, $"card isolation {vm.Status} {status?.Error}");
                Console.WriteLine($"Simulated original controller {fault}, reads {mock.Reads}, opened/closed {mock.Opened}/{mock.Closed}, start {mock.Started}, clear {mock.Stopped}, write {mock.Writes}, SetBlow {mock.Commands.Count}. {status.ArchivePath}");
                if (fault == Fault.None)
                {
                    Check(status.Error == null && status.Saved == count*5 && status.Pending == 0, $"passive run {vm.Status} {status.Error}");
                    Console.WriteLine($"Elapsed {mock.Elapsed:F2}s including drain, monitor peak {status.ArchivePeakMiB:F1} MiB.");
                    CheckRawPhotos(status.ArchivePath, count, recipe, true);
                }
                else
                {
                    Check(status.Error?.Contains("缺图") == true && Csv(status.ArchivePath, "采图索引.csv").Length == 0,
                        $"silent dropped trigger {status.Error}");
                    Console.WriteLine("Missing frame: incomplete group excluded, no PLC/board commands. " + status.Error);
                }
            }
            TestPassiveGuards(s, root);
            TestLaneOptions(s, root);
        }
        finally { vm.Dispose(); }
    }

    private static void TestPassiveGuards(Ei400Settings s, string root)
    {
        using var raw = new Mat(70, 100, MatType.CV_8UC1, Scalar.White);
        var working = Ei400Archive.Open(s, root, root, false);
        var start = new Ei400Counts(uint.MaxValue, uint.MaxValue, 137, 9, Enumerable.Repeat(uint.MaxValue, 5).ToArray());
        var next = new Ei400Counts(0, 0, 250, 9, new uint[5]);
        using (working)
        {
            Reject(() => new Ei400CaptureMonitor(s, start with { Crossed = 100 }, 0, working), "空盘");
            Ei400CaptureMonitor New() => new(s, start, 0, working);
            Reject(() => New().Observe(next with {Found = 1}, 1, 2), "跳变");
            Reject(() => New().Observe(next with {Abnormal = 0}, 1, 2), "异常件");
            var wrong = next with { Triggers = [1,0,0,0,0] };
            Reject(() => New().Observe(wrong, 1, 2), "跳号");
            var missed = New();
            var noTrigger = next with {Triggers = start.Triggers};
            missed.Observe(noTrigger, 2, 3);
            Reject(() => missed.Observe(noTrigger, 12, 13), "缺少触发");
            var extra = New();
            extra.Accept(new(0, 20, 1, null));
            Reject(() => extra.Observe(start, 5, 6), "无对应");
            var late = New();
            late.Accept(new(0, 20, 150, null));
            Reject(() => late.Observe(next, 151, 152), "取图窗口");
            var observer = New();
            for (int j=4; j>=0; j--)
            {
                working.Capture(j, (ulong)(50 + j), raw);
                observer.Accept(new(j, (ulong)(50 + j), 2+j, null));
            }
            observer.Observe(next, 10, 11);
            Check(observer.Complete == 1 && !observer.HasPending, "wraparound");
            working.Capture(1, 52, raw); // 终止时尚未匹配的帧不能混进下一组
        }
        var rows = Csv(working.Root, "采图记录.csv");
        Check(rows.Length == 6 && rows.Take(5).All(r => r[5] == "0" && r[6] == "0") &&
              rows.Last()[1] == "" && rows.Last()[7] == "未配对" && File.Exists(Path.Combine(working.Root, rows.Last()[4])) &&
              Csv(working.Root, "采图索引.csv").Length == 1, "unpaired or rollover records");
        Console.WriteLine("Passive baseline, dropped trigger, duplicate, abnormal, extra/late, uint wrap and unpaired raw preservation passed.");
    }

    private static void TestLaneOptions(Ei400Settings initial, string root)
    {
        var s = initial.Copy();
        s.Archive.CaptureOnly = false;
        s.Archive.Marked = true;
        foreach (var c in s.Cameras) { c.ResultKey = "Result"; c.SaveMarked = true; }
        s.Cameras[1].ResultKey = "Measured";
        s.Cameras[0].SaveOk = false;
        s.Cameras[1].SaveUnknown = false;
        s.Cameras[2].SaveNg = false;
        s.Cameras[3].SaveMarked = false;
        s.Cameras[4].SaveOriginal = false;
        using var mat = new Mat(70, 100, MatType.CV_8UC1, Scalar.White);
        var a = Ei400Archive.Open(s, root, root, true);
        using (a)
        {
            for (int k = 0; k < 5; k++)
            {
                a.Capture(k, (ulong)k+1, mat);
                if (k == 1) a.Unrecognized(k, 2, mat);
                else a.Finish(k, (ulong)k+1, k != 2, null, k == 2 ? 1 : 0, mat);
            }
            a.RecordUnknown(new(1, false, 0, 0, 4, [1,2,3,4,5], null, false), 2);
        }
        var rows = Csv(a.Root, "逐拍结果.csv");
        Check(a.Written == 5 && a.Photos == 2 && a.Read(1).UnknownMask == 2 && a.Confirmed == 0 &&
            rows.Take(3).All(r => r[12] == "" && r[13] == "") &&
            rows[3][12].EndsWith(".png") && rows[3][13] == "" && rows[4][12] == "" && rows[4][13].EndsWith(".jpg"),
            "lane-specific filters");
        Console.WriteLine("Per-lane OK, NG, unknown, raw and marked controls keep all metadata without creating unwanted images.");
    }
}

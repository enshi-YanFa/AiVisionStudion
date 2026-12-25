using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using OpenCvSharp;
using System.Diagnostics;
using System.Globalization;
using System.IO;

internal static partial class Program
{
    private static void TestVotes()
    {
        var s = Ei400Simulation.Example();
        s.Cameras.Add(new Ei400Camera());
        s.Cameras[1].ResultKey = "Measured";
        var decisions = new List<Ei400Decision>();
        for (int mask = 0; mask < 16; mask++)
        {
            var tracker = new Ei400Tracker(s, new(0, 0, 0, 0, [0, 0, 0, 0, 0]), 0);
            tracker.Observe(new(1, 1, 0, 0, [1, 1, 1, 1, 1]), 5, 5);
            int expected = (mask & 1) | ((mask & 14) << 1);
            var size = new PartSize(1500 + mask * 31, 420 + mask * 7, null, null);
            foreach (int k in new[] { 4, 2, 3, 0, 1 })
            {
                ulong frame = (ulong)(k * 1000 + mask + 1);
                tracker.Accept(new(k, frame, 5, null));
                tracker.Accept(new(k, frame, 6, (expected & (1 << k)) == 0, k == 1 ? size : null));
                if (k != 1) Check(tracker.Take(7) == null, "command before all stations");
            }
            var command = tracker.Take(7);
            Check(command is { } d && d.NgMask == expected && d.Size == size && d.SizeStation == 1 &&
                d.Ok == (mask == 0) && d.Outlet == (mask == 0 ? 1 : 2), "unexpected vote");
            tracker.Observe(new(1, 1, 1, 0, [1, 1, 1, 1, 1]), 10, 10);
            decisions.Add(tracker.Last.Value);
        }
        using var csv = new StringWriter();
        Ei400Report.Write(csv, true, decisions);
        var lines = csv.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Check(lines.Length == 17 && lines.All(r => r.Split(',').Length == 21) &&
            lines.Skip(1).All(r => r.Contains(",CCD2,") && r.EndsWith(",,")), "report columns");
        Console.WriteLine("All 16 combinations of CCD1,3,4,5 passed; CCD2 received last without a reject vote.");
    }

    private static void TestFive(string config, int limit)
    {
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "FiveRun")).FullName;
        var vm = new MainViewModel(Path.Combine(root, "Settings")) { UseNativeKernel = false };
        try { RunFive(vm, root, config, limit); }
        finally { vm.Dispose(); }
    }

    private static void RunFive(MainViewModel vm, string root, string config, int limit)
    {
        string fixture = Path.Combine(root, "Five.aivs");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Five.aivs"), fixture, true);
        DriverCatalog.Load(Path.Combine(AppContext.BaseDirectory, "Assets", "driver_defs.json"));
        Check(DriverCatalog.Get(PartDimensionsOp.Id)?.Outputs.Any(o => o.Name == "LengthPx") == true, "dimension catalog");
        vm.OpenProject(fixture);
        vm.WriteRoot = root;
        vm.DeviceRuntime.Ei400Factory = _ => throw new Exception("Replay should not request a board");
        Check(vm.CheckReplay().SequenceEqual(new[] { "CCD1", "CCD2", "CCD3", "CCD4", "CCD5" }), "camera order");
        var board = vm.ReadDevices().Single(x => x.IsEi400).Ei400;
        Check(board.Cameras.Count == 5 && !board.Sort && board.Archive.Enabled &&
              board.Cameras[1].ResultKey == "Measured", "initial roles");
        var recipe = Ei400ReplayRecipe.Load(config);
        var replay = vm.PrepareReplay(recipe);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(limit * .2 + 90));
        long first = 0, last = 0;
        string archive = null;
        int count = 0, good = 0, late = 0;
        var ms = new List<double>();
        var results = new List<Ei400Decision>();
        var providers = new HashSet<string>();
        var verdicts = new Dictionary<string, bool>();
        try
        {
            replay.Run(batch =>
            {
                last = Stopwatch.GetTimestamp();
                if (count == 0) first = last;
                var d = batch.Result;
                Check(batch.Images.Length == 5 && d.SizeStation == 1 && d.Size is { WidthPx: > 0, LengthPx: > 0, LengthMm: null, WidthMm: null }, "size");
                Check(d.Size.LengthPx > d.Size.WidthPx && batch.Images[1].Size == d.Size, "size invalid");
                int mask = 0;
                for (int k = 0; k < 5; k++)
                {
                    var image = batch.Images[k];
                    var files = recipe.Lanes[k].Files;
                    Check(image.Path == files[count % files.Length] && image.Preview.Channels() == 3 &&
                          d.Frames[k] == (ulong)count + 1, "frame/part mapping");
                    if (k == 1) continue;
                    Check(image.Size == null && image.Provider is "CPU" or "GPU", "missing inference");
                    providers.Add(image.Provider);
                    bool ok = image.Regions == 0;
                    if (!ok) mask |= 1 << k;
                    if (verdicts.TryGetValue(image.Path, out bool previous)) Check(ok == previous, "inconsistent model result");
                    verdicts[image.Path] = ok;
                }
                if (mask == 0) good++;
                count++;
                Check(d.NgMask == mask && d.Part == count && d.CommandCount == count && d.Ok == (mask == 0) &&
                      d.Outlet == (mask == 0 ? 1 : 2) && good == batch.Good && count - good == batch.Rejected, "wrong decision");
                archive ??= batch.ArchivePath;
                Check(archive != null && archive == batch.ArchivePath, "save disabled");
                results.Add(d);
                late = batch.Overruns;
                ms.Add(batch.BatchMs);
                if (count % 80 == 0 || count == limit)
                    Console.WriteLine($"{count} parts: {good} OK / {count - good} NG, {batch.Rate:F2}/min, CCD2 {d.Size.Display}, {batch.Saved} frames saved before drain");
                if (count == limit) stop.Cancel();
            }, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Check(count == limit && !vm.IsDirty && !File.ReadAllText(fixture).Contains("chip-demo"), "unexpected stop or changed project");
        double rate = (count - 1) * 60 / Stopwatch.GetElapsedTime(first, last).TotalSeconds;
        Console.WriteLine($"Model {string.Join(", ", providers)}: {verdicts.Count} sources, {count * 4} inferences, {count} measurements. Observed {rate:F2} parts/min; ms mean {ms.Average():F2}, p95 {ms.Order().ElementAt((int)(.95 * count)):F2}, max {ms.Max():F2}; {late} missed intervals.");
        Console.WriteLine($"CCD2 L {results.Min(r => r.Size.LengthPx):F2}..{results.Max(r => r.Size.LengthPx):F2} W {results.Min(r => r.Size.WidthPx):F2}..{results.Max(r => r.Size.WidthPx):F2} px. {archive}");
        CheckFiles(archive, results, recipe);
        if (limit >= 80)
        {
            Check(good > 0 && good < count, "did not exercise both outlets");
            Check(results.Aggregate(0, (mask, d) => mask | d.NgMask) == 29, "some defect stations never flagged");
            Check(verdicts.Count == 46, "holdout source coverage");
            Console.WriteLine("Holdout file classes at runtime, for evaluation only: " +
                string.Join(", ", verdicts.GroupBy(p => (Path.GetFileName(Path.GetDirectoryName(p.Key)), p.Value)).Select(g => $"{g.Key} {g.Count()}")));
        }
    }

    private static void CheckFiles(string root, List<Ei400Decision> results, Ei400ReplayRecipe recipe)
    {
        var rows = File.ReadAllLines(Path.Combine(root, "逐拍结果.csv")).Skip(1).Select(x => x.Split(',')).ToArray();
        var parts = File.ReadAllLines(Path.Combine(root, "分选结果.csv")).Skip(1).Select(x => x.Split(',')).ToArray();
        Check(rows.Length == results.Count * 5 && parts.Length == results.Count, "incomplete records");
        var seen = new HashSet<(int, int)>();
        var pairs = new HashSet<(string, string)>();
        foreach (var row in rows)
        {
            int p = int.Parse(row[1]) - 1, k = int.Parse(row[2][3..]) - 1;
            var d = results[p];
            var part = parts[p];
            string state = k == 1 ? "测量成功" : ((d.NgMask & (1 << k)) != 0 ? "NG" : "OK");
            Check(row.Length == 14 && seen.Add((p, k)) && row[5] == state && ulong.Parse(row[3]) == d.Frames[k], "shot mismatch");
            Check(part.Length == 21 && part[1] == row[1] && part[2] == (d.Ok ? "OK" : "NG") &&
                part[11 + 2 * k] == state && part[12 + 2 * k] == row[3] && part[6] == "CCD2" &&
                part[7] == d.Size.LengthPx.ToString("F3", CultureInfo.InvariantCulture) && part[8] == d.Size.WidthPx.ToString("F3", CultureInfo.InvariantCulture) &&
                part[9] == "" && part[10] == "", "part mismatch");
            if (k == 1) Check(row[8] == part[7] && row[9] == part[8] && row[6] == "", "sizes in ledger");
            string folder = Path.Combine($"CCD{k + 1}", state) + Path.DirectorySeparatorChar;
            string stem = $"P{p + 1:D9}_{Path.GetFileName(root)}_CCD{k + 1}_{state}_F{row[3]}_";
            Check(row[12] == folder + stem + "原图.png" && row[13] == folder + stem + "结果.jpg", "common prefix or lane suffix");
            Check(row[12][..^6] == row[13][..^6] && row[12].StartsWith(folder) && row[13].StartsWith(folder) && File.Exists(Path.Combine(root, row[12])) &&
                  File.Exists(Path.Combine(root, row[13])), "missing or misfiled image");
            if (pairs.Add((row[12], row[13])))
            {
                var files = recipe.Lanes[k].Files;
                using var src = ReplayImage.Decode(files[p % files.Length], ImreadModes.Unchanged);
                using var raw = ReplayImage.Decode(Path.Combine(root, row[12]), ImreadModes.Unchanged);
                using var marked = ReplayImage.Decode(Path.Combine(root, row[13]), ImreadModes.Unchanged);
                Check(raw.Size() == src.Size() && Cv2.Norm(raw, src, NormTypes.INF) == 0, "raw pixels changed");
                Check(marked.Size() == src.Size() && marked.Channels() == 3, "invalid result image");
            }
        }
        Check(pairs.Count == rows.Length, "repeated shot did not have a unique file pair");
        Console.WriteLine($"Verified {rows.Length} frame records, {parts.Length} part records, {pairs.Count} distinct original/marked pairs.");
    }
}

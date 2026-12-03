using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiVisionStudio.Algorithm.Impl;

namespace AiVisionStudio.Services;

public sealed record WeldFolderOptions
{
    public string PhotoFolder { get; init; } = "";
    public string ScanFolder { get; init; } = "";
    public string PhotoSuffix { get; init; } = "";
    public string ScanSuffix { get; init; } = "";
    public int PollMs { get; init; } = 500;
    public int StableMs { get; init; } = 1500;
    public bool IncludeExisting { get; init; } = true;
    public bool IncludeSubfolders { get; init; }
    public bool RequireBothChanged { get; init; } = true;
    public bool UseListMapping { get; init; }
    public bool ResetHistory { get; init; }
    public bool KeepInputCopies { get; init; }
    public bool ContinueOnError { get; init; } = true;
}
public sealed record WeldFolderRecipe(WeldBatchItem Template, WeldFolderOptions Options, WeldBatchItem[] Mappings = null);
public sealed record WeldFolderProgress(string Phase, string Message, int Waiting, int Completed, WeldBatchItem Item = null, WeldBatchResult Result = null);

/// <summary>Polling plus filesystem notifications. Files are locked only while snapshotting;
/// detectors consume immutable snapshots, never a half-written acquisition file.</summary>
public sealed class WeldFolderMonitor
{
    private sealed record Stamp(long Length, long Modified, long Created)
    {
        public static Stamp Read(string path) { var f = new FileInfo(path); return new(f.Length, f.LastWriteTimeUtc.Ticks, f.CreationTimeUtc.Ticks); }
    }
    private sealed class Observed(Stamp stamp) { public Stamp Stamp = stamp; public DateTime Since = DateTime.UtcNow; public string Hash; }
    private sealed record Completed(string PhotoVersion, string ScanVersion, string State, string ResultFolder);
    private sealed record Job(string Key, WeldBatchItem Item);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".bmp", ".png", ".jpg", ".jpeg", ".tif", ".tiff" };
    private int running;
    public bool IsRunning => Volatile.Read(ref running) != 0;

    public static void Validate(WeldFolderRecipe recipe, string output)
    {
        if (recipe?.Template == null || recipe.Options == null) throw new ArgumentException("未配置文件夹检测配方");
        var o = recipe.Options;
        if (o.PollMs is < 100 or > 60000 || o.StableMs < o.PollMs || o.StableMs > 60000) throw new ArgumentException("扫描间隔需为 100~60000 ms，文件稳定时间不能小于扫描间隔");
        if (o.PhotoSuffix.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || o.ScanSuffix.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new ArgumentException("配对后缀不能包含路径或通配符");
        void Template(WeldBatchItem t)
        {
            if (t == null || !Path.IsPathFullyQualified(t.ProjectPath) || WeldBatchItem.SingleOperator(t.ProjectYaml).Driver != $"Seal {t.Mode} Inspection") throw new ArgumentException("配方类型或路径无效");
            if (t.Mode != recipe.Template.Mode) throw new ArgumentException("文件夹配方中的检测模式必须相同");
        }
        Template(recipe.Template);
        if (o.UseListMapping)
        {
            if (recipe.Mappings == null || recipe.Mappings.Length == 0) throw new ArgumentException("按列表映射需要先载入配对列表");
            foreach (var t in recipe.Mappings)
            {
                Template(t);
                if (t.Mode != "3D" && string.IsNullOrWhiteSpace(t.PhotoFile) || t.Mode != "2D" && string.IsNullOrWhiteSpace(t.ScanFile)) throw new ArgumentException("映射列表存在缺少输入的行");
            }
            if (recipe.Mappings.Select(t => t.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != recipe.Mappings.Length) throw new ArgumentException("映射列表样本名不能重复");
        }
        string Normalize(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var result = Normalize(output);
        foreach (string dir in InputFolders(recipe))
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) throw new DirectoryNotFoundException("监控文件夹不存在：" + dir);
            var input = Normalize(dir);
            if (result.StartsWith(input, StringComparison.OrdinalIgnoreCase) || input.StartsWith(result, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("结果目录与监控目录必须分开，不能互相包含，避免结果被再次检测");
        }
    }
    private static IEnumerable<string> InputFolders(WeldFolderRecipe r)
    {
        if (r.Template.Mode != "3D") yield return r.Options.PhotoFolder;
        if (r.Template.Mode != "2D") yield return r.Options.ScanFolder;
    }
    public async Task<WeldBatchSummary> RunAsync(WeldFolderRecipe recipe, string outputRoot, Func<WeldFolderProgress, Task> progress = null, CancellationToken token = default)
    {
        if (Interlocked.Exchange(ref running, 1) != 0) throw new InvalidOperationException("文件夹监控已经运行");
        try
        {
            Validate(recipe, outputRoot);
            // Snapshot arrays and normalize paths so changes in the editor cannot mutate a running recipe.
            recipe = recipe with { Mappings = recipe.Mappings?.ToArray(), Options = recipe.Options with {
                PhotoFolder = recipe.Template.Mode == "3D" ? "" : Path.GetFullPath(recipe.Options.PhotoFolder),
                ScanFolder = recipe.Template.Mode == "2D" ? "" : Path.GetFullPath(recipe.Options.ScanFolder) } };
            return await Task.Run(() => WatchAsync(recipe, Path.GetFullPath(outputRoot), progress, token)).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref running, 0); }
    }
    private static async Task<WeldBatchSummary> WatchAsync(WeldFolderRecipe recipe, string output, Func<WeldFolderProgress, Task> progress, CancellationToken token)
    {
        var o = recipe.Options; bool image = recipe.Template.Mode != "3D", scan = recipe.Template.Mode != "2D";
        string identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new {
            recipe.Template, o.PhotoFolder, o.ScanFolder, o.PhotoSuffix, o.ScanSuffix, o.IncludeSubfolders, o.UseListMapping, o.RequireBothChanged,
            Mappings = o.UseListMapping ? recipe.Mappings : null }))));
        string stateFolder = Path.Combine(output, ".folder-state"); Directory.CreateDirectory(stateFolder);
        string checkpointPath = Path.Combine(stateFolder, identity + ".json");
        using var ownership = new FileStream(Path.Combine(stateFolder, identity + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var done = new Dictionary<string, Completed>(StringComparer.OrdinalIgnoreCase);
        if (!o.ResetHistory && File.Exists(checkpointPath))
            done = new(JsonSerializer.Deserialize<Dictionary<string, Completed>>(File.ReadAllText(checkpointPath), JsonOptions) ?? new(), StringComparer.OrdinalIgnoreCase);
        string folder = Path.Combine(output, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-watch-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        AtomicJson(Path.Combine(folder, "folder-recipe.json"), recipe);
        using var csv = new StreamWriter(Path.Combine(folder, "results.csv"), false, new UTF8Encoding(true)) { AutoFlush = true };
        csv.WriteLine("sequence,name,mode,state,2d_candidates,3d_candidates,elapsed_ms,message,photo,scan,result_folder");
        var observed = new Dictionary<string, Observed>(StringComparer.OrdinalIgnoreCase);
        var baseline = new Dictionary<string, (Stamp Photo, Stamp Scan)>(StringComparer.OrdinalIgnoreCase);
        var dirty = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var watchers = new List<FileSystemWatcher>(); int reset = 0;
        using var session = new SealInferenceSession();
        int completed = 0, errors = 0, ng = 0, review = 0; bool cancelled = false, firstScan = true, stop = false;
        string lastIdle = null;
        async Task Notify(string phase, string message, int waiting = 0, WeldBatchItem item = null, WeldBatchResult result = null)
        { if (progress != null) await progress(new(phase, message, waiting, completed, item, result)).ConfigureAwait(false); }
        try
        {
            foreach (string path in InputFolders(recipe).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var watcher = new FileSystemWatcher(path) { IncludeSubdirectories = o.IncludeSubfolders, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime };
                watcher.Created += (_, e) => dirty[e.FullPath] = 1; watcher.Changed += (_, e) => dirty[e.FullPath] = 1;
                watcher.Deleted += (_, e) => dirty[e.FullPath] = 1;
                watcher.Renamed += (_, e) => { dirty[e.OldFullPath] = 1; dirty[e.FullPath] = 1; };
                watcher.Error += (_, _) => Interlocked.Exchange(ref reset, 1);
                watchers.Add(watcher); watcher.EnableRaisingEvents = true;
            }
            while (!stop)
            {
                token.ThrowIfCancellationRequested();
                if (Interlocked.Exchange(ref reset, 0) != 0) observed.Clear();
                foreach (string path in dirty.Keys) if (dirty.TryRemove(path, out _)) observed.Remove(path);
                List<string> photos, scans;
                try { photos = image ? Enumerate(o.PhotoFolder, o.IncludeSubfolders, false) : []; scans = scan ? Enumerate(o.ScanFolder, o.IncludeSubfolders, true) : []; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { await Notify("等待目录恢复", "目录读取失败，将自动重试：" + ex.Message); await Task.Delay(o.PollMs, token); continue; }
                var present = photos.Concat(scans).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (string old in observed.Keys.Where(p => !present.Contains(p)).ToArray()) observed.Remove(old);
                foreach (string path in present)
                {
                    try { var stamp = Stamp.Read(path); if (!observed.TryGetValue(path, out var previous) || previous.Stamp != stamp) observed[path] = new(stamp); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { observed.Remove(path); }
                }
                var (jobs, ambiguous) = Pair(recipe, photos, scans);
                if (firstScan && !o.IncludeExisting)
                    foreach (var job in jobs.Where(j => Complete(j.Item))) baseline[job.Key] = (GetStamp(job.Item.PhotoFile), GetStamp(job.Item.ScanFile));
                if (firstScan) { firstScan = false; await Notify("监控中", "监控已启动，等待文件写入并稳定"); }
                int waiting = ambiguous; var waitingNames = new List<string>();
                foreach (var job in jobs)
                {
                    token.ThrowIfCancellationRequested(); var item = job.Item;
                    if (!Complete(item)) { waiting++; if (waitingNames.Count < 3) waitingNames.Add(item.Name + (string.IsNullOrEmpty(item.PhotoFile) ? " 等待 2D" : " 等待 3D")); continue; }
                    if (baseline.TryGetValue(job.Key, out var old) && old.Photo == GetStamp(item.PhotoFile) && old.Scan == GetStamp(item.ScanFile)) continue;
                    if (!Ready(item.PhotoFile) || !Ready(item.ScanFile)) { waiting++; continue; }
                    var inputs = new List<(string Path, FileStream Stream, Observed Observation)>();
                    try
                    {
                        foreach (string path in new[] { item.PhotoFile, item.ScanFile }.Where(p => !string.IsNullOrEmpty(p)))
                        {
                            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                            var observation = observed[path]; inputs.Add((path, stream, observation));
                            if (Stamp.Read(path) != observation.Stamp) throw new IOException("文件仍在更新");
                            observation.Hash ??= Convert.ToHexString(await SHA256.HashDataAsync(stream, token)); stream.Position = 0;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { foreach (var input in inputs) input.Stream.Dispose(); waiting++; continue; }
                    catch { foreach (var input in inputs) input.Stream.Dispose(); throw; }
                    string Version(string path) => string.IsNullOrEmpty(path) ? "" : JsonSerializer.Serialize(observed[path].Stamp) + ":" + observed[path].Hash;
                    string photoVersion = Version(item.PhotoFile), scanVersion = Version(item.ScanFile);
                    bool alreadyDone = done.TryGetValue(job.Key, out var previousDone);
                    bool photoChanged = !alreadyDone || previousDone.PhotoVersion != photoVersion, scanChanged = !alreadyDone || previousDone.ScanVersion != scanVersion;
                    if (alreadyDone && !photoChanged && !scanChanged || alreadyDone && image && scan && o.RequireBothChanged && (!photoChanged || !scanChanged))
                    {
                        foreach (var input in inputs) input.Stream.Dispose();
                        if (photoChanged || scanChanged) { waiting++; if (waitingNames.Count < 3) waitingNames.Add(item.Name + " 等待另一路更新"); }
                        continue;
                    }
                    string itemFolder = Path.Combine(folder, $"{completed + 1:D6}"); Directory.CreateDirectory(itemFolder);
                    var snapshots = new List<string>(); WeldBatchResult result;
                    try
                    {
                        string photoCopy = "", scanCopy = "";
                        try
                        {
                            foreach (var input in inputs)
                            {
                                bool isPhoto = input.Path == item.PhotoFile;
                                string target = Path.Combine(itemFolder, (isPhoto ? "source-2d" : "source-3d") + Path.GetExtension(input.Path)); snapshots.Add(target);
                                using (var writer = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None)) await input.Stream.CopyToAsync(writer, token);
                                if (isPhoto) photoCopy = target; else scanCopy = target;
                            }
                        }
                        finally { foreach (var input in inputs) input.Stream.Dispose(); }
                        AtomicJson(Path.Combine(itemFolder, "source.json"), new { Item = item, PhotoVersion = photoVersion, ScanVersion = scanVersion, CapturedUtc = DateTime.UtcNow });
                        await Notify("检测中", "正在检测：" + item.Name, waiting, item);
                        result = WeldBatchRunner.Execute(item with { PhotoFile = photoCopy, ScanFile = scanCopy }, completed, 1, itemFolder, session, token);
                    }
                    catch (Exception ex) when (token.IsCancellationRequested)
                    { AtomicJson(Path.Combine(itemFolder, "result.json"), new { State = "CANCELLED" }); await Notify("已停止", "已取消当前检测", waiting, item); throw new OperationCanceledException("监控已停止", ex, token); }
                    catch (Exception ex)
                    { result = new(completed, 1, item.Name, item.Mode, "ERROR", 0, 0, 0, ex.Message, itemFolder); AtomicJson(Path.Combine(itemFolder, "result.json"), result); }
                    finally
                    {
                        foreach (var input in inputs) input.Stream.Dispose();
                        if (!o.KeepInputCopies) foreach (string path in snapshots) { try { File.Delete(path); } catch (IOException) { } }
                    }
                    // Persist only a finished attempt; cancellation is retried after restarting.
                    done[job.Key] = new(photoVersion, scanVersion, result.State, itemFolder); AtomicJson(checkpointPath, done);
                    completed++; if (result.State == "ERROR") errors++; if (result.State == "NG") ng++; if (result.State == "REVIEW") review++;
                    csv.WriteLine(string.Join(",", new[] { completed.ToString(), item.Name, item.Mode, result.State, result.AppearanceCount.ToString(), result.GeometryCount.ToString(), result.ElapsedMs.ToString("F2", System.Globalization.CultureInfo.InvariantCulture), result.Message, item.PhotoFile, item.ScanFile, result.Folder }.Select(WeldBatchRunner.Csv)));
                    await Notify("完成", $"已检测 {completed} 项，NG {ng}，REVIEW {review}，错误 {errors}", waiting, item, result); lastIdle = null;
                    if (result.State == "ERROR" && !o.ContinueOnError) { stop = true; break; }
                }
                string idle = $"监控中 · 已检测 {completed} 项 · 等待写完 / 配对 {waiting} 项" + (ambiguous > 0 ? $" · {ambiguous} 个同名冲突，请使用唯一文件名" : "") + (waitingNames.Count > 0 ? " · " + string.Join("；", waitingNames) : "");
                if (!stop && idle != lastIdle) { await Notify("等待文件", idle, waiting); lastIdle = idle; }
                if (!stop) await Task.Delay(o.PollMs, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { cancelled = true; }
        finally { foreach (var watcher in watchers) watcher.Dispose(); }
        var summary = new WeldBatchSummary(folder, completed, errors, ng, review, cancelled, session.ModelLoads); AtomicJson(Path.Combine(folder, "summary.json"), summary); return summary;

        Stamp GetStamp(string path) => !string.IsNullOrEmpty(path) && observed.TryGetValue(path, out var obs) ? obs.Stamp : null;
        bool Ready(string path) => string.IsNullOrEmpty(path) || observed.TryGetValue(path, out var obs) && obs.Stamp.Length > 0 && (DateTime.UtcNow - obs.Since).TotalMilliseconds >= o.StableMs;
        bool Complete(WeldBatchItem item) => (!image || !string.IsNullOrEmpty(item.PhotoFile)) && (!scan || !string.IsNullOrEmpty(item.ScanFile));
    }
    private static List<string> Enumerate(string root, bool recursive, bool scan) => Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = recursive, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint })
        .Where(p => scan ? Path.GetExtension(p).Equals(".ecd", StringComparison.OrdinalIgnoreCase) : ImageExtensions.Contains(Path.GetExtension(p))).Order(StringComparer.OrdinalIgnoreCase).ToList();

    private static (List<Job> Jobs, int Ambiguous) Pair(WeldFolderRecipe r, List<string> photos, List<string> scans)
    {
        string Key(string path, string root, string suffix)
        {
            string relative = Path.ChangeExtension(Path.GetRelativePath(root, path), null);
            return suffix.Length == 0 ? relative : relative.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? relative[..^suffix.Length] : null;
        }
        var jobs = new List<Job>(); int ambiguous = 0;
        var photoMap = photos.GroupBy(p => r.Options.UseListMapping ? Path.GetFileName(p) : Key(p, r.Options.PhotoFolder, r.Options.PhotoSuffix), StringComparer.OrdinalIgnoreCase).Where(g => !string.IsNullOrEmpty(g.Key)).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
        var scanMap = scans.GroupBy(p => r.Options.UseListMapping ? Path.GetFileName(p) : Key(p, r.Options.ScanFolder, r.Options.ScanSuffix), StringComparer.OrdinalIgnoreCase).Where(g => !string.IsNullOrEmpty(g.Key)).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
        var candidates = r.Options.UseListMapping ? r.Mappings.Select(t => (t.Name, Template: t, PhotoKey: Path.GetFileName(t.PhotoFile), ScanKey: Path.GetFileName(t.ScanFile)))
            : photoMap.Keys.Concat(scanMap.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Select(k => (k, Template: r.Template with { Name = k }, PhotoKey: k, ScanKey: k));
        foreach (var (key, template, photoKey, scanKey) in candidates)
        {
            var pp = photoMap.GetValueOrDefault(photoKey ?? "") ?? []; var ss = scanMap.GetValueOrDefault(scanKey ?? "") ?? [];
            if (pp.Length > 1 || ss.Length > 1) { ambiguous++; continue; }
            if (pp.Length == 0 && ss.Length == 0) continue;
            jobs.Add(new(key, template with { PhotoFile = pp.FirstOrDefault() ?? "", ScanFile = ss.FirstOrDefault() ?? "" }));
        }
        return (jobs.OrderBy(j => j.Key, StringComparer.OrdinalIgnoreCase).ToList(), ambiguous);
    }
    private static void AtomicJson<T>(string path, T value)
    {
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value, JsonOptions)); File.Move(path + ".tmp", path, true);
    }
}

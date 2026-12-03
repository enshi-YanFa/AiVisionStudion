using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace AiVisionStudio.Services;

public static partial class ProductionArchive
{
    private const string StampFormat = "yyyyMMdd_HHmmssfff";
    private static readonly TimeSpan ReconciliationInterval = TimeSpan.FromMinutes(5);
    private static readonly Regex FlatName = new(
        @"^(?<stamp>[0-9]{8}_[0-9]{9})_.{1,60}_(?<status>OK|NG)_(?:原图|结果图)(?:_(?:[2-9]|[1-9][0-9]+))?\.jpg\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly EnumerationOptions SafeEnumeration = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
    };

    // Length is the sum of the owned payloads for an old, manifest-backed batch.
    private sealed record ArchiveEntry(string Path, DateTime Stamp, long Length, bool Legacy = false);
    private sealed class CapacityIndex
    {
        private readonly SortedSet<ArchiveEntry> _files = new(Comparer<ArchiveEntry>.Create((a, b) =>
        {
            int stamp = a.Stamp.CompareTo(b.Stamp);
            return stamp != 0 ? stamp : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
        }));
        public long Bytes { get; private set; }
        public ArchiveEntry Oldest => _files.Min;
        public void Add(ArchiveEntry entry)
        {
            if (_files.Add(entry)) Bytes += entry.Length;
        }
        public void Remove(ArchiveEntry entry)
        {
            if (_files.Remove(entry)) Bytes -= entry.Length;
        }
    }

    private sealed class Maintenance
    {
        public readonly object PruneGate = new();
        public readonly HashSet<string> ActiveStages = new(StringComparer.OrdinalIgnoreCase);
        public ProductionArchiveOptions Policy;
        public DateOnly? CheckedDay;
        public CapacityIndex Capacity;
        public List<ArchiveEntry> PublishedDuringScan;
        public DateTimeOffset NextScan;
        public DateTimeOffset RetryAfter;
        public bool Busy;
        public long TimeRevision;
        public long ModeRevision;
        public string Warning;
    }

    /// <summary>新图落盘后只更新容量索引；第一次使用容量策略以及定期对账时才扫描目录。</summary>
    private static void ScheduleMaintenance(ProductionArchiveOptions options, Maintenance state, long bytes, string path)
    {
        var now = DateTimeOffset.Now;
        lock (state)
        {
            if (state.Policy != options)
            {
                if (state.Policy?.RetentionMode != options.RetentionMode) state.ModeRevision++;
                state.Policy = options;
                state.CheckedDay = null;
                state.RetryAfter = default;
                if (options.RetentionMode == "Time") state.Capacity = null;
            }
            var stamp = DateTime.ParseExact(Path.GetFileName(path)[..18], StampFormat, CultureInfo.InvariantCulture);
            if (options.RetentionMode == "Capacity")
            {
                var entry = new ArchiveEntry(path, stamp, bytes);
                state.Capacity?.Add(entry);
                state.PublishedDuringScan?.Add(entry);
            }
            else
            {
                var date = DateOnly.FromDateTime(stamp);
                if (stamp.Hour < options.DayStartHour) date = date.AddDays(-1);
                if (date.DayNumber < Cutoff(options, now)) { state.CheckedDay = null; state.TimeRevision++; }
            }
            if (state.Busy || !Due(state, now)) return;
            state.Busy = true;
        }
        _ = Task.Run(() => RunMaintenance(state));
    }

    private static bool Due(Maintenance state, DateTimeOffset now)
    {
        if (now < state.RetryAfter) return false;
        return state.Policy.RetentionMode == "Capacity"
            ? state.Capacity == null || now >= state.NextScan || state.Capacity.Bytes > state.Policy.MaxBytes
            : state.CheckedDay != ProductionDay(state.Policy, now);
    }

    private static void RunMaintenance(Maintenance state)
    {
        while (true)
        {
            var now = DateTimeOffset.Now;
            ProductionArchiveOptions policy;
            lock (state)
            {
                if (!Due(state, now)) { state.Busy = false; return; }
                policy = state.Policy;
            }
            try
            {
                lock (state.PruneGate) ApplyRetention(policy, state, now, false, CancellationToken.None);
            }
            catch (Exception ex)
            {
                lock (state)
                {
                    if (state.Policy != policy) continue;
                    state.RetryAfter = now.AddMinutes(1);
                    state.Warning = "生产归档清理失败：" + ex.Message;
                    Trace.TraceWarning(state.Warning);
                }
            }
        }
    }

    public static string TakeMaintenanceWarning(string rootDirectory)
    {
        if (!Roots.TryGetValue(Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory)), out var state)) return null;
        lock (state) { var warning = state.Warning; state.Warning = null; return warning; }
    }

    /// <summary>按指定策略同步对账和清理，仅处理约定层级中的归档 JPG 或经过校验的旧版清单。</summary>
    public static void PruneExpired(ProductionArchiveOptions options, DateTimeOffset now, CancellationToken token = default)
    {
        string root = Validate(options);
        if (!Directory.Exists(root)) return;
        var state = Roots.GetOrAdd(root, _ => new());
        lock (state.PruneGate) ApplyRetention(options, state, now, true, token);
    }

    private static int Cutoff(ProductionArchiveOptions options, DateTimeOffset now)
        => ProductionDay(options, now).DayNumber - (options.RetentionDays - 1);

    private static void ApplyRetention(ProductionArchiveOptions policy, Maintenance state, DateTimeOffset now, bool force, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string root = Validate(policy);
        RejectLink(root);
        if (policy.RetentionMode == "Time")
        {
            long revision;
            lock (state) revision = state.TimeRevision;
            foreach (var entry in Scan(root, Cutoff(policy, now), state, token))
            {
                lock (state)
                {
                    if (!force && state.Policy != policy) return;
                    RemoveEntry(root, entry);
                }
            }
            lock (state)
                if (state.Policy == policy && state.TimeRevision == revision) state.CheckedDay = ProductionDay(policy, now);
            return;
        }

        CapacityIndex index;
        bool rescan;
        long modeRevision;
        lock (state)
        {
            if (!force && policy != state.Policy) return;
            index = state.Capacity;
            modeRevision = state.ModeRevision;
            rescan = force || index == null || now >= state.NextScan;
            if (rescan) state.PublishedDuringScan = [];
        }
        if (rescan)
        {
            try
            {
                index = new CapacityIndex();
                foreach (var entry in Scan(root, null, state, token)) index.Add(entry);
                lock (state)
                {
                    foreach (var entry in state.PublishedDuringScan) index.Add(entry);
                    state.PublishedDuringScan = null;
                    if (state.Policy?.RetentionMode == "Capacity" && state.ModeRevision == modeRevision)
                    {
                        state.Capacity = index;
                        state.NextScan = now + ReconciliationInterval;
                    }
                }
            }
            finally { lock (state) state.PublishedDuringScan = null; }
        }
        while (true)
        {
            token.ThrowIfCancellationRequested();
            lock (state)
            {
                if (!force && state.Policy != policy || index.Bytes <= policy.MaxBytes) return;
                var oldest = index.Oldest;
                RemoveEntry(root, oldest);
                index.Remove(oldest);
            }
        }
    }

    private static IEnumerable<ArchiveEntry> Scan(string root, int? cutoff, Maintenance state, CancellationToken token)
    {
        foreach (string datePath in Directories(root))
        {
            token.ThrowIfCancellationRequested();
            if (!DateOnly.TryParseExact(Path.GetFileName(datePath), DateFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day)) continue;
            bool inspectPayloads = !cutoff.HasValue || day.DayNumber < cutoff.Value;
            foreach (string shift in Directories(datePath))
            {
                if (Path.GetFileName(shift) is not ("白班" or "夜班")) continue;
                foreach (string result in Directories(shift))
                {
                    string status = Path.GetFileName(result);
                    if (status is not ("OK" or "NG")) continue;
                    IEnumerable<string> leaves = status == "OK" ? [result] : Directories(result);
                    foreach (var leaf in leaves)
                    {
                        string pattern = inspectPayloads ? "*.jpg" : PendingPrefix + "*.jpg";
                        foreach (var path in Entries(leaf, false, pattern))
                        {
                            token.ThrowIfCancellationRequested();
                            if (Path.GetFileName(path).StartsWith(PendingPrefix, StringComparison.Ordinal))
                                PruneOrphanStage(root, path, state);
                            else if (inspectPayloads && TryStamp(Path.GetFileName(path), day, status, out var time) && TryLength(path, out long length))
                                yield return new ArchiveEntry(path, time, length);
                        }
                        if (inspectPayloads)
                        {
                            foreach (var path in Directories(leaf))
                            {
                                token.ThrowIfCancellationRequested();
                                var legacy = ReadLegacy(path, day, status, false);
                                if (legacy != null) yield return legacy;
                            }
                        }
                        if (status == "NG") RetireGroupMarker(root, leaf, state);
                    }
                    RetireGroupMarker(root, result, state);
                }
                RetireGroupMarker(root, shift, state);
            }
            RetireGroupMarker(root, datePath, state);
        }
    }

    private static IEnumerable<string> Directories(string parent)
        => Entries(parent, true);

    // A consumed leaf can disappear while its parent enumeration is still in progress.
    private static IEnumerable<string> Entries(string parent, bool directories, string pattern = "*.jpg")
    {
        IEnumerator<string> entries;
        try
        {
            RejectLink(parent);
            entries = (directories ? Directory.EnumerateDirectories(parent, "*", SafeEnumeration)
                : Directory.EnumerateFiles(parent, pattern, SafeEnumeration)).GetEnumerator();
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 2 or 3) { yield break; }
        using (entries)
        {
            while (true)
            {
                bool more;
                try { more = entries.MoveNext(); }
                catch (IOException ex) when ((ex.HResult & 0xffff) is 2 or 3) { yield break; }
                if (!more) yield break;
                yield return entries.Current;
            }
        }
    }

    private static bool TryStamp(string name, DateOnly day, string status, out DateTime stamp)
    {
        stamp = default;
        var match = FlatName.Match(name);
        if (!match.Success || match.Groups["status"].Value != status ||
            !DateTime.TryParseExact(match.Groups["stamp"].Value, StampFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out stamp)) return false;
        int offset = DateOnly.FromDateTime(stamp).DayNumber - day.DayNumber;
        return offset is 0 or 1;
    }

    private static bool TryLength(string path, out long bytes)
    {
        var file = new FileInfo(path);
        bytes = 0;
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        bytes = file.Length;
        return true;
    }

    private static void PruneOrphanStage(string root, string path, Maintenance state)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        if (Path.GetExtension(path) != ".jpg" || !Guid.TryParseExact(stem[PendingPrefix.Length..], "N", out _)) return;
        var file = new FileInfo(path);
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
            DateTime.UtcNow - file.LastWriteTimeUtc < TimeSpan.FromDays(1)) return;
        lock (state)
        {
            if (state.ActiveStages.Contains(path) || !RealDirectory(root, file.DirectoryName!)) return;
            try
            {
                // An open encoder in a second process makes the exclusive open fail.
                using (var lease = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(lease.SafeFileHandle) < TimeSpan.FromDays(1)) return;
                }
                File.Delete(path);
                RemoveEmptyParents(root, file.DirectoryName!);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 2 or 3 or 32 or 33) { }
        }
    }

    private static void RetireGroupMarker(string root, string path, Maintenance state)
    {
        if (!File.Exists(Path.Combine(path, GroupMarker))) return;
        lock (state)
            if (RealDirectory(root, path) && DeleteLegacyMarker(path)) DeleteEmptyDirectory(path);
    }

    private static bool RealDirectory(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar).Contains("..")) return false;
        RejectLink(root);
        var current = root;
        foreach (string part in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if (!Directory.Exists(current)) return false;
            RejectLink(current);
        }
        return true;
    }

    private static ArchiveEntry ReadLegacy(string path, DateOnly day, string status, bool delete)
    {
        string name = Path.GetFileName(path);
        bool pending = name.StartsWith(PendingPrefix, StringComparison.Ordinal);
        if (pending)
        {
            if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(path) < TimeSpan.FromDays(1)) return null;
            name = name[PendingPrefix.Length..];
        }
        if (name.Length != 42 || name[9] != '_' || !name[..9].All(char.IsAsciiDigit) ||
            !Guid.TryParseExact(name[10..], "N", out _)) return null;
        string manifest = Path.Combine(path, Manifest);
        try
        {
            if (!TryLength(manifest, out _)) return null;
            long total = 0;
            DateTime stamp;
            using (var reader = new StreamReader(new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.None)))
            {
                if (reader.ReadLine() != Signature) return null;
                string stem = reader.ReadLine();
                if (!SimpleName(stem) || !TryStamp(stem + "原图.jpg", day, status, out stamp) ||
                    stamp.ToString("HHmmssfff", CultureInfo.InvariantCulture) != name[..9]) return null;
                string role;
                while ((role = reader.ReadLine()) != null)
                {
                    if (!SimpleName(role) || string.IsNullOrEmpty(Path.GetExtension(role))) continue;
                    var payload = Path.Combine(path, stem + role);
                    if (!TryLength(payload, out long size)) continue;
                    total += size;
                    if (delete) File.Delete(payload);
                }
            }
            if (delete) { File.Delete(manifest); DeleteEmptyDirectory(path); }
            return new ArchiveEntry(path, stamp, total, true);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 2 or 3 || pending && (ex.HResult & 0xffff) is 32 or 33) { return null; }
    }

    private static void RemoveEntry(string root, ArchiveEntry entry)
    {
        string parent = Path.GetDirectoryName(entry.Path)!;
        string[] parts = Path.GetRelativePath(root, parent).Split(Path.DirectorySeparatorChar);
        if (parts.Length is not (3 or 4) || !DateOnly.TryParseExact(parts[0], DateFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var day) || parts[1] is not ("白班" or "夜班") ||
            !(parts[2] == "OK" && parts.Length == 3 || parts[2] == "NG" && parts.Length == 4)) return;
        try
        {
            if (!RealDirectory(root, parent)) return;
            if (entry.Legacy)
            {
                if (Directory.Exists(entry.Path)) { RejectLink(entry.Path); ReadLegacy(entry.Path, day, parts[2], true); }
            }
            else if (TryLength(entry.Path, out _)) File.Delete(entry.Path);
            RemoveEmptyParents(root, parent);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 2 or 3) { /* Another process already removed the item. */ }
    }

    private static void RemoveEmptyParents(string root, string current)
    {
        while (!current.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            if (!DeleteEmptyDirectory(current)) break;
            current = Path.GetDirectoryName(current)!;
        }
    }

    // The item manifest, not the obsolete group marker, identifies and protects every legacy batch.
    private static bool DeleteLegacyMarker(string path)
    {
        string marker = Path.Combine(path, GroupMarker);
        try
        {
            if (!TryLength(marker, out long size) || size > 128 || File.ReadAllText(marker) != Signature) return false;
            File.Delete(marker);
            return true;
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 2 or 3) { return false; }
    }

    private static bool DeleteEmptyDirectory(string path)
    {
        if (!Directory.Exists(path)) return true;
        DeleteLegacyMarker(path);
        if (Directory.EnumerateFileSystemEntries(path).Any()) return false;
        try { Directory.Delete(path, recursive: false); return true; }
        catch (IOException ex) when ((ex.HResult & 0xffff) == 145) { return false; }
    }
}

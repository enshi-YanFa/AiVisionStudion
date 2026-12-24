using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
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
        public DateOnly? CheckedLegacyDay;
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
    private static void ScheduleMaintenance(ProductionArchiveOptions options, Maintenance state, long bytes, string path, DateTime stamp)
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
            stamp = stamp.AddTicks(-(stamp.Ticks % TimeSpan.TicksPerMillisecond));
            if (options.RetentionMode == "Capacity")
            {
                var entry = new ArchiveEntry(path, stamp, bytes);
                state.Capacity?.Add(entry);
                state.PublishedDuringScan?.Add(entry);
            }
            else
            {
                if (DateOnly.FromDateTime(stamp).DayNumber < Cutoff(options, DateOnly.FromDateTime(now.DateTime)))
                { state.CheckedDay = null; state.TimeRevision++; }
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
            : state.CheckedDay != DateOnly.FromDateTime(now.DateTime) ||
                !state.Policy.DirectDirectory && state.CheckedLegacyDay != LegacyProductionDay(state.Policy, now);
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
        => TakeMaintenanceWarning(rootDirectory, false);

    public static string TakeMaintenanceWarning(string rootDirectory, bool directDirectory)
    {
        if (!LayoutRoots(directDirectory).TryGetValue(Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory)), out var state)) return null;
        lock (state) { var warning = state.Warning; state.Warning = null; return warning; }
    }

    /// <summary>按指定布局同步清理。直接存图仅处理根目录内有专用标记的 JPG。</summary>
    public static void PruneExpired(ProductionArchiveOptions options, DateTimeOffset now, CancellationToken token = default)
    {
        string root = Validate(options);
        if (!Directory.Exists(root)) return;
        var state = LayoutRoots(options.DirectDirectory).GetOrAdd(root, _ => new());
        lock (state.PruneGate) ApplyRetention(options, state, now, true, token);
    }

    private static int Cutoff(ProductionArchiveOptions options, DateOnly day)
        => day.DayNumber - (options.RetentionDays - 1);

    private static void ApplyRetention(ProductionArchiveOptions policy, Maintenance state, DateTimeOffset now, bool force, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string root = Validate(policy);
        RejectLink(root);
        if (policy.RetentionMode == "Time")
        {
            var day = DateOnly.FromDateTime(now.DateTime);
            var legacyDay = LegacyProductionDay(policy, now);
            long revision;
            lock (state) revision = state.TimeRevision;
            foreach (var entry in Scan(root, policy.DirectDirectory, (Cutoff(policy, day), Cutoff(policy, legacyDay)), state, token))
            {
                lock (state)
                {
                    if (!force && state.Policy != policy) return;
                    RemoveEntry(root, policy.DirectDirectory, entry);
                }
            }
            lock (state)
                if (state.Policy == policy && state.TimeRevision == revision)
                {
                    state.CheckedDay = day;
                    state.CheckedLegacyDay = legacyDay;
                }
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
                foreach (var entry in Scan(root, policy.DirectDirectory, null, state, token)) index.Add(entry);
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
                RemoveEntry(root, policy.DirectDirectory, oldest);
                index.Remove(oldest);
            }
        }
    }

    private static IEnumerable<ArchiveEntry> Scan(string root, bool direct, (int Calendar, int Legacy)? cutoffs, Maintenance state, CancellationToken token)
    {
        if (direct)
        {
            foreach (string path in Entries(root, false))
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                if (name.StartsWith(PendingPrefix, StringComparison.Ordinal))
                {
                    PruneOrphanStage(root, path, state);
                    continue;
                }
                // High-throughput stations can keep millions of images. The usual
                // timestamp prefix can skip recent files, never authorize deletion.
                if (cutoffs.HasValue && name.Length >= 18 &&
                    DateTime.TryParseExact(name.AsSpan(0, 18), StampFormat, CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var named) && DateOnly.FromDateTime(named).DayNumber >= cutoffs.Value.Calendar)
                    continue;
                if (TryLength(path, out var length) && ReadImageMarker(path, DirectMarker, out var stamp) == true &&
                    (!cutoffs.HasValue || DateOnly.FromDateTime(stamp).DayNumber < cutoffs.Value.Calendar))
                    yield return new ArchiveEntry(path, stamp, length);
            }
            yield break;
        }
        foreach (string datePath in Directories(root))
        {
            token.ThrowIfCancellationRequested();
            if (!DateOnly.TryParseExact(Path.GetFileName(datePath), DateFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day)) continue;
            foreach (string shift in Directories(datePath))
            {
                var shiftName = Path.GetFileName(shift);
                if (!ArchiveSchedule.IsFolder(shiftName)) continue;
                foreach (string group in Directories(shift))
                {
                    string status = Path.GetFileName(group);
                    if (IsArchiveMode(status))
                    {
                        bool inspect = !cutoffs.HasValue || day.DayNumber < cutoffs.Value.Calendar;
                        foreach (string result in Directories(group))
                        {
                            string resultName = Path.GetFileName(result);
                            if (resultName is not ("OK" or "NG" or "未判定")) continue;
                            foreach (var entry in ScanLeaf(root, result, day, shiftName, resultName, inspect, false, state, token))
                                yield return entry;
                        }
                        continue;
                    }

                    if (shiftName is not ("白班" or "夜班") || status is not ("OK" or "NG")) continue;
                    bool inspectLegacy = !cutoffs.HasValue || day.DayNumber < cutoffs.Value.Legacy;
                    IEnumerable<string> leaves = status == "OK" ? [group] : Directories(group);
                    foreach (var leaf in leaves)
                    {
                        foreach (var entry in ScanLeaf(root, leaf, day, shiftName, status, inspectLegacy, true, state, token))
                            yield return entry;
                        if (status == "NG") RetireGroupMarker(root, leaf, state);
                    }
                    RetireGroupMarker(root, group, state);
                }
                RetireGroupMarker(root, shift, state);
            }
            RetireGroupMarker(root, datePath, state);
        }
    }

    private static IEnumerable<ArchiveEntry> ScanLeaf(string root, string leaf, DateOnly day, string shift, string status,
        bool inspectPayloads, bool legacyLayout, Maintenance state, CancellationToken token)
    {
        string pattern = inspectPayloads ? "*.jpg" : PendingPrefix + "*.jpg";
        foreach (var path in Entries(leaf, false, pattern))
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileName(path);
            if (name.StartsWith(PendingPrefix, StringComparison.Ordinal))
                PruneOrphanStage(root, path, state);
            else if (inspectPayloads && TryLength(path, out long length) && TryImageStamp(path, day, shift, status, legacyLayout, out var time))
                yield return new ArchiveEntry(path, time, length);
        }

        if (!legacyLayout || !inspectPayloads) yield break;
        foreach (var path in Directories(leaf))
        {
            token.ThrowIfCancellationRequested();
            var entry = ReadLegacy(path, day, status, false);
            if (entry != null) yield return entry;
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

    // A JPEG COM segment immediately before EOI identifies template-named images across restarts.
    // Never infer ownership of arbitrary JPGs from their folder or last-write time.
    private static byte[] ImageMarker(string status, string stamp)
    {
        var payload = Encoding.UTF8.GetBytes($"{Signature}/{status}/{stamp}");
        return [0xff, 0xfe, 0, checked((byte)(payload.Length + 2)), .. payload, 0xff, 0xd9];
    }

    private static void MarkImage(string path, DateTimeOffset capturedAt, string status)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (file.Length < 4 || file.ReadByte() != 0xff || file.ReadByte() != 0xd8 ||
            file.Seek(-2, SeekOrigin.End) < 2 || file.ReadByte() != 0xff || file.ReadByte() != 0xd9)
            throw new IOException("归档图像不是完整的 JPEG 文件");
        file.Seek(-2, SeekOrigin.End);
        file.Write(ImageMarker(status, capturedAt.ToString(StampFormat, CultureInfo.InvariantCulture)));
    }

    private static readonly byte[] DirectMarker = ImageMarker(DirectTag, new string('0', 18));

    // Only an absent marker may fall back to the original dated layout's filename rules.
    private static bool? ReadImageMarker(string path, byte[] marker, out DateTime stamp)
    {
        stamp = default;
        Span<byte> tail = stackalloc byte[marker.Length];
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length < tail.Length) return null;
            file.Seek(-tail.Length, SeekOrigin.End);
            file.ReadExactly(tail);
            if (!tail[..^20].SequenceEqual(marker.AsSpan()[..^20]) || !tail[^2..].SequenceEqual(marker.AsSpan()[^2..]))
                return null;
            return DateTime.TryParseExact(Encoding.ASCII.GetString(tail[^20..^2]), StampFormat,
                CultureInfo.InvariantCulture, DateTimeStyles.None, out stamp);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 2 or 3 or 32 or 33) { return false; }
    }

    private static bool TryImageStamp(string path, DateOnly day, string shift, string status, bool legacyLayout, out DateTime stamp)
    {
        if (!legacyLayout)
        {
            var marker = ImageMarker(status, new string('0', 18));
            if (ReadImageMarker(path, marker, out stamp) is bool valid)
                return valid && DateOnly.FromDateTime(stamp) == day;
        }
        // Middle-shift and off-hours folders have no legacy filename-only archives.
        if (shift is not ("白班" or "夜班"))
        { stamp = default; return false; }
        return TryStamp(Path.GetFileName(path), day, status, legacyLayout, out stamp);
    }

    private static bool TryStamp(string name, DateOnly day, string status, bool legacyLayout, out DateTime stamp)
    {
        stamp = default;
        var match = FlatName.Match(name);
        if (!match.Success || match.Groups["status"].Value != status ||
            !DateTime.TryParseExact(match.Groups["stamp"].Value, StampFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out stamp)) return false;
        int offset = DateOnly.FromDateTime(stamp).DayNumber - day.DayNumber;
        return offset == 0 || legacyLayout && offset == 1;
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
                if (!SimpleName(stem) || !TryStamp(stem + "原图.jpg", day, status, true, out stamp) ||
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

    private static void RemoveEntry(string root, bool direct, ArchiveEntry entry)
    {
        string parent = Path.GetDirectoryName(entry.Path)!;
        if (direct)
        {
            if (!string.Equals(parent, root, StringComparison.OrdinalIgnoreCase) || entry.Legacy) return;
            RejectLink(root);
            if (TryLength(entry.Path, out var bytes) && bytes == entry.Length &&
                ReadImageMarker(entry.Path, DirectMarker, out var captured) == true && captured == entry.Stamp)
                File.Delete(entry.Path);
            return;
        }
        string[] parts = Path.GetRelativePath(root, parent).Split(Path.DirectorySeparatorChar);
        if (parts.Length is not (3 or 4) || !DateOnly.TryParseExact(parts[0], DateFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var day) || !ArchiveSchedule.IsFolder(parts[1])) return;
        bool legacyLayout = !IsArchiveMode(parts[2]);
        if (legacyLayout && parts[1] is not ("白班" or "夜班")) return;
        if (legacyLayout ? !(parts[2] == "OK" && parts.Length == 3 || parts[2] == "NG" && parts.Length == 4)
            : parts.Length != 4 || parts[3] is not ("OK" or "NG" or "未判定")) return;
        string status = legacyLayout ? parts[2] : parts[3];
        try
        {
            if (!RealDirectory(root, parent)) return;
            if (entry.Legacy)
            {
                if (legacyLayout && Directory.Exists(entry.Path)) { RejectLink(entry.Path); ReadLegacy(entry.Path, day, status, true); }
            }
            else if (TryLength(entry.Path, out var length) && length == entry.Length &&
                TryImageStamp(entry.Path, day, parts[1], status, legacyLayout, out var stamp) && stamp == entry.Stamp)
                File.Delete(entry.Path);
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

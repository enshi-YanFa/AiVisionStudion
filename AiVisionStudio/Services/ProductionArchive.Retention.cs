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
    private sealed record ArchiveEntry(string Path, DateTime Stamp, long Length, bool Legacy = false, string VerifiedName = null);

    private sealed class Maintenance
    {
        public readonly object PruneGate = new();
        public readonly HashSet<string> ActiveStages = new(StringComparer.OrdinalIgnoreCase);
        public ProductionArchiveOptions Policy;
        public DateOnly? CheckedDay;
        public DateOnly? CheckedLegacyDay;
        public CapacityIndex Capacity;
        public List<(IndexedFile Removed, ArchiveEntry Added)> ChangesDuringScan;
        public DateTimeOffset NextScan;
        public DateTimeOffset RetryAfter;
        public bool Busy;
        public long TimeRevision;
        public long ModeRevision;
        public string Warning;
        public string CapacityWarning;
        public bool CapacityRotated;
        public string SpaceWarning;
        public long NextSpaceLog;
    }

    // Caller holds state. A queued cleanup must never apply a superseded quota.
    private static void SetPolicy(Maintenance state, ProductionArchiveOptions options)
    {
        if (state.Policy == options) return;
        if (state.Policy?.RetentionMode != options.RetentionMode ||
            state.Policy?.UseSharedCapacity != options.UseSharedCapacity) state.ModeRevision++;
        state.Policy = options;
        state.CheckedDay = null;
        state.RetryAfter = default;
        state.CapacityWarning = null;
    }

    /// <summary>新图落盘后只更新容量索引；第一次使用容量策略以及定期对账时才扫描目录。</summary>
    private static void ScheduleMaintenance(ProductionArchiveOptions options, Maintenance state, long bytes, string path, DateTime stamp)
    {
        var now = DateTimeOffset.Now;
        lock (state)
        {
            SetPolicy(state, options);
            stamp = stamp.AddTicks(-(stamp.Ticks % TimeSpan.TicksPerMillisecond));
            if (options.RetentionMode == "Capacity")
            {
                var entry = new ArchiveEntry(path, stamp, bytes);
                state.Capacity?.Add(entry);
                state.ChangesDuringScan?.Add((default, entry));
            }
            else
            {
                state.Capacity = null;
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
                    state.RetryAfter = DateTimeOffset.Now.AddMinutes(1);
                    state.Warning = "生产归档清理失败：" + ex.Message;
                    if (policy.RetentionMode == "Capacity") state.CapacityWarning = state.Warning;
                    Trace.TraceWarning(state.Warning);
                }
            }
        }
    }

    public static string TakeMaintenanceWarning(string rootDirectory)
        => TakeMaintenanceWarning(rootDirectory, false);

    public static string TakeMaintenanceWarning(string rootDirectory, bool directDirectory)
    {
        var warning = ReadWarnings(rootDirectory, directDirectory, out bool log);
        return log ? warning : null;
    }

    // Keep Warning/Message visible on each affected capture. Throttle only the log,
    // and never let a disk warning suppress an unrelated retention failure.
    internal static string ReadWarnings(string rootDirectory, bool directDirectory, out bool log)
    {
        log = false;
        if (!LayoutRoots(directDirectory).TryGetValue(Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory)), out var state)) return null;
        lock (state)
        {
            var warning = state.Warning;
            state.Warning = null;
            log = warning != null;
            if (state.SpaceWarning == null) return warning;
            long now = Environment.TickCount64;
            if (now >= state.NextSpaceLog)
            {
                state.NextSpaceLog = now + 60_000;
                log = true;
            }
            return warning == null ? state.SpaceWarning : warning + Environment.NewLine + state.SpaceWarning;
        }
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
        lock (state)
        {
            if (!force && policy != state.Policy) return;
            index = state.Capacity;
            rescan = force || index == null || now >= state.NextScan;
        }
        if (rescan) index = Inventory(root, policy, state, token, preparing: false, periodic: !force);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            lock (state)
            {
                if (!force && state.Policy != policy) return;
                if (index.Bytes <= policy.MaxBytes)
                {
                    if (state.Policy == policy) state.CapacityWarning = null;
                    return;
                }
                EvictOldest(root, policy, state, index);
            }
        }
    }

    private static IEnumerable<ArchiveEntry> Scan(string root, bool direct, (int Calendar, int Legacy)? cutoffs, Maintenance state, CancellationToken token,
        bool shared = false, bool inventoryOnly = false, MarkerInventory markers = null)
    {
        if (direct)
        {
            foreach (var file in ArchiveFiles(root, "*.jpg", inventoryOnly))
            {
                token.ThrowIfCancellationRequested();
                var name = file.Name;
                var path = file.FullName;
                if (name.StartsWith(PendingPrefix, StringComparison.Ordinal))
                {
                    if (!inventoryOnly) PruneOrphanStage(root, path, state);
                    continue;
                }
                // High-throughput stations can keep millions of images. The usual
                // timestamp prefix can skip recent files, never authorize deletion.
                if (cutoffs.HasValue && name.Length >= 18 &&
                    DateTime.TryParseExact(name.AsSpan(0, 18), StampFormat, CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var named) && DateOnly.FromDateTime(named).DayNumber >= cutoffs.Value.Calendar)
                    continue;
                if (file.Exists && ReadImageMarker(path, DirectMarker, out var stamp, shared) == true &&
                    (!cutoffs.HasValue || DateOnly.FromDateTime(stamp).DayNumber < cutoffs.Value.Calendar))
                    yield return new ArchiveEntry(path, stamp, file.Length);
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
                            foreach (var entry in ScanLeaf(root, result, day, shiftName, resultName, inspect, false, state, token, shared, inventoryOnly, markers))
                                yield return entry;
                            // During continuous rotation, check a leaf once per reconciliation,
                            // not on every single deletion in a folder with thousands of files.
                            if (shared && !inventoryOnly)
                            {
                                lock (state)
                                    if (RealDirectory(root, result)) RemoveEmptyParents(root, result, preserveMarkers: true);
                            }
                        }
                        continue;
                    }

                    // Legacy batches can contain point clouds and other non-image payloads.
                    // Shared image quotas only manage the current camera layout.
                    if (shared || shiftName is not ("白班" or "夜班") || status is not ("OK" or "NG")) continue;
                    bool inspectLegacy = !cutoffs.HasValue || day.DayNumber < cutoffs.Value.Legacy;
                    IEnumerable<string> leaves = status == "OK" ? [group] : Directories(group);
                    foreach (var leaf in leaves)
                    {
                        foreach (var entry in ScanLeaf(root, leaf, day, shiftName, status, inspectLegacy, true, state, token, shared, inventoryOnly))
                            yield return entry;
                        if (!inventoryOnly && status == "NG") RetireGroupMarker(root, leaf, state);
                    }
                    if (!inventoryOnly) RetireGroupMarker(root, group, state);
                }
                if (!inventoryOnly && !shared) RetireGroupMarker(root, shift, state);
            }
            if (!inventoryOnly && !shared) RetireGroupMarker(root, datePath, state);
        }
    }

    private static IEnumerable<ArchiveEntry> ScanLeaf(string root, string leaf, DateOnly day, string shift, string status,
        bool inspectPayloads, bool legacyLayout, Maintenance state, CancellationToken token, bool shared, bool inventoryOnly,
        MarkerInventory markers = null)
    {
        string pattern = inspectPayloads ? "*.jpg" : PendingPrefix + "*.jpg";
        var cache = markers?.BeginLeaf(leaf);
        foreach (var file in ArchiveFiles(leaf, pattern, inventoryOnly))
        {
            token.ThrowIfCancellationRequested();
            string name = file.Name;
            string path = file.FullName;
            if (name.StartsWith(PendingPrefix, StringComparison.Ordinal))
            {
                if (!inventoryOnly) PruneOrphanStage(root, path, state);
            }
            else if (inspectPayloads && file.Exists)
            {
                // Directory enumeration already returns lengths. On large production volumes avoid
                // opening every conventional JPEG every five minutes. Validate ownership again at eviction.
                if (shared && !legacyLayout && StandardStamp(name, status, out var standard) &&
                    DateOnly.FromDateTime(standard) == day)
                    yield return new ArchiveEntry(path, standard, file.Length);
                else if (cache != null)
                {
                    if (cache.Match(file, out var hit))
                        yield return new ArchiveEntry(path, hit.Stamp, file.Length, VerifiedName: hit.Name);
                    else if (TryImageStamp(path, day, shift, status, false, out var captured, true, true))
                    {
                        cache.Record(file, captured);
                        yield return new ArchiveEntry(path, captured, file.Length, VerifiedName: name);
                    }
                }
                else if (TryImageStamp(path, day, shift, status, legacyLayout, out var time, shared, shared))
                    yield return new ArchiveEntry(path, time, file.Length);
            }
        }

        cache?.Seal();
        if (!legacyLayout || !inspectPayloads) yield break;
        foreach (var path in Directories(leaf))
        {
            token.ThrowIfCancellationRequested();
            var entry = ReadLegacy(path, day, status, false);
            if (entry != null) yield return entry;
        }
    }

    private static IEnumerable<string> Directories(string parent)
        => Enumerate(parent, () => Directory.EnumerateDirectories(parent, "*", SafeEnumeration));

    private static IEnumerable<FileInfo> Files(string parent, string pattern)
        => Enumerate(parent, () => new DirectoryInfo(parent).EnumerateFiles(pattern, SafeEnumeration));

    private static IEnumerable<FileInfo> ArchiveFiles(string parent, string pattern, bool inventoryOnly)
        => inventoryOnly ? Files(parent, pattern) :
            Files(parent, pattern).Concat(Files(parent, PendingPrefix + "*.part"));

    // A consumed leaf can disappear while its parent enumeration is still in progress.
    private static IEnumerable<T> Enumerate<T>(string parent, Func<IEnumerable<T>> list)
    {
        IEnumerator<T> entries;
        try
        {
            RejectLink(parent);
            entries = list().GetEnumerator();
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
        if (Path.GetExtension(path) == ".part") file.Flush(flushToDisk: true);
    }

    private static readonly byte[] DirectMarker = ImageMarker(DirectTag, new string('0', 18));
    private static readonly byte[] OkMarker = ImageMarker("OK", new string('0', 18));
    private static readonly byte[] NgMarker = ImageMarker("NG", new string('0', 18));
    private static readonly byte[] UnclassifiedMarker = ImageMarker("未判定", new string('0', 18));

    // Only an absent marker may fall back to the original dated layout's filename rules.
    private static bool? ReadImageMarker(string path, byte[] marker, out DateTime stamp, bool failIfLocked = false)
    {
        stamp = default;
        Span<byte> tail = stackalloc byte[marker.Length];
        try
        {
            // MAS 文件名不含时间，盘点和删除复核只需读一次 JPEG 尾标。避免每张图分配 4 KiB 缓冲。
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            if (file.Length < tail.Length) return null;
            file.Seek(-tail.Length, SeekOrigin.End);
            file.ReadExactly(tail);
            if (!tail[..^20].SequenceEqual(marker.AsSpan()[..^20]) || !tail[^2..].SequenceEqual(marker.AsSpan()[^2..]))
                return null;
            Span<char> timestamp = stackalloc char[18];
            Encoding.ASCII.GetChars(tail[^20..^2], timestamp);
            return DateTime.TryParseExact(timestamp, StampFormat,
                CultureInfo.InvariantCulture, DateTimeStyles.None, out stamp);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 2 or 3 ||
            !failIfLocked && (ex.HResult & 0xffff) is 32 or 33) { return false; }
    }

    private static bool TryImageStamp(string path, DateOnly day, string shift, string status, bool legacyLayout, out DateTime stamp,
        bool failIfLocked = false, bool requireMarker = false)
    {
        if (!legacyLayout)
        {
            var marker = status switch { "OK" => OkMarker, "NG" => NgMarker, _ => UnclassifiedMarker };
            if (ReadImageMarker(path, marker, out stamp, failIfLocked) is bool valid)
                return valid && DateOnly.FromDateTime(stamp) == day;
            if (requireMarker) return false;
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
        if (Path.GetExtension(path) is not (".jpg" or ".part") ||
            !Guid.TryParseExact(stem[PendingPrefix.Length..], "N", out _)) return;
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

    private static void RemoveEntry(string root, bool direct, ArchiveEntry entry, bool capacity = false, bool shared = false)
    {
        string parent = Path.GetDirectoryName(entry.Path)!;
        if (direct)
        {
            if (!string.Equals(parent, root, StringComparison.OrdinalIgnoreCase) || entry.Legacy) return;
            RejectLink(root);
            if (TryLength(entry.Path, out var bytes) && bytes == entry.Length &&
                ReadImageMarker(entry.Path, DirectMarker, out var captured, capacity) == true && captured == entry.Stamp)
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
                TryImageStamp(entry.Path, day, parts[1], status, legacyLayout, out var stamp, capacity, shared) && stamp == entry.Stamp)
                File.Delete(entry.Path);
            if (!shared) RemoveEmptyParents(root, parent);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 2 or 3) { /* Another process already removed the item. */ }
    }

    private static void RemoveEmptyParents(string root, string current, bool preserveMarkers = false)
    {
        while (!current.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            if (!DeleteEmptyDirectory(current, preserveMarkers)) break;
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

    private static bool DeleteEmptyDirectory(string path, bool preserveMarkers = false)
    {
        if (!Directory.Exists(path)) return true;
        if (!preserveMarkers) DeleteLegacyMarker(path);
        if (Directory.EnumerateFileSystemEntries(path).Any()) return false;
        try { Directory.Delete(path, recursive: false); return true; }
        catch (IOException ex) when ((ex.HResult & 0xffff) == 145) { return false; }
    }
}

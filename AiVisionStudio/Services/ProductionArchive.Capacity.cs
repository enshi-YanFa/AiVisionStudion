using System.Globalization;
using System.IO;

namespace AiVisionStudio.Services;

public static partial class ProductionArchive
{
    // Store each directory once, including for MAS barcodes and custom templates.
    // Reconstruct only exact built-in names. Preserve other leaf names verbatim.
    private static string StandardSuffix(string status) => status switch
    {
        "OK" => "_无条码_OK_结果图.jpg",
        "NG" => "_无条码_NG_结果图.jpg",
        _ => null
    };

    private static bool StandardStamp(ReadOnlySpan<char> name, string status, out DateTime stamp)
    {
        stamp = default;
        var suffix = StandardSuffix(status);
        return suffix != null && name.Length == StampFormat.Length + suffix.Length &&
            name[StampFormat.Length..].SequenceEqual(suffix) &&
            DateTime.TryParseExact(name[..StampFormat.Length], StampFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out stamp);
    }

    private readonly record struct IndexedFile(string Folder, string Leaf, DateTime Stamp, long Length, bool Legacy)
    {
        public ArchiveEntry Expand()
        {
            var name = Leaf ?? Stamp.ToString(StampFormat, CultureInfo.InvariantCulture)
                + StandardSuffix(Path.GetFileName(Folder));
            return new ArchiveEntry(Path.Combine(Folder, name), Stamp, Length, Legacy);
        }
    }

    private sealed class CapacityIndex
    {
        private readonly Dictionary<string, string> _folders = new(StringComparer.OrdinalIgnoreCase);
        private readonly SortedSet<IndexedFile> _files = new(Comparer<IndexedFile>.Create((a, b) =>
        {
            int stamp = a.Stamp.CompareTo(b.Stamp);
            if (stamp != 0) return stamp;
            int folder = StringComparer.OrdinalIgnoreCase.Compare(a.Folder, b.Folder);
            return folder != 0 ? folder : StringComparer.OrdinalIgnoreCase.Compare(a.Leaf, b.Leaf);
        }));

        public long Bytes { get; private set; }
        public int Count => _files.Count;
        public IndexedFile Oldest => _files.Min;
        public MarkerInventory Markers { get; set; }

        private IndexedFile Pack(ArchiveEntry entry)
        {
            var path = entry.Path.AsSpan();
            var parent = Path.GetDirectoryName(path);
            var keys = _folders.GetAlternateLookup<ReadOnlySpan<char>>();
            if (!keys.TryGetValue(parent, out var directory))
            {
                directory = parent.ToString();
                _folders.Add(directory, directory);
            }
            var name = Path.GetFileName(path);
            if (!entry.Legacy)
            {
                var label = Path.GetFileName(parent);
                var status = label.SequenceEqual("OK") ? "OK" : label.SequenceEqual("NG") ? "NG" : null;
                if (status != null && StandardStamp(name, status, out var stamp) && stamp == entry.Stamp)
                    return new(directory, null, entry.Stamp, entry.Length, false);
            }
            return new(directory, entry.VerifiedName ?? name.ToString(), entry.Stamp, entry.Length, entry.Legacy);
        }

        public void Add(ArchiveEntry entry)
        {
            if (_files.Add(Pack(entry))) Bytes += entry.Length;
        }

        public void Remove(IndexedFile file)
        {
            // A rescan may have observed a different length at the same path.
            if (_files.TryGetValue(file, out var found) && _files.Remove(found)) Bytes -= found.Length;
        }
    }

    internal sealed record CapacityUsage(long Bytes, long Limit, int Files, bool Indexing, string Warning, bool Rotated = false);

    // The initial inventory is built once per directory/layout, before accepting triggers
    // for static paths. The save path also covers manual runs and dynamic directories.
    internal static void PrepareCapacity(string directory, bool direct, CancellationToken token, long? startupLimit = null)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var state = LayoutRoots(direct).GetOrAdd(root, _ => new());
        if (startupLimit == null)
        {
            lock (state) if (state.Capacity != null) return;
        }
        var policy = new ProductionArchiveOptions(root, RetentionMode: "Capacity", MaxBytes: startupLimit ?? long.MaxValue)
            { DirectDirectory = direct, UseSharedCapacity = true };
        Validate(policy);
        lock (state.PruneGate)
        {
            token.ThrowIfCancellationRequested();
            CapacityIndex index;
            lock (state)
            {
                if (startupLimit != null) SetPolicy(state, policy);
                index = state.Capacity;
            }
            // Recheck on an explicit start: the other project may have written to the
            // same disk while this project was stopped. Save calls only pay the cold cost.
            if (index == null || startupLimit != null)
                index = Inventory(root, policy, state, token, preparing: true);
            if (startupLimit == null) return;
            // A large reduction can mean many thousands of removals. Finish those
            // here, before acquisition, without holding the publication lock for the batch.
            while (true)
            {
                token.ThrowIfCancellationRequested();
                lock (state)
                {
                    if (index != state.Capacity) throw new IOException("存图策略正在变更，请重新启动检测。");
                    if (index.Bytes <= policy.MaxBytes) return;
                    EvictOldest(root, policy, state, index);
                }
            }
        }
    }

    // Called under PruneGate, never under the publication lock. Collect changes from
    // both cameras while enumerating so that a rescan neither duplicates nor resurrects files.
    private static CapacityIndex Inventory(string root, ProductionArchiveOptions policy, Maintenance state,
        CancellationToken token, bool preparing, bool periodic = false)
    {
        long revision;
        MarkerInventory markers;
        lock (state)
        {
            revision = state.ModeRevision;
            state.ChangesDuringScan = [];
            // Only a background pass can reuse observed JPEG markers. Explicit starts
            // and manual prunes verify the files on disk. The old tree stays live for saves.
            markers = policy.UseSharedCapacity && !policy.DirectDirectory
                ? new MarkerInventory(periodic ? state.Capacity?.Markers : null) : null;
            if (state.Capacity != null) state.Capacity.Markers = null;
        }
        try
        {
            var index = new CapacityIndex { Markers = markers };
            if (Directory.Exists(root))
                foreach (var entry in Scan(root, policy.DirectDirectory, null, state, token, policy.UseSharedCapacity, preparing, markers))
                    index.Add(entry);
            token.ThrowIfCancellationRequested();
            markers?.Finish();
            lock (state)
            {
                foreach (var change in state.ChangesDuringScan)
                    if (change.Added != null) index.Add(change.Added);
                    else index.Remove(change.Removed);
                if (state.ModeRevision == revision && (preparing || state.Policy?.RetentionMode == "Capacity"))
                {
                    state.Capacity = index;
                    state.NextScan = DateTimeOffset.Now + ReconciliationInterval;
                }
            }
            return index;
        }
        finally { lock (state) state.ChangesDuringScan = null; }
    }

    // Called under the same per-directory lock as JPEG publication, after a complete
    // image has been staged. Both branches of a part carry the same trigger timestamp.
    private static void MakeRoom(string root, ProductionArchiveOptions options, Maintenance state,
        long length, DateTime stamp, CancellationToken token)
    {
        var index = state.Capacity ?? throw new IOException("同一存图目录的保留策略发生变化，请检查各路存图设置。");
        stamp = stamp.AddTicks(-(stamp.Ticks % TimeSpan.TicksPerMillisecond));
        while (index.Bytes > options.MaxBytes - length)
        {
            token.ThrowIfCancellationRequested();
            if (index.Oldest.Stamp >= stamp)
                throw new IOException("容量不足，无法同时保留本次触发的图片。请检查拍摄时间或提高共用存图容量上限。");
            EvictOldest(root, options, state, index);
        }
        state.CapacityWarning = null;
    }

    private static void EvictOldest(string root, ProductionArchiveOptions policy, Maintenance state, CapacityIndex index)
    {
        var oldest = index.Oldest;
        var entry = oldest.Expand();
        try
        {
            RemoveEntry(root, policy.DirectDirectory, entry, capacity: true, shared: policy.UseSharedCapacity);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Leave a blocked image in the index. Do not silently forget its bytes
            // or move on to newer images while the oldest one still occupies space.
            state.CapacityWarning = $"无法清理最早的归档图片，请检查文件占用和权限。{entry.Path}  {error.Message}";
            throw new IOException(state.CapacityWarning, error);
        }
        index.Remove(oldest);
        state.CapacityRotated = true;
        state.ChangesDuringScan?.Add((oldest, null));
    }

    internal static CapacityUsage ReadCapacity(string directory, bool direct)
    {
        if (string.IsNullOrEmpty(directory) || !LayoutRoots(direct).TryGetValue(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)), out var state)) return null;
        lock (state)
        {
            if (state.Policy?.RetentionMode != "Capacity") return null;
            return new(state.Capacity?.Bytes ?? 0, state.Policy.MaxBytes, state.Capacity?.Count ?? 0,
                state.Capacity == null, state.CapacityWarning, state.CapacityRotated);
        }
    }
}

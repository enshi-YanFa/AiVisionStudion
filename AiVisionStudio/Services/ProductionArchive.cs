using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace AiVisionStudio.Services;

public sealed record ProductionArchiveOptions(string RootDirectory, int RetentionDays = 10, int DayStartHour = 8,
    int NightStartHour = 20, string RetentionMode = "Time", long MaxBytes = 10L * 1024 * 1024 * 1024)
{
    internal ArchiveSchedule Schedule { get; init; }
    public bool DirectDirectory { get; init; }
    public bool UseSharedCapacity { get; init; }
    public long ReserveBytes { get; init; }
    public long WarningBytes { get; init; }
}

/// <summary>默认分层归档，也可由单个控件选择直接存到归档目录。每次原子发布一张 JPG。</summary>
public static partial class ProductionArchive
{
    // Older archive groups and items use these markers. New groups consist only of directories and images.
    private const string GroupMarker = ".esvision-group-v1";
    private const string Manifest = ".esvision-item-v1";
    private const string PendingPrefix = ".esvision-pending-";
    private const string Signature = "ES-Vision-Studio/ProductionArchive/1";
    private const string DirectTag = "Direct";
    private const string DateFormat = "yyyy-MM-dd";
    private static readonly ConcurrentDictionary<string, Maintenance> Roots = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Maintenance> DirectRoots = new(StringComparer.OrdinalIgnoreCase);

    // Keep the two layouts' retention policies and capacity indexes independent,
    // even if one direct control shares a root with a conventional archive.
    private static ConcurrentDictionary<string, Maintenance> LayoutRoots(bool direct)
        => direct ? DirectRoots : Roots;

    internal static long CapacityBytes(double gib)
    {
        double bytes = gib * (1L << 30);
        if (!double.IsFinite(bytes) || bytes < 1 || bytes >= (double)long.MaxValue)
            throw new ArgumentException("存图容量上限须为有效正数（GiB），且至少能容纳 1 字节。");
        return (long)bytes;
    }

    public static string Save(ProductionArchiveOptions options, DateTimeOffset capturedAt,
        string barcode, string mode, bool isOk, string role, Action<string> writeFile,
        CancellationToken token = default)
    {
        string stem = capturedAt.ToString(StampFormat, CultureInfo.InvariantCulture) + "_" +
            SafeSegment(barcode, "无条码") + "_" + Status(isOk) + "_" + Path.GetFileNameWithoutExtension(role);
        return SaveImage(options, capturedAt, mode, isOk, role, stem, writeFile, token, out _, markImage: false);
    }

    internal static string Status(bool? passed) => passed switch { true => "OK", false => "NG", null => "未判定" };

    internal static string SaveImage(ProductionArchiveOptions options, DateTimeOffset capturedAt,
        string mode, bool? isOk, string role, string fileName, Action<string> writeFile,
        CancellationToken token, out long bytes, bool markImage = true, bool traceImage = false)
    {
        ArgumentNullException.ThrowIfNull(writeFile);
        if (!IsArchiveMode(mode)) throw new ArgumentException("存图模式应为 2D 或 3D", nameof(mode));
        if (role is not ("原图.jpg" or "结果图.jpg")) throw new ArgumentException("请选择保存原图或渲染图", nameof(role));
        var root = Validate(options);
        token.ThrowIfCancellationRequested();
        string label = Status(isOk);
        string day = capturedAt.ToString(DateFormat, CultureInfo.InvariantCulture);
        string shift = (options.Schedule ?? ArchiveSchedule.Parse(ArchiveSchedule.Legacy(options.DayStartHour, options.NightStartHour))).At(capturedAt);
        string stem = SafeSegment(fileName, "存图", 180);
        var state = LayoutRoots(options.DirectDirectory).GetOrAdd(root, _ => new());
        string folder, pending;
        lock (state)
        {
            Directory.CreateDirectory(root);
            RejectLink(root);
            if (options.ReserveBytes > 0) CheckSpace(root, options);
            folder = root;
            if (!options.DirectDirectory)
            {
                folder = EnsureGroup(folder, day);
                folder = EnsureGroup(folder, shift);
                folder = EnsureGroup(folder, mode);
                folder = EnsureGroup(folder, label);
            }
            // Directory consumers must see only committed trace images in a *.jpg scan.
            // Legacy Save callbacks still select their encoder by the temporary extension.
            pending = Path.Combine(folder, PendingPrefix + Guid.NewGuid().ToString("N") + (traceImage ? ".part" : ".jpg"));
            // Reserve the staging path before maintenance or another process can consider its directory empty.
            using var reservation = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            state.ActiveStages.Add(pending);
        }

        bool committed = false;
        try
        {
            writeFile(pending);
            token.ThrowIfCancellationRequested();
            if (options.DirectDirectory) MarkImage(pending, capturedAt, DirectTag);
            else if (markImage || options.UseSharedCapacity) MarkImage(pending, capturedAt, label);
            bytes = new FileInfo(pending).Length;
            if (bytes == 0) throw new IOException("归档没有生成有效的 JPG 文件");
            if (options.RetentionMode == "Capacity" && bytes > options.MaxBytes)
                throw new IOException($"本张 JPG 为 {bytes:N0} 字节，超过归档容量上限 {options.MaxBytes:N0} 字节，请提高容量上限。");
            if (options.UseSharedCapacity) PrepareCapacity(root, options.DirectDirectory, token);
            string final;
            lock (state)
            {
                token.ThrowIfCancellationRequested();
                // Both branches can encode concurrently. Recheck the space left after staging
                // under the same lock that publishes the image. A refusal rolls back our stage.
                var spaceWarning = CheckSpace(folder, options);
                token.ThrowIfCancellationRequested();
                if (options.UseSharedCapacity)
                    MakeRoom(root, options, state, bytes, capturedAt.DateTime, token);
                final = Publish(pending, folder, stem);
                committed = true;
                state.SpaceWarning = spaceWarning;
                if (spaceWarning == null) state.NextSpaceLog = 0;
                ScheduleMaintenance(options, state, bytes, final, capturedAt.DateTime);
            }
            return final;
        }
        finally
        {
            lock (state) state.ActiveStages.Remove(pending);
            if (!committed)
            {
                try { File.Delete(pending); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { Trace.TraceWarning("归档暂存清理失败：" + ex.Message); }
            }
        }
    }

    private static string EnsureGroup(string parent, string name)
    {
        var folder = Path.Combine(parent, name);
        Directory.CreateDirectory(folder);
        RejectLink(folder);
        return folder;
    }

    private static string Publish(string pending, string folder, string stem)
    {
        for (int number = 1; ; number++)
        {
            string name = number == 1 ? stem + ".jpg" : $"{stem}_{number.ToString(CultureInfo.InvariantCulture)}.jpg";
            string final = Path.Combine(folder, name);
            try
            {
                File.Move(pending, final, overwrite: false);
                return final;
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 80 or 183 || File.Exists(final))
            {
                // Consecutive stations can share the same timestamp and barcode. Preserve both captures.
            }
        }
    }

    private static bool IsArchiveMode(string name) => name is "2D" or "3D";

    internal static string SafeSegment(string value, string fallback, int limit = 60)
    {
        string text = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        text = new string(text.Take(limit).Select(c => char.IsControl(c) || Array.IndexOf(invalid,c) >= 0 ? '_' : c).ToArray());
        if (char.IsHighSurrogate(text[^1])) text = text[..^1];
        text = text.TrimEnd(' ', '.');
        if (text.Length == 0) return fallback;
        string first = text.Split('.')[0].ToUpperInvariant();
        bool reserved = first is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || first.Length == 4 && (first.StartsWith("COM", StringComparison.Ordinal) || first.StartsWith("LPT", StringComparison.Ordinal))
                && "123456789¹²³".Contains(first[3]);
        return reserved || text.StartsWith(PendingPrefix, StringComparison.OrdinalIgnoreCase) ? "_" + text : text;
    }

    private static bool SimpleName(string name) => !string.IsNullOrWhiteSpace(name) && name != "." && name != ".."
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !name.EndsWith(' ') && !name.EndsWith('.');

    private static DateOnly LegacyProductionDay(ProductionArchiveOptions options, DateTimeOffset time)
    {
        var date = DateOnly.FromDateTime(time.DateTime);
        var boundary = options.Schedule?.DayStart ?? new TimeOnly(options.DayStartHour, 0);
        return TimeOnly.FromDateTime(time.DateTime) < boundary ? date.AddDays(-1) : date;
    }

    private static string Validate(ProductionArchiveOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.RootDirectory)) throw new ArgumentException("请设置生产归档目录");
        if (options.RetentionMode is not ("Time" or "Capacity")) throw new ArgumentException("请选择按时间或按容量保留存图");
        if (options.RetentionMode == "Time" && options.RetentionDays < 1) throw new ArgumentException("保留天数须至少为 1");
        if (options.RetentionMode == "Capacity" && options.MaxBytes < 1) throw new ArgumentException("归档容量上限须大于 0");
        if (options.UseSharedCapacity && options.RetentionMode != "Capacity") throw new ArgumentException("共用上限需要按容量保留存图");
        if (options.ReserveBytes < 0 || options.WarningBytes < 0 ||
            options.WarningBytes > 0 && options.WarningBytes < options.ReserveBytes)
            throw new ArgumentException("生产存图的预留和预警空间不能为负，启用预警时阈值须不小于预留空间。");
        if (options.DayStartHour < 0 || options.NightStartHour > 23 || options.DayStartHour >= options.NightStartHour)
            throw new ArgumentException("白班和夜班开始小时须为 0 至 23，白班须早于夜班");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.RootDirectory));
    }

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("归档目录含链接或联接点：" + path);
    }
}

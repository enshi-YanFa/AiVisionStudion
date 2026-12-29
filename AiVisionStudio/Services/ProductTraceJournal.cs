using System.Globalization;
using System.IO;
using System.Text.Json;

namespace AiVisionStudio.Services;

// Only a log can be replayed. The journal has no reference to a PLC, device, or engine.
internal sealed class ProductTraceJournal : IDisposable
{
    private sealed record Entry(string Day, string FileName, byte[] Log, bool Review);
    private readonly FileStream _lease;
    internal string PathName { get; }

    internal static string Folder(string root) => Path.Combine(root, ".esvision-transactions");

    internal ProductTraceJournal(string root, string id)
    {
        var folder = Directory.CreateDirectory(Folder(root));
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("追溯事务目录不能是重解析点");
        PathName = Path.Combine(folder.FullName, id + ".txn");
        // A second engine must not interpret a live request as a crashed one.
        _lease = new FileStream(Path.ChangeExtension(PathName, ".lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    public void Dispose() => _lease.Dispose();

    internal void Save(string final, byte[] log, bool review)
    {
        var entry = new Entry(Path.GetFileName(Path.GetDirectoryName(final)), Path.GetFileName(final), log, review);
        WriteAtomic(PathName, JsonSerializer.SerializeToUtf8Bytes(entry), replace: true);
    }

    private static void WriteAtomic(string destination, byte[] data, bool replace)
    {
        var stage = Path.Combine(Path.GetDirectoryName(destination)!, "." + Guid.NewGuid().ToString("N") + ".tmp");
        bool created = false;
        try
        {
            using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            File.Move(stage, destination, overwrite: replace);
        }
        finally
        {
            if (created && File.Exists(stage)) File.Delete(stage);
        }
    }

    internal static void Publish(string final, byte[] log)
    {
        // One writer per trace ID. Retry only transient file contention, never a PLC command.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (!File.Exists(final)) WriteAtomic(final, log, replace: false);
                else if (!File.ReadAllBytes(final).AsSpan().SequenceEqual(log))
                    throw new IOException("追溯日志与本地事务冲突，已保留两份数据，请人工核对：" + final);
                return;
            }
            catch (IOException ex) when (attempt < 3 && (ex.HResult & 0xffff) is 32 or 33)
            {
                Thread.Sleep(10 << attempt);
            }
        }
    }

    internal static string Recover(string root, string acknowledged, Action<string> restored, CancellationToken token)
    {
        string folder = Folder(root);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(folder); }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException) { return null; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("追溯事务目录无效或为重解析点：" + folder);
        foreach (string path in Directory.EnumerateFiles(folder, "*.txn"))
        {
            token.ThrowIfCancellationRequested();
            string id = Path.GetFileNameWithoutExtension(path);
            if (!Guid.TryParseExact(id, "N", out _)) throw new IOException("无法识别的追溯事务：" + path);
            using var journal = new ProductTraceJournal(root, id);
            Entry entry;
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("追溯事务不能是重解析点：" + path);
                entry = JsonSerializer.Deserialize<Entry>(File.ReadAllBytes(path));
            }
            catch (FileNotFoundException) { continue; } // The live writer finished before the lease.
            if (entry?.Log is not { Length: > 0 } ||
                !DateOnly.TryParseExact(entry.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                string.IsNullOrEmpty(entry.FileName) || entry.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                !(entry.FileName.EndsWith("_" + id + ".json", StringComparison.Ordinal) ||
                  entry.FileName.EndsWith("_" + id + ".csv", StringComparison.Ordinal)))
                throw new IOException("追溯事务内容无效，请核对：" + path);
            var day = Directory.CreateDirectory(Path.Combine(root, entry.Day));
            if ((day.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("追溯日志目录不能是重解析点");
            var final = Path.Combine(day.FullName, entry.FileName);
            Publish(final, entry.Log);
            restored(final);
            if (entry.Review && !string.Equals(path, acknowledged, StringComparison.OrdinalIgnoreCase)) return path;
            File.Delete(path);
        }
        return null;
    }
}

using System.IO;
using AiVisionStudio.Services;

internal static partial class Program
{
    static void TestCircularArchive(string root)
    {
        var folder = Path.Combine(root, "循环共用");
        var options = new ProductionArchiveOptions(folder, RetentionMode: "Capacity") { UseSharedCapacity = true };
        var start = new DateTimeOffset(2026, 5, 1, 19, 59, 0, TimeSpan.FromHours(8));
        var jpeg = new byte[256];
        jpeg[0] = jpeg[^2] = 0xff;
        jpeg[1] = 0xd8;
        jpeg[^1] = 0xd9;
        string Save(int part, bool three = false, long? limit = null, Action<string> write = null)
        {
            var policy = options with { RootDirectory = three ? folder + @"\" : folder, MaxBytes = limit ?? options.MaxBytes };
            return ProductionArchive.Save(policy, start.AddMinutes(part), "", three ? "3D" : "2D",
                (part % 2 == 0) != three, "结果图.jpg", write ?? (path => File.WriteAllBytes(path, jpeg)));
        }
        string[] Files() => Directory.GetFiles(folder, "*.jpg", SearchOption.AllDirectories);
        var oldest = Save(0);
        var size = new FileInfo(oldest).Length;
        var newest = Save(2, true);
        var middle = Save(1);
        File.SetLastWriteTimeUtc(oldest, DateTime.UtcNow.AddHours(1));
        var foreign = Path.Combine(Path.GetDirectoryName(oldest)!, "用户图片.jpg");
        File.WriteAllBytes(foreign, jpeg);
        var note = Path.Combine(folder, "随工单.txt");
        File.WriteAllText(note, "留存");
        options = options with { MaxBytes = size * 3 };
        using (File.Open(oldest, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try { Save(3); throw new InvalidOperationException("Forgot a locked oldest file"); }
            catch (IOException error) when (error.Message.Contains("最早")) { }
            Check(Files().Length == 4 && File.Exists(middle) && File.Exists(newest), "Locked eviction damaged other images");
        }
        var fresh = Save(3);
        Check(!File.Exists(oldest) && File.Exists(newest) && File.Exists(middle) && File.Exists(fresh),
            "Did not evict the first capture across shifts, cameras and OK/NG");
        try { Save(4, limit: size - 1); throw new InvalidOperationException("Oversized capture allowed"); }
        catch (IOException error) when (error.Message.Contains("容量上限")) { }
        try { Save(4, write: path => File.WriteAllText(path, "invalid")); throw new InvalidOperationException("Corrupt image allowed"); }
        catch (IOException error) when (error.Message.Contains("JPEG")) { }
        Check(File.Exists(middle) && Files().Length == 4, "Bad capture evicted valid images or left a stage");
        var last = Save(4, true, size * 2);
        Check(File.Exists(last) && File.Exists(fresh) && !File.Exists(middle) && !File.Exists(newest),
            "Quota reduction did not evict multiple old images");
        try { Save(4, limit: size); throw new InvalidOperationException("Part overwritten while still being produced"); }
        catch (IOException error) when (error.Message.Contains("本次触发")) { }
        Check(File.Exists(last) && File.Exists(foreign) && File.ReadAllText(note) == "留存" &&
            !Files().Any(f => Path.GetFileName(f).StartsWith(".esvision-pending-")), "Current image, unrelated files or cleanup");

        // Reconcile while the two cameras publish and evict. Check the exact tail
        // without a final forced prune. A standalone 2D job uses this same folder.
        options = options with { MaxBytes = 32 * size };
        var tail = new Queue<string>();
        for (int i = 5; i < 261; i++)
        {
            var scan = i % 13 == 0 ? Task.Run(() => ProductionArchive.PruneExpired(options, start)) : Task.CompletedTask;
            var pair = Task.WhenAll(Task.Run(() => Save(i)), Task.Run(() => Save(i, true)))
                .WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            scan.GetAwaiter().GetResult();
            foreach (var file in pair) { tail.Enqueue(file); if (tail.Count > 32) tail.Dequeue(); }
            Check(pair.All(File.Exists), "Evicted a current image during parallel saves");
        }
        Check(Files().ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(tail.Append(foreign)),
            "Wrong retained set after parallel publishing and reconciliation");
        Check(File.ReadAllText(note) == "留存", "Text file was deleted");
        Console.WriteLine("Shared capacity, locked file, failed stage, shrink, same trigger, 512 parallel images and 20 rescans passed");
    }
}

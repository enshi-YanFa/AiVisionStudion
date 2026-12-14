using System.IO;
using System.IO.Enumeration;

namespace EnshiVision.Licensing;

internal static class LicenseSearch
{
    private static readonly EnumerationOptions Options = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        RecurseSubdirectories = false
    };

    // Search only local disks. Never follow directory links into other volumes or shares.
    private static IEnumerable<string> Roots()
    {
        foreach (var drive in DriveInfo.GetDrives())
        {
            bool available;
            try { available = drive.DriveType is DriveType.Fixed or DriveType.Removable && drive.IsReady; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (available) yield return drive.Name;
        }
    }

    internal static async Task<string> FindAsync(string machine, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = stop.Token;
        var tasks = await Task.Run(() => Roots().Select(root => Task.Run(() => Scan(root, machine, ct), ct)).ToList(), ct);
        try
        {
            while (tasks.Count > 0)
            {
                var finished = await Task.WhenAny(tasks).WaitAsync(token);
                tasks.Remove(finished);
                if (await finished is string path) return path;
            }
            return null;
        }
        finally { stop.Cancel(); }
    }

    private static string Scan(string root, string machine, CancellationToken token)
    {
        var pending = new Queue<string>();
        pending.Enqueue(root);
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var priority = new[] { AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Path.Combine(user, "Downloads"), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) };

        foreach (var path in priority)
            if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
                CheckDirectory(path, machine, token, null) is string hit) return hit;

        while (pending.TryDequeue(out var folder) && !token.IsCancellationRequested)
            if (CheckDirectory(folder, machine, token, pending) is string hit) return hit;
        return null;
    }

    private static string CheckDirectory(string folder, string machine, CancellationToken token, Queue<string> pending)
    {
        try
        {
            if (token.IsCancellationRequested || (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                return null;
            var entries = new FileSystemEnumerable<(string Path, bool Directory)>(folder,
                (ref FileSystemEntry e) => (e.ToFullPath(), e.IsDirectory), Options)
            {
                ShouldIncludePredicate = (ref FileSystemEntry e) => e.IsDirectory ? pending != null :
                    e.Length is > 0 and <= 4096 &&
                    FileSystemName.MatchesSimpleExpression("ESVision-*.lic", e.FileName, ignoreCase: true)
            };
            foreach (var item in entries)
            {
                if (token.IsCancellationRequested) return null;
                if (item.Directory) pending.Enqueue(item.Path);
                else if (OfflineLicense.Matches(item.Path, machine)) return item.Path;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }
}


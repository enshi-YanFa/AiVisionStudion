using System.IO;
using System.Runtime.InteropServices;

namespace AiVisionStudio.Services;

public static partial class ProductionArchive
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong available, out ulong total, out ulong free);

    // Query the actual directory, including mounted volumes, UNC targets and account quotas.
    internal static bool TryGetAvailableBytes(string directory, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(directory)) return false;
        if (!Path.EndsInDirectorySeparator(directory)) directory += Path.DirectorySeparatorChar;
        if (!GetDiskFreeSpaceExW(directory, out var available, out _, out _)) return false;
        bytes = (long)Math.Min(available, long.MaxValue);
        return true;
    }

    private static string CheckSpace(string directory, ProductionArchiveOptions options)
    {
        if (options.ReserveBytes == 0 && options.WarningBytes == 0) return null;
        if (!TryGetAvailableBytes(directory, out long available))
        {
            int code = Marshal.GetLastPInvokeError();
            var message = $"无法核实生产存图目录的可用空间（系统错误 {code}）：{directory}";
            if (options.ReserveBytes > 0) throw new IOException(message + "。已启用预留空间保护，本张未保存。");
            return message;
        }

        const double gib = 1L << 30;
        if (options.ReserveBytes > 0 && available <= options.ReserveBytes)
            throw new IOException($"生产存图盘仅余 {available / gib:F2} GiB，已达到预留线 {options.ReserveBytes / gib:F2} GiB。" +
                $"本张未保存，请释放空间或更换存图目录：{directory}");
        if (options.WarningBytes > 0 && available <= options.WarningBytes)
            return $"生产存图盘空间预警：剩余 {available / gib:F2} GiB，预警线 {options.WarningBytes / gib:F2} GiB。" +
                $"请及时释放空间或更换存图目录：{options.RootDirectory}";
        return null;
    }
}

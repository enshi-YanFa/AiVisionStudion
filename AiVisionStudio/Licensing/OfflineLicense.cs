using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace EnshiVision.Licensing;

internal static class OfflineLicense
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "EnshiVision", "ES-Vision-Studio", "license.lic");

    internal static string MachineCode()
    {
        var type = Type.GetTypeFromProgID("WbemScripting.SWbemLocator", true)!;
        dynamic locator = Activator.CreateInstance(type)!;
        dynamic service = locator.ConnectServer(".", @"root\cimv2");
        try
        {
            string uuid = ReadProperty((object)service, "Win32_ComputerSystemProduct", "UUID");
            string identity;
            if (Guid.TryParse(uuid, out var guid) && guid != Guid.Empty &&
                guid != new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff"))
                identity = "UUID:" + guid.ToString("N");
            else
            {
                var board = ReadProperty((object)service, "Win32_BaseBoard", "SerialNumber").Trim().ToUpperInvariant();
                if (board.Length < 4 || board.Distinct().Count() < 2 ||
                    board is "NONE" or "UNKNOWN" or "DEFAULT STRING" or "NOT SPECIFIED" or "SYSTEM SERIAL NUMBER" ||
                    board.Contains("O.E.M."))
                    throw new InvalidOperationException("未取得有效硬件标识，请检查主板信息和 Windows WMI 服务。");
                identity = "BOARD:" + board;
            }
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes("ES-Vision-Studio/v1|" + identity));
            return string.Join("-", Convert.ToHexString(hash.AsSpan(0, 16)).Chunk(4).Select(x => new string(x)));
        }
        finally
        {
            Marshal.FinalReleaseComObject(service);
            Marshal.FinalReleaseComObject(locator);
        }
    }

    private static string ReadProperty(dynamic service, string table, string name)
    {
        dynamic rows = service.ExecQuery($"SELECT {name} FROM {table}");
        try
        {
            foreach (dynamic row in rows)
            {
                try { return Convert.ToString(row.Properties_.Item(name).Value) ?? ""; }
                finally { Marshal.FinalReleaseComObject(row); }
            }
            return "";
        }
        finally { Marshal.FinalReleaseComObject(rows); }
    }

    private static ClockStore Store(string machine) => new(machine, Path.GetDirectoryName(FilePath)!,
        @"Software\EnshiVision\ES-Vision-Studio\LicenseClock");

    internal static string RecoveryRequest(string machine) =>
        Store(machine).Challenge is string challenge ? LicenseFormat.Normalize(machine) + "#" + challenge : null;

    private static string ReadVerified(string path, string machine, out LicenseClock clock, bool import = false)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 4096) throw new FormatException("授权文件过大。");
        using var reader = new StreamReader(stream);
        var content = reader.ReadToEnd();
        var grant = LicenseFormat.Authenticate(content, machine);
        clock = null;
        if (grant.Until != null)
        {
            var store = Store(machine);
            clock = new LicenseClock(store, grant, store.Check(grant, import));
        }
        return content;
    }

    internal static bool Matches(string path, string machine)
    {
        try { ReadVerified(path, machine, out _); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
                                   or CryptographicException or ArgumentException) { return false; }
    }

    internal static bool IsAuthorized(string machine, out string reason, out LicenseClock clock)
    {
        clock = null;
        reason = "请将机器码发给授权方。收到 ESVision-*.lic 后，保存到本机或 U 盘任意可读目录，保留原文件名。";
        if (!File.Exists(FilePath)) return false;
        try { ReadVerified(FilePath, machine, out clock); return true; }
        catch (Exception ex) { reason = ex.Message; return false; }
    }

    internal static void Import(string path, string machine)
    {
        var content = ReadVerified(path, machine, out _, import: true);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, content);
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}

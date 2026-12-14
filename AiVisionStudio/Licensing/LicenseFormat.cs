using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace EnshiVision.Licensing;

internal static class LicenseFormat
{
    internal static string Normalize(string code)
    {
        var value = code.Trim().Replace("-", "").ToUpperInvariant();
        if (value.Length != 32 || !value.All(Uri.IsHexDigit))
            throw new FormatException("机器码应包含 32 位十六进制字符，请从客户软件中复制。");
        return value;
    }

    internal static string Payload(string machine, DateOnly? until) =>
        string.Join("|", "ES-Vision-Studio/v1", Normalize(machine),
            until?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "permanent");

    internal static void Verify(string license, string machine)
    {
        if (license.Length > 4096) throw new FormatException("授权文件过大。");
        var fields = license.Trim().Split('|');
        if (fields.Length != 4 || fields[0] != "ES-Vision-Studio/v1")
            throw new FormatException("文件不是 ES-Vision-Studio 授权。");
        var signed = Encoding.UTF8.GetBytes(string.Join("|", fields, 0, 3));
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(Convert.FromBase64String(IssuerPublicKey.Value), out _);
        if (!verifier.VerifyData(signed, Convert.FromBase64String(fields[3]), HashAlgorithmName.SHA256))
            throw new FormatException("签名无效，授权文件可能已被修改。");
        if (fields[1] != Normalize(machine))
            throw new FormatException("此授权属于另一台电脑。");
        if (fields[2] == "permanent") return;
        var end = DateOnly.ParseExact(fields[2], "yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (DateOnly.FromDateTime(DateTime.Today) > end)
            throw new FormatException($"授权已于 {end:yyyy-MM-dd} 到期。");
    }
}

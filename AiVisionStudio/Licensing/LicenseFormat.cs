using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace EnshiVision.Licensing;

internal sealed record LicenseGrant(string Machine, string Id, DateTimeOffset? Until,
    DateTimeOffset? Issued, string Recovery);

internal static class LicenseFormat
{
    internal static string Normalize(string code)
    {
        var value = code.Trim().Replace("-", "").ToUpperInvariant();
        if (value.Length != 32 || !value.All(Uri.IsHexDigit))
            throw new FormatException("机器码应包含 32 位十六进制字符，请从客户软件中复制。");
        return value;
    }

    private const string Legacy = "ES-Vision-Studio/v1";
    private const string Timed = "ES-Vision-Studio/v2";
    private const string Stamped = "ES-Vision-Studio/v3";
    internal static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(1);

    internal static string Request(string input)
    {
        var parts = input.Trim().Split('#');
        if (parts.Length == 1) return Normalize(input);
        if (parts.Length != 2 || parts[1].Length != 32 || !parts[1].All(Uri.IsHexDigit))
            throw new FormatException("恢复请求不完整，请从客户软件重新复制。");
        return Normalize(parts[0]) + "#" + parts[1].ToUpperInvariant();
    }

    internal static string Payload(string machine, DateTimeOffset? until, DateTimeOffset? issuedAt = null)
    {
        var request = Request(machine).Split('#');
        if (until == null)
        {
            if (request.Length > 1) throw new FormatException("时间恢复需要选择限时授权。");
            return $"{Legacy}|{request[0]}|permanent";
        }
        var issued = issuedAt ?? DateTimeOffset.UtcNow;
        if (until <= issued || until <= DateTimeOffset.UtcNow) throw new FormatException("截止时间必须晚于当前时间。");
        return string.Join("|", Stamped, request[0], string.Join(",",
            issued.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            until.Value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            request.Length == 2 ? request[1] : "-"));
    }

    internal static string Describe(DateTimeOffset? until) => until.HasValue
        ? $"到期时间 {until.Value.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}" : "永久授权";

    internal static DateTimeOffset? Verify(string license, string machine)
    {
        var grant = Authenticate(license, machine);
        var now = DateTimeOffset.UtcNow;
        if (grant.Issued - now > ClockTolerance) throw new FormatException("当前时间早于授权签发时间。");
        if (now >= grant.Until) throw new FormatException("授权已到期。");
        return grant.Until;
    }

    private static DateTimeOffset ParseUtc(string value) =>
        DateTimeOffset.ParseExact(value, "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    // Authenticate before reading or updating the customer's persistent clock.
    internal static LicenseGrant Authenticate(string license, string machine)
    {
        if (license.Length > 4096) throw new FormatException("授权文件过大。");
        var fields = license.Trim().Split('|');
        if (fields.Length != 4 || fields[0] is not (Legacy or Timed or Stamped))
            throw new FormatException("文件不是 ES-Vision-Studio 授权。");
        var signed = Encoding.UTF8.GetBytes(string.Join("|", fields, 0, 3));
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(Convert.FromBase64String(IssuerPublicKey.Value), out _);
        if (!verifier.VerifyData(signed, Convert.FromBase64String(fields[3]), HashAlgorithmName.SHA256))
            throw new FormatException("签名无效，授权文件可能已被修改。");
        var expected = Request(machine).Split('#');
        if (fields[1] != expected[0])
            throw new FormatException("此授权属于另一台电脑。");
        var id = Convert.ToHexString(SHA256.HashData(signed));
        DateTimeOffset? end = null, issued = null;
        string recovery = null;
        if (fields[0] == Stamped)
        {
            var times = fields[2].Split(',');
            if (times.Length != 3) throw new FormatException("授权时间格式无效。");
            issued = ParseUtc(times[0]);
            end = ParseUtc(times[1]);
            if (end <= issued) throw new FormatException("无效授权期限。");
            if (times[2] != "-") recovery = Normalize(times[2]);
        }
        else if (fields[0] == Timed) end = ParseUtc(fields[2]);
        else if (fields[2] != "permanent")
        {
            // Existing v1 licenses include the entire final local calendar day.
            var date = DateOnly.ParseExact(fields[2], "yyyy-MM-dd", CultureInfo.InvariantCulture);
            end = date == DateOnly.MaxValue ? DateTimeOffset.MaxValue :
                new DateTimeOffset(date.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local));
        }
        if (expected.Length == 2 && recovery != expected[1]) throw new FormatException("恢复请求不匹配。");
        return new LicenseGrant(fields[1], id, end, issued, recovery);
    }
}

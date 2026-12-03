namespace AiVisionStudio.Services;

/// <summary>文本只表示 PDU（功能码及其数据），站号、事务号和长度由 TCP 会话填写。</summary>
public static class ModbusPduText
{
    public static byte[] Parse(string text)
    {
        var groups = (text ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        int digits = groups.Sum(group => group.Length);
        if (digits is 0 or > 506)
            throw new FormatException("Modbus 请求 PDU 须为 1 至 253 字节，填写功能码和数据。");
        if (groups.Any(group => group.Length % 2 != 0 || !group.All(Uri.IsHexDigit)))
            throw new FormatException("Modbus 请求须按完整十六进制字节填写，例如 03 00 00 00 01。");

        var pdu = Convert.FromHexString(string.Concat(groups));
        if (pdu[0] is 0 or > 127)
            throw new FormatException("首字节须为请求功能码（01–7F），站号和 MBAP 帧头由框架填写。");
        return pdu;
    }

    public static string Format(byte[] pdu) => BitConverter.ToString(pdu).Replace('-', ' ');
}

using System.Globalization;
using System.Text;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Modbus 寄存器文本编解码。每个字段独立对齐，字节序只作用于寄存器内部。</summary>
internal static class ModbusRegisterText
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Encoding Ascii = Encoding.GetEncoding(20127, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    private static Encoding ResolveEncoding(string encodingName) =>
        encodingName?.Trim().ToUpperInvariant() switch
        {
            "UTF-8" => Utf8,
            "ASCII" => Ascii,
            "GBK" => CodePagesEncodingProvider.Instance.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                ?? throw new NotSupportedException("当前运行环境缺少 GBK 编码支持"),
            _ => throw new ArgumentException($"不支持的 Modbus 字符串编码：{encodingName}")
        };

    private static bool NeedsSwap(string order) =>
        order?.Trim().ToUpperInvariant() switch
        {
            "AB" => false,
            "BA" => true,
            _ => throw new ArgumentException($"不支持的 Modbus 寄存器内字节顺序：{order}")
        };

    private static void SwapBytes(Span<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i += 2)
            (bytes[i], bytes[i + 1]) = (bytes[i + 1], bytes[i]);
    }

    internal static string Unpack(ReadOnlySpan<byte> registers, string encodingName, string order, int expectedBytes)
    {
        if (registers.IsEmpty || registers.Length % 2 != 0)
            throw new ArgumentException("Modbus 字符串必须包含完整的 16 位寄存器");
        var encoding = ResolveEncoding(encodingName);
        var bytes = registers.ToArray();
        if (NeedsSwap(order)) SwapBytes(bytes);

        // 只去掉右侧的填充和行结束符。中间的 NUL 可能表示混入上件残留数据，不能截取前半段当作条码。
        int length = bytes.Length;
        while (length > 0 && bytes[length - 1] is 0 or 32 or 13 or 10) length--;
        if (expectedBytes != 0 && length != expectedBytes)
            throw new ArgumentException($"Modbus 条码应为 {expectedBytes} 字节，实读 {length} 字节，请检查寄存器数量和运控数据");
        string text;
        try { text = encoding.GetString(bytes, 0, length); }
        catch (DecoderFallbackException ex)
        {
            throw new ArgumentException($"Modbus 字符串无法按 {encodingName} 解码，请检查编码、字节序和寄存器数量", ex);
        }
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("Modbus 读到空条码，请确认运控已写入本件数据");
        if (text.Any(char.IsControl)) throw new ArgumentException("Modbus 条码含控制字符，请检查寄存器内容和字节序");
        return text;
    }

    internal static byte[] Pack(IReadOnlyList<object> values, string encodingName, string order, int fixedRegisters, int availableRegisters, out int payloadBytes)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (availableRegisters is < 0 or > 65536 || fixedRegisters is < 0 or > 65536)
            throw new ArgumentException("Modbus 字符串寄存器数量超出范围");
        if (values.Count == 0) throw new ArgumentException("Modbus 字符串写入列表为空");
        int minimumWidth = Math.Max(1, fixedRegisters);
        if ((long)minimumWidth * values.Count > availableRegisters)
            throw new ArgumentException("Modbus 字符串所需寄存器超出起始地址后的可用范围");
        var encoding = ResolveEncoding(encodingName);
        bool swap = NeedsSwap(order);

        // 首轮只计数、校验，避免为超长输入分配大缓冲，也保证协议层得到的是完整报文数据。
        int totalRegisters = 0;
        payloadBytes = 0;
        for (int i = 0; i < values.Count; i++)
        {
            string text = Text(values[i], i + 1);
            int allowed = fixedRegisters == 0 ? availableRegisters - totalRegisters : fixedRegisters;
            int bytes;
            try { bytes = encoding.GetByteCount(text); }
            catch (EncoderFallbackException ex)
            {
                throw new ArgumentException($"Modbus 字符串第 {i + 1} 项含有无法用 {encodingName} 编码的字符", ex);
            }
            if (bytes > allowed * 2)
            {
                string limit = fixedRegisters == 0 ? "地址范围只剩" : "当前定长配置为";
                throw new ArgumentException($"Modbus 字符串第 {i + 1} 项编码后为 {bytes} 字节，需要 {Registers(bytes)} 个寄存器，{limit} {allowed} 个寄存器（{allowed * 2} 字节）");
            }
            int width = fixedRegisters == 0 ? Registers(bytes) : fixedRegisters;
            if (width > availableRegisters - totalRegisters)
                throw new ArgumentException($"Modbus 字符串第 {i + 1} 项超出可用寄存器范围");
            totalRegisters += width;
            payloadBytes += bytes;
        }

        // 新数组的零字节同时用于空字符串、奇数字节尾部及定长字段剩余空间。
        var packed = new byte[totalRegisters * 2];
        int offset = 0;
        foreach (var value in values)
        {
            string text = Convert.ToString(value, CultureInfo.InvariantCulture);
            int bytes = encoding.GetBytes(text.AsSpan(), packed.AsSpan(offset));
            offset += 2 * (fixedRegisters == 0 ? Registers(bytes) : fixedRegisters);
        }
        if (swap) SwapBytes(packed);
        return packed;
    }

    private static int Registers(int bytes) => Math.Max(1, bytes / 2 + bytes % 2);

    private static string Text(object value, int item) => value switch
    {
        string text => text,
        char or bool or byte or sbyte or short or ushort or int or uint or long or ulong or decimal => Convert.ToString(value, CultureInfo.InvariantCulture),
        float f when float.IsFinite(f) => f.ToString(CultureInfo.InvariantCulture),
        double d when double.IsFinite(d) => d.ToString(CultureInfo.InvariantCulture),
        _ => throw new ArgumentException($"Modbus 字符串第 {item} 项应为文本或有限标量，当前为 {value?.GetType().Name ?? "空值"}")
    };
}

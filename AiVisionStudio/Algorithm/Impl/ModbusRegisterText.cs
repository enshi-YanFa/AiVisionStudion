using System.Globalization;
using System.Text;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>把有序文本字段编码为连续的 16 位保持寄存器，每个字段独立对齐。</summary>
internal static class ModbusRegisterText
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Encoding Ascii = Encoding.GetEncoding(20127, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    internal static byte[] Pack(IReadOnlyList<object> values, string encodingName, string order, int fixedRegisters, int availableRegisters, out int payloadBytes)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (availableRegisters is < 0 or > 65536 || fixedRegisters is < 0 or > 65536)
            throw new ArgumentException("Modbus 字符串寄存器数量超出范围");
        if (values.Count == 0) throw new ArgumentException("Modbus 字符串写入列表为空");
        int minimumWidth = Math.Max(1, fixedRegisters);
        if ((long)minimumWidth * values.Count > availableRegisters)
            throw new ArgumentException("Modbus 字符串所需寄存器超出起始地址后的可用范围");

        Encoding encoding = encodingName?.Trim().ToUpperInvariant() switch
        {
            "UTF-8" => Utf8,
            "ASCII" => Ascii,
            "GBK" => CodePagesEncodingProvider.Instance.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                ?? throw new NotSupportedException("当前运行环境缺少 GBK 编码支持"),
            _ => throw new ArgumentException($"不支持的 Modbus 字符串编码：{encodingName}")
        };
        bool swap = order?.Trim().ToUpperInvariant() switch
        {
            "AB" => false,
            "BA" => true,
            _ => throw new ArgumentException($"不支持的 Modbus 寄存器内字节顺序：{order}")
        };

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
        if (swap)
            for (int i = 0; i < packed.Length; i += 2)
                (packed[i], packed[i + 1]) = (packed[i + 1], packed[i]);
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

using System.Globalization;
using System.IO;
using System.Text;

namespace AiVisionStudio.Services;

/// <summary>单通道 ASCII 十进制协议。所有模板都包含完整帧，不再追加通用串口结束符。</summary>
public sealed record LightCommand
{
    public string Query { get; set; } = "";
    public string Reply { get; set; } = "";
    public string Write { get; set; } = "";
    public string Ack { get; set; } = "";
    public int Digits { get; set; }
    public int Minimum { get; set; }
    public int Maximum { get; set; } = 255;

    internal void Validate(string name)
    {
        if (Digits is < 0 or > 10 || Minimum < 0 || Maximum < Minimum ||
            Digits > 0 && Maximum.ToString(CultureInfo.InvariantCulture).Length > Digits)
            throw new ArgumentException($"{name}的写入范围或十进制位数无效，0 位表示不补零。");
        foreach (var text in new[] { Query, Reply, Write, Ack })
        {
            if (string.IsNullOrEmpty(text) || text.Any(c => c > 127) ||
                text.Replace("{ch}", "").Replace("{lo}", "").Replace("{v}", "").IndexOfAny(['{', '}']) >= 0)
                throw new ArgumentException($"{name}的四个 ASCII 模板均须填写，变量支持 {{ch}}、{{lo}}、{{v}}。");
        }
        if (Query.Contains("{v}") || Reply.Split("{v}").Length != 2 || Write.Split("{v}").Length != 2)
            throw new ArgumentException($"{name}的查询指令不能含数值，查询返回和写入指令均须包含一个 {{v}}。");
    }

    private static string Format(string template, string channel) =>
        DeviceProfile.DecodeTerminator(template).Replace("{ch}", channel).Replace("{lo}", channel.ToLowerInvariant());

    internal int Read(Func<string, string> exchange, string channel)
    {
        var parts = Format(Reply, channel).Split("{v}");
        var actual = exchange(Format(Query, channel));
        int length = actual.Length - parts[0].Length - parts[1].Length;
        // 允许读到面板上的 0，即使该参数写入最小值为 1。
        if (length < 1 || Digits > 0 && length != Digits ||
            !actual.StartsWith(parts[0], StringComparison.Ordinal) || !actual.EndsWith(parts[1], StringComparison.Ordinal) ||
            !int.TryParse(actual.AsSpan(parts[0].Length, length), NumberStyles.None, CultureInfo.InvariantCulture, out int value) ||
            value > Maximum)
            throw new IOException($"通道 {channel} 返回格式或数值与光源协议不符，请检查通道和查询返回模板。");
        return value;
    }

    internal void WriteAcknowledged(Func<string, int, string> exchange, string channel, int value)
    {
        if (value < Minimum || value > Maximum)
            throw new ArgumentException($"写入值须在 {Minimum}–{Maximum} 之间。");
        var number = value.ToString($"D{Digits}", CultureInfo.InvariantCulture);
        var expected = Format(Ack, channel).Replace("{v}", number);
        var result = exchange(Format(Write, channel).Replace("{v}", number), expected.Length);
        if (result != expected)
            throw new IOException($"通道 {channel} 写入应答不匹配，请重新读取确认。");
    }

    internal void WriteVerified(Func<string, string> exchange, string channel, int value)
    {
        WriteAcknowledged((text, _) => exchange(text), channel, value);
        var actual = Read(exchange, channel);
        if (actual != value) throw new IOException($"通道 {channel} 写入后回读为 {actual}，期望 {value}。");
    }

    internal int ReplyLength(string channel) =>
        Digits == 0 ? 65536 : Format(Reply, channel).Length - "{v}".Length + Digits;
}

public sealed record SerialLightProfile
{
    public string Channels { get; set; } = "1,2,3,4";
    public LightCommand Brightness { get; set; } = new();
    public LightCommand Pulse { get; set; } = new() { Maximum = 999 };
    public bool UsePulse { get; set; }
    internal string[] Codes => (Channels ?? "").Split([',', '，'], StringSplitOptions.TrimEntries);
    internal SerialLightProfile Copy() => this with
    {
        Brightness = (Brightness ?? new()) with { }, Pulse = (Pulse ?? new()) with { }
    };

    // PM-D-24W120-4T V2022，串口写脉宽为 0001–0999，查询可能返回 0000。
    public static SerialLightProfile Rsee() => new()
    {
        Channels = "A,B,C,D", UsePulse = true,
        Brightness = new() { Query = "S{ch}#", Reply = "{lo}{v}", Write = "S{ch}{v}#", Ack = "{ch}", Digits = 4 },
        Pulse = new() { Query = "SP{ch}#", Reply = "p{lo}{v}", Write = "SP{ch}{v}#", Ack = "P{ch}", Digits = 4, Minimum = 1, Maximum = 999 }
    };

    internal void Validate()
    {
        var codes = Codes;
        if (codes.Any(c => c.Length == 0 || !c.All(char.IsAsciiLetterOrDigit)) || codes.Distinct().Count() != codes.Length)
            throw new ArgumentException("通道代码请用英文或数字，逗号分隔且不能重复。");
        Brightness.Validate("亮度");
        if (UsePulse) Pulse.Validate("脉宽");
        foreach (var cmd in UsePulse ? new[] { Brightness, Pulse } : [Brightness])
            if (codes.Length > 1 && new[] { cmd.Query, cmd.Write }.Any(t => !t.Contains("{ch}") && !t.Contains("{lo}")))
                throw new ArgumentException("多通道查询和写入指令须含 {ch} 或 {lo}。");
    }

    internal static Task<T> RunAsync<T>(DeviceProfile device, CancellationToken token, Func<Func<string, string>, T> operation)
    {
        device.Validate();
        if (!device.Enabled || device.Protocol != "串口" || device.Light == null)
            throw new ArgumentException("请启用串口并选择光源协议。");
        return Task.Run(() =>
        {
            using var port = new SerialDevice(device);
            string Exchange(string command)
            {
                var bytes = port.Exchange(Encoding.ASCII.GetBytes(command), token);
                if (bytes.Length == 0) throw new IOException($"{device.ComPort} 无应答，请检查串口和控制器。");
                return Encoding.ASCII.GetString(bytes);
            }
            return operation(Exchange);
        }, token);
    }
}

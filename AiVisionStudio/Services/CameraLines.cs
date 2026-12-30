using System.IO;
using System.Text.RegularExpressions;

namespace AiVisionStudio.Services;

// GenICam selector changes and the dependent operation must hold the same camera lock.
internal sealed class CameraLines(Func<string, TriggerNode> node, Action<string,string> set,
    Func<string,bool> read, Action<string,bool> write)
{
    internal static bool UsesTriggerInput(DeviceProfile p, string line)
    {
        bool Same(string source) => string.Equals(line, source, StringComparison.OrdinalIgnoreCase);
        if (!p.IsLineScan) return p.TriggerMode == "硬触发" && Same(p.TriggerSource);
        var scan = p.LineScan;
        return scan.FrameEnabled && Same(scan.FrameSource) || scan.LineEnabled && Same(scan.LineSource) ||
            scan.Encoder && (Same(scan.EncoderA) || Same(scan.EncoderB));
    }

    public static void Validate(DeviceProfile p)
    {
        var inputs = DigitalIo.Addresses(p.IoCameraInputs);
        var outputs = DigitalIo.Addresses(p.IoCameraOutputs);
        var lines = new HashSet<string>();
        var users = new HashSet<string>();
        if (inputs.Length > 16 || outputs.Length > 16) throw new ArgumentException("相机 DI、DO 每组最多 16 路");
        foreach (var line in inputs)
            if (!Regex.IsMatch(line, @"^Line(0|[1-9][0-9]*)$") || !lines.Add(line))
                throw new ArgumentException("相机输入应为不重复的 Line 编号，例如 Line0,Line2");
        foreach (var mapping in outputs)
        {
            var parts = mapping.Split('=', StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !Regex.IsMatch(parts[0], @"^Line(0|[1-9][0-9]*)$") ||
                !Regex.IsMatch(parts[1], @"^UserOutput(0|[1-9][0-9]*)$") ||
                !lines.Add(parts[0]) || !users.Add(parts[1]))
                throw new ArgumentException("相机输出格式为 Line1=UserOutput0，线路和输出源不可重复");
            if (UsesTriggerInput(p, parts[0]))
                throw new ArgumentException("相机硬触发输入不能同时用作输出：" + parts[0]);
        }
        if (p.Protocol == "海康 MVS" && p.Strobe.Mode != HikStrobeSettings.Keep && lines.Contains(p.Strobe.Line))
            throw new ArgumentException($"相机 I/O 与频闪不能共用 {p.Strobe.Line}，请分别选择线路。");
    }

    private TriggerNode Required(string key) => node(key) ?? throw new IOException("相机不支持节点 " + key);
    private void Select(string key, string value)
    {
        var state = Required(key);
        if (state.Current == value) return;
        if (!state.Allows(value)) throw new IOException($"{key} 不支持 {value}，{state.Describe()}");
        set(key, value);
        if (Required(key).Current != value) throw new IOException($"{key} 未切换到 {value}");
    }

    private void Route(string mapping, bool output, bool configure)
    {
        var parts = mapping.Split('=', StringSplitOptions.TrimEntries);
        Select("LineSelector", parts[0]);
        string mode = Required("LineMode").Current;
        if (mode != (output ? "Output" : "Input"))
            throw new IOException($"{parts[0]} 当前模式为 {mode}，请先在相机工具确认线路方向");
        if (!output) return;
        Select("UserOutputSelector", parts[1]);
        if (configure) Select("LineSource", parts[1]);
        if (Required("LineSource").Current != parts[1])
            throw new IOException($"{parts[0]} 未映射到 {parts[1]}，请先设置相机输出源");
    }

    internal string Describe(CancellationToken token)
    {
        var selector = Required("LineSelector");
        var rows = new List<string>();
        try
        {
            foreach (var line in selector.Values.Append(selector.Current).Distinct())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    Select("LineSelector", line);
                    string mode = Required("LineMode").Current;
                    string detail = mode switch
                    {
                        "Input" => read("LineStatus") ? "高电平" : "低电平",
                        "Output" => Required("LineSource").Describe(),
                        _ => "请使用厂商工具核对线路功能"
                    };
                    rows.Add($"{line}    {mode}    {detail}");
                }
                catch (IOException error) { rows.Add($"{line}    {error.Message}"); }
            }
            return string.Join(Environment.NewLine, rows);
        }
        finally { Select("LineSelector", selector.Current); }
    }

    internal bool[] Access(DeviceProfile p, bool output, IReadOnlyDictionary<int,bool> changes,
        CancellationToken token, bool configure = false)
    {
        if (configure) Validate(p);
        var mappings = DigitalIo.Addresses(output ? p.IoCameraOutputs : p.IoCameraInputs);
        var bits = new bool[mappings.Length];
        var oldLine = Required("LineSelector").Current;
        var oldUser = output ? Required("UserOutputSelector").Current : null;
        try
        {
            if (configure)
            {
                // Validate every route before touching any physical source.
                foreach (var mapping in mappings)
                {
                    token.ThrowIfCancellationRequested();
                    var pair = mapping.Split('=', StringSplitOptions.TrimEntries);
                    Select("LineSelector", pair[0]);
                    if (Required("LineMode").Current != "Output" || !Required("LineSource").Allows(pair[1]))
                        throw new IOException($"相机不支持输出映射 {mapping}");
                    Select("UserOutputSelector", pair[1]);
                    read("UserOutputValue");
                }
            }
            for (int i = 0; i < mappings.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                Route(mappings[i], output, configure);
                bits[i] = read(output ? "UserOutputValue" : "LineStatus");
            }
            if (changes != null)
                foreach (var (index, value) in changes)
                {
                    token.ThrowIfCancellationRequested();
                    Route(mappings[index], true, false);
                    write("UserOutputValue", value);
                    if (read("UserOutputValue") != value) throw new IOException($"相机 DO{index} 输出回读不一致");
                }
            return bits;
        }
        finally
        {
            try { if (oldUser != null) Select("UserOutputSelector", oldUser); }
            finally { Select("LineSelector", oldLine); }
        }
    }
}

internal sealed class CameraIoDriver(DeviceRuntime runtime, DeviceProfile p) : IDigitalIo
{
    public Task<bool[]> ReadAsync(bool outputs, CancellationToken token) => Execute(outputs, null, token);
    public Task WriteAsync(IReadOnlyDictionary<int,bool> values, CancellationToken token) => Execute(true, values, token);
    public Task ConfigureAsync(CancellationToken token) => Execute(true, null, token, true);

    public Task<string> DescribeAsync(CancellationToken token) => UseAsync(lines => lines.Describe(token), token);

    private Task<bool[]> Execute(bool output, IReadOnlyDictionary<int,bool> changes, CancellationToken token,
        bool configure = false) => UseAsync(lines => lines.Access(p, output, changes, token, configure), token);

    private async Task<T> UseAsync<T>(Func<CameraLines,T> action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!runtime.IsConnected(p) && !await runtime.ConnectAreaCameraAsync(p, token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            throw new IOException("相机 I/O 连接失败");
        }
        return await Task.Run(() =>
        {
            if (p.Protocol == DeviceProfile.OptProtocol)
                return runtime.OptCamera(p).UseLines(p, action, token);
            var batch = runtime.CameraBatchFor(p) ?? throw new IOException("相机会话已断开");
            return batch.UseLines(p, action, token);
        }, token).ConfigureAwait(false);
    }
}

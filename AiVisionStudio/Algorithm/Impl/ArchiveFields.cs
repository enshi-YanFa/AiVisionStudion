using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Media.Media3D;
using AiVisionStudio.Services;

namespace AiVisionStudio.Algorithm.Impl;

internal sealed class ArchiveFields
{
    internal const string DefaultTemplate = "{时间戳}_{判定}_{图像类型}";
    internal static readonly string[] Tokens = ["时间戳", "日期", "时间", "班次", "模式", "图像类型", "判定"];
    private static readonly Regex Placeholder = new(@"\{([^{}]+)\}|[{}]", RegexOptions.CultureInvariant);
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private readonly ParamBag _parameters;
    private readonly Dictionary<string, object> _values = new(StringComparer.Ordinal);
    private readonly List<string> _names;
    private readonly string _stateName;
    public bool? Passed { get; }
    public bool ShouldSave { get; }
    private Dictionary<string, string> _rendered;

    // A hidden measurement or a skipped photo can still be part of the inspection record.
    internal IReadOnlyDictionary<string, string> TraceFields()
    {
        var fields = _rendered ?? new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string name in _names)
            if (!fields.ContainsKey(name))
                fields[name] = name == _stateName ? ProductionArchive.Status(Passed) : FormatField(_parameters, name, Value(name));
        return fields;
    }

    public ArchiveFields(ParamBag parameters)
    {
        _parameters = parameters;
        _names = parameters.LiteralNames("_input_list");
        _stateName = parameters.Has("State Source") ? parameters.TextValue("State Source") : "无判定";
        if (_stateName != "无判定")
        {
            Passed = Value(_stateName) switch
            {
                bool passed => passed,
                string s when s.Trim().ToUpperInvariant() is "OK" or "TRUE" => true,
                string s when s.Trim().ToUpperInvariant() is "NG" or "FALSE" => false,
                _ => throw new ArgumentException($"判定参数「{_stateName}」须为 OK、NG 或布尔值")
            };
        }
        ShouldSave = parameters.Str("Save Condition", "全部保存") switch
        {
            "全部保存" => true,
            "仅 OK" or "仅 NG" when Passed == null => throw new ArgumentException("按结果存图时，请先选择检测判定来源"),
            "仅 OK" => Passed == true,
            "仅 NG" => Passed == false,
            _ => throw new ArgumentException("请选择有效的存图条件")
        };
    }

    private object Value(string name)
    {
        if (!_names.Contains(name)) throw new ArgumentException($"存图参数「{name}」不存在，请检查参数来源");
        if (!_values.TryGetValue(name, out var value))
            _values[name] = value = _parameters.GroupMember(name, "Value", preserveText: true);
        return value;
    }

    public DateTimeOffset CaptureTime(DateTimeOffset trigger)
    {
        var source = _parameters.Has("Time Source") ? _parameters.TextValue("Time Source") : "本轮触发时间";
        if (source == "本轮触发时间") return trigger.ToLocalTime();
        return Value(source) switch
        {
            DateTimeOffset stamp => stamp.ToLocalTime(),
            DateTime local => new DateTimeOffset(local).ToLocalTime(),
            string s when DateTimeOffset.TryParse(s, Invariant, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal,
                out var stamp) => stamp.ToLocalTime(),
            _ => throw new ArgumentException($"归档时间「{source}」无效，请使用带日期的 ISO 时间")
        };
    }

    private Point3D? ReadPosition(string name, string mode)
    {
        double? Axis(string axis)
        {
            var raw = Convert.ToString(_parameters.GroupMember(name, mode + " " + axis, preserveText: true), Invariant);
            if (string.IsNullOrWhiteSpace(raw)) return null;
            if (!double.TryParse(raw, NumberStyles.Float, Invariant, out var coordinate) ||
                !double.IsFinite(coordinate) || (mode == "2D" && coordinate < 0))
                throw new ArgumentException($"存图参数「{name}」的 {mode} 位置 {axis} 无效");
            return coordinate;
        }

        var x = Axis("X");
        var y = Axis("Y");
        var z = mode == "3D" ? Axis("Z") : null;
        return x == null && y == null && z == null ? null : new Point3D(x ?? 0, y ?? 0, z ?? 0);
    }

    public (ProductionImageCaption Caption, string Stem) Render(DateTimeOffset time, string mode, string role, string shift)
    {
        string template = _parameters.TextValue("File Template");
        if (string.IsNullOrWhiteSpace(template)) template = DefaultTemplate;
        var text = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = new List<string>();
        var blocks = new List<CaptionBlock>();
        bool showStatus = false;
        foreach (var name in _names)
        {
            bool visible = _parameters.ConfiguredGroup(name)?.GetValueOrDefault("Show") is not "隐藏";
            if (name == _stateName)
            {
                if (visible && ReadPosition(name, mode) is { } position)
                    blocks.Add(new CaptionBlock(Passed, null, position));
                else showStatus = visible;
                text[name] = ProductionArchive.Status(Passed);
                continue;
            }
            if (!visible && !template.Contains("{" + name + "}", StringComparison.Ordinal)) continue;
            var unit = _parameters.GroupMember(name, "Unit", preserveText: true)?.ToString()?.Trim();
            var formatted = FormatField(_parameters, name, Value(name));
            text[name] = formatted;
            if (!visible || formatted.Length == 0) continue;
            var line = name + "：" + formatted + (string.IsNullOrEmpty(unit) ? "" : " " + unit);
            if (ReadPosition(name, mode) is { } anchor) blocks.Add(new CaptionBlock(null, line, anchor));
            else lines.Add(line);
        }
        if (showStatus || lines.Count > 0)
            blocks.Insert(0, new CaptionBlock(showStatus ? Passed : null, string.Join("\n", lines)));
        var caption = new ProductionImageCaption(blocks);
        _rendered = text;
        return (caption, FileStem(template, time, mode, role, shift, ProductionArchive.Status(Passed), text));
    }

    internal static string FileStem(string template, DateTimeOffset time, string mode, string role, string shift,
        string status, IReadOnlyDictionary<string, string> fields)
    {
        if (string.IsNullOrWhiteSpace(template)) template = DefaultTemplate;
        if (template.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)) template = template[..^4];
        string result = Placeholder.Replace(template, match => match.Groups[1].Value switch
        {
            "时间戳" => time.ToString("yyyyMMdd_HHmmssfff", Invariant),
            "日期" => time.ToString("yyyyMMdd", Invariant),
            "时间" => time.ToString("HHmmssfff", Invariant),
            "模式" => mode,
            "图像类型" => role,
            "班次" => shift,
            "判定" => status,
            "" => throw new ArgumentException("文件名模板中请使用完整的 {参数名}"),
            var key => fields.TryGetValue(key, out var value) ? value : throw new ArgumentException($"文件名模板找不到参数「{key}」")
        });
        if (string.IsNullOrWhiteSpace(result)) throw new ArgumentException("生成的文件名为空，请检查模板和绑定值");
        return ProductionArchive.SafeSegment(result, "存图", 180);
    }

    internal static string FormatField(ParamBag parameters, string name, object value)
    {
        if (parameters.ConfiguredGroup(name)?.GetValueOrDefault("_legacyBarcode") is true)
        {
            string key = name + ".Value";
            if (!parameters.Bindings.ContainsKey(key) && !parameters.Globals.ContainsKey(key)
                || string.IsNullOrWhiteSpace(value?.ToString())) return "无条码";
        }
        return Format(value, Precision(parameters, name));
    }

    internal static int Precision(ParamBag parameters, string name)
    {
        var digits = parameters.GroupMember(name, "Digits")?.ToString();
        if (digits is null or "原值") return -1;
        if (!int.TryParse(digits, out int d) || d is < 0 or > 10)
            throw new ArgumentException($"「{name}」小数位须为原值或 0 至 10");
        return d;
    }

    internal static string Format(object value, int digits)
    {
        if (value == null) return "";
        if (value is bool flag) return flag ? "OK" : "NG";
        if (value is IReadOnlyDictionary<string, object> map)
            return string.Join("、", map.Select(kv => kv.Key + "=" + Convert.ToString(kv.Value, Invariant)));
        if (value is IEnumerable items && value is not string)
        {
            var rows = items.Cast<object>().ToArray();
            if (rows.All(row => row is IReadOnlyDictionary<string, object> entry &&
                (entry.ContainsKey("ClassName") || entry.ContainsKey("DefectType") || entry.ContainsKey("Kind") || entry.ContainsKey("Label"))))
                return string.Join("、", ProductionImages2D.ReadDefectTypes(rows));
            return string.Join("、", rows.Select(item => Format(item, digits)));
        }
        if (digits >= 0 && double.TryParse(Convert.ToString(value, Invariant), NumberStyles.Float, Invariant, out double number))
            return number.ToString("F" + digits, Invariant);
        return Convert.ToString(value, Invariant)?.Trim() ?? "";
    }
}

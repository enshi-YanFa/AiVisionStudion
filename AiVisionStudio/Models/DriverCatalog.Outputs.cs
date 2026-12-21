namespace AiVisionStudio.Models;

public static partial class DriverCatalog
{
    private static readonly Dictionary<string, string> _outputLabels = new(StringComparer.OrdinalIgnoreCase);

    // 仅用于界面。输出池、绑定路径、脚本和工程文件始终使用原始字段名。
    public static string OutputLabel(string driver, string name, bool member = false)
    {
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(driver) || name[0] == '[') return name;
        bool status = !member && name is ("Result" or "Warning" or "Message" or "Time");
        if (!status && (driver is "CSharp" or "Lua" || driver == "Value Setting" && name != "ResultArray"))
            return name;

        // 多通道采集将每台相机的输出放在对应通道下，沿用设备采集的字段说明。
        var source = member && driver == "Capture" ? "ES Device Acquire" : driver;
        var port = !member || driver == "Capture" ? Get(source)?.Outputs.Find(p => p.Name == name) : null;
        if (name == "IM Out") return "输出图层";
        if (name == "Time") return "执行耗时（ms）";
        if (port?.Raw is { } spec && spec.TryGetProperty("display_name", out _) && !string.IsNullOrWhiteSpace(port.DisplayName))
            return port.DisplayName;
        if (_outputLabels.TryGetValue(name, out var label)) return label;
        if (name.EndsWith("_scalar", StringComparison.Ordinal) && _outputLabels.TryGetValue(name[..^7], out var scalar))
            return scalar + "（单值）";
        if (name.StartsWith("Channel ", StringComparison.Ordinal) && int.TryParse(name.AsSpan(8), out var channel))
            return $"通道{channel}";
        if ((name.StartsWith("DI ", StringComparison.Ordinal) || name.StartsWith("DO ", StringComparison.Ordinal))
            && int.TryParse(name.AsSpan(3), out var line))
            return (name[1] == 'I' ? "数字输入 " : "数字输出 ") + line;

        // 带点的字段仍是一个键。只在前后两段都有明确含义时组合显示。
        int dot = name.LastIndexOf('.');
        if (dot > 0 && _outputLabels.TryGetValue(name[(dot + 1)..], out var field))
        {
            var prefix = name[..dot];
            if (_outputLabels.TryGetValue(prefix, out var group)) return group + " · " + field;
            if (prefix.StartsWith("Blob[", StringComparison.Ordinal) && prefix.EndsWith(']') &&
                int.TryParse(prefix.AsSpan(5, prefix.Length - 6), out var index))
                return $"斑点 #{index + 1} · {field}" + (name[(dot + 1)..] == "Area" ? " (px²)" : "");
        }
        return port?.DisplayName ?? name;
    }
}

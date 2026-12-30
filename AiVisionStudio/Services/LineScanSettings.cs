using System.IO;

namespace AiVisionStudio.Services;

/// <summary>独立的帧触发和行触发配置。数值为零或编码器输入为空时保留设备设置。</summary>
public sealed record LineScanSettings
{
    public bool Enabled { get; set; }
    public bool FrameEnabled { get; set; }
    public string FrameSelector { get; set; } = "FrameStart";
    public string FrameSource { get; set; } = "Line0";
    public string FrameEdge { get; set; } = "RisingEdge";
    public bool LineEnabled { get; set; }
    public string LineSource { get; set; } = "EncoderModuleOut";
    public string LineEdge { get; set; } = "RisingEdge";
    public int Height { get; set; }
    public double LineRate { get; set; }
    public string EncoderA { get; set; } = "";
    public string EncoderB { get; set; } = "";
    public int Multiplier { get; set; }
    public int Divider { get; set; }

    internal bool Encoder => LineEnabled && LineSource is "EncoderModuleOut" or "Encoder0";
    internal string Mode => FrameEnabled || LineEnabled ? "硬触发" : "连续";

    internal void Validate()
    {
        if (Height < 0 || !double.IsFinite(LineRate) || LineRate < 0 || Divider < 0 || Multiplier < 0)
            throw new ArgumentException("图像高度、行频、倍频和分频不能为负数，0 表示保持当前设置");
        if (FrameEnabled && (FrameSelector is not ("FrameStart" or "FrameBurstStart") ||
            string.IsNullOrWhiteSpace(FrameSource) || string.IsNullOrWhiteSpace(FrameEdge)))
            throw new ArgumentException("请选择帧选择器、输入源和有效边沿");
        if (LineEnabled && (string.IsNullOrWhiteSpace(LineSource) || !Encoder && string.IsNullOrWhiteSpace(LineEdge)))
            throw new ArgumentException("请选择行触发源及有效边沿");
        if (Encoder && !string.IsNullOrEmpty(EncoderA) && EncoderA == EncoderB)
            throw new ArgumentException("编码器 A、B 相不能使用同一输入");
    }
}

internal sealed record ScanValue(double Current, bool Writable, Action<double> Write);
internal static class LineScanConfiguration
{
    internal static void Apply(LineScanSettings scan, Func<string, TriggerNode> read,
        Action<string, string> set, Func<string, ScanValue> number, Stack<Action> undo, bool configureLine)
    {
        scan.Validate();
        void Numeric(double requested, bool optional, params string[] names)
        {
            if (requested == 0) return;
            foreach (var key in names)
            {
                var node = number?.Invoke(key);
                if (node == null) continue;
                void Change(double target)
                {
                    node.Write(target);
                    var actual = number(key)?.Current;
                    if (actual == null || !double.IsFinite(actual.Value) ||
                        Math.Abs(actual.Value - target) > (key == "AcquisitionLineRate" ? Math.Abs(target) * 1e-6 : 0))
                        throw new IOException($"{key} 回读不一致，期望 {target}，实际 {actual}");
                }
                if (node.Current == requested) return;
                if (!node.Writable) throw new IOException($"{key} 只读，当前 {node.Current}，请求 {requested}");
                undo.Push(() => Change(node.Current));
                Change(requested);
                return;
            }
            if (!optional) throw new IOException($"相机不提供 {string.Join(" / ", names)}，请将该参数设为 0 保持原值");
        }
        void Input(string source)
        {
            if (!configureLine || !source.StartsWith("Line", StringComparison.Ordinal)) return;
            if (read("LineSelector") is not { } lines || !lines.Allows(source)) return;
            set("LineSelector", source);
            if (read("LineMode") != null) set("LineMode", "Input");
        }
        void Link(string key, string source, string edge)
        {
            set("TriggerSelector", key);
            set("TriggerMode", "Off");
            if (key == "FrameBurstStart") Numeric(1, false, "AcquisitionBurstFrameCount");
            Input(source);
            set("TriggerSource", source);
            // 编码器输出直接作为行脉冲，无须设置物理输入边沿。
            if (edge != null) set("TriggerActivation", edge);
            set("TriggerMode", "On");
            if (key == "FrameBurstStart" && number("AcquisitionBurstFrameCount")?.Current != 1)
                throw new IOException("线扫帧触发启用后单帧数量回读不为 1");
            foreach (var (name, expected) in new[] { ("TriggerMode", "On"), ("TriggerSource", source), ("TriggerActivation", edge) })
                if (expected != null && read(name)?.Current != expected)
                    throw new IOException($"{key} 的 {name} 回读失败，期望 {expected}");
        }

        Numeric(scan.Height, false, "Height");
        if (!scan.LineEnabled && scan.LineRate > 0)
        {
            Numeric(1, true, "AcquisitionLineRateEnable");
            Numeric(scan.LineRate, false, "AcquisitionLineRate", "AcquisitionLineRateAbs");
        }
        if (scan.Encoder)
        {
            foreach (var (key, source) in new[] { ("EncoderSourceA", scan.EncoderA), ("EncoderSourceB", scan.EncoderB) })
            {
                if (string.IsNullOrEmpty(source)) continue;
                Input(source);
                set(key, source);
            }
            Numeric(scan.Multiplier, false, "EncoderMultiplier");
            Numeric(scan.Divider, false, "EncoderDivider", "EncoderPostDivider");
        }
        if (scan.FrameEnabled) Link(scan.FrameSelector, scan.FrameSource, scan.FrameEdge);
        if (scan.LineEnabled) Link("LineStart", scan.LineSource, scan.Encoder ? null : scan.LineEdge);
    }
}

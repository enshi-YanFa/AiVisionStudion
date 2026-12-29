using System.Collections.Concurrent;
using System.Globalization;
using AiVisionStudio.Algorithm;

namespace AiVisionStudio.Services;

// 只属于本次采集快照。未指定的可选节点不写入相机。
internal sealed record CameraAdjustments(string ExposureAuto = null, string GainAuto = null,
    double? TriggerDelay = null, double? FrameRate = null, double? BlackLevel = null)
{
    private static readonly ConcurrentDictionary<(string, string, string, int), HashSet<string>> Capabilities = new();
    private static (string, string, string, int) Key(DeviceProfile p) => (p.Id, p.Protocol, p.SerialNumber, p.CameraIndex);
    internal static IReadOnlySet<string> Available(DeviceProfile p) => Capabilities.GetValueOrDefault(Key(p));

    // 仅在相机已打开且停止取流时探测。访问权限会随触发模式改变，实际写入仍由 SDK 校验。
    internal static void Probe(DeviceProfile p, Func<string, bool> writable, Func<string, TriggerNode> read)
    {
        if (p.IsLineScan) return;
        var fields = new HashSet<string>();
        foreach (var name in new[] { "ExposureAuto", "GainAuto" })
        {
            try
            {
                if (read(name) is { Writable: true } node && node.Allows("Continuous") && node.Allows("Off"))
                    fields.Add(name);
            }
            catch (System.IO.IOException error) when (error is not DeviceDisconnectedException) { } // 部分相机的可选节点在当前模式不可读。
        }
        if (writable("Gain") || p.Protocol == DeviceProfile.OptProtocol && writable("GainRaw")) fields.Add("Gain");
        if (writable("TriggerDelay")) fields.Add("TriggerDelay");
        if (writable("BlackLevel")) fields.Add("BlackLevel");
        if (writable("AcquisitionFrameRateEnable") || writable("AcquisitionFrameRate")) fields.Add("FrameRate");
        Capabilities[Key(p)] = fields;
    }

    internal static double? Number(string key, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
            !double.IsFinite(value) || Math.Abs(value) > float.MaxValue)
            throw new FormatException("请输入有效数字，或留空保持原设置");
        if (key is "TriggerDelay" or "FrameRate" && value < 0)
            throw new FormatException("数值不能小于 0");
        return value;
    }

    internal static void Read(DeviceProfile p, ParamBag bag)
    {
        string Auto(string key) => bag.Str(key) switch
        {
            "连续" => "Continuous", "关闭" => "Off", "" or "保持" => null,
            _ => throw new ArgumentException($"无效的自动模式 {key}")
        };
        p.TimeoutMs = bag.Int("TimeoutMs", p.TimeoutMs);
        if (p.TimeoutMs is < 100 or > 60000) throw new ArgumentException("采集超时应为 100～60000 ms");
        p.Gain = Number("Gain", bag.Str("Gain")) ?? p.Gain;
        p.Adjustments = new(Auto("ExposureAuto"), Auto("GainAuto"),
            p.TriggerMode == "连续" ? null : Number("TriggerDelay", bag.Str("TriggerDelay")),
            Number("FrameRate", bag.Str("FrameRate")), Number("BlackLevel", bag.Str("BlackLevel")));
    }

    internal CameraAdjustments ChangesSince(CameraAdjustments previous) => previous == null ? this : new(
        ExposureAuto == previous.ExposureAuto ? null : ExposureAuto,
        GainAuto == previous.GainAuto ? null : GainAuto,
        TriggerDelay == previous.TriggerDelay ? null : TriggerDelay,
        FrameRate == previous.FrameRate ? null : FrameRate,
        BlackLevel == previous.BlackLevel ? null : BlackLevel);

    internal void Apply(Action<string, string> setEnum, Action<string, double> setNumber,
        Action<bool> limitRate)
    {
        if (ExposureAuto != null) setEnum("ExposureAuto", ExposureAuto);
        if (GainAuto != null) setEnum("GainAuto", GainAuto);
        if (TriggerDelay is double delay) setNumber("TriggerDelay", delay);
        if (BlackLevel is double level) setNumber("BlackLevel", level);
        if (FrameRate is double fps)
        {
            limitRate(fps > 0);
            if (fps > 0) setNumber("AcquisitionFrameRate", fps);
        }
    }
}

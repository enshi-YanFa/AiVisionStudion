using System.IO;

namespace AiVisionStudio.Services;

// 只读当前选择器。不能通过切换选择器来检查其他触发组。
internal sealed record Ei400Trigger(string Selector, string Mode, string Source, string Edge, long? Burst)
{
    internal bool IsSingleExternal => Mode == "On" &&
        (Selector == "FrameStart" || Selector == "FrameBurstStart" && Burst == 1) &&
        Source is "Line0" or "Line1" or "Line2" or "Line3" && Edge is "RisingEdge" or "FallingEdge";

    internal static Ei400Trigger Read(Func<string, string> read, Func<long?> burst = null)
    {
        string selector = read("TriggerSelector");
        return new(selector, read("TriggerMode"), read("TriggerSource"), read("TriggerActivation"),
            selector == "FrameBurstStart" ? burst?.Invoke() : null);
    }

    internal string Display => $"{Selector ?? "无法读取"}  ·  {Mode ?? "无法读取"}  ·  {Source ?? "无法读取"}  ·  {Edge ?? "无法读取"}" +
        (Selector == "FrameBurstStart" ? $"  ·  每次 {Burst?.ToString() ?? "未知"} 帧" : "");
}

// 由当前只存图工程推导，不能依赖某一份模板或由设备层单独关闭。
internal static class Ei400CameraGuard
{
    internal static bool SingleBurst(DeviceProfile d) => d.KeepCameraParameters && d.Protocol == "海康 MVS" &&
        d.TriggerSelector == "FrameBurstStart" && d.HikBurstCount == 1;

    internal static void Bind(IReadOnlyList<DeviceProfile> devices)
    {
        bool capture = devices.Any(d => d.IsEi400 && d.Ei400?.Archive?.CaptureOnly == true);
        foreach (var d in devices) d.KeepCameraParameters = capture && d.IsAreaCamera;
    }

    internal static void Validate(DeviceProfile d, bool requireSerial)
    {
        if (!d.KeepCameraParameters) return;
        if (requireSerial && (string.IsNullOrWhiteSpace(d.SerialNumber) ||
            d.SerialNumber.Trim().StartsWith("SET-SERIAL-", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"{d.Name} 只存图需绑定实际相机序列号，不使用备用索引。");
        if (d.TriggerMode != "硬触发" || (d.TriggerSelector != "FrameStart" && !SingleBurst(d)) ||
            string.IsNullOrWhiteSpace(d.TriggerSource) || d.TriggerSource == "Software" ||
            string.IsNullOrWhiteSpace(d.TriggerActivation) || d.HikBurstCount != 1)
            throw new ArgumentException($"{d.Name} 只存图需使用外部硬触发 FrameStart，海康也支持单帧 FrameBurstStart。");
        if (d.ExposureUs != 0 || d.Gain != null || d.Strobe.Mode != HikStrobeSettings.Keep)
            throw new ArgumentException($"{d.Name} 只存图沿用相机参数，请保持曝光为 0、增益留空、频闪为保持相机设置。");
    }

    // 不切换 TriggerSelector 或 LineSelector。无法读取或值不匹配时，在开始取流前退出。
    internal static void Verify(DeviceProfile d, Func<string, string> read, Func<long?> burst = null)
    {
        if (!d.KeepCameraParameters) throw new InvalidOperationException("当前相机未启用参数保护。");
        Validate(d, true);
        var live = Ei400Trigger.Read(read, burst);
        var errors = new List<string>();
        void Match(string node, string actual, string expected)
        {
            if (actual != expected)
                errors.Add($"{node} 当前为 {actual ?? "无法读取"}，工程要求 {expected}");
        }
        Match("TriggerSelector", live.Selector, d.TriggerSelector);
        Match("TriggerMode", live.Mode, "On");
        Match("TriggerSource", live.Source, d.TriggerSource);
        Match("TriggerActivation", live.Edge, d.TriggerActivation);
        if (live.Selector == "FrameBurstStart")
        {
            Match("AcquisitionBurstFrameCount", live.Burst?.ToString(), "1");
            if (!live.IsSingleExternal && errors.Count == 0) errors.Add("仅允许外部输入线的单边沿触发");
        }
        if (errors.Count > 0)
            throw new InvalidDataException($"{d.Name} {string.Join("。", errors)}。已停止取流准备，未写相机参数。");
    }
}

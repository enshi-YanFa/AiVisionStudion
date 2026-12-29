namespace AiVisionStudio.Services;

/// <summary>将设备配方转换为有序 GenICam 触发设置，便于检查与回归验证。</summary>
public static class HikTriggerConfiguration
{
    /// <summary>保留旧版配方预览接口。实际设备写入和回读由 CameraTriggerManager 统一执行。</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Build(DeviceProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.TriggerMode is not ("连续" or "软触发" or "硬触发"))
            throw new ArgumentException("海康触发模式必须为连续、软触发或硬触发。");
        if (profile.TriggerMode == "连续")
            return [new("TriggerMode", "Off")];
        if (string.IsNullOrWhiteSpace(profile.TriggerSelector))
            throw new ArgumentException("请选择海康触发选择器（面阵相机通常为 FrameStart）。");

        var settings = new List<KeyValuePair<string, string>>
        {
            new("TriggerSelector", profile.TriggerSelector),
            new("TriggerMode", "Off")
        };

        var source = profile.TriggerMode == "软触发" ? "Software" : profile.TriggerSource;
        if (string.IsNullOrWhiteSpace(source))
            throw new ArgumentException("硬触发输入源不能为空。");
        settings.Add(new("TriggerSource", source));
        if (profile.TriggerMode == "硬触发")
        {
            if (string.IsNullOrWhiteSpace(profile.TriggerActivation))
                throw new ArgumentException("硬触发有效边沿不能为空。");
            settings.Add(new("TriggerActivation", profile.TriggerActivation));
        }
        settings.Add(new("TriggerMode", "On"));
        return settings;
    }
}

using System.IO;

namespace AiVisionStudio.Services;

// 由当前只存图工程推导，不能依赖某一份模板或由设备层单独关闭。
internal static class Ei400CameraGuard
{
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
        if (d.TriggerMode != "硬触发" || d.TriggerSelector != "FrameStart" ||
            string.IsNullOrWhiteSpace(d.TriggerSource) || d.TriggerSource == "Software" ||
            string.IsNullOrWhiteSpace(d.TriggerActivation) || d.HikBurstCount != 1)
            throw new ArgumentException($"{d.Name} 只存图需使用外部硬触发 FrameStart。");
        if (d.ExposureUs != 0 || d.Gain != null || d.Strobe.Mode != HikStrobeSettings.Keep)
            throw new ArgumentException($"{d.Name} 只存图沿用相机参数，请保持曝光为 0、增益留空、频闪为保持相机设置。");
    }

    // 不切换 TriggerSelector 或 LineSelector。无法读取或值不匹配时，在开始取流前退出。
    internal static void Verify(DeviceProfile d, Func<string, string> read)
    {
        if (!d.KeepCameraParameters) throw new InvalidOperationException("当前相机未启用参数保护。");
        Validate(d, true);
        void Match(string node, string expected)
        {
            string actual = read(node);
            if (actual != expected)
                throw new InvalidDataException($"{d.Name} {node} 当前为 {actual ?? "无法读取"}，工程要求 {expected}。已停止取流准备，未写相机参数。");
        }
        Match("TriggerSelector", d.TriggerSelector);
        Match("TriggerMode", "On");
        Match("TriggerSource", d.TriggerSource);
        Match("TriggerActivation", d.TriggerActivation);
    }
}

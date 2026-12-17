namespace AiVisionStudio.Services;

/// <summary>海康枚举结果；序列号用于稳定选机，地址用于界面诊断。</summary>
public sealed record HikCameraInfo(string Serial, string Model, string Address)
{
    public string DisplayName => string.IsNullOrEmpty(Address) ? Model : $"{Model}  ·  {Serial}  ·  {Address}";
}

/// <summary>
/// 调用本机安装的海康 MVS SDK。停止采集作为正常结果返回，SDK 图像缓存不向调用方泄漏。
/// </summary>
public static partial class HikMvsService
{
    /// <summary>枚举 GigE/USB 相机，不打开相机、不发送触发命令。</summary>
    public static IReadOnlyList<HikCameraInfo> Enumerate()
        => EnumerateCore();

    /// <summary>兼容现有采集调用；取消返回 IsCanceled，不产生取消异常。</summary>
    public static Task<DeviceFrame> AcquireAsync(DeviceProfile profile, CancellationToken token)
        => AcquireAsync(profile, token, null);

    /// <summary>
    /// 在工作线程等待一帧。硬触发在没有信号时保持等待；进度用于显示等待状态，不触发 UI 阻塞。
    /// </summary>
    public static Task<DeviceFrame> AcquireAsync(
        DeviceProfile profile,
        CancellationToken token,
        IProgress<string> progress) => AcquireAsync(profile, token, progress, null);

    internal static Task<DeviceFrame> AcquireAsync(DeviceProfile profile, CancellationToken token,
        IProgress<string> progress, CaptureBatch batch)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (token.IsCancellationRequested)
            return Task.FromResult(DeviceFrame.Canceled());

        // 配置快照防止等待期间编辑器或另一个调用方改变同一个设备对象。
        var snapshot = profile.Copy();
        return Task.Run(() =>
        {
            if (token.IsCancellationRequested)
                return DeviceFrame.Canceled();

            if (batch != null) return batch.Capture(snapshot, token, progress);
            using var single = new CaptureBatch();
            return single.Capture(snapshot, token, progress);
        });
    }
}

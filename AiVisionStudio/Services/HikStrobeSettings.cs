namespace AiVisionStudio.Services;

/// <summary>一台相机管理一条频闪输出。旧工程默认不接管任何输出线。</summary>
public sealed record HikStrobeSettings
{
    public const string Keep = "保持相机设置";
    public const string On = "启用频闪";
    public const string Off = "关闭指定线路频闪";
    public const string Exposure = "曝光开始";
    public const string Frame = "帧开始";
    public const string Software = "软触发到达";
    public const string Hardware = "硬触发到达";
    public static IReadOnlyList<string> Modes { get; } = [Keep, On, Off];
    public static IReadOnlyList<string> Lines { get; } = Enumerable.Range(0, 8).Select(i => $"Line{i}").ToArray();
    private static readonly string[] Cs200Outputs = ["Line1", "Line2"];
    internal static IReadOnlyList<string> OutputLines(string model) =>
        model?.Trim().ToUpperInvariant() is "MV-CS200-10GM" or "MV-CS200-10GC" ? Cs200Outputs : Lines;
    public static IReadOnlyList<string> Sources { get; } = [Exposure, Frame, Software, Hardware];

    public string Mode { get; set; } = Keep;
    public string Line { get; set; } = "Line1";
    public string Source { get; set; } = Exposure;
    public bool Inverted { get; set; }
    public int PreDelayUs { get; set; }
    public int DelayUs { get; set; }
    public int DurationUs { get; set; }

    internal void Validate(DeviceProfile camera)
    {
        if (Mode == Keep) return;
        if (Mode is not (On or Off) || !Lines.Contains(Line))
            throw new ArgumentException("请选择频闪模式和输出线路");
        if (camera.TriggerMode == "硬触发" && string.Equals(Line, camera.TriggerSource, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"频闪输出与硬触发输入不能共用 {Line}");
        if (Mode == Off) return;
        if (!Sources.Contains(Source)) throw new ArgumentException("请选择频闪信号源");
        if (Source == Software && camera.TriggerMode != "软触发" || Source == Hardware && camera.TriggerMode != "硬触发")
            throw new ArgumentException("频闪信号源与相机触发模式不匹配");
        if (PreDelayUs < 0 || DelayUs < 0 || DurationUs < 0)
            throw new ArgumentException("频闪提前、延迟及脉宽须为非负整数（μs）");
        if (PreDelayUs > 0 && DelayUs > 0)
            throw new ArgumentException("请在提前输出和延迟输出中选择一项，另一项设为 0");
        if (Source != Exposure && (DurationUs == 0 || PreDelayUs > 0))
            throw new ArgumentException("非曝光信号源请设置固定脉宽，并将提前量设为 0");
        if (Source == Exposure) ValidateOverlap(camera.ExposureUs);
    }

    internal void ValidateOverlap(double exposureUs)
    {
        if (DurationUs > 0 && DurationUs <= PreDelayUs || exposureUs > 0 && OverlapUs(exposureUs) <= 0)
            throw new ArgumentException("频闪脉冲与曝光没有重叠，请检查提前量、延迟和脉宽");
    }

    // 仅计算电信号窗口，不包括光源响应时间。0 脉宽跟随曝光长度，不自动补偿提前量。
    private double OverlapUs(double exposureUs)
    {
        var width = DurationUs == 0 ? exposureUs : DurationUs;
        return Math.Max(0, Math.Min(exposureUs - DelayUs, width - PreDelayUs));
    }

    internal string TimingHint(DeviceProfile camera)
    {
        if (Mode == Keep) return "不写入频闪参数。若需停用已有频闪，请选择关闭指定线路。";
        Validate(camera);
        if (Mode == Off) return $"当前为关闭模式，试拍不会从 {Line} 输出频闪。需要拍照打光时请选择“启用频闪”。";
        if (Source != Exposure) return "此信号源与曝光起点可能不同，请实测脉冲和曝光的重叠时间。";
        if (camera.ExposureUs <= 0) return "曝光沿用相机值，无法预估覆盖时间。提前输出时请检查脉宽是否足够。";
        var overlap = OverlapUs(camera.ExposureUs);
        return $"预计信号覆盖曝光 {overlap:0.###} / {camera.ExposureUs:0.###} μs（未计光源响应）" +
            (DelayUs > 0 ? "。曝光开始后才输出。" :
            overlap < camera.ExposureUs ? $"。覆盖到曝光结束需 ≥ {Math.Ceiling(camera.ExposureUs + PreDelayUs)} μs 脉宽。" : "。");
    }
}

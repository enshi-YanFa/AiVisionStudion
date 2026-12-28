namespace AiVisionStudio.Services;

/// <summary>卡上坐标均相对于检测光纤，时间保留原始计数。未标定值不会在保存时自动转成实机参数。</summary>
public sealed class Ei400Settings
{
    public const string Protocol = "睿控 EI400H";
    public const string Category = "运动控制";
    public const string InitialAddress = "192.168.167.120";
    // 0133 PLT.h / struct_sort_config_parms。OUT 号和逻辑吹气号是两套编号。
    public const int MaxCameras = 6, MaxBlowers = 4;
    public Ei400ArchiveOptions Archive { get; set; } = new();
    public int CardId { get; set; }
    public int Group { get; set; } = 1;
    public bool Sort { get; set; } // 关闭时仅查看计数，既不要求视觉绑定，也不写入。
    public uint FpgaVersion { get; set; }
    public uint FirmwareVersion { get; set; }
    public int CheckLogic { get; set; } = -1;
    public int TickUs { get; set; }
    public uint WidthMin { get; set; }
    public uint WidthMax { get; set; }
    public uint DistanceMin { get; set; }
    public uint TimeMin { get; set; }
    public double BufferDelayMs { get; set; }
    public int ProtectPosition { get; set; }
    public uint PulsesPerTurn { get; set; }
    public uint WrongOkPosition { get; set; }
    public bool PreSort { get; set; }
    public uint PrePosition { get; set; }
    public int PreOutput { get; set; } = -1;
    public uint PreTime { get; set; }
    public int CountMode { get; set; }
    public uint BoxLimit { get; set; }
    public int BlowModeIndex { get; set; } = -1;
    public int OkOutlet { get; set; } = -1;
    public int NgOutlet { get; set; } = -1;
    public List<Ei400Camera> Cameras { get; set; } = [new(), new(), new(), new()];
    public List<Ei400Blower> Blowers { get; set; } = [new(), new()];

    // 上位机监控预算，与卡上脉冲参数分别存储。
    public double MaxRpm { get; set; }
    public int PositionTolerance { get; set; }
    public int PollMs { get; set; } = 5;
    public int FrameWindowMs { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SinglePartTrial { get; set; }
    // 只在主流程根据本次绑定的相机超时生成，不能作为连续生产的配对窗口保存。
    internal int TrialWaitMs { get; set; }
    public int DecisionMs { get; set; }
    public int AckMs { get; set; }
    public int TransitMs { get; set; }
    public int MaxInFlight { get; set; } = 1000;

    internal Ei400Settings Copy()
    {
        var copy = (Ei400Settings)MemberwiseClone();
        copy.Archive = Archive == null ? new() : Archive with { };
        copy.Cameras = Cameras?.Select(c => c == null ? null : c with { }).ToList();
        copy.Blowers = Blowers?.Select(b => b == null ? null : b with { }).ToList();
        return copy;
    }

    internal static DeviceProfile NewDevice(string name = "睿控 EI400H") => new()
    {
        Name = name, Protocol = Protocol, Category = Category, Enabled = false, Host = InitialAddress, Ei400 = new()
    };

    internal static (ushort Section, ushort Host) Address(string host)
    {
        var fields = host?.Split('.');
        if (fields is not ["192", "168", var section, var last] ||
            !ushort.TryParse(section, out var s) || !ushort.TryParse(last, out var h) ||
            s is < 1 or > 254 || h is < 1 or > 254 || host != $"192.168.{s}.{h}")
            throw new ArgumentException("EI400H 地址应为 192.168.X.Y，X、Y 取 1–254。");
        return (s, h);
    }

    internal void ValidateTable()
    {
        if (Cameras == null || Cameras.Count is < 1 or > MaxCameras || Cameras.Any(c => c == null) ||
            Blowers == null || Blowers.Count is < 1 or > MaxBlowers || Blowers.Any(b => b == null))
            throw new ArgumentException($"EI400H 每组支持 1–{MaxCameras} 台相机、1–{MaxBlowers} 个吹气口。");
    }

    internal void Validate(string host, bool run)
    {
        Address(host);
        if (CardId is < 0 or > 11 || Group is not (1 or 2))
            throw new ArgumentException("EI400H 卡号须为 0–11，分选组为 1 或 2。");
        ValidateTable();
        Archive?.Validate();
        if (SinglePartTrial && (Archive?.CaptureOnly != true || Sort))
            throw new ArgumentException("单件试采只适用于原机控制的只存图工程。");
        if (Archive?.CaptureOnly == true && (Sort || Cameras.Any(c => !c.SaveOriginal)))
            throw new ArgumentException("只存图工程不能开启分选或关闭任一路原图。");
        if (PositionTolerance < 0) throw new ArgumentException("位置容差不能为负。");
        if (!double.IsFinite(MaxRpm) || MaxRpm < 0)
            throw new ArgumentException("转速上限应为非负数。");
        if (PollMs is < 1 or > 1000 || MaxInFlight is < 1 or > 1000)
            throw new ArgumentException("轮询周期须为 1–1000 ms，在途件数为 1–1000。");
        if (new[] { FrameWindowMs, DecisionMs, AckMs, TransitMs }.Any(t => t is < 0 or > 3600000))
            throw new ArgumentException("上位机时限须为 0–3600000 ms。");
        if (CheckLogic is < -1 or > 1 || TickUs is not (0 or 250 or 500) || BlowModeIndex is < -1 or > 1 ||
            CountMode is < 0 or > 2 || PreOutput is < -1 or > 31 ||
            !double.IsFinite(BufferDelayMs) || BufferDelayMs < 0 || ProtectPosition < 0)
            throw new ArgumentException("检测沿、计时单位、吹气模式、计数或缓冲设置无效。");
        if (WidthMax != 0 && WidthMax < WidthMin) throw new ArgumentException("最大宽度不能小于最小宽度。");
        if (OkOutlet < -1 || NgOutlet < -1 || OkOutlet > Blowers.Count || NgOutlet > Blowers.Count)
            throw new ArgumentException("OK / NG 去向超出吹气口数量。");
        var outputs = new HashSet<int>();
        var devices = new HashSet<string>(StringComparer.Ordinal);
        void Port(int output, string label)
        {
            if (output is < -1 or > 31 || (output >= 0 && !outputs.Add(output)))
                throw new ArgumentException($"{label} 的 OUT{output} 重复或超出 0–31。");
        }
        foreach (var c in Cameras)
        {
            Port(c.Output, "相机");
            if (!string.IsNullOrWhiteSpace(c.DeviceId) && !devices.Add(c.DeviceId))
                throw new ArgumentException("每个拍照工位须绑定不同相机。");
            if (c.Position < 0 || c.Level is < 0 or > 1 || string.IsNullOrWhiteSpace(c.ResultKey) ||
                c.ResultKey.Length > 128) throw new ArgumentException("相机位置、电平或判定字段无效。");
        }
        foreach (var b in Blowers)
        {
            Port(b.Output, "吹气口");
            if (b.Position < 0 || b.Level is < 0 or > 1 || b.Mode is < -1 or > 1)
                throw new ArgumentException("吹气位置、电平或保持方式无效。");
        }
        if (PreSort) Port(PreOutput, "预分选");
        if (!run || !Sort) return;
        ValidateBoard();
        if (devices.Count != Cameras.Count || Cameras.Any(c => string.IsNullOrWhiteSpace(c.OperationId)))
            throw new ArgumentException("逐站选择相机及本分支的判定步骤。");
        ValidatePolicy();
        ValidateTiming(MaxRpm);
    }

    internal double ValidateTiming(double rpm)
    {
        if (!double.IsFinite(rpm) || rpm <= 0)
            throw new ArgumentException("请填写现场最高工作转速，用于核对回传时限。");
        if (PositionTolerance <= 0 || PositionTolerance >= Cameras.Min(c => c.Position))
            throw new ArgumentException("请填写实测位置容差，须大于 0 且小于首站位置。");
        if (Blowers.Any(b => b.Position >= PulsesPerTurn))
            throw new ArgumentException("当前按正向单圈跟踪，吹气口位置须小于每圈计数。");
        double speed = PulsesPerTurn * rpm / 60000d;
        double budget = (Blowers.Min(b => b.Position) - Cameras.Max(c => c.Position) - 2d * PositionTolerance) / speed;
        if (!double.IsFinite(budget) || BufferDelayMs >= Cameras.Min(c => c.Position) / speed)
            throw new ArgumentException("缓冲延时不应达到第一工位的到达时间。");
        if (DecisionMs >= budget)
            throw new ArgumentException($"回传时限须小于扣除定位容差后的 {budget:F1} ms。");
        return budget;
    }

    internal void ValidatePolicy()
    {
        if (OkOutlet < 0 || NgOutlet < 0 || OkOutlet == NgOutlet)
            throw new ArgumentException("请明确选择不同的 OK / NG 去向。0 表示指定本件不吹气。");
        if (CountMode > 0 && (OkOutlet != 1 || (CountMode == 1 && NgOutlet == 2)))
            throw new ArgumentException("计数模式下 OK 使用第 1 口，双盒轮换还占用第 2 口。");
        if (AckMs >= DecisionMs)
            throw new ArgumentException("回传时限包含收令确认，须大于收令时限。");
        if (FrameWindowMs <= PollMs || DecisionMs <= PollMs || AckMs <= PollMs || TransitMs <= DecisionMs)
            throw new ArgumentException("请核实取图、回传、收令时限，均须大于轮询周期。在途时限须大于回传时限。");
    }

    internal void ValidateBoard(bool simulation = false)
    {
        if (!simulation && (FpgaVersion == 0 || FirmwareVersion == 0))
            throw new ArgumentException("请先核对 FPGA 与固件版本。");
        if (TickUs == 0 || CheckLogic < 0 || BlowModeIndex < 0)
            throw new ArgumentException("请核对检测沿原码、计时单位和保持模式索引。");
        if (WidthMin == 0 || WidthMax < WidthMin || PulsesPerTurn == 0)
            throw new ArgumentException("请填写最小和最大宽度、每圈编码器计数。");
        if (BufferDelayMs < TimeMin * (double)TickUs / 1000)
            throw new ArgumentException("缓冲延时小于最小时间间距。");
        if (Cameras.Any(c => c.Output < 0 || c.Position == 0 || c.Hold == 0) ||
            Blowers.Any(b => b.Output < 0 || b.Position == 0 || b.Hold == 0 || b.Mode < 0))
            throw new ArgumentException("请填写每路 OUT、位置、保持方式及保持值，位置和保持值必须为正。");
        int last = Cameras.Max(c => c.Position);
        if (Blowers.Any(b => b.Position <= last))
            throw new ArgumentException("吹气口须位于最后拍照位置之后。");
        if (CountMode > 0 && (BoxLimit == 0 || (CountMode == 1 && Blowers.Count < 2)))
            throw new ArgumentException("请填写每盒数量，双盒轮换需要两个 OK 口。");
        if (PreSort && (PrePosition == 0 || PreOutput < 0 || PreTime == 0))
            throw new ArgumentException("预分选已启用，请核对位置、端口与保持值。");
    }
}

public sealed record Ei400Camera
{
    public string DeviceId { get; set; } = "";
    public string OperationId { get; set; } = "";
    public string ResultKey { get; set; } = "Result";
    // 仅供本机存图。老工程没有这些字段时，每一路都继承全局图像格式并保存所有状态。
    public bool SaveOriginal { get; set; } = true;
    public bool SaveMarked { get; set; } = true;
    public bool SaveOk { get; set; } = true;
    public bool SaveNg { get; set; } = true;
    public bool SaveUnknown { get; set; } = true;
    public bool SaveFault { get; set; } = true;
    public int Output { get; set; } = -1;
    public int Position { get; set; }
    public uint Hold { get; set; }
    public int Level { get; set; }
}

public sealed record Ei400Blower
{
    public int Output { get; set; } = -1;
    public int Position { get; set; }
    public uint Hold { get; set; }
    public int Level { get; set; }
    public int Mode { get; set; }
}

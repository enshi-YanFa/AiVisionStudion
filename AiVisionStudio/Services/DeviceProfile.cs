using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiVisionStudio.Services;

internal sealed class InspectionOfflineException(string name)
    : InvalidOperationException($"设备未连接：{name}，请检查连接后重新自检");

/// <summary>可序列化的设备配置。运行前复制快照，避免编辑表单影响正在执行的采集。</summary>
public sealed class DeviceProfile : INotifyPropertyChanged
{
    public const string OptProtocol = "奥普特 OPT";
    internal bool IsAreaCamera => Protocol is "海康 MVS" or OptProtocol;
    internal bool CanAcquire => IsAreaCamera || Protocol is "图像文件" or "点云 PCD" or "USB / DirectShow" or "深视3D" or "SDK 适配器";
    public static readonly string[] Categories = ["相机", "I/O", "Modbus", "PLC", "通信" /*, Ei400Settings.Category */];
    public static readonly string[] Protocols = ["海康 MVS", OptProtocol, "深视3D", "USB / DirectShow", "图像文件", "点云 PCD", "TCP 客户端", "TCP 服务器", "UDP", "Modbus TCP", "Modbus TCP 服务器", "Modbus RTU 主站", "Modbus RTU 从站", "虚拟 I/O", DigitalIo.Bdaq, DigitalIo.Pci7230, DigitalIo.Pci7250, DigitalIo.Gpio, "串口", "SDK 适配器", /* Ei400Settings.Protocol, */ .. PlcSdkBridge.ProtocolTypes.Keys];
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    private string _name = "设备1", _category = "相机", _protocol = "图像文件";
    public string Name
    {
        get => _name; set
        {
            _name = value;
            Changed();
        }
    }
    
    public string Category
    {
        get => _category; set
        {
            _category = value;
            Changed();
        }
    }
    public string Protocol
    {
        get => _protocol; set
        {
            _protocol = value;
            Changed();
        }
    }
    private bool _enabled = true;
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            Changed();
        }
    }
    // 仅在本轮运行快照中设置，随 Copy 传给并行分支，不写入工程。
    internal bool InspectionOffline { get; set; }
    internal void CheckInspectionConnection()
    {
        if (InspectionOffline)
            throw new InspectionOfflineException(Name);
    }

    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 5000;
    public bool TriggerCycleByTcp { get; set; }
    public bool TriggerCycleByModbus { get; set; }
    internal bool IsCaptureSignalSource => Enabled && Protocol switch
    {
        "TCP 服务器" => TriggerCycleByTcp,
        "Modbus TCP 服务器" => TriggerCycleByModbus,
        _ => false
    };
    public string CaptureCommand { get; set; } = "1";
    public string PauseCommand { get; set; } = "0";
    public int CameraIndex
    {
        get; set;
    }
    public string SerialNumber { get; set; } = "";
#if false // EI400H 已停用
    [JsonIgnore]
    public bool KeepCameraParameters { get; internal set; }
#endif
    public int OptPacketSize { get; set; }
    public long OptPacketDelay { get; set; } = -1;
    public LineScanSettings LineScan { get; set; } = new();
    internal bool IsLineScan => IsAreaCamera && LineScan?.Enabled == true;
    private string _triggerMode = "连续";
    // 工程始终保存普通采集模式；线扫运行状态由帧、行两个开关推导。
    [JsonPropertyName("TriggerMode")]
    public string SavedTriggerMode { get => _triggerMode; set => TriggerMode = value; }
    [JsonIgnore]
    public string TriggerMode
    {
        get => IsLineScan ? LineScan.Mode : _triggerMode;
        set
        {
            if (_triggerMode == value) return;
            _triggerMode = value;
            Changed();
            Changed(nameof(SsznBatchStartMode));
        }
    }

    /// <summary>旧深视工程的“连续”在每次执行时发一次软件触发。保留该行为和原有工程字段。</summary>
    [JsonIgnore]
    public string SsznBatchStartMode
    {
        get => TriggerMode == "连续" ? "软触发" : TriggerMode;
        set
        {
            if (value is "立即启动" or "软触发" or "硬触发") TriggerMode = value;
        }
    }
    public string TriggerSource { get; set; } = "Line0";
    public HikStrobeSettings Strobe { get; set => field = value ?? new(); } = new();
    public double ExposureUs
    {
        get; set;
    }

    /// <summary>深视 SR7Link 原生库路径；空值时由采集服务查找部署目录及 SDK。</summary>
    public string SsznSdkPath { get; set; } = "";
    /// <summary>SR7Link 控制器逻辑编号，同一进程内取 0..3。</summary>
    public int SsznDeviceId { get; set; }
    /// <summary>传感器头，0 为 A、1 为 B；实际是否支持由控制器确认。</summary>
    public int SsznHead { get; set; }
    /// <summary>固定行距模式的实际物方 Y 间距，单位 mm；须按运动标定。</summary>
    public double SsznYPitchMm { get; set; } = 0.02;
    /// <summary>完整批次等待上限；硬触发可设为 0，持续等待直到用户停止。</summary>
    public int SsznBatchTimeoutMs { get; set; } = 10000;
    /// <summary>一批点云的采样点数上限，限制未受控的内存分配。</summary>
    public int SsznMaxPoints { get; set; } = 40_000_000;
    /// <summary>0 维持单批模式。非零时，一次采集需要收齐指定行数的连续外部批次。</summary>
    public int SsznScanRows { get; set; }
    public double SsznOriginX { get; set; }
    public double SsznOriginY { get; set; }
    /// <summary>使用扫描返回的编码器位置建立 Y 坐标，而非固定行距。</summary>
    public bool SsznUseEncoder { get; set; }
    /// <summary>编码器物方位移当量，单位 mm/脉冲；启用编码器时须为正数。</summary>
    public double SsznEncoderMmPerPulse { get; set; }


    internal static IReadOnlyDictionary<string, string> TriggerSelectorLabels { get; } = new Dictionary<string, string>
    {
        ["FrameStart"] = "单帧触发",
        ["FrameBurstStart"] = "多帧触发",
        ["LineStart"] = "行触发"
    };
    // 仅设备配置窗口的手动连接允许保留未就绪的连接，采集及启动检查必须严格校验。
    internal bool InspectTriggerOnConnect { get; set; }
    [JsonIgnore] internal TriggerProbe TriggerProbe { get; } = new();
    public string TriggerSelector { get; set; } = "FrameStart";

    // FrameStart：整帧触发
    // LineStart：线扫逐行触发

    public string TriggerActivation { get; set; } = "RisingEdge";

    // RisingEdge：上升沿
    // FallingEdge：下降沿

    public string Address { get; set; } = "D0";
    public string File { get; set; } = "";
    public int ImageSlot
    {
        get; set;
    }
    public int TimeoutMs { get; set; } = 3000;
    // 仅在连续运行时按当前流程启动。编辑、手动试拍、单步不创建队列。
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FrameQueueEnabled { get; set; }
    public int FrameQueueCapacity { get; set; } = 8;
    public int FrameQueueWarningDepth { get; set; }
    public int FrameQueueReadTimeoutMs { get; set; }
    public int FrameQueueMaxAgeMs { get; set; }
    internal int QueueWarningDepth => FrameQueueWarningDepth == 0 ? Math.Min(3, FrameQueueCapacity) : FrameQueueWarningDepth;
    public int CaptureBudgetMs { get; set; }
    public bool CaptureBudgetFromRequest { get; set; }
    public int InspectionDeadlineMs { get; set; }
    public int ReplyDeadlineMs { get; set; }
    internal bool SupportsCaptureBudget => Protocol == "海康 MVS";
    internal bool TimesCaptureRequest => SupportsCaptureBudget && CaptureBudgetFromRequest;
    internal bool SorterSoftTrigger => SupportsCaptureBudget && CaptureBudgetMs > 0 && TriggerMode == "软触发" && TriggerSelector == "FrameStart";
    // Only set on a capture request snapshot. Never persist a temporary camera burst in the recipe.
    internal bool ReadHikClock { get; set; }
    internal int HikBurstCount { get; set; } = 1;
    internal long CaptureStarted { get; set; }
    internal TimeSpan CaptureRemaining => TimeSpan.FromMilliseconds(CaptureBudgetMs) - System.Diagnostics.Stopwatch.GetElapsedTime(CaptureStarted);
    public double? Gain { get; set; }
    internal CameraAdjustments Adjustments { get; set; } = new();
    public int UnitId { get; set; } = 1;
    public int Register
    {
        get; set;
    }
    public int RegisterCount { get; set; } = 1;
    public string ComPort { get; set; } = "COM1";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SerialLightProfile Light { get; set; }
    public int BaudRate { get; set; } = 115200;
    public int DataBits { get; set; } = 8;
    public string Parity { get; set; } = "n";
    public int StopBits { get; set; } = 1;
    public string Terminator { get; set; } = "\\n";
    public bool HeartbeatEnabled { get; set; }
    public string HeartbeatText { get; set; } = "HEARTBEAT";
    public int HeartbeatTimeoutMs { get; set; } = 5000;
    public int HeartbeatRegister { get; set; } = 100;
    public string HeartbeatAlarmMessage { get; set; } = "";
    public int HeartbeatUdpListenPort { get; set; } = 5001;
    [JsonIgnore]
    public bool SupportsHeartbeat => UsesTextHeartbeat || UsesRegisterHeartbeat;
    internal bool UsesTextHeartbeat => Protocol is "TCP 客户端" or "TCP 服务器" or "UDP" or "串口";
    internal bool UsesRegisterHeartbeat => Protocol is "Modbus TCP" or "Modbus TCP 服务器" or "Modbus RTU 主站" or "Modbus RTU 从站";
    internal bool PollsHeartbeatRegister => Protocol is "Modbus TCP" or "Modbus RTU 主站";
    internal bool MonitorsHeartbeat => Enabled && SupportsHeartbeat && HeartbeatEnabled;

    internal bool SameHeartbeatSettings(DeviceProfile other) => MonitorsHeartbeat == other.MonitorsHeartbeat &&
        (!MonitorsHeartbeat || (Name == other.Name && HeartbeatTimeoutMs == other.HeartbeatTimeoutMs &&
            HeartbeatAlarmMessage == other.HeartbeatAlarmMessage &&
            (UsesRegisterHeartbeat ? HeartbeatRegister == other.HeartbeatRegister :
             HeartbeatText == other.HeartbeatText && Terminator == other.Terminator && TriggerCycleByTcp == other.TriggerCycleByTcp &&
             (Protocol != "UDP" || NativeDriver == "Udp" || HeartbeatUdpListenPort == other.HeartbeatUdpListenPort))));
#if false // EI400H 已停用
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Ei400Settings Ei400 { get; set; }
    internal bool IsEi400 => Protocol == Ei400Settings.Protocol;
#endif
    public string AssemblyPath { get; set; } = "";
    public string TypeName { get; set; } = "";
    public string OptionsJson { get; set; } = "{}";
    public string NativeDriver { get; set; } = "";
    public int IoInputBase { get; set; }
    public int IoOutputBase { get; set; }
    public int IoInputs { get; set; } = 16;
    public int IoOutputs { get; set; } = 16;
    public bool IoReadCoils { get; set; }
    public int IoPollMs { get; set; } = 20;
    public bool IoLoopback { get; set; }
    public string IoInputNames { get; set; } = "";
    public string IoOutputNames { get; set; } = "";
    public int IoBoardIndex { get; set; }
    public string IoDriverPath { get; set; } = "";
    public string IoGpioType { get; set; } = "";
    public string IoInvertInputs { get; set; } = "";
    public string IoInvertOutputs { get; set; } = "";
    public string IoCameraInputs { get; set; } = "";
    public string IoCameraOutputs { get; set; } = "";
    public string NativeParametersJson { get; set; } = "{}";
    public event PropertyChangedEventHandler PropertyChanged;
    private void Changed([CallerMemberName] string property = null) => PropertyChanged?.Invoke(this, new(property));
    /// <summary>拍摄快照与界面的可编辑参数和变更订阅分离。</summary>
    public DeviceProfile Copy()
    {
        var snapshot = (DeviceProfile)MemberwiseClone();
        snapshot.Strobe = Strobe with { };
        snapshot.Light = Light?.Copy();
#if false // EI400H 已停用
        snapshot.Ei400 = Ei400?.Copy();
#endif
        snapshot.PropertyChanged = null;
        snapshot.LineScan = LineScan == null ? new() : LineScan with { };
        return snapshot;
    }
    /// <summary>执行公共约束和当前协议约束；具体 GenICam 枚举由相机 SDK 校验。</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id))
            throw new ArgumentException("设备标识不能为空");
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 80)
            throw new ArgumentException("设备名须为 1–80 个字符");
        if (!Categories.Contains(Category) || !Protocols.Contains(Protocol))
            throw new ArgumentException("设备分类或协议无效");
        if (ImageSlot < 0 || ImageSlot > 31)
            throw new ArgumentException("图像槽位须为 IM0..IM31");
        ValidateTimeout();
        if (SupportsCaptureBudget && CaptureBudgetMs is < 0 or > 3600000)
            throw new ArgumentException("取图预算须为 0..3600000 毫秒，0 表示使用原采集策略");
        if (IsCaptureSignalSource && (InspectionDeadlineMs != 0 || ReplyDeadlineMs != 0) &&
            (InspectionDeadlineMs <= 0 || ReplyDeadlineMs < InspectionDeadlineMs || ReplyDeadlineMs > 3600000))
            throw new ArgumentException("检测和回传时限须同时为 0，或满足 0 < 检测时限 ≤ 回传时限 ≤ 3600000 ms");

        if (DigitalIo.Supports(this)) DigitalIo.Validate(this);
        ValidateCamera();
        ValidateSszn();
        ValidateTransport();
        if (Protocol == "串口") Light?.Validate();
        ValidateHeartbeat();
        ValidateAdapter();
#if false // EI400H 已停用
        if (IsEi400)
        {
            if (Ei400 == null || Category != Ei400Settings.Category)
                throw new ArgumentException("请在运动控制分类中配置 EI400H。");
            Ei400.Validate(Host, Enabled);
        }
#endif
    }

    private void ValidateHeartbeat()
    {
        if (!MonitorsHeartbeat) return;
        if (HeartbeatTimeoutMs <= 0)
            throw new ArgumentException("心跳超时必须大于 0 毫秒");
        if (HeartbeatAlarmMessage is { } message && (message.Length > 120 || message.IndexOfAny(['\r', '\n']) >= 0))
            throw new ArgumentException("超时报警内容须为单行文本，最长 120 个字符");
        if (UsesRegisterHeartbeat)
        {
            if (HeartbeatRegister is < 0 or > 65535)
                throw new ArgumentException("心跳寄存器零起始地址须为 0–65535");
            if (Protocol == "Modbus TCP 服务器" && TriggerCycleByModbus && HeartbeatRegister == Register)
                throw new ArgumentException("心跳与拍照触发须使用不同的寄存器");
            return;
        }
        if (string.IsNullOrWhiteSpace(HeartbeatText) || HeartbeatText.IndexOfAny(['\r', '\n']) >= 0 ||
            System.Text.Encoding.UTF8.GetByteCount(HeartbeatText) > 256)
            throw new ArgumentException("心跳内容必须是非空的单行文本，最长 256 个 UTF-8 字节");
        var ending = DecodeTerminator(Terminator);
        if (Protocol != "UDP" && (ending.Length == 0 || HeartbeatText.Contains(ending, StringComparison.Ordinal)))
            throw new ArgumentException("启用心跳监测时，请设置与心跳内容分开的报文结束符");
        if (Protocol == "TCP 服务器" && TriggerCycleByTcp &&
            (ending is not ("\n" or "\r\n") || HeartbeatText == CaptureCommand || HeartbeatText == PauseCommand))
            throw new ArgumentException("拍照指令和心跳共用 TCP 服务器时，请以换行分隔，并为心跳设置独立的内容");
        if (Protocol != "UDP") return;
        if (NativeDriver == "Udp" && !System.Net.IPAddress.TryParse(Host, out _))
            throw new ArgumentException("UDP 本机监听地址必须是 IP");
        if (NativeDriver != "Udp" && HeartbeatUdpListenPort is (< 1 or > 65535))
            throw new ArgumentException("UDP 心跳监听端口须为 1–65535");
    }

    internal static string DecodeTerminator(string value) => (value ?? "").Replace("\\r", "\r").Replace("\\n", "\n");

    private void ValidateTimeout()
    {
        if (TimeoutMs < 100 || TimeoutMs > 60000)
            throw new ArgumentException("超时须为 100..60000 毫秒");
    }

    /// <summary>读写相机寄存器只需要有效的通信地址、编号、传感头与超时。</summary>
    internal void ValidateSsznConnection()
    {
        ValidateTimeout();
        ValidateSsznTarget();
    }

    private void ValidateSsznTarget()
    {
        if (!IPAddress.TryParse(Host, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("深视控制器地址须为有效 IPv4 地址");
        if (SsznDeviceId is < 0 or > 3)
            throw new ArgumentException("深视设备编号须为 0..3，同一控制器请使用固定编号");
        if (SsznHead is < 0 or > 1)
            throw new ArgumentException("深视传感器头须为 0（A）或 1（B）");
    }

    /// <summary>验证完整批次和物理坐标配置。</summary>
    private void ValidateSszn()
    {
        if (Protocol != "深视3D")
            return;
        ValidateSsznTarget();
        if (SsznBatchStartMode is not ("立即启动" or "软触发" or "硬触发"))
            throw new ArgumentException("请选择立即启动一批、软件触发一批或外部 I/O 触发一批");
        if (SsznBatchTimeoutMs is < 0 or > 3600000 || SsznBatchTimeoutMs == 0 && SsznBatchStartMode != "硬触发")
            throw new ArgumentException("深视批次等待须为 1..3600000 毫秒，仅外部 I/O 触发一批可设为 0 以持续等待");
        if (SsznMaxPoints is < 1 or > SsznPointCloudConverter.MaximumPoints)
            throw new ArgumentException($"深视单批最大点数须为 1..{SsznPointCloudConverter.MaximumPoints}");
        if (!double.IsFinite(SsznYPitchMm) || SsznYPitchMm <= 0)
            throw new ArgumentException("深视 Y 行距须为正的有限值（mm），请按实际运动标定");
        if (!double.IsFinite(SsznOriginX) || !double.IsFinite(SsznOriginY))
            throw new ArgumentException("深视坐标原点须为有限值（mm）");
        if (!double.IsFinite(SsznEncoderMmPerPulse) || SsznEncoderMmPerPulse < 0 || SsznUseEncoder && SsznEncoderMmPerPulse <= 0)
            throw new ArgumentException("深视编码器当量须为非负有限值；启用编码器时须大于 0（mm/脉冲）");
        if (SsznScanRows != 0)
        {
            if (SsznScanRows is < 100 or > 65535 || SsznBatchStartMode != "硬触发" ||
                !SsznUseEncoder || SsznBatchTimeoutMs == 0)
                throw new ArgumentException("深视多批扫描需要硬触发、编码器坐标、有限等待时间和 100～65535 总行数");
            var pulses = SsznYPitchMm / SsznEncoderMmPerPulse;
            if (pulses < 1 - 1e-8 || pulses > int.MaxValue || Math.Abs(pulses - Math.Round(pulses)) > 1e-8)
                throw new ArgumentException("多批扫描的 Y 行距必须等于每行触发脉冲数乘以编码器当量");
        }
    }

    /// <summary>检查采集输入和面阵触发的必要字段，不假设所有相机支持同一选择器。</summary>
    private void ValidateCamera()
    {
#if false // EI400H 已停用
        Ei400CameraGuard.Validate(this, Enabled);
#endif
        if (FrameQueueEnabled && IsAreaCamera)
        {
            // EI400H 已停用，队列不再接受 Ei400CameraGuard.SingleBurst(this) 例外。
            if (IsLineScan || TriggerMode != "硬触发" || TriggerSelector != "FrameStart" || TriggerSource == "Software")
                throw new ArgumentException($"{Name}：图像队列需要外部硬触发和 FrameStart。");
            if (FrameQueueCapacity is < 1 or > 256 || FrameQueueWarningDepth < 0 || FrameQueueWarningDepth > FrameQueueCapacity)
                throw new ArgumentException($"{Name}：图像队列容量须为 1–256 张，预警张数须在 0 到容量之间。");
            if (FrameQueueReadTimeoutMs is < 0 or > 3600000 || FrameQueueMaxAgeMs is < 0 or > 3600000)
                throw new ArgumentException($"{Name}：队列取图超时和图像时限须为 0–3600000 ms，0 表示不限制。");
            if (SupportsCaptureBudget && CaptureBudgetMs > 0)
                throw new ArgumentException($"{Name}：请将单次取图预算设为 0，改用队列取图超时和图像时限。");
        }
        if (Protocol is "图像文件" or "点云 PCD" && string.IsNullOrWhiteSpace(File))
            throw new ArgumentException("请选择采集文件");
        if ((Protocol == "USB / DirectShow" || IsAreaCamera) && CameraIndex < 0)
            throw new ArgumentException("相机索引不能为负");
        if (!double.IsFinite(ExposureUs) || ExposureUs < 0)
            throw new ArgumentException("曝光时间须为非负有限值，0 表示保持相机当前值");
        if (!IsAreaCamera)
            return;
        if (Protocol == OptProtocol && (OptPacketSize is < -1 or > 65535 || OptPacketDelay < -1))
            throw new ArgumentException("奥普特 GigE 包长须在 -1 到 65535 之间，包间隔不得小于 -1。");
        if (Gain is double gain && !double.IsFinite(gain))
            throw new ArgumentException("相机增益须为有限值");
        if (Protocol == "海康 MVS") Strobe.Validate(this);
        if (IsLineScan) { LineScan.Validate(); return; }
        if (TriggerMode is not ("连续" or "软触发" or "硬触发"))
            throw new ArgumentException("相机触发模式须为连续、软触发或硬触发");
        if (TriggerMode != "连续" && string.IsNullOrWhiteSpace(TriggerSelector))
            throw new ArgumentException("请选择单帧触发、多帧触发或行触发");
        if (TriggerMode == "硬触发" && (string.IsNullOrWhiteSpace(TriggerSource) || string.IsNullOrWhiteSpace(TriggerActivation)))
            throw new ArgumentException("硬触发须指定输入源和有效边沿");
    }

    /// <summary>检查网络、寄存器和串口范围，不在配置验证阶段连接外部设备。</summary>
    private void ValidateTransport()
    {
        if (Protocol == "TCP 服务器" && TriggerCycleByTcp)
        {
            foreach (var command in new[] { CaptureCommand, PauseCommand })
                if (string.IsNullOrWhiteSpace(command) || command.IndexOfAny(['\r', '\n']) >= 0 ||
                    System.Text.Encoding.UTF8.GetByteCount(command) > CaptureSignalGate.MaxCommandBytes)
                    throw new ArgumentException("拍照和暂停指令必须是非空的单行文本，最长 256 个 UTF-8 字节");
            if (CaptureCommand == PauseCommand)
                throw new ArgumentException("拍照和暂停须使用不同的指令");
        }
        if (Protocol is "TCP 客户端" or "TCP 服务器" or "UDP" or "Modbus TCP" or "Modbus TCP 服务器"
            && (string.IsNullOrWhiteSpace(Host) || Port < 1 || Port > 65535))
            throw new ArgumentException("请输入有效地址和端口");
        if (DeviceService.UsesRegisters(Protocol)
            && (UnitId < 0 || UnitId > 255 || Register < 0 || Register > 65535 || RegisterCount < 1 || RegisterCount > 125 || Register + RegisterCount > 65536))
            throw new ArgumentException("单元号、寄存器地址或数量无效");
        if (Protocol is not ("串口" or "Modbus RTU 主站" or "Modbus RTU 从站"))
            return;
        if (!System.Text.RegularExpressions.Regex.IsMatch(ComPort ?? "", @"^COM[1-9][0-9]*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            || BaudRate <= 0 || DataBits < 5 || DataBits > 8 || !new[] { "n", "e", "o", "m", "s" }.Contains(Parity) || StopBits is not (1 or 2))
            throw new ArgumentException("串口参数无效");
    }

    /// <summary>保留尚未接入的原始驱动定义；已指定自有适配器时检查其配置完整性。</summary>
    private void ValidateAdapter()
    {
        if (Protocol != "SDK 适配器" || !string.IsNullOrEmpty(NativeDriver) && string.IsNullOrEmpty(AssemblyPath))
            return;
        if (string.IsNullOrWhiteSpace(AssemblyPath) || string.IsNullOrWhiteSpace(TypeName))
            throw new ArgumentException("请选择 SDK 适配器程序集并填写驱动类名");
        using var document = JsonDocument.Parse(OptionsJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("SDK 参数须为 JSON 对象");
    }
}


using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace AiVisionStudio.Services;

/// <summary>EI400H_1104100133_64bit_dll / PLT.h。仅分选、参数和只读诊断，不接管电机或手动 IO。</summary>
internal sealed unsafe class Ei400Native : IEi400Card
{
    internal const string FileHash = "841E3F8E3CE9A277D9E10DEC3AAAA97A19D0536F80091DA25209589A08E837C8";
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct Configuration
    {
        internal ushort CameraCount;
        internal uint CameraTime;
        internal byte CameraLevel;
        internal ushort BlowCount;
        internal uint BlowTime;
        internal byte BlowLevel, CheckLogic;
        internal uint WidthMax, WidthMin, DistanceMin, TimeMin;
    }
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct Status { internal uint Received, Crossed, Found; }

    internal static readonly string[] Shared =
    [
        "CardOpen", "CardClose", "CardGetVerson", "CardGetCardAxisNum", "AxGetEncoderPosition", "IoReadAllInput", "IoReadAllOutput"
    ];
    internal static readonly string[] Grouped =
    [
        "StartSort", "ClearSort", "SetBlow", "GetCameraTriggerCount", "GetBlowTriggerCount",
        "GetSortDistance", "GetWorkpieceLength", "GetWorkPieceLatchPosition",
        "GetSortStatus", "GetWorkPiecCentralPosition", "GetAbnormalWorkpieceCount", "GetBlowStatus", "GetWrongOKCount", "GetWrongNGCount",
        "get_SortCameraBlowConfig", "SortCameraBlowConfig", "GetCameraOutMap", "SetCameraOutMap",
        "GetBlowOutMap", "SetBlowOutMap", "GetCameraOutTime", "SetCameraOutTime", "GetBlowOutTime", "SetBlowOutTime",
        "GetCameraOutLogic", "SetCameraOutLogic", "GetBlowOutLogic", "SetBlowOutLogic", "GetBlowMode", "SetBlowMode",
        "GetBlowProtectPos", "SetBlowProtectPos", "GetWrongOKPos", "SetWrongOKPos",
        "GetOneCycleMaxCount", "SetOneCycleMaxCount", "GetOKPiecesCountMode", "SetOKPiecesCountMode",
        "GetBufferDelayTime", "SetBufferDelayTime", "get_pre_sort_blow_enable", "set_pre_sort_blow_enable",
        "get_pre_sort_blow_parms", "set_pre_sort_blow_parms"
    ];
    private static int _busy;
    private readonly Dictionary<string, nint> _entry = new(StringComparer.Ordinal);
    private readonly int _owner = Environment.CurrentManagedThreadId;
    private readonly nint _module;
    private readonly ushort _id;
    private readonly Ei400Settings _s;
    private bool _opened, _disposed;
    public Ei400Version Version { get; }

    internal Ei400Native(DeviceProfile profile) : this(profile, null) { }

    // 测试注入的是非托管函数指针，仍通过相同的结构体、索引和错误码路径。
    internal Ei400Native(DeviceProfile profile, Func<string, nint> resolve)
    {
        _s = profile.Ei400.Copy();
        _s.Validate(profile.Host, false);
        _id = checked((ushort)_s.CardId);
        var address = Ei400Settings.Address(profile.Host);
        if (!Environment.Is64BitProcess || sizeof(Configuration) != 36 || sizeof(Status) != 12)
            throw new PlatformNotSupportedException("EI400H 需要 x64 和匹配的 PLT 结构布局。");
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            throw new InvalidOperationException("EI400H 正由另一会话使用。");
        try
        {
            if (resolve == null)
            {
                string path = Path.Combine(AppContext.BaseDirectory, "Drivers", "EI400H", "PLT.dll");
                using var file = File.OpenRead(path);
                if (Convert.ToHexString(SHA256.HashData(file)) != FileHash)
                    throw new InvalidDataException("EI400H 的 PLT.dll 与已核对的 0133 x64 驱动不一致。");
                _module = NativeLibrary.Load(path);
                resolve = name => NativeLibrary.GetExport(_module, name);
            }
            foreach (string name in Shared) _entry.Add(name, resolve("Plt_" + name));
            foreach (string name in Grouped) _entry.Add(name, resolve("Plt_" + name + (_s.Group == 2 ? "_e" : "")));
            if (_entry.Values.Contains(0)) throw new EntryPointNotFoundException("PLT.dll 缺少分选接口。");

            ushort* ids = stackalloc ushort[12];
            ushort* sections = stackalloc ushort[12];
            ushort* hosts = stackalloc ushort[12];
            new Span<ushort>(ids, 12).Clear();
            new Span<ushort>(sections, 12).Clear();
            new Span<ushort>(hosts, 12).Clear();
            ids[0] = _id;
            sections[0] = address.Section;
            hosts[0] = address.Host;
            Check("CardOpen", ((delegate* unmanaged[Stdcall]<ushort, ushort*, ushort*, ushort*, short>)
                Proc("CardOpen"))(1, ids, sections, hosts));
            _opened = true;
            uint fpga, firmware, library;
            Check("CardGetVerson", ((delegate* unmanaged[Stdcall]<ushort, uint*, uint*, uint*, short>)
                Proc("CardGetVerson"))(_id, &fpga, &firmware, &library));
            ushort axes;
            Check("CardGetCardAxisNum", ((delegate* unmanaged[Stdcall]<ushort, ushort*, short>)
                Proc("CardGetCardAxisNum"))(_id, &axes));
            Version = new(fpga, firmware, library, axes);
            if (axes == 0 || (_s.Group == 2 && axes < 3))
                throw new InvalidDataException($"板卡报告 {axes} 轴，无法使用第 {_s.Group} 分选组。");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private nint Proc(string name)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_owner != Environment.CurrentManagedThreadId) throw new InvalidOperationException("禁止跨线程调用 PLT。");
        if (_s.Archive?.CaptureOnly == true && name is not ("CardOpen" or "CardGetVerson" or "CardGetCardAxisNum" or
            "CardClose" or "GetCameraTriggerCount" or "GetAbnormalWorkpieceCount" or "GetSortStatus"))
            throw new InvalidOperationException($"只读采图禁止调用 Plt_{name}。");
        return _entry[name];
    }

    private static void Check(string name, short code)
    {
        if (code == 0) return;
        string detail = code switch
        {
            106 => "吹气命令过晚", 109 => "缓冲区已满", 111 => "输出口映射配置错误",
            112 => "映射数量超过 32", 113 => "尚未过末站或未锁存", _ => "请查当前版本错误表"
        };
        throw new IOException($"Plt_{name} 返回 {code}，{detail}。");
    }

    private uint ReadUInt(string name)
    {
        uint value;
        Check(name, ((delegate* unmanaged[Stdcall]<ushort, uint*, short>)Proc(name))(_id, &value));
        return value;
    }

    private void WriteUInt(string name, uint value) =>
        Check(name, ((delegate* unmanaged[Stdcall]<ushort, uint, short>)Proc(name))(_id, value));

    private ushort ReadMode(string name, ushort index)
    {
        ushort mode;
        Check(name, ((delegate* unmanaged[Stdcall]<ushort, ushort, ushort*, short>)Proc(name))(_id, index, &mode));
        return mode;
    }

    private void WriteMode(string name, ushort index, int value) =>
        Check(name, ((delegate* unmanaged[Stdcall]<ushort, ushort, ushort, short>)Proc(name))(_id, index, checked((ushort)value)));

    private uint ReadHold(string name, ushort index)
    {
        uint value;
        Check(name, ((delegate* unmanaged[Stdcall]<ushort, ushort, uint*, short>)Proc(name))(_id, index, &value));
        return value;
    }

    private void WriteHold(string name, ushort index, uint value) =>
        Check(name, ((delegate* unmanaged[Stdcall]<ushort, ushort, uint, short>)Proc(name))(_id, index, value));

    private uint[] ReadArray(string name, int count)
    {
        uint* values = stackalloc uint[32];
        Check(name, ((delegate* unmanaged[Stdcall]<ushort, ushort, uint*, ushort, short>)
            Proc(name))(_id, 0, values, checked((ushort)count)));
        return new ReadOnlySpan<uint>(values, count).ToArray();
    }

    private uint? _lastFound;

    private double ReadEncoder()
    {
        double encoder;
        Check("AxGetEncoderPosition", ((delegate* unmanaged[Stdcall]<ushort, ushort, double*, short>)
            Proc("AxGetEncoderPosition"))(_id, (ushort)(_s.Group == 1 ? 0 : 2), &encoder));
        return encoder;
    }

    public Ei400Counts ReadCounts()
    {
        // 先读相机，最后读来料，避免把两次采样之间的新触发判成“没有来料”。
        var triggers = ReadArray("GetCameraTriggerCount", _s.Cameras.Count);
        uint abnormal = ReadUInt("GetAbnormalWorkpieceCount");
        Status status;
        Check("GetSortStatus", ((delegate* unmanaged[Stdcall]<ushort, Status*, short>)Proc("GetSortStatus"))(_id, &status));
        int? center = null;
        if (_s.Sort && _lastFound.HasValue && status.Found != _lastFound)
        {
            // 读取最后一件中心点，不消费厂商的位置 FIFO。
            int position;
            Check("GetWorkPiecCentralPosition", ((delegate* unmanaged[Stdcall]<ushort, int*, short>)
                Proc("GetWorkPiecCentralPosition"))(_id, &position));
            center = position;
        }
        _lastFound = status.Found;
        return new(status.Found, status.Crossed, status.Received, abnormal, triggers,
            _s.Sort ? ReadEncoder() : null, center);
    }

    // 仅用于人工单次只读核对。无元件和未锁存由 SDK 返回 110 / 105，不可显示为零脉冲。
    public Ei400Measurement ReadMeasurement()
    {
        int? Sample(string name)
        {
            int value;
            short code = ((delegate* unmanaged[Stdcall]<ushort, int*, short>)Proc(name))(_id, &value);
            if (code is 105 or 110) return null;
            Check(name, code);
            return value;
        }
        return new(Sample("GetWorkpieceLength"), Sample("GetWorkPieceLatchPosition"),
            Sample("GetWorkPiecCentralPosition"), Sample("GetSortDistance"));
    }

    private int _diagnostic;
    private const int DiagnosticCount = 6;

    public Ei400Io ReadIo()
    {
        double encoder = ReadEncoder();
        var sample = new Ei400Io(0, 0, 0, encoder, [], 0, 0, 0, 0, 0);
        for (int i = 0; i < DiagnosticCount; i++) sample = RefreshIo(sample, encoder);
        return sample;
    }

    // 运行中每次只追加一个诊断调用。沿用核心采样的编码器读值，避免一次连续读七项阻塞回传。
    public Ei400Io RefreshIo(Ei400Io previous, double encoder)
    {
        int item = _diagnostic;
        _diagnostic = (item + 1) % DiagnosticCount;
        switch (item)
        {
            case 0:
                uint low, high;
                Check("IoReadAllInput", ((delegate* unmanaged[Stdcall]<ushort, uint*, uint*, short>)
                    Proc("IoReadAllInput"))(_id, &low, &high));
                return previous with { Inputs = low, HighInputs = high, Encoder = encoder };
            case 1:
                return previous with { Outputs = ReadUInt("IoReadAllOutput"), Encoder = encoder };
            case 2:
                uint more, less, commands;
                Check("GetBlowStatus", ((delegate* unmanaged[Stdcall]<ushort, uint*, uint*, uint*, short>)
                    Proc("GetBlowStatus"))(_id, &more, &less, &commands));
                return previous with { More = more, Less = less, Commands = commands, Encoder = encoder };
            case 3:
                return previous with { Blows = ReadArray("GetBlowTriggerCount", _s.Blowers.Count), Encoder = encoder };
            case 4:
                return previous with { WrongOk = ReadUInt("GetWrongOKCount"), Encoder = encoder };
            default:
                return previous with { WrongNg = ReadUInt("GetWrongNGCount"), Encoder = encoder };
        }
    }

    public void StartSort() => Check("StartSort", ((delegate* unmanaged[Stdcall]<ushort, short>)Proc("StartSort"))(_id));
    public void ClearSort() => Check("ClearSort", ((delegate* unmanaged[Stdcall]<ushort, short>)Proc("ClearSort"))(_id));
    public void SelectOutlet(int outlet)
    {
        if ((uint)outlet > _s.Blowers.Count) throw new ArgumentOutOfRangeException(nameof(outlet));
        Check("SetBlow", ((delegate* unmanaged[Stdcall]<ushort, ushort, short>)Proc("SetBlow"))(_id, (ushort)outlet));
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (_owner != Environment.CurrentManagedThreadId) throw new InvalidOperationException("请在开卡线程关闭 PLT。");
        try
        {
            if (_opened) Check("CardClose", ((delegate* unmanaged[Stdcall]<short>)Proc("CardClose"))());
        }
        finally
        {
            _disposed = true;
            if (_module != 0) NativeLibrary.Free(_module);
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    public Ei400Settings ReadParameters()
    {
        int* cameraPos = stackalloc int[32];
        int* blowPos = stackalloc int[32];
        ushort* cameraMap = stackalloc ushort[32];
        ushort* blowMap = stackalloc ushort[32];
        Configuration c;
        Check("get_SortCameraBlowConfig", ((delegate* unmanaged[Stdcall]<ushort, Configuration*, int*, int*, short>)
            Proc("get_SortCameraBlowConfig"))(_id, &c, cameraPos, blowPos));
        ushort cameraCount = c.CameraCount, blowCount = c.BlowCount;
        if (cameraCount is < 1 or > Ei400Settings.MaxCameras || blowCount is < 1 or > Ei400Settings.MaxBlowers)
            throw new InvalidDataException($"板卡读回 {cameraCount} 台相机、{blowCount} 个吹气口，超出本版本范围或尚未配置。");
        Check("GetCameraOutMap", ((delegate* unmanaged[Stdcall]<ushort, ushort*, ushort*, short>)
            Proc("GetCameraOutMap"))(_id, &cameraCount, cameraMap));
        Check("GetBlowOutMap", ((delegate* unmanaged[Stdcall]<ushort, ushort*, ushort*, short>)
            Proc("GetBlowOutMap"))(_id, &blowCount, blowMap));
        if (cameraCount != c.CameraCount || blowCount != c.BlowCount)
            throw new InvalidDataException("板卡输出映射数量与分选配置不符。");

        var s = _s.Copy();
        s.FpgaVersion = Version.Fpga;
        s.FirmwareVersion = Version.Firmware;
        s.CheckLogic = c.CheckLogic;
        s.WidthMax = c.WidthMax;
        s.WidthMin = c.WidthMin;
        s.DistanceMin = c.DistanceMin;
        s.TimeMin = c.TimeMin;
        s.Cameras = [];
        s.Blowers = [];
        for (ushort i = 0; i < cameraCount; i++)
        {
            // 板卡没有相机序列号和算法 ID，按工位保留本地绑定。
            var row = _s.Cameras.ElementAtOrDefault(i) ?? new Ei400Camera();
            s.Cameras.Add(row with
            {
                Position = cameraPos[i], Output = cameraMap[i],
                Hold = ReadHold("GetCameraOutTime", i), Level = ReadMode("GetCameraOutLogic", i)
            });
        }
        for (ushort i = 0; i < blowCount; i++)
        {
            if (blowMap[i] >= 32) throw new InvalidDataException("吹气 OUT 读值超限。");
            s.Blowers.Add(new()
            {
                Position = blowPos[i], Output = blowMap[i],
                Hold = ReadHold("GetBlowOutTime", i), Level = ReadMode("GetBlowOutLogic", i),
                Mode = s.BlowModeIndex < 0 ? -1 : ReadMode("GetBlowMode", s.BlowModeIndex == 0 ? i : blowMap[i])
            });
        }
        int protect;
        double seconds;
        ushort countMode, preEnabled;
        uint maxCount;
        Check("GetBlowProtectPos", ((delegate* unmanaged[Stdcall]<ushort, int*, short>)Proc("GetBlowProtectPos"))(_id, &protect));
        Check("GetBufferDelayTime", ((delegate* unmanaged[Stdcall]<ushort, double*, short>)Proc("GetBufferDelayTime"))(_id, &seconds));
        Check("GetOKPiecesCountMode", ((delegate* unmanaged[Stdcall]<ushort, ushort*, uint*, short>)
            Proc("GetOKPiecesCountMode"))(_id, &countMode, &maxCount));
        Check("get_pre_sort_blow_enable", ((delegate* unmanaged[Stdcall]<ushort, ushort*, short>)
            Proc("get_pre_sort_blow_enable"))(_id, &preEnabled));
        if (preEnabled > 1) throw new InvalidDataException("预分选使能读值无效。");
        s.ProtectPosition = protect;
        s.BufferDelayMs = seconds * 1000;
        s.CountMode = countMode;
        s.BoxLimit = maxCount;
        s.PulsesPerTurn = ReadUInt("GetOneCycleMaxCount");
        s.WrongOkPosition = ReadUInt("GetWrongOKPos");
        s.PreSort = preEnabled == 1;
        if (s.PreSort)
        {
            uint pos, output, time;
            Check("get_pre_sort_blow_parms", ((delegate* unmanaged[Stdcall]<ushort, uint*, uint*, uint*, short>)
                Proc("get_pre_sort_blow_parms"))(_id, &pos, &output, &time));
            s.PrePosition = pos;
            s.PreOutput = checked((int)output);
            s.PreTime = time;
        }
        return s;
    }

    public void WriteParameters()
    {
        var s = _s;
        if (s.Archive?.CaptureOnly == true) throw new InvalidOperationException("只读采图禁止写入板卡。");
        s.ValidateBoard();
        Version.Verify(s);
        int* cameraPos = stackalloc int[32];
        int* blowPos = stackalloc int[32];
        ushort* cameraMap = stackalloc ushort[32];
        ushort* blowMap = stackalloc ushort[32];
        new Span<int>(cameraPos, 32).Clear();
        new Span<int>(blowPos, 32).Clear();
        new Span<ushort>(cameraMap, 32).Clear();
        new Span<ushort>(blowMap, 32).Clear();
        var c = new Configuration
        {
            CameraCount = (ushort)s.Cameras.Count, CameraTime = s.Cameras[0].Hold, CameraLevel = (byte)s.Cameras[0].Level,
            BlowCount = (ushort)s.Blowers.Count, BlowTime = s.Blowers[0].Hold, BlowLevel = (byte)s.Blowers[0].Level,
            CheckLogic = (byte)s.CheckLogic, WidthMax = s.WidthMax, WidthMin = s.WidthMin,
            DistanceMin = s.DistanceMin, TimeMin = s.TimeMin
        };
        for (ushort i = 0; i < c.CameraCount; i++)
        {
            cameraPos[i] = s.Cameras[i].Position;
            cameraMap[i] = checked((ushort)s.Cameras[i].Output);
        }
        for (ushort i = 0; i < c.BlowCount; i++)
        {
            blowPos[i] = s.Blowers[i].Position;
            blowMap[i] = checked((ushort)s.Blowers[i].Output);
        }
        Check("SetCameraOutMap", ((delegate* unmanaged[Stdcall]<ushort, ushort, ushort*, short>)
            Proc("SetCameraOutMap"))(_id, c.CameraCount, cameraMap));
        Check("SetBlowOutMap", ((delegate* unmanaged[Stdcall]<ushort, ushort, ushort*, short>)
            Proc("SetBlowOutMap"))(_id, c.BlowCount, blowMap));
        Check("SortCameraBlowConfig", ((delegate* unmanaged[Stdcall]<ushort, Configuration, int*, int*, short>)
            Proc("SortCameraBlowConfig"))(_id, c, cameraPos, blowPos));
        for (ushort i = 0; i < c.CameraCount; i++)
        {
            WriteHold("SetCameraOutTime", i, s.Cameras[i].Hold);
            WriteMode("SetCameraOutLogic", i, s.Cameras[i].Level);
        }
        for (ushort i = 0; i < c.BlowCount; i++)
        {
            WriteMode("SetBlowMode", s.BlowModeIndex == 0 ? i : blowMap[i], s.Blowers[i].Mode);
            WriteHold("SetBlowOutTime", i, s.Blowers[i].Hold);
            WriteMode("SetBlowOutLogic", i, s.Blowers[i].Level);
        }
        Check("SetBlowProtectPos", ((delegate* unmanaged[Stdcall]<ushort, int, short>)
            Proc("SetBlowProtectPos"))(_id, s.ProtectPosition));
        Check("SetBufferDelayTime", ((delegate* unmanaged[Stdcall]<ushort, double, short>)
            Proc("SetBufferDelayTime"))(_id, s.BufferDelayMs / 1000));
        WriteUInt("SetOneCycleMaxCount", s.PulsesPerTurn);
        WriteUInt("SetWrongOKPos", s.WrongOkPosition);
        WriteHold("SetOKPiecesCountMode", (ushort)s.CountMode, s.BoxLimit);
        if (s.PreSort)
            Check("set_pre_sort_blow_parms", ((delegate* unmanaged[Stdcall]<ushort, uint, uint, uint, short>)
                Proc("set_pre_sort_blow_parms"))(_id, s.PrePosition, (uint)s.PreOutput, s.PreTime));
        Check("set_pre_sort_blow_enable", ((delegate* unmanaged[Stdcall]<ushort, ushort, short>)
            Proc("set_pre_sort_blow_enable"))(_id, (ushort)(s.PreSort ? 1 : 0)));
    }
}

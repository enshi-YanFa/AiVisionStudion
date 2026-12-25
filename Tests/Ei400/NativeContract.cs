using System.IO;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using AiVisionStudio.Services;
using Config = AiVisionStudio.Services.Ei400Native.Configuration;
using Status = AiVisionStudio.Services.Ei400Native.Status;

internal static partial class Program
{
    // 静态读取 PE 导出表。此测试不加载供应商 DLL。
    static void TestDriverFile()
    {
        using var input = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Drivers", "EI400H", "PLT.dll"));
        Check(Convert.ToHexString(SHA256.HashData(input)) == Ei400Native.FileHash, "Driver file mismatch");
        input.Position = 0;
        using var pe = new PEReader(input);
        Check(pe.PEHeaders.CoffHeader.Machine == Machine.Amd64, "Wrong PE architecture");
        var section = pe.GetSectionData(pe.PEHeaders.PEHeader.ExportTableDirectory.RelativeVirtualAddress).GetReader();
        section.Offset = 24;
        int n = section.ReadInt32();
        section.ReadInt32();
        var names = pe.GetSectionData(section.ReadInt32()).GetReader();
        var exports = new HashSet<string>();
        for (int i = 0; i < n; i++)
        {
            var reader = pe.GetSectionData(names.ReadInt32()).GetReader();
            var name = new System.Text.StringBuilder();
            byte b;
            while ((b = reader.ReadByte()) != 0) name.Append((char)b);
            exports.Add(name.ToString());
        }
        var expected = Ei400Native.Shared.Concat(Ei400Native.Grouped)
            .Concat(Ei400Native.Grouped.Select(x => x + "_e")).Select(n => "Plt_" + n).ToArray();
        Check(expected.All(exports.Contains), "Missing exports: " + string.Join(',', expected.Except(exports)));
        Check(Marshal.SizeOf<Config>() == 36 && Marshal.SizeOf<Status>() == 12 &&
            Marshal.OffsetOf<Config>(nameof(Config.BlowCount)) == 10 &&
            Marshal.OffsetOf<Config>(nameof(Config.CheckLogic)) == 17 &&
            Marshal.OffsetOf<Config>(nameof(Config.WidthMax)) == 20, "ABI offsets");
        Console.WriteLine($"SDK 0133 x64 PE, SHA-256, {expected.Length} of {n} exports, struct layout passed.");
        foreach (int group in new[] { 1, 2 }) new NativeStub().Test(group);
    }

    // Windows x64 反向 P/Invoke，模拟 SDK 的指针、数组、按值结构体和返回码。
    private sealed unsafe class NativeStub
    {
        private delegate short Open(ushort n, ushort* ids, ushort* sections, ushort* hosts);
        private delegate short Close();
        private delegate short One(ushort card);
        private delegate short Two(ushort card, ushort value);
        private delegate short SetUInt(ushort card, uint value);
        private delegate short GetUInt(ushort card, uint* value);
        private delegate short GetPair(ushort card, uint* a, uint* b);
        private delegate short GetThree(ushort card, uint* a, uint* b, uint* c);
        private delegate short SetThree(ushort card, uint a, uint b, uint c);
        private delegate short SetDouble(ushort card, double v);
        private delegate short GetDouble(ushort card, double* v);
        private delegate short Encoder(ushort card, ushort axis, double* v);
        private delegate short SetMap(ushort card, ushort count, ushort* map);
        private delegate short GetMap(ushort card, ushort* count, ushort* map);
        private delegate short SetConfig(ushort card, Config c, int* a, int* b);
        private delegate short GetConfig(ushort card, Config* c, int* a, int* b);
        private delegate short SetWord(ushort card, ushort i, ushort v);
        private delegate short GetWord(ushort card, ushort i, ushort* v);
        private delegate short SetTime(ushort card, ushort i, uint v);
        private delegate short GetTime(ushort card, ushort i, uint* v);
        private delegate short GetArray(ushort card, ushort i, uint* a, ushort count);
        private delegate short GetStatus(ushort card, Status* v);
        private delegate short GetShort(ushort card, ushort* v);
        private delegate short GetCount(ushort card, ushort* mode, uint* max);

        private readonly List<Delegate> _roots = [];
        private readonly Dictionary<string, ushort[]> _maps = new();
        private readonly Dictionary<string, uint> _data = new();
        private Config _config;
        private int[] _cameraPos, _blowPos;
        private int _opened, _closed, _group, _started, _stopped, _outlet = -1;
        private double _delay;
        private ushort _axis = 99;
        private short _versionError;
        private uint _found = 12;
        private nint Resolve(string name)
        {
            Check(name.StartsWith("Plt_"), name);
            string fn = name[4..];
            if (!Ei400Native.Shared.Contains(fn))
            {
                Check(fn.EndsWith("_e") == (_group == 2), "group " + name);
                if (_group == 2) fn = fn[..^2];
            }
            string key = fn[3..];
            Delegate stub = fn switch
            {
                "CardOpen" => new Open((n, ids, sections, hosts) =>
                {
                    _opened++;
                    return (short)(n==1 && ids[0]==7 && sections[0]==160 && hosts[0]==51 ? 0 : 205);
                }),
                "CardGetCardAxisNum" => new GetShort((card,p) => { *p=4; return 0; }),
                "GetWorkpieceLength" => new GetUInt((card,p) => 110),
                "GetSortDistance" or "GetWorkPieceLatchPosition" => new GetUInt((card,p) => { *p=220; return 0; }),
                "CardClose" => new Close(() => { _closed++; return 0; }),
                "CardGetVerson" => new GetThree((card,a,b,c) => { *a=44; *b=55; *c=133; return card==7 ? _versionError : (short)205; }),
                "StartSort" => new One(card => { _started++; return 0; }),
                "ClearSort" => new One(card => { _stopped++; return 0; }),
                "SetBlow" => new Two((card,v) => { _outlet=v; return (short)(v==2 ? 113 : 0); }),
                "GetSortStatus" => new GetStatus((card, status) => { *status = new() { Found=_found, Crossed=8, Received=7 }; return 0; }),
                "GetCameraTriggerCount" or "GetBlowTriggerCount" => new GetArray((card, start, p, count) =>
                {
                    if (start != 0 || count > 6) return 95;
                    for (uint i=0; i<count; i++) p[i]=1000+i;
                    return 0;
                }),
                "IoReadAllInput" => new GetPair((card,a,b) => { *a=0x80000000; *b=12; return 0; }),
                "AxGetEncoderPosition" => new Encoder((card,axis,value) => { _axis=axis; *value=345.25; return 0; }),
                "GetBlowStatus" => new GetThree((card,a,b,c) => { *a=2; *b=3; *c=7; return 0; }),
                "GetWorkPiecCentralPosition" or "GetAbnormalWorkpieceCount" or "GetWrongOKCount" or "GetWrongNGCount" or "IoReadAllOutput" =>
                    new GetUInt((card,p) => { *p=10; return 0; }),
                "SetCameraOutMap" or "SetBlowOutMap" => new SetMap((card,n,p) =>
                { _maps[key] = new Span<ushort>(p,n).ToArray(); return 0; }),
                "GetCameraOutMap" or "GetBlowOutMap" => new GetMap((card,n,p) =>
                { *n = (ushort)_maps[key].Length; _maps[key].CopyTo(new Span<ushort>(p,*n)); return 0; }),
                "SortCameraBlowConfig" => new SetConfig((card,c,a,b) =>
                {
                    _config=c;
                    _cameraPos=new Span<int>(a,c.CameraCount).ToArray();
                    _blowPos=new Span<int>(b,c.BlowCount).ToArray();
                    return 0;
                }),
                "get_SortCameraBlowConfig" => new GetConfig((card,c,a,b) =>
                {
                    *c=_config;
                    _cameraPos.CopyTo(new Span<int>(a,c->CameraCount));
                    _blowPos.CopyTo(new Span<int>(b,c->BlowCount));
                    return 0;
                }),
                "SetCameraOutLogic" or "SetBlowOutLogic" or "SetBlowMode" =>
                    new SetWord((card,i,v) => { _data[key+i]=v; return 0; }),
                "GetCameraOutLogic" or "GetBlowOutLogic" or "GetBlowMode" =>
                    new GetWord((card,i,p) => { *p=(ushort)_data[key+i]; return 0; }),
                "SetCameraOutTime" or "SetBlowOutTime" => new SetTime((card,i,v) => { _data[key+i]=v; return 0; }),
                "GetCameraOutTime" or "GetBlowOutTime" => new GetTime((card,i,p) => { *p=_data[key+i]; return 0; }),
                "SetBlowProtectPos" or "SetOneCycleMaxCount" or "SetWrongOKPos" =>
                    new SetUInt((card,v) => { _data[key]=v; return 0; }),
                "GetBlowProtectPos" or "GetOneCycleMaxCount" or "GetWrongOKPos" =>
                    new GetUInt((card,p) => { *p=_data[key]; return 0; }),
                "SetBufferDelayTime" => new SetDouble((card,v) => { _delay=v; return 0; }),
                "GetBufferDelayTime" => new GetDouble((card,p) => { *p=_delay; return 0; }),
                "SetOKPiecesCountMode" => new SetTime((card,i,v) => { _data["count"]=i; _data["limit"]=v; return 0; }),
                "GetOKPiecesCountMode" => new GetCount((card,i,v) =>
                    { *i=(ushort)_data["count"]; *v=_data["limit"]; return 0; }),
                "set_pre_sort_blow_enable" => new Two((card,v) => { _data["pre"]=v; return 0; }),
                "get_pre_sort_blow_enable" => new GetShort((card,p) => { *p=(ushort)_data["pre"]; return 0; }),
                "set_pre_sort_blow_parms" => new SetThree((card,a,b,c) =>
                    { _data["a"]=a; _data["b"]=b; _data["c"]=c; return 0; }),
                "get_pre_sort_blow_parms" => new GetThree((card,a,b,c) =>
                    { *a=_data["a"]; *b=_data["b"]; *c=_data["c"]; return 0; }),
                _ => throw new InvalidOperationException(name)
            };
            _roots.Add(stub);
            return Marshal.GetFunctionPointerForDelegate(stub);
        }

        internal void Test(int group)
        {
            _group=group;
            var p = Ei400Settings.NewDevice();
            p.Host = "192.168.160.51";
            var s = p.Ei400 = Ei400Simulation.Example();
            s.Sort=true;
            s.Group=group; s.CardId=7; s.FpgaVersion=44; s.FirmwareVersion=55;
            s.CountMode=2; s.BoxLimit=100;
            s.WrongOkPosition=12345; s.ProtectPosition=2345;
            s.Cameras[2].Level=1; s.Cameras[2].Hold=65000;
            s.Blowers[1].Level=1; s.Blowers[1].Hold=70000; s.Blowers[1].Mode=1;
            s.BlowModeIndex=group-1;
            s.PreSort=true; s.PreOutput=17; s.PrePosition=900; s.PreTime=8;
            using (var card = new Ei400Native(p, Resolve))
            {
                Reject(() => new Ei400Native(p, Resolve), "另一会话");
                card.WriteParameters();
                Ei400Card.Verify(card, s);
                Check(Math.Abs(_delay - 0.01) < 1e-10 && _data["BlowMode"+(group==1?1:7)]==1 &&
                    _config.CameraTime==4 && _config.BlowTime==10 && _data["BlowOutTime1"]==70000, "Parameter ABI");
                card.StartSort();
                Check(card.ReadCounts() is { Found:12, Received:7, Crossed:8, Abnormal:10, Triggers:[1000,1001,1002,1003] } &&
                    card.ReadIo() is { Inputs:0x80000000, Outputs:10, Encoder:345.25, More:2, Less:3, Blows:[1000,1001] } &&
                    _axis==(group==1?0:2), "Telemetry ABI");
                Check(card.Version.Axes==4 && card.ReadMeasurement() is { Length:null, Distance:220, Latch:220, Center:10 },
                    "Axis count / measurement ABI");
                var part = card.RefreshIo(new(0, 0, 0, 0, [], 0, 0, 0, 0, 0), 77);
                Check(part is { Inputs:0x80000000, Outputs:0, Encoder:77, More:0 }, "Diagnostic phases mixed");
                part = card.RefreshIo(part, 78);
                Check(part is { Outputs:10, Encoder:78, More:0 }, "Skipped diagnostic phase");
                _found++;
                Check(card.ReadCounts() is { Center:10, Encoder:345.25 }, "Center / encoder sample ABI");
                card.SelectOutlet(0);
                Check(_outlet==0, "Explicit zero");
                Reject(() => card.SelectOutlet(2), "113");
                card.ClearSort();
            }
            s.Sort = false;
            s.Archive = new() { CaptureOnly = true, Enabled = true, Original = true, Marked = false };
            using (var reader = new Ei400Native(p, Resolve))
            {
                Check(reader.ReadCounts().Triggers.Length == 4, "passive telemetry ABI");
                Reject(() => reader.ReadIo(), "只读采图");
                Reject(reader.WriteParameters, "只读采图");
                Reject(reader.StartSort, "只读采图");
                Reject(reader.ClearSort, "只读采图");
                Reject(() => reader.SelectOutlet(0), "只读采图");
                Reject(() => reader.SelectOutlet(1), "只读采图");
                Reject(() => reader.ReadMeasurement(), "只读采图");
            }
            Console.WriteLine($"Group {group}: native observer getter allowlist passed; sim start, clear, setter and both outlets blocked.");
            _versionError = 201;
            Reject(() => new Ei400Native(p, Resolve), "201");
            Check(_opened==3 && _closed==3 && _started==1 && _stopped==1, "Close / initialization recovery");
            GC.KeepAlive(_roots);
            Console.WriteLine($"Group {group}: simulated Win64 ABI, readback, zero command, 113, 201 and exclusivity passed.");
        }
    }
}

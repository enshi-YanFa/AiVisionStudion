using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace AiVisionStudio.Services;

/// <summary>Implemented by a local OEM adapter. Channels are absolute, zero-based physical bit numbers.</summary>
public interface IGpioBoard : IDisposable
{
    void Open(int deviceNumber);
    bool ReadInput(int channel);
    bool ReadOutput(int channel);
    void WriteOutput(int channel, bool value);
}

internal interface ILocalBoard : IDisposable
{
    bool[] Read(bool output, int start, int count);
    void Write(int channel, bool high);
}

internal sealed class LocalIoDriver(DeviceRuntime runtime, DeviceProfile p) : IDigitalIo
{
    private int Offset(bool output) => p.Protocol is DigitalIo.Pci7230 or DigitalIo.Pci7250 ? 0 :
        output ? p.IoOutputBase : p.IoInputBase;

    public Task<bool[]> ReadAsync(bool outputs, CancellationToken token) =>
        runtime.WithBoard(p, board => board.Read(outputs, Offset(outputs), DigitalIo.Count(p, outputs)), token);

    public Task WriteAsync(IReadOnlyDictionary<int,bool> values, CancellationToken token) =>
        runtime.WithBoard(p, board =>
        {
            foreach (var (i, value) in values)
            {
                token.ThrowIfCancellationRequested();
                board.Write(Offset(true) + i, value);
            }
            var state = board.Read(true, Offset(true), DigitalIo.Count(p, true));
            foreach (var (i, value) in values)
                if (state[i] != value) throw new IOException($"板卡 DO{i} 输出回读不一致，请检查接线和驱动");
            return true;
        }, token);

    // Project files can choose an installed adapter but cannot load code from the project directory.
    internal static string Library(DeviceProfile p)
    {
        string file = p.IoDriverPath.Trim();
        if (file.Length == 0)
            file = p.Protocol switch
            {
                DigitalIo.Bdaq => "Automation.BDaq4.dll",
                DigitalIo.Gpio => "GpioAdapter.dll",
                _ => "DASK64.dll"
            };
        if (file != Path.GetFileName(file) || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("请仅填写本机驱动 DLL 文件名");
        string path = Path.Combine(AppContext.BaseDirectory, "Drivers", "IO", file);
        if (!File.Exists(path) && p.Protocol is DigitalIo.Pci7230 or DigitalIo.Pci7250)
            path = Path.Combine(Environment.SystemDirectory, file);
        if (!File.Exists(path)) throw new FileNotFoundException($"未找到 {file}，请安装 x64 厂商驱动，并检查程序目录 Drivers/IO", path);
        return path;
    }

    internal static ILocalBoard Open(DeviceProfile p)
    {
        string path = Library(p);
        return p.Protocol switch
        {
            DigitalIo.Gpio => new GpioAdapter(Assembly.LoadFrom(path), p),
            DigitalIo.Bdaq => new AdvantechBoard(Assembly.LoadFrom(path), p.IoBoardIndex),
            DigitalIo.Pci7230 or DigitalIo.Pci7250 => new DaskBoard(path, p),
            _ => throw new NotSupportedException(p.Protocol)
        };
    }

    private sealed class GpioAdapter : ILocalBoard
    {
        private readonly IGpioBoard driver;
        public GpioAdapter(Assembly assembly, DeviceProfile p)
        {
            var type = assembly.GetType(p.IoGpioType, true);
            if (!typeof(IGpioBoard).IsAssignableFrom(type)) throw new ArgumentException("驱动必须实现 IGpioBoard");
            driver = (IGpioBoard)Activator.CreateInstance(type);
            try { driver.Open(p.IoBoardIndex); }
            catch { driver.Dispose(); throw; }
        }
        public bool[] Read(bool output, int start, int count) => Enumerable.Range(start, count)
            .Select(i => output ? driver.ReadOutput(i) : driver.ReadInput(i)).ToArray();
        public void Write(int channel, bool high) => driver.WriteOutput(channel, high);
        public void Dispose() => driver.Dispose();
    }

    internal sealed class AdvantechBoard(Assembly assembly, int number) : ILocalBoard
    {
        private object di, doCtrl;
        private object Controller(bool output)
        {
            ref object ctrl = ref (output ? ref doCtrl : ref di);
            if (ctrl != null) return ctrl;
            var type = assembly.GetType(output ? "Automation.BDaq.InstantDoCtrl" : "Automation.BDaq.InstantDiCtrl", true);
            var info = Activator.CreateInstance(assembly.GetType("Automation.BDaq.DeviceInformation", true), number);
            object instance = Activator.CreateInstance(type);
            try
            {
                (type.GetProperty("SelectedDevice") ?? throw new MissingMemberException("SelectedDevice")).SetValue(instance, info);
                return ctrl = instance;
            }
            catch { (instance as IDisposable)?.Dispose(); throw; }
        }
        private static void Call(object ctrl, string name, Type[] types, params object[] args)
        {
            var method = ctrl.GetType().GetMethod(name, types) ?? throw new MissingMethodException("DAQNavi 缺少接口 " + name);
            var code = method.Invoke(ctrl, args);
            if (code == null || Convert.ToInt32(code) != 0) throw new IOException($"DAQNavi {name} 失败：{code}");
        }
        public bool[] Read(bool output, int start, int count)
        {
            int first = start / 8;
            var data = new byte[(start % 8 + count + 7) / 8];
            Call(Controller(output), "Read", [typeof(int), typeof(int), typeof(byte[])], first, data.Length, data);
            return Enumerable.Range(start, count).Select(i => (data[i / 8 - first] & (1 << (i % 8))) != 0).ToArray();
        }
        public void Write(int channel, bool high) => Call(Controller(true), "WriteBit",
            [typeof(int), typeof(int), typeof(byte)], channel / 8, channel % 8, (byte)(high ? 1 : 0));
        public void Dispose()
        {
            try { (di as IDisposable)?.Dispose(); }
            finally { (doCtrl as IDisposable)?.Dispose(); }
        }
    }

    private sealed class DaskBoard : ILocalBoard
    {
        private delegate short Register(ushort type, ushort index);
        private delegate short Release(ushort card);
        private delegate short ReadPort(ushort card, ushort port, out uint value);
        private delegate short WriteLine(ushort card, ushort port, ushort line, ushort state);
        private readonly nint library;
        private readonly ushort card;
        private readonly ReadPort di, dout;
        private readonly WriteLine write;
        private readonly Release release;
        public DaskBoard(string path, DeviceProfile p)
        {
            library = NativeLibrary.Load(path);
            T Load<T>(string symbol) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, symbol));
            try
            {
                di = Load<ReadPort>("DI_ReadPort");
                dout = Load<ReadPort>("DO_ReadPort");
                write = Load<WriteLine>("DO_WriteLine");
                release = Load<Release>("Release_Card");
                short handle = Load<Register>("Register_Card")((ushort)(p.Protocol == DigitalIo.Pci7230 ? 6 : 11), (ushort)p.IoBoardIndex);
                Check(handle, "Register_Card");
                card = (ushort)handle;
            }
            catch { NativeLibrary.Free(library); throw; }
        }
        private static void Check(short result, string operation)
        {
            if (result < 0) throw new IOException($"凌华 {operation} 错误码 {result}");
        }
        public bool[] Read(bool output, int start, int count)
        {
            Check((output ? dout : di)(card, 0, out uint bits), output ? "DO_ReadPort" : "DI_ReadPort");
            return Enumerable.Range(start, count).Select(i => (bits & (1u << i)) != 0).ToArray();
        }
        public void Write(int channel, bool high) => Check(write(card, 0, (ushort)channel, (ushort)(high ? 1 : 0)), "DO_WriteLine");
        public void Dispose()
        {
            try { Check(release(card), "Release_Card"); }
            finally { NativeLibrary.Free(library); }
        }
    }
}

public sealed partial class DeviceRuntime
{
    private sealed record BoardSession(DeviceProfile Profile, ILocalBoard Board)
    {
        public bool Matches(DeviceProfile p) => p.Enabled && Profile.Protocol == p.Protocol &&
            Profile.IoBoardIndex == p.IoBoardIndex && Profile.IoDriverPath == p.IoDriverPath && Profile.IoGpioType == p.IoGpioType;
    }
    private readonly Dictionary<string, BoardSession> boards = new();

    internal Task<T> WithBoard<T>(DeviceProfile p, Func<ILocalBoard,T> action, CancellationToken token) => Task.Run(() =>
    {
        lock (boards)
        {
            token.ThrowIfCancellationRequested();
            if (!boards.TryGetValue(p.Id, out var session) || !session.Matches(p))
            {
                CloseBoard(p.Id);
                if (boards.Values.Any(b => b.Profile.Protocol == p.Protocol && b.Profile.IoBoardIndex == p.IoBoardIndex))
                    throw new InvalidOperationException("同一板卡已被其他设备占用，请复用同一设备");
                boards[p.Id] = session = new(p.Copy(), LocalIoDriver.Open(p));
            }
            token.ThrowIfCancellationRequested();
            try { return action(session.Board); }
            catch (TargetInvocationException ex) { throw new IOException(ex.InnerException?.Message ?? ex.Message, ex); }
        }
    }, token);

    private void CloseBoard(string id)
    {
        lock (boards) if (boards.Remove(id, out var session)) session.Board.Dispose();
    }
    private void ReconcileBoards(IReadOnlyDictionary<string,DeviceProfile> profiles)
    {
        lock (boards)
            foreach (var (id, session) in boards.ToArray())
                if (profiles == null || !profiles.TryGetValue(id, out var p) || !session.Matches(p)) CloseBoard(id);
    }
}

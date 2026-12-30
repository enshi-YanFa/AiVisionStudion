using System.Collections.Concurrent;
using System.IO;


namespace AiVisionStudio.Services;

internal interface IDigitalIo
{
    Task<bool[]> ReadAsync(bool outputs, CancellationToken token);
    Task WriteAsync(IReadOnlyDictionary<int, bool> values, CancellationToken token);
}

public sealed partial class DeviceRuntime
{
    internal readonly ConcurrentDictionary<string, SemaphoreSlim> IoWriters = new();
    internal readonly ConcurrentDictionary<(string Id, bool Outputs), (bool[] Bits, long Time)> IoStates = new();
}

/// <summary>One 0-based bank per device. Transport drivers never replace missing hardware with simulated data.</summary>
internal sealed class DigitalIo
{
    public const string Bdaq = "研华 DAQNavi", Pci7230 = "凌华 PCI-7230",
        Pci7250 = "凌华 PCI-7250", Gpio = "工控机 GPIO";
    public static bool IsBoard(string protocol) => protocol is Bdaq or Pci7230 or Pci7250 or Gpio;
    public static bool IsModbus(string protocol) => protocol == "Modbus TCP";
    public static bool Supports(DeviceProfile p) => p.Protocol == "虚拟 I/O" || p.IsAreaCamera ||
        IsBoard(p.Protocol) || IsModbus(p.Protocol);
    public static string[] Addresses(string text) => string.IsNullOrWhiteSpace(text) ? [] :
        text.Split([',', '，'], StringSplitOptions.TrimEntries);
    public static int Count(DeviceProfile p, bool outputs) => p.Protocol switch
    {
        "虚拟 I/O" => 16,
        Pci7230 => 16,
        Pci7250 => 8,
        Bdaq or Gpio or "Modbus TCP" => outputs ? p.IoOutputs : p.IoInputs,
        _ when p.IsAreaCamera => Addresses(outputs ? p.IoCameraOutputs : p.IoCameraInputs).Length,
        _ => 0
    };

    private static HashSet<int> Inverted(DeviceProfile p, bool output)
    {
        var result = new HashSet<int>();
        if (!IsBoard(p.Protocol) && !p.IsAreaCamera) return result;
        foreach (var text in Addresses(output ? p.IoInvertOutputs : p.IoInvertInputs))
            if (!int.TryParse(text, out int i) || i < 0 || i >= Count(p, output) || !result.Add(i))
                throw new ArgumentException($"反相通道编号重复或超出范围：{text}");
        return result;
    }

    public static void Validate(DeviceProfile p)
    {
        if (p.IoPollMs is < 1 or > 60000) throw new ArgumentException("I/O 轮询间隔为 1..60000 ms");
        if (IsBoard(p.Protocol) && p.IoBoardIndex is < 0 or > 255)
            throw new ArgumentException("板卡设备号必须为 0..255");
        if (IsModbus(p.Protocol) || p.Protocol is Bdaq or Gpio)
        {
            if (p.IoInputs is < 0 or > 16 || p.IoOutputs is < 0 or > 16 || p.IoInputs + p.IoOutputs == 0 ||
                p.IoInputBase < 0 || p.IoInputBase > 65536 - p.IoInputs ||
                p.IoOutputBase < 0 || p.IoOutputBase > 65536 - p.IoOutputs)
                throw new ArgumentException("I/O 每组 0..16 路，至少启用一组，地址应在 0..65535 内");
        }
        if (p.IsAreaCamera) CameraLines.Validate(p);
        Inverted(p, false);
        Inverted(p, true);
    }

    private readonly HashSet<int> invertInputs, invertOutputs;
    private readonly DeviceProfile profile;
    private readonly DeviceRuntime runtime;
    private readonly IDigitalIo driver;
    public DigitalIo(DeviceRuntime session, DeviceProfile p, string directory)
    {
        if (!p.Enabled || !Supports(p)) throw new NotSupportedException("未启用或未接入的 I/O 设备：" + p.Name);
        p.Validate();
        invertInputs = Inverted(p, false);
        invertOutputs = Inverted(p, true);
        profile = p;
        runtime = session;
        driver = p.Protocol switch
        {
            "虚拟 I/O" => new VirtualDriver(session, p),
            "Modbus TCP" => new ModbusDriver(session, p),
            _ when p.IsAreaCamera => new CameraIoDriver(session, p),
            _ => new LocalIoDriver(session, p)
        };
    }

    public async Task<bool[]> ReadAsync(bool outputs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Count(profile, outputs) == 0) return [];
        var key = (profile.Id, outputs);
        try
        {
            var bits = await driver.ReadAsync(outputs, token).ConfigureAwait(false);
            if (bits.Length != Count(profile, outputs)) throw new IOException("I/O 驱动返回了错误的点数");
            foreach (int index in outputs ? invertOutputs : invertInputs) bits[index] = !bits[index];
            runtime.IoStates[key] = (bits, Environment.TickCount64);
            return bits;
        }
        catch { runtime.IoStates.TryRemove(key, out _); throw; }
    }

    internal string ChannelLabel(bool output, int index)
    {
        if (profile.Protocol == "虚拟 I/O") return "";
        int address = (output ? profile.IoOutputBase : profile.IoInputBase) + index;
        string label = profile.Protocol switch
        {
            Bdaq => $"P{address / 8}.{address % 8}",
            Pci7230 or Pci7250 => $"P0.{index}",
            Gpio => $"GPIO {address}",
            "Modbus TCP" => $"{(output || profile.IoReadCoils ? "线圈" : "离散输入")} {address}",
            _ => Addresses(output ? profile.IoCameraOutputs : profile.IoCameraInputs)[index]
        };
        return (output ? invertOutputs : invertInputs).Contains(index) ? label + " · 反相" : label;
    }

    private Task SendAsync(IReadOnlyDictionary<int,bool> logical, CancellationToken token)
        => driver.WriteAsync(invertOutputs.Count == 0 ? logical :
            logical.ToDictionary(v => v.Key, v => v.Value ^ invertOutputs.Contains(v.Key)), token);

    // Serialize writers through pulse cleanup. Readers remain available during a pulse.
    public async Task WriteAsync(IReadOnlyDictionary<int,bool> values, int pulseMs, CancellationToken token)
    {
        if (pulseMs is < 0 or > 3600000) throw new ArgumentException("脉冲时长为 0..3600000 ms");
        int count = Count(profile, true);
        if (values.Keys.Any(i => i < 0 || i >= count)) throw new ArgumentException($"输出超出设备范围，已配置 {count} 路 DO");
        if (values.Count == 0) return;
        var gate = runtime.IoWriters.GetOrAdd(profile.Id, _ => new(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var before = pulseMs == 0 ? null : await ReadAsync(true, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            try
            {
                runtime.IoStates.TryRemove((profile.Id, true), out _);
                await SendAsync(values, token).ConfigureAwait(false);
                if (before != null) await Task.Delay(pulseMs, token).ConfigureAwait(false);
            }
            finally
            {
                if (before != null)
                {
                    // Even a lost acknowledgement can mean that hardware accepted the command.
                    try
                    {
                        await SendAsync(values.Keys.ToDictionary(i => i, i => before[i]), CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex) { throw new IOException("脉冲恢复失败，请核实实际输出！" + ex.Message, ex); }
                    finally { runtime.IoStates.TryRemove((profile.Id, true), out _); }
                }
            }
        }
        finally { gate.Release(); }
    }

    private sealed class VirtualDriver(DeviceRuntime runtime, DeviceProfile p) : IDigitalIo
    {
        public Task<bool[]> ReadAsync(bool outputs, CancellationToken token) =>
            Task.FromResult(outputs ? runtime.ReadVirtualOutputs(p) : runtime.ReadVirtualInputs(p));
        public Task WriteAsync(IReadOnlyDictionary<int,bool> values, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            runtime.SetVirtualOutputs(p, values);
            return Task.CompletedTask;
        }
    }

    private sealed class ModbusDriver(DeviceRuntime runtime, DeviceProfile p) : IDigitalIo
    {
        public async Task<bool[]> ReadAsync(bool outputs, CancellationToken token)
        {
            int start = outputs ? p.IoOutputBase : p.IoInputBase, n = Count(p, outputs);
            byte function = (byte)(outputs || p.IoReadCoils ? 1 : 2);
            byte[] request = [function, (byte)(start >> 8), (byte)start, 0, (byte)n];
            var reply = await DeviceService.ExchangeModbusPduAsync(p, request, token, runtime).ConfigureAwait(false);
            if (reply.Length != 2 + (n + 7) / 8 || reply[0] != function || reply[1] != reply.Length - 2)
                throw new IOException("Modbus 位读取回执无效");
            return Enumerable.Range(0, n).Select(i => (reply[2 + i / 8] & (1 << (i % 8))) != 0).ToArray();
        }
        public async Task WriteAsync(IReadOnlyDictionary<int,bool> values, CancellationToken token)
        {
            foreach (var (index, high) in values)
            {
                int address = p.IoOutputBase + index;
                byte[] request = [5, (byte)(address >> 8), (byte)address, (byte)(high ? 255 : 0), 0];
                var reply = await DeviceService.ExchangeModbusPduAsync(p, request, token, runtime).ConfigureAwait(false);
                if (!reply.SequenceEqual(request)) throw new IOException($"DO {index} 写入未确认");
            }
        }
    }
}

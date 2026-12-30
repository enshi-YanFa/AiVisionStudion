using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiVisionStudio.Algorithm;
using OpenCvSharp;

namespace AiVisionStudio.Services;

/// <summary>设备能力入口；图像采集实现在 Acquisition 分部，通信请求在本文件处理。</summary>
public static partial class DeviceService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> RtuTransactions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>判断协议是否提供寄存器或虚拟点位读写。</summary>
    public static bool UsesRegisters(string protocol) => protocol.StartsWith("Modbus") || protocol == "虚拟 I/O" || PlcSdkBridge.ProtocolTypes.ContainsKey(protocol);
    /// <summary>建立当前工程持有的 TCP 连接，读写寄存器由流程或操作员发起。</summary>
    public static Task ConnectModbusTcpAsync(DeviceProfile p, DeviceRuntime runtime, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        p.Validate();
        if (p.Protocol != "Modbus TCP" || !p.Enabled)
            throw new InvalidOperationException("请选择启用的 Modbus TCP 客户端");
        return runtime.GetModbusClient(p).ConnectAsync(p.TimeoutMs, token);
    }

    /// <summary>以工程目录为基准解释相对文件路径。</summary>
    public static string ResolveFile(string directory, string path) => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(directory, path));
    /// <summary>执行协议对应的连接验证。深视只验证通信，采集和触发由独立入口执行。</summary>
    public static async Task<string> TestAsync(DeviceProfile p, string directory, CancellationToken token = default, DeviceRuntime runtime = null, Action<string> onWarning = null)
    {
        p.Validate();
        if (!p.Enabled)
            throw new InvalidOperationException("设备已禁用");
        if (DigitalIo.IsBoard(p.Protocol) || p.Category == "I/O" && DigitalIo.IsModbus(p.Protocol))
        {
            var io = new DigitalIo(runtime ?? throw new InvalidOperationException("没有工程设备会话"), p, directory);
            bool outputs = DigitalIo.Count(p, false) == 0;
            var bits = await io.ReadAsync(outputs, token).ConfigureAwait(false);
            return $"{p.Name} 已应答，读取 {bits.Length} 路 {(outputs ? "DO" : "DI")}";
        }
        if (p.MonitorsHeartbeat)
        {
            token.ThrowIfCancellationRequested();
            return (runtime ?? throw new InvalidOperationException("没有工程设备会话")).StartHeartbeat(p);
        }
        if (p.Protocol is "TCP 服务器" or "Modbus TCP 服务器" or "Modbus RTU 从站" or "虚拟 I/O")
            return (runtime ?? throw new InvalidOperationException("没有工程设备会话")).Start(p);
        if (p.Protocol == "深视3D")
            return (await Sszn3DService.TestConnectionAsync(p, directory, token)).Message;
        if (p.Protocol is "图像文件" or "点云 PCD" or "USB / DirectShow" || p.IsAreaCamera)
        {
            using var frame = await AcquireAsync(p, directory, token, runtime);
            if (frame.IsCanceled || token.IsCancellationRequested)
                return "采集已停止";
            if (frame.FailureMessage is { } warning)
            {
                if (onWarning == null)
                    throw new IOException(warning);
                onWarning(warning);
                return warning;
            }
            return frame.Cloud is { } cloud ? $"点云读取成功：{cloud.Count:N0} 点" : $"图像采集成功：{frame.Image.Width} × {frame.Image.Height}";
        }
        if (p.Protocol == "SDK 适配器")
        {
            using var adapter = Adapter(p, directory);
            return await adapter.TestAsync(p, token);
        }
        if (p.Protocol is "Modbus TCP" or "Modbus RTU 主站" || PlcSdkBridge.ProtocolTypes.ContainsKey(p.Protocol))
            return "寄存器读取成功：" + string.Join(", ", await ReadRegistersAsync(p, token, runtime, directory));
        if (p.Protocol == "串口")
        {
            return await Task.Run(() => { using var port = new SerialDevice(p); return "串口已打开：" + p.ComPort; }, token);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(p.TimeoutMs);
        if (p.Protocol == "TCP 客户端")
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(p.Host, p.Port, timeout.Token);
            return "TCP 连接成功（测试后已断开）";
        }
        throw new InvalidOperationException("UDP 无连接握手，请使用收发测试确认远端响应");
    }
    /// <summary>执行一次 TCP、UDP 或串口请求响应，受设备超时约束并限制接收大小。</summary>
    public static async Task<byte[]> ExchangeAsync(DeviceProfile p, byte[] request, CancellationToken token = default, DeviceRuntime runtime = null)
    {
        p.Validate();
        if (!p.Enabled)
            throw new InvalidOperationException("设备已禁用");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(p.TimeoutMs);
        if (p.Protocol == "TCP 服务器")
            return await (runtime ?? throw new InvalidOperationException("没有工程设备会话")).ExchangeAsync(p, request, token);
        if (p.MonitorsHeartbeat && p.UsesTextHeartbeat)
        {
            if (runtime == null) throw new InvalidOperationException("没有工程设备会话");
            if (request.Length > 0) await runtime.SendNativeAsync(p, request, timeout.Token);
            return await runtime.ReceiveNativeAsync(p, 0, timeout.Token);
        }
        if (p.Protocol == "串口")
            return await Task.Run(() => { using var port = new SerialDevice(p); var result = port.Exchange(request, timeout.Token); return result.Length > 0 ? result : throw new TimeoutException("串口没有返回数据"); }, timeout.Token);
        if (p.Protocol == "UDP")
        {
            using var udp = new UdpClient();
            udp.Connect(p.Host, p.Port);
            await udp.SendAsync(request, timeout.Token);
            return (await udp.ReceiveAsync(timeout.Token)).Buffer;
        }
        if (p.Protocol != "TCP 客户端")
            throw new InvalidOperationException("收发测试适用于 TCP、UDP 或串口");
        try { return await ExchangeTcpAsync(p, request, timeout.Token, runtime); }
        catch (Exception error) when (!token.IsCancellationRequested &&
            (error is EndOfStreamException or OperationCanceledException || error.GetBaseException() is SocketException))
        {
            runtime?.ReportDisconnect(p, error.Message);
            throw;
        }
    }

    private static async Task<byte[]> ExchangeTcpAsync(DeviceProfile p, byte[] request, CancellationToken token, DeviceRuntime runtime)
    {
        using var tcp = runtime?.TakeStartupTcp(p) ?? new TcpClient();
        if (!tcp.Connected) await tcp.ConnectAsync(p.Host, p.Port, token);
        var stream = tcp.GetStream();
        await stream.WriteAsync(request, token);
        var buffer = new byte[4096];
        using var result = new MemoryStream();
        var terminator = Encoding.UTF8.GetBytes(p.Terminator.Replace("\\r", "\r").Replace("\\n", "\n"));
        while (result.Length < 1048576)
        {
            var count = await stream.ReadAsync(buffer, token);
            if (count == 0)
                break;
            result.Write(buffer, 0, count);
            if (terminator.Length == 0 || result.GetBuffer().AsSpan(0, (int)result.Length).IndexOf(terminator) >= 0)
                break;
        }
        if (result.Length >= 1048576)
            throw new IOException("接收数据超过 1MB，请配置结束符");
        if (result.Length == 0)
            throw new EndOfStreamException("远端已断开且没有返回数据");
        return result.ToArray();
    }
    /// <summary>读取寄存器；PLC 厂家桥接、本地从站内存和 Modbus 客户端分别路由。</summary>
    public static async Task<ushort[]> ReadRegistersAsync(DeviceProfile p, CancellationToken token = default, DeviceRuntime runtime = null, string directory = null)
    {
        p.Validate();
        if (!p.Enabled)
            throw new InvalidOperationException("设备已禁用");
        if (PlcSdkBridge.ProtocolTypes.ContainsKey(p.Protocol))
            return await PlcSdkBridge.ReadAsync(p, directory ?? AppContext.BaseDirectory, token);
        if (p.Protocol is "虚拟 I/O" or "Modbus TCP 服务器" or "Modbus RTU 从站")
            return (runtime ?? throw new InvalidOperationException("没有工程设备会话")).Read(p);
        return await ReadModbusRegistersAsync(p, token, runtime).ConfigureAwait(false);
    }

    internal static async Task<ushort[]> ReadModbusRegistersAsync(DeviceProfile p, CancellationToken token,
        DeviceRuntime runtime = null, ModbusTcpClientSession client = null)
    {
        var body = new byte[5];
        body[0] = 3;
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(1), (ushort)p.Register);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(3), (ushort)p.RegisterCount);
        var response = client != null
            ? await client.ExchangeAsync((byte)p.UnitId, body, p.TimeoutMs, token).ConfigureAwait(false)
            : p.Protocol == "Modbus RTU 主站"
                ? await RtuAsync(p, body, token).ConfigureAwait(false)
                : await ModbusAsync(p, body, token, runtime).ConfigureAwait(false);
        if (response.Length != 2 + p.RegisterCount * 2 || response[1] != p.RegisterCount * 2)
            throw new IOException("Modbus 返回寄存器数量不匹配");
        return Enumerable.Range(0, p.RegisterCount).Select(i => BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(2 + i * 2))).ToArray();
    }
    /// <summary>写入单寄存器并核对回执，防止未确认的写入显示为成功。</summary>
    public static async Task WriteRegisterAsync(DeviceProfile p, ushort value, CancellationToken token = default, DeviceRuntime runtime = null, string directory = null)
    {
        p.Validate();
        if (!p.Enabled)
            throw new InvalidOperationException("设备已禁用");
        if (PlcSdkBridge.ProtocolTypes.ContainsKey(p.Protocol))
        {
            await PlcSdkBridge.WriteAsync(p, directory ?? AppContext.BaseDirectory, value, token);
            return;
        }
        if (p.Protocol is "虚拟 I/O" or "Modbus TCP 服务器" or "Modbus RTU 从站")
        {
            (runtime ?? throw new InvalidOperationException("没有工程设备会话")).Write(p, value);
            return;
        }
        var body = new byte[5];
        body[0] = 6;
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(1), (ushort)p.Register);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(3), value);
        var response = p.Protocol == "Modbus RTU 主站" ? await RtuAsync(p, body, token) : await ModbusAsync(p, body, token, runtime).ConfigureAwait(false);
        if (!response.SequenceEqual(body))
            throw new IOException("Modbus 写入回执不匹配");
    }
    /// <summary>交换原始 Modbus PDU，由 TCP/RTU 层添加帧头和校验。</summary>
    public static Task<byte[]> ExchangeModbusPduAsync(DeviceProfile p, byte[] body, CancellationToken token)
        => ExchangeModbusPduAsync(p, body, token, null);

    public static async Task<byte[]> ExchangeModbusPduAsync(DeviceProfile p, byte[] body, CancellationToken token, DeviceRuntime runtime)
    {
        p.Validate();
        if (!p.Enabled)
            throw new InvalidOperationException("设备已禁用");
        if (p.Protocol is not ("Modbus TCP" or "Modbus RTU 主站"))
            throw new NotSupportedException("该算子当前支持 Modbus TCP 客户端和 RTU 主站；服务器/从站独立四区内存尚未接入");
        if (p.Protocol == "Modbus TCP")
            return await ModbusAsync(p, body, token, runtime).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(p.TimeoutMs);
        return await RtuAsync(p, body, timeout.Token).ConfigureAwait(false);
    }
    /// <summary>构造 RTU 帧并核对站号、CRC 和功能码后返回 PDU。</summary>
    private static async Task<byte[]> RtuAsync(DeviceProfile p, byte[] body, CancellationToken token)
    {
        var serialGate = RtuTransactions.GetOrAdd(p.ComPort, _ => new SemaphoreSlim(1, 1));
        await serialGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                if (!p.Enabled) throw new InvalidOperationException("设备已禁用");
                var packet = new byte[body.Length + 3];
                packet[0] = (byte)p.UnitId;
                body.CopyTo(packet, 1);
                BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(packet.Length - 2), DeviceRuntime.Crc(packet.AsSpan(0, packet.Length - 2)));
                using var port = new SerialDevice(p);
                var response = port.Exchange(packet, token);
                if (response.Length < 5 || response[0] != p.UnitId || DeviceRuntime.Crc(response.AsSpan(0, response.Length - 2)) != BinaryPrimitives.ReadUInt16LittleEndian(response.AsSpan(response.Length - 2)))
                    throw new IOException("Modbus RTU 回执 CRC 或站号错误");
                if (response[1] != (byte)body[0])
                    throw new IOException("Modbus RTU 功能码或异常码：" + response[1]);
                return response[1..^2];
            }, token).ConfigureAwait(false);
        }
        finally { serialGate.Release(); }
    }
    /// <summary>配置窗口与流程共享工程设备连接；无工程上下文的独立调用在返回时释放资源。</summary>
    private static async Task<byte[]> ModbusAsync(DeviceProfile p, byte[] body, CancellationToken token, DeviceRuntime runtime)
    {
        if (!p.Enabled || p.Protocol != "Modbus TCP")
            throw new InvalidOperationException("请选择启用的 Modbus TCP 设备");
        if (runtime != null) return await runtime.ExchangeModbusAsync(p, body, token).ConfigureAwait(false);
        using var temporary = new ModbusTcpClientSession(p.Host, p.Port);
        return await temporary.ExchangeAsync((byte)p.UnitId, body, p.TimeoutMs, token).ConfigureAwait(false);
    }
}

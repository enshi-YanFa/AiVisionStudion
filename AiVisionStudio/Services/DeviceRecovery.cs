using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;

namespace AiVisionStudio.Services;

internal sealed class DeviceDisconnectedException(string message) : IOException(message);

internal static class DeviceDiagnostics
{
    public static string Describe(DeviceProfile device, Exception error)
    {
        var detail = error.GetBaseException();
        var reason = detail switch
        {
            SocketException { SocketErrorCode: SocketError.ConnectionRefused } => "对端拒绝连接",
            SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } => "本机端口已被占用",
            SocketException { SocketErrorCode: SocketError.HostUnreachable or SocketError.NetworkUnreachable } => "网络不可达",
            SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted } => "连接已中断",
            SocketException { SocketErrorCode: SocketError.TimedOut } or TimeoutException or OperationCanceledException => "连接或通信超时",
            DllNotFoundException or BadImageFormatException => "驱动未安装或版本不匹配",
            _ => error.Message
        };
        var hint = device.Protocol switch
        {
            "海康 MVS" or DeviceProfile.OptProtocol => $"请检查相机供电、网线或 USB、序列号 {device.SerialNumber}，并关闭占用相机的软件",
            "深视3D" => $"请检查控制器 {device.Host} 的供电、网线和网卡地址",
            "USB / DirectShow" => $"请检查 USB 接口、相机索引 {device.CameraIndex} 和相机占用",
            "SDK 适配器" => "请检查驱动路径和设备配置",
            "串口" or "Modbus RTU 主站" or "Modbus RTU 从站" => $"请检查 {device.ComPort} 和串口占用",
            "TCP 服务器" or "Modbus TCP 服务器" => $"请检查本机地址和监听端口 {device.Host}:{device.Port}",
            _ when DigitalIo.IsBoard(device.Protocol) => $"请检查 x64 板卡运行库、设备号 {device.IoBoardIndex} 和通道范围",
            _ => $"请检查设备供电、网线和地址 {device.Host}:{device.Port}"
        };
        return $"{device.Name}：{reason}。{hint}。";
    }
}

public sealed partial class DeviceRuntime
{
    private readonly ConcurrentDictionary<string, DeviceProfile> _watched = new();
    private readonly ConcurrentDictionary<string, string> _disconnects = new();

    internal void WatchConnection(DeviceProfile device)
    {
        if (device.Enabled && device.Protocol is "海康 MVS" or DeviceProfile.OptProtocol or "深视3D" or "Modbus TCP" or "TCP 客户端")
            _watched[device.Id] = device.Copy();
    }

    internal void ForgetConnection(string id)
    {
        _watched.TryRemove(id, out _);
        _disconnects.TryRemove(id, out _);
    }

    internal void ReportDisconnect(DeviceProfile device, string reason)
    {
        _disconnects[device.Id] = reason;
    }

    internal void ClearDisconnects()
    {
        if (!_disconnects.IsEmpty) _disconnects.Clear();
    }

    internal DeviceProfile[] InterruptedDevices(IReadOnlyList<DeviceProfile> devices, Action<string, bool> log)
    {
        if (_disconnects.IsEmpty) return [];
        var lost = new List<DeviceProfile>();
        foreach (var device in devices)
        {
            if (!device.Enabled || !_disconnects.TryRemove(device.Id, out var reason)) continue;
            WatchConnection(device);
            lost.Add(device);
            log(DeviceDiagnostics.Describe(device, new DeviceDisconnectedException("连接中断")) + " 驱动信息：" + reason, true);
        }
        return lost.ToArray();
    }

    internal bool IsConnected(DeviceProfile device) => device.Protocol switch
    {
        "海康 MVS" => IsHikCameraConnected(device),
        DeviceProfile.OptProtocol => IsOptCameraConnected(device),
        "深视3D" => SsznNativeSession.IsStandby(this, device),
        "Modbus TCP" => GetModbusClientEndpoint(device) != null,
        "TCP 客户端" => _nativeSessions.TryGetValue(device.Id, out var raw) && raw.Matches(device) && raw.IsTcpConnected(),
        _ => false
    };

    internal DeviceProfile[] OfflineDevices() => _watched.Values.Where(d => !IsConnected(d)).ToArray();

    // 不重发失败的请求，特别是写寄存器请求。心跳轮询仍由已有的心跳逻辑负责。
    internal async Task<byte[]> ExchangeModbusAsync(DeviceProfile device, byte[] data, CancellationToken token,
        Action beforeSend = null, TriggerCheck? trigger = null)
    {
        try
        {
            return await GetModbusClient(device).ExchangeAsync((byte)device.UnitId, data, device.TimeoutMs, token, beforeSend, trigger)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            (error is TimeoutException or EndOfStreamException || error.GetBaseException() is SocketException))
        {
            ReportDisconnect(device, error.Message);
            throw;
        }
    }
}

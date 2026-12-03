using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace AiVisionStudio.Services;

internal static class SsznConnectionDiagnostics
{
    /// <summary>连接失败后读取本机网卡状态。诊断不发网络探测包，网卡查询失败也保留原始 SDK 错误。</summary>
    internal static string DescribeFailure(string host, int code)
    {
        var reason = code switch
        {
            -1 => "一般性错误",
            -993 => "操作超时",
            -982 => "传感头不在线",
            _ => "连接错误"
        };
        var message = $"深视未连接到 {host}。SDK 返回 {code} (0x{code:X8})，{reason}。";
        try
        {
            if (IPAddress.TryParse(host, out var destination) && destination.AddressFamily == AddressFamily.InterNetwork)
                return message + DescribeAdapters(destination);
        }
        catch (Exception)
        {
            // 诊断期间网卡可能被禁用、拔出或查询被拒绝。
        }
        return message + "请核对控制器 IPv4 地址、网线和网卡配置。";
    }

    private static string DescribeAdapters(IPAddress destination)
    {
        var addresses = new List<string>();
        var disconnectedEthernet = new List<string>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            if (adapter.OperationalStatus != OperationalStatus.Up)
            {
                if (IsEthernet(adapter.NetworkInterfaceType) && adapter.OperationalStatus == OperationalStatus.Down)
                    disconnectedEthernet.Add(adapter.Name);
                continue;
            }
            foreach (var entry in adapter.GetIPProperties().UnicastAddresses)
            {
                if (entry.Address.AddressFamily != AddressFamily.InterNetwork)
                    continue;
                var display = $"{adapter.Name} {entry.Address}/{entry.PrefixLength}";
                if (SameSubnet(entry.Address, destination, entry.PrefixLength))
                    return $"本机同网段接口为 {display}。请核对控制器地址、供电及厂家软件的连接占用。";
                addresses.Add(display);
            }
        }
        var status = addresses.Count == 0
            ? "本机没有已启用的 IPv4 接口。"
            : $"活动 IPv4 接口中没有同网段地址（{string.Join("、", addresses.Take(3))}）。";
        if (disconnectedEthernet.Count > 0)
            status += $"未连通的以太网接口包括 {string.Join("、", disconnectedEthernet.Take(2))}。";
        return status + "直连请检查网线，并为相机网卡配置同子网的空闲地址。跨网段连接请核对路由。";
    }

    private static bool IsEthernet(NetworkInterfaceType type) => type is
        NetworkInterfaceType.Ethernet or NetworkInterfaceType.Ethernet3Megabit or NetworkInterfaceType.FastEthernetFx or
        NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.GigabitEthernet;

    private static bool SameSubnet(IPAddress local, IPAddress destination, int prefix)
    {
        if (prefix is < 1 or > 32) return false;
        var localBits = BinaryPrimitives.ReadUInt32BigEndian(local.GetAddressBytes());
        var targetBits = BinaryPrimitives.ReadUInt32BigEndian(destination.GetAddressBytes());
        return ((localBits ^ targetBits) >> (32 - prefix)) == 0;
    }
}

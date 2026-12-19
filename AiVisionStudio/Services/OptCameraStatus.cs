using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;

namespace AiVisionStudio.Services;

// 每次打开分配独立标识。SDK 回调只更新原子标记，不访问相机、UI 或取帧锁。
internal sealed class OptCameraLink : IDisposable
{
    private static long _next;
    private static readonly ConcurrentDictionary<IntPtr, OptCameraLink> Active = new();
    internal readonly IntPtr Tag = (IntPtr)Interlocked.Increment(ref _next);
    internal volatile bool Offline;
    internal long Skipped;
    internal OptCameraLink() => Active.TryAdd(Tag, this);

    internal static void Notify(IntPtr tag, bool offline)
    {
        if (!Active.TryGetValue(tag, out var link)) return;
        if (offline) link.Offline = true;
        else Interlocked.Increment(ref link.Skipped);
    }

    public void Dispose() => Active.TryRemove(Tag, out _);
}

internal sealed record OptNetwork(uint Ip, uint Mask, uint AdapterIp, uint AdapterMask)
{
    internal string Address => new IPAddress(BitConverter.GetBytes(Ip)).ToString();
    internal string Local => new IPAddress(BitConverter.GetBytes(AdapterIp)).ToString();
    internal bool Mismatch => AdapterIp != 0 && Ip != 0 &&
        ((Ip ^ AdapterIp) & (Mask | AdapterMask)) != 0;

    internal (int Mtu, long Speed) Adapter()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var properties = nic.GetIPProperties();
                if (!properties.UnicastAddresses.Any(a => a.Address.ToString() == Local)) continue;
                return (properties.GetIPv4Properties()?.Mtu ?? 0, nic.Speed);
            }
        }
        catch (Exception e) when (e is NetworkInformationException or NotSupportedException)
        {
            Trace.TraceWarning($"读取网卡 {Local} 参数失败：{e.Message}");
        }
        return default;
    }

    // 自动模式只降低超过本机 MTU 的包长，避免擅自启用交换机未必支持的巨帧。
    internal static long PacketSize(int requested, int mtu, long current, long min, long max, long increment)
    {
        if (requested < 0 || requested == 0 && (mtu <= 0 || current <= mtu)) return current;
        var step = Math.Max(1, increment);
        long value = requested == 0 ? Math.Min(mtu, max) : requested;
        if (requested == 0 && value >= min) value -= (value - min) % step;
        if (value < min || value > max || (value - min) % step != 0 || mtu > 0 && value > mtu)
            throw new ArgumentException($"GigE 包长 {value} 不适用，相机范围 {min}–{max}，步长 {step}，网卡 MTU {(mtu > 0 ? mtu : "未知")}。");
        return value;
    }
}

internal sealed class OptCameraStatus
{
    internal volatile DeviceProfile Profile;
    internal volatile OptCameraLink Link;
    internal volatile string State = "未连接";
    internal volatile string Detail = "";
    internal volatile string Error = "";
    internal volatile string Serial;
    internal volatile string HardwareId;
    internal volatile string Adapter;
    internal long LinkSpeed;
    internal long PayloadBytes;
    internal bool GigE => Adapter != null;
    internal bool Offline => Link?.Offline == true || State == "已离线";
    internal string DisplayState => Link?.Offline == true ? "已离线" : State;
    private readonly object _gate = new();
    private long _frames, _incomplete, _bytes, _sampleAt, _lastAt;
    private ulong _lost, _resends, _requested;
    private double _mbps;
    private bool _hasPackets;

    internal void Begin(DeviceProfile device)
    {
        if (Profile != null && !DeviceRuntime.SameAreaCamera(Profile, device)) Serial = HardwareId = null;
        Profile = device;
        State = Offline || State == "连接失败" ? "重连中" : "连接中";
        Error = Detail = "";
        Adapter = null;
        LinkSpeed = PayloadBytes = 0;
        lock (_gate)
        {
            _frames = _incomplete = _bytes = _lastAt = 0;
            _lost = _resends = _requested = 0;
            _hasPackets = false;
            _mbps = 0;
            _sampleAt = Stopwatch.GetTimestamp();
        }
    }

    internal void Record(bool complete, long bytes, ulong? lost, ulong requested, ulong resends)
    {
        lock (_gate)
        {
            if (complete) { _frames++; _bytes += bytes; }
            else _incomplete++;
            if (lost.HasValue)
            {
                _hasPackets = true;
                _lost += lost.Value;
                _requested += requested;
                _resends += resends;
            }
            _lastAt = Stopwatch.GetTimestamp();
            double seconds = Stopwatch.GetElapsedTime(_sampleAt, _lastAt).TotalSeconds;
            if (seconds < 1) return;
            _mbps = _bytes * 8.0 / seconds / 1_000_000;
            _bytes = 0;
            _sampleAt = _lastAt;
        }
    }

    internal double Mbps
    {
        get { lock (_gate) return _lastAt > 0 && Stopwatch.GetElapsedTime(_lastAt).TotalSeconds < 2 && Link != null ? _mbps : 0; }
    }

    internal string Describe(double totalMbps)
    {
        lock (_gate)
        {
            string packets = !GigE ? "" : _hasPackets
                ? $" · 丢包 {_lost} · 请求重发 {_requested} · 已重发 {_resends}" : " · 暂无丢包统计";
            var rate = GigE ? $" · 取图约 {Mbps:F1} Mb/s" : "";
            var warning = GigE && LinkSpeed > 0 && totalMbps >= LinkSpeed * 0.8 / 1_000_000
                ? $"\n同网卡相机合计约 {totalMbps:F1} Mb/s，已达链路速率的 80%，建议错开触发或降低帧率。" : "";
            var stats = _frames + _incomplete > 0
                ? $"\n完整帧 {_frames} · 不完整帧 {_incomplete} · 跳帧通知 {Link?.Skipped ?? 0}{rate}{packets}" : "";
            return Detail + stats + warning + (Error.Length > 0 ? "\n" + Error : "");
        }
    }
}

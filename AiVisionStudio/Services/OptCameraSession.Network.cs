#if OPT_SCICAM
using System.IO;
using SciCamera.Net;

namespace AiVisionStudio.Services;

internal sealed partial class OptCameraSession
{
    // 保持委托在进程内存活。迟到的回调只能查到旧连接的 tag。
    private static readonly SciCam.fnOnEventDelegate Events = OnEvent;
    private static void OnEvent(ref SciCam.SCI_CAM_EVENT evt, IntPtr tag)
    {
        if (evt.id == SciCam.SCI_CAM_EVENT_OFFLINE) OptCameraLink.Notify(tag, true);
        if (evt.id == SciCam.SCI_CAM_EVENT_FRAME_SKIP) OptCameraLink.Notify(tag, false);
    }

    private bool _registered;
    private void RegisterEvents(bool streaming)
    {
        if (_registered) return;
        var code = _camera.RegisterEventCallback(Events, Status.Link.Tag);
        _registered = code == SciCam.SCI_CAMERA_OK;
        if (!_registered && streaming)
            Warning?.Invoke($"{Status.Profile.Name}：无法注册奥普特离线事件（0x{code:X8}），继续轮询连接状态。");
    }

    private SciCam.SCI_NODE_VAL_INT? Integer(string node)
    {
        var value = new SciCam.SCI_NODE_VAL_INT();
        return _camera.GetIntValueEx(Camera, node, ref value) == SciCam.SCI_CAMERA_OK ? value : null;
    }

    private long? SetNetworkNode(string name, long? value, SciCam.SCI_NODE_VAL_INT? node)
    {
        if (value == null || value == node?.nVal) return node?.nVal;
        if (node is not { } limits || !Writable(name))
            throw new ArgumentException($"相机不支持写入 {name}，请将对应网络参数设为 -1 保持原值。");
        if (value < limits.nMin || value > limits.nMax || (value - limits.nMin) % Math.Max(1, limits.nInc) != 0)
            throw new ArgumentException($"{name} 须在 {limits.nMin}–{limits.nMax} 之间，步长 {limits.nInc}。");
        Check(_camera.SetIntValueEx(Camera, name, value.Value), $"设置 {name} = {value}");
        var actual = Integer(name)?.nVal;
        if (actual != value) throw new IOException($"奥普特 {name} 设置后读回值与目标值 {value} 不符");
        return actual;
    }

    private OptNetwork _network;
    private void ConfigureNetwork(DeviceProfile profile)
    {
        if (_network == null) return;
        var (mtu, speed) = _network.Adapter();
        Status.LinkSpeed = speed;
        var packet = Integer("GevSCPSPacketSize");
        if (packet == null && profile.OptPacketSize > 0)
            throw new ArgumentException("相机不支持读取 GigE 包长，请将包长设为 -1 保持原值。");
        long? target = packet is { } p
            ? OptNetwork.PacketSize(profile.OptPacketSize, mtu, p.nVal, p.nMin, p.nMax, p.nInc) : null;
        long? actual = SetNetworkNode("GevSCPSPacketSize", target, packet);
        var delay = SetNetworkNode("GevSCPD", profile.OptPacketDelay < 0 ? null : profile.OptPacketDelay, Integer("GevSCPD"));
        Status.PayloadBytes = Integer("PayloadSize")?.nVal ?? 0;
        Status.Detail = $"GigE {_network.Address} → 本机 {_network.Local} · MTU {(mtu > 0 ? mtu : "未知")}" +
            (speed > 0 ? $" · {speed / 1_000_000} Mb/s" : "") +
            $"\n包长 {actual?.ToString() ?? "未知"} B · 包间隔 {delay?.ToString() ?? "未知"} ticks" +
            (_network.Mismatch ? " · 两端网段不匹配" : "") +
            (actual > mtu && mtu > 0 ? " · 包长超过本机 MTU" : "") +
            (packet is { } original && actual != original.nVal && profile.OptPacketSize == 0
                ? $" · 已按 MTU 从 {original.nVal} B 下调" : "");
    }

    private void RecordFrame(IntPtr payload, SciCam.SCI_CAM_PAYLOAD_ATTRIBUTE frame)
    {
        var extra = new SciCam.SCI_CAM_PAYLOAD_ATTRIBUTE_EX();
        bool haveStats = _network != null && SciCam.PayloadGetAttributeEx(payload, ref extra) == SciCam.SCI_CAMERA_OK;
        var attr = frame.imgAttr;
        var bits = ((uint)attr.pixelType >> 16) & 0xff;
        long bytes = Status.PayloadBytes > 0 ? Status.PayloadBytes : (long)(attr.width * attr.height * bits / 8);
        Status.Record(frame.isComplete, bytes, haveStats ? extra.lostPacketCount : null,
            extra.requestResendPacketCount, extra.resendPacketCount);
    }
}
#endif

using System.Diagnostics;
using System.IO;
#if OPT_SCICAM
using SciCamera.Net;
#endif

namespace AiVisionStudio.Services;

internal sealed partial class OptCameraSession
{
    // 每条流只允许一条尚未取得完整新帧的命令。超时、取消或异常时连同流一起作废。
    internal sealed class SingleFrameSequence
    {
        private ulong? _last;
        private ulong _timestamp;
        private bool _pending;

        internal void Begin()
        {
            if (_pending) throw new IOException("上一次奥普特软触发尚未结束。");
            _pending = true;
        }

        internal void Accept(ulong id, ulong timestamp)
        {
            if (!_pending || timestamp <= _timestamp || _last is ulong last &&
                id != unchecked(last + 1) && !(last is ushort.MaxValue or uint.MaxValue or ulong.MaxValue && id == 1))
                throw new IOException("奥普特软触发帧号或设备时间异常，已拒绝本帧。");
            _last = id;
            _timestamp = timestamp;
            _pending = false;
        }
    }

#if OPT_SCICAM
    private SingleFrameSequence _singleFrames;
    private ManualCameraTrigger _temporaryTrigger;
    private bool _canCheckReady, _multipleBuffers;
    private int _bayerWidth, _bayerHeight;
    private string EnumValue(string key)
    {
        var value = new SciCam.SCI_NODE_VAL_ENUM();
        if (_camera.GetEnumValueEx(Camera, key, ref value) != SciCam.SCI_CAMERA_OK) return null;
        for (int i = 0; i < value.itemCount; i++)
            if (value.items[i].val == value.nVal) return value.items[i].desc;
        return null;
    }

    private void ArmSingleFrame(DeviceProfile profile)
    {
        if (_singleFrames != null || profile.TriggerMode == "硬触发") return;
        if (!_lease.Stop()) throw new IOException(_lease.LastError);
        if (profile.TriggerMode == "连续")
            _temporaryTrigger = ManualCameraTrigger.Arm(EnumValue, SetEnum);
        VerifySingleFrame(profile);
        uint count = 0;
        _multipleBuffers = _camera.GetGrabBufferCount(ref count) == SciCam.SCI_CAMERA_OK && count >= 2;
        _canCheckReady = EnumValue("AcquisitionStatusSelector") == "FrameTriggerWait";
        _bayerWidth = _bayerHeight = 0;
        if (EnumValue("PixelFormat") is ("BayerRG8" or "BayerGR8" or "BayerBG8" or "BayerGB8") &&
            Integer("Width")?.nVal is > 0 and <= int.MaxValue and var w &&
            Integer("Height")?.nVal is > 0 and <= int.MaxValue and var h &&
            w * h is >= 4 * 1024 * 1024 and <= int.MaxValue / 3)
            (_bayerWidth, _bayerHeight) = ((int)w, (int)h);
        Check(_camera.SetGrabStrategy(SciCam.SciCamGrabStrategy.SciCam_GrabStrategy_OneByOne), "设置单张取图策略");
        _singleFrames = new SingleFrameSequence();
    }

    private void VerifySingleFrame(DeviceProfile profile)
    {
        if (EnumValue("TriggerMode") != "On" || EnumValue("TriggerSource") != "Software")
            throw new IOException("奥普特相机未确认软触发模式，已停止采集。");
        var selector = EnumValue("TriggerSelector");
        // 仅支持多帧节点的机型由触发配置器切换为每次一帧，手动单拍也必须核验实际帧数。
        bool single = selector switch
        {
            null or "FrameStart" => profile.TriggerSelector == "FrameStart",
            "FrameBurstStart" => profile.TriggerSelector is ("FrameStart" or "FrameBurstStart") &&
                Integer("AcquisitionBurstFrameCount")?.nVal == 1,
            _ => false
        };
        if (!single)
            throw new IOException("奥普特单次采集需要 FrameStart 或每次仅一帧的 FrameBurstStart，请核对相机触发设置。");
    }

    private void WaitForTriggerReady(int timeoutMs, CancellationToken token)
    {
        if (!_canCheckReady) return;
        var started = Stopwatch.GetTimestamp();
        bool ready = false;
        while (!ready)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            Check(_camera.GetBoolValueEx(Camera, "AcquisitionStatus", ref ready), "查询触发就绪状态");
            if (ready) return;
            if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= timeoutMs)
                throw new TimeoutException("奥普特相机未就绪，未发送软触发。");
            Thread.Sleep(1);
        }
    }

    private void RestoreTrigger()
    {
        _singleFrames = null;
        if (_temporaryTrigger == null) return;
        _temporaryTrigger.Restore();
        _temporaryTrigger = null;
        Check(_camera.SetGrabStrategy(SciCam.SciCamGrabStrategy.SciCam_GrabStrategy_Latest), "恢复连续取图策略");
    }

    internal void EndManualStandby()
    {
        lock (_gate)
        {
            if (_singleFrames == null) return;
            try
            {
                if (!_lease.Stop()) throw new IOException(_lease.LastError);
                RestoreTrigger();
                Status.State = "已连接";
            }
            catch (Exception error) { Close(error); throw; }
        }
    }

    internal void FinishBatch()
    {
        lock (_gate)
        {
            if (_singleFrames == null) StopStream();
        }
    }
#else
    internal void EndManualStandby() { }
    internal void FinishBatch() { }
#endif
}

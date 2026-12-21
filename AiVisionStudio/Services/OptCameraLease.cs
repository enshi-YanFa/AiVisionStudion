using System.Diagnostics;
using System.IO;
using OpenCvSharp;

namespace AiVisionStudio.Services;

/// <summary>同一进程中，物理相机从创建句柄前到销毁句柄后只能有一个使用者。</summary>
internal sealed class OptCameraLease : IDisposable
{
    private static readonly Dictionary<string, string> Owners = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _key;
    private readonly string _name;
    private readonly Action<string> _warning;
    private bool _disposed;

    // 每完成一步才登记对应的释放操作。所有操作由相机会话的锁串行保护。
    internal Func<uint> DeleteDevice { private get; set; }
    internal Func<uint> CloseDevice { private get; set; }
    internal Func<uint> StopGrabbing { private get; set; }
    internal bool Streaming => StopGrabbing != null;
    internal bool StopFailed { get; private set; }
    internal string LastError { get; private set; }

    internal static string Key(string serial, int index) =>
        string.IsNullOrWhiteSpace(serial) ? $"索引 {index}" : $"SN {serial.Trim()}";

    internal OptCameraLease(string name, string serial, int index, Action<string> warning, string hardwareId = null)
    {
        _name = name;
        _key = string.IsNullOrWhiteSpace(serial) && !string.IsNullOrWhiteSpace(hardwareId)
            ? hardwareId.Trim() : Key(serial, index);
        _warning = warning;
        lock (Owners)
        {
            if (Owners.TryGetValue(_key, out var owner))
                throw new ArgumentException($"奥普特相机 {_key} 已由“{owner}”占用，“{name}”无法重复连接。多个采集步骤请引用同一设备。");
            Owners.Add(_key, name);
        }
    }

    // 不让一次 SDK 错误或日志异常跳过后续清理，也不覆盖最初的采集异常。
    private bool Release(string operation, Func<uint> release)
    {
        string reason;
        try
        {
            uint code = release();
            if (code == 0) return true;
            reason = $"0x{code:X8}";
        }
        catch (Exception error) { reason = error.Message; }

        LastError = $"奥普特 {_name}（{_key}）{operation}失败：{reason}";
        try { Trace.TraceWarning(LastError); _warning?.Invoke(LastError); }
        catch (Exception) { /* 日志输出不可用时仍须继续释放。 */ }
        return false;
    }

    // 多缓冲单帧流允许保留一个待归还的 SDK 句柄。仅保留释放动作，不能再读取该帧。
    private Func<uint> _returnBuffer;

    internal bool ReturnBuffer()
    {
        var release = _returnBuffer;
        _returnBuffer = null;
        return release == null || Release("归还图像缓存", release);
    }

    internal Mat CopyPayload(IntPtr payload, Func<IntPtr, Mat> copy, Func<IntPtr, uint> free, bool deferReturn = false)
    {
        Mat image;
        if (_returnBuffer != null)
        {
            Release("归还图像缓存", () => free(payload));
            throw new InvalidOperationException("奥普特上一帧尚未归还。");
        }
        _returnBuffer = () => free(payload);
        try { image = copy(payload); }
        catch { ReturnBuffer(); throw; }
        if (deferReturn || ReturnBuffer()) return image;
        image.Dispose();
        throw new IOException(LastError);
    }

    internal bool Stop()
    {
        bool returned = ReturnBuffer();
        var stop = StopGrabbing;
        StopGrabbing = null;
        if (stop != null) StopFailed = !Release("停止取流", stop);
        return !StopFailed && returned;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            Stop();
            if (CloseDevice != null) Release("关闭设备", CloseDevice);
            if (DeleteDevice != null) Release("销毁句柄", DeleteDevice);
        }
        finally
        {
            lock (Owners) Owners.Remove(_key);
        }
    }
}

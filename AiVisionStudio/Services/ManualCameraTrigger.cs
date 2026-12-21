using System.IO;

namespace AiVisionStudio.Services;

/// <summary>单步和单次采集的临时触发设置。只能在停止取流后切换，不能改写工程或用户集。</summary>
internal sealed class ManualCameraTrigger
{
    private readonly Func<string, string> _read;
    private readonly Action<string, string> _write;
    private readonly string _source;

    private ManualCameraTrigger(Func<string, string> read, Action<string, string> write)
    {
        _read = read;
        _write = write;
        if (read("TriggerMode") != "Off")
            throw new IOException("连续模式未确认关闭触发，不能切换单次软触发。");
        _source = read("TriggerSource");
        if (string.IsNullOrWhiteSpace(_source))
            throw new IOException("无法读取原触发源，不能安全切换单次软触发。");
    }

    internal static ManualCameraTrigger Arm(Func<string, string> read, Action<string, string> write)
    {
        var original = new ManualCameraTrigger(read, write);
        try
        {
            if (original._source != "Software") write("TriggerSource", "Software");
            write("TriggerMode", "On");
            if (read("TriggerMode") != "On" || read("TriggerSource") != "Software")
                throw new IOException("相机未确认单次软触发，已停止采集。");
            return original;
        }
        catch
        {
            original.Restore();
            throw;
        }
    }

    internal void Restore()
    {
        _write("TriggerMode", "Off");
        if (_source != "Software") _write("TriggerSource", _source);
        if (_read("TriggerMode") != "Off" || _read("TriggerSource") != _source)
            throw new IOException("未能恢复相机原触发设置，请检查相机。");
    }
}

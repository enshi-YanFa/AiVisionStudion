#if HIK_MVS
using System.IO;
using MvCameraControl;
using static AiVisionStudio.Services.HikStrobeSettings;

namespace AiVisionStudio.Services;

public static partial class HikMvsService
{
    private static string[] StrobeSources(string source) => source switch
    {
        Exposure => ["ExposureStartActive", "ExposureActive"],
        Frame => ["FrameStartActive"],
        Software => ["SoftTriggerActive"],
        Hardware => ["HardTriggerActive"],
        _ => throw new ArgumentException("频闪信号源无效")
    };

    private static (string Key, int Value)[] StrobeTimes(HikStrobeSettings s)
    {
        // 优先清零反方向的偏移，避免旧值与新值互斥。
        (string, int)[] times =
        [
            ("StrobeLineDelay", s.DelayUs),
            ("StrobeLinePreDelay", s.PreDelayUs),
            ("StrobeLineDuration", s.DurationUs)
        ];
        if (s.DelayUs > 0) (times[0], times[1]) = (times[1], times[0]);
        return times;
    }

    // 在相机独占锁内、开始取流前调用。每次只操作用户指定的一条线。
    private static void ConfigureStrobe(IParameters nodes, DeviceProfile camera)
    {
        var s = camera.Strobe;
        if (s.Mode == Keep) return;
        if (s.Mode == Off)
        {
            DisableStrobe(nodes, s.Line);
            return;
        }

        SelectStrobeLine(nodes, s.Line, enable: true);

        try
        {
            SetOutputFlag(nodes, "StrobeEnable", false);
            SelectOutput(nodes, "LineSource", StrobeSources(s.Source));
            if (s.Inverted || !Unimplemented(nodes, "LineInverter"))
                SetOutputFlag(nodes, "LineInverter", s.Inverted);

            // 部分机型只有使能后才能访问时间节点。此时尚未开始采集。
            if (nodes.GetNodeAccessMode("StrobeLineDuration", out var access) == MvError.MV_OK &&
                access is XmlAccessMode.NA or XmlAccessMode.RO)
                SetOutputFlag(nodes, "StrobeEnable", true);
            foreach (var (key, value) in StrobeTimes(s))
            {
                if (SkipInactiveTime(nodes, key, value)) continue;
                Check(nodes.GetIntValue(key, out var range), $"读取频闪 {key}，请检查机型支持和线路");
                if (range.CurValue == value) continue;
                if (value < range.Min || value > range.Max || range.Inc > 1 && (value - range.Min) % range.Inc != 0)
                    throw new IOException($"海康 {key}={value} μs 超出可用范围 {range.Min}..{range.Max} μs，步长 {range.Inc} μs");
                Check(nodes.SetIntValue(key, value), $"设置频闪 {key}={value} μs");
            }
            SetOutputFlag(nodes, "StrobeEnable", true);
            VerifyStrobe(nodes, camera);
        }
        catch (Exception error)
        {
            try { DisableStrobe(nodes, s.Line); }
            catch (Exception cleanup)
            {
                throw new IOException($"{error.Message}。未能确认 {s.Line} 已停用频闪，请检查设备。{cleanup.Message}", error);
            }
            throw;
        }
    }

    // 参数间可能联动，全部写完后再核验。复用连接时只读，不改变当前输出状态。
    private static void VerifyStrobe(IParameters nodes, DeviceProfile camera)
    {
        var s = camera.Strobe;
        VerifyOutput(nodes, "LineSelector", s.Line);
        VerifyFlag(nodes, "StrobeEnable", s.Mode == On);
        if (s.Mode == Off) return;
        VerifyOutput(nodes, "LineSource", StrobeSources(s.Source));
        if (s.Inverted || !Unimplemented(nodes, "LineInverter"))
            VerifyFlag(nodes, "LineInverter", s.Inverted);
        foreach (var (key, value) in StrobeTimes(s))
        {
            if (SkipInactiveTime(nodes, key, value)) continue;
            Check(nodes.GetIntValue(key, out var actual), $"回读频闪 {key}");
            if (actual.CurValue != value)
                throw new IOException($"海康频闪 {key} 回读 {actual.CurValue} μs，期望 {value} μs");
        }
        if (s.Source == Exposure && (s.DelayUs > 0 || s.PreDelayUs > 0) &&
            nodes.GetFloatValue("ExposureTime", out var exposure) == MvError.MV_OK && exposure.CurValue > 0)
            s.ValidateOverlap(exposure.CurValue);
    }

    private static bool Unimplemented(IParameters nodes, string key) =>
        nodes.GetNodeAccessMode(key, out var access) == MvError.MV_OK && access == XmlAccessMode.NI;

    // 部分卷帘机型在当前快门模式下没有提前输出。非零需求必须明确报错。
    private static bool SkipInactiveTime(IParameters nodes, string key, int value)
    {
        if (nodes.GetNodeAccessMode(key, out var access) != MvError.MV_OK ||
            access is not (XmlAccessMode.NI or XmlAccessMode.NA)) return false;
        if (value == 0 && (access == XmlAccessMode.NI || key == "StrobeLinePreDelay")) return true;
        throw new IOException($"当前机型、快门或触发模式不支持 {key}={value} μs，请检查频闪信号源和时间设置。");
    }

    private static void SelectStrobeLine(IParameters nodes, string line, bool enable)
    {
        SelectOutput(nodes, "LineSelector", line);
        if (nodes.GetEnumValue("LineMode", out var mode) == MvError.MV_OK &&
            mode.CurEnumEntry.Symbolic is not ("Strobe" or "Output"))
        {
            if (!mode.SupportEnumEntries.Any(e => e.Symbolic is "Strobe" or "Output"))
                throw new IOException($"{line} 只支持输入或当前不能输出。请选择接到光源控制器外触发端的输出线路。");
            if (!enable)
                throw new IOException($"{line} 当前为输入，无法关闭该线的频闪。请核对实际输出线路，未切换线路方向。");
            SelectOutput(nodes, "LineMode", "Strobe", "Output");
        }
        if (nodes.GetNodeAccessMode("StrobeEnable", out var access) == MvError.MV_OK &&
            access is XmlAccessMode.NA or XmlAccessMode.NI or XmlAccessMode.WO)
            throw new IOException($"{line} 当前无法访问 StrobeEnable，请检查是否为频闪输出线，以及机型是否支持。");
    }

    private static void DisableStrobe(IParameters nodes, string line)
    {
        SelectStrobeLine(nodes, line, enable: false);
        SetOutputFlag(nodes, "StrobeEnable", false);
    }

    private static void SelectOutput(IParameters nodes, string key, params string[] preferred)
    {
        Check(nodes.GetEnumValue(key, out var current), $"读取频闪 {key}");
        var choices = current.SupportEnumEntries.Select(e => e.Symbolic).ToArray();
        var value = preferred.FirstOrDefault(v => current.CurEnumEntry.Symbolic == v || choices.Contains(v))
            ?? throw new IOException($"海康频闪 {key} 不支持 {string.Join(" / ", preferred)}，当前可用值为 {string.Join("、", choices)}");
        if (current.CurEnumEntry.Symbolic != value)
            Check(nodes.SetEnumValueByString(key, value), $"设置频闪 {key}={value}");
        VerifyOutput(nodes, key, value);
    }

    private static void VerifyOutput(IParameters nodes, string key, params string[] values)
    {
        Check(nodes.GetEnumValue(key, out var actual), $"回读频闪 {key}");
        if (!values.Contains(actual.CurEnumEntry.Symbolic))
            throw new IOException($"海康频闪 {key} 回读 {actual.CurEnumEntry.Symbolic}，期望 {string.Join(" / ", values)}");
    }

    private static void SetOutputFlag(IParameters nodes, string key, bool value)
    {
        var result = nodes.GetBoolValue(key, out var current);
        if (result == MvError.MV_E_GC_ACCESS && key == "StrobeEnable")
            throw new IOException($"所选线路的 StrobeEnable 不可访问（0x{result:X8}），请检查线路方向和频闪输出支持。");
        Check(result, $"读取频闪 {key}");
        if (current != value)
            Check(nodes.SetBoolValue(key, value), $"设置频闪 {key}={value}");
        VerifyFlag(nodes, key, value);
    }

    private static void VerifyFlag(IParameters nodes, string key, bool value)
    {
        Check(nodes.GetBoolValue(key, out var actual), $"回读频闪 {key}");
        if (actual != value)
            throw new IOException($"海康频闪 {key} 回读 {actual}，期望 {value}");
    }
}
#endif

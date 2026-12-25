using Microsoft.CodeAnalysis;
using System.IO;

namespace AiVisionStudio.Services;

internal sealed record Ei400Version(uint Fpga, uint Firmware, uint Library, ushort Axes = 0)
{
    internal void Verify(Ei400Settings s)
    {
        if (Fpga == 0 || Firmware == 0 || Fpga != s.FpgaVersion || Firmware != s.FirmwareVersion)
            throw new InvalidDataException($"板卡版本不符，读到 FPGA {Fpga}、固件 {Firmware}。请先只读核对。");
    }
}

internal sealed record Ei400Io(uint Inputs, uint HighInputs, uint Outputs, double Encoder, uint[] Blows,
    uint More, uint Less, uint Commands, uint WrongOk, uint WrongNg);
internal sealed record Ei400Measurement(int? Length, int? Latch, int? Center, int? Distance);
internal sealed record Ei400Snapshot(Ei400Version Version, Ei400Counts Counts, Ei400Io Io,
    Ei400Settings Readback, string Difference, string ReadError = null, Ei400Measurement Measurement = null);

// SDK 的 CardClose 作用于整个进程。一个实例独占一个线程，禁止在相机、UI 线程上调用。
internal interface IEi400Card : IDisposable
{
    Ei400Version Version { get; }
    Ei400Settings ReadParameters();
    void WriteParameters();
    Ei400Counts ReadCounts();
    Ei400Io ReadIo();
    Ei400Io RefreshIo(Ei400Io previous, double encoder);
    Ei400Measurement ReadMeasurement();
    void StartSort();
    void SelectOutlet(int outlet);
    void ClearSort();
}

internal static class Ei400Card
{
    internal static void CheckEmpty(Ei400Counts counts)
    {
        if (counts.Found != counts.Crossed || counts.Crossed != counts.Received)
            throw new InvalidDataException($"无法确认空盘，来料 {counts.Found}、过末站 {counts.Crossed}、收令 {counts.Received}。");
    }

    // 只比较能从板卡读回的字段。视觉绑定、结果去向、计时单位、保持模式的索引约定均保留在工程里。
    internal static string Difference(Ei400Settings expected, Ei400Settings actual)
    {
        List<string> diff = [];
        void Compare(string name, object a, object b)
        {
            if (!Equals(a, b)) diff.Add($"{name} {a} → {b}");
        }
        Compare("FPGA", expected.FpgaVersion, actual.FpgaVersion);
        Compare("固件", expected.FirmwareVersion, actual.FirmwareVersion);
        Compare("检测沿", expected.CheckLogic, actual.CheckLogic);
        Compare("最小宽度", expected.WidthMin, actual.WidthMin);
        Compare("最大宽度", expected.WidthMax, actual.WidthMax);
        Compare("最小间距", expected.DistanceMin, actual.DistanceMin);
        Compare("时间间距", expected.TimeMin, actual.TimeMin);
        if (!double.IsFinite(actual.BufferDelayMs) || Math.Abs(expected.BufferDelayMs - actual.BufferDelayMs) > 1e-6)
            diff.Add($"缓冲 ms {expected.BufferDelayMs:G9} → {actual.BufferDelayMs:G9}");
        Compare("保护距离", expected.ProtectPosition, actual.ProtectPosition);
        Compare("每圈计数", expected.PulsesPerTurn, actual.PulsesPerTurn);
        Compare("误吹 OK 位置", expected.WrongOkPosition, actual.WrongOkPosition);
        Compare("计数模式", expected.CountMode, actual.CountMode);
        if (expected.CountMode != 0) Compare("每盒数量", expected.BoxLimit, actual.BoxLimit);
        Compare("预分选", expected.PreSort, actual.PreSort);
        if (expected.PreSort)
        {
            Compare("预分选 OUT", expected.PreOutput, actual.PreOutput);
            Compare("预分选位置", expected.PrePosition, actual.PrePosition);
            Compare("预分选保持", expected.PreTime, actual.PreTime);
        }
        Compare("相机数量", expected.Cameras.Count, actual.Cameras.Count);
        foreach (var (i, (a, b)) in expected.Cameras.Zip(actual.Cameras).Index())
        {
            Compare($"相机 {i+1} OUT", a.Output, b.Output);
            Compare($"相机 {i+1} 位置", a.Position, b.Position);
            Compare($"相机 {i+1} 保持", a.Hold, b.Hold);
            Compare($"相机 {i+1} 电平", a.Level, b.Level);
        }
        Compare("吹气口数量", expected.Blowers.Count, actual.Blowers.Count);
        foreach (var (i, (a, b)) in expected.Blowers.Zip(actual.Blowers).Index())
        {
            Compare($"吹气 {i+1} OUT", a.Output, b.Output);
            Compare($"吹气 {i+1} 位置", a.Position, b.Position);
            Compare($"吹气 {i+1} 保持", a.Hold, b.Hold);
            Compare($"吹气 {i+1} 电平", a.Level, b.Level);
            Compare($"吹气 {i+1} 模式", a.Mode, b.Mode);
        }
        return string.Join("，", diff);
    }

    internal static void Verify(IEi400Card card, Ei400Settings s)
    {
        card.Version.Verify(s);
        string diff = Difference(s, card.ReadParameters());
        if (diff.Length != 0) throw new InvalidDataException($"工程与板卡不一致（工程 → 板卡）{diff}");
    }

    // 写入只允许从独立的人工确认流程进入。运行、保存、试跑均不调用。
    internal static Ei400Snapshot Inspect(DeviceProfile profile, Func<DeviceProfile, IEi400Card> open, bool write)
    {
        var s = profile.Ei400;
        s.Validate(profile.Host, false);
        if (write && !profile.Enabled) throw new InvalidOperationException("已禁用的设备不能写入参数。");
        if (write) s.ValidateBoard();
        using var card = open(profile);
        if (write)
        {
            card.Version.Verify(s);
            CheckEmpty(card.ReadCounts());
            try
            {
                card.WriteParameters();
                var actual = card.ReadParameters();
                var diff = Difference(s, actual);
                if (diff.Length != 0) throw new InvalidDataException($"工程与板卡不一致（工程 → 板卡）{diff}");
                var counts = card.ReadCounts();
                CheckEmpty(counts);
                return new(card.Version, counts, card.ReadIo(), actual, diff);
            }
            catch (Exception e)
            {
                throw new InvalidOperationException("参数可能仅部分写入，请保持停机并重新读卡。 " + e.Message, e);
            }
        }
        // 未配置或版本不匹配的卡也能展示已经成功读出的信息，禁止采用不完整的参数。
        Ei400Counts status = null;
        Ei400Io io = null;
        Ei400Settings readback = null;
        Ei400Measurement measurement = null;
        string difference = "", error = null;
        try
        {
            status = card.ReadCounts();
            io = card.ReadIo();
            measurement = card.ReadMeasurement();
            readback = card.ReadParameters();
            difference = Difference(s, readback);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or OverflowException)
        {
            error = "读取未完成。 " + e.Message;
        }
        return new(card.Version, status, io, readback, difference, error, measurement);
    }
}

using System.IO;

namespace AiVisionStudio.Services;

// 只读采图与视觉分选使用不同的状态机。这里不持有 IEi400Card，收令计数由原机负责。
// 每路同时至多一个待配对触发和一帧，窗口重叠、计数复位、漏图或多图都不能自动向后移位。
internal sealed class Ei400CaptureMonitor
{
    private sealed class Lane
    {
        internal long Pulses, Paired;
        internal double Lower = double.NegativeInfinity;
        internal Ei400Event? Frame;
    }

    private readonly Lane[] _lanes;
    private readonly Ei400Settings _settings;
    private readonly Ei400Archive _archive;
    private Ei400Counts _last;
    private double _lastStart;
    private long _found, _crossed;
    private readonly uint _baseFound;
    internal long Complete => _lanes.Min(l => l.Paired);
    internal int Pending => checked((int)Math.Max(0, _found - Complete));
    internal bool HasPending => _found != _crossed || _lanes.Any(l => l.Paired != _found || l.Frame != null);

    internal Ei400CaptureMonitor(Ei400Settings settings, Ei400Counts baseline, double start, Ei400Archive archive)
    {
        if (settings.Sort || settings.Archive?.CaptureOnly != true || settings.FrameWindowMs <= settings.PollMs)
            throw new InvalidDataException("请检查只读采图模式和取图窗口。");
        if (baseline.Found != baseline.Crossed || baseline.Triggers?.Length != settings.Cameras.Count)
            throw new InvalidDataException("原机仍有在途件或相机数量不符，无法建立空盘基准。");
        _lanes = settings.Cameras.Select(_ => new Lane()).ToArray();
        _settings = settings;
        _last = baseline;
        _baseFound = baseline.Found;
        _lastStart = start;
        _archive = archive;
    }

    internal void Accept(Ei400Event item)
    {
        if ((uint)item.Station >= _lanes.Length || item.Verdict != null)
            throw new InvalidDataException("只读采图只接收已绑定的相机帧。");
        var lane = _lanes[item.Station];
        if (lane.Frame != null) throw new InvalidDataException($"CCD{item.Station + 1} 多帧等待同一触发。");
        lane.Frame = item;
    }

    internal void Observe(Ei400Counts now, double start, double end)
    {
        if (now.Abnormal != _last.Abnormal || start < _lastStart || end < start || now.Triggers?.Length != _lanes.Length)
            throw new InvalidDataException("原机异常件计数、采样顺序或相机路数发生变化。");
        uint found = unchecked(now.Found - _last.Found), crossed = unchecked(now.Crossed - _last.Crossed);
        if (found > 1 || crossed > 1 || _crossed + crossed > _found + found)
            throw new InvalidDataException("原机来料或过站计数跳变，无法确认拍照顺序。");
        _found += found;
        if (_found - Complete > _settings.MaxInFlight || _found - _crossed > _settings.MaxInFlight)
            throw new InvalidDataException("原机在途件超出采图记录范围。");
        for (int k = 0; k < _lanes.Length; k++)
        {
            var lane = _lanes[k];
            uint delta = unchecked(now.Triggers[k] - _last.Triggers[k]);
            if (delta > 1 || lane.Pulses + delta > _found)
                throw new InvalidDataException($"CCD{k + 1} 触发跳号或没有相应来料。");
            if (delta == 1)
            {
                if (lane.Paired < lane.Pulses || _lastStart <= lane.Lower + _settings.FrameWindowMs)
                    throw new InvalidDataException($"CCD{k + 1} 缺图或连续触发窗口重叠。");
                lane.Lower = _lastStart;
                lane.Pulses++;
            }
            // 同一轮采样中先读各路触发，再读过站数，允许末站读到下一次采样。
            if (lane.Pulses < _crossed)
                throw new InvalidDataException($"CCD{k + 1} 工件已过末站但缺少触发。");
            if (lane.Paired < lane.Pulses)
            {
                if (lane.Frame is { } frame)
                {
                    if (frame.At < lane.Lower || frame.At > lane.Lower + _settings.FrameWindowMs)
                        throw new InvalidDataException($"CCD{k + 1} 图像不在取图窗口内。");
                    _archive.Pair(k, lane.Pulses, frame.Frame, now.Triggers[k], unchecked(_baseFound + (uint)lane.Pulses));
                    lane.Frame = null;
                    lane.Paired++;
                }
                else if (end > lane.Lower + _settings.FrameWindowMs)
                    throw new InvalidDataException($"CCD{k + 1} 板卡已有触发，取图窗口内缺图。");
            }
            else if (lane.Frame is { } extra && extra.At < start)
                throw new InvalidDataException($"CCD{k + 1} 收到无对应板卡触发的图像。");
        }
        _crossed += crossed;
        _last = now;
        _lastStart = start;
    }
}

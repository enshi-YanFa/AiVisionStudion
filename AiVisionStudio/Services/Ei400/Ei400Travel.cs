using System.IO;

namespace AiVisionStudio.Services;

/// <summary>
/// 本轮按脉冲展开轴坐标。只接受同一坐标系、正向单圈的分选路径。
/// 每个采样区间必须能区分相邻工件，避免“某件相机和图像都少一次”造成的串件。
/// </summary>
internal sealed class Ei400Travel
{
    private readonly double _cycle, _perMs, _margin, _firstBlow, _firstCamera;
    private double _raw, _nextFloor, _sampleStart;
    private double _lastOrigin = double.NegativeInfinity;
    internal double Floor { get; private set; }
    internal double Position { get; private set; }
    internal double Certain => _nextFloor - _margin;

    internal Ei400Travel(Ei400Settings settings, double? initial, double start)
    {
        _cycle = settings.PulsesPerTurn;
        _perMs = settings.MaxRpm * _cycle / 60000;
        _firstBlow = settings.Blowers.Min(b => b.Position);
        _firstCamera = settings.Cameras.Min(c => c.Position);
        _margin = settings.PositionTolerance;
        if (initial is not double value || !double.IsFinite(value) || !double.IsFinite(_perMs) || _perMs <= 0)
            throw new InvalidDataException("缺少有效编码器基准或转速上限。");
        _sampleStart = start;
        _raw = value;
    }

    private double Forward(double from, double to)
    {
        double delta = to - from;
        // 部分版本为每圈归零，部分为连续的 32 位有符号脉冲计数。
        if (delta < 0 && from >= 0 && from < _cycle && to >= 0 && to < _cycle)
            delta += _cycle;
        else if (delta < int.MinValue && from <= int.MaxValue && to >= int.MinValue)
            delta += 4294967296d;
        if (delta < 0 || !double.IsFinite(delta) || delta >= _cycle)
            throw new InvalidDataException("编码器反向、重置或跨圈位置不明。");
        return delta;
    }

    internal void Observe(double? encoder, double start, double end)
    {
        if (encoder is not double value) throw new InvalidDataException("缺少本次编码器位置。");
        double span = Forward(_raw, value);
        double maximum = (end - _sampleStart) * _perMs + _margin;
        if (maximum >= _cycle || span > maximum)
            throw new InvalidDataException("编码器增量超出转速上限或采样间隔过长。");
        Floor = _nextFloor;
        Position += span;
        // 相机计数在本次采样开头读取，编码器在末尾读取，不能假设为原子快照。
        _nextFloor = Math.Max(Floor, Position - _perMs * (end - start));
        _sampleStart = start;
        _raw = value;
    }

    internal double Origin(int? center)
    {
        if (center is not int pulse) throw new InvalidDataException("本件没有可核对的中心位置。");
        double distance = Forward(pulse, _raw);
        double origin = Position - distance;
        if (distance >= _firstCamera || origin - _lastOrigin <= 2 * _margin)
            throw new InvalidDataException("来料中心位置迟到、重复或相邻工件定位区间重叠。");
        return _lastOrigin = origin;
    }

    internal void Verify(long part, int station, int offset, double origin, double? following)
    {
        double expected = origin + offset;
        if (expected < Floor - _margin || expected > Position + _margin ||
            following.HasValue && following.Value + offset <= Position + _margin)
            throw new InvalidDataException($"第 {part} 件相机 {station+1} 触发位置不符或归属不唯一。");
    }

    internal double Deadline(double origin) =>
        _sampleStart + (origin + _firstBlow - _margin - Position) / _perMs;
}

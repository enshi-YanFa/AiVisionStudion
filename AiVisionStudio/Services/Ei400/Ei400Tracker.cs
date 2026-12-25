using AiVisionStudio.Algorithm.Impl;
using System.Diagnostics;
using System.IO;

namespace AiVisionStudio.Services;

// 采样区间覆盖读取相机计数、分选状态及编码器的一轮 SDK 调用。主机时限单调计时，不比较不同相机的时钟。
internal sealed record Ei400Counts(uint Found, uint Crossed, uint Received, uint Abnormal, uint[] Triggers,
    double? Encoder = null, int? Center = null);
internal readonly record struct Ei400Decision(long Part, bool Ok, int Outlet, double Deadline, int NgMask,
    ulong[] Frames, int? Output, bool Alternating, double? ElapsedMs = null, double? AckMs = null, uint? CommandCount = null,
    PartSize Size = null, int SizeStation = -1)
{
    internal string Target => Outlet == 0 ? "不吹气" : Alternating ? "1 号口 · 双盒轮换" : $"{Outlet} 号口 / OUT{Output}";
    internal string NgStations
    {
        get
        {
            int mask = NgMask;
            return string.Join("、", Enumerable.Range(0, Ei400Settings.MaxCameras)
                .Where(k => (mask & (1 << k)) != 0).Select(k => (k+1).ToString()));
        }
    }
}
internal readonly record struct Ei400Event(int Station, ulong Frame, double At, bool? Verdict, PartSize Size = null)
{
    internal static double Now => (double)Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;
}

/// <summary>
/// 单一消费者。相机收图与判定分别入队，只有在触发、帧、判定逐一对应且控制器已过末站时才允许选口。
/// 逻辑件号只在空盘启动后的本轮有效。发现无法区分的事件立即停止，不补帧、不猜测序号。
/// </summary>
internal sealed class Ei400Tracker
{
    private sealed class Piece(double first, int cameras)
    {
        internal readonly double First = first;
        internal readonly ulong?[] Frames = new ulong?[cameras];
        internal readonly double[] Arrival = new double[cameras];
        internal readonly double?[] PulseStart = new double?[cameras];
        internal int Completed, NgMask;
        internal PartSize Size;
        internal int SizeStation = -1;
        internal double? Crossed;
        internal double Origin;
    }

    private readonly Ei400Settings _config;
    private readonly Ei400Travel _travel;
    private readonly Dictionary<long, Piece> _parts = new();
    private readonly long[] _triggers, _captured, _results;
    private readonly double[] _lastUpper;
    private Ei400Counts _previous;
    private double _lastPollStart;
    private long _found, _crossed;
    private Ei400Decision? _awaiting;
    private double _sentAt;

    internal long Confirmed { get; private set; }
    internal long Good { get; private set; }
    internal long Rejected => Confirmed - Good;
    internal int Pending => _parts.Count;
    internal long? Awaiting => _awaiting?.Part;
    internal Ei400Decision? Unconfirmed => _awaiting;
    internal Ei400Decision? Last { get; private set; }
    internal double WorstMs { get; private set; }
    internal string Fault { get; private set; }

    internal Ei400Tracker(Ei400Settings config, Ei400Counts baseline, double start)
    {
        _config = config;
        int size = config.Cameras.Count;
        _triggers = new long[size];
        _captured = new long[size];
        _results = new long[size];
        _lastUpper = Enumerable.Repeat(double.NegativeInfinity, size).ToArray();
        if (baseline.Found != baseline.Crossed || baseline.Crossed != baseline.Received ||
            baseline.Triggers.Length != size)
            throw new InvalidDataException("EI400H 起始计数不平，请确认空盘并核对在途件。");
        if (config.Sort || baseline.Encoder.HasValue)
            _travel = new Ei400Travel(config, baseline.Encoder, start);
        _previous = baseline;
        _lastPollStart = start;
    }

    private void Fail(string message)
    {
        Fault ??= message;
        throw new InvalidDataException(Fault);
    }

    private Piece Part(long id, double at)
    {
        if (id <= Confirmed || id > Confirmed + _config.MaxInFlight)
            Fail($"第 {id} 件超出在途范围，已确认 {Confirmed} 件。");
        if (!_parts.TryGetValue(id, out var part))
            _parts.Add(id, part = new(at, _captured.Length));
        return part;
    }

    // 同一工位由一个相机队列和一个串行判定分支产生。各工位间允许任意错峰、乱序。
    internal void Accept(Ei400Event item)
    {
        if (Fault != null) Fail(Fault);
        int k = item.Station;
        if ((uint)k >= _captured.Length) Fail("未绑定的相机工位。");
        if (item.Verdict == null)
        {
            long id = ++_captured[k];
            if (id > _triggers[k] + 1) Fail($"相机 {k+1} 有多张图未匹配触发。");
            var part = Part(id, item.At);
            part.Frames[k] = item.Frame;
            part.Arrival[k] = item.At;
            CheckPair(part, k, id);
            return;
        }
        long seq = ++_results[k];
        var target = Part(seq, item.At);
        if (target.Frames[k] != item.Frame || item.At < target.Arrival[k])
            Fail($"第 {seq} 件相机 {k+1} 判定帧号不符或帧已失效。");
        target.Completed++;
        // 尺寸只随件记录，永不占用外观 NG 位。依然必须匹配到唯一的有效取图和测量。
        if (item.Size != null)
        {
            if (target.Size != null || !item.Verdict.Value) Fail($"第 {seq} 件的尺寸数据重复或无效。");
            target.Size = item.Size;
            target.SizeStation = k;
        }
        else if (!item.Verdict.Value) target.NgMask |= 1 << k;
    }

    private void CheckPair(Piece piece, int k, long seq)
    {
        if (piece.PulseStart[k] is not double start || !piece.Frames[k].HasValue) return;
        if (piece.Arrival[k] < start || piece.Arrival[k] - start > _config.FrameWindowMs)
            Fail($"第 {seq} 件相机 {k+1} 的帧不在触发取图窗口。");
    }

    // uint 回绕用无符号差值；重置造成的大跳变由逐路增量和在途限制拦截。
    private static uint Delta(uint current, uint last) => unchecked(current - last);

    internal void Observe(Ei400Counts current, double start, double end)
    {
        if (Fault != null) Fail(Fault);
        try { Sample(current, start, end); }
        catch (InvalidDataException error) { Fault ??= error.Message; throw; }
    }

    private void Sample(Ei400Counts current, double start, double end)
    {
        if (start < _lastPollStart || end < start || current.Triggers.Length != _triggers.Length)
            Fail("板卡采样顺序或相机数量异常。");
        if (current.Abnormal != _previous.Abnormal)
            Fail("检测点异常件计数变化，请核对间距与在途件。");
        _travel?.Observe(current.Encoder, start, end);
        var received = Delta(current.Received, _previous.Received);
        if (received != 0)
        {
            if (received != 1 || _awaiting == null) Fail("控制卡收令计数异常，请检查是否有其它程序控制。");
            var ack = _awaiting.Value;
            if (end > ack.Deadline || end - _sentAt > _config.AckMs ||
                (_travel != null && end >= _travel.Deadline(_parts[ack.Part].Origin)))
                Fail($"第 {ack.Part} 件收令确认迟到。");
            double elapsed = end - _parts[ack.Part].Crossed.Value;
            WorstMs = Math.Max(WorstMs, elapsed);
            Last = ack with { ElapsedMs = elapsed, AckMs = end - _sentAt, CommandCount = current.Received };
            if (ack.Ok) Good++;
            _parts.Remove(ack.Part);
            Confirmed++;
            _awaiting = null;
        }
        if (_awaiting is { } waiting && (end >= waiting.Deadline || end - _sentAt >= _config.AckMs))
            Fail($"第 {waiting.Part} 件收令超时，状态不明，禁止重发。");

        long found = _found + Delta(current.Found, _previous.Found);
        long passed = _crossed + Delta(current.Crossed, _previous.Crossed);
        if (found - Confirmed > _config.MaxInFlight || passed > found)
            Fail("检测点、末站或在途计数异常。");
        if (_travel != null && found - _found > 1) Fail("来料计数跳变，无法逐件取得中心位置。");
        while (_found < found)
        {
            var arrived = Part(++_found, _lastPollStart);
            if (_travel != null) arrived.Origin = _travel.Origin(current.Center);
        }
        while (_crossed < passed) Part(++_crossed, _lastPollStart).Crossed = _lastPollStart;

        for (int k = 0; k < _triggers.Length; k++)
        {
            uint increment = Delta(current.Triggers[k], _previous.Triggers[k]);
            if (increment > 1) Fail($"相机 {k+1} 触发计数跳变，无法唯一匹配。");
            if (increment == 1)
            {
                // 只允许不相交的窗口。若当前触发的最早时刻仍可能属于上一张图，不能证明归属。
                if (_triggers[k] > _captured[k] || _lastPollStart <= _lastUpper[k])
                    Fail($"相机 {k+1} 漏收或相邻触发窗口重叠。");
                long seq = ++_triggers[k];
                if (seq > found) Fail($"相机 {k+1} 触发超过来料数。");
                var piece = Part(seq, _lastPollStart);
                _travel?.Verify(seq, k, _config.Cameras[k].Position, piece.Origin,
                    found > seq ? _parts[seq+1].Origin : null);
                piece.PulseStart[k] = _lastPollStart;
                _lastUpper[k] = _lastPollStart + _config.FrameWindowMs;
                CheckPair(piece, k, seq);
            }
            if (_travel != null && _triggers[k] < found &&
                _parts[_triggers[k]+1].Origin + _config.Cameras[k].Position < _travel.Certain)
                Fail($"第 {_triggers[k]+1} 件已越过相机 {k+1}，未见板卡触发。");
            if (_triggers[k] > _captured[k] && end > _lastUpper[k])
                Fail($"相机 {k+1} 缺图，已超过触发取图窗口。");
            if (_captured[k] > _triggers[k] && _parts[_captured[k]].Arrival[k] < start)
                Fail($"相机 {k+1} 收到无相应板卡触发的帧。");
        }
        if (_parts.TryGetValue(Confirmed + 1, out var head))
        {
            if (_travel != null && _found > Confirmed && end >= _travel.Deadline(head.Origin))
                Fail($"第 {Confirmed+1} 件已到吹气位置，禁止补发。");
            if (end - head.First >= _config.TransitMs) Fail($"第 {Confirmed+1} 件在途超时。");
            if (head.Crossed is double crossed && end - crossed >= _config.DecisionMs)
                Fail($"第 {Confirmed+1} 件超过末站回传时限。");
        }
        _lastPollStart = start;
        _previous = current;
    }

    // 先登记“应答未知”，再调用 SDK。调用失败由会话中止，绝不对同一件重复发命令。
    internal Ei400Decision? Take(double now)
    {
        if (Fault != null) Fail(Fault);
        long seq = Confirmed + 1;
        if (_awaiting != null || !_parts.TryGetValue(seq, out var part) ||
            part.Crossed == null || part.Completed != _captured.Length) return null;
        for (int k = 0; k < _captured.Length; k++)
            if (!part.PulseStart[k].HasValue || part.Arrival[k] > _lastPollStart) return null;
        double deadline = part.Crossed.Value + _config.DecisionMs;
        if (_travel != null) deadline = Math.Min(deadline, _travel.Deadline(part.Origin));
        if (now + _config.AckMs >= deadline || now - part.First + _config.AckMs >= _config.TransitMs)
            Fail($"第 {seq} 件剩余回传时间不足以收令，已阻止发送。");
        _sentAt = now;
        bool ok = part.NgMask == 0;
        int outlet = ok ? _config.OkOutlet : _config.NgOutlet;
        bool alternating = ok && _config.CountMode == 1;
        int? output = outlet == 0 || alternating ? null : _config.Blowers[outlet-1].Output;
        return _awaiting = new(seq, ok, outlet, deadline, part.NgMask,
            part.Frames.Select(id => id.Value).ToArray(), output, alternating, Size: part.Size, SizeStation: part.SizeStation);
    }
}

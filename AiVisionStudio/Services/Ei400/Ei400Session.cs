using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using OpenCvSharp;
using AiVisionStudio.Models;

namespace AiVisionStudio.Services;

internal sealed record Ei400Telemetry(string DeviceId, string Host, int Group, bool Sort, string Phase,
    Ei400Version Version, Ei400Counts Counts, Ei400Io Io, long Good, long Rejected, int Pending, long? Awaiting,
    double WorstMs, Ei400Decision[] Recent, string Error, DateTime UpdatedAt,
    double MeanPollMs = 0, double MaxPollMs = 0, string ArchivePath = null, long Saved = 0, double ArchivePeakMiB = 0)
{
    internal string Summary => Error != null ? $"EI400H  ·  {Error}" :
        $"EI400H  ·  {Phase}    来料 {Counts?.Found ?? 0}    过站 {Counts?.Crossed ?? 0}    收令 {Counts?.Received ?? 0}" +
        (Sort ? $"    在途 {Pending}    OK {Good}    NG {Rejected}" : "") +
        (ArchivePath != null ? $"    已存 {Saved} 拍" : "");
}

public sealed partial class DeviceRuntime
{
    private Ei400Telemetry _ei400;
    internal Ei400Telemetry Ei400Status => Volatile.Read(ref _ei400);
    internal void PublishEi400(Ei400Telemetry value) => Volatile.Write(ref _ei400, value);
    internal Func<DeviceProfile, IEi400Card> Ei400Factory { get; set; } = p => new Ei400Native(p);
}

/// <summary>本轮检测的唯一开卡人。热路径只交换帧号和判定，不传递图像或在 UI 线程调用 PLT。</summary>
internal sealed class Ei400Session
{
    private readonly DeviceProfile _board;
    private readonly Ei400Settings _s;
    private readonly DeviceRuntime _runtime;
    private readonly Action _abort;
    private readonly string _directory, _writeRoot;
    private Ei400Archive _archive;
    private readonly CancellationTokenSource _stop;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentQueue<Ei400Event> _events = new();
    private readonly Dictionary<string, int> _stations = new(StringComparer.Ordinal);
    private readonly Queue<Ei400Decision> _recent = new();
    private readonly int _eventLimit;
    private int _backlog;
    private Task _worker;
    private volatile bool _accepting;
    private Ei400Tracker _tracker;
    private Ei400CaptureMonitor _reader;
    private Ei400Version _version;
    private Ei400Counts _counts;
    private Ei400Io _io;
    private double _totalPollMs, _maxPollMs;
    private long _intervals;
    private string _error;
    internal string Error => Volatile.Read(ref _error);
    internal bool Sorting => _s.Sort;
    internal bool CaptureOnly => _s.Archive?.CaptureOnly == true;

    internal Ei400Session(DeviceProfile device, DeviceRuntime runtime, CancellationToken token, Action abort,
        string directory = null, string writeRoot = null)
    {
        _board = device.Copy();
        _board.Validate();
        if (!device.Enabled || !device.IsEi400) throw new ArgumentException("板卡未启用。");
        _s = _board.Ei400;
        if (_s.Sort || CaptureOnly)
            for (int i = 0; i < _s.Cameras.Count; i++) _stations.Add(_s.Cameras[i].DeviceId, i);
        _eventLimit = 2 * _s.Cameras.Count * _s.MaxInFlight;
        _runtime = runtime;
        _abort = abort;
        _directory = directory;
        _writeRoot = writeRoot;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Publish("准备中");
    }

    internal Task StartAsync()
    {
        if (_worker != null) throw new InvalidOperationException("本轮已开卡。");
        _worker = Task.Factory.StartNew(Run, CancellationToken.None,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        return _ready.Task;
    }

    internal async Task StopAsync()
    {
        try
        {
            _stop.Cancel();
            if (_worker != null) await _worker.ConfigureAwait(false);
            else Publish("未启动");
        }
        finally { _stop.Dispose(); }
    }

    private void Post(Ei400Event item)
    {
        if (_stop.IsCancellationRequested) return;
        if (!_accepting) throw new InvalidDataException("EI400H 尚未就绪即收到图像，请核对外部触发并清空在途件。");
        if (Interlocked.Increment(ref _backlog) > _eventLimit)
            throw new InvalidDataException("EI400H 事件积压超限。");
        _events.Enqueue(item);
    }

    internal void Picture(string deviceId, ulong frame, long ready, Mat source = null)
    {
        if (_stop.IsCancellationRequested) return;
        int station = _stations[deviceId];
        _archive?.Capture(station, frame, source, ready);
        Post(new(station, frame, ready * 1000d / Stopwatch.Frequency, null));
    }

    internal string OperationId(string deviceId) => _s.Cameras[_stations[deviceId]].OperationId;

    internal void Verdict(string deviceId, ulong frame, Operation step, VarPool result, int failures)
    {
        int station = _stations[deviceId];
        var row = _s.Cameras[station];
        if (failures != 0 || step?.Uuid != row.OperationId || step.State != OpState.Ok || result == null ||
            (step.Driver == "ONNX Segmentation" &&
             (result.Get("InspectionCompleted") is not true || result.Get("JudgmentApplied") is false)))
            throw new InvalidDataException($"工位 {station+1} 帧 {frame} 未完成有效判定。");
        bool ok = result.Get(row.ResultKey) switch
        {
            bool b => b,
            string str when string.Equals(str.Trim(), "OK", StringComparison.OrdinalIgnoreCase) => true,
            string str when string.Equals(str.Trim(), "NG", StringComparison.OrdinalIgnoreCase) => false,
            _ => throw new InvalidDataException($"工位 {station+1} 帧 {frame} 的 {row.ResultKey} 缺失或不是布尔值 / OK / NG。")
        };
        var size = step.Driver == PartDimensionsOp.Id ? PartSize.Read(result) : null;
        _archive?.Finish(station, frame, ok, size, result.Get("DefectCount") as int?, result.Get("Image") as Mat);
        Post(new(station, frame, Ei400Event.Now, ok, size));
    }

    private void Publish(string phase)
    {
        Ei400Decision[] recent = _tracker?.Unconfirmed is { } pending ? [.. _recent, pending] : _recent.ToArray();
        _runtime.PublishEi400(new(_board.Id, _board.Host, _s.Group, _s.Sort, phase, _version, _counts, _io,
            _tracker?.Good ?? 0, _tracker?.Rejected ?? 0, _tracker?.Pending ?? _reader?.Pending ?? 0, _tracker?.Awaiting,
            _tracker?.WorstMs ?? 0, recent, Error, DateTime.Now,
            _totalPollMs / Math.Max(1, _intervals), _maxPollMs, _archive?.Root, _archive?.Photos ?? 0,
            _archive?.PeakMiB ?? 0));
    }

    private void Fault(string text)
    {
        _error = _error == null ? text : _error + " " + text;
    }

    private void Run()
    {
        IEi400Card card = null;
        bool started = false;
        var token = _stop.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            if (_s.Sort || CaptureOnly) _archive = Ei400Archive.Open(_s, _directory, _writeRoot, false);
            using var poll = new Ei400PollWait(token, _s.Sort || CaptureOnly);
            card = _runtime.Ei400Factory(_board);
            _version = card.Version;
            if (_s.Sort) Ei400Card.Verify(card, _s);
            if (!CaptureOnly) _io = card.ReadIo();
            double begin = Ei400Event.Now;
            _counts = card.ReadCounts();
            token.ThrowIfCancellationRequested();
            if (_s.Sort)
            {
                _tracker = new(_s, _counts, begin);
                card.StartSort();
                started = true;
                _accepting = true;
            }
            else if (CaptureOnly)
            {
                _reader = new Ei400CaptureMonitor(_s, _counts, begin, _archive);
                _accepting = true;
            }
            string phase = _s.Sort ? "分选中" : CaptureOnly ? "原机控制 · 只读存图" : "只读";
            Publish(phase);
            _ready.TrySetResult();
            int diagnosticPeriod = _s.Sort ? 50 : 300;
            double previousStart = 0, nextUi = 0, nextIo = Ei400Event.Now + diagnosticPeriod;
            while (!token.IsCancellationRequested)
            {
                double start = Ei400Event.Now;
                if (previousStart > 0)
                {
                    double elapsed = start - previousStart;
                    _totalPollMs += elapsed;
                    _maxPollMs = Math.Max(_maxPollMs, elapsed);
                    _intervals++;
                }
                previousStart = start;
                _counts = card.ReadCounts();
                double end = Ei400Event.Now;
                if (_reader != null)
                {
                    _archive.Check();
                    while (_events.TryDequeue(out var frame))
                    {
                        Interlocked.Decrement(ref _backlog);
                        _reader.Accept(frame);
                    }
                    _reader.Observe(_counts, start, end);
                }
                if (_tracker != null)
                {
                    _archive?.Check();
                    while (_events.TryDequeue(out var item))
                    {
                        Interlocked.Decrement(ref _backlog);
                        _tracker.Accept(item);
                    }
                    long confirmed = _tracker.Confirmed;
                    _tracker.Observe(_counts, start, end);
                    if (confirmed != _tracker.Confirmed)
                    {
                        if (_recent.Count == 50) _recent.Dequeue();
                        _recent.Enqueue(_tracker.Last.Value);
                        _archive?.Confirm(_tracker.Last.Value);
                    }
                    token.ThrowIfCancellationRequested();
                    if (_tracker.Take(Ei400Event.Now) is { } decision)
                    {
                        token.ThrowIfCancellationRequested();
                        card.SelectOutlet(decision.Outlet);
                    }
                }
                // 等待收令期间让出带宽，避免诊断读数拖延收令确认。
                if (!CaptureOnly && end >= nextIo && _tracker?.Awaiting == null)
                {
                    _io = _s.Sort ? card.RefreshIo(_io, _counts.Encoder.Value) : card.ReadIo();
                    nextIo = end + diagnosticPeriod;
                }
                if (end >= nextUi)
                {
                    Publish(phase);
                    nextUi = end + 100;
                }
                int period = _s.Sort || CaptureOnly ? _s.PollMs : Math.Max(100, _s.PollMs);
                poll.Until(start + period);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Fault(ex.Message);
            if (_ready.Task.IsCompletedSuccessfully)
            {
                try { _abort(); }
                catch (Exception cancelError) { Fault("取消检测时出现异常。 " + cancelError.Message); }
            }
        }
        finally
        {
            _accepting = false;
            if (_reader != null && (_reader.HasPending || !_events.IsEmpty))
                Fault("停止只读存图时仍有未配齐的工件，请检查采图记录。原机未被操作。");
            if (started)
            {
                try { card.ClearSort(); }
                catch (Exception e) { Fault("停止分选未确认，需现场核实。 " + e.Message); }
                if (_tracker.Awaiting is long part)
                {
                    if (Error?.Contains("禁止重发") != true) Fault($"第 {part} 件收令未确认，禁止重发。");
                }
                else if (_tracker.Pending > 0 || !_events.IsEmpty)
                    Fault("停止时存在在途件，请核实并清盘。");
            }
            try { card?.Dispose(); }
            catch (Exception e) { Fault("关卡未确认。 " + e.Message); }
            try { _archive?.Dispose(); }
            catch (Exception e) { if (Error?.Contains(e.Message) != true) Fault("存图未完成。 " + e.Message); }
            Publish(Error == null ? "已停止" : "异常停止");
            if (Error != null) _ready.TrySetException(new InvalidOperationException(Error));
            else _ready.TrySetCanceled(token);
        }
    }
}

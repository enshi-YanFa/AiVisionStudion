using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using OpenCvSharp;

namespace AiVisionStudio.Services;

public sealed record Ei400ArchiveOptions
{
    public bool Enabled { get; set; }
    public bool CaptureOnly { get; set; }
    public string Directory { get; set; } = "./分选存图";
    public bool Original { get; set; } = true;
    public bool Marked { get; set; } = true;
    public int ReserveGB { get; set; } = 1;

    internal void Validate()
    {
        if (CaptureOnly && (!Enabled || !Original || Marked))
            throw new ArgumentException("只存图工程须开启原图，关闭结果图。");
        if (!Enabled) return;
        if (string.IsNullOrWhiteSpace(Directory) || !(Original || Marked))
            throw new ArgumentException("请选择存图目录，至少保留原图或结果图。");
        if (ReserveGB is < 0 or > 1000000) throw new ArgumentException("请检查存图预留空间。");
    }
}

internal sealed record Ei400SavedFrame(ulong Frame, string State, PartSize Size, int? Count, string Raw, string Marked);
internal sealed record Ei400SavedPart(Ei400Decision Decision, Ei400SavedFrame[] Photos, int UnknownMask = 0, bool CaptureOnly = false);

// 相机接收时冻结原始像素。各路串行匹配帧号，写盘与板卡轮询分离，收令后才写整件结果。
// 逐拍记录与整件记录以批次 + 件号关联。未完成的帧只有异常记录，不伪造判定或收令。
internal sealed class Ei400Archive : IDisposable
{
    private sealed class Shot(int station, long part, ulong frame, DateTimeOffset time, bool measure, bool captureOnly) : IDisposable
    {
        internal readonly int Station = station;
        internal readonly long Part = part;
        internal readonly ulong Frame = frame;
        internal readonly DateTimeOffset Time = time;
        internal readonly bool Measure = measure;
        internal bool Unknown;
        internal uint? Trigger, Found;
        internal bool Unpaired;
        internal Mat Raw, Marked;
        internal Task<(byte[] Source, byte[] Result)> Encoded;
        internal bool? Ok;
        internal PartSize Size;
        internal int? Count;
        internal long Bytes;
        internal string State => Unpaired ? "未配对" : captureOnly ? "仅存图" : Unknown ? "未识别" : Ok == null ? Measure ? "测量异常" : "异常" :
            Measure ? "测量成功" : Ok == true ? "OK" : "NG";
        internal bool Selected(Ei400Camera c) => captureOnly || (Unknown ? c.SaveUnknown :
            Ok == null ? c.SaveFault : Measure || Ok == true ? c.SaveOk : c.SaveNg);
        public void Dispose() { Raw?.Dispose(); Marked?.Dispose(); }
    }

    private readonly record struct Work(Shot Image, Ei400Decision? Decision, DateTimeOffset Received = default, int UnknownMask = 0);
    private readonly ConcurrentDictionary<long, Ei400SavedPart> _recent = new();
    private readonly object _gate = new();
    private readonly Queue<Shot>[] _pending;
    private readonly long[] _ordinals;
    private readonly bool[] _measure;
    private readonly Ei400Camera[] _rules;
    private readonly string _batch;
    private readonly Ei400ArchiveOptions _options;
    private readonly bool _offline;
    private readonly BlockingCollection<Work> _jobs = new(96);
    private readonly ConcurrentExclusiveSchedulerPair _encoders = new(TaskScheduler.Default,
        maxConcurrencyLevel: Math.Clamp(Environment.ProcessorCount / 3, 2, 4));
    private readonly Dictionary<long, Ei400SavedFrame[]> _saved = new();
    private readonly Task _writer;
    private readonly DriveInfo _drive;
    private readonly StreamWriter _shots, _parts;
    private StreamWriter _unclassified;
    private Exception _error;
    private bool _closing;
    private long _bytes, _written, _confirmed, _lastRecorded, _photos;
    internal double PeakMiB { get; private set; }
    private const long MaxBytes = 256L * 1024 * 1024;
    internal string Root { get; }
    internal long Written => Interlocked.Read(ref _written);
    internal long Confirmed => Interlocked.Read(ref _confirmed);
    internal long LastRecorded => Interlocked.Read(ref _lastRecorded);
    internal long Photos => Interlocked.Read(ref _photos);
    internal string Prefix(long part) => $"P{part:D9}_{_batch}";
    internal Ei400SavedPart Read(long part) => _recent.TryGetValue(part, out var saved) ? saved : null;

    internal static Ei400Archive Open(Ei400Settings settings, string project, string writeRoot, bool offline)
    {
        settings.Archive?.Validate();
        if (settings.Archive?.Enabled != true) return null;
        if (settings.Archive.CaptureOnly && (settings.Sort || settings.Cameras.Any(c => !c.SaveOriginal)))
            throw new ArgumentException("只存图须关闭分选，并保留每一路原图。");
        var paths = new OpContext { ProjectDir = project ?? "", WriteRoot = writeRoot };
        string batch = $"{DateTime.Now:yyyyMMdd-HHmmss-fff}_{Guid.NewGuid().ToString("N")[..8]}";
        using var pathRuntime = paths.DeviceRuntime;
        string path = paths.ResolveOutputPath(Path.Combine(settings.Archive.Directory, offline ? "离线" : "联机", batch));
        return new(settings, Path.GetFullPath(path), offline);
    }

    private Ei400Archive(Ei400Settings settings, string root, bool offline)
    {
        _options = settings.Archive with { };
        Root = root;
        _batch = Path.GetFileName(root);
        _offline = offline;
        _rules = settings.Cameras.Select(c => c with { }).ToArray();
        _measure = settings.Cameras.Select(c => c.ResultKey == "Measured").ToArray();
        _ordinals = new long[_measure.Length];
        _pending = _measure.Select(_ => new Queue<Shot>()).ToArray();
        _drive = new DriveInfo(Path.GetPathRoot(root));
        CheckSpace();
        Directory.CreateDirectory(Root);
        try
        {
            for (int i = 0; i < _rules.Length; i++)
            {
                var c = _rules[i];
                void Folder(string label) => Directory.CreateDirectory(Path.Combine(Root, $"CCD{i + 1}", label));
                if (_options.CaptureOnly) { Folder("仅存图"); continue; }
                if (!(_options.Original && c.SaveOriginal || _options.Marked && c.SaveMarked)) continue;
                if (c.SaveOk) Folder(_measure[i] ? "测量成功" : "OK");
                if (c.SaveNg && !_measure[i]) Folder("NG");
                if (c.SaveUnknown) Folder("未识别");
            }
            if (_options.CaptureOnly)
            {
                _shots = Create("采图记录.csv");
                _parts = Create("采图索引.csv");
                _shots.WriteLine("采集时间,件号,相机,帧号,原图,板卡来料计数,板卡触发计数,配对状态");
                _parts.WriteLine("件号,公共前缀," + string.Join(",", Enumerable.Range(1, _rules.Length).Select(k => $"CCD{k}帧号,CCD{k}原图")));
            }
            else
            {
                _shots = Create("逐拍结果.csv");
                _parts = Create("分选结果.csv");
                _shots.WriteLine("采集时间,件号,相机,帧号,用途,本路结果,缺陷数,尺寸工位,长px,宽px,长mm,宽mm,原图,结果图");
                var names = Enumerable.Range(1, _measure.Length).Select(k => $"CCD{k},帧号{k}");
                _parts.WriteLine($"确认时间,件号,分选,NG工位,逻辑出口,收令累计,尺寸工位,长px,宽px,长mm,宽mm,{string.Join(",", names)}");
            }
            _writer = Task.Factory.StartNew(Write, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch { _shots?.Dispose(); _parts?.Dispose(); throw; }

    }

    private StreamWriter Create(string name) => new(new FileStream(Path.Combine(Root, name),
        FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(true)) { AutoFlush = true };

    private void CheckSpace()
    {
        if (_options.ReserveGB > 0 && _drive.AvailableFreeSpace < _options.ReserveGB * (1L << 30))
            throw new IOException($"存图盘可用空间不足 {_options.ReserveGB} GB，已停止接收新图。");
    }

    internal void Check()
    {
        if (Volatile.Read(ref _error) is { } error)
            throw new IOException("EI400H 存图失败：" + error.Message, error);
    }

    private Mat Copy(Shot shot, Mat image)
    {
        if (image == null || image.Empty()) throw new InvalidDataException($"CCD{shot.Station + 1} 帧 {shot.Frame} 缺少存档图像。");
        long bytes = checked(image.Total() * image.ElemSize());
        if (Interlocked.Read(ref _bytes) + bytes > MaxBytes) throw new IOException("存图内存积压超过 256 MB，未覆盖旧帧。");
        var copy = image.Clone();
        shot.Bytes += bytes;
        PeakMiB = Math.Max(PeakMiB, Interlocked.Add(ref _bytes, bytes) / 1048576d);
        return copy;
    }

    internal void Capture(int station, ulong frame, Mat source, long? ready = null)
    {
        var now = DateTimeOffset.Now;
        if (ready.HasValue) now -= Stopwatch.GetElapsedTime(ready.Value);
        lock (_gate)
        {
            if (_closing) return;
            Check();
            var shot = new Shot(station, ++_ordinals[station], frame, now, _measure[station], _options.CaptureOnly);
            if (_options.Original && _rules[station].SaveOriginal) shot.Raw = Copy(shot, source);
            _pending[station].Enqueue(shot);
            if (_options.CaptureOnly && _offline) Submit(shot);
        }
    }

    internal void Pair(int station, long part, ulong frame, uint trigger, uint found)
    {
        lock (_gate)
        {
            Check();
            if (!_options.CaptureOnly || _offline || _closing || !_pending[station].TryPeek(out var shot) ||
                shot.Frame != frame || shot.Part != part)
                throw new InvalidDataException($"CCD{station + 1} 存图顺序与板卡触发不符。");
            shot.Trigger = trigger;
            shot.Found = found;
            Submit(shot);
        }
    }

    internal void Finish(int station, ulong frame, bool ok, PartSize size, int? count, Mat marked)
        => Complete(station, frame, ok, size, count, marked);

    internal void Unrecognized(int station, ulong frame, Mat marked)
    {
        if (!_offline || _options.CaptureOnly) throw new InvalidOperationException("未识别示例仅用于离线检测回放。");
        Complete(station, frame, null, null, null, marked);
    }

    private void Complete(int station, ulong frame, bool? ok, PartSize size, int? count, Mat marked)
    {
        lock (_gate)
        {
            if (_closing) return;
            Check();
            if (!_pending[station].TryPeek(out var shot) || shot.Frame != frame || (ok.HasValue && shot.Measure != (size != null)))
                throw new InvalidDataException($"CCD{station + 1} 存图帧号或用途不匹配。");
            var rule = _rules[station];
            shot.Ok = ok;
            shot.Unknown = !ok.HasValue;
            shot.Size = size;
            shot.Count = count;
            if (shot.Selected(rule) && _options.Marked && rule.SaveMarked) shot.Marked = Copy(shot, marked);
            Submit(shot);
        }
    }

    private void Submit(Shot shot)
    {
        Encode(shot);
        if (!_jobs.TryAdd(new(shot, null))) throw new IOException("存图队列已满，未覆盖旧帧。");
        _pending[shot.Station].Dequeue();
    }

    internal void RecordUnknown(Ei400Decision d, int mask)
    {
        if (!_offline || _options.CaptureOnly || mask <= 0 || d.CommandCount != null || d.Outlet != 0)
            throw new InvalidOperationException("仅记录离线未识别件，不允许分选收令。");
        Check();
        if (!_jobs.TryAdd(new(null, d, DateTimeOffset.Now, mask))) throw new IOException("未识别记录积压超限。");
    }

    internal void Confirm(Ei400Decision decision)
    {
        Check();
        if (!_jobs.TryAdd(new(null, decision, DateTimeOffset.Now))) throw new IOException("分选记录积压超限。");
    }

    private void Release(Shot shot)
    {
        if (shot == null) return;
        shot.Dispose();
        Interlocked.Add(ref _bytes, -shot.Bytes);
    }

    // PNG 编码耗时远高于记账。编码任务共享有限并发数，写线程按入队顺序等结果。
    // 即使磁盘已失败，仍等所有已提交的编码完成，再释放它们各自引用的 Mat。
    private void Encode(Shot shot)
    {
        if (!shot.Selected(_rules[shot.Station]))
        {
            shot.Encoded ??= Task.FromResult<(byte[], byte[])>((null, null));
            return;
        }
        shot.Encoded ??= Task.Factory.StartNew(() => (
            shot.Raw?.ImEncode(".png", new ImageEncodingParam(ImwriteFlags.PngCompression, 1)),
            shot.Marked?.ImEncode(".jpg", new ImageEncodingParam(ImwriteFlags.JpegQuality, 95))),
            CancellationToken.None, TaskCreationOptions.DenyChildAttach, _encoders.ConcurrentScheduler);
    }

    private void Write()
    {
        foreach (var job in _jobs.GetConsumingEnumerable())
        {
            try
            {
                var encoded = job.Image?.Encoded.GetAwaiter().GetResult();
                if (_error != null) continue;
                if ((Written % 50) == 0) CheckSpace();
                if (job.Image is { } shot) WriteShot(shot, encoded.Value.Source, encoded.Value.Result);
                else WriteDecision(job.Decision.Value, job.Received, job.UnknownMask);
            }
            catch (Exception ex) { Interlocked.CompareExchange(ref _error, ex, null); }
            finally { Release(job.Image); }
        }
    }

    private void WriteShot(Shot shot, byte[] source, byte[] result)
    {
        string lane = $"CCD{shot.Station + 1}";
        string folder = Path.Combine(lane, shot.State);
        if (source != null || result != null) Directory.CreateDirectory(Path.Combine(Root, folder));
        // 所有相机共享件号、批次。相机帧号只放在后缀，不承担跨相机配对。
        string stem = shot.Unpaired ? $"未配对_{_batch}_{lane}_F{shot.Frame}_{shot.Part}" :
            $"{Prefix(shot.Part)}_{lane}_{shot.State}_F{shot.Frame}";
        string Save(byte[] bytes, string suffix)
        {
            if (bytes == null) return "";
            string relative = Path.Combine(folder, $"{stem}_{suffix}");
            using var output = new FileStream(Path.Combine(Root, relative), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            output.Write(bytes);
            return relative;
        }
        string raw = Save(source, "原图.png"), marked = Save(result, "结果.jpg");
        if (_options.CaptureOnly)
        {
            string part = shot.Unpaired ? "" : shot.Part.ToString();
            _shots.WriteLine($"{shot.Time:O},{part},{lane},{shot.Frame},{raw},{shot.Found},{shot.Trigger},{(shot.Unpaired ? "未配对" : _offline ? "离线" : "触发匹配")}");
        }
        else
        {
            string dims = string.Join(",", Ei400Report.SizeFields(shot.Station, shot.Size));
            _shots.WriteLine($"{shot.Time:O},{shot.Part},{lane},{shot.Frame},{(shot.Measure ? "长宽" : "外观")},{shot.State},{shot.Count},{dims},{raw},{marked}");
        }
        if (shot.Ok != null || shot.Unknown || (_options.CaptureOnly && !shot.Unpaired))
        {
            if (!_saved.TryGetValue(shot.Part, out var rows))
            {
                if (_options.CaptureOnly && _saved.Count >= 1000)
                    throw new InvalidDataException("只存图存在过多未配齐的组，请检查各路触发。");
                _saved.Add(shot.Part, rows = new Ei400SavedFrame[_pending.Length]);
            }
            if (rows[shot.Station] != null) throw new InvalidDataException("存档出现重复工位帧。");
            rows[shot.Station] = new(shot.Frame, shot.State, shot.Size, shot.Count,
                raw == "" ? null : Path.Combine(Root, raw), marked == "" ? null : Path.Combine(Root, marked));
            if (_options.CaptureOnly && rows.All(r => r != null))
            {
                _saved.Remove(shot.Part);
                var links = rows.Select(r => $"{r.Frame},{Path.GetRelativePath(Root, r.Raw)}");
                _parts.WriteLine($"{shot.Part},{Prefix(shot.Part)},{string.Join(",", links)}");
                Remember(new(new(shot.Part, false, 0, 0, 0, rows.Select(r => r.Frame).ToArray(), null, false), rows, CaptureOnly: true));
            }
        }
        if (source != null || result != null) Interlocked.Increment(ref _photos);
        Interlocked.Increment(ref _written);
    }

    private void WriteDecision(Ei400Decision d, DateTimeOffset received, int unknownMask)
    {
        if (_options.CaptureOnly || d.CommandCount.HasValue != (unknownMask == 0) ||
            !_saved.Remove(d.Part, out var rows) || rows.Length != d.Frames.Length)
            throw new InvalidDataException($"第 {d.Part} 件收令或存图记录不完整。");
        var states = new string[rows.Length];
        for (int k = 0; k < rows.Length; k++)
        {
            string expected = (unknownMask & (1 << k)) != 0 ? "未识别" :
                k == d.SizeStation ? "测量成功" : (d.NgMask & (1 << k)) != 0 ? "NG" : "OK";
            if (rows[k] is not { } r || r.Frame != d.Frames[k] || r.State != expected || r.Size != (k == d.SizeStation ? d.Size : null))
                throw new InvalidDataException($"第 {d.Part} 件 CCD{k + 1} 存档与分选结果不一致。");
            states[k] = $"{r.State},{r.Frame}";
        }
        string dims = string.Join(",", Ei400Report.SizeFields(d.SizeStation, d.Size));
        if (unknownMask != 0)
        {
            if (_unclassified == null)
            {
                _unclassified = Create("未识别.csv");
                var columns = Enumerable.Range(1, rows.Length).Select(k => $"CCD{k},帧号{k}");
                _unclassified.WriteLine($"记录时间,件号,未识别工位,公共前缀,尺寸工位,长px,宽px,长mm,宽mm,{string.Join(",", columns)}");
            }
            var missing = Enumerable.Range(0, rows.Length).Where(k => (unknownMask & (1 << k)) != 0).Select(k => $"CCD{k + 1}");
            _unclassified.WriteLine($"{received:O},{d.Part},{string.Join("、", missing)},{Prefix(d.Part)},{dims},{string.Join(",", states)}");
        }
        else
        {
            _parts.WriteLine($"{received:O},{d.Part},{(d.Ok ? "OK" : "NG")},{d.NgStations},{d.Outlet},{d.CommandCount},{dims},{string.Join(",", states)}");
            Interlocked.Increment(ref _confirmed);
        }
        Remember(new(d, rows, unknownMask));
    }

    private void Remember(Ei400SavedPart item)
    {
        long part = item.Decision.Part;
        if (_offline)
        {
            _recent[part] = item;
            _recent.TryRemove(part - 52, out _);
        }
        Interlocked.Exchange(ref _lastRecorded, part);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closing) return;
            _closing = true;
            foreach (var lane in _pending)
                while (lane.TryDequeue(out var shot))
                {
                    if (_options.CaptureOnly && !_offline && !shot.Trigger.HasValue) shot.Unpaired = true;
                    Encode(shot);
                    _jobs.Add(new(shot, null));
                }
            _encoders.Complete();
            _jobs.CompleteAdding();
        }
        try { _writer.GetAwaiter().GetResult(); }
        finally
        {
            _jobs.Dispose();
            try { _shots.Dispose(); }
            finally
            {
                try { _parts.Dispose(); }
                finally { _unclassified?.Dispose(); }
            }
        }
        Check();
    }
}

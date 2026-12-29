using System.Diagnostics;

namespace AiVisionStudio.Services;

public sealed partial class DeviceRuntime
{
    // Shared by the main engine and its parallel workers. No image or output pools are retained.
    internal RunHealth RunHealth { get; set; }
}

internal sealed class RunHealth(string program, bool triggered)
{
    internal const int Capacity = 256;
    private readonly object _gate = new();
    private readonly Timings _completed = new(), _archive2D = new(), _archive3D = new(), _waitIntervals = new();
    private long _lastPoll, _idlePolls;
    private readonly long _started = Stopwatch.GetTimestamp();
    private long _stopped, _active, _errors, _images, _bytes;
    private string _lastError, _directory;
    private bool _multipleDirectories;
    private bool _direct, _tracedArchive;
    private ProductionArchive.CapacityUsage _capacity;
    private Timer _sampler;
    private int _sampling;
    private ProcessResources _initial, _current, _peak;
    private long? _available;

    internal string SpaceAlert
    {
        get
        {
            long? available;
            ProductionArchive.CapacityUsage capacity;
            bool traced;
            lock (_gate)
            {
                if (_multipleDirectories) return "";
                available = _available;
                capacity = _capacity;
                traced = _tracedArchive;
            }
            string rotation = traced && capacity?.Rotated == true ? "存图已轮转，同码复检请核对历史图片" : "";
            if (available is not long bytes) return rotation;
            var settings = StudioSettings.Current;
            int threshold = Math.Max(settings.ArchiveWarningGiB, settings.ArchiveReserveGiB);
            if (threshold > 0 && bytes <= ((long)threshold << 30))
                return $"存图盘仅余 {bytes / 1073741824d:F1} GiB";
            return DiskBeforeQuota(capacity, bytes, (long)settings.ArchiveReserveGiB << 30)
                ? "存图盘可用空间不足以达到轮转上限" : rotation;
        }
    }

    internal static bool DiskBeforeQuota(ProductionArchive.CapacityUsage capacity, long available, long reserve)
        => capacity is { Indexing: false } && Math.Max(0, available - reserve) < capacity.Limit - capacity.Bytes;

    internal readonly record struct Timing(long Samples, double LastMs, double P95Ms, double MaxMs);

    // 仅在 _gate 内访问。长时间运行只保留定长数组，不记录单件路径和编码。
    private sealed class Timings
    {
        private readonly double[] _values = new double[Capacity];
        private long _count;
        private double _last, _maximum;

        public void Add(double ms)
        {
            _values[_count++ % Capacity] = _last = ms;
            _maximum = Math.Max(_maximum, ms);
        }

        public Timing Read() => new(_count, _last, Percentile95(_values, _count), _maximum);
    }

    private static double Percentile95(double[] values, long count)
    {
        if (count == 0) return 0;
        var times = values.AsSpan(0, (int)Math.Min(count, Capacity)).ToArray();
        Array.Sort(times);
        return times[(int)Math.Ceiling(times.Length * .95) - 1];
    }

    internal sealed record Reading(string Program, bool Triggered, TimeSpan Duration, bool Running,
        TimeSpan? Active, long Runs, long Errors, string LastError, double LastMs, double MaxMs, double P95Ms,
        long Images, long Bytes, string Directory, bool MultipleDirectories, long? Available,
        ProcessResources Initial, ProcessResources Current, ProcessResources Peak, ProductionArchive.CapacityUsage Capacity,
        long IdlePolls, Timing WaitIntervals, Timing Archive2D, Timing Archive3D);

    internal void StartSampling()
    {
        lock (_gate)
            if (_stopped == 0)
                _sampler ??= new Timer(_ => Sample(), null, TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }

    // Never block inspection, teardown or the dispatcher on a performance counter or network drive.
    internal void Sample()
    {
        if (Interlocked.Exchange(ref _sampling, 1) != 0) return;
        try
        {
            string directory;
            bool direct;
            lock (_gate)
            {
                if (_stopped != 0) return;
                directory = _multipleDirectories ? null : _directory;
                direct = _direct;
            }
            var current = ProcessResources.Read();
            var capacity = ProductionArchive.ReadCapacity(directory, direct);
            long? available = ProductionArchive.TryGetAvailableBytes(directory, out long bytes) ? bytes : null;
            lock (_gate)
            {
                if (_stopped != 0) return;
                _available = available;
                if (directory != null) _capacity = capacity;
                _current = current;
                if (current == null) return;
                _initial ??= current;
                _peak = _peak == null ? current : new ProcessResources(
                    Math.Max(_peak.PrivateBytes, current.PrivateBytes), Math.Max(_peak.WorkingSet, current.WorkingSet),
                    Math.Max(_peak.Handles, current.Handles), Math.Max(_peak.Threads, current.Threads),
                    current.GpuBytes is long gpu ? Math.Max(_peak.GpuBytes ?? 0, gpu) : _peak.GpuBytes,
                    Math.Max(_peak.ManagedBytes, current.ManagedBytes));
            }
        }
        catch (Exception ex) { Trace.TraceWarning("运行监控采样失败：" + ex.Message); }
        finally { Volatile.Write(ref _sampling, 0); }
    }

    internal void StartFrame()
    {
        lock (_gate)
        {
            _lastPoll = 0;
            _active = Stopwatch.GetTimestamp();
        }
    }

    internal void RecordIdlePoll()
    {
        lock (_gate)
        {
            if (_stopped != 0) return;
            long now = Stopwatch.GetTimestamp();
            if (_lastPoll != 0) _waitIntervals.Add(Stopwatch.GetElapsedTime(_lastPoll, now).TotalMilliseconds);
            _lastPoll = now;
            _idlePolls++;
        }
    }

    internal void EndFrame(string error, bool interrupted)
    {
        lock (_gate)
        {
            long start = _active;
            _active = 0;
            if (interrupted) { _lastPoll = 0; return; }
            if (!string.IsNullOrEmpty(error))
            {
                _lastPoll = 0;
                _errors++;
                _lastError = $"{DateTime.Now:HH:mm:ss}  " + (error.Length > 1000 ? error[..1000] + "…" : error);
                return;
            }
            if (start == 0) return; // Idle polls and held triggers do not represent completed inspections.
            _completed.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    }

    internal void RecordArchive(string directory, long bytes, bool direct = false, bool traced = false,
        string mode = null, double elapsedMs = 0)
    {
        var capacity = ProductionArchive.ReadCapacity(directory, direct);
        lock (_gate)
        {
            if (_directory == null) _direct = direct;
            _tracedArchive |= traced;
            _directory ??= directory;
            _multipleDirectories |= _direct != direct || !string.Equals(_directory, directory, StringComparison.OrdinalIgnoreCase);
            _capacity = capacity;
            if (mode == "2D") _archive2D.Add(elapsedMs);
            if (mode == "3D") _archive3D.Add(elapsedMs);
            _images++;
            _bytes += bytes;
        }
    }

    internal void Stop()
    {
        lock (_gate)
        {
            _active = 0;
            _stopped = Stopwatch.GetTimestamp();
            _sampler?.Dispose();
            _sampler = null;
        }
    }

    internal Reading Snapshot()
    {
        lock (_gate)
        {
            var completed = _completed.Read();
            return new(program, triggered, Stopwatch.GetElapsedTime(_started, _stopped == 0 ? Stopwatch.GetTimestamp() : _stopped),
                _stopped == 0, _active == 0 ? null : Stopwatch.GetElapsedTime(_active), completed.Samples, _errors, _lastError,
                completed.LastMs, completed.MaxMs, completed.P95Ms, _images, _bytes, _directory, _multipleDirectories,
                _multipleDirectories ? null : _available, _initial, _current, _peak, _multipleDirectories ? null : _capacity,
                _idlePolls, _waitIntervals.Read(), _archive2D.Read(), _archive3D.Read());
        }
    }
}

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
    private readonly double[] _recent = new double[Capacity];
    private readonly long _started = Stopwatch.GetTimestamp();
    private long _stopped, _active, _runs, _errors, _images, _bytes;
    private double _last, _maximum;
    private string _lastError, _directory;
    private bool _multipleDirectories;
    private bool _direct;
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
            lock (_gate) available = _multipleDirectories ? null : _available;
            var settings = StudioSettings.Current;
            int threshold = Math.Max(settings.ArchiveWarningGiB, settings.ArchiveReserveGiB);
            return threshold > 0 && available is long bytes && bytes <= ((long)threshold << 30)
                ? $"存图盘仅余 {bytes / 1073741824d:F1} GiB" : "";
        }
    }

    internal sealed record Reading(string Program, bool Triggered, TimeSpan Duration, bool Running,
        TimeSpan? Active, long Runs, long Errors, string LastError, double LastMs, double MaxMs, double P95Ms,
        long Images, long Bytes, string Directory, bool MultipleDirectories, long? Available,
        ProcessResources Initial, ProcessResources Current, ProcessResources Peak, ProductionArchive.CapacityUsage Capacity);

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
                    current.GpuBytes is long gpu ? Math.Max(_peak.GpuBytes ?? 0, gpu) : _peak.GpuBytes);
            }
        }
        catch (Exception ex) { Trace.TraceWarning("运行监控采样失败：" + ex.Message); }
        finally { Volatile.Write(ref _sampling, 0); }
    }

    internal void StartFrame()
    {
        lock (_gate) _active = Stopwatch.GetTimestamp();
    }

    internal void EndFrame(string error, bool interrupted)
    {
        lock (_gate)
        {
            long start = _active;
            _active = 0;
            if (interrupted) return;
            if (!string.IsNullOrEmpty(error))
            {
                _errors++;
                _lastError = $"{DateTime.Now:HH:mm:ss}  " + (error.Length > 1000 ? error[..1000] + "…" : error);
                return;
            }
            if (start == 0) return; // Idle polls and held triggers do not represent completed inspections.
            _last = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            _maximum = Math.Max(_maximum, _last);
            _recent[_runs++ % Capacity] = _last;
        }
    }

    internal void RecordArchive(string directory, long bytes, bool direct = false)
    {
        var capacity = ProductionArchive.ReadCapacity(directory, direct);
        lock (_gate)
        {
            if (_directory == null) _direct = direct;
            _directory ??= directory;
            _multipleDirectories |= _direct != direct || !string.Equals(_directory, directory, StringComparison.OrdinalIgnoreCase);
            _capacity = capacity;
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
            var times = _recent.AsSpan(0, (int)Math.Min(_runs, Capacity)).ToArray();
            Array.Sort(times);
            double p95 = times.Length == 0 ? 0 : times[(int)Math.Ceiling(times.Length * .95) - 1];
            return new(program, triggered, Stopwatch.GetElapsedTime(_started, _stopped == 0 ? Stopwatch.GetTimestamp() : _stopped),
                _stopped == 0, _active == 0 ? null : Stopwatch.GetElapsedTime(_active), _runs, _errors, _lastError,
                _last, _maximum, p95, _images, _bytes, _directory, _multipleDirectories,
                _multipleDirectories ? null : _available, _initial, _current, _peak, _multipleDirectories ? null : _capacity);
        }
    }
}

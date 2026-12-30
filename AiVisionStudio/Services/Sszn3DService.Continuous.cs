using System.Collections.Concurrent;
using System.IO;

namespace AiVisionStudio.Services;

public static partial class Sszn3DService
{
    // The controller connection and reversible batch settings can span several
    // inspections. Each shot gets its own receiver and one software trigger.
    internal sealed class CaptureSeries : IDisposable
    {
        private readonly object _gate = new();
        private readonly DeviceProfile _device;
        private readonly Func<ISsznContinuousSession> _create;
        private ISsznContinuousSession _session;
        private bool _disposed;

        internal bool IsConnected
        {
            get { lock (_gate) return _session != null && _session is not ISsznParameterSession { ConnectionFailure: not null }; }
        }

        internal CaptureSeries(DeviceProfile profile, string directory, Func<ISsznContinuousSession> create = null)
        {
            _device = profile.Copy();
            _create = create ?? (() => CreateSession(_device, directory));
        }

        internal Task PrepareAsync(CancellationToken token) => WithDeviceAsync(_device, p =>
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_session != null) return true;
                if (p.SsznBatchStartMode != "软触发") throw new InvalidOperationException("仅支持软件触发批次预连接");
                var session = _create();
                try
                {
                    if (session.TryConnect(p) is { } error) throw new IOException(error);
                    token.ThrowIfCancellationRequested();
                    session.Prepare();
                    token.ThrowIfCancellationRequested();
                    _session = session;
                    return true;
                }
                catch { session.Dispose(); throw; }
            }
        }, () => false, token);

        internal Task<DeviceFrame> CaptureAsync(DeviceProfile profile, CancellationToken token, bool onCaptureWorker = false)
            => WithDeviceAsync(profile, p =>
            {
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    try
                    {
                        if (_session == null || p.Id != _device.Id || p.Host != _device.Host ||
                            p.SsznDeviceId != _device.SsznDeviceId || p.SsznHead != _device.SsznHead ||
                            p.SsznUseEncoder != _device.SsznUseEncoder || p.SsznMaxPoints != _device.SsznMaxPoints ||
                            p.SsznScanRows != _device.SsznScanRows ||
                            p.SsznSdkPath != _device.SsznSdkPath || p.SsznBatchStartMode != "软触发")
                            throw new InvalidOperationException("深视会话或配置已变化，请重新启动连续运行");
                        var frame = AcquireCore(p, null, token, _session);
                        if (frame.IsCanceled || frame.FailureMessage != null) Dispose();
                        return frame;
                    }
                    catch { Dispose(); throw; }
                }
            }, DeviceFrame.Canceled, token, onCaptureWorker: onCaptureWorker);

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _session?.Dispose();
                _session = null;
            }
        }
    }
}

public sealed partial class DeviceRuntime
{
    private readonly ConcurrentDictionary<string, Sszn3DService.CaptureSeries> _series = new();

    internal async Task PrepareSsznAsync(DeviceProfile profile, string directory, CancellationToken token)
    {
        var series = _series.GetOrAdd(profile.Id, _ => new Sszn3DService.CaptureSeries(profile, directory));
        await series.PrepareAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }

    internal Sszn3DService.CaptureSeries SsznSeries(string id) => _series.GetValueOrDefault(id);

    private void EndSsznSeries()
    {
        List<Exception> failures = [];
        foreach (var id in _series.Keys)
            if (_series.TryRemove(id, out var series))
                try { series.Dispose(); }
                catch (Exception error) { failures.Add(error); }
        if (failures.Count > 0) throw new AggregateException("深视恢复或断开失败", failures);
    }
}

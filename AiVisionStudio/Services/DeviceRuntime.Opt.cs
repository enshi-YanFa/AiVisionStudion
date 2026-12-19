using System.Collections.Concurrent;

namespace AiVisionStudio.Services;

public sealed partial class DeviceRuntime
{
    private readonly ConcurrentDictionary<string, OptCameraSession> _optCameras = new();
    private readonly ConcurrentDictionary<string, OptCameraStatus> _optStatus = new();
    internal event Action<string> OptCleanupWarning;

    internal OptCameraSession OptCamera(DeviceProfile device) =>
        _optCameras.GetOrAdd(device.Id, id => new OptCameraSession
        {
            Status = _optStatus.GetOrAdd(id, _ => new OptCameraStatus()),
            Warning = message => OptCleanupWarning?.Invoke(message)
        });

    internal (string State, string Detail) OptStatus(DeviceProfile profile)
    {
        if (!profile.Enabled) return ("已禁用", "");
        if (!_optStatus.TryGetValue(profile.Id, out var status) || status.Profile is not { } current ||
            !SameAreaCamera(current, profile)) return ("未连接", "");
        double total = status.GigE ? _optStatus.Values.Where(s => s.Adapter == status.Adapter).Sum(s => s.Mbps) : 0;
        return (status.DisplayState, status.Describe(total));
    }

    internal (string Summary, string Details) OptSummary()
    {
        var rows = _optStatus.Values.Where(s => s.Profile != null && s.DisplayState != "未连接").ToArray();
        if (rows.Length == 0) return ("", "");
        var summary = "OPT · " + string.Join("  ", rows.GroupBy(s => s.DisplayState).Select(g => $"{g.Key} {g.Count()}"));
        var details = rows.Select(s => $"{s.Profile.Name} · {s.DisplayState}\n{OptStatus(s.Profile).Detail}");
        return (summary, string.Join("\n\n", details));
    }

    // 不在 SDK 回调中重连。由连续运行循环在等待指令或一轮检测结束时接管。
    internal bool CheckOptInterrupts(IReadOnlySet<string> activeIds)
    {
        bool interrupted = false;
        foreach (var (id, camera) in _optCameras)
        {
            if (!activeIds.Contains(id)) continue;
            var status = camera.Status;
            if (status.Link?.Offline != true || status.Profile is not { } device) continue;
            _disconnects.TryAdd(id, $"{device.Name} 奥普特相机离线");
            interrupted = true;
        }
        return interrupted;
    }

    internal Task<bool> ConnectAreaCameraAsync(DeviceProfile device, CancellationToken token)
    {
        if (device.Protocol != DeviceProfile.OptProtocol)
            return ConnectHikCameraAsync(device, token);

        var snapshot = device.Copy();
        snapshot.Validate();
        if (!snapshot.Enabled) throw new InvalidOperationException("设备已禁用");
        return Task.Run(() => OptCamera(snapshot).Connect(snapshot, token));
    }

    private bool IsOptCameraConnected(DeviceProfile device) =>
        _optCameras.TryGetValue(device.Id, out var camera) &&
        camera.Connection is { } connected && SameAreaCamera(connected, device);

    private string CloseOptCamera(string id)
    {
        if (!_optCameras.TryGetValue(id, out var camera)) return null;
        camera.Dispose();
        _optCameras.TryRemove(new KeyValuePair<string, OptCameraSession>(id, camera));
        return camera.CleanupError;
    }

    // 单次/循环运行结束后停流。只有显式连接或启动预连接的相机保留句柄。
    private void FinishOptCaptures()
    {
        foreach (var (id, camera) in _optCameras)
            if (camera.Connection == null) CloseOptCamera(id);
            else camera.StopStream();
    }

    private void ReconcileOptCameras(IReadOnlyDictionary<string, DeviceProfile> devices)
    {
        foreach (var (id, camera) in _optCameras)
            if (camera.Connection is not { } previous || !devices.TryGetValue(id, out var current) ||
                !SameAreaConfiguration(previous, current))
                CloseOptCamera(id);
        foreach (var (id, status) in _optStatus)
            if (status.Profile is not { } old || !devices.TryGetValue(id, out var current) || !SameAreaConfiguration(old, current))
                _optStatus.TryRemove(id, out _);
            else status.Profile = current;
    }
}

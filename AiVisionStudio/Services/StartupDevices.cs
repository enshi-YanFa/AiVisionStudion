using System.IO;
using System.Windows.Input;
using AiVisionStudio.Algorithm;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public partial class MainViewModel
{
    private CancellationTokenSource _startupConnection;
    public bool IsConnectingDevices => _startupConnection != null;

    internal void ReportStartupError(string message)
    {
        Status = message;
        Log(message, true);
    }

    private static bool CanPreconnect(DeviceProfile d) => d.Enabled && d.Protocol is
        "海康 MVS" or DeviceProfile.OptProtocol or "深视3D" or "Modbus TCP" or "TCP 客户端" or "TCP 服务器" or
        "Modbus TCP 服务器" or "Modbus RTU 从站";

    internal Task ConnectStartupDevicesAsync() => !CanEdit || UseNativeKernel ? Task.CompletedTask :
        ConnectIdleAsync(ReadDevices().Where(CanPreconnect).ToArray(), false);

    internal Task ReconnectIdleDevicesAsync() => !CanEdit || IsExecutionPaused || UseNativeKernel ? Task.CompletedTask :
        ConnectIdleAsync(DeviceRuntime.OfflineDevices(), true);

    // 登录时网卡、相机和控制器可能尚未就绪。各设备独立重试，不进入检测或写寄存器。
    private async Task ConnectIdleAsync(DeviceProfile[] devices, bool reconnect)
    {
        if (devices.Length == 0) return;
        using var stop = new CancellationTokenSource();
        var directory = ProjectDirectory;
        _startupConnection = stop;
        try
        {
            NotifyConnectionState();
            Status = reconnect ? "正在重连：" + string.Join("、", devices.Select(d => d.Name))
                : $"正在连接 {devices.Length} 台设备，可点击停止取消";
            var results = await Task.WhenAll(devices.Select(d => ConnectWithRetryAsync(d, directory, stop.Token, reconnect ? 1 : 4)));
            if (stop.IsCancellationRequested)
                foreach (var device in devices) DeviceRuntime.ForgetConnection(device.Id);
            var offline = devices.Where((_, index) => !results[index]).Select(d => d.Name).ToArray();
            Status = stop.IsCancellationRequested ? "已停止自动连接" :
                offline.Length == 0 ? reconnect ? "设备已重新连接，等待手动启动检测" : $"设备已就绪（{devices.Length} 台），等待启动检测" :
                $"设备就绪 {devices.Length - offline.Length}/{devices.Length}，未连接：{string.Join("、", offline)}，详情见日志";
            Log(Status, offline.Length != 0);
        }
        finally
        {
            _startupConnection = null;
            NotifyConnectionState();
            if (_disposeRequested) DisposeIdleResources();
        }
    }

    private void NotifyConnectionState()
    {
        OnPropertyChanged(nameof(IsConnectingDevices));
        OnPropertyChanged(nameof(CanEdit));
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task<bool> ConnectWithRetryAsync(DeviceProfile device, string directory, CancellationToken token, int attempts)
    {
        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                if (attempt > 1) await Task.Delay(2000, token);
                await Task.Run(() => DeviceRuntime.ConnectForStartupAsync(device, directory, token), token);
                token.ThrowIfCancellationRequested();
                Log($"{device.Name} 自动连接成功（第 {attempt} 次）");
                return true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
            catch (Exception ex)
            {
                Log($"自动连接失败（{attempt}/{attempts}）{DeviceDiagnostics.Describe(device, ex)} 原因：{ex.Message}", true);
                if (ex is ArgumentException or FileNotFoundException or NotSupportedException ||
                    ex.GetBaseException() is DllNotFoundException or BadImageFormatException)
                {
                    DeviceRuntime.ForgetConnection(device.Id);
                    break;
                }
                DeviceRuntime.WatchConnection(device);
                if (attempt < attempts) Status = $"{device.Name} 尚未就绪，正在重试（{attempt + 1}/{attempts}）";
            }
        }
        return false;
    }

    private async Task<bool> PrepareInspectionDevicesAsync(IReadOnlyList<DeviceProfile> devices, CancellationToken token)
    {
        // 只核验静态引用。绑定到运行结果的参数由对应算子在实际执行时解析。
        foreach (var (program, op, scope) in StaticRunPaths())
        {
            var p = ParamBag.FromYaml(op.ParametersRaw as YamlNode);
            bool Fixed(string key) => !p.Bindings.ContainsKey(key) && !p.Globals.ContainsKey(key);
            string issue = null;
            if (op.Driver is "ONNX Segmentation" or "Seal 2D Inference" or "Seal 2D Inspection" or "Seal Joint Inspection"
                && Fixed("Model File") && !File.Exists(scope.ResolvePath(p.Str("Model File"))))
                issue = "找不到模型，请检查模型文件路径：" + p.Str("Model File");
            if (op.Driver is "ES Device Acquire" or "ES Device Exchange" && Fixed("Device"))
            {
                var key = p.Str("Device");
                var target = devices.FirstOrDefault(d => d.Id == key || d.Name == key);
                if (target == null) issue = "找不到配置的设备：" + key;
                else if (!target.Enabled) issue = target.Name + " 已禁用，请检查设备配置";
            }
            if (issue == null) continue;
            ReportStartupError($"未启动检测，{program.Name} / {op.Name}：{issue}");
            return false;
        }
        foreach (var device in devices.Where(d => d.Enabled))
        {
            try { device.Validate(); }
            catch (ArgumentException ex) { ReportStartupError($"{device.Name} 配置无效：{ex.Message}"); return false; }
        }
        var targets = devices.Where(CanPreconnect).ToArray();
        var directory = ProjectDirectory;
        Status = "正在检查设备和通信连接…";
        var results = await Task.WhenAll(targets.Select(d => ConnectWithRetryAsync(d, directory, token, 1)));
        token.ThrowIfCancellationRequested();
        var failed = targets.Where((_, i) => !results[i]).Select(d => d.Name).ToArray();
        if (failed.Length == 0) return true;
        ReportStartupError("未启动检测，设备未就绪：" + string.Join("、", failed) + "。请检查设备供电和连接，详情见日志。");
        return false;
    }

    private async Task<bool> RecoverDetectionAsync(DeviceProfile[] lost, CancellationToken token)
    {
        var names = string.Join("、", lost.Select(d => d.Name));
        if (!StudioSettings.Current.ResumeDetectionAfterReconnect)
        {
            ReportStartupError($"{names} 连接中断，检测已停止。重连后请手动启动。");
            return false;
        }
        Status = $"{names} 连接中断。正在重连，点击停止可取消自动继续。";
        Log(Status, true);
        var directory = ProjectDirectory;
        while (true)
        {
            await Task.Delay(2000, token);
            var results = await Task.WhenAll(lost.Select(d => ConnectWithRetryAsync(d, directory, token, 1)));
            token.ThrowIfCancellationRequested();
            if (results.All(ok => ok)) break;
        }
        Status = $"{names} 连接已恢复，继续连续检测";
        Log(Status);
        return true;
    }
}

public sealed partial class DeviceRuntime
{
    internal async Task ConnectForStartupAsync(DeviceProfile device, string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (IsConnected(device)) { WatchConnection(device); return; }
        switch (device.Protocol)
        {
            case "海康 MVS" or DeviceProfile.OptProtocol:
                if (!await ConnectAreaCameraAsync(device, token)) throw new IOException("相机连接已停止");
                break;
            case "深视3D":
                await Sszn3DService.ConnectStandbyAsync(this, device, directory, token);
                break;
            case "Modbus TCP":
                await DeviceService.ConnectModbusTcpAsync(device, this, token);
                break;
            case "TCP 客户端":
                await Raw(device).ConnectForStartupAsync(token);
                break;
            case "TCP 服务器" or "Modbus TCP 服务器" or "Modbus RTU 从站":
                Start(device);
                break;
            default:
                throw new NotSupportedException("该协议不支持预连接");
        }
        WatchConnection(device);
    }
}

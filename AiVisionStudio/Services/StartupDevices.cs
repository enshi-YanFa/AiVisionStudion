using System.IO;
using System.Windows.Input;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public partial class MainViewModel
{
    private CancellationTokenSource _startupConnection;
    // 启动自检也占用 _startupConnection。关闭自动连接只取消后台连接或断线重试。
    private CancellationTokenSource _automaticConnection;
    internal void CancelAutomaticConnection() => _automaticConnection?.Cancel();
    public bool IsConnectingDevices => _startupConnection != null;

    // 仅一键启动使用。空值表示未检查，0 表示准备中，随后按实际完成的检查项更新。
    public double? InspectionProgress
    {
        get;
        private set
        {
            if (field == value) return;
            bool visibilityChanged = field.HasValue != value.HasValue;
            field = value;
            OnPropertyChanged();
            if (visibilityChanged) OnPropertyChanged(nameof(IsCheckingInspection));
        }
    }
    public bool IsCheckingInspection => InspectionProgress.HasValue;

    // 仅对本次一键启动生效。下一次启动重新探测，不改变工程中的启用状态。
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _inspectionOffline = new();
    public bool HasInspectionWarning => !_inspectionOffline.IsEmpty;
    public string InspectionWarning => HasInspectionWarning
        ? "未连接：" + string.Join("、", _inspectionOffline.Values) : "";

    private void ClearInspectionWarning()
    {
        if (!HasInspectionWarning) return;
        _inspectionOffline.Clear();
        OnPropertyChanged(nameof(InspectionWarning));
        OnPropertyChanged(nameof(HasInspectionWarning));
    }

    private bool AvailableForInspection(DeviceProfile device) =>
        device.Enabled && !_inspectionOffline.ContainsKey(device.Id);

    private void MarkInspectionOffline(DeviceProfile device, Exception error)
    {
        if (!_inspectionOffline.TryAdd(device.Id, device.Name)) return;
        Log(DeviceDiagnostics.Describe(device, error), true);
        OnPropertyChanged(nameof(InspectionWarning));
        OnPropertyChanged(nameof(HasInspectionWarning));
    }

    internal void ReportStartupError(string message)
    {
        Status = message;
        Log(message, true);
    }

    private static bool CanPreconnect(DeviceProfile d) => d.Enabled && d.Protocol is
        "海康 MVS" or DeviceProfile.OptProtocol or "深视3D" or "Modbus TCP" or "TCP 客户端" or "TCP 服务器" or
        "Modbus TCP 服务器" or "Modbus RTU 从站";

    private bool CanAutoConnect => StudioSettings.Current.AutoConnectDevices && CanEdit && !IsExecutionPaused && !UseNativeKernel;

    internal Task ConnectStartupDevicesAsync() => !CanAutoConnect ? Task.CompletedTask :
        ConnectIdleAsync(ReadDevices().Where(CanPreconnect).ToArray(), false);

    internal Task ReconnectIdleDevicesAsync() => !CanAutoConnect ? Task.CompletedTask :
        ConnectIdleAsync(DeviceRuntime.OfflineDevices(), true);

    // 登录时网卡、相机和控制器可能尚未就绪。各设备独立重试，不进入检测或写寄存器。
    private async Task ConnectIdleAsync(DeviceProfile[] devices, bool reconnect)
    {
        if (devices.Length == 0) return;
        using var stop = new CancellationTokenSource();
        var directory = ProjectDirectory;
        _automaticConnection = _startupConnection = stop;
        try
        {
            NotifyConnectionState();
            Status = reconnect ? "正在重连：" + string.Join("、", devices.Select(d => d.Name))
                : $"正在连接 {devices.Length} 台设备，可点击停止取消";
            var results = await Task.WhenAll(devices.Select(d => ConnectWithRetryAsync(d, directory, stop.Token, reconnect ? 1 : 4)));
            if (stop.IsCancellationRequested && !StudioSettings.Current.AutoConnectDevices) return;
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
            _automaticConnection = _startupConnection = null;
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
                if (!StudioSettings.Current.AutoConnectDevices) return false;
                await Task.Run(() => DeviceRuntime.ConnectForStartupAsync(device, directory, token), token);
                token.ThrowIfCancellationRequested();
                Log($"{device.Name} 自动连接成功（第 {attempt} 次）");
                return true;
            }
            catch (Exception) when (token.IsCancellationRequested) { return false; }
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
        var issues = new List<string>();
        var gpuModels = new List<(OpContext Scope, string Uuid, string Name, string File, string Config)>();
        foreach (var (program, op, scope) in StaticRunPaths())
        {
            var p = ParamBag.FromYaml(op.ParametersRaw as YamlNode);
            bool Fixed(string key) => !p.Bindings.ContainsKey(key) && !p.Globals.ContainsKey(key);
            string issue = null;
            if (op.Driver is "ONNX Segmentation" or "Seal 2D Inference" or "Seal 2D Inspection" or "Seal Joint Inspection"
                && Fixed("Model File") && !File.Exists(scope.ResolvePath(p.Str("Model File"))))
                issue = "找不到模型，请检查模型文件路径：" + p.Str("Model File");
            if (op.Driver == "ONNX Segmentation" && issue == null && Fixed("Model File") && Fixed("Config File"))
            {
                var model = scope.ResolvePath(p.Str("Model File"));
                var config = SealInferenceSession.ConfigPath(model, scope.ResolvePath(p.Str("Config File").Trim()));
                if (!File.Exists(config)) issue = "找不到 ONNX 配置文件：" + config;
                else if (Fixed("Inference Device") && SealInferenceSession.IsGpu(p.Str("Inference Device")))
                    gpuModels.Add((scope, op.Uuid, op.Name, model, config));
            }
            if (op.Driver is "ES Device Acquire" or "ES Device Exchange" or SerialLightOp.DriverName or MultiShotSession.Trigger && Fixed("Device"))
            {
                var key = p.Str("Device");
                var target = devices.FirstOrDefault(d => d.Id == key || d.Name == key);
                if (target == null) issue = "找不到配置的设备：" + key;
                else if (!target.Enabled) issue = target.Name + " 已禁用，请检查设备配置";
                else if (op.Driver == SerialLightOp.DriverName && (target.Protocol != "串口" || target.Light == null))
                    issue = target.Name + " 未配置串口光源模板";
            }
            if (issue == null && op.Driver == SerialLightOp.DriverName && Fixed("Light Mode") &&
                p.Str("Light Mode") == SerialLightOp.Linked && Fixed("Camera"))
            {
                try { SerialLightOp.Camera(devices, p); }
                catch (ArgumentException ex) { issue = ex.Message; }
            }
            if (issue != null) issues.Add($"{program.Name} / {op.Name}：{issue}");
        }
        if (issues.Count > 0)
        {
            ReportStartupError("未启动检测：" + string.Join(Environment.NewLine, issues.Distinct()));
            return false;
        }
        foreach (var model in gpuModels)
        {
            Status = $"正在预热 GPU 模型：{model.Name}…";
            var session = OnnxSegmentationOp.SessionFor(model.Scope, model.Uuid);
            await Task.Run(() => session.WarmGpu(model.File, token, model.Config), token);
        }
        var targets = devices.Where(d => d.Enabled).ToArray();
        var directory = ProjectDirectory;
        Status = "正在检查相机和通信连接…";
        // 工程和模型准备、每台启用的设备、启动前复查各计一项。
        int completed = 1;
        double total = targets.Length + 2;
        InspectionProgress = completed / total;
        // 参照内核自行持有硬件，检查结束即释放临时连接。自有内核直接复用已连接的设备。
        using var temporary = UseNativeKernel ? new DeviceRuntime() : null;
        var runtime = temporary ?? DeviceRuntime;
        var results = await Task.WhenAll(targets.Select(CheckAsync));
        token.ThrowIfCancellationRequested();
        return CheckInspectionConnections(targets, runtime, results);

        async Task<Exception> CheckAsync(DeviceProfile device)
        {
            Exception failure = null;
            try
            {
                await Task.Run(() => runtime.CheckInspectionConnectionAsync(device, directory, token), token);
            }
            catch (Exception error) when (!token.IsCancellationRequested) { failure = error; }
            token.ThrowIfCancellationRequested();
            InspectionProgress = Interlocked.Increment(ref completed) / total;
            return failure;
        }
    }

    private bool CheckInspectionConnections(IReadOnlyList<DeviceProfile> devices, DeviceRuntime runtime,
        Exception[] errors = null)
    {
        for (int i = 0; i < devices.Count; i++)
        {
            var device = devices[i];
            if (!AvailableForInspection(device)) continue;
            // 较早接通的设备可能在等待其他设备时掉线。
            var error = errors?[i];
            if (error == null && runtime.IsReadyForInspection(device)) continue;
            MarkInspectionOffline(device, error ?? new IOException("连接已断开"));
        }
        if (!HasInspectionWarning) return true;
        // 不能把失联的拍照指令源当成没有配置触发源，否则循环会自行拍照。
        var first = Operations.FirstOrDefault();
        var trigger = InspectionCycle.IsTrigger(first)
            ? ParamBag.FromYaml(first.ParametersRaw as YamlNode).Str("Device") : null;
        if (devices.Any(d => _inspectionOffline.ContainsKey(d.Id) &&
            (d.IsCaptureSignalSource || d.Id == trigger || d.Name == trigger)))
        {
            ReportStartupError(InspectionWarning + "。检测触发源未就绪，无法接收拍照指令。");
            return false;
        }
        return true;
    }

    private async Task<bool> RecoverDetectionAsync(DeviceProfile[] lost, CancellationToken token)
    {
        var names = string.Join("、", lost.Select(d => d.Name));
        if (!StudioSettings.Current.AutoConnectDevices)
        {
            ReportStartupError($"{names} 连接中断，检测已停止。自动连接已关闭，请手动连接后再启动。");
            return false;
        }
        if (!StudioSettings.Current.ResumeDetectionAfterReconnect)
        {
            ReportStartupError($"{names} 连接中断，检测已停止。重连后请手动启动。");
            return false;
        }
        Status = $"{names} 连接中断。正在重连，点击停止可取消自动继续。";
        Log(Status, true);
        var directory = ProjectDirectory;
        using var retry = CancellationTokenSource.CreateLinkedTokenSource(token);
        _automaticConnection = retry;
        try
        {
            while (StudioSettings.Current.AutoConnectDevices)
            {
                await Task.Delay(2000, retry.Token);
                var results = await Task.WhenAll(lost.Select(d => ConnectWithRetryAsync(d, directory, retry.Token, 1)));
                retry.Token.ThrowIfCancellationRequested();
                if (!results.All(ok => ok)) continue;
                Status = $"{names} 连接已恢复，继续连续检测";
                Log(Status);
                return true;
            }
        }
        catch (OperationCanceledException) when (retry.IsCancellationRequested && !token.IsCancellationRequested) { }
        finally { _automaticConnection = null; }
        ReportStartupError($"已停止重连 {names}，请手动连接后重新启动检测。");
        return false;
    }
}

public sealed partial class DeviceRuntime
{
    // 整轮通过后才交给断线监测。失败或取消时，撤销旧的重连登记和本轮临时心跳。
    internal void FinishInspectionCheck(IReadOnlyList<DeviceProfile> devices, bool started)
    {
        foreach (var device in devices.Where(d => d.Enabled))
        {
            if (started) WatchConnection(device);
            else ForgetConnection(device.Id);
            if (!_nativeSessions.TryGetValue(device.Id, out var session) || !device.MonitorsHeartbeat) continue;
            if (started) session.CheckingInspection = false;
            else if ((session.CheckingInspection || !IsReadyForInspection(device)) &&
                     _nativeSessions.TryRemove(new KeyValuePair<string, RawSession>(device.Id, session)))
                session.Dispose();
        }
    }

    internal bool IsReadyForInspection(DeviceProfile device)
    {
        if (device.MonitorsHeartbeat && GetHeartbeatStatus(device.Id)?.State != HeartbeatState.Receiving)
            return false;
        return device.Protocol switch
        {
            "深视3D" => IsConnected(device) || SsznSeries(device.Id)?.IsConnected == true,
            "海康 MVS" or DeviceProfile.OptProtocol or "Modbus TCP" or "TCP 客户端" => IsConnected(device),
            "TCP 服务器" or "Modbus TCP 服务器" => GetListenerStatus(device.Id)?.ClientCount > 0,
            _ => true
        };
    }

    internal async Task CheckInspectionConnectionAsync(DeviceProfile device, string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        device.Validate();
        switch (device.Protocol)
        {
#if false // EI400H 已停用
            case Ei400Settings.Protocol: // 等队列就绪后由分选会话独占开卡并检查参数
#endif
            case "图像文件" or "点云 PCD" or "虚拟 I/O":
                return;
            case "USB / DirectShow":
                using (var camera = new OpenCvSharp.VideoCapture(device.CameraIndex, OpenCvSharp.VideoCaptureAPIs.DSHOW))
                    if (!camera.IsOpened()) throw new IOException("USB 相机打开失败");
                return;
            case "TCP 客户端" or "UDP" or "串口" when device.MonitorsHeartbeat:
                // 先连接一次再接收心跳，避免接收线程和本次点击同时发起连接。
                var raw = Raw(device, checkingInspection: true);
                await raw.ConnectForStartupAsync(token);
                if (raw.CheckingInspection) raw.StartHeartbeatReceiver();
                break;
            case "UDP":
                // UDP 无握手，只打开本地通道。
                await Raw(device).ConnectForStartupAsync(token);
                break;
            case "串口" when _nativeSessions.TryGetValue(device.Id, out var session) &&
                            session.Matches(device) && session.IsSerialOpen:
                return;
            case "串口" or "SDK 适配器":
                await DeviceService.TestAsync(device, directory, token, this);
                return;
            case "Modbus RTU 主站" when device.MonitorsHeartbeat:
                break;
            case "Modbus RTU 主站":
            case var protocol when PlcSdkBridge.ProtocolTypes.ContainsKey(protocol):
                await DeviceService.ReadRegistersAsync(device, token, this, directory);
                return;
            default:
                await ConnectDeviceAsync(device, directory, token);
                break;
        }

        if (device.MonitorsHeartbeat) StartHeartbeat(device, automatic: true);
        if (!device.MonitorsHeartbeat && device.Protocol is not ("TCP 服务器" or "Modbus TCP 服务器")) return;
        // 仅开始监听不能说明 PLC 已接入。等待对端或心跳的过程中允许用户停止。
        int timeout = device.MonitorsHeartbeat ? device.HeartbeatTimeoutMs : device.TimeoutMs;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (!IsReadyForInspection(device))
        {
            if (timer.ElapsedMilliseconds >= timeout)
                throw new TimeoutException(device.MonitorsHeartbeat ? "未收到心跳" : "未连接客户端");
            await Task.Delay(50, token);
        }
    }

    internal async Task ConnectForStartupAsync(DeviceProfile device, string directory, CancellationToken token)
    {
        await ConnectDeviceAsync(device, directory, token);
        WatchConnection(device);
    }

    private async Task ConnectDeviceAsync(DeviceProfile device, string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (IsConnected(device)) return;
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
    }
}

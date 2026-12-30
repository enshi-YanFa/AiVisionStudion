using System.IO;
using System.Text.Json;
using System.Windows;
using AiVisionStudio.Algorithm.Impl;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public partial class MainViewModel
{
    public DeviceRuntime DeviceRuntime => _engine.Context.DeviceRuntime;
    public string HeartbeatAlarm { get; private set; } = "";
    public bool HasHeartbeatAlarm => HeartbeatAlarm.Length > 0;

    private void OnHeartbeatChanged(string message, bool alarm)
    {
        if (message != null) Log(message, alarm);
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not { HasShutdownStarted: false }) return;
        // The receiver can publish while holding a session lock.
        dispatcher.BeginInvoke(new Action(() =>
        {
            if (_disposed) return;
            var devices = DeviceRuntime.GetHeartbeatAlarms();
            HeartbeatAlarm = devices.Length == 0 ? "" : "心跳超时 · " + string.Join("、", devices);
            OnPropertyChanged(nameof(HeartbeatAlarm));
            OnPropertyChanged(nameof(HasHeartbeatAlarm));
        }));
    }

    private void StartConfiguredHeartbeats(IEnumerable<DeviceProfile> devices, DeviceProfile captureSource = null)
    {
        // The reference kernel owns its communication connections during a reference run.
        if (UseNativeKernel) return;
        foreach (var device in devices.Where(device => device.MonitorsHeartbeat && device.Id != captureSource?.Id))
        {
            try { DeviceRuntime.StartHeartbeat(device, automatic: true); }
            catch (Exception error) when (error is ArgumentException or IOException or InvalidOperationException or
                System.Net.Sockets.SocketException or System.ComponentModel.Win32Exception)
            {
                Log($"{device.Name}：心跳监测启动失败，{error.Message}", true);
            }
        }
    }
    /// <summary>读取当前工程的设备配置，不创建硬件连接。</summary>
    public IReadOnlyList<DeviceProfile> ReadDevices()
    {
        return NativeDeviceConfiguration.Read(SelectedProgram?.Root ?? Programs.FirstOrDefault()?.Root);
    }
    /// <summary>验证草稿和算子引用后，作为一次可撤销修改保存设备列表。</summary>
    public void ApplyDevices(IEnumerable<DeviceProfile> devices)
    {
        RequireManagementEdit();
        var rows = devices.Select(d => d.Copy()).ToList();
#if false // EI400H 已停用
        Ei400CameraGuard.Bind(rows);
#endif
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>();
        var boardOwners = new HashSet<(string Protocol, int Number)>();
        var optOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            row.Validate();
            if (!names.Add(row.Name.Trim()) || !ids.Add(row.Id))
                throw new ArgumentException("设备名或标识重复：" + row.Name);
            row.Name = row.Name.Trim();
            if (row.Enabled && DigitalIo.IsBoard(row.Protocol) && !boardOwners.Add((row.Protocol, row.IoBoardIndex)))
                throw new ArgumentException($"本地板卡重复配置：{row.Protocol} 设备号 {row.IoBoardIndex}");
            if (row.Enabled && row.Protocol == DeviceProfile.OptProtocol)
            {
                row.SerialNumber = row.SerialNumber?.Trim() ?? "";
                var key = OptCameraLease.Key(row.SerialNumber, row.CameraIndex);
                if (!optOwners.TryAdd(key, row.Name))
                    throw new ArgumentException($"“{optOwners[key]}”和“{row.Name}”重复配置了奥普特相机 {key}。请为每台相机选择不同的序列号，或在多个步骤中引用同一设备。");
            }
        }
#if false // EI400H 已停用
        if (rows.Count(d => d.Enabled && d.IsEi400) > 1)
            throw new ArgumentException("EI400H 的开关卡接口共用进程，请只启用一台板卡。");
        foreach (var board in rows.Where(d => d.Enabled && d.IsEi400 && d.Ei400.Sort))
            if (board.Ei400.Cameras.Any(c => !rows.Any(d => d.Id == c.DeviceId && d.Enabled && d.IsAreaCamera)))
                throw new ArgumentException("EI400H 分选绑定的相机缺失或已禁用。");
#endif
        var old = ReadDevices();
        foreach (var program in Programs.Where(p => InspectionCycle.IsTrigger(p.Operations.FirstOrDefault())))
        {
            var first = program.Operations[0];
            if (first.Driver == MultiShotSession.Trigger)
            {
                var p = Algorithm.ParamBag.FromYaml(first.ParametersRaw as YamlNode);
                if (string.IsNullOrWhiteSpace(p.Str("Device")) || p.Int("Reply Address", -1) < 0) continue;
            }
            new InspectionCycle().ValidateLayout(rows, program.Operations);
        }
        if (rows.Count(d => d.IsCaptureSignalSource) > 1)
            throw new ArgumentException("请只启用一个连续运行拍照指令源");
        foreach (var removed in old.Where(d => !rows.Any(r => r.Id == d.Id)))
            foreach (var operation in Programs.SelectMany(p => p.Operations).Where(o => o.Driver is "ES Device Acquire" or "ES Device Exchange" or SsznParameterOp.DriverName or SerialLightOp.DriverName or MultiShotSession.Trigger or "SendString" or "ReciveString" or "Read I/O" or "Write I/O" or "Wait I/O" || o.Driver.StartsWith("Modbus")))
            {
                var parameters = Algorithm.ParamBag.FromYaml(operation.ParametersRaw as YamlNode);
                var selected = parameters.Str("Device", parameters.Str("Target"));
                var linkedCamera = operation.Driver == SerialLightOp.DriverName && parameters.Str("Light Mode") == SerialLightOp.Linked
                    ? parameters.Str("Camera") : null;
                if (selected == removed.Id || selected == removed.Name || linkedCamera == removed.Id || linkedCamera == removed.Name)
                    throw new InvalidOperationException("设备仍被算子引用，请先移除调用：" + operation.Name);
            }
        if (!ApplyParameters())
            throw new InvalidOperationException("请先修正无效参数");
        var json = JsonSerializer.Serialize(rows);
        bool stopped = DeviceRuntime.ReconcileDevices(rows);
        if (JsonSerializer.Serialize(old) == json)
        {
            Status = stopped ? "设备配置未变化；已停止与当前配置不匹配的监听" : "设备配置未变化";
            return;
        }
        BeforeEdit();
        Put(ManagementPrograms(), "es_devices", json);
        AfterEdit();
        if (SelectedOperation?.Driver is "ES Device Acquire" or "ES Device Exchange" or "Read I/O" or "Write I/O" or "Wait I/O"
            or SsznParameterOp.DriverName or SerialLightOp.DriverName or MultiShotSession.Trigger)
            LoadParams();
        Status = stopped ? "设备配置已应用，已停止变更或移除的监听。需要使用新配置时请连接 / 启动。"
            : "设备参数已保存到当前工程。点击“保存工程”可写入文件。";
    }
    /// <summary>设备窗口单次采集。主窗口停止和设备窗口停止使用同一取消链。</summary>
    public Task AcquireDeviceAsync(DeviceProfile device, CancellationToken token = default, Action<string> onWarning = null)
        => AcquireDeviceAsync(device, token, onWarning, testConnection: false);

    internal string WithPreviousCloudNotice(DeviceProfile device, string message) =>
        device.Protocol == "深视3D" && _engine.Context.Clouds.Get(device.ImageSlot) != null
            ? $"{message.TrimEnd('。')}。IM{device.ImageSlot} 仍显示上次点云，本次未更新" : message;

    internal async Task AcquireDeviceAsync(DeviceProfile device, CancellationToken token, Action<string> onWarning, bool testConnection)
    {
        RequireManagementEdit();
        var snapshot = device.Copy();
        bool waitingForCloud = false;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        _interactiveCancellation = cancellation;
        IsRunning = true;
        try
        {
            Status = snapshot.IsAreaCamera && testConnection ? $"正在连接 {snapshot.Name}"
                : snapshot.IsAreaCamera && snapshot.TriggerMode == "硬触发"
                ? $"{snapshot.Name}：等待硬触发 {snapshot.TriggerSource} / {snapshot.TriggerActivation}，点击停止退出"
                : snapshot.Protocol == "深视3D" && snapshot.TriggerMode == "硬触发"
                ? $"{snapshot.Name}：等待外部 I/O 启动一批并完成扫描，点击停止退出"
                : $"{snapshot.Name}：正在采集";
            var directory = string.IsNullOrEmpty(ProjectPath)
                ? AppContext.BaseDirectory
                : Path.GetDirectoryName(Path.GetFullPath(ProjectPath))!;
            if (snapshot.IsAreaCamera)
            {
                if (DeviceRuntime.HikCameras?.ManualRun == true)
                    await DeviceRuntime.EndCameraBatchAsync();
                if (cancellation.IsCancellationRequested)
                {
                    Status = testConnection ? "连接已停止" : "采集已停止";
                    return;
                }
                if (testConnection)
                {
                    snapshot.InspectTriggerOnConnect = true;
                    bool opened = await DeviceRuntime.ConnectAreaCameraAsync(snapshot, cancellation.Token);
                    var strobeMode = snapshot.Protocol == "海康 MVS" && !snapshot.TriggerProbe.NeedsConfiguration(snapshot)
                        ? snapshot.Strobe.Mode : null;
                    Status = !opened ? "连接已停止" : $"{snapshot.Name} 已连接{snapshot.TriggerProbe.Notice(snapshot)}" + (strobeMode switch
                    {
                        HikStrobeSettings.On => $"，{snapshot.Strobe.Line} 频闪参数已核验",
                        HikStrobeSettings.Off => $"，{snapshot.Strobe.Line} 频闪已关闭",
                        _ => ""
                    });
                    return;
                }
                DeviceRuntime.ManualCameraCapture = true;
                if (snapshot.Protocol == "海康 MVS") DeviceRuntime.BeginCameraBatch();
            }
            if (testConnection)
            {
                Status = await DeviceService.TestAsync(snapshot, directory, cancellation.Token, DeviceRuntime, onWarning);
                return;
            }
            waitingForCloud = snapshot.Protocol == "深视3D";
            using var frame = await DeviceService.AcquireAsync(snapshot, directory, cancellation.Token, DeviceRuntime);
            waitingForCloud = false;
            if (frame.IsCanceled || cancellation.IsCancellationRequested)
            {
                Status = WithPreviousCloudNotice(snapshot, "采集已停止");
                return;
            }
            if (!string.IsNullOrEmpty(frame.FailureMessage))
            {
                Status = WithPreviousCloudNotice(snapshot, frame.WithCaptureDetails($"{snapshot.Name}：{frame.FailureMessage}"));
                Log(Status, true);
                if (snapshot.IsAreaCamera)
                    onWarning?.Invoke(frame.FailureMessage);
                return;
            }

            PublishDeviceFrame(snapshot, frame);
            Status = frame.WithCaptureDetails($"{snapshot.Name} 已采集到 IM{snapshot.ImageSlot}");
            if (frame.SsznDetails != null) Log(Status);
        }
        catch (Exception ex) when (waitingForCloud && !cancellation.IsCancellationRequested)
        {
            Status = WithPreviousCloudNotice(snapshot, $"{snapshot.Name} 采集失败：{ex.Message}");
            Log(Status, true);
            throw;
        }
        finally
        {
            // 窗口关闭期间请求的资源释放，必须等 SDK 归还帧并停止取流后执行。
            await EndInteractiveRunAsync();
        }
    }

    internal async Task DisconnectDeviceAsync(DeviceProfile device)
    {
        RequireManagementEdit();
        var disconnectHik = device.Protocol == "海康 MVS" || DeviceRuntime.IsHikCameraConnected(device.Id);
        if (device.Protocol == DeviceProfile.OptProtocol || disconnectHik)
        {
            IsRunning = true;
            try
            {
                await Task.Run(() => DeviceRuntime.Stop(device.Id));
                if (disconnectHik) await DeviceRuntime.DisconnectHikCameraAsync(device.Copy());
                if (DeviceRuntime.HikCameras?.ManualRun == true) await DeviceRuntime.EndCameraBatchAsync();
            }
            finally { await EndInteractiveRunAsync(); }
        }
        else DeviceRuntime.Stop(device.Id);
    }

    /// <summary>只发布完整成功帧；转移图像所有权并使旧的算子输出失效。</summary>
    private void PublishDeviceFrame(DeviceProfile device, DeviceFrame frame)
    {
        if (frame.Image != null)
        {
            _engine.Context.SetImage(device.ImageSlot, frame.Image);
            if (device.IsAreaCamera) _engine.Context.Images.MarkManualCapture(device.ImageSlot);
            frame.Image = null;
        }
        else
        {
            _engine.Context.Images.Remove(device.ImageSlot);
            _engine.Context.Profiles.Remove(device.ImageSlot);
            _engine.Context.Clouds.Set(device.ImageSlot, frame.Cloud);
            if (frame.SsznDetails != null)
                _engine.Context.InputSourceLabels[device.ImageSlot] = frame.WithCaptureDetails(device.Name);
        }
        _engine.InvalidateExecution();
        InvalidateNativeExecution();
        ClearInspectionPresentation();
        _engine.Context.OpOutputs.Clear();
        RefreshGlobalVars();
        ImageChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>将已保存的设备配置引用插入当前流程，配置本身不复制到算子。</summary>
    public void AddDeviceOperation(DeviceProfile device)
    {
#if false // EI400H 已停用
        if (device.IsEi400) throw new ArgumentException("EI400H 由连续运行统一管理，无需添加通信步骤。");
#endif
        if (!device.IsAreaCamera && (device.Category == "I/O" || DigitalIo.IsBoard(device.Protocol) || device.Protocol == "虚拟 I/O") && DigitalIo.Supports(device))
        {
            if (DigitalIo.Count(device, false) == 0) throw new ArgumentException("此设备没有 DI，请在工具箱添加写入 IO 算子");
            InsertDeviceOperation(device, "Read I/O", device.Name + "读取IO",
                new YamlMappingNode { { "Target", device.Id }, { "Line", "All" } });
            return;
        }
        var capture = device.CanAcquire;
        var action = device.Protocol switch
        {
            "TCP 服务器" or "Modbus TCP 服务器" or "Modbus RTU 从站" => "Start / Connect",
            _ when DeviceService.UsesRegisters(device.Protocol) => "Read Holding Registers",
            _ => "Send / Receive"
        };
        var values = new YamlMappingNode { { "Device", device.Id } };
        if (capture)
            values.Add("IM Out", device.ImageSlot.ToString());
        else
        {
            values.Add("Action", action);
            values.Add("Request", "");
            values.Add("Value", "0");
        }
        InsertDeviceOperation(device, capture ? "ES Device Acquire" : "ES Device Exchange",
            device.Name + (capture ? "采集" : "通信"), values);
    }

    internal void AddLightOperation(DeviceProfile device)
    {
        if (device is not { Protocol: "串口", Enabled: true, Light: not null })
            throw new ArgumentException("请选择启用的串口光源。");
        var values = (YamlMappingNode)DefaultParameters(SerialLightOp.DriverName)["value"];
        values.Children[new YamlScalarNode("Device")] = new YamlScalarNode(device.Id);
        InsertDeviceOperation(device, SerialLightOp.DriverName, device.Name + " · 串口光源触发", values);
    }

    /// <summary>把选定的写入值加入流程，实际写入发生在该步骤执行时。</summary>
    public void AddSsznWriteOperation(DeviceProfile device, string key, int value)
    {
        if (device.Protocol != "深视3D")
            throw new ArgumentException("请选择深视3D控制器");
        var parameter = SsznParameterCatalog.Get(key);
        parameter.Validate(value);
        var values = new YamlMappingNode
        {
            { "Device", device.Id }, { "Action", "Write" }, { "Parameter", parameter.Key },
            { "Value", value.ToString(System.Globalization.CultureInfo.InvariantCulture) }
        };
        InsertDeviceOperation(device, SsznParameterOp.DriverName, device.Name + " · 写入" + parameter.Name, values,
            WriteStepIndex(device));
    }

    // 从采集步骤插入时让设置对本批即生效。接着添加的同设备设置依次排列在其后。
    private int WriteStepIndex(DeviceProfile device)
    {
        var selected = SelectedOperation;
        if (selected?.Driver is not ("ES Device Acquire" or SsznParameterOp.DriverName)) return Operations.Count;
        var target = Algorithm.ParamBag.FromYaml(selected.ParametersRaw as YamlNode).Str("Device");
        int index = Operations.IndexOf(selected);
        if (index < 0 || (target != device.Id && target != device.Name)) return Operations.Count;
        return selected.Driver == "ES Device Acquire" ? index : index + 1;
    }

    private void InsertDeviceOperation(DeviceProfile device, string driver, string name, YamlMappingNode values, int? position = null)
    {
        RequireManagementEdit();
        if (!ReadDevices().Any(d => d.Id == device.Id && d.Protocol == device.Protocol))
            throw new InvalidOperationException("请先应用设备配置");
        if (!ApplyParameters())
            throw new InvalidOperationException("请先修正无效参数");
        var op = new Models.Operation
        {
            Driver = driver,
            Name = name,
            ParametersRaw = new YamlMappingNode { { "value", values } }
        };
        BeforeEdit();
        var index = position ?? Operations.Count;
        SelectedProgram.Operations.Insert(index, op);
        Operations.Insert(index, op);
        Renumber();
        AfterEdit();
        SelectedOperation = op;
        Status = "已添加设备算子：" + op.Name;
    }
}

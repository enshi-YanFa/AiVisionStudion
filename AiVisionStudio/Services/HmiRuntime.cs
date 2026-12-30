using System.Collections;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Algorithm.Lua;
using AiVisionStudio.Models;
using AiVisionStudio.Views;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public partial class MainViewModel
{
    private CancellationTokenSource _cycleCancellation;
    private Operation _hikPreviewSource;
    private (long Start, int Intervals, double Fps) _previewRate;
    public bool IsCycling => _cycleCancellation != null;
    internal Func<CancellationToken, Task<bool>> ConfirmCaptureResume { get; set; }
    internal Func<string, CancellationToken, Task<bool>> ConfirmInspectionFault { get; set; }
    internal RunHealth LastRunHealth { get; private set; }

    private async Task<bool> AcknowledgeInspectionAsync(InspectionCycle cycle, CancellationToken token)
    {
        Status = cycle.PendingAlarm;
        if (ConfirmInspectionFault == null || !await ConfirmInspectionFault(Status, token) || token.IsCancellationRequested)
            return false;
        cycle.Acknowledge(_engine.Context);
        Status = cycle.Message;
        Log(Status);
        return true;
    }
    internal OpContext HmiContext => _engine.Context;
    internal CancellationToken HmiCycleToken => _cycleCancellation?.Token ?? default;
    internal CancellationToken HmiFrameToken => _interactiveCancellation?.Token ?? default;

    public Task RunContinuouslyAsync() => RunCycleAsync(checkDevices: false);

    // 非阻断的离线提示在进入循环前显示。返回值只用于阻止启动的错误。
    internal Action<string> NotifyInspectionOffline { get; set; }
    public Task<string> StartInspectionAsync() => RunCycleAsync(checkDevices: true);

    private void SetCycleState(CancellationTokenSource cancellation, bool checking = false)
    {
        // 检查到运行直接交接，期间 CanEdit 始终为 false，停止按钮始终可用。
        _startupConnection = checking ? cancellation : null;
        _cycleCancellation = checking ? null : cancellation;
        InspectionProgress = checking ? 0 : null;
        OnPropertyChanged(nameof(IsCycling));
        NotifyConnectionState();
        SynchronizeParameterTree();
    }

    private async Task<string> RunCycleAsync(bool checkDevices)
    {
        if (!CanEdit) return null;
        if (Operations.Count == 0) return Status = "运行列表为空，请先选择检测程序";
        if (checkDevices && IsExecutionPaused) return Status = "程序已暂停，请先停止或从断点继续";
        var enabledEntry = new List<Operation>();
        if (!ApplyParameters() || !CheckBeforeRun(enabledEntry: enabledEntry)) return Status;
        using var cancellation = new CancellationTokenSource();
        SetCycleState(cancellation, checkDevices);
        IReadOnlyList<DeviceProfile> devices = null;
        DeviceProfile signalDevice = null;
        CaptureSignalGate signals = null;
        CameraQueueSession queues = null;
#if false // EI400H 已停用
        Ei400Session sorter = null;
#endif
        string queueError = null;
        bool multiRunning = false;
        try
        {
            if (checkDevices && System.Windows.Application.Current?.Dispatcher.CheckAccess() == true)
            {
                // 在同步准备工作前先绘制工具栏，停止操作也可以及时生效。
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                cancellation.Token.ThrowIfCancellationRequested();
            }
            if (!IsExecutionPaused)
            {
                try { await AwaitModelsAsync(cancellation.Token); }
                catch (Exception ex) when (!cancellation.IsCancellationRequested)
                {
                    ReportStartupError("模型准备失败，请检查模型、预处理文件和推理设备：" + ex.Message);
                    return Status;
                }
                try { await PrepareSharedArchivesAsync(cancellation.Token); }
                catch (Exception ex) when (!cancellation.IsCancellationRequested)
                {
                    ReportStartupError("无法完成循环存图准备，请检查归档目录及文件权限。" + ex.Message);
                    return Status;
                }
            }
            if (DeviceRuntime.HikCameras?.ManualRun == true)
                await DeviceRuntime.EndCameraBatchAsync();
            await DeviceRuntime.RestoreManualTriggersAsync();
            cancellation.Token.ThrowIfCancellationRequested();
            devices = ReadDevices();
            var queuedCameras = PlanFrameQueues(devices);
            var independentCall = IndependentQueueCall(devices, queuedCameras);
#if false // EI400H 已停用
            var board = PlanEi400(devices, queuedCameras, independentCall);
            DeviceRuntime.PublishEi400(null);
            if (board != null && ConfirmEi400?.Invoke(board.Copy()) != true)
                return Status = "未确认 EI400H 控制权，本次未启动。";
#endif
            if (queuedCameras.Length != 0)
                await WarmQueueModelsAsync(checkDevices, cancellation.Token);
            var sources = devices.Where(d => d.IsCaptureSignalSource).ToArray();
            if (sources.Length > 1) throw new InvalidOperationException("请只启用一个连续运行拍照指令源");
            signalDevice = sources.SingleOrDefault();
            if (Operations.FirstOrDefault()?.Driver == MultiShotSession.Trigger)
            {
                if (UseNativeKernel) throw new InvalidOperationException("多拍检测需要使用自有源码内核");
                new InspectionCycle().ValidateLayout(devices, Operations);
            }
            var cameras = devices.Where(d => d.Enabled && d.SorterSoftTrigger).ToArray();
            bool timeFromSignal = signalDevice != null && (signalDevice.ReplyDeadlineMs > 0 ||
                cameras.Any(camera => !camera.CaptureBudgetFromRequest));
            if (UseNativeKernel && (cameras.Length > 0 || timeFromSignal))
                throw new InvalidOperationException("筛选机取图和回传时限需要使用自有源码内核");
            if (checkDevices && !await PrepareInspectionDevicesAsync(devices, cancellation.Token)) return Status;
            cameras = cameras.Where(AvailableForInspection).ToArray();
            foreach (var camera in cameras)
                await PrepareCycleCameraAsync(camera, checkDevices, cancellation.Token);
            if (signalDevice != null)
            {
                if (ConfirmCaptureResume == null) throw new InvalidOperationException("本机确认窗口未就绪");
                // 自检弹窗关闭前不接收拍照指令，避免把操作员阅读提示的时间算入回传时限。
                if (!checkDevices) signals = DeviceRuntime.StartCaptureSignals(signalDevice, timeFromSignal);
            }
            else
            {
                if (!UseNativeKernel && !IsExecutionPaused) _hikPreviewSource = FindHikPreviewSource(enabledEntry, devices);
                DeviceRuntime.BeginStandaloneCaptureSeries(_hikPreviewSource != null);
            }
            var inspectionCameras = !UseNativeKernel && !IsExecutionPaused && signalDevice == null &&
                InspectionCycle.IsTrigger(Operations.FirstOrDefault())
                ? InspectionCameras(devices).Where(AvailableForInspection).ToArray() : Array.Empty<DeviceProfile>();
            bool needPrepare = false;
            if (inspectionCameras.Length > 0)
            {
                new InspectionCycle().ValidateLayout(devices, Operations);
                await PrepareInspectionCamerasAsync(inspectionCameras, cancellation.Token, checkDevices);
            }
            if (!UseNativeKernel && !IsExecutionPaused && cameras.Length == 0)
            {
                try
                {
                    foreach (var camera in InitialSoftwareCameras(devices).Where(AvailableForInspection))
                        if (signalDevice != null || camera.TimesCaptureRequest)
                            await PrepareCycleCameraAsync(camera, checkDevices, cancellation.Token);
                }
                catch (Exception error) when (!checkDevices && !cancellation.IsCancellationRequested)
                {
                    Log("相机预取流未就绪，将按流程执行采集：" + error.Message, true);
                }
            }
            // 等待第一条拍照指令也属于运行中，每次启动连续运行只记录一次。
            cancellation.Token.ThrowIfCancellationRequested();
            if (checkDevices)
            {
                // 准备相机取流也需要时间，进入循环前再确认已有连接。
                if (!UseNativeKernel && !CheckInspectionConnections(devices, DeviceRuntime)) return Status;
                if (queuedCameras.Any(d => !AvailableForInspection(d)))
                    throw new InvalidOperationException("队列相机未全部就绪，请检查连接后重新启动。" + InspectionWarning);
                if (HasInspectionWarning)
                {
                    if (NotifyInspectionOffline != null)
                    {
                        NotifyInspectionOffline(InspectionWarning + Environment.NewLine +
                            "点击确定后继续运行可用设备。依赖未连接设备的步骤会报错。连接详情请查看日志。");
                        cancellation.Token.ThrowIfCancellationRequested();
                        // 提示可能停留较久，尤其要防止在此期间掉线的触发源被当作可用。
                        if (!UseNativeKernel && !CheckInspectionConnections(devices, DeviceRuntime)) return Status;
                        if (queuedCameras.Any(d => !AvailableForInspection(d)))
                            throw new InvalidOperationException("队列相机已离线，请检查连接后重新启动。" + InspectionWarning);
                    }
                    if (!UseNativeKernel)
                        DeviceRuntime.FinishInspectionCheck(devices.Where(d => _inspectionOffline.ContainsKey(d.Id)).ToArray(), started: false);
                    devices = devices.Where(AvailableForInspection).ToArray();
                    cameras = cameras.Where(AvailableForInspection).ToArray();
                    inspectionCameras = inspectionCameras.Where(AvailableForInspection).ToArray();
                    Log(InspectionWarning + "。继续运行可用设备，依赖离线设备的步骤不会生成有效结果。", true);
                }
                if (signalDevice != null) signals = DeviceRuntime.StartCaptureSignals(signalDevice, timeFromSignal);
                if (!UseNativeKernel) DeviceRuntime.FinishInspectionCheck(devices, started: true);
                InspectionProgress = 1;
            }
#if false // EI400H 已停用
            if (board != null)
                sorter = new Ei400Session(board, DeviceRuntime, cancellation.Token, cancellation.Cancel, ProjectDirectory, WriteRoot);
#endif
            if (queuedCameras.Length > 0)
            {
                Status = $"正在启动 {queuedCameras.Length} 台相机的硬触发图像队列";
                var preparing = DeviceRuntime.StartFrameQueuesAsync(queuedCameras, cancellation.Token,
                    cancellation.Cancel, message => Log(message, true), independentCall /*, sorter */);
                queues = DeviceRuntime.FrameQueues;
                await preparing;
                cancellation.Token.ThrowIfCancellationRequested();
            }
#if false // EI400H 已停用
            if (sorter != null)
            {
                Status = $"正在核对 EI400H · {board.Host}";
                await sorter.StartAsync();
                cancellation.Token.ThrowIfCancellationRequested();
                Log(DeviceRuntime.Ei400Status.Summary);
                if (sorter.CaptureOnly) Log("原机触发，只读计数与存图。 " + DeviceRuntime.Ei400Status.ArchivePath);
            }
#endif
            if (queuedCameras.Length > 0)
                Log($"图像队列已就绪，等待外部触发：{string.Join("、", queuedCameras.Select(d => d.Name))}");
            if (checkDevices) SetCycleState(cancellation);
            StartConfiguredHeartbeats(devices, signalDevice);
            bool triggered = !UseNativeKernel && Operations.FirstOrDefault()?.Driver == "ES Device Exchange" &&
                InspectionCycle.IsTrigger(Operations[0]);
            LastRunHealth = DeviceRuntime.RunHealth = new RunHealth(SelectedProgram?.Name, triggered);
            LastRunHealth.StartSampling();
            HasRunCurrentProject = true;
            // 自检后已排除的离线相机不能中断其余设备的拍照等待。
            var optIds = devices.Where(d => d.Enabled && d.Protocol == DeviceProfile.OptProtocol)
                .Select(d => d.Id).ToHashSet();
            Func<bool> checkOpt = !UseNativeKernel && optIds.Count > 0 ? () => DeviceRuntime.CheckOptInterrupts(optIds) : null;
            while (!cancellation.IsCancellationRequested)
            {
                DeviceRuntime.ClearDisconnects();
                bool interrupted = checkOpt?.Invoke() == true;
                if (signals != null && !interrupted)
                {
                    ConfigureRun();
                    var signal = await signals.WaitForShotAsync(ConfirmCaptureResume, message => Status = message, cancellation.Token, checkOpt);
                    cancellation.Token.ThrowIfCancellationRequested();
                    interrupted = signal.ReceivedAt == 0 || checkOpt?.Invoke() == true;
                    DeviceRuntime.ShotReceivedAt = signal.ReceivedAt;
                    if (!interrupted && signal.ProgramNumber is ushort programNumber)
                        DeviceRuntime.ModbusProgramCommand = (signalDevice.Id, signalDevice.Register, programNumber);
                }
                multiRunning = !UseNativeKernel && Operations.FirstOrDefault()?.Driver == MultiShotSession.Trigger;
                long before = queues?.Taken ?? 0;
                try
                {
                    if (!interrupted)
                    {
                        if (!triggered) LastRunHealth.StartFrame();
                        await RunInteractiveAsync(false, signals != null);
                    }
                }
                finally { DeviceRuntime.ModbusProgramCommand = null; }
                if (IsExecutionPaused || cancellation.IsCancellationRequested) break;
                checkOpt?.Invoke();
                var lost = DeviceRuntime.InterruptedDevices(devices, Log);
                if (triggered && _engine.Context.Inspection is { PendingAlarm: not null } alarm)
                {
                    // No polling or automatic reconnect while the operator is checking the failed part.
                    await DeviceRuntime.EndCameraBatchAsync();
                    needPrepare = inspectionCameras.Length > 0;
                    if (!await AcknowledgeInspectionAsync(alarm, cancellation.Token)) break;
                    if (lost.Length == 0) continue;
                }
                if (lost.Length > 0)
                {
                    if (queues != null)
                    {
                        queues.Fail("检测设备断线，已停止队列。请核对在途工件后重新启动。");
                        break;
                    }
                    // 丢弃本次失败采集，不重放触发或回传；保留检测触发的回零锁存。
                    await DeviceRuntime.EndCameraBatchAsync();
                    if (!await RecoverDetectionAsync(lost, cancellation.Token)) break;
                    foreach (var camera in cameras)
                        await PrepareSoftwareCameraAsync(camera, cancellation.Token);
                    needPrepare = inspectionCameras.Length > 0;
                    signals?.DiscardPendingShots();
                    continue;
                }
                if (inspectionCameras.Length > 0)
                {
                    if (!needPrepare && ExecutionFailureCount > 0)
                    {
                        await DeviceRuntime.EndCameraBatchAsync();
                        needPrepare = true;
                    }
                    else if (needPrepare && _engine.Context.Inspection?.Rearmed == true)
                    {
                        await PrepareInspectionCamerasAsync(inspectionCameras, cancellation.Token);
                        needPrepare = false;
                    }
                }
                bool stopOnFailure = Status.StartsWith("运行失败", StringComparison.Ordinal);
                bool recovered = signals != null && !UseNativeKernel && IsExecutionCompleted && ExecutionFailureCount > 0 &&
                    await PrepareAfterCaptureTimeoutAsync(devices, stopOnFailure, cancellation.Token);
                if (stopOnFailure && !recovered) break;
                // 识别 NG 也是已交付的一帧。仅在未成功取图或普通轮询时保留等待。
                if (signals == null && _hikPreviewSource?.State != OpState.Ok && (queues == null || queues.Taken == before))
                {
                    // A PLC must be sampled at zero between two requests. Keep the existing
                    // delay for other programs and older recipes without a configured delay.
                    int delay = !UseNativeKernel && _engine.Context.Inspection is { } cycleState
                        ? cycleState.PollDelayMs : InspectionCycle.DefaultPollDelayMs;
                    await Task.Delay(delay, cancellation.Token);
                }
            }
        }
        catch (Exception ex) when (cancellation.IsCancellationRequested && (IsConnectingDevices || ex is OperationCanceledException))
        {
            if (IsConnectingDevices) Status = "已取消启动检测";
        }
        catch (Exception ex)
        {
            if (checkDevices && !IsCycling)
            {
                ReportStartupError("未启动检测：" + ex.Message);
                return Status;
            }
            Status = "连续运行失败：" + ex.Message;
            Log(Status, true);
        }
        finally
        {
            DeviceRuntime.RunHealth?.Stop();
            DeviceRuntime.RunHealth = null;
#if false // EI400H 已停用
            if (sorter != null)
            {
                try
                {
                    await sorter.StopAsync();
                    if (sorter.Error != null) queueError = "EI400H 检测已停止：" + sorter.Error;
                }
                catch (Exception error) { queueError = "EI400H 释放未确认：" + error.Message; }
                if (queueError != null)
                {
                    Status = queueError;
                    Log(queueError, true);
                }
            }
#endif
            if (DeviceRuntime.FrameQueues is { } running)
            {
                try { await DeviceRuntime.StopFrameQueuesAsync(); }
                catch (Exception error)
                {
                    queueError = "图像队列释放失败：" + error.Message;
                    Status = queueError;
                    Log(queueError, true);
                }
                if (_engine.IsPaused) _engine.Stop();
                if (running.Error != null)
                {
                    queueError = "图像队列异常，检测已停止：" + running.Error +
                        (queueError == null ? "" : "  " + queueError);
                    Status = queueError;
                    Log(queueError, true);
                }
            }
            if (multiRunning && !_engine.IsPaused && _engine.Context.Inspection is { Multi: not null } cycle)
            {
                try { await Task.Run(() => cycle.EndMultiShot(_engine.Context)); }
                catch (Exception error) { Log("多拍停止状态未确认，请检查 PLC：" + error.Message, true); }
            }
            if (checkDevices && IsConnectingDevices && !UseNativeKernel && devices != null)
                DeviceRuntime.FinishInspectionCheck(devices, started: false);
            DeviceRuntime.StopAutomaticPolling();
            DeviceRuntime.ShotReceivedAt = 0;
            DeviceRuntime.EndStandaloneCaptureSeries();
            _hikPreviewSource = null;
            _previewRate = default;
            try
            {
                if (signals != null) DeviceRuntime.EndCaptureSignals(signalDevice.Id, signals);
            }
            finally
            {
                try { await DeviceRuntime.EndCameraBatchAsync(); }
                catch (Exception error)
                {
                    Status = "相机释放失败：" + error.Message;
                    Log(Status, true);
                }
                finally
                {
                    await OnUiAsync(() =>
                    {
                        _engine.ReleaseIdleWorkers();
                        SetCycleState(null);
                        ClearInspectionWarning();
                        if (_disposeRequested) DisposeIdleResources();
                    });
                }
            }
        }
        return queueError;
    }

    // 按连续完成的帧之间的实际间隔统计，包含显示和调度时间，不用单个算子耗时反推帧率。
    private void RecordHikPreviewFrame()
    {
        if (_hikPreviewSource?.State != OpState.Ok)
        {
            _previewRate = default;
            return;
        }
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_previewRate.Start == 0) { _previewRate.Start = now; return; }
        _previewRate.Intervals++;
        double seconds = System.Diagnostics.Stopwatch.GetElapsedTime(_previewRate.Start, now).TotalSeconds;
        if (seconds >= 1) _previewRate = (now, 0, _previewRate.Intervals / seconds);
    }

    // 允许相机在处理本帧期间曝光下一帧。只有首个启用步骤取图且后续只处理数据时才复用流。
    private Operation FindHikPreviewSource(IReadOnlyList<Operation> steps, IReadOnlyList<DeviceProfile> devices)
    {
        var op = steps.FirstOrDefault();
        if (op is not { Driver: "ES Device Acquire", Breakpoint: false }) return null;
        if (steps.Skip(1).Any(step => step.Breakpoint || !IsPreviewProcessing(step.Driver))) return null;
        var p = ParamBag.FromYaml(op.ParametersRaw as YamlNode);
        if (p.Bindings.Count != 0 || p.Globals.Count != 0) return null;
        var key = p.Str("Device");
        var camera = devices.FirstOrDefault(d => d.Id == key || d.Name == key);
        return camera is { Protocol: "海康 MVS", CaptureBudgetMs: 0, CaptureBudgetFromRequest: false }
            && AvailableForInspection(camera) && camera.Strobe.Mode != HikStrobeSettings.On
            && p.Str("TriggerMode", camera.TriggerMode) == "连续" ? op : null;
    }

    private static bool IsPreviewProcessing(string driver)
    {
        // 外部设备、再次采集、脚本和流程调用可能改变拍照时序，未知工具也按原方式执行。
        if (driver is "LoadImage" or "LoadPointCloud" or "LoadProfile" or "TIFFToPointCloud") return false;
        var definition = DriverCatalog.Get(driver);
        return definition != null && (definition.Is2D || definition.Is3D || definition.Group is "2D" or "Variable"
            || definition.Group.StartsWith("AI|", StringComparison.Ordinal) || driver == "Value Check");
    }

    private IEnumerable<DeviceProfile> InspectionCameras(IReadOnlyList<DeviceProfile> devices)
    {
        // Only opt in to fixed, leading camera inputs. Parameter-setting workflows
        // must keep their original connect / restore order.
        var paths = StaticRunPaths().Select(x => x.Program).Distinct().ToArray();
        if (paths.Any(p => p.Operations.Any(o => o.Enabled && o.Driver == SsznParameterOp.DriverName))) yield break;
        var seen = new HashSet<string>();
        foreach (var program in paths)
        {
            var op = program.Operations.FirstOrDefault(o => o.Enabled);
            if (op?.Driver is not ("ES Device Acquire" or SerialLightOp.DriverName) || op.Breakpoint) continue;
            var p = ParamBag.FromYaml(op.ParametersRaw as YamlNode);
            if (p.Bindings.Count != 0 || p.Globals.Count != 0) continue;
            var camera = CaptureInputs(op, devices, p).SingleOrDefault();
            if (camera == null) continue;
            if (camera.Enabled && camera.TriggerMode == "软触发" && !camera.SorterSoftTrigger &&
                (camera.IsAreaCamera || camera.Protocol == "深视3D") && seen.Add(camera.Id))
                yield return camera;
        }
    }

    private async Task PrepareCycleCameraAsync(DeviceProfile camera, bool checking, CancellationToken token)
    {
        try
        {
            if (camera.Protocol == "深视3D")
                await DeviceRuntime.PrepareSsznAsync(camera, ProjectDirectory, token);
            else await PrepareSoftwareCameraAsync(camera, token);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            if (!checking) throw new IOException(camera.Name + "：" + error.Message, error);
            MarkInspectionOffline(camera, error);
        }
    }

    private async Task PrepareInspectionCamerasAsync(DeviceProfile[] cameras, CancellationToken token, bool checking = false)
    {
        Status = "正在准备软触发相机";
        await Task.WhenAll(cameras.Select(camera => PrepareCycleCameraAsync(camera, checking, token)));
        token.ThrowIfCancellationRequested();
        if (cameras.Any(AvailableForInspection)) Log("相机准备完成，等待检测触发");
    }

    private async Task PrepareSoftwareCameraAsync(DeviceProfile camera, CancellationToken token)
    {
        camera.Validate();
        if (camera.Protocol == DeviceProfile.OptProtocol)
        {
            await Task.Run(() => DeviceRuntime.OptCamera(camera).Prepare(camera, token));
            return;
        }
        DeviceRuntime.BeginCameraBatch();
        var batch = DeviceRuntime.CameraBatchFor(camera);
        Status = $"正在启动 {camera.Name} 取流";
        using var ready = await Task.Run(() => batch.Capture(camera, token, null, prepareOnly: true));
        token.ThrowIfCancellationRequested();
        if (ready.FailureMessage != null) throw new IOException(camera.Name + "：" + ready.FailureMessage);
    }

    private async Task<bool> PrepareAfterCaptureTimeoutAsync(IReadOnlyList<DeviceProfile> devices,
        bool stopOnFailure, CancellationToken token)
    {
        var failed = Programs.SelectMany(program => program.Operations).Where(op => op.State == OpState.Fail).ToArray();
        if (failed.Length == 0) return false;
        // A failure during setup or in another operator keeps the existing stop behavior.
        if (stopOnFailure && Status != $"运行失败：{failed[0].Name}：{failed[0].ErrorMessage}") return false;
        var cameras = new Dictionary<string, DeviceProfile>(StringComparer.Ordinal);
        foreach (var op in failed)
        {
            if (op.Driver is "ES Device Acquire" or "Capture" or SerialLightOp.DriverName &&
                op.ErrorMessage?.StartsWith(nameof(TimeoutException) + ":", StringComparison.Ordinal) == true)
            {
                var parameters = ParamBag.FromYaml(op.ParametersRaw as YamlNode);
                if (parameters.Bindings.Count == 0 && parameters.Globals.Count == 0)
                {
                    var inputs = CaptureInputs(op, devices, parameters).ToArray();
                    if (inputs.All(d => d.Enabled && d.Protocol == "海康 MVS" && d.TriggerMode == "软触发" && d.CaptureBudgetMs > 0))
                        foreach (var input in inputs) cameras.TryAdd(input.Id, input);
                }
            }
            if (stopOnFailure && op == failed[0] && cameras.Count == 0) return false;
        }
        foreach (var camera in cameras.Values)
        {
            // Wait for the expired SDK request, including disposal of any late frame. Preheating
            // issues no software trigger; only the next PLC command can start a new inspection.
            await CaptureBudget.WaitForIdleAsync(camera, token);
            await PrepareSoftwareCameraAsync(camera, token);
        }
        return cameras.Count > 0;
    }

    private static IEnumerable<DeviceProfile> CaptureInputs(Operation op, IReadOnlyList<DeviceProfile> devices, ParamBag p)
        => op.Driver switch
        {
            "ES Device Acquire" => [DeviceAcquireOp.CaptureProfile(devices, p)],
            SerialLightOp.DriverName when p.Str("Light Mode") == SerialLightOp.Linked => [SerialLightOp.Camera(devices, p)],
            "Capture" => NativeCaptureOp.CaptureProfiles(devices, p),
            _ => []
        };

    private IEnumerable<DeviceProfile> InitialSoftwareCameras(IReadOnlyList<DeviceProfile> devices)
    {
        // Only prepare unconditional, literal input. Bindings, branches, subprograms and
        // breakpoints let the normal capture operator open the device when actually reached.
        foreach (var op in Operations)
        {
            if (!op.Enabled || op.Breakpoint) break;
            var p = ParamBag.FromYaml(op.ParametersRaw as YamlNode);
            if (p.Bindings.Count > 0 || p.Globals.Count > 0) break;
            if (op.Driver == "ES Device Exchange" && p.Str("Action") == "Start / Connect" &&
                devices.Any(d => d.IsCaptureSignalSource && (d.Id == p.Str("Device") || d.Name == p.Str("Device"))))
                continue;
            return CaptureInputs(op, devices, p).Where(d => d.Enabled && d.IsAreaCamera && d.TriggerMode == "软触发")
                .DistinctBy(d => d.Id);
        }
        return [];
    }

    internal void NotifyHmiImageChanged()
    {
        // 手动导入和清空看板后，之前工件的标注和测量值都已失效。
        ClearInspectionPresentation();
        ImageChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void ClearHmiResults()
    {
        if (!CanEdit) throw new InvalidOperationException("请先停止运行再清空结果");
        ClearPreflightError();
        var globals = _engine.Context.Globals.All.ToArray();
        _engine.Reset(keepModbusClients: ReadDevices());
        ClearImageSourceLabels();
        InvalidateNativeExecution();
        foreach (var value in globals) _engine.Context.Globals.Set(value.Key, value.Value);
        PinnedOutputs.Clear();
        ResetRunDisplay("运行结果已清空");
    }

    private void ResetRunDisplay(string status)
    {
        foreach (var op in Programs.SelectMany(p => p.Operations))
        { op.State = op.Enabled ? OpState.None : OpState.Disabled; op.ErrorMessage = null; op.ElapsedMs = 0; }
        RefreshGlobalVars(); RefreshSelectedOutputs();
        RunTimeMilliseconds = 0;
        RunTimeText = "运行时间:0 ms";
        Status = status;
        NotifyHmiImageChanged();
    }

    internal bool SetHmiVariable(string name, object value, out string error)
    {
        error = "";
        if (!CanEdit) { error = "请先暂停运行再修改变量"; return false; }
        var variable = SelectedProgram?.Variables.FirstOrDefault(v => v.Name == name);
        if (variable == null && !_engine.Context.Globals.All.ContainsKey(name))
        { error = "绑定的全局变量不存在：" + name; return false; }
        var previous = _engine.Context.Globals.Get(name);
        var type = variable?.Type ?? GlobalValue.InferType(previous);
        if(type==null){error="变量类型无法确定，请先在全局变量中声明类型："+name;return false;}
        var text = value is IList ? GlobalValue.Text(value) : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        object parsed;
        if (type.EndsWith("[]", StringComparison.Ordinal))
        {
            try { parsed=GlobalValue.Parse(type,text); }
            catch(ArgumentException ex) { error=ex.Message; return false; }
        }
        else
        switch (type.ToLowerInvariant())
        {
            case "int":
                if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
                { error = "请输入 32 位整数"; return false; }
                parsed = integer; break;
            case "float": case "double":
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
                { error = "请输入有限数值"; return false; }
                parsed = number; break;
            case "bool":
                if (text is "1" or "0") parsed = text == "1";
                else if (bool.TryParse(text, out var boolean)) parsed = boolean;
                else { error = "请输入 true 或 false"; return false; }
                break;
            default: parsed = text; break;
        }
        if (UseNativeKernel && !WriteNativeGlobal(name, type, parsed, out error)) return false;
        if (UseNativeKernel && variable != null)
        {
            var defaultText = parsed is bool boolean ? boolean ? "true" : "false" : Convert.ToString(parsed, CultureInfo.InvariantCulture) ?? "";
            if (variable.Default != defaultText)
            {
                BeforeEdit();
                foreach (var program in Programs)
                {
                    foreach (var definition in program.Variables.Where(item => item.Name == name)) definition.Default = defaultText;
                    if (HmiYamlGet(program.Root, "programs") is YamlMappingNode rawPrograms && HmiYamlGet(rawPrograms, "variables") is YamlSequenceNode definitions)
                        foreach (var definition in definitions.Children.OfType<YamlMappingNode>())
                            if ((HmiYamlGet(definition, "name") as YamlScalarNode)?.Value == name)
                                definition.Children[new YamlScalarNode("default")] = new YamlScalarNode(defaultText);
                }
                AfterEdit();
            }
        }
        _engine.Context.Globals.Set(name, parsed);
        RefreshGlobalVars();
        return true;
    }

    internal bool SaveHmiParameters()
    {
        if (!CanEdit || !ApplyParameters()) return false;
        BeforeEdit();
        foreach (var program in Programs)
        {
            foreach (var variable in program.Variables)
            {
                var value = _engine.Context.Globals.Get(variable.Name);
                variable.Default = value is bool b ? (b ? "true" : "false") : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            }
            if (HmiYamlGet(program.Root, "programs") is not YamlMappingNode programs ||
                HmiYamlGet(programs, "variables") is not YamlSequenceNode variables) continue;
            foreach (var node in variables.Children.OfType<YamlMappingNode>())
            {
                var variable = program.Variables.FirstOrDefault(v => v.Name == (HmiYamlGet(node, "name") as YamlScalarNode)?.Value);
                if (variable != null) node.Children[new YamlScalarNode("default")] = new YamlScalarNode(variable.Default);
            }
        }
        AfterEdit();
        return TrySave();
    }
    private static YamlNode HmiYamlGet(YamlMappingNode node, string key)
        => node != null && node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;
}

internal sealed class HmiStateChangedEventArgs : EventArgs
{
    public static readonly HmiStateChangedEventArgs Instance = new();
}

/// <summary>Snapshots completed runs so WPF never reads a pool while an operator replaces its data.</summary>
public sealed class HmiRuntimeBridge : IHmiRuntimeContext, IDisposable
{
    private readonly MainViewModel _vm;
    internal MainViewModel MonitorSource => _disposed || _disconnectedReason != null ? null : _vm;
    private readonly Dictionary<string, object> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<int, Mat> _images = new();
    private readonly Dictionary<int, PointCloud> _clouds = new();
    private readonly Dictionary<int, ProfileData> _profiles = new();
    private HashSet<Mat> _snapshotImages = new(ReferenceEqualityComparer.Instance);
    private readonly List<NativeOverlay3D> _nativeOverlays = new();
    private readonly List<Box3> _boxes = new();
    private readonly List<Text3D> _texts = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly HmiDatabase.StatisticsReader _statistics = new();
    private bool _disposed;
    private string _disconnectedReason;
    private bool _capturePending = true;
    private bool _snapshotVisible;
    private bool _poolIsCommitted;
    private HmiSnapshotSelection _selection;
    private CancellationTokenRegistration _cycleStop, _frameStop;
    public HmiRuntimeBridge(MainViewModel vm, bool captureOnCreate = true)
    {
        _vm = vm;
        vm.ImageChanged += OnCompleted;
        vm.PropertyChanged += OnPropertyChanged;
        _snapshotVisible = captureOnCreate;
        _poolIsCommitted = !vm.IsRunning;
        _cycleStop = vm.HmiCycleToken.Register(NotifyStateChanged);
        _frameStop = vm.HmiFrameToken.Register(NotifyStateChanged);
        if (_snapshotVisible && _poolIsCommitted) Capture();
    }
    public string Status => _disconnectedReason ?? _vm.Status;
    public bool IsRunning => !_disposed && (_vm.IsRunning || _vm.IsCycling);
    public IReadOnlyList<string> BindingReferences()
    {
        if (_disposed) return [];
        var references = new HashSet<string>(_values.Keys, StringComparer.OrdinalIgnoreCase) { "$runState" };
        foreach (var program in _vm.Programs)
        {
            foreach (var variable in program.Variables) references.Add(variable.Name);
            foreach (var op in program.Operations)
                foreach (var port in DriverCatalog.Get(op.Driver)?.Outputs ?? [])
                    references.Add(op.Uuid + "&" + port.Name);
        }
        // Expand completed output arrays and records with the native zero-based selector notation.
        void Expand(string prefix, object value, int depth)
        {
            if (depth > 3 || references.Count >= 3000) return;
            if (value is IDictionary<string, object> map)
                foreach (var item in map.Take(100)) { var key = prefix + "." + item.Key; references.Add(key); Expand(key, item.Value, depth + 1); }
            else if (value is IList list)
                for (var i = 0; i < Math.Min(list.Count, 100); i++) { var key = prefix + "[" + i + "]"; references.Add(key); Expand(key, list[i], depth + 1); }
        }
        foreach (var item in _values) Expand(item.Key, item.Value, 0);
        // The editor can discover completed dynamic ports without retaining every operator's image or height grid.
        if (!_vm.IsRunning && _poolIsCommitted)
            foreach (var op in _vm.HmiContext.OpOutputs)
                foreach (var item in op.Value.All)
                {
                    string key = op.Key + "&" + item.Key;
                    references.Add(key);
                    Expand(key, item.Value, 0);
                }
        return references.OrderBy(s => s.Contains('&')).ThenBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray();
    }
    public event EventHandler Changed;
    public event Action<HmiElement> OperatorEditorRequested;
    public IReadOnlyList<string> ProgramNames() => _disposed ? [] : _vm.Programs.Select(program => program.Name).ToArray();
    public IReadOnlyList<(string Id, string Name)> ProgramOperators(string program)
        => _disposed ? [] : _vm.Programs.FirstOrDefault(p => p.Name == program)?.Operations.Select(op => (op.Uuid, op.Name)).ToArray() ?? [];
    private void OnCompleted(object sender, EventArgs e)
    {
        // Loading the next camera/scan input is a preview, not a committed inspection.
        // Keep the previous complete frame until FinishRun (including pause/step) publishes.
        if (_disposed || e is ImageUpdateEventArgs { IsIntermediate: true }) return;
        _poolIsCommitted = true;
        if (e is InspectionIdleEventArgs && !_capturePending)
        {
            // 等待和回零不产生新工件。只同步状态和触发读数，保留已独立持有的完整图像及标注。
            if (RefreshPollValues() && _snapshotVisible) Changed?.Invoke(this, EventArgs.Empty);
            return;
        }
        _capturePending = true;
        if (!_snapshotVisible) return;
        Capture();
        Changed?.Invoke(this, EventArgs.Empty);
    }
    private bool RefreshPollValues()
    {
        bool changed = false;
        void Update(string key, object value)
        {
            if (_selection?.IncludesValue(key) == false || !MainViewModel.InspectionPresentation.IsScalar(value)) return;
            if (_values.TryGetValue(key, out var old) && Equals(old, value)) return;
            _values[key] = value;
            changed = true;
        }
        foreach (var (key, value) in _vm.HmiContext.Globals.All) Update(key, value);
        foreach (var (id, outputs) in _vm.HmiContext.OpOutputs)
            foreach (var (key, value) in outputs.All) Update(id + "&" + key, value);
        return changed;
    }
    internal void SetSnapshotPolicy(bool visible, HmiSnapshotSelection selection)
    {
        if (_disposed) return;
        if (!ReferenceEquals(_selection, selection)) _capturePending = true;
        _selection = selection;
        _snapshotVisible = visible;
        if (visible && _capturePending && _poolIsCommitted && !_vm.IsRunning)
        {
            Capture();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
    private void NotifyStateChanged()
    {
        if (!_disposed) Changed?.Invoke(this, HmiStateChangedEventArgs.Instance);
    }
    private void OnPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (_disposed) return;
        if (e.PropertyName == nameof(MainViewModel.IsRunning))
        {
            _frameStop.Dispose();
            _frameStop = _vm.HmiFrameToken.Register(NotifyStateChanged);
            if (_vm.IsRunning) _poolIsCommitted = false;
            else if (_snapshotVisible && _capturePending && _poolIsCommitted)
            {
                Capture();
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
        if (e.PropertyName == nameof(MainViewModel.IsCycling))
        {
            _cycleStop.Dispose();
            _cycleStop = _vm.HmiCycleToken.Register(NotifyStateChanged);
        }
        if (e.PropertyName is nameof(MainViewModel.IsRunning) or nameof(MainViewModel.IsCycling) or nameof(MainViewModel.Status))
            NotifyStateChanged();
    }
    private void Capture()
    {
        if (_disposed) return;
        // One graph per committed frame keeps outputs and their IM references
        // consistent without cloning the same dense image/cloud twice.
        using var snapshot = new ExecutionValueSnapshot();
        var images = new Dictionary<int, Mat>();
        foreach (var image in _vm.Images.All)
            if (_selection?.IncludesImage(image.Key) != false && image.Value != null && !image.Value.IsDisposed && !image.Value.Empty())
                images[image.Key] = snapshot.Copy(image.Value);
        var clouds = _vm.Clouds.All.Where(p => _selection?.IncludesCloud(p.Key) != false).ToDictionary(p => p.Key, p => snapshot.Copy(p.Value));
        var profiles = _vm.Profiles.Where(p => _selection?.IncludesProfile(p.Key) != false).ToDictionary(p => p.Key, p => snapshot.Copy(p.Value));
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        // 看板可能在完成检测时处于最小化状态，首次恢复时只剩触发算子的实时输出。
        if (_vm.WaitingPresentation is { } previous)
            foreach (var (key, value) in previous.Scalars)
                if (_selection?.IncludesValue(key) != false) values[key] = value;
        foreach (var pair in _vm.HmiContext.Globals.All)
            if (_selection?.IncludesValue(pair.Key) != false) values[pair.Key] = Snapshot(pair.Value, snapshot);
        foreach (var pair in _vm.HmiContext.OpOutputs)
            foreach (var output in pair.Value.All)
            {
                string reference = pair.Key + "&" + output.Key;
                if (_selection?.IncludesValue(reference) != false) values[reference] = Snapshot(output.Value, snapshot);
            }
        var overlays = new List<NativeOverlay3D>();
        foreach (var overlay in _vm.NativeOverlays.Where(o => _selection?.IncludesOverlays(o.ViewIndex) != false))
            overlays.Add(new NativeOverlay3D { Type = overlay.Type, ViewIndex = overlay.ViewIndex,
                Values = (Dictionary<string, object>)Snapshot(overlay.Values, snapshot), Cloud = snapshot.Copy(overlay.Cloud) });
        var boxes = new List<Box3>();
        foreach (var box in _vm.BoxOverlays.Where(b => _selection?.IncludesOverlays(b.ViewIndex) != false))
            boxes.Add(new Box3 { X1 = box.X1, Y1 = box.Y1, Z1 = box.Z1, X2 = box.X2, Y2 = box.Y2, Z2 = box.Z2,
                Color = box.Color, ViewIndex = box.ViewIndex, Label = box.Label, FillOpacity = box.FillOpacity });
        var texts = new List<Text3D>();
        foreach (var text in _vm.TextOverlays.Where(t => _selection?.IncludesOverlays(t.ViewIndex) != false))
            texts.Add(new Text3D { X = text.X, Y = text.Y, Z = text.Z, Size = text.Size, Text = text.Text,
                Color = text.Color, ViewIndex = text.ViewIndex, SizeIsPixels = text.SizeIsPixels });
        var ownedImages = snapshot.TakeImages();
        foreach (var image in _snapshotImages) image.Dispose();
        _snapshotImages = ownedImages;
        _images.Clear(); foreach (var pair in images) _images[pair.Key] = pair.Value;
        _clouds.Clear(); foreach (var pair in clouds) _clouds[pair.Key] = pair.Value;
        _profiles.Clear(); foreach (var pair in profiles) _profiles[pair.Key] = pair.Value;
        _values.Clear(); foreach (var pair in values) _values[pair.Key] = pair.Value;
        _nativeOverlays.Clear(); _nativeOverlays.AddRange(overlays);
        _boxes.Clear(); _boxes.AddRange(boxes); _texts.Clear(); _texts.AddRange(texts);
        _capturePending = false;
    }
    private static object Snapshot(object value, ExecutionValueSnapshot snapshot)
    {
        if (value is JsonNode node) return JsonValueToObject(node);
        if (value is LuaTable lua)
        {
            if (lua.Length > 0) return Enumerable.Range(1, lua.Length).Select(i => Snapshot(lua.Get((double)i), snapshot)).ToArray();
            return lua.Map.ToDictionary(p => p.Key.ToString(), p => Snapshot(p.Value, snapshot));
        }
        if (value is IDictionary dictionary)
        {
            var copy = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (DictionaryEntry entry in dictionary) copy[entry.Key.ToString()] = Snapshot(entry.Value, snapshot);
            return copy;
        }
        if (value is IEnumerable sequence && value is not string) return sequence.Cast<object>().Select(item => Snapshot(item, snapshot)).ToArray();
        return snapshot.CopyValue(value);
    }
    public object Read(string reference)
    {
        if (_disposed) return null;
        if (string.IsNullOrWhiteSpace(reference)) return null;
        if (reference.StartsWith("$io.di/", StringComparison.Ordinal) || reference.StartsWith("$io.do/", StringComparison.Ordinal))
        {
            bool output = reference[5] == 'o';
            string name = reference[7..];
            var p = _vm.ReadDevices().FirstOrDefault(d => d.Enabled && (d.Name == name || d.Id == name));
            if (p == null || !DigitalIo.Supports(p)) return null;
            var session = _vm.DeviceRuntime;
            if (p.Protocol == "虚拟 I/O") return output ? session.ReadVirtualOutputs(p) : session.ReadVirtualInputs(p);
            return session.IoStates.TryGetValue((p.Id, output), out var sample) && Environment.TickCount64 - sample.Time <= 5000 ? sample.Bits : null;
        }
        if (reference == "$runState") return !IsRunning ? "已停止" :
            _vm.HmiFrameToken.IsCancellationRequested || _vm.HmiCycleToken.IsCancellationRequested ? "停止中" : "运行中";
        if (reference == "$recipe") return LoadRecipe() is JsonObject recipe ? JsonValueToObject(recipe["recipe"]) : null;
        if (reference == "$runtime") return _vm.RunTimeMilliseconds;
        if (reference == "$cpu") return _vm.CpuText;
        if (reference == "$memory") return _vm.MemText;
        if (reference == "$logs") return _vm.Logs.Select(l => (object)new Dictionary<string, object> { ["Time"] = l.Time, ["Level"] = l.Level, ["Message"] = l.Message }).ToArray();
        if (_values.TryGetValue(reference, out var exact)) return exact;
        if (!_vm.UseNativeKernel)
        {
            var match = _values.FirstOrDefault(pair => string.Equals(pair.Key, reference, StringComparison.OrdinalIgnoreCase));
            if (match.Key != null) return match.Value;
        }
        // Selectors are native zero-based array indices, e.g. UUID&pin_position_x[0].
        var split = reference.IndexOfAny(['[', '.']);
        if (split < 0 || !_values.TryGetValue(reference[..split], out var result)) return null;
        var suffix = reference[split..];
        var matches = Regex.Matches(suffix, @"\[(\d+)\]|\.([^\.\[\]]+)");
        if (string.Concat(matches.Select(m => m.Value)) != suffix) return null;
        foreach (Match match in matches)
        {
            if (match.Groups[1].Success)
            {
                if (!int.TryParse(match.Groups[1].Value, out var i) || result is not IList list || i >= list.Count) return null;
                result = list[i];
            }
            else if (result is IDictionary<string, object> map && map.TryGetValue(match.Groups[2].Value, out var field)) result = field;
            else return null;
        }
        return result;
    }
    public bool Write(string reference, object value, out string error)
    {
        if (_disposed) { error = _disconnectedReason ?? "HMI 已关闭"; return false; }
        if (string.IsNullOrWhiteSpace(reference)) { error = "尚未绑定变量"; return false; }
        if (reference == "$runState") { error = "运行状态为只读"; return false; }
        if (reference.Contains('&') || reference.Contains('[')) { error = "算子输出为只读，请绑定可写的全局变量"; return false; }
        if (!_vm.SetHmiVariable(reference, value, out error)) return false;
        using var snapshot = new ExecutionValueSnapshot();
        _values[reference] = Snapshot(_vm.HmiContext.Globals.Get(reference), snapshot);
        _snapshotImages.UnionWith(snapshot.TakeImages());
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }
    public Mat Image(int index) => _images.GetValueOrDefault(index);
    public PointCloud Cloud(int index) => _clouds.GetValueOrDefault(index);
    public ProfileData Profile(int index) => _profiles.GetValueOrDefault(index);
    public IReadOnlyList<NativeOverlay3D> NativeOverlays(int index) => _nativeOverlays.Where(o => o.ViewIndex < 0 || o.ViewIndex == index).ToArray();
    public IReadOnlyList<Box3> BoxOverlays(int index) => _boxes.Where(o => o.ViewIndex < 0 || o.ViewIndex == index).ToArray();
    public IReadOnlyList<Text3D> TextOverlays(int index) => _texts.Where(o => o.ViewIndex < 0 || o.ViewIndex == index).ToArray();

    public async Task ExecuteAsync(string action, HmiElement element = null)
    {
        if (_disconnectedReason != null) throw new InvalidOperationException(_disconnectedReason);
        if (_disposed) return;
        switch (action)
        {
            case "runProgram":
            {
                if (!_vm.CanEdit) throw new InvalidOperationException("请先停止当前运行。");
                var programName = element?.GetString("option.bindPrograms");
                var program = _vm.Programs.FirstOrDefault(p => p.Name == programName) ?? throw new InvalidOperationException("未找到绑定的子程序：" + programName);
                if (!_vm.ApplyParameters()) throw new InvalidOperationException("请先修正未完成的参数编辑。");
                var previousProgram = _vm.SelectedProgram; var previousOperation = _vm.SelectedOperation;
                try { _vm.SelectedProgram = program; await _vm.RunInteractiveAsync(); }
                finally { if (_vm.CanEdit) { _vm.SelectedProgram = previousProgram; _vm.SelectedOperation = previousOperation; } }
                break;
            }
            case "openOperator":
            {
                if (!_vm.CanEdit) throw new InvalidOperationException("请先停止当前运行。");
                var programName = element?.GetString("option.bindPrograms"); var id = element?.GetString("option.bindOperatorUUID");
                if (!_vm.Programs.Any(p => p.Name == programName && p.Operations.Any(op => op.Uuid == id))) throw new InvalidOperationException("未找到绑定的程序或算子。");
                if (OperatorEditorRequested == null) throw new InvalidOperationException("当前 HMI 没有连接工具参数编辑器。");
                OperatorEditorRequested.Invoke(element); break;
            }
            case "run": case "nextSolid": case "singleStepOperation":
                if (!_vm.IsCycling) await _vm.RunInteractiveAsync(); break;
            case "step": if (!_vm.IsCycling) await _vm.RunInteractiveAsync(true); break;
            case "pause": case "stop": case "pauseCircleSolid": case "suspend": _vm.StopCommand.Execute(null); break;
            case "cycle": case "syncRounded": case "cycleOperation":
            {
                if (!_vm.CanEdit) break;
                string targetName = element?.GetString("option.bindPrograms");
                if (string.IsNullOrWhiteSpace(targetName) || targetName == _vm.SelectedProgram?.Name)
                {
                    await _vm.RunContinuouslyAsync();
                    break;
                }
                var target = _vm.Programs.FirstOrDefault(p => p.Name == targetName)
                    ?? throw new InvalidOperationException("未找到绑定的程序：" + targetName);
                if (!_vm.ApplyParameters()) throw new InvalidOperationException("请先修正未完成的参数编辑。");
                var previous = _vm.SelectedProgram; var previousOp = _vm.SelectedOperation;
                try { _vm.SelectedProgram = target; await _vm.RunContinuouslyAsync(); }
                finally { if (_vm.CanEdit) { _vm.SelectedProgram = previous; _vm.SelectedOperation = previousOp; } }
                break;
            }
            case "save": case "saveParams":
                if (!_vm.SaveHmiParameters()) throw new InvalidOperationException(_vm.Status);
                break;
            case "clear": case "TrashAltRegular": case "clearProcedureState": _vm.ClearHmiResults(); break;
            case "importImage":
                if (IsRunning) throw new InvalidOperationException("请先停止运行再上传图片");
                var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "图像|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff|所有文件|*.*" };
                if (dialog.ShowDialog() == true)
                {
                    var mat = Cv2.ImRead(dialog.FileName, ImreadModes.Unchanged);
                    if (mat.Empty()) { mat.Dispose(); throw new InvalidDataException("无法读取图像"); }
                    _vm.Images.Set(SceneIndex(element), mat);
                    _vm.NotifyHmiImageChanged();
                }
                break;
            case "saveRecipe":
                if (IsRunning) throw new InvalidOperationException("请先停止运行再保存配方");
                var recipe = LoadRecipe() ?? throw new InvalidDataException("工程未选择有效配方");
                var rows = element?.Option?["dataset"]?["data"] as JsonArray ?? throw new InvalidDataException("配方数据为空");
                recipe["recipe"] = MergeRecipeRows(recipe["recipe"] as JsonArray, rows);
                var path = _vm.HmiContext.RecipePath;
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temporary, recipe.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                    File.Move(temporary, path, true);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
                _vm.Status = "配方已保存：" + Path.GetFileName(path);
                break;
            case "mes": case "MESButton": case "mesRequest": await SendMesAsync(element); break;
            case "lens": break;
            default: throw new NotSupportedException("尚未实现的 HMI 动作：" + action);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }
    private static int SceneIndex(HmiElement element)
    {
        var value = element?.Option?["sceneIM"]?.ToString() ?? "0";
        return int.TryParse(value.Replace("IM", "", StringComparison.OrdinalIgnoreCase), out var index) ? Math.Clamp(index, 0, 31) : 0;
    }
    private JsonObject LoadRecipe()
    {
        var path = _vm.HmiContext.RecipePath;
        return !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null;
    }
    private static JsonArray MergeRecipeRows(JsonArray original, JsonArray edited)
    {
        if (original != null && edited.Count < original.Count)
            throw new InvalidDataException("配方行数不完整，保存已取消");
        var result = new JsonArray();
        for (int index = 0; index < edited.Count; index++)
        {
            if (edited[index] is not JsonObject values) throw new InvalidDataException("配方每行必须为字段集合");
            var previous = original?.ElementAtOrDefault(index) as JsonObject;
            var row = previous?.DeepClone() as JsonObject ?? new JsonObject();
            foreach (var field in values)
            {
                var kind = previous?[field.Key]?.GetValueKind();
                var text = field.Value?.ToString() ?? "";
                if (kind == JsonValueKind.Number)
                {
                    if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
                        throw new InvalidDataException($"配方第 {index + 1} 行 {field.Key} 必须为数值");
                    row[field.Key] = number;
                }
                else if (kind is JsonValueKind.True or JsonValueKind.False)
                {
                    if (!bool.TryParse(text, out var boolean)) throw new InvalidDataException($"配方第 {index + 1} 行 {field.Key} 必须为布尔值");
                    row[field.Key] = boolean;
                }
                else row[field.Key] = field.Value?.DeepClone();
            }
            result.Add(row);
        }
        return result;
    }
    public IReadOnlyList<IReadOnlyDictionary<string, object>> QueryTable(string name, DateTime? from = null, DateTime? to = null)
        => _disposed ? [] : HmiDatabase.Read(HistoryPath, name, from, to);
    public HmiInspectionCounts QueryStatistics(string name, DateTime? from = null, DateTime? to = null)
        => _disposed ? default : _statistics.Read(HistoryPath, name, from, to);
    private string HistoryPath => _vm.UseNativeKernel && _vm.NativeDatabasePath != null ? _vm.NativeDatabasePath
        : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_vm.ProjectPath.Length == 0 ? "new.aivs" : _vm.ProjectPath))!, "data.db");

    private async Task SendMesAsync(HmiElement element)
    {
        var option = element?.Option ?? throw new InvalidDataException("MES配置为空");
        var address = option["requestURL"]?.ToString() ?? "";
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new InvalidDataException("MES地址无效");
        var parameters = new JsonObject();
        if (option["requestParams"] is JsonArray array)
            foreach (var item in array.OfType<JsonObject>())
            {
                var key = item["key"]?.ToString();
                if (string.IsNullOrEmpty(key)) continue;
                var binding = item["bindParams"]?.ToString();
                parameters[key] = string.IsNullOrEmpty(binding) ? item["value"]?.DeepClone() : JsonSerializer.SerializeToNode(Read(binding));
            }
        // The bundled example addresses the original application's own variable-list endpoint.
        if (uri.IsLoopback && uri.AbsolutePath == "/api/dev/project/variables/global" && parameters["command"]?.ToString() == "list")
        {
            _vm.Status = "MES 全局变量：" + JsonSerializer.Serialize(_values.Where(p => !p.Key.Contains('&')).ToDictionary(p => p.Key, p => p.Value));
            return;
        }
        var method = new HttpMethod(option["requestType"]?.ToString() ?? "POST");
        if (method == HttpMethod.Get && parameters.Count > 0)
        {
            var builder = new UriBuilder(uri);
            var query = string.Join("&", parameters.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value?.ToString() ?? "")));
            builder.Query = string.IsNullOrEmpty(builder.Query) ? query : builder.Query.TrimStart('?') + "&" + query;
            uri = builder.Uri;
        }
        using var request = new HttpRequestMessage(method, uri);
        if (method != HttpMethod.Get) request.Content = new StringContent(parameters.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        response.EnsureSuccessStatusCode();
        _vm.Status = $"MES {(int)response.StatusCode}：{body[..Math.Min(body.Length, 2000)]}";
    }
    private static object JsonValueToObject(JsonNode node) => node switch
    {
        JsonObject obj => obj.ToDictionary(p => p.Key, p => JsonValueToObject(p.Value)),
        JsonArray arr => arr.Select(JsonValueToObject).ToArray(),
        JsonValue value when value.TryGetValue<bool>(out var boolean) => boolean,
        JsonValue value when value.TryGetValue<double>(out var number) => number,
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => node?.ToString()
    };
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _vm.ImageChanged -= OnCompleted;
        _vm.PropertyChanged -= OnPropertyChanged;
        _frameStop.Dispose();
        _cycleStop.Dispose();
        foreach (var image in _snapshotImages) image.Dispose();
        _snapshotImages.Clear();
        _images.Clear();
        _values.Clear();
        _clouds.Clear();
        _profiles.Clear();
        _nativeOverlays.Clear(); _boxes.Clear(); _texts.Clear();
        _http.Dispose();
        _statistics.Dispose();
    }
    public void Disconnect(string reason)
    {
        _disconnectedReason = reason;
        Dispose();
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

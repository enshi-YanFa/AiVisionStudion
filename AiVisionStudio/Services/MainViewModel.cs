using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks.Dataflow;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public partial class MainViewModel : INotifyPropertyChanged
{
    public ObservableCollection<ToolNode> Tools { get; } = new();
    public ObservableCollection<ProgramModel> Programs { get; } = new();
    public ObservableCollection<Operation> Operations { get; } = new();

    public RelayCommand OpenCommand
    {
        get;
    }
    public RelayCommand SaveCommand
    {
        get;
    }
    public RelayCommand SaveAsCommand
    {
        get;
    }
    public RelayCommand AddOperationCommand
    {
        get;
    }
    public RelayCommand RemoveOperationCommand
    {
        get;
    }
    public RelayCommand RunCommand
    {
        get;
    }
    public RelayCommand StepCommand
    {
        get;
    }
    public RelayCommand StopCommand
    {
        get;
    }
    public RelayCommand UndoCommand
    {
        get;
    }
    public RelayCommand RedoCommand
    {
        get;
    }
    public RelayCommand OpenRecentCommand
    {
        get;
    }
    public ObservableCollection<string> RecentProjects { get; } = new();
    private readonly string _recentFile;
    private readonly Stack<(string Yaml, string Directory)> _undo = new();
    private readonly Stack<(string Yaml, string Directory)> _redo = new();
    private string _savedDocument;
    private readonly Dictionary<(string Uuid, string Name), (string Value, string Error)> _invalidParameters = new();
    private bool _isDirty;
    public bool IsDirty
    {
        get => _isDirty; private set
        {
            _isDirty = value;
            OnPropertyChanged();
        }
    }
    private bool _isRunning;
    private CancellationTokenSource _interactiveCancellation;
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            bool wasEditable = CanEdit;
            _isRunning = value;
            OnPropertyChanged();
            if (CanEdit != wasEditable)
            {
                OnPropertyChanged(nameof(CanEdit));
                SynchronizeParameterTree();
            }
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }
    public bool CanEdit => !_disposed && !_disposeRequested && !IsRunning && !IsCycling && !IsConnectingDevices;
    private readonly ExecutionEngine _engine = new();

    /// <summary>最近一次运行的算子输出（uuid -> 变量池），供批量比对原版结果使用。</summary>
    public IReadOnlyDictionary<string, VarPool> LastOpOutputs => _engine.Context.OpOutputs;

    public MainViewModel(string settingsDirectory = null)
    {
        DeviceRuntime.HeartbeatChanged += OnHeartbeatChanged;
        DeviceRuntime.OptCleanupWarning += message => Log(message, true);
        _recentFile = Path.Combine(settingsDirectory ?? Path.Combine(AppContext.BaseDirectory, "UserData"), "recent-projects.json");
        if (DriverCatalog.Count == 0)
            DriverCatalog.Load(Path.Combine(AppContext.BaseDirectory, "Assets", "driver_defs.json"));
        _engine.QueuePreviewReady = (commit, slots) => OnUiAsync(() =>
        {
            if (HmiCycleToken.IsCancellationRequested || _disposeRequested) return;
            commit();
            _studioRunPanelsPending = true;
            if (StudioRunDisplaySuspended) return;
            RefreshSelectedOutputs();
            foreach (int slot in slots)
                ImageChanged?.Invoke(this, Images.Has(slot) ? ImageUpdateEventArgs.Loaded(slot) : ImageUpdateEventArgs.Cleared(slot));
        }).GetAwaiter().GetResult();
        _engine.LocalOperationCompleted += operation =>
        {
            // 连续预览在 FinishRun 一次发布图像和本帧识别结果，避免原图与结果图交替显示。
            if (operation == _hikPreviewSource || DeviceRuntime.FrameQueues != null ||
                (operation.Driver == "ES Device Acquire" && Operations.All(o => !o.Enabled || o == operation)) ||
                _engine.Context.Shot != null ||
                (IsCycling && DeviceRuntime.ShotReceivedAt != 0 && !CaptureDiagnostics)) return;
            IEnumerable<int> slots;
            // File images are shown with their final overlays in FinishRun. Never
            // queue a UI callback holding an image the next operator can dispose.
            if (operation.Driver == "LoadPointCloud")
            {
                var parameters = ParamBag.FromYaml(operation.ParametersRaw as YamlNode, null, _engine.Context);
                int source = parameters.Int("IM Out");
                int result = parameters.Int("Clear Result IM", -1);
                slots = result >= 0 && result != source ? [source, result] : [source];
            }
            else if (operation.State == OpState.Ok &&
                (operation.Driver is "ES Device Acquire" or "Capture" or SerialLightOp.DriverName || ImageFrameMeanOp.HasFrameInputs(operation.Driver))
                && LastOpOutputs.TryGetValue(operation.Uuid, out var output))
            {
                if (operation.Driver != "Capture" && output.Get("IM Out") is int slot)
                    slots = Enumerable.Range(slot, output.Get("BurstCount") is int count ? count : 1).ToArray();
                else
                    slots = output.All.Values.OfType<Dictionary<string, object>>()
                        .Select(channel => channel.GetValueOrDefault("IM Out")).OfType<int>().SelectMany(start => Enumerable.Range(start, output.Get("BurstCount") is int n ? n : 1)).Distinct().ToArray();
            }
            else return;
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            void Publish()
            {
                if (!StudioRunDisplaySuspended) RefreshPageResults();
                foreach (var index in slots) ImageChanged?.Invoke(this, ImageUpdateEventArgs.Loaded(index));
            }
            // A safe boundary: the worker waits while viewers copy the loaded frame.
            if (dispatcher != null && !dispatcher.CheckAccess())
                dispatcher.Invoke(Publish);
            else
                Publish();
        };
        LoadTools();
        OpenCommand = new RelayCommand(_ => Open());
        SaveCommand = new RelayCommand(_ => Save(false));
        SaveAsCommand = new RelayCommand(_ => Save(true));
        AddOperationCommand = new RelayCommand(p => AddTool(p as ToolNode));
        RemoveOperationCommand = new RelayCommand(p => RemoveOperation(p as Operation));
        RunCommand = new RelayCommand(async _ => await RunInteractiveAsync(false), _ => CanEdit && Operations.Count > 0);
        StepCommand = new RelayCommand(async _ => await RunInteractiveAsync(true), _ => CanEdit && Operations.Count > 0);
        StopCommand = new RelayCommand(async _ =>
        {
            if (IsConnectingDevices)
            {
                _startupConnection.Cancel();
                return;
            }
            _cycleCancellation?.Cancel();
            _interactiveCancellation?.Cancel();
            _engine.Stop();
            if (!IsRunning && !IsCycling && DeviceRuntime.HikCameras?.ManualRun == true)
            {
                IsRunning = true;
                try { await DeviceRuntime.EndCameraBatchAsync(); }
                finally { CompleteInteractiveRun(); }
            }
            if (UseNativeKernel && _native != null)
                try
                {
                    await _native.StopAsync();
                }
                catch (Exception ex) { Log("原版停止失败：" + ex.Message, true); }
            if (UseNativeKernel && !IsRunning)
                InvalidateNativeExecution();
            Status = IsRunning ? "正在停止运行" : "运行已停止";
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }, _ => IsRunning || IsCycling || IsConnectingDevices || IsExecutionPaused || DeviceRuntime.HikCameras?.ManualRun == true);
        UndoCommand = new RelayCommand(_ => Undo(), _ => CanEdit && _undo.Count > 0);
        RedoCommand = new RelayCommand(_ => Redo(), _ => CanEdit && _redo.Count > 0);
        OpenRecentCommand = new RelayCommand(p =>
        {
            if (p is not string path)
                return;
            try
            {
                OpenProject(path);
            }
            catch (Exception ex) { Status = "打开失败：" + ex.Message; Log(Status, true); }
        }, _ => CanEdit);
        try
        {
            if (File.Exists(_recentFile))
                foreach (var path in JsonSerializer.Deserialize<string[]>(File.ReadAllText(_recentFile)) ?? [])
                    if (File.Exists(path) && !RecentProjects.Contains(path))
                        RecentProjects.Add(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        NewProject();

    }

    // ---------------- 运行 ----------------
    internal bool HasRunCurrentProject { get; private set; }

    /// <summary>从界面启动一次运行或单步；后台计算结束后在 UI 线程统一刷新结果和释放运行状态。</summary>
    public Task RunInteractiveAsync(bool step = false) => RunInteractiveAsync(step, false);

    private async Task RunInteractiveAsync(bool step, bool configurationReady)
    {
        if (_disposeRequested || _disposed || IsRunning || IsConnectingDevices || !ApplyParameters() || Operations.Count == 0)
            return;
        if (!IsCycling && !CheckBeforeRun()) return;
        using var cancellation = DeviceRuntime.FrameQueues != null
            ? CancellationTokenSource.CreateLinkedTokenSource(HmiCycleToken)
            : new CancellationTokenSource();
        _interactiveCancellation = cancellation;
        IsRunning = true;
        var operations = Operations.ToArray();
        var index = Math.Max(0, Array.IndexOf(operations, SelectedOperation));
        var timer = System.Diagnostics.Stopwatch.StartNew();
        bool manualRun = !IsCycling && !step && !UseNativeKernel && !_engine.IsPaused;
        bool keepManualCamera = false;
        try
        {
            if (!IsCycling && !IsExecutionPaused) await AwaitModelsAsync(cancellation.Token);
            PrepareRun(configurationReady, manualRun);
            if (!IsCycling) HasRunCurrentProject = true;
            bool separate = DeviceRuntime.FrameQueues?.IndependentCall != null;
            Status = step ? "单步执行中" : separate ? "各相机独立运行中，等待硬触发" : "运行中";
            if (UseNativeKernel)
                await ExecuteNativeAsync(step, Log, cancellation.Token);
            else
                await Task.Run(() =>
            {
                if (step)
                    _engine.Step(operations, Log, index, cancellation.Token);
                else
                    _engine.Run(operations, Log, cancellation.Token);
            });
            await OnUiAsync(() =>
            {
                // FinishRun publishes ImageChanged. A stop requested by that event applies to
                // the next frame, not the result that was just delivered.
                bool interrupted = cancellation.IsCancellationRequested || IsExecutionPaused;
                if (separate || (DeviceRuntime.FrameQueues != null && cancellation.IsCancellationRequested))
                {
                    // 各站最新帧没有工件关联。取消时的半批图像也不能向 HMI 发布整件结果。
                    FlushLogs();
                    RefreshDeferredStudioRunPanels();
                    if (!cancellation.IsCancellationRequested)
                        DeviceRuntime.FrameQueues?.Fail("相机独立循环意外结束。");
                }
                else FinishRun(timer.Elapsed, step);
                DeviceRuntime.RunHealth?.EndFrame(ExecutionFailureCount > 0 || Status.StartsWith("运行失败", StringComparison.Ordinal)
                    ? Status : null, interrupted);
                keepManualCamera = manualRun && _engine.IsCompleted && ExecutionFailureCount == 0;
                if (cancellation.IsCancellationRequested)
                    Status = "运行已停止";
            });
            if (!IsCycling && !UseNativeKernel && !cancellation.IsCancellationRequested &&
                _engine.Context.Inspection is { PendingAlarm: not null } alarm)
                await AcknowledgeInspectionAsync(alarm, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            await OnUiAsync(() => { Status = "运行已停止"; Log(Status); });
        }
        catch (Exception ex)
        {
            await OnUiAsync(() =>
            {
                Status = "运行失败：" + ex.Message;
                DeviceRuntime.RunHealth?.EndFrame(Status, cancellation.IsCancellationRequested);
                Log(Status, true);
            });
        }
        finally { await EndInteractiveRunAsync(keepManualCamera); }
    }

    private static Task OnUiAsync(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
            return dispatcher.InvokeAsync(action).Task;
        action();
        return Task.CompletedTask;
    }

    /// <summary>运行前同步参数、设备和程序配置；后续算法只读取已确认的工程状态。</summary>
    private void ConfigureRun(bool manualRun = false)
    {
        if (!manualRun && DeviceRuntime.HikCameras?.ManualRun == true)
            DeviceRuntime.EndCameraBatch();
        _engine.ConfigurePrograms(Programs);
        _engine.Context.ProjectDir = string.IsNullOrEmpty(ProjectPath) ? AppContext.BaseDirectory : Path.GetDirectoryName(ProjectPath)!;
        // ConfigurePrograms already reads a fresh device snapshot from the shared project root.
        if (SelectedProgram?.Root is { } selectedRoot && !ReferenceEquals(selectedRoot, Programs.FirstOrDefault()?.Root))
            _engine.Context.Devices = NativeDeviceConfiguration.Read(selectedRoot);
        // ConfigurePrograms 每轮都重新读取工程。仅隔离本次自检未通过的设备，保留正常的步骤失败与结果校验。
        if (IsCycling && HasInspectionWarning)
            foreach (var device in _engine.Context.Devices)
                device.InspectionOffline = _inspectionOffline.ContainsKey(device.Id);
        DeviceRuntime.ManualCameraCapture = !UseNativeKernel && !IsCycling && !InspectionCycle.IsTrigger(Operations.FirstOrDefault());
        if (!IsCycling) StartConfiguredHeartbeats(_engine.Context.Devices);
        if (!UseNativeKernel && _engine.Context.Devices.Any(d => d.Enabled && !d.InspectionOffline && d.Protocol == "海康 MVS"))
        {
            DeviceRuntime.BeginCameraBatch();
            DeviceRuntime.HikCameras.ManualRun = manualRun;
            DeviceRuntime.HikCameras.ReuseFreeRunDevice = IsCycling;
        }
    }

    private void PrepareRun(bool configurationReady = false, bool manualRun = false)
    {
        if (IsSingleInspectionCycle) WaitingPresentation = null;
        else ClearInspectionPresentation();
        PrepareTrace();
        if (!configurationReady) ConfigureRun(manualRun);
        if (!_engine.IsPaused)
        {
            if (StudioRunDisplaySuspended) _studioRunPanelsPending = true;
            // An idle PLC poll must not blank the last accepted inspection.
            else if (!IsSingleInspectionCycle && _hikPreviewSource == null && Operations.FirstOrDefault()?.Driver != MultiShotSession.Trigger)
                RefreshPageResults(clear: true);
            _engine.Context.DrawTexts.Clear();
            _engine.Context.Texts.Clear();
            _engine.Context.Boxes.Clear();
            _engine.Context.NativeOverlays.Clear();
        }
    }

    /// <summary>把完成后的耗时、输出与图像事件交给界面，避免发布运行中的中间快照。</summary>
    private void FinishRun(TimeSpan elapsed, bool step = false)
    {
        FlushLogs();
        if (PublishInspectionWait()) return;
        RunTimeMilliseconds = UseNativeKernel && _nativeResult?.Milliseconds > 0 ? _nativeResult.Milliseconds : elapsed.TotalMilliseconds;
        if (_hikPreviewSource != null) RecordHikPreviewFrame();
        _studioRunPanelsPending = true;
        RefreshDeferredStudioRunPanels();
        if (StudioRunDisplaySuspended && (Operations.FirstOrDefault()?.Driver == MultiShotSession.Trigger ||
            SelectedProgram?.PageResultFields.Any(f => f.Output == "Part Result") == true))
            RefreshPageResults();
        Status = UseNativeKernel
            ? IsExecutionPaused ? $"原版内核已暂停：第 {_nativeResult.ProgramCounter} 步" : $"原版内核运行结束：OK {Programs.SelectMany(p => p.Operations).Count(o => o.State == OpState.Ok)} / NG {ExecutionFailureCount}"
            : _engine.IsPaused ? $"已暂停：{_engine.NextOperation?.Name}" : $"运行结束：OK {_engine.LastOkCount} / NG {_engine.LastFailCount}";
        if (!UseNativeKernel && _engine.NextOperation != null && Operations.Contains(_engine.NextOperation))
            SelectedOperation = _engine.NextOperation;
        if (ExecutionFailureCount > 0 && !Clouds.All.Any(p => p.Value?.Count > 0) && !Images.All.Any(p => p.Value != null && !p.Value.Empty()) && !Profiles.Any(p => p.Value.Count > 0))
        {
            var failed = Programs.SelectMany(p => p.Operations).FirstOrDefault(o => o.State == OpState.Fail);
            if (failed != null)
                Status = $"运行失败：{failed.Name}：{failed.ErrorMessage}";
        }
        if (!UseNativeKernel && !_engine.IsPaused && _engine.IsCompleted)
        {
            var inspections = Operations.Where(o => o.Driver is "Ring Weld Inspection" or "Ring Weld 3D Inspection" || o.Driver.StartsWith("Seal "))
                .Where(o => LastOpOutputs.TryGetValue(o.Uuid, out var report) && report.Get("InspectionCompleted") is true)
                .Select(o => o.Driver is "Seal Directional Height" or "Seal Face Height"
                    ? $"{(o.Driver == "Seal Face Height" ? "平面测高" : "剖面测高")} {LastOpOutputs[o.Uuid].Get("measurement_status")}"
                    : (o.Driver.StartsWith("Seal ") ? "Seal " : o.Driver == "Ring Weld Inspection" ? "2D " : "3D ") +
                    (LastOpOutputs[o.Uuid].Get(o.Driver.StartsWith("Seal ") ? "Seal.State" : o.Driver == "Ring Weld Inspection" ? "Weld.State" : "Weld3D.State")?.ToString() ?? "未知")).ToArray();
            // 连续运行通过“运行失败”识别需停止的流程，保留原有终止状态。
            if (inspections.Length > 0 || !Status.StartsWith("运行失败", StringComparison.Ordinal))
                inspections = inspections.Concat(Operations.Where(o => IsDeepLearningInspection(o.Driver))
                    .Select(DeepLearningInspectionSummary).OfType<string>()).ToArray();
            if (inspections.Length > 0)
                Status = $"执行完成（工具失败 {_engine.LastFailCount}） · {string.Join(" / ", inspections)}";
        }
        if (!UseNativeKernel && _engine.IsCompleted && _engine.Context.Inspection == null && ExecutionFailureCount == 0 &&
            InspectionDisplay is { } display && SelectedProgram?.PageResultFields.Any(f => f.Output == "Part Result") == true)
            Status = $"整件 {display.Decision}  ·  步骤成功 {_engine.LastOkCount}  ·  执行错误 {_engine.LastFailCount}";
        if (!UseNativeKernel && _engine.IsCompleted && _engine.Context.Inspection is { } cycle)
            Status = cycle.Accepted && cycle.Multi == null ? "检测完成，等待触发回零" : cycle.Message;
        if (!UseNativeKernel && !IsCycling && _engine.Context.Inspection == null && (step || ExecutionFailureCount > 0))
            ExplainManualRun(step);
        ImageChanged?.Invoke(this, EventArgs.Empty);
    }

    // 仅解释调试时的错误。单步不能隐式触发设备，也不能复用磁盘上的点云来填空。
    private void ExplainManualRun(bool step)
    {
        var failed = Operations.FirstOrDefault(o => o.State == OpState.Fail);
        if (failed?.Driver is "SavePointCloud" or "Production Archive" ||
            failed?.Driver == "Value Setting" && ParamBag.FromYaml(failed.ParametersRaw as YamlNode)
                .Bindings.Values.Any(b => b.Var == "Saved File"))
        {
            Status = $"运行失败：{failed.Name}：{failed.ErrorMessage}";
            return;
        }
        if (!step) return;
        var grid = Operations.FirstOrDefault(o => o.Driver == "3D XY Height Grid" && o.State is OpState.Ok or OpState.Fail);
        if (grid == null || failed != null && failed != grid) return;
        var capture = Operations.TakeWhile(o => o != grid).LastOrDefault(o => o.Enabled);
        if (capture is not { Driver: "ES Device Acquire", State: OpState.None } ||
            LiteralImageSlot(grid, "IM In") is not int slot || LiteralImageSlot(capture, "IM Out") != slot) return;
        if (Clouds.Get(slot) == null)
            Status = $"IM{slot} 输入点云为空。单步跳过了“{capture.Name}”，请先停止，再从该采集步骤运行。直连无需先另存点云。";
        else if (grid.State == OpState.Ok)
            Status = $"单步使用 IM{slot} 已有点云，未执行“{capture.Name}”。{Status}";
    }

    // Runtime consumers read the engine pools. These collections are projections for the studio window.
    internal bool StudioRunDisplaySuspended { get; set; }
    private bool _studioRunPanelsPending;

    internal void RefreshDeferredStudioRunPanels()
    {
        if (StudioRunDisplaySuspended || !_studioRunPanelsPending) return;
        _studioRunPanelsPending = false;
        var rate = _previewRate.Fps > 0 ? $"    采集帧率 {_previewRate.Fps:0.00} 帧/秒" : "";
        RunTimeText = $"运行时间:{RunTimeMilliseconds:0.000}ms{rate}";
        RefreshGlobalVars();
        RefreshSelectedOutputs();
        OnPropertyChanged(nameof(DrawText));
        OnPropertyChanged(nameof(DrawTextVisible));
    }

    /// <summary>从本次算子输出读取工件判定；加载失败时优先显示对应输入窗口的原始错误。</summary>
    private string DeepLearningInspectionSummary(Operation operation)
    {
        if (UseNativeKernel || !IsDeepLearningInspection(operation.Driver)) return null;
        if (operation.IsFail)
        {
            var cause = operation;
            int? input = LiteralImageSlot(operation, "IM In");
            if (input.HasValue && !Images.Has(input.Value))
            {
                var loader = Operations.TakeWhile(o => o != operation)
                    .LastOrDefault(o => o.Driver == "LoadImage" && o.State is (OpState.Fail or OpState.Ok)
                        && LiteralImageSlot(o, "IM Out") == input);
                if (loader?.IsFail == true) cause = loader;
            }
            return $"{cause.Name}失败：{cause.ErrorMessage}";
        }
        if (operation.State == OpState.Ok && LastOpOutputs.TryGetValue(operation.Uuid, out var report)
            && report.Get("InspectionCompleted") is true && report.Get("State") is string state)
        {
            if (operation.Driver == "ONNX Segmentation" && state == "已推理")
                return $"{operation.Name} · 仅推理 · 候选 {report.Get("Candidate Count")} 个 · {report.Get("Provider")}";
            if (operation.Driver == "HALCON DL Inference" && state == "已推理")
                return $"{operation.Name} · 推理完成 · {report.Get("Class Name") ?? report.Get("Model Type")} · {report.Get("Provider")}";
            return report.Get("DefectCount") is int count ? $"{operation.Name} · 工件 {state} · 缺陷候选 {count} 个" : $"{operation.Name} · 工件 {state}";
        }
        return null;

    }

    // 仅用确定的固定槽位归因；绑定槽位的失败沿用该算子的实际错误。
    private static int? LiteralImageSlot(Operation op, string field)
    {
        var bag = ParamBag.FromYaml(op.ParametersRaw as YamlNode);
        return bag.Bindings.ContainsKey(field) || bag.Globals.ContainsKey(field) ? null : bag.Int(field);
    }

    /// <summary>同步运行入口，供批处理和验证工具使用；支持可选的整次运行截止时间。</summary>
    public void RunAll(TimeSpan? timeout = null)
    {
        if (!CanEdit)
            return;
        if (!ApplyParameters())
            return;
        if (Operations.Count == 0)
        {
            Status = "运行列表为空";
            return;
        }
        if (!CheckBeforeRun()) return;
        using var cancel = new CancellationTokenSource();
        if (timeout is { } limit)
            cancel.CancelAfter(limit);
        _interactiveCancellation = cancel;
        IsRunning = true;
        try
        {
            PrepareRun();
            Log($"开始全部运行（{Operations.Count} 个算子）");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (UseNativeKernel)
                ExecuteNativeAsync(false, Log, cancel.Token).GetAwaiter().GetResult();
            else
                _engine.Run(Operations, Log, cancel.Token);
            sw.Stop();
            FinishRun(sw.Elapsed);
            if (SelectedOperation == null && Operations.Count > 0)
                SelectedOperation = Operations[0];
        }
        finally { EndInteractiveRun(); }
    }

    /// <summary>执行当前单步位置，并保留调度器的暂停现场供下一次继续。</summary>
    public void RunStep()
    {
        if (!CanEdit)
            return;
        if (!ApplyParameters())
            return;
        if (Operations.Count == 0)
            return;
        if (!CheckBeforeRun()) return;
        using var cancel = new CancellationTokenSource();
        _interactiveCancellation = cancel;
        IsRunning = true;
        try
        {
            var idx = SelectedOperation == null ? 0 : Operations.IndexOf(SelectedOperation);
            var op = Operations[Math.Clamp(idx, 0, Operations.Count - 1)];
            PrepareRun();
            Log($"单步执行：{op.Name}（{op.Driver}）");
            var timer = System.Diagnostics.Stopwatch.StartNew();
            if (UseNativeKernel)
                ExecuteNativeAsync(true, Log, cancel.Token).GetAwaiter().GetResult();
            else
                _engine.Step(Operations, Log, idx, cancel.Token);
            FinishRun(timer.Elapsed, step: true);
        }
        finally { EndInteractiveRun(); }
    }

    /// <summary>运行后通知界面刷新显示区。</summary>
    public event EventHandler ImageChanged;

    public ImagePool Images => _engine.Context.Images;
    public CloudPool Clouds => _engine.Context.Clouds;
    public string WriteRoot
    {
        get => _engine.Context.WriteRoot; set => _engine.Context.WriteRoot = value;
    }
    public bool IsExecutionPaused => UseNativeKernel ? _nativeResult?.Paused == true : _engine.IsPaused;
    public void RequestPause()
    {
        if (UseNativeKernel)
        {
            Status = "原版参照模式请使用停止或断点";
            return;
        }
        if (IsRunning)
        {
            _engine.RequestPause();
            Status = "将在当前工具完成后暂停";
        }
    }
    public bool IsExecutionCompleted => preflightError == null && (UseNativeKernel ? _nativeResult?.Completed == true : _engine.IsCompleted);
    public int ExecutionFailureCount => preflightError != null ? 1 : UseNativeKernel ? Programs.SelectMany(p => p.Operations).Count(o => o.State == OpState.Fail) : _engine.LastFailCount;

    // ---------------- 全局变量 / 状态栏 ----------------
    public System.Collections.ObjectModel.ObservableCollection<VarRow> GlobalVars { get; } = new();

    /// <summary>DrawText3D 写入的多行文本（显示在影像区左上）。</summary>
    /// <summary>3D 场景文字（DrawText3D 原始参数）。</summary>
    public IReadOnlyList<Text3D> TextOverlays => WaitingPresentation?.Texts ?? _engine.Context.Texts;

    /// <summary>3D 包围盒。</summary>
    public IReadOnlyList<Box3> BoxOverlays => WaitingPresentation?.Boxes ?? _engine.Context.Boxes;

    public string DrawText
    {
        get
        {
            if (WaitingPresentation != null) return WaitingPresentation.DrawText;
            if (_engine.Context.DrawTexts.Count == 0)
                return "";
            return string.Join(Environment.NewLine, _engine.Context.DrawTexts);
        }
    }

    public System.Windows.Visibility DrawTextVisible
        => string.IsNullOrEmpty(DrawText) ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

    public void RefreshGlobalVars()
    {
        RefreshPageResults();
        GlobalVars.Clear();

        // 1) 工程全局变量（programs.variables + Lua 写入）
        foreach (var kv in _engine.Context.Globals.All.OrderBy(k => k.Key))
        {
            var row = VarRow.FromOwned(kv.Key, kv.Value, signedHeight: kv.Key == "平面高差 (mm)");
            var definition = SelectedProgram?.Variables.FirstOrDefault(v => v.Name == kv.Key);
            // Lua stores scalar numbers as doubles; the project owns the declared variable type.
            if (definition != null && (GlobalValue.Types.Contains(row.Type) || row.Type == "array"))
                row.Type = definition.Type;
            GlobalVars.Add(row);
        }
    }

    public string ProjectName => string.IsNullOrEmpty(ProjectPath) ? "未打开工程" : Path.GetFileName(ProjectPath);
    public string StatusPath => string.IsNullOrEmpty(ProjectPath) ? "工程地址:(未打开)" : $"工程地址:{ProjectPath}";

    private string _runTime = "运行时间:0 ms";
    public double RunTimeMilliseconds
    {
        get; private set;
    }
    public string RunTimeText
    {
        get => _runTime; set
        {
            _runTime = value;
            OnPropertyChanged();
        }
    }

    private string _cpu = "CPU:0%";
    public string CpuText
    {
        get => _cpu; set
        {
            _cpu = value;
            OnPropertyChanged();
        }
    }

    private string _mem = "系统内存:0/0 GB";
    public string MemText
    {
        get => _mem; set
        {
            _mem = value;
            OnPropertyChanged();
        }
    }

    private string _auth = "本地模式";
    public string AuthText
    {
        get => _auth; set
        {
            _auth = value;
            OnPropertyChanged();
        }
    }

    private string _backendPort = "";
    public string BackendPortText
    {
        get => _backendPort; set
        {
            _backendPort = value;
            OnPropertyChanged();
        }
    }

    private bool _disposeRequested;
    private bool _disposed;
    /// <summary>结束运行生命周期；若关闭窗口期间请求释放，则在任务退出后统一清理。</summary>
    private async Task EndInteractiveRunAsync(bool keepManualCamera = false)
    {
        try
        {
            if (!IsCycling && (!keepManualCamera || _disposeRequested || _interactiveCancellation?.IsCancellationRequested == true ||
                DeviceRuntime.HikCameras?.CanRetainForManualRun != true))
                await DeviceRuntime.EndCameraBatchAsync();
        }
        finally { await OnUiAsync(CompleteInteractiveRun); }
    }

    private void EndInteractiveRun()
    {
        try { if (!IsCycling) DeviceRuntime.EndCameraBatch(); }
        finally { CompleteInteractiveRun(); }
    }

    private void CompleteInteractiveRun()
    {
        DeviceRuntime.ManualCameraCapture = false;
        FlushLogs();
        _interactiveCancellation = null;
        IsRunning = false;
        // 单步暂停会在本轮结果发布后选中下一行，取消运行也可能没有经过 FinishRun。
        if ((_selectedOutputsPending || _pinnedOutputPending) && !_disposeRequested && !StudioRunDisplaySuspended)
            RefreshSelectedOutputs(refreshPanel: _pinnedOutputPending);
        if (_disposeRequested && !IsCycling)
            DisposeIdleResources();
    }
    /// <summary>先请求停止；有运行任务时延迟释放其仍在使用的图像、设备和内核。</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposeRequested = true;
        _startupConnection?.Cancel();
        _cycleCancellation?.Cancel();
        _interactiveCancellation?.Cancel();
        _engine.Stop();
        if (!IsRunning && !IsConnectingDevices && !IsCycling)
            DisposeIdleResources();
    }
    /// <summary>仅在空闲时执行一次资源释放，避免停止和关闭之间重复释放缓冲区。</summary>
    private void DisposeIdleResources()
    {
        if (_disposed)
            return;
        _disposed = true;
        _native?.Dispose();
        ClearInspectionPresentation();
        _engine.Reset();
        ClearImageSourceLabels();
    }

    public string GetImageSourceLabel(int slot) => _engine.Context.InputSourceLabels.GetValueOrDefault(slot) ?? "";
    internal void ClearImageSourceLabels() => _engine.Context.InputSourceLabels.Clear();

    // ---------------- 工具列表 ----------------
    private readonly List<ToolNode> _allTools = new();
    private string _lastSearch;

    private void LoadTools()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "tools.json");
        if (!File.Exists(path))
            return;
        var json = File.ReadAllText(path);
        using var doc = JsonDocument.Parse(json);
        foreach (var top in doc.RootElement.EnumerateArray())
        {
            var node = ReadTool(top);
            if (node.Label == "Logic")
                foreach (var end in node.Children.Where(n => n.Label == "End Loop").ToArray())
                    node.Children.Remove(end);
            if (node.Label == "2D")
                node.IsExpanded = true;
            _allTools.Add(node);
            Tools.Add(node);
        }
    }

    /// <summary>按关键字过滤工具树（组内无匹配则整组隐藏）。</summary>
    public void RefreshSearch(string text)
    {
        var q = (text ?? "").Trim();
        if (string.Equals(q, _lastSearch, StringComparison.OrdinalIgnoreCase))
            return;
        _lastSearch = q;
        Tools.Clear();
        if (q.Length == 0)
        {
            foreach (var t in _allTools)
                Tools.Add(t);
            return;
        }
        foreach (var t in _allTools)
        {
            var hit = Filter(t, q);
            if (hit != null)
                Tools.Add(hit);
        }
    }

    private static ToolNode Filter(ToolNode n, string q)
    {
        if (n.IsLeaf)
            return n.Label.Contains(q, StringComparison.OrdinalIgnoreCase)
                   || (n.Cn ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                   || n.Label == "Mark" && ("标签".Contains(q) || "Label".Contains(q, StringComparison.OrdinalIgnoreCase)) ? n : null;

        var copy = new ToolNode { Label = n.Label, Cn = n.Cn, Depth = n.Depth, IsExpanded = true };
        bool categoryMatch = n.Label.Contains(q, StringComparison.OrdinalIgnoreCase) || (n.Cn ?? "").Contains(q, StringComparison.OrdinalIgnoreCase);
        foreach (var c in n.Children)
        {
            var f = categoryMatch ? c : Filter(c, q);
            if (f != null)
                copy.Children.Add(f);
        }
        return copy.Children.Count > 0 ? copy : null;
    }

    private static ToolNode ReadTool(JsonElement e, int depth = 0)
    {
        var node = new ToolNode
        {
            Depth = depth,
            Label = e.TryGetProperty("driver", out var driver) ? driver.GetString()
                : e.TryGetProperty("label", out var l) ? l.GetString() : "",
            Cn = e.TryGetProperty("cn", out var c) ? c.GetString() : ""
        };
        if (string.IsNullOrWhiteSpace(node.Cn) || node.Cn == node.Label)
            node.Cn = DriverCatalog.Translate(node.Label);
        if (e.TryGetProperty("children", out var kids))
            foreach (var k in kids.EnumerateArray())
                node.Children.Add(ReadTool(k, depth + 1));
        return node;
    }

    // ---------------- 工程 ----------------
    private string _projectPath = "";
    public string ProjectPath
    {
        get => _projectPath;
        private set
        {
            _projectPath = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProjectTitle));
            OnPropertyChanged(nameof(ProjectName));
            OnPropertyChanged(nameof(StatusPath));
        }
    }

    public string ProjectTitle => string.IsNullOrEmpty(ProjectPath) ? "new project" : Path.GetFileName(ProjectPath);

    private ProgramModel _selectedProgram;
    public ProgramModel SelectedProgram
    {
        get => _selectedProgram;
        set
        {
            if (!CanEdit)
                return;
            if (ReferenceEquals(_selectedProgram, value))
                return;
            if (DeviceRuntime.HikCameras?.ManualRun == true) DeviceRuntime.EndCameraBatch();
            SelectedOperation = null;
            ClearInspectionPresentation();
            _selectedProgram = value;
            OnPropertyChanged();
            Operations.Clear();
            if (value != null)
                foreach (var op in value.Operations)
                    Operations.Add(op);
            RefreshPageResults(clear: true);
            Renumber();
        }
    }




    // 打开成功时传入 null，保存成功时传入原路径，以便另存为时保留当前 HMI。
    internal event Action<string> ProjectFileReady;

    /// <summary>加载工程并重建程序、变量和设备配置；相机连接由实际采集时创建。</summary>
    public void OpenProject(string path) => LoadProject(path, null);

    internal void RestoreProjectBackup(string backup)
    {
        if (string.IsNullOrEmpty(ProjectPath) || !backup.EndsWith(".aivs.bak", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(Path.GetFullPath(backup)), ProjectFile.BackupDirectory(ProjectPath), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择当前工程的备份文件。");
        LoadProject(ProjectPath, backup);
    }

    private void LoadProject(string path, string backup)
    {
        if (!CanEdit)
            throw new InvalidOperationException("请先停止运行再打开工程。");
        var programs = ProjectFile.Load(backup ?? path);
        _pendingNativeGlobals.Clear();
        if (programs.Count == 0)
            throw new InvalidDataException("工程不包含 programs.define 程序定义。");
        HasRunCurrentProject = false;
        LastRunHealth = null;
        _invalidParameters.Clear();
        _nodeDrafts.Clear();
        ClearPreflightError();
        _engine.Reset();
        ClearImageSourceLabels();
        InvalidateNativeExecution();
        PinOperationOutputs(null);
        SelectedProgram = null;
        Programs.Clear();
        foreach (var p in programs)
            Programs.Add(p);
        ProjectPath = path;
        SelectedProgram = Programs.FirstOrDefault(p => p.IsDefault) ?? Programs.FirstOrDefault(p => p.Name == "main") ?? Programs.FirstOrDefault();

        // 全局变量：按工程定义初始化默认值
        _engine.Context.Globals.Clear();
        var sel = SelectedProgram;
        if (sel != null)
            foreach (var v in sel.Variables)
                _engine.Context.Globals.Set(v.Name, ParseDefault(v.Type, v.Default));
        RefreshRecipePath();
        RefreshGlobalVars();
        _undo.Clear();
        _redo.Clear();
        // 恢复只加载到内存，仍从原工程目录解析模型和配方，由用户确认保存。
        _savedDocument = backup == null ? ProjectFile.Serialize(Programs) : null;
        IsDirty = backup != null;
        RememberProject(path);
        RunTimeMilliseconds = 0;
        RunTimeText = "运行时间:0 ms";
        Status = $"已打开：{ProjectName}";
        StartProjectWarmup();
        ImageChanged?.Invoke(this, EventArgs.Empty);
        ProjectFileReady?.Invoke(null);
    }

    private static object ParseDefault(string type, string text)
    {
        if (type?.EndsWith("[]") == true)
            return GlobalValue.Parse(type, string.IsNullOrWhiteSpace(text) ? "[]" : text);
        if (string.IsNullOrEmpty(text))
            return null;
        switch ((type ?? "").ToLowerInvariant())
        {
            case "int":
                return int.TryParse(text, out var i) ? i : 0;
            case "float":
            case "double":
                return double.TryParse(text, System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0.0;
            case "bool":
                return bool.TryParse(text, out var b) && b;
            default:
                return text;
        }
    }

    private void RefreshRecipePath()
    {
        var recipe = SelectedProgram?.RecipePath;
        var directory = string.IsNullOrEmpty(ProjectPath) ? AppContext.BaseDirectory : Path.GetDirectoryName(Path.GetFullPath(ProjectPath))!;
        _engine.Context.RecipePath = string.IsNullOrEmpty(recipe) ? "" : Path.GetFullPath(Path.IsPathRooted(recipe) ? recipe : Path.Combine(directory, recipe));
    }

    private void Open()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "ES-Vision 工程 (*.aivs)|*.aivs|所有文件 (*.*)|*.*",
            Title = "打开工程"
        };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                OpenProject(dlg.FileName);
            }
            catch (Exception ex) { Status = "打开失败：" + ex.Message; Log(Status, true); }
        }
    }

    private void Save(bool saveAs) => TrySave(saveAs);

    public bool TrySave(bool saveAs = false)
    {
        if (!CanEdit)
        {
            Status = "请先停止运行再保存工程";
            return false;
        }
        if (!ApplyParameters())
            return false;
        var path = ProjectPath;
        var readOnly = !string.IsNullOrEmpty(path) && new FileInfo(path) is { Exists: true, IsReadOnly: true };
        var choosePath = saveAs || string.IsNullOrEmpty(path) || readOnly;
        while (true)
        {
            if (choosePath)
            {
                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Filter = "ES-Vision 工程 (*.aivs)|*.aivs",
                    FileName = readOnly ? Path.GetFileNameWithoutExtension(path) + " - 副本.aivs"
                        : string.IsNullOrEmpty(path) ? "new project.aivs" : Path.GetFileName(path),
                    Title = readOnly ? "原工程为只读，请另存为" : "保存工程"
                };
                if (readOnly) dlg.InitialDirectory = ProjectDirectory;
                if (dlg.ShowDialog() != true)
                {
                    Status = "已取消保存";
                    return false;
                }
                path = dlg.FileName;
            }
            if (SaveProject(path, out var writeFailed)) return true;
            if (!writeFailed || System.Windows.MessageBox.Show(
                $"{Status}\n{path}\n\n是否另存为其他文件？", "工程未保存",
                System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning) != System.Windows.MessageBoxResult.Yes)
                return false;
            choosePath = true;
            readOnly = false;
        }
    }

    public bool SaveProject(string path) => SaveProject(path, out _);

    private bool SaveProject(string path, out bool writeFailed)
    {
        writeFailed = false;
        if (!CanEdit)
        {
            Status = "请先停止运行再保存工程";
            return false;
        }
        if (!ApplyParameters())
            return false;
        try
        {
            var oldPath = ProjectPath;
            var oldDirectory = string.IsNullOrEmpty(ProjectPath) ? null : ProjectDirectory;
            if (!ProjectFile.SaveWithInputPaths(path, Programs, oldDirectory))
                throw new InvalidDataException("没有可写的工程结构");
            ProjectPath = Path.GetFullPath(path);
            if (oldDirectory != null && Path.GetRelativePath(oldDirectory, ProjectDirectory) != ".")
                LoadParams();
            RefreshRecipePath();
            _savedDocument = ProjectFile.Serialize(Programs);
            IsDirty = false;
            RememberProject(ProjectPath);
            Status = $"已保存：{ProjectName}    {DateTime.Now:HH:mm:ss}";
            ProjectFileReady?.Invoke(oldPath);
            return true;
        }
        catch (Exception ex)
        {
            writeFailed = ex is UnauthorizedAccessException or IOException;
            Status = "保存失败：" + ex.Message;
            Log(Status, true);
            return false;
        }
    }

    public void NewProject()
    {
        if (!CanEdit)
        {
            Status = "请先停止运行再新建工程";
            return;
        }
        HasRunCurrentProject = false;
        _pendingNativeGlobals.Clear();
        LastRunHealth = null;
        _invalidParameters.Clear();
        _nodeDrafts.Clear();
        ClearPreflightError();
        ModelWarmup = Task.CompletedTask;
        _engine.Reset();
        ClearImageSourceLabels();
        InvalidateNativeExecution();
        PinOperationOutputs(null);
        SelectedProgram = null;
        Programs.Clear();
        foreach (var program in ProjectFile.Create())
            Programs.Add(program);
        ProjectPath = "";
        SelectedProgram = Programs[0];
        RefreshRecipePath();
        _undo.Clear();
        _redo.Clear();
        _savedDocument = ProjectFile.Serialize(Programs);
        IsDirty = false;
        ClearLogs();
        RefreshGlobalVars();
        Status = "新建工程";
        RunTimeMilliseconds = 0;
        RunTimeText = "运行时间:0 ms";
        ImageChanged?.Invoke(this, EventArgs.Empty);

    }

    private void RememberProject(string path)
    {
        path = Path.GetFullPath(path);
        foreach (var existing in RecentProjects.Where(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase)).ToArray())
            RecentProjects.Remove(existing);
        RecentProjects.Insert(0, path);
        while (RecentProjects.Count > 10)
            RecentProjects.RemoveAt(RecentProjects.Count - 1);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_recentFile)!);
            File.WriteAllText(_recentFile, JsonSerializer.Serialize(RecentProjects));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log("最近工程列表未保存：" + ex.Message, true); }
    }

    /// <summary>编辑事务开始前保存整份工程快照，一次用户操作对应一次撤销。</summary>
    private void BeforeEdit()
    {
        var snapshot = ProjectFile.Serialize(Programs);
        if (snapshot != null)
            _undo.Push((snapshot, string.IsNullOrEmpty(ProjectPath) ? null : ProjectDirectory));
        _redo.Clear();
    }

    /// <summary>编辑提交后废弃旧的执行位置并更新脏状态，防止按过时配置继续流程。</summary>
    private void AfterEdit()
    {
        if (DeviceRuntime.HikCameras?.ManualRun == true) DeviceRuntime.EndCameraBatch();
        ClearPreflightError();
        InvalidateNativeExecution();
        _engine.InvalidateExecution();
        _engine.ConfigurePrograms(Programs);
        if (_lastInspection != null)
        {
            bool refresh = WaitingPresentation != null;
            ClearInspectionPresentation();
            if (refresh) ImageChanged?.Invoke(this, EventArgs.Empty);
        }
        RefreshPageResults(clear: true);
        IsDirty = _invalidParameters.Count > 0 || _nodeDrafts.Count > 0 || ProjectFile.Serialize(Programs) != _savedDocument;
        RefreshFlowSummaries();
        ReconcilePinnedOperation();
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    public void Undo() => RestoreHistory(_undo, _redo);
    public void Redo() => RestoreHistory(_redo, _undo);

    private void RestoreHistory(Stack<(string Yaml, string Directory)> from, Stack<(string Yaml, string Directory)> to)
    {
        if (!CanEdit)
            return;
        if (from.Count == 0)
            return;
        _invalidParameters.Clear();
        _nodeDrafts.Clear();
        var selectedName = SelectedProgram?.Name;
        var selectedId = SelectedOperation?.Uuid;
        var previousVariables = SelectedProgram?.Variables.ToArray() ?? Array.Empty<GlobalVarDef>();
        var history = from.Peek();
        var programs = ProjectFile.Parse(history.Yaml);
        foreach (var change in ProjectFile.InputPathChanges(programs, history.Directory, ProjectDirectory))
            change.Node.Value = change.After;
        to.Push((ProjectFile.Serialize(Programs), string.IsNullOrEmpty(ProjectPath) ? null : ProjectDirectory));
        from.Pop();
        SelectedProgram = null;
        Programs.Clear();
        foreach (var program in programs)
            Programs.Add(program);
        SelectedProgram = Programs.FirstOrDefault(x => x.Name == selectedName) ?? Programs.FirstOrDefault();
        SelectedOperation = Operations.FirstOrDefault(x => x.Uuid == selectedId);
        AfterEdit();
        RestoreManagementAfterHistory(previousVariables);
    }

    // ---------------- 运行列表 ----------------
    public void AddTool(ToolNode node) => InsertTool(node, Operations.Count);

    public void InsertTool(ToolNode node, int index)
    {
        if (!CanEdit)
            return;
        if (node == null || !node.IsLeaf)
            return;
        BeforeEdit();
        index = Math.Clamp(index, 0, Operations.Count);
        Operation Insert(string driver, string name, int position)
        {
            var item = new Operation { Driver = driver, Version = DriverCatalog.Get(driver)?.Version ?? 1, Name = name, ParametersRaw = DefaultParameters(driver) };
            for (int suffix = 2; Operations.Any(existing => existing.Name == item.Name); suffix++)
                item.Name = name + suffix;
            if (driver == "Mark")
            {
                var used = Operations.Where(op => op.Driver == "Mark" && !FlowLabels.IsBound(op))
                    .Select(FlowLabels.Name).ToHashSet(StringComparer.Ordinal);
                string mark = item.Name;
                for (int suffix = 2; used.Contains(mark); suffix++) mark = name + suffix;
                ValuesOf(item).Children["Mark"] = new YamlScalarNode(mark);
            }
            Operations.Insert(position, item);
            if (_selectedProgram != null && position <= _selectedProgram.Operations.Count)
                _selectedProgram.Operations.Insert(position, item);
            return item;
        }
        var op = Insert(node.Label, node.Display, index);
        if (node.Label == "Loop")
            Insert("End Loop", "结束循环", index + 1);
        Renumber();
        SelectedOperation = op;
        Status = $"已添加算子：{op.Name}";
        AfterEdit();
    }

    public void MoveOperation(Operation op, int index)
    {
        if (!CanEdit)
            return;
        if (op == null)
            return;
        var from = Operations.IndexOf(op);
        if (from < 0)
            return;
        index = Math.Clamp(index, 0, Operations.Count);
        var length = op.IsBlockStart ? op.BlockEnd - from + 1 : 1;
        if (index >= from && index <= from + length)
            return;
        BeforeEdit();
        var moved = Operations.Skip(from).Take(length).ToArray();
        if (index > from) index -= length;
        foreach (var item in moved)
        {
            Operations.Remove(item);
            _selectedProgram?.Operations.Remove(item);
        }
        foreach (var item in moved)
        {
            Operations.Insert(index, item);
            _selectedProgram?.Operations.Insert(index, item);
            index++;
        }
        Renumber();
        SelectedOperation = op;
        AfterEdit();
    }

    internal Operation BlockForDeletion(Operation op)
    {
        if (op == null || !Operations.Contains(op)) return null;
        if (op.IsBlockStart) return op;
        return Operations.FirstOrDefault(start => start.IsBlockStart && start.BlockEnd == op.Index);
    }

    public void RemoveOperation(Operation op) => RemoveOperation(op, false);

    public void RemoveOperation(Operation op, bool wholeBlock)
    {
        if (!CanEdit)
            return;
        if (op == null || !Operations.Contains(op))
            return;
        var remove = new List<Operation> { op };
        if (BlockForDeletion(op) is { } start)
        {
            remove.Clear();
            for (int i = start.Index; i <= start.BlockEnd; i++)
            {
                var item = Operations[i];
                if (wholeBlock || i == start.Index || i == start.BlockEnd)
                    remove.Add(item);
                if (!wholeBlock && i > start.Index && item.IsBlockStart)
                    i = item.BlockEnd;
            }
        }
        BeforeEdit();
        var ids = remove.Select(item => item.Uuid).ToHashSet();
        if (_selectedOp != null && ids.Contains(_selectedOp.Uuid)) SelectedOperation = null;
        foreach (var item in remove)
        {
            Operations.Remove(item);
            _selectedProgram?.Operations.Remove(item);
        }
        foreach (var key in _invalidParameters.Keys.Where(k => ids.Contains(k.Uuid)).ToArray())
            _invalidParameters.Remove(key);
        foreach (var key in _nodeDrafts.Keys.Where(k => ids.Contains(k.Operation)).ToArray())
            _nodeDrafts.Remove(key);
        Renumber();
        AfterEdit();
        _engine.ClearResultsAfterDeletion(ids);
        ResetRunDisplay($"已删除算子：{op.Name}");
    }

    public void DuplicateOperation(Operation op)
    {
        if (!CanEdit)
            return;
        if (op == null || !Operations.Contains(op))
            return;
        BeforeEdit();
        var originals = Operations.Skip(op.Index).Take(op.IsBlockStart ? op.BlockEnd - op.Index + 1 : 1).ToArray();
        var idx = op.Index + originals.Length;
        var copies = CopyFlowNodes(originals);
        foreach (var item in copies)
        {
            Operations.Insert(idx, item);
            _selectedProgram?.Operations.Insert(idx, item);
            idx++;
        }
        Renumber();
        SelectedOperation = copies[0];
        AfterEdit();
    }

    public void ToggleEnabled(Operation op)
    {
        if (!CanEdit)
            return;
        if (op == null)
            return;
        BeforeEdit();
        op.Enabled = !op.Enabled;
        op.State = op.Enabled ? OpState.None : OpState.Disabled;
        AfterEdit();
        if (op == SelectedOperation || op == _pinnedOperation) RefreshSelectedOutputs(refreshPanel: op == _pinnedOperation);
    }

    public void ToggleBreakpoint(Operation op)
    {
        if (!CanEdit)
            return;
        if (op == null)
            return;
        BeforeEdit();
        op.Breakpoint = !op.Breakpoint;
        AfterEdit();
    }

    private void Renumber()
    {
        for (int i = 0; i < Operations.Count; i++)
            Operations[i].Index = i;
        LayoutBlocks();
        RefreshFlowSummaries();
    }

    // ---------------- 选中算子 / 参数面板 ----------------
    private Operation _selectedOp;
    public Operation SelectedOperation
    {
        get => _selectedOp;
        set
        {
            if (ReferenceEquals(_selectedOp, value))
                return;
            if (_selectedOp != null)
                _selectedOp.IsSelected = false;
            _selectedOp = value;
            if (_selectedOp != null)
                _selectedOp.IsSelected = true;
            // 运行中切换行时，不读取工作线程正在替换的变量池或图像。
            _selectedOutputsPending = IsRunning && _selectedOp != null;
            if (_selectedOutputsPending) SelectedOutputs.Clear();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelection));
            LoadParams();
            if (!_selectedOutputsPending) RefreshSelectedOutputs(refreshPanel: false);
        }
    }

    public bool HasSelection => _selectedOp != null;
    public ObservableCollection<ParamItem> Params { get; } = new();

    private void LoadParams()
    {
        foreach (var old in Params)
            old.PropertyChanged -= OnParameterChanged;
        Params.Clear();
        if (_selectedOp == null)
        {
            ParameterGroups.Clear();
            return;
        }
        var values = GetChild(_selectedOp.ParametersRaw as YamlMappingNode, "value") as YamlMappingNode;
        var seen = new HashSet<string>();
        var def = DriverCatalog.Get(_selectedOp.Driver);
        bool parallel = _selectedOp.Driver == "Parallel Call";
        if (parallel) seen.Add(ParallelCallSettings.LegacyConcurrency);
        if (_selectedOp.Driver == "ONNX Segmentation") seen.Add("Defect Class names"); // 旧名称覆盖参数不再显示。
        // Keep the old, unsupported coordinate fields in saved projects but
        // don't present them as inputs to the length calibration tools.
        if (_selectedOp.Driver == "2D Calib Trans")
            seen.UnionWith(["Coordinate", "Angle", "Coordinate Type", "Refresh Signal", "Coordinate Point", "Coordinate Point Display"]);
        if (_selectedOp.Driver == "2D Unit Conversion")
            seen.UnionWith(["Pixel Pitch", "Pixel Correction Equivalent", "Refresh Signal"]);
        var acquire = _selectedOp.Driver == "ES Device Acquire";
        var deviceKey = GetChild(values, "Device")?.ToString();
        var camera = acquire ? ReadDevices().FirstOrDefault(d => d.Id == deviceKey || d.Name == deviceKey) : null;
        _captureDevice = camera;
        string[] cameraFields = ["TriggerMode", "TriggerSelector", "TriggerSource", "TriggerActivation", "ExposureUs"];
        if (acquire)
            seen.UnionWith(["Action", "Request", "Value"]); // Older acquisition steps also stored exchange parameters.
        if (def != null)
        {
            foreach (var spec in def.Params)
            {
                seen.Add(spec.Name);
                if (parallel && ParallelCallSettings.IsTarget(spec.Name)) continue;
                var node = GetChild(values, spec.Name);
                if (_selectedOp.Driver == "Basic Position Fix" && spec.Name == "Use Custom Reference Point" && node == null)
                {
                    var bindings = GetChild(_selectedOp.ParametersRaw as YamlMappingNode, "bind") as YamlMappingNode;
                    var oldBase = GetChild(bindings, "Base Point") as YamlMappingNode;
                    if (GetChild(values, "Base Point") != null || ReadBoolean(oldBase, "_binded") || ReadBoolean(oldBase, "_global"))
                        node = new YamlScalarNode("true");
                }
                if (_selectedOp.Driver == "ONNX Segmentation" && spec.Name == "Min Confidence"
                    && node is YamlScalarNode threshold && string.IsNullOrWhiteSpace(threshold.Value))
                    node = null; // 旧配方的空阈值按当前默认值回显。
                if ((_selectedOp.Driver, spec.Name) is ("ONNX Segmentation", "Inference Device") or ("Seal 2D Inference", "Device")
                    && node is YamlScalarNode device && SealInferenceSession.IsGpu(device.Value))
                    node = new YamlScalarNode("GPU");
                if (acquire && spec.Field == "advance")
                {
                    if (camera?.IsAreaCamera != true || camera.IsLineScan) continue;
                    node ??= new YamlScalarNode(spec.Name switch
                    {
                        "TimeoutMs" => camera.TimeoutMs.ToString(),
                        "ExposureAuto" or "GainAuto" => "保持",
                        "Gain" => camera.Gain?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
                        _ => ""
                    });
                }
                if (acquire && spec.Field == "basic")
                {
                    if (camera?.IsAreaCamera != true)
                        continue;
                    if (camera.IsLineScan && cameraFields.Contains(spec.Name))
                        continue;
                    node ??= new YamlScalarNode(spec.Name switch
                    {
                        "AcquisitionMode" => "跟随设备",
                        "BurstCount" => "1",
                        "BurstIntervalMs" => "0",
                        "TriggerMode" => camera.TriggerMode,
                        "TriggerSource" => camera.TriggerSource,
                        "TriggerSelector" => camera.TriggerSelector,
                        "TriggerActivation" => camera.TriggerActivation,
                        "ExposureUs" => camera.ExposureUs.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        _ => throw new InvalidOperationException("未知相机参数：" + spec.Name)
                    });
                }
                if (IsDeepLearningInspection(_selectedOp.Driver) && spec.Name == "Region" && node is YamlScalarNode placeholder
                    && (string.IsNullOrWhiteSpace(placeholder.Value) || placeholder.Value is "null" or "~"))
                    node = null;
                if (spec.Type == "list" && node is YamlScalarNode emptyList
                    && (string.IsNullOrWhiteSpace(emptyList.Value) || emptyList.Value.Trim() == "~"
                        || string.Equals(emptyList.Value.Trim(), "null", StringComparison.OrdinalIgnoreCase)))
                    node = new YamlSequenceNode();
                if (ImageFrameMeanOp.HasFrameInputs(_selectedOp.Driver) && spec.Name == "IM Out")
                {
                    int total = int.TryParse(GetChild(values, "FrameCount")?.ToString(), out var count) ? Math.Clamp(count, 2, 31) : 2;
                    for (int i = 2; i < 31; i++)
                    {
                        var key = ImageFrameMeanOp.Input(i);
                        seen.Add(key);
                        if (i < total) AddParameter(key, "im", GetChild(values, key) ?? new YamlScalarNode(i.ToString()));
                    }
                    seen.UnionWith(["Count the Current Image", "Detection Area", "Detection Area Attribute"]);
                }
                node ??= DefaultNode(spec);
                AddParameter(spec.Name, spec.Type, node);
            }
            if (parallel)
            {
                // The exported schema has eight identical groups. Materialize only active
                // rows and leave any inactive targets untouched in the saved parameters.
                int count = int.TryParse(GetChild(values, "Target Count")?.ToString(), out var n)
                    ? Math.Clamp(n, 1, ParallelCallSettings.MaxTargets) : 2;
                var template = def.Params.First(p => p.Name == "Target1");
                for (int i = 1; i <= count; i++)
                {
                    string key = "Target" + i;
                    AddParameter(key, "group", GetChild(values, key) ?? DefaultNode(template));
                }
            }
        }
        if (values != null)
            foreach (var kv in values.Children)
                if (!(parallel && ParallelCallSettings.IsTarget(kv.Key.ToString())) &&
                    seen.Add(kv.Key.ToString()) && !IsUnusedDeviceField(_selectedOp.Driver, kv.Key.ToString()))
                    AddParameter(kv.Key.ToString(), kv.Value is YamlScalarNode sc ? GuessKind(kv.Key.ToString(), sc.Value ?? "") : "complex", kv.Value);
        foreach (var list in def?.Params.Where(p => p.Type == "list") ?? [])
        {
            var listItem = Params.FirstOrDefault(p => p.Name == list.Name);
            if (listItem == null || ReadItem(listItem) is not YamlSequenceNode members)
                continue;
            foreach (var member in members.Children.OfType<YamlScalarNode>())
                if (seen.Add(member.Value))
                {
                    var initial = list.Raw is { } raw && raw.TryGetProperty("value", out var template) ? template.Clone() : (JsonElement?)null;
                    AddParameter(member.Value, "group", DefaultNode(new ParamSpec { Type = "group", Children = list.Children, Default = initial }));
                }
        }
        RebuildParameterTree();
    }

    private void AddParameter(string name, string kind, YamlNode node)
    {
        // Old capture groups predate per-channel exposure and gain. Supply their
        // defaults in the editor so enabling an override also commits its value.
        if (SelectedOperation.Driver == "Capture" && name.StartsWith("Channel ", StringComparison.Ordinal)
            && node is YamlMappingNode channel
            && DriverCatalog.Get("Capture")?.Params.FirstOrDefault(p => p.Name == "Channels")?.Raw is { } metadata)
        {
            var channelDraft = (YamlMappingNode)ProjectFile.Clone(channel);
            var template = metadata.GetProperty("value");
            foreach (var setting in new[] { "Exposure", "Gain" })
                if (GetChild(channelDraft, setting) == null)
                    channelDraft.Add(setting, JsonToYaml(template.GetProperty(setting)));
            node = channelDraft;
        }
        if (node is YamlScalarNode { Value: null or "" })
        {
            var definition = DriverCatalog.Get(SelectedOperation.Driver);
            var values = GetChild(SelectedOperation.ParametersRaw as YamlMappingNode, "value") as YamlMappingNode;
            foreach (var list in definition?.Params.Where(p => p.Type == "list" && p.Children.Count > 0) ?? [])
            {
                var members = GetChild(values, list.Name) as YamlSequenceNode ?? DefaultNode(list) as YamlSequenceNode;
                if (members?.Children.Any(x => x.ToString() == name) == true)
                {
                    node = DefaultNode(new ParamSpec { Type = "group", Children = list.Children });
                    kind = "group";
                    break;
                }
            }
        }
        if (SelectedOperation.Driver == "Basic Blob Detect" && name == "Threshold Range")
        {
            var range = node as YamlMappingNode;
            node = new YamlMappingNode
            {
                { "min", GetChild(range, "min") is YamlScalarNode { Value: not (null or "") } min ? min : new YamlScalarNode("127") },
                { "max", GetChild(range, "max") is YamlScalarNode { Value: not (null or "") } max ? max : new YamlScalarNode("255") }
            };
            kind = "range";
        }
        var item = new ParamItem
        {
            Name = name,
            Kind = kind,
            IsComplex = node is not YamlScalarNode,
            Value = node is YamlScalarNode scalar ? scalar.Value ?? "" : ToYaml(node)
        };
        if (_invalidParameters.TryGetValue((SelectedOperation.Uuid, name), out var draft))
        {
            item.Value = draft.Value;
            item.Error = draft.Error;
        }
        // Resolve pre-mode projects for display only. Their original YAML stays untouched.
        if (SelectedOperation.Driver == "Basic Shape Match" && name == "Outline Mode")
        {
            var saved = GetChild(SelectedOperation.ParametersRaw as YamlMappingNode, "value") as YamlMappingNode;
            if (item.Value == "LegacyOutline" || GetChild(saved, name) == null)
            {
                bool hasModel = !string.IsNullOrWhiteSpace((GetChild(saved, "Model File") as YamlScalarNode)?.Value);
                bool allEdges = bool.TryParse((GetChild(saved, "Silhouette Only") as YamlScalarNode)?.Value, out bool outline) && !outline;
                item.Value = !hasModel ? "AutoOutline" : allEdges ? "AllEdges" : "MainOutline";
            }
        }
        item.PropertyChanged += OnParameterChanged;
        Params.Add(item);
    }

    private static YamlNode JsonToYaml(JsonElement json) => json.ValueKind switch
    {
        JsonValueKind.Object => new YamlMappingNode(json.EnumerateObject().Select(p => new KeyValuePair<YamlNode, YamlNode>(new YamlScalarNode(p.Name), JsonToYaml(p.Value)))),
        JsonValueKind.Array => new YamlSequenceNode(json.EnumerateArray().Select(JsonToYaml)),
        JsonValueKind.String => new YamlScalarNode(json.GetString()),
        JsonValueKind.Null or JsonValueKind.Undefined => new YamlScalarNode(""),
        _ => new YamlScalarNode(json.GetRawText())
    };

    private static YamlMappingNode DefaultParameters(string driver)
    {
        var definition = DriverCatalog.Get(driver);
        var values = definition?.ParameterValues is { } json ? JsonToYaml(json) as YamlMappingNode : null;
        values ??= new YamlMappingNode();
        foreach (var spec in definition?.Params ?? [])
            if (GetChild(values, spec.Name) == null && !(driver == "ES Device Acquire" && spec.Field == "basic"))
                values.Add(spec.Name, DefaultNode(spec));
        if (BoxSearch.Supports(driver))
        {
            // These apply when dragging a new tool into a program, never while opening a saved one.
            values.Children[BoxSearch.Mode] = new YamlScalarNode(BoxSearch.BoxMode);
            values.Children["Selection"] = new YamlScalarNode("Best");
            values.Children["Search Direction"] = new YamlScalarNode(driver==BoxSearch.Line?"Auto":"Forward");
            values.Children["Min Contrast"] = new YamlScalarNode("0");
            values.Children["Polarity"] = new YamlScalarNode("All");
        }
        // New measurement/reader tools should show their reference geometry and
        // decoded result immediately. Loading a saved recipe never applies these defaults.
        if (definition?.Is2D == true && (definition.ShortGroup == "Measure" || Algorithm.Impl.CodeReaderRegistration.Drivers.Contains(driver)))
            foreach (var spec in definition.Params.Where(p => p.IsRender && p.Type == "bool"))
                values.Children[new YamlScalarNode(spec.Name)] = new YamlScalarNode("true");
        if (driver == DistancePair.Lines)
        {
            // New tools must never measure the template's two arbitrary horizontal lines.
            values.Children[DistancePair.Mode] = new YamlScalarNode(DistancePair.Shortest);
            for (int i = 1; i <= 2; i++)
                values.Children[DistancePair.Input(false,i)] = new YamlMappingNode {
                    { "segment2d", new YamlMappingNode {
                        { "Start", new YamlMappingNode { {"X","0"}, {"Y","0"} } },
                        { "End", new YamlMappingNode { {"X","0"}, {"Y","0"} } }
                    } }
                };
        }
        if (driver == "Basic Shape Match")
        {
            values.Children["Match Method"] = new YamlScalarNode("Shape");
            values.Children["Min Score"] = new YamlScalarNode("0.8");
            values.Children["Max Overlap"] = new YamlScalarNode("0.5");
        }
        var bind = definition?.ParameterBind is { } bindings ? JsonToYaml(bindings) : new YamlMappingNode();
        return new YamlMappingNode { { "value", values }, { "bind", bind } };
    }

    private void OnParameterChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ParamItem.Value) || sender is not ParamItem item || SelectedOperation == null)
            return;
        if (!CanEdit)
        {
            item.Error = "运行期间不能修改参数";
            return;
        }
        try
        {
            YamlNode node;
            var value = item.Value ?? "";
            if (item.IsComplex)
            {
                var stream = new YamlStream();
                stream.Load(new StringReader(value));
                if (stream.Documents.Count != 1 || stream.Documents[0].RootNode is YamlScalarNode)
                    throw new FormatException("请输入完整 YAML 对象或数组");
                node = stream.Documents[0].RootNode;
                var old = GetChild(GetChild(SelectedOperation.ParametersRaw as YamlMappingNode, "value") as YamlMappingNode, item.Name);
                if (old != null && node.NodeType != old.NodeType && old is not YamlScalarNode { Value: null or "" })
                    throw new FormatException("参数结构类型不能更改");
            }
            else
            {
                if (SelectedOperation.Driver == "ES Sszn Parameter" && item.Name == "Value")
                    ValidateSsznWriteValue(value);
                switch (item.Kind.ToLowerInvariant())
                {
                    case "archive_shifts":
                        try { value = ArchiveSchedule.Parse(value).ToString(); }
                        catch (ArgumentException ex) { throw new FormatException(ex.Message, ex); }
                        break;
                    case "int":
                    case "integer":
                    case "im":
                        if (!int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _))
                            throw new FormatException("请输入整数");
                        break;
                    case "float":
                    case "double":
                    case "number":
                        if (SelectedOperation.Driver == "ONNX Segmentation" && item.Name == "Min Confidence" && string.IsNullOrWhiteSpace(value))
                            break; // 允许编辑期间清空阈值，留空时使用默认值。
                        if (!double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
                            throw new FormatException("请输入有效数字");
                        break;
                    case "bool":
                        if (!bool.TryParse(value, out var boolean))
                            throw new FormatException("请输入 true 或 false");
                        value = boolean ? "true" : "false";
                        break;
                }
                node = new YamlScalarNode(value);
            }
            var root = SelectedOperation.ParametersRaw as YamlMappingNode ?? new YamlMappingNode();
            var values = GetChild(root, "value") as YamlMappingNode ?? new YamlMappingNode();
            var scriptBindings = IsScriptTool(SelectedOperation.Driver) && item.Name == "_input_names"
                ? PrepareScriptInputBindings(root, node, IsCSharpScript) : null;
            if (IsCSharpScript && item.Name == "_output_names") ValidateScriptNames(node, csharp: true, output: true);
            if (GetChild(values, item.Name) is { } current && ToYaml(current) == ToYaml(node))
            {
                _invalidParameters.Remove((SelectedOperation.Uuid, item.Name));
                item.Error = "";
                IsDirty = _invalidParameters.Count > 0 || _nodeDrafts.Count > 0 || ProjectFile.Serialize(Programs) != _savedDocument;
                SynchronizeParameterTree();
                return;
            }
            bool editingMark = SelectedOperation.Driver == "Mark" && item.Name == "Mark" && !FlowLabels.IsBound(SelectedOperation);
            string previousMark = editingMark ? FlowLabels.Name(SelectedOperation) : null;
            string newMark = string.IsNullOrWhiteSpace(value) ? SelectedOperation.Name : value;
            if (editingMark && SelectedOperation.Enabled && HasOtherMark(SelectedOperation, newMark))
                throw new FormatException("当前流程已存在同名标记：" + newMark);
            BeforeEdit();
            if (ImageFrameMeanOp.HasFrameInputs(SelectedOperation.Driver) && item.Name == "FrameCount"
                && int.TryParse(value, out var newCount) && newCount is >= 2 and <= 31
                && int.TryParse(GetChild(values, "FrameCount")?.ToString(), out int oldCount)
                && GetChild(values, "IM Out")?.ToString() == oldCount.ToString())
            {
                // Follow the default contiguous input range while keeping custom output slots intact.
                values.Children["IM Out"] = new YamlScalarNode(newCount.ToString());
            }
            values.Children[new YamlScalarNode(item.Name)] = node;
            var rebuildDeviceEditor = UpdateSsznDependentValue(item.Name, value, values);
            if (scriptBindings != null)
                root.Children[new YamlScalarNode("bind")] = scriptBindings;
            root.Children[new YamlScalarNode("value")] = values;
            SelectedOperation.ParametersRaw = root;
            if (editingMark) RetargetLiteralJumps(SelectedOperation, previousMark);
            if (SelectedOperation.Driver == ImageFrameMeanOp.DriverName) ResetFrameResult();
            SelectedOperation.RuntimeSummary = "";
            _invalidParameters.Remove((SelectedOperation.Uuid, item.Name));
            item.Error = "";
            AfterEdit();
            InvalidateGeometryOutput();
            Status = $"参数已更新：{item.Name}";
            if (rebuildDeviceEditor || SelectedOperation.Driver == "ES Device Acquire" && item.Name == "Device"
                || ImageFrameMeanOp.HasFrameInputs(SelectedOperation.Driver) && item.Name == "FrameCount"
                || SelectedOperation.Driver == "Parallel Call" && item.Name == "Target Count")
                LoadParams();
            else
                SynchronizeParameterTree(SelectedOperation.Driver == "Parallel Call" ? item : null);
        }
        catch (Exception ex) when (ex is FormatException or YamlDotNet.Core.YamlException)
        {
            item.Error = ex.Message;
            _invalidParameters[(SelectedOperation.Uuid, item.Name)] = (item.Value, ex.Message);
            IsDirty = true;
            Status = $"参数 {item.Name}：{ex.Message}";
        }
    }

    public bool ApplyParameters()
    {
        if (_nodeDrafts.Count > 0)
        {
            var invalidNode = _nodeDrafts.First();
            var op = Programs.SelectMany(p => p.Operations).FirstOrDefault(o => o.Uuid == invalidNode.Key.Operation);
            Status = $"参数 {op?.Name}：{invalidNode.Value.Error}";
            return false;
        }
        if (_invalidParameters.Count > 0)
        {
            var error = _invalidParameters.First();
            var operation = Programs.SelectMany(p => p.Operations).FirstOrDefault(o => o.Uuid == error.Key.Uuid);
            Status = $"参数 {operation?.Name}/{error.Key.Name}：{error.Value.Error}";
            return false;
        }
        if (SelectedOperation?.Driver == "ES Device Acquire" && AllParameterNodes.FirstOrDefault(n => n.HasError) is { } captureError)
        {
            Status = captureError.Error;
            return false;
        }
        var invalid = Params.FirstOrDefault(p => p.HasError);
        if (invalid != null)
        {
            Status = $"参数 {invalid.Name}：{invalid.Error}";
            return false;
        }
        return true;
    }

    private static string DictToText(Dictionary<string, object> dict, int depth)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var kv in dict)
        {
            if (depth > 0)
                sb.Append(new string(' ', depth * 2));
            if (kv.Value is Dictionary<string, object> sub)
            {
                sb.AppendLine($"{kv.Key}:");
                sb.Append(DictToText(sub, depth + 1));
            }
            else
            {
                sb.AppendLine($"{kv.Key}: {kv.Value}");
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static YamlDotNet.RepresentationModel.YamlNode GetChild(
        YamlDotNet.RepresentationModel.YamlMappingNode node, string key)
    {
        if (node == null)
            return null;
        foreach (var kv in node.Children)
            if (kv.Key.ToString() == key)
                return kv.Value;
        return null;
    }

    private static string ToYaml(YamlDotNet.RepresentationModel.YamlNode node)
    {
        var sw = new StringWriter();
        new YamlStream(new YamlDocument(node)).Save(sw, false);
        return sw.ToString().TrimEnd();
    }

    private static string GuessKind(string name, string value)
    {
        if (value is "true" or "false")
            return "bool";
        if (double.TryParse(value, out _))
            return "number";
        if (name.Contains("Type") || name.Contains("Mode"))
            return "select";
        return "text";
    }

    // ---------------- 状态 ----------------
    private string _status = "就绪";
    public string Status
    {
        get => _status; set
        {
            _status = value;
            OnPropertyChanged();
        }
    }

    //private string _backend = "本地引擎";
    //public string Backend
    //{
    //    get => _backend;
    //    set { _backend = value; OnPropertyChanged(); OnPropertyChanged(nameof(BackendText)); }
    //}
    /*{Backend}*/
    public string BackendText => $"后台状态:";

    private string _license = "未授权";
    public string License
    {
        get => _license; set
        {
            _license = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string n = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

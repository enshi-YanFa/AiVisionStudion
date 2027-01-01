using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using Microsoft.ML.OnnxRuntime;
using OpenCvSharp;

namespace AiVisionStudio.Services;

/// <summary>算子实现注册表：driver 名 -> 算法实现。</summary>
public static partial class OperatorRegistry
{
    static OperatorRegistry()
    {
        Register(new LoadImageOp());
        Register(new FrameCheckOp());
        Register(new PresenceCheckOp());
        Register(new DeviceAcquireOp());
        Register(new NativeCaptureOp());
        Register(new ImageFrameMeanOp());
        foreach (var driver in ImageFrameMeanOp.Filter.Drivers)
            Register(new ImageFrameMeanOp.Filter(driver));
        Register(new DeviceExchangeOp());
        foreach (var driver in new[] { MultiShotSession.Trigger, MultiShotSession.Policy, MultiShotSession.Check, MultiShotSession.Summary })
            Register(new MultiShotOp(driver));
        Register(new SerialLightOp());
        Register(new SsznParameterOp());
        Register(new SaveImageOp());
        Register(new SaveRenderImage2DOp());
        Register(new ProductionArchiveOp());
        Register(new WeldRing3DOp());
        Register(new SealLocate3DOp());
        Register(new SealLocate3DOp(fitPlate: false));
        Register(new SealDirectionalHeightOp());
        Register(new XyHeightGridOp());
        Register(new LevelHeightGridOp());
        Register(new CircularStepOp());
        Register(new CircularApertureOp());
        Register(new RadialSamplingRegionOp());
        Register(new RobustSeedPlaneOp());
        Register(new ConnectedPlaneRegionOp());
        Register(new SealFaceRegionsOp());
        Register(new SealFaceHeightOp());
        Register(new WeldRingOp());
        Register(new DlWeldGapOp());
        Register(new OnnxSegmentationOp());
        Register(new PartDimensionsOp());
        Register(new HalconDlOp());
        Register(new PointCloudInferenceOp());
        foreach (var mode in new[] { "2D", "3D", "Joint" })
            Register(new SealInspectionOp(mode));
        foreach (var stage in SealPipelineOp.Stages)
            Register(new SealPipelineOp(stage));
        Register(new ThresholdOp());
        Register(new MeanFilterOp());
        Register(new GaussianFilterOp());
        Register(new MedianFilterOp());
        Register(new SobelFilterOp());
        Register(new BlobDetectOp());
        Register(new LineFindOp());
        Register(new PositionFixOp());
        Register(new CircleFindOp());
        Register(new EllipseFind2DOp());
        Register(new EdgePointFind2DOp());

        // 滤波 / 增强 / 颜色（其余 2D 算子）
        Register(new AutoThresholdOp());
        Register(new AdaptiveThresholdOp());
        Register(new SauvolaThresholdOp());
        Register(new BilateralFilterOp());
        Register(new ClaheOp());
        Register(new ContrastOp());
        Register(new GammaOp());
        Register(new HistogramEqualizeOp());
        Register(new HistogramStretchOp());
        Register(new LaplacianFilterOp());
        Register(new LinearTransformOp());
        Register(new MeanStdNormalizeOp());
        Register(new PetwittFilterOp());
        Register(new RobertsFilterOp());
        Register(new SharpenOp());
        Register(new FlipOp());
        Register(new ResizeOp());
        Register(new RotateOp());
        Register(new MorphOp("Basic Morph Erode", OpenCvSharp.MorphTypes.Erode));
        Register(new MorphOp("Basic Morph Dilate", OpenCvSharp.MorphTypes.Dilate));
        Register(new MorphOp("Basic Morph Close", OpenCvSharp.MorphTypes.Close));
        Register(new MorphOp("Basic Morph Open", OpenCvSharp.MorphTypes.Open));
        Register(new PolarUnwrapOp());
        Register(new PolarRevertOp());
        Register(new DepthToGrayOp());
        Register(new Gray16To8Op());
        Register(new ColorConvertOp());
        Register(new ChannelExtractOp());
        Register(new ChannelSplitOp());

        // 测量
        Register(new P2PMeasureOp());
        Register(new PointDistance2DOp());
        Register(new DotBoardCalibrationOp());
        Register(new ApplyLengthCalibrationOp());
        Register(new P2LMeasureOp());
        Register(new P2CMeasureOp());
        Register(new P2EMeasureOp());
        Register(new C2CMeasureOp());
        Register(new L2LMeasureOp());
        Register(new L2LAngleOp());
        Register(new L2EMeasureOp());
        Register(new L2CMeasureOp());
        Register(new P2PMidOp());
        Register(new PixelStatisticsOp());
        Register(new ClarityOp());
        Register(new EdgeWidthOp());

        // 拟合 / 几何构造
        Register(new LineFitOp());
        Register(new CircleFitOp());
        Register(new EllipseFitOp());
        Register(new CaliperLineOp());
        Register(new GeometryConstructOp("2D Angle Bisector Detection", "bisector"));
        Register(new GeometryConstructOp("2D Middle Line Search", "middle"));
        Register(new GeometryConstructOp("2D Parallel Line Calculation", "parallel"));
        Register(new GeometryConstructOp("2D Vertical Line Search", "perpendicular"));

        // ROI / 匹配
        Register(new CreateRoi2DOp());
        Register(new CreateRoi3DOp());
        Register(new Region3DOp());
        Register(new CloudTransformOp());
        Register(new CentroidOp());
        Register(new Distance3DOp());
        Register(new Display3DOp());
        Register(new Circle3DOp());
        Register(new CylinderOp());
        Register(new ProfileCaptureOp());
        Register(new GeometryCreate3DOp());

        // 控制流 / 判定 / 数据
        Register(new GroupOp("Group"));
        Register(new GroupOp("End Group"));
        foreach (var driver in new[] { "If", "Else", "End If", "Loop", "End Loop", "Mark", "Jump", "Call", "Parallel Call" })
            Register(new GroupOp(driver));
        Register(new InfoPopupOp());
        Register(new LuaOp());
        Register(new CSharpScriptOp());
        Register(new JudgeOp());
        Register(new DelayOp());
        Register(new ValueCheckOp());
        Register(new ReadRecipeFileOp());
        Register(new SwitchRecipeOp());
        Register(new PinMeasurementOp());
        Register(new PinMeasurementOp(true));
        Register(new CloudSetOp());
        Register(new CloudCompareOp());
        Register(new CloudMergeOp());
        Register(new CloudMergeOp(true));
        Register(new Angle3DOp());
        Register(new ValueSettingOp());
        Register(new Blob3DOp());
        Register(new StringConcatOp());
        Register(new LiteralTextOp());
        Register(new CreateRoiArrayOp());
        Register(new Gap3DOp());
        Register(new DisplayData3DOp());
        Register(new CreateTableOp());
        Register(new WriteTableOp());
        Register(new ShapeMatchOp());

        // 入门示例补齐
        Register(new CropImageOp());
        Register(new DisplayDataOp());
        Register(new ShapeModelOp());
        Register(new SealantOp());
        Register(new LineIntersectionOp());
        Register(new CreateGeometry2DOp());

        // 3D 点云
        Register(new LoadPointCloudOp());
        Register(new SavePointCloudOp());
        Register(new SequentialProcessingOp());
        Register(new PointCloudToDepthImageOp());
        Register(new DepthImageToPointCloudOp());
        Register(new TrajectorySealant3DOp());
        Register(new ModelTrainingOp());
        Register(new Matching3DOp());
        Register(new ProfileCamberedSurfaceOp());
        Register(new CutFilterOp());
        Register(new PlaneOp());
        Register(new HeightOp("3D Height"));
        Register(new RectProbe3DOp());
        Register(new Defect3DOp());
        Register(new Flatness3DOp());
        Register(new GeometryIntersect3DOp());
        Register(new PositionAdjustment3DOp());
        Register(new SolderJoint3DOp());
        Register(new CreateRoi2DOp());
        Register(new CreateRoi3DOp());
        Register(new Region3DOp());
        Register(new CloudTransformOp());
        Register(new CentroidOp());
        Register(new Distance3DOp());
        Register(new Display3DOp());
        Register(new Circle3DOp());
        Register(new CylinderOp());
        Register(new ProfileCaptureOp());
        Register(new GeometryCreate3DOp());

        // 控制流 / 判定 / 数据
        Register(new GroupOp("Group"));
        Register(new GroupOp("End Group"));
        Register(new LuaOp());
        Register(new Blob3DOp());
        Register(new WriteCsvOp());
        Register(new CloudFilterOp("3D PercentileFilter"));
        Register(new CloudFilterOp("3D MedianFilter"));
        Register(new CloudFilterOp("3D GaussianFilter"));
        Register(new CloudFilterOp("3D DownSampleFilter"));
        Register(new CloudFilterOp("3D OutlierRemovalFilter"));
        Register(new CloudFilterOp("3D HoleFillingFilter"));
        GeometryCompletionRegistration.Register();
        ProfileCompletionRegistration.Register();
        MetrologyCompletionRegistration.Register();
        NativeDeviceRegistration.Register();
        CloudGapCompletionRegistration.Register();
        CodeReaderRegistration.Register();
    }

}

/// <summary>Resumable execution with structured branches, labels, call frames and cancellation.</summary>
public partial class ExecutionEngine
{
    public OpContext Context { get; } = new();
    public ExecutionTraceSession Trace
    {
        get; set;
    }
    private string _traceScope = "root";
    private bool _preserveOutputsOnStart;
    private int _parallelDepth;
    private InspectionCycle _inspectionCycle = new();
    private InspectionCycle _multiCycle = new();
    private readonly Dictionary<string, List<Operation>> _programs = new(StringComparer.Ordinal);
    private readonly Stack<Frame> _frames = new();
    private List<Operation> _entry;
    private CancellationTokenSource _cancellation = new();
    private Operation _breakpoint;
    private volatile bool _pauseRequested;
    public void RequestPause() => _pauseRequested = true;
    private int _executed;
    public int MaxOperations { get; set; } = 100000;
    public int LastOkCount
    {
        get; private set;
    }
    public int LastFailCount
    {
        get; private set;
    }
    public event Action<Operation> OperationCompleted;
    // Intermediate previews are only safe/useful for local operations. Parallel
    // results are already committed as a group and displayed once by FinishRun.
    internal event Action<Operation> LocalOperationCompleted;
    public bool IsPaused
    {
        get; private set;
    }
    public bool IsCompleted => _entry != null && _frames.Count == 0;
    public Operation NextOperation => _frames.Count > 0 && _frames.Peek().Position < _frames.Peek().Operations.Count
        ? _frames.Peek().Operations[_frames.Peek().Position] : null;

    public void ConfigurePrograms(IEnumerable<ProgramModel> programs)
    {
        lock (_lifecycleGate)
        {
            RequireIdle();
            var list = programs.ToList();
            ValidateProgramIdentities(list);
            _programs.Clear();
            foreach (var program in list)
                _programs[program.Name] = program.Operations.ToList();
            RecipeRuntime.Configure(Context, list);
            Context.Devices = NativeDeviceConfiguration.Read(list.FirstOrDefault()?.Root);
        }
    }

    public void Stop()
    {
        lock (_lifecycleGate)
        {
            _stopRequested = true;
            if (_parallelDepth == 0) Context.DeviceRuntime.StopAutomaticPolling();
            _pauseRequested = false;
            _cancellation.Cancel();
            if (!_executing) _workerScope?.Clear();
            if (!_executing && IsPaused)
            {
                CloseProductTrace(true, null);
                foreach (var frame in _frames)
                    if (frame.Caller != null)
                    {
                        frame.Caller.State = OpState.None;
                        frame.Caller.ErrorMessage = "运行已停止";
                    }
                _frames.Clear();
              
                IsPaused = false;
                _pauseRequested = false;
                _breakpoint = null;
            }
        }
    }

    /// <summary>Discard the paused instruction/call stack after the project is edited.</summary>
    public void InvalidateExecution()
    {
        lock (_lifecycleGate)
        {
            RequireIdle();
            if (IsPaused) CloseProductTrace(true, null);
            _workerScope?.Clear();
            _pauseRequested = false;
            _frames.Clear();
            _entry = null;
            Context.Shot = null;
            _breakpoint = null;
            IsPaused = false;
        }
    }
    /// <summary>
    /// 执行
    /// </summary>
    /// <param name="operations"></param>
    /// <param name="log"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>

    public int Run(IEnumerable<Operation> operations, Action<string, bool> log, CancellationToken cancellationToken = default)
        => Execute(operations, log, false, 0, cancellationToken);

    public int Step(IEnumerable<Operation> operations, Action<string, bool> log, int startIndex = 0, CancellationToken cancellationToken = default)
        => Execute(operations, log, true, startIndex, cancellationToken);

    public int TestThrough(IEnumerable<Operation> operations, Operation target, Action<string, bool> log, CancellationToken cancellationToken = default)
    {
        var sequence = operations.ToList();
        if (sequence.Any(o => o.Driver == MultiShotSession.Trigger))
            throw new InvalidOperationException("多拍联机流程禁止局部试算，请使用离线回放工程");
        return Execute(sequence, log, false, 0, cancellationToken, target);
    }

    /// <summary>驱动调用栈直到完成、单步、断点或停止；保留暂停现场并统一结算状态。</summary>
    private int ExecuteCore(List<Operation> list, Action<string, bool> log, bool singleStep, int startIndex, CancellationToken cancellationToken, Operation testTarget = null)
    {
        int testPosition = testTarget == null ? -1 : list.IndexOf(testTarget);
        bool checkedReplay = list.Any(o => o.Enabled && o.Driver == FrameCheckOp.Id);
        var swAll = Stopwatch.StartNew();
        log ??= (_, _) => { };
        Context.Log = log;
        bool aborted = false;
        Operation executingOperation = null;
        using var deadline = Context.Shot?.ArmReplyDeadline();
        void SettleCancellation()
        {
            aborted = true;
            bool inspectionExpired = _parallelDepth == 0 && Context.Inspection?.Expired == true;
            if ((inspectionExpired || deadline?.IsCancellationRequested == true) && !cancellationToken.IsCancellationRequested && !_stopRequested)
            {
                var interrupted = executingOperation ?? NextOperation;
                var error = inspectionExpired ? Context.Inspection.TimeoutMessage : $"流程超过触发至回传时限 {Context.Shot.ReplyMs} ms";
                if (inspectionExpired) Context.Inspection.Fault(Context, error);
                if (interrupted != null)
                {
                    interrupted.State = OpState.Fail;
                    interrupted.ErrorMessage = error;
                    Context.OpOutputs.Remove(interrupted.Uuid);
                    PublishStatus(interrupted);
                }
                LastFailCount++;
                foreach (var frame in _frames)
                    if (frame.Caller != null) { frame.Caller.State = OpState.Fail; frame.Caller.ErrorMessage = error; }
                _frames.Clear();
                IsPaused = false;
                log(error, true);
            }
            else CompleteStoppedRun(log);
        }
        try
        {
            bool resume = IsPaused && _entry != null && _entry.SequenceEqual(list);
            if (resume)
            {
                if (_parallelDepth == 0) Context.Inspection?.ArmDeadline(_cancellation);
                foreach (var frame in _frames)
                    if (frame.NamedOutputSources.IsValueCreated)
                        frame.ResetOutputSources();
            }
            else
            {
                if (IsPaused) CloseProductTrace(true, log);
                _pauseRequested = false;
                _frames.Clear();
                _entry = list;
                lock (_lifecycleGate)
                {
                    _cancellation.Dispose();
                    _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    Context.CancellationToken = _cancellation.Token;
                    if (_stopRequested)
                        _cancellation.Cancel();
                }
                LastOkCount = LastFailCount = _executed = 0;
                Context.Replay = null;
                _breakpoint = null;
                if ((!singleStep || startIndex == 0) && !_preserveOutputsOnStart)
                {
                    Context.OpOutputs.Clear();
                    _previousInvocations.Clear();
                    _callOutputs.Clear();
                    _outputVersions.Clear();
                    _outputVersion = 0;
                }
                _preserveOutputsOnStart = false;
                foreach (var op in list.Concat(_programs.Values.SelectMany(p => p)).Distinct())
                {
                    op.State = op.Enabled ? OpState.None : OpState.Disabled;
                    op.ElapsedMs = 0;
                    op.ErrorMessage = null;
                }
                _frames.Push(new Frame(list) { Position = Math.Clamp(startIndex, 0, list.Count), TraceScope = _traceScope });
                if (_parallelDepth == 0)
                {
                    Context.Inspection = null;
                    var triggerIndex = list.FindIndex(InspectionCycle.IsTrigger);
                    if (triggerIndex < 0 && list.Any(o => o.Enabled && o.Driver is MultiShotSession.Policy or MultiShotSession.Check or MultiShotSession.Summary))
                        throw new InvalidOperationException("多拍工具需要在首行启用多拍触发");
                    if (triggerIndex >= 0)
                    {
                        bool isMulti = list[triggerIndex].Driver == MultiShotSession.Trigger;
                        if (!isMulti) Context.Inspection = _inspectionCycle;
                        if (triggerIndex != 0 || !list[0].Enabled || startIndex != 0)
                            throw new InvalidOperationException("请启用检测触发并从主程序第一步开始执行");
                        if (isMulti) Context.Inspection = _multiCycle;
                        Context.Inspection.Begin(Context, list);
                    }
                }
            }
            // Each resume has a new UI request token. Keep the paused engine token, but
            // connect this request for the entire resumed execution (including Lua).
            using var cancellationRegistration = cancellationToken.Register(_cancellation.Cancel);
            using var deadlineRegistration = deadline?.Token.Register(_cancellation.Cancel);
            IsPaused = false;
            int steps = 0;
            while (_frames.Count > 0)
            {
                // 用户停止是调度状态。可协作返回的采集算子无需靠抛异常跳出流程。
                if (Context.CancellationToken.IsCancellationRequested)
                {
                    SettleCancellation();
                    break;
                }
                CompleteFrames(log);
                if (testTarget != null && testTarget.State is OpState.Ok or OpState.Fail)
                    break;
                if (_frames.Count == 0)
                    break;
                if (_pauseRequested)
                {
                    IsPaused = true;
                    _pauseRequested = false;
                    break;
                }
                var frame = _frames.Peek();
                if (testTarget != null && ReferenceEquals(frame.Operations, list) && frame.Position > testPosition)
                    break;
                var op = frame.Operations[frame.Position];
                if (!op.Enabled)
                {
                    op.State = OpState.Disabled;
                    if (frame.Ends.TryGetValue(frame.Position, out var end))
                    {
                        ClearSkipped(frame, frame.Position, end + 1);
                        for (var i = frame.Position; i <= end; i++)
                            frame.Operations[i].State = OpState.Disabled;
                        frame.Position = end + 1;
                    }
                    else
                    {
                        ClearSkipped(frame, frame.Position, frame.Position + 1);
                        frame.Position++;
                    }
                    continue;
                }
                if (singleStep && steps > 0)
                {
                    IsPaused = true;
                    break;
                }
                if (testTarget == null && !singleStep && op.Breakpoint && !ReferenceEquals(_breakpoint, op))
                {
                    _breakpoint = op;
                    IsPaused = true;
                    log($"断点：{op.Name}（{op.Driver}），已暂停", false);
                    break;
                }
                _breakpoint = null;
                if (++_executed > MaxOperations)
                    throw new InvalidOperationException($"运行超过 {MaxOperations} 个操作，可能存在无限跳转");
                executingOperation = op;
                RunOperation(frame, op, log);
                // Preserve the first error in a checked replay. Never export a later partial verdict.
                if (checkedReplay && op.State == OpState.Fail)
                {
                    _frames.Clear();
                    aborted = true;
                    break;
                }
                if (Context.Inspection is { } cycle && !Context.CancellationToken.IsCancellationRequested)
                {
                    if (op.State == OpState.Fail)
                    {
                        if (_parallelDepth == 0)
                        {
                            cycle.Fault(Context, op.Name + "：" + op.ErrorMessage);
                            log(cycle.Message, true);
                        }
                        foreach (var active in _frames)
                            active.Position = active.Operations.Count;
                    }
                    else if (_parallelDepth == 0 && ReferenceEquals(op, list[0]) && !cycle.Accepted)
                    {
                        // Idle, held trigger or awaiting the first heartbeat.
                        frame.Position = frame.Operations.Count;
                    }
                    else if (_parallelDepth == 0 && ReferenceEquals(op, list[0]))
                        cycle.ArmDeadline(_cancellation);
                }
                if (!Context.CancellationToken.IsCancellationRequested) executingOperation = null;
                steps++;
            }
            if (checkedReplay && !aborted && testTarget == null && !IsPaused &&
                !Context.CancellationToken.IsCancellationRequested && Context.Replay?.Completed != true)
                throw new InvalidOperationException("未完成拍位校验，请在循环后执行整件复核");
            if (_parallelDepth == 0 && !IsPaused && !Context.CancellationToken.IsCancellationRequested &&
                Context.Inspection?.Multi is { Pending: true })
                throw new InvalidOperationException("多拍流程未完成汇总，请检查跳转、禁用步骤和分支");
        }
        catch (OperationCanceledException)
        {
            if (!Context.CancellationToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested &&
                Context.DeviceRuntime?.FrameQueues is { IndependentCall: not null } queues)
                queues.Fail($"{executingOperation?.Name ?? "子程序"}：处理本帧时意外取消。");
            SettleCancellation();
        }
        catch (Exception ex)
        {
            aborted = true;
            if (Context.DeviceRuntime?.FrameQueues is { IndependentCall: not null } queues)
                queues.Fail("分支运行失败：" + ex.Message);
            if (_parallelDepth == 0) Context.Inspection?.Fault(Context, ex.Message);
            if (NextOperation is { } op)
            {
                op.State = OpState.Fail;
                op.ErrorMessage = ex.Message;
            }
            LastFailCount++;
            foreach (var frame in _frames)
                if (frame.Caller != null)
                {
                    frame.Caller.State = OpState.Fail;
                    frame.Caller.ErrorMessage = ex.Message;
                }
            _frames.Clear();
            IsPaused = false;
            log($"运行失败：{ex.Message}", true);
        }
        finally
        {
            if (_parallelDepth == 0) Context.Inspection?.ReleaseDeadline();
            if (!IsPaused) CloseProductTrace(aborted || testTarget != null, log);
            Context.Log = (_, _) => { };
            if (testTarget != null)
            {
                _frames.Clear();
                IsPaused = false;
                _breakpoint = null;
            }
            if (_parallelDepth == 0)
                Trace?.Checkpoint(aborted ? "stopped" : IsPaused ? "paused" : IsCompleted ? "completed" : "stopped");
        }
        log($"{(IsPaused ? "运行暂停" : "运行结束")}：OK {LastOkCount}，NG {LastFailCount}，本次耗时 {swAll.Elapsed.TotalMilliseconds:0} ms", LastFailCount > 0);
        return LastOkCount;
    }

    // Only the root may seal a record, after both parallel branches have joined.
    private void CloseProductTrace(bool interrupted, Action<string, bool> log)
    {
        if (_parallelDepth != 0 || Context.Inspection is not { Product: not null } cycle) return;
        try
        {
            var status = LastFailCount > 0 ? "异常" : interrupted ? "中止" : "完成";
            string file = cycle.FinishProduct(Context, status, LastFailCount > 0 ? cycle.Message : null);
            log?.Invoke("工件追溯已保存：" + file, false);
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Text.Json.JsonException)
        {
            LastFailCount++;
            cycle.Fault(Context, "追溯日志保存失败，请核对本件回传状态，勿自动重发。" + error.Message);
            log?.Invoke(cycle.Message, true);
        }
    }

    /// <summary>统一清理停止状态，不增加 NG 计数，也不发布未完成的子程序输出。</summary>
    private void CompleteStoppedRun(Action<string, bool> log)
    {
        if (NextOperation is { State: OpState.Running } cancelled)
            cancelled.State = OpState.None;
        foreach (var frame in _frames)
        {
            if (frame.Caller == null)
                continue;
            frame.Caller.State = OpState.None;
            frame.Caller.ErrorMessage = "运行已停止";
        }
        _frames.Clear();
        IsPaused = false;
        log("运行已停止", false);
    }

    

    /// <summary>执行并隔离单个算子的输出；成功或完整检测结果才进入可绑定输出池。</summary>
    private void RunOperation(Frame frame, Operation op, Action<string, bool> log)
    {
        var sw = Stopwatch.StartNew();
        var errors = new List<string>();
        Context.Log = (message, error) =>
        {
            if (error && errors.Count < 32)
                errors.Add(message?.Length > 4096 ? message[..4096] + "…" : message);
            else if (error && errors.Count == 32)
                errors.Add("更多错误请查看日志");
            log(message, error);
        };
        Context.Vars = new VarPool();
        Context.OperationSummary = "";
        Context.DetectionMiss = false;
        Context.CheckFailures = [];
        Context.OperationUuid = op.Uuid;
        Context.OperationVersion = op.Version;
        Context.NamedOutputSources = frame.NamedOutputSources;
        Context.OpOutputs.Remove(op.Uuid);
        op.State = OpState.Running;
        op.ErrorMessage = null;
        bool deferred = false;
        bool stopOnFailure = ImageFrameMeanOp.HasFrameInputs(op.Driver);
        IOperator implementation = null;
        ExecutionTraceSession.Ticket traceTicket = null;
        Context.Images.ActiveWriter = (op.Uuid, IsImageSource(op));
        try
        {
            var p = ParamBag.FromYaml(op.ParametersRaw as YamlDotNet.RepresentationModel.YamlNode, null, Context);
            if (Trace != null)
                traceTicket = Trace.Begin(frame.TraceScope, _programs.FirstOrDefault(kv => kv.Value.Any(item => item.Uuid == op.Uuid)).Key ?? "main", op, p, Context);
            int current = frame.Position++;
            if (op.Driver is "Capture" or "ES Device Acquire")
                stopOnFailure = p.Int("BurstCount", 1) > 1;
            bool success = true;
            switch (op.Driver)
            {
                case "Loop":
                    if (!frame.Loops.TryGetValue(current, out var loop))
                        frame.Loops[current] = loop = new LoopCursor(p);
                    if (!loop.HasValue)
                    {
                        op.RuntimeSummary = "0 次 · 跳过循环体";
                        frame.Position = frame.Ends[current] + 1;
                        ClearSkipped(frame, current + 1, frame.Position);
                        frame.Loops.Remove(current);
                        break;
                    }
                    Context.Vars.Set("Index", loop.Index);
                    op.RuntimeSummary = loop.Progress;
                    Context.Vars.Set("Value", loop.Value);
                    break;
                case "End Loop":
                    int header = frame.LoopStarts[current];
                    if (!frame.Loops.TryGetValue(header, out var active))
                        throw new InvalidOperationException("结束循环前未执行循环起点");
                    active.Advance();
                    if (active.HasValue)
                        frame.Position = header;
                    else
                        frame.Loops.Remove(header);
                    break;
                case "If":
                    var conditionResults = new Dictionary<string, object>(StringComparer.Ordinal);
                    var condition = ControlValues.Evaluate(p, conditionResults);
                    Context.Vars.Set("ConditionResults", conditionResults);
                    Context.Vars.Set("Result", condition);
                    if (!condition)
                    {
                        frame.Position = frame.Alternatives.TryGetValue(current, out var alternative) ? alternative + 1 : frame.Ends[current];
                        ClearSkipped(frame, current + 1, frame.Position);
                    }
                    else if (frame.Alternatives.TryGetValue(current, out var other))
                        ClearSkipped(frame, other + 1, frame.Ends[current]);
                    break;
                case "Else":
                    ClearSkipped(frame, current + 1, frame.Ends[current]);
                    frame.Position = frame.Ends[current];
                    break;
                case "End If":
                case "Group":
                case "End Group":
                case "Mark":
                    break;
                case "Jump":
                    if (ControlValues.Bool(ControlValues.Read(p, "Active", true)) ^ p.Bool("Reverse Active"))
                        JumpTo(frame, FlowLabels.Target(op, p));
                    break;
                case "Call":
                    var target = Convert.ToString(ControlValues.Read(p, "Target", ""));
                    if (!_programs.TryGetValue(target, out var program))
                        throw new InvalidOperationException($"子程序不存在：{target}");
                    if (_frames.Any(f => f.ProgramName == target || f.Operations.SequenceEqual(program)))
                        throw new InvalidOperationException($"不支持递归调用同一程序：{target}");
                    if (_frames.Count >= 128)
                        throw new InvalidOperationException("子程序调用超过 128 层");
                    BeginInvocation(target, program);
                    _frames.Push(new Frame(program) { ProgramName = target, Caller = op, FailureCount = LastFailCount, Watch = sw, TraceScope = traceTicket?.Key ?? frame.TraceScope, TraceTicket = traceTicket });
                    deferred = true;
                    break;
                case "Parallel Call":
                    success = RunParallel(p, Context.Inspection == null ? log : Context.Log, traceTicket?.Key);
                    op.RuntimeSummary = Context.OperationSummary;
                    break;
                default:
                    implementation = OperatorRegistry.Resolve(op.Driver, Context, op.Uuid) ?? throw new NotSupportedException($"未实现：{op.Driver}");
                    var tool = DriverCatalog.Get(op.Driver);
                    var layers = ImageLayerRoute.Read(tool, p);
                    op.Layers = layers;
                    bool redirect = (tool?.HasOverlayOutput == true || tool?.Driver == "Basic Blob Detect") &&
                        layers.Output != layers.Input;
                    if (redirect)
                    {
                        if (layers.Output is not (>= 0 and < 32) || layers.Input is not >= 0)
                            throw new ArgumentException("请为检测结果选择有效的图层 IM0 至 IM31。");
                        // 本次无法执行时不能留下上次的输出，也不能误删其他工具后来写入的图。
                        if (Context.Images.WrittenBy(layers.Output.Value, op.Uuid))
                            Context.Images.RemoveOutput(layers.Output.Value);
                    }
                    success = Context.Inspection?.Multi is { } multi
                        ? RunMultiOperation(frame, op, implementation, p, multi)
                        : implementation.Run(Context, p);
                    if (redirect && !Context.Images.WrittenBy(layers.Output.Value, op.Uuid) && !Context.CancellationToken.IsCancellationRequested &&
                        (success || Context.DetectionMiss || Context.Vars.Get("InspectionCompleted") is true))
                        DetectionOverlay2D.PublishLayer(Context, op.Driver, layers.Input.Value, layers.Output.Value);
                    if (op.Driver == "ES Device Acquire" && Context.Vars.Get("IM Out") is int actualSlot)
                        op.Layers = new(null, actualSlot);
                    else if (tool?.Is2D == true && layers.Output is >= 0 && layers.Second == null &&
                        Context.Images.Has(layers.Output.Value) && Context.Vars.Get("IM Out") == null &&
                        (success || Context.Vars.Get("InspectionCompleted") is true))
                        Context.Vars.Set("IM Out", layers.Output.Value);
                    op.RuntimeSummary = Context.OperationSummary;
                    if (op.Driver is "Value Check" or PresenceCheckOp.Id)
                    {
                        op.JudgmentFailed = success && Context.Vars.Get("Result") is false;
                        op.FailureReasons = Context.CheckFailures;
                    }
                    if (success && Context.Vars.Get("__JumpTarget") is string label)
                        JumpTo(frame, label);
                    break;
            }
            if (Context.CancellationToken.IsCancellationRequested)
            {
                op.State = OpState.None;
                op.ErrorMessage = "运行已停止";
                return;
            }
            if (success || op.Driver == "Parallel Call" || implementation is IInspectionOperator && Context.Vars.Get("InspectionCompleted") is true)
                Context.OpOutputs[op.Uuid] = Context.Vars;
            else if (op.Driver == "Basic Shape Match" && Context.Vars.Get("PresenceState") is string)
            {
                // Publish completed presence diagnostics only. Never expose failed poses.
                var status = new VarPool();
                foreach (var key in new[] { "PresenceState", "ConfirmedFrames", "ImageQuality", "EnhancedRetry",
                    "FeatureCoverage", "KeyRegionCoverage", "MatchConfidence", "EdgeError", "MatchDiagnostic", "MatchPerformance", "MatchStatus" })
                    status.Set(key, Context.Vars.Get(key));
                Context.OpOutputs[op.Uuid] = status;
            }
            if (!deferred)
                Finish(op, success, errors.Count > 0 ? string.Join("; ", errors) : "返回 NG");
        }
        catch (OperationCanceledException)
        {
            op.State = OpState.None;
            op.ErrorMessage = "运行已停止";
            throw;
        }
        catch (Exception ex)
        {
            if (Context.DeviceRuntime?.FrameQueues is { IndependentCall: not null } queues)
                queues.Fail($"{op.Name}：{ex.Message}");
            if (traceTicket == null)
                Trace?.MissingOperation(op, ex, Context);
            Finish(op, false, ex is InspectionOfflineException ? ex.Message : ex.GetType().Name + ": " + ex.Message);
            log($"{op.Name}：{ex.Message}", true);
            // A failed condition must never execute the true branch using missing data.
            if (op.Driver == "Jump" || Context.Vars.Get("__JumpTarget") is string)
            {
                ClearSkipped(frame, frame.Position, frame.Operations.Count);
                frame.Position = frame.Operations.Count;
            }
            else if (op.Driver is "If" or "Loop" && frame.Ends.TryGetValue(frame.Position - 1, out var end))
            {
                ClearSkipped(frame, frame.Position, end + 1);
                frame.Position = end + 1;
            }
        }
        finally
        {
            Context.Images.ActiveWriter = default;
            Context.Log = log;
            if (stopOnFailure && op.State == OpState.Fail)
            {
                // A failed burst or multi-frame operation must not feed a previous product's image to downstream tools.
                foreach (var active in _frames)
                {
                    ClearSkipped(active, active.Position, active.Operations.Count);
                    active.Position = active.Operations.Count;
                }
            }
            if (!deferred)
            {
                op.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                if (op.State is OpState.Ok or OpState.Fail)
                {
                    PublishStatus(op, implementation);
                    if (op.Driver is "LoadImage" or "LoadPointCloud")
                    {
                        var slot = ParamBag.FromYaml(op.ParametersRaw as YamlDotNet.RepresentationModel.YamlNode, null, Context).Int("IM Out");
                        if (op.State == OpState.Ok)
                        {
                            var source = Context.OpOutputs[op.Uuid];
                            var name = Convert.ToString(source.Get("Filename")) ?? System.IO.Path.GetFileName(Convert.ToString(source.Get("Fullpath")) ?? "");
                            var position = source.Get("FileIndex");
                            var count = source.Get("FileCount");
                            Context.InputSourceLabels[slot] = position != null && count != null ? $"{name} [{position}/{count}]" : name;
                        }
                        else
                            Context.InputSourceLabels.Remove(slot);
                    }
                    LocalOperationCompleted?.Invoke(op);
                    OperationCompleted?.Invoke(op);
                }
                Trace?.End(traceTicket, op, Context);
            }
        }
    }

    private void Finish(Operation op, bool success, string error)
    {
        op.State = success ? OpState.Ok : OpState.Fail;
        op.ErrorMessage = success ? null : error;
        if (success)
            LastOkCount++;
        else
            LastFailCount++;
    }

    
    private void PublishStatus(Operation op, IOperator implementation = null)
    {
        // Failed operators expose status, never stale or partially computed measurement values.
        var completedInspection = implementation is IInspectionOperator && Context.OpOutputs.TryGetValue(op.Uuid, out var inspection) && inspection.Get("InspectionCompleted") is true;
        var presenceStatus = op.Driver == "Basic Shape Match" && Context.OpOutputs.TryGetValue(op.Uuid, out var status)
            && status.Get("PresenceState") is string && status.Get("MatchStatus") is false;
        var output = (op.State == OpState.Ok || op.Driver is "Call" or "Parallel Call" || completedInspection || presenceStatus) && Context.OpOutputs.TryGetValue(op.Uuid, out var values) ? values : new VarPool();
        if (output.Get("Result") == null)
            output.Set("Result", op.State == OpState.Ok);
        if (output.Get("Warning") == null)
            output.Set("Warning", false);
        if (op.State == OpState.Fail || output.Get("Message") == null)
            output.Set("Message", op.ErrorMessage ?? "");
        output.Set("Time", op.ElapsedMs);
        Context.OpOutputs[op.Uuid] = output;
        RecordOutput(op.Uuid);
    }

    private void CompleteFrames(Action<string, bool> log)
    {
        while (_frames.Count > 0 && _frames.Peek().Position >= _frames.Peek().Operations.Count)
        {
            var frame = _frames.Pop();
            if (frame.ProgramName != null)
                _previousInvocations[frame.ProgramName] = frame.PublishedOutputs;
            if (frame.Caller != null)
            {
                _callOutputs[frame.Caller.Uuid] = new(frame.PublishedOutputs, StringComparer.OrdinalIgnoreCase);
                Context.OpOutputs[frame.Caller.Uuid] = ProgramOutputs(frame.Operations, Context, LastFailCount == frame.FailureCount, frame.Caller.Uuid);
                Finish(frame.Caller, LastFailCount == frame.FailureCount, "子程序执行失败");
                frame.Caller.ElapsedMs = frame.Watch.Elapsed.TotalMilliseconds;
                PublishStatus(frame.Caller);
                Trace?.End(frame.TraceTicket, frame.Caller, Context);
            }
        }
    }

    public void Reset() => Reset(null);

    /// <summary>同一工程清空结果时保留仍匹配的 Modbus TCP 客户端。更换工程或退出时释放全部设备。</summary>
    internal void Reset(IReadOnlyList<DeviceProfile> keepModbusClients)
    {
        lock (_lifecycleGate)
        {
            RequireIdle();
            Stop();
            Context.Shot = null;
            _frames.Clear();
            _entry = null;
            IsPaused = false;
            Context.Images.Dispose();
            ClearOperationResults();
            Context.DeviceRuntime.Reset(keepModbusClients);
            if (keepModbusClients == null) _inspectionCycle = new();
            Context.Clouds.Clear();
            Context.Profiles.Clear();
            Context.InputSourceLabels.Clear();
            Context.Globals.Clear();
            Context.InputFiles.Clear();
            _programs.Clear();
            _cancellation.Dispose();
            _cancellation = new();
        }
    }

    private static bool IsImageSource(Operation op) =>
        op.Driver is "ES Device Acquire" or "Capture" or SerialLightOp.DriverName or "LoadImage";

    /// <summary>保留当前 IM 和仍在流程中的采集槽位绑定。单步可以继续用图，整轮运行仍从头采集。</summary>
    internal void ClearResultsAfterDeletion(IReadOnlySet<string> removed)
    {
        lock (_lifecycleGate)
        {
            RequireIdle();
            // 以实际写入者为准。未运行的算子和后来被其他工具或手动采图覆盖的槽位不能误删。
            Context.Images.RemoveOutputs(removed, Context.InputSourceLabels);
            bool HasFrame(int slot) => Context.Images.Has(slot) || Context.Clouds.Get(slot) != null;
            var bindings = new Dictionary<string, VarPool>();
            foreach (var op in _programs.Values.SelectMany(program => program))
            {
                if (!IsImageSource(op) || !Context.OpOutputs.TryGetValue(op.Uuid, out var output)) continue;

                // 仅携带已发布的 IM 编号，不复制图像，也不把上次的判定、测量和耗时当作新结果。
                var slots = new VarPool();
                if (output.Get("IM Out") is int slot && HasFrame(slot)) slots.Set("IM Out", slot);
                if (op.Driver == "Capture")
                    foreach (var (name, value) in output.All)
                        if (value is IReadOnlyDictionary<string, object> channel &&
                            channel.GetValueOrDefault("IM Out") is int index && HasFrame(index))
                            slots.Set(name, new Dictionary<string, object> { ["IM Out"] = index });
                if (slots.All.Count != 0) bindings.Add(op.Uuid, slots);
            }
            ClearOperationResults();
            foreach (var (id, slots) in bindings) Context.OpOutputs[id] = slots;
        }
    }

    private void ClearOperationResults()
    {
        Context.DisposeResources();
        Context.Replay = null;
        Context.Inspection = null;
        _multiCycle = new();
        LastOkCount = LastFailCount = 0;
        Context.OpOutputs.Clear();
        Context.NamedOutputSources = null;
        Context.Vars.Clear();
        Context.DrawTexts.Clear();
        Context.Texts.Clear();
        Context.Boxes.Clear();
        Context.NativeOverlays.Clear();
        Context.OperationUuid = "";
        Context.OperationVersion = 0;
        _previousInvocations.Clear();
        _callOutputs.Clear();
        _outputVersions.Clear();
        _outputVersion = 0;
    }

    /// <summary>前跳清除本轮绕过的输出，跳出循环时释放对应游标。Lua 和跳转工具采用同一规则。</summary>
    private void JumpTo(Frame frame, string target)
    {
        int destination = frame.FindLabel(target, frame.Position - 1, Context);
        ClearSkipped(frame, frame.Position, destination);
        foreach (int start in frame.Loops.Keys.ToArray())
            if (destination < start || destination > frame.Ends[start]) frame.Loops.Remove(start);
        frame.Position = destination;
    }

    private sealed class Frame
    {
        public List<Operation> Operations
        {
            get;
        }
        public int Position;
        public Operation Caller;
        public string ProgramName;
        public Dictionary<string, long> PublishedOutputs { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int FailureCount;
        public Stopwatch Watch;
        public string TraceScope = "root";
        public ExecutionTraceSession.Ticket TraceTicket;
        public Dictionary<int, int> Ends { get; } = new();
        public Dictionary<int, int> LoopStarts { get; } = new();
        public Dictionary<int, LoopCursor> Loops { get; } = new();
        public Dictionary<int, int> Alternatives { get; } = new();
        public Lazy<Dictionary<string, string>> NamedOutputSources { get; private set; }
        private readonly Dictionary<string, int> _labels = new(StringComparer.Ordinal);
        private readonly List<(int Index, ParamBag Source)> _boundLabels = new();

        public Frame(List<Operation> operations)
        {
            Operations = operations;
            ResetOutputSources();
            var stack = new Stack<(string Driver, int Index)>();
            for (int i = 0; i < operations.Count; i++)
            {
                var op = operations[i];
                switch (op.Driver)
                {
                    case "If":
                    case "Loop":
                    case "Group":
                        stack.Push((op.Driver, i));
                        break;
                    case "Else":
                        if (stack.Count == 0 || stack.Peek().Driver != "If" || Alternatives.ContainsKey(stack.Peek().Index))
                            throw new FlowConfigurationError(op, "否则分支缺少对应的条件判断，或同一条件判断包含两个否则分支");
                        Alternatives[stack.Peek().Index] = i;
                        break;
                    case "End If":
                    case "End Loop":
                    case "End Group":
                        var expected = op.Driver.Substring(4);
                        if (stack.Count == 0 || stack.Peek().Driver != expected)
                            throw new FlowConfigurationError(op, $"{DriverCatalog.Translate(op.Driver)} 与当前块不匹配");
                        var start = stack.Pop().Index;
                        Ends[start] = i;
                        if (expected == "Loop")
                            LoopStarts[i] = start;
                        if (Alternatives.TryGetValue(start, out var alternative))
                            Ends[alternative] = i;
                        break;
                }
            }
            if (stack.Count > 0)
                throw new FlowConfigurationError(operations[stack.Peek().Index], $"{DriverCatalog.Translate(stack.Peek().Driver)} 缺少结束节点");

            foreach (var (i, op) in FlowLabels.Positions(operations))
            {
                if (FlowLabels.IsBound(op))
                {
                    try { _boundLabels.Add((i, ParamBag.FromYaml(op.ParametersRaw as YamlDotNet.RepresentationModel.YamlNode))); }
                    catch (InvalidOperationException error) { throw new FlowConfigurationError(op, error.Message); }
                    continue;
                }
                string label = FlowLabels.Name(op);
                if (string.IsNullOrWhiteSpace(label)) throw new FlowConfigurationError(op, "跳转标记名称为空");
                if (!_labels.TryAdd(label, i)) throw DuplicateLabel(label, _labels[label], i);
            }
        }

        public void ResetOutputSources()
        {
            var operations = Operations;
            NamedOutputSources = new(() =>
            {
                var names = new Dictionary<string, string>(operations.Count, StringComparer.Ordinal);
                foreach (var source in operations)
                    names[source.Name] = source.Uuid;
                return names;
            });
        }


       
        private FlowConfigurationError DuplicateLabel(string name, int first, int second) =>
            new(Operations[second], $"第 {first + 1} 行和第 {second + 1} 行使用了同名标记“{name}”");

        public int FindLabel(string target, int fromIndex, OpContext context = null)
        {
            if (string.IsNullOrWhiteSpace(target)) throw new InvalidOperationException("请选择跳转目标标记");
            int match = _labels.GetValueOrDefault(target, -1);
            // 预检时还没有本轮绑定值，动态名称必须在跳转执行当下解析。
            if (context == null && _boundLabels.Count != 0 && match < 0) return -1;
            foreach (var (index, source) in _boundLabels)
            {
                if (context == null) break;
                source.Context = context;
                string name = Convert.ToString(source.Bound("Mark"), System.Globalization.CultureInfo.InvariantCulture);
                if (string.IsNullOrWhiteSpace(name))
                    throw new FlowConfigurationError(Operations[index], $"第 {index + 1} 行的标记名称绑定为空");
                if (name != target) continue;
                if (match >= 0) throw DuplicateLabel(target, match, index);
                match = index;
            }
            if (match < 0) throw new InvalidOperationException($"跳转标记不存在：{target}");
            foreach (var (end, start) in LoopStarts)
            {
                if (match <= start || match >= end) continue;
                bool inside = context != null ? Loops.ContainsKey(start) : fromIndex > start && fromIndex < end;
                if (!inside)
                    throw new InvalidOperationException($"目标标记“{target}”在第 {start + 1} 行的循环体内，跳转前须先进入该循环");
            }
            return match;
        }
    }
}

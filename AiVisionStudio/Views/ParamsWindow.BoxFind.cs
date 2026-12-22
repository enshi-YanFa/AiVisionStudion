using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;

namespace AiVisionStudio.Views;

public partial class ParamsWindow
{
    private readonly DispatcherTimer _boxTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(32) };
    private NativeOverlay2D _boxLayer;
    private CancellationTokenSource _boxCancel;
    private BoxSearch.Box? _boxDraft;
    private string _boxOwner;
    private WeakReference<OpenCvSharp.Mat> _testedBoxFrame;
    private bool _boxChoosing, _boxTested, _boxPending, _boxBusy;
    private int _boxGeneration;
    private bool BoxActive => BoxSearch.Supports(_vm.SelectedOperation?.Driver) &&
        _vm.FindParameterNode(_vm.SelectedOperation.Uuid, [BoxSearch.Mode])?.Value == BoxSearch.BoxMode;
    private ParameterNode BoxNode => _vm.FindParameterNode(_vm.SelectedOperation.Uuid, [BoxSearch.Region]);

    private void InitializeBoxPreview()
    {
        _vm.BoxParametersChanged += OnBoxParametersChanged;
        Preview.GeometryDraftChanged += OnBoxDraft;
        _boxTimer.Tick += ComputeBoxPreview;
    }

    private void DisposeBoxPreview()
    {
        _vm.BoxParametersChanged -= OnBoxParametersChanged;
        Preview.GeometryDraftChanged -= OnBoxDraft;
        _boxTimer.Tick -= ComputeBoxPreview;
        StopBoxPreview(null);
        if (_boxLayer != null) _boxLayer.ImageTransform = null;
    }

    private void ConfigureBoxBar()
    {
        bool active = BoxActive;
        BoxBar.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        Preview.RequireCtrlForPan = active;
        if (!active)
        {
            if (_boxOwner != null)
            {
                if (_roiPath?.FirstOrDefault() == BoxSearch.Region) CancelRoiEditing();
                _boxOwner = null;
                StopBoxPreview(null);
            }
            return;
        }
        if (_boxLayer == null)
        {
            _boxLayer = new NativeOverlay2D { ImageTransform = Preview.Mat };
            Preview.Host.Children.Add(_boxLayer);
        }
        if (_boxOwner != _vm.SelectedOperation.Uuid)
        {
            _boxOwner = _vm.SelectedOperation.Uuid;
            _boxTested = false;
            StopBoxPreview(null);
        }
        bool hasBox = GeometryParameterDrawing.ReadImage(GeometryParameterDrawing.Target(BoxNode)) != null;
        var alternatives = _vm.FindParameterNode(_vm.SelectedOperation.Uuid, ["Display Candidates"]);
        BoxAlternatives.IsChecked = alternatives?.BoolValue == true;
        BoxAlternatives.IsEnabled = alternatives?.CanEditValue == true;
        BoxEdit.IsEnabled = hasBox;
        BoxDraw.Content = hasBox ? "重新框选" : "框选范围";
    }

    private void OnBoxDraw(object sender, RoutedEventArgs e)
    {
        if (!BoxActive || !_vm.CanEdit) return;
        var node = GeometryParameterDrawing.Target(BoxNode);
        if (node == null || _vm.HasParameterErrors) { BoxStatus("请先检查范围参数和绑定"); return; }
        _previewIndex = InputIndex();
        _previewIsCloud = false;
        _boxTested = false;
        RefreshPreview();
        if (!Preview.HasImage) { BoxStatus("请先加载输入图像"); return; }
        CancelRoiEditing();
        _roiOperation = node.OperationId;
        _roiPath = node.Path.ToArray();
        Preview.BeginGeometryDraw("rect2d", CommitImageRoi);
        StopBoxPreview("左键拖动框选，松开保存 · Esc 取消");
    }

    private void OnBoxEdit(object sender, RoutedEventArgs e)
    {
        if (!BoxActive) return;
        _boxTested = false;
        if (!BeginParameterDrawing(BoxNode)) BoxStatus(TestStatus.Text);
        else QueueBoxPreview();
    }

    private void OnBoxDraft(ImageGeometrySelection draft)
    {
        if (_closed || _roiPath?.FirstOrDefault() != BoxSearch.Region || !BoxActive) return;
        _boxDraft = draft == null ? null : new(new(draft.Center.X, draft.Center.Y), draft.Width, draft.Height, draft.Rotation);
        _boxTested = false;
        QueueBoxPreview(draft != null);
    }

    private void OnBoxParametersChanged()
    {
        if (_closed) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.InvokeAsync(OnBoxParametersChanged); return; }
        ConfigureBoxBar();
        if (!BoxActive) return;
        if (!_vm.IsMultiShotProject && _vm.CanEdit && _vm.SelectedOperation.State == OpState.None)
        {
            TestStatus.Text = "";
            TestStatus.ToolTip = null;
        }
        _boxTested = false;
        _boxDraft = null;
        if (_renderedPreviewIndex != InputIndex() && _vm.CanEdit)
        {
            _previewIndex = InputIndex();
            _previewIsCloud = false;
            QueuePreviewRefresh();
        }
        QueueBoxPreview();
    }

    private void OnBoxLive(object sender, RoutedEventArgs e)
    {
        _boxTested = false;
        if (sender == BoxAlternatives && BoxActive)
        {
            var node = _vm.FindParameterNode(_vm.SelectedOperation.Uuid, ["Display Candidates"]);
            if (node?.CanEditValue == true) node.BoolValue = BoxAlternatives.IsChecked == true;
        }
        if (sender == BoxLive) RefreshPreview();
        else QueueBoxPreview();
    }

    private void OnBoxChoice(object sender, SelectionChangedEventArgs e)
    {
        if (_boxChoosing || !BoxActive || !_vm.CanEdit || BoxChoice.SelectedIndex < 0) return;
        var node = _vm.FindParameterNode(_vm.SelectedOperation.Uuid, ["Candidate Index"]);
        if (node?.CanEditValue == true)
            node.Value = BoxChoice.SelectedIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private void SetBoxChoices(BoxSearch.Result result)
    {
        _boxChoosing = true;
        try
        {
            var labels = new List<string> { "自动选择" };
            if (result != null)
            {
                foreach (var m in result.Candidates)
                    labels.Add(m.Shape.IsCircle ? $"{labels.Count}  R {m.Shape.Radius:0.00}  ({m.Shape.A.X:0}, {m.Shape.A.Y:0})"
                        : $"{labels.Count}  {m.Segment.Angle:0.00}°  ·  {m.Shape.Length:0.0} px");
            }
            BoxChoice.ItemsSource = labels;
            int selected = result?.Options.Index ?? 0;
            BoxChoice.SelectedIndex = selected < labels.Count ? selected : -1;
            BoxChoice.IsEnabled = result != null && (_boxDraft == null) && (labels.Count > 1 || result.Options.Index != 0);
        }
        finally { _boxChoosing = false; }
    }

    private void BoxStatus(string text)
    {
        BoxNote.Text = text ?? "";
        BoxNote.ToolTip = text;
    }

    private void StopBoxPreview(string message)
    {
        _boxTimer.Stop();
        _boxGeneration++;
        _boxPending = false;
        _boxDraft = null;
        _boxCancel?.Cancel();
        _boxLayer?.SetOverlays(null, 0, 0);
        if (_boxLayer != null) SetBoxChoices(null);
        if (message != null) BoxStatus(message);
    }

    private void RememberTestedFrame()
    {
        if (!BoxActive) return;
        var input = _vm.SelectedPreviewInput();
        var source = input.Slot < 0 ? input.Image : _vm.Images.Get(input.Slot);
        _boxTested = source != null && _vm.SelectedOperation.State is OpState.Ok or OpState.Fail;
        _testedBoxFrame = _boxTested ? new(source) : null;
    }

    private void ObserveBoxFrame(OpenCvSharp.Mat source)
    {
        if (!_boxTested || _testedBoxFrame == null || !_vm.CanEdit) return;
        if (!_testedBoxFrame.TryGetTarget(out var previous) || !ReferenceEquals(previous, source))
        {
            _boxTested = false;
            _testedBoxFrame = null;
            TestStatus.Text = "";
            TestStatus.ToolTip = null;
        }
    }

    private void RefreshBoxFrame()
    {
        if (!BoxActive) return;
        ConfigureBoxBar();
        if (_boxTested)
        {
            StopBoxPreview("当前显示测试结果 · 修改范围或参数恢复实时预览");
            return;
        }
        QueueBoxPreview();
    }

    // Keep one worker per window and coalesce rapid changes to the latest position.
    // Drag events do not starve rendering. Releasing, switching image or editing a
    // parameter cancels the old generation so it cannot overwrite a new selection.
    private void QueueBoxPreview(bool dragging = false)
    {
        if (_closed || !BoxActive || _boxTested) return;
        if (!_vm.CanEdit) { StopBoxPreview("运行中"); return; }
        if (BoxLive.IsChecked != true) { StopBoxPreview("实时预览已关闭 · 点击测试应用"); return; }
        if (_vm.HasParameterErrors) { StopBoxPreview("请修正无效参数"); return; }
        if (!Preview.HasImage || _renderedPreviewIndex != InputIndex())
        {
            StopBoxPreview(Preview.HasImage ? "请切换到输入图像，或点击框选范围" : "请先加载输入图像");
            return;
        }
        if (!dragging)
        {
            _boxGeneration++;
            _boxCancel?.Cancel();
            _boxLayer?.SetOverlays(null, 0, 0);
            BoxChoice.IsEnabled = false;
        }
        _boxPending = true;
        if (!_boxBusy && !_boxTimer.IsEnabled) _boxTimer.Start();
    }

    private async void ComputeBoxPreview(object sender, EventArgs args)
    {
        _boxTimer.Stop();
        if (_closed || !_boxPending || _boxBusy || !BoxActive || _boxTested) return;
        _boxPending = false;
        _boxBusy = true;
        var run = _boxGeneration;
        using var cancel = new CancellationTokenSource();
        _boxCancel = cancel;
        bool Current() => !_closed && run == _boxGeneration && !cancel.IsCancellationRequested && BoxActive && !_boxTested;
        try
        {
            var op = _vm.SelectedOperation;
            var parameters = _vm.GeometryParameters();
            var circle = op.Driver == BoxSearch.Circle;
            var settings = BoxSearch.Settings.Read(parameters, circle, _boxDraft);
            bool points = parameters.Bool("Display Points"), geometry = parameters.Bool(circle ? "Display Circle" : "Display Segment", true);
            bool alternatives = parameters.Bool("Display Candidates");
            if (settings.Area.Width < 10 || settings.Area.Height < 10)
            {
                _boxLayer?.SetOverlays(null, 0, 0);
                SetBoxChoices(null);
                BoxStatus("请点击“框选范围”，在图像上拖出至少 10 × 10 px 的矩形");
                return;
            }
            using var frame = Preview.RetainPreviewFrame();
            if (frame == null) { StopBoxPreview("请先加载输入图像"); return; }
            var result = await Task.Run(() =>
            {
                cancel.Token.ThrowIfCancellationRequested();
                using var crop = BoxSearch.Capture(frame, settings);
                return BoxSearch.Find(crop, settings, cancel.Token);
            }, cancel.Token);
            if (!Current()) return;
            var graphics = BoxSearch.Graphics(result, !Preview.IsDrawingGeometry, true, alternatives, points, geometry);
            _boxLayer.SetOverlays(_showOverlays ? graphics : null, frame.Width, frame.Height);
            SetBoxChoices(result);
            BoxStatus(result.Message);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (Current())
            {
                _boxLayer?.SetOverlays(null, 0, 0);
                SetBoxChoices(null);
                BoxStatus(ex.Message);
            }
        }
        finally
        {
            _boxCancel = null;
            _boxBusy = false;
            if (!_closed && _boxPending) _boxTimer.Start();
        }
    }
}

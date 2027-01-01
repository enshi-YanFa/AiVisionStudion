using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AiVisionStudio.Models;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

public partial class ParamsWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly Action<string> _openController;
    private ParamItem _deviceInput;
    private string _ssznDeviceId;
    private int? _previewIndex;
    private int? _renderedPreviewIndex;
    private int? _renderedInputIndex;
    private bool _previewEditedInput;
    private bool? _previewIsCloud;
    private (ProgramModel Program, int Index, string InitialView, double ZScale)? _previewCameraPane;
    private bool _showOverlays = true;
    private bool _closeAfterTest;
    private bool _layoutQueued;
    private bool _closed;
    private System.Windows.Threading.DispatcherOperation _previewRefresh;

    public ParamsWindow(MainViewModel vm) : this(vm, null) { }

    public ParamsWindow(MainViewModel vm, Action<string> openController)
    {
        InitializeComponent();
        if (IsPairTool(vm.SelectedOperation?.Driver)) { Width=1140; Height=740; }
        if (BoxSearch.Supports(vm.SelectedOperation?.Driver)) { Width=1180; Height=780; }
        if (vm.SelectedOperation?.Driver == "ONNX Segmentation") { Width = 1200; Height = 620; }
        WindowScreenBehavior.Attach(this);
        _vm = vm;
        _openController = openController;
        DataContext = vm;
        if (vm.SelectedOperation?.Driver is "2D Calib Trans" or "2D Unit Conversion")
        {
            DistanceGuideButton.Visibility = Visibility.Visible;
            DistanceGuideButton.IsEnabled = !vm.IsMultiShotProject;
        }
        if (vm.SelectedOperation?.Driver == "2D Unit Conversion" &&
            vm.AllParameterNodes.FirstOrDefault(n => n.Name == "Field Action") is {} mode)
        {
            TestButton.Width = 112;
            PropertyChangedEventManager.AddHandler(mode, OnFieldActionChanged, "Value");
            RefreshTestCaption();
        }
        if (vm.SelectedOperation?.Driver == "2D Calib Trans")
        {
            TestButton.Content = "一键标定";
            HeightGuideButton.Visibility = Visibility.Visible;
            HeightGuideButton.IsEnabled = !vm.IsMultiShotProject;
            BoardGuideButton.Visibility = Visibility.Visible;
            BoardGuideButton.IsEnabled = !vm.IsMultiShotProject;
            TestButton.Width = 86;
            TestButton.ToolTip = "运行至本步。设置导出路径后写入标定文件，留空仅预览误差。";
        }
        if (vm.IsMultiShotProject)
        {
            TestButton.IsEnabled = false;
            TestButton.ToolTip = TestStatus.ToolTip = MainViewModel.MultiShotTestNotice;
            TestStatus.Text = "联机测试已禁用";
        }
        _vm.ImageChanged += OnImageChanged;
        _vm.PropertyChanged += OnViewModelChanged;
        _vm.ParameterGroups.CollectionChanged += OnParameterGroupsChanged;
        Preview.SaveRequested += (_, raw) => SavePreview(raw);
        InitializePairPicking();
        InitializeBoxPreview();
        ConfigureLayout();
        if (IsFrameMean) { Width = 1080; Height = 700; }
        if (IsMatchTool)
        {
            SampleList.ItemsSource = _samples;
            TitleHeight.Height = new GridLength(40);
            MinWidth=860;
            GenericResultLabel.Visibility=Visibility.Collapsed;
            MatchShortcut.Visibility=Visibility.Visible;
            MinHeight=560;
            TestButton.Width=104;
            TestButton.Height=35;
            TestButton.FontSize=14;
            TestButton.FontWeight=FontWeights.SemiBold;
            TestButton.Background=(System.Windows.Media.Brush)FindResource("Accent");
            TestButton.Foreground=(System.Windows.Media.Brush)FindResource("Bg");
            MatchToolbar.Visibility = MatchImageSelector.Visibility = Visibility.Visible;
            ImageCommands.Visibility = Visibility.Collapsed;
            Preview.DockToolsAboveImage(MatchViewTools);
            TestButton.ToolTip = "测试当前模板或未保存的训练草稿 (Ctrl+Enter)";
            MatchTabs.SelectionChanged += RestoreTrainingHandles;
            MatchTabs.SelectionChanged += (_,args)=>{ if(args.OriginalSource==MatchTabs) SyncMatchSteps(); };
            SyncMatchSteps();
            LeftPane.Children.Remove(EditorFooter);
            LeftPane.RowDefinitions[1].Height = new GridLength(0);
            EditorFooter.Padding = new Thickness(16, 8, 16, 8);
            MatchFooter.Content = EditorFooter;
            Width = 1360;
            Height = 820;
            RightPane.Children.Remove(OutputPane);
            MatchOutputHost.Content = OutputPane;
            OutputDivider.Visibility = Visibility.Collapsed;
            OutputHeight.Height = new GridLength(0);
        }
        SizeChanged+=(_,_)=>AdaptLayout();
        Loaded += (_, _) =>
        {
            AdaptLayout();
            RefreshPreview();
        };
        Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            _closed = true;
            ReleaseTemplate();
            _previewRefresh?.Abort(); _previewRefresh = null;
            _vm.ImageChanged -= OnImageChanged;
            _vm.PropertyChanged -= OnViewModelChanged;
            _vm.ParameterGroups.CollectionChanged -= OnParameterGroupsChanged;
            if (_deviceInput != null) _deviceInput.PropertyChanged -= OnDeviceInputChanged;
            DisposePairPicking();
            DisposeBoxPreview();
            HideFrameSplit();
            Preview.Clear();
        };
        PreviewKeyDown += OnKeyDown;
    }

    private void OnParameterGroupsChanged(object sender, NotifyCollectionChangedEventArgs e)
        => QueueLayout();

    private void QueueLayout()
    {
        if (_layoutQueued || _closed) return;
        _layoutQueued = true;
        Dispatcher.InvokeAsync(() => { _layoutQueued = false; if (!_closed) ConfigureLayout(); }, System.Windows.Threading.DispatcherPriority.Background);
    }
    private void OnShowAllResults(object sender,RoutedEventArgs e)
    {
        if(!_vm.CanEdit||sender is not Button{DataContext:ParameterGroup group} button)return;
        var enabled=bool.TryParse(button.Tag?.ToString(),out var value)&&value;
        foreach(var node in group.Items.Concat(group.AdvancedItems).Where(n=>n.IsBoolean&&n.CanEditValue))node.BoolValue=enabled;
        _showOverlays = true;
        TestStatus.Text = enabled ? "结果显示选项已开启" : "结果显示选项已关闭";
        if (!_vm.IsMultiShotProject) TestStatus.Text += "，点击测试刷新。";
    }

    private string _layoutKind;
    private void ConfigureLayout()
    {
        BindControllerShortcut();
        ConfigurePairBar();
        ConfigureBoxBar();
        CompareFramesButton.Visibility = IsFrameMean ? Visibility.Visible : Visibility.Collapsed;
        var kind = _vm.ToolWindowKind;
        bool archive = _vm.SelectedOperation?.Driver == "Production Archive";
        bool onnx = _vm.SelectedOperation?.Driver == "ONNX Segmentation";
        var script = kind == "script";
        var list = kind.StartsWith("list_", StringComparison.Ordinal) && kind != "list_recipe";
        var single = kind is "basic" or "none" or "list_vertical";
        var groups = new ObservableCollection<ParameterGroup>();
        foreach (var original in _vm.ParameterGroups)
        {
            if (IsFrameMean && original.Field == "basic")
            {
                AddFrameGroups(original, groups);
                continue;
            }
            var group = new ParameterGroup
            {
                Title = IsFrameMean && original.Field == "input" ? "输入输出" : original.Title, Field = original.Field,
                HeightWeight = archive ? (original.Field == "input" ? 48 : 52)
                    : onnx ? (original.Field == "input" ? 45 : 55) : null
            };
            foreach (var node in original.Items.Where(node => !list || node.Kind != "list")) group.Items.Add(node);
            foreach (var node in original.AdvancedItems) group.AdvancedItems.Add(node);
            if (group.Items.Count > 0 || group.AdvancedItems.Count > 0) groups.Add(group);
        }
        ParameterGroupItems.ItemsSource = groups;
        var previousTab = IsFrameMean ? (CompactGroups.SelectedItem as ParameterGroup)?.Field : null;
        CompactGroups.ItemsSource=groups;
        if (IsFrameMean)
            CompactGroups.SelectedItem = groups.FirstOrDefault(g=>g.Field==previousTab &&
                (g.Field!="registration" || !IsReconstruction)) ?? groups.First();
        ConfigureMatchPanel(groups);
        FormBody.Visibility = script ? Visibility.Collapsed : Visibility.Visible;
        ScriptHost.Visibility = script ? Visibility.Visible : Visibility.Collapsed;
        if (script && ScriptHost.Content == null) ScriptHost.Content = new ScriptToolEditor { DataContext = _vm };
        RightPane.Visibility = single || script ? Visibility.Collapsed : Visibility.Visible;
        MainDivider.Visibility = single || script ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumnSpan(LeftPane, single || script ? 3 : 1);
        if (_layoutKind != kind)
        {
            _layoutKind = kind;
            int leftWeight = IsMatchTool ? 33 : kind == "list_script" ? 58 : onnx ? 48 : 40;
            RightWidth.Width = single || script ? new GridLength(0) : new GridLength(100 - leftWeight, GridUnitType.Star);
            LeftWidth.Width = new GridLength(leftWeight, GridUnitType.Star);
        }
        PreviewPane.Visibility = kind is "image" or "list_image" ? Visibility.Visible : Visibility.Collapsed;
        SpecializedPreview.Visibility = kind is "list_horizontal" or "list_script" or "list_recipe" ? Visibility.Visible : Visibility.Collapsed;
        if (kind == "list_horizontal") SpecializedPreview.Content = new ToolListEditor { DataContext = _vm };
        else if (kind == "list_script") SpecializedPreview.Content = SpecializedPreview.Content as ExpressionToolEditor ?? new ExpressionToolEditor { DataContext = _vm };
        else if (kind == "list_recipe") SpecializedPreview.Content = new RecipeToolPreview { DataContext = _vm };
        else SpecializedPreview.Content = null;
        var inlineList = kind is "list_vertical" or "list_image" or "list_script";
        InlineListHost.Visibility = inlineList ? Visibility.Visible : Visibility.Collapsed;
        InlineListHeight.Height = inlineList ? new GridLength(groups.Count == 0 ? 1 : 2, GridUnitType.Star) : new GridLength(0);
        FormHeight.Height = inlineList && groups.Count == 0 ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        InlineListHost.Content = inlineList ? new ToolListEditor { DataContext = _vm } : null;
        AdaptLayout();
    }

    /// <summary>仅在此采集步骤使用已启用的深视控制器时提供参数入口，兼容设备名和设备 ID。</summary>
    private void BindControllerShortcut()
    {
        if (_deviceInput != null) _deviceInput.PropertyChanged -= OnDeviceInputChanged;
        _deviceInput = _openController != null && _vm.SelectedOperation?.Driver == "ES Device Acquire"
            ? _vm.Params.FirstOrDefault(item => item.Name == "Device") : null;
        if (_deviceInput != null) _deviceInput.PropertyChanged += OnDeviceInputChanged;
        RefreshControllerShortcut();
    }

    private void OnDeviceInputChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ParamItem.Value)) RefreshControllerShortcut();
    }

    private void RefreshControllerShortcut()
    {
        _ssznDeviceId = _deviceInput == null ? null : _vm.ReadDevices().FirstOrDefault(device => device.Enabled
            && device.Protocol == "深视3D" && (device.Id == _deviceInput.Value || device.Name == _deviceInput.Value))?.Id;
        ControllerParametersButton.Visibility = _ssznDeviceId == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnControllerParameters(object sender, RoutedEventArgs e)
    {
        if (_vm.CanEdit && _ssznDeviceId != null) _openController(_ssznDeviceId);
    }

    private GridLength _stackedOutputHeight = new(48, GridUnitType.Star);
    public bool IsStackedLayout {get;private set;}
    private void AdaptLayout()
    {
        bool archive = _vm.SelectedOperation?.Driver == "Production Archive";
        var split = RightPane.Visibility == Visibility.Visible;
        var narrow = split && !IsMatchTool && !archive && ActualWidth > 0 && ActualWidth < 900;
        if (narrow != IsStackedLayout)
        {
            if (IsStackedLayout) _stackedOutputHeight = LowerHeight.Height;
            LowerHeight.Height = narrow ? _stackedOutputHeight : new GridLength(0);
            IsStackedLayout = narrow;
        }
        MinHeight = narrow && _layoutKind == "list_script" ? 470 : 420;
        UpperHeight.MinHeight = narrow ? 116 : 0;
        LowerHeight.MinHeight = narrow ? (_layoutKind == "list_script" ? 264 : 188) : 0;
        HorizontalDividerHeight.Height = narrow ? GridLength.Auto : new GridLength(0);
        Grid.SetRow(RightPane, narrow ? 2 : 0);
        Grid.SetColumn(RightPane, narrow ? 0 : 2);
        Grid.SetColumnSpan(RightPane, narrow ? 3 : 1);
        Grid.SetColumnSpan(LeftPane, narrow || !split ? 3 : 1);
        RightWidth.MinWidth = split && !narrow ? (archive ? 300 : 360) : 0;
        LeftWidth.MinWidth = narrow ? 0 : IsMatchTool ? 382 : archive ? 280 : 300;
        DividerWidth.Width = split && !narrow ? GridLength.Auto : new GridLength(0);
        Grid.SetRow(MainDivider, narrow ? 1 : 0);
        Grid.SetColumn(MainDivider, narrow ? 0 : 1);
        Grid.SetColumnSpan(MainDivider, narrow ? 3 : 1);
        MainDivider.ResizeDirection = narrow ? GridResizeDirection.Rows : GridResizeDirection.Columns;
        PreviewHeight.MinHeight = _layoutKind == "list_script" ? 156 : narrow ? 72 : 110;
        OutputHeight.MinHeight = IsMatchTool ? 0 : 96;
        bool tabs = narrow || IsFrameMean;
        ParameterGroupItems.Visibility = tabs ? Visibility.Collapsed : Visibility.Visible;
        CompactGroups.Visibility = tabs ? Visibility.Visible : Visibility.Collapsed;
        if (IsMatchTool) ParameterGroupItems.Visibility = CompactGroups.Visibility = Visibility.Collapsed;
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindButton(source) != null) return;
        if (e.ClickCount == 2) { ToggleMaximize(); return; }
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private static Button FindButton(DependencyObject value)
    {
        while (value != null)
        {
            if (value is Button button) return button;
            value = value is Visual ? VisualTreeHelper.GetParent(value) : LogicalTreeHelper.GetParent(value);
        }
        return null;
    }

    private void OnMaximize(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (IsMatchTool && RegionOverview.Visibility != Visibility.Visible)
        {
            TestStatus.Text="请先完成掩膜或原点编辑";
            return;
        }
        if (_modelFrame != null) { TestStatus.Text="请先确认或取消训练草稿"; return; }
        if(!FinishRoiBeforeTest())return;
        Keyboard.ClearFocus();
        if (!_vm.CanEdit || !_vm.ApplyParameters())
        {
            TestStatus.Text = "请修正无效参数";
            TestStatus.ToolTip = _vm.Status;
            return;
        }
        // Native tool Save accepts parameters into the current project; project Save writes the file.
        if (IsFrameMean) RefreshPreview();
        TestStatus.Text = _vm.IsDirty ? "已应用，工程待保存" : "参数已应用";
        TestStatus.ToolTip = "参数已应用到内存。使用主窗口的保存按钮写入工程文件。";
    }

    private void OnFieldActionChanged(object sender, PropertyChangedEventArgs e)
    {
        if (!_vm.IsRunning) RefreshTestCaption();
    }

    private void NavigateMatch(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Primitives.ButtonBase {CommandParameter: string name} &&
            FindName(name) is TabItem {IsEnabled:true} page && MatchTabs.IsEnabled &&
            RegionOverview.Visibility==Visibility.Visible)
            MatchTabs.SelectedItem=page;
        SyncMatchSteps();
    }

    private void SyncMatchSteps()
    {
        var page=MatchTabs.SelectedItem as TabItem ?? TrainingSettings;
        bool template=page==TrainingSettings || page==RegionSettings || page==TuneSettings;
        bool setup=page==SearchSettings || page==SearchRegionPage;
        TemplateStep.IsChecked=template;
        SetupStep.IsChecked=setup;
        ResultsStep.IsChecked=!template && !setup;
        var root=template ? TrainingSettings : setup ? SearchSettings : MatchResults;
        DetailHeader.Visibility=page==root ? Visibility.Collapsed : Visibility.Visible;
        DetailTitle.Text=page.Header.ToString();
        DetailBack.CommandParameter=root.Name;
        NextMatch.Content=template ? "匹配设置  →" : setup ? "查看结果  →" : "←  调整匹配";
        NextMatch.CommandParameter=setup ? nameof(MatchResults) : nameof(SearchSettings);
        RegionMode.Text=_matchFields.Any(n=>n.Name=="Use Region" && n.BoolValue) ? "指定区域  ›" : "全图  ›";
    }

    private void RefreshTestCaption()
    {
        MatchRun.Content = "▶  运行";
        TestButton.Content = _vm.SelectedOperation?.Driver switch
        {
            "2D Calib Trans" => "一键标定",
            "2D Unit Conversion" when _vm.AllParameterNodes.Any(n => n.Name == "Field Action" && n.Value == "一键标定验证") => "一键标定验证",
            "2D Unit Conversion" when _vm.AllParameterNodes.Any(n => n.Name == "Field Action" && n.Value == "直接换算长度") => "换算长度",
            "2D Unit Conversion" when _vm.AllParameterNodes.Any(n => n.Name == "Field Action" && n.Value == "直接换算面积") => "换算面积",
            "Basic Shape Match" => "测试",
            _ => "测试"
        };
    }

    private async void OnTest(object sender, RoutedEventArgs e)
    {
        if (_draftTest != null) { _draftTest.Cancel(); return; }
        if (_tuning != null) return;
        // Ctrl+Enter also invokes this method, independently of the button's enabled state.
        if (_vm.IsMultiShotProject)
        {
            TestStatus.Text = "请用离线工程调试";
            TestStatus.ToolTip = MainViewModel.MultiShotTestNotice;
            return;
        }
        if (_vm.IsRunning)
        {
            if (_vm.StopCommand.CanExecute(null)) _vm.StopCommand.Execute(null);
            TestStatus.Text = "正在停止";
            return;
        }
        if (IsMatchTool && RegionOverview.Visibility != Visibility.Visible)
        {
            TestStatus.Text="请先完成掩膜或原点编辑";
            return;
        }
        if (_modelFrame != null) { await TestTrainingDraft(); return; }
        if(!FinishRoiBeforeTest())return;
        Keyboard.ClearFocus();
        if (!_vm.ApplyParameters())
        {
            TestStatus.Text = "请修正无效参数";
            TestStatus.ToolTip = _vm.Status;
            return;
        }
        if (BoxActive)
        {
            _boxTested = true;
            _testedBoxFrame = null;
            StopBoxPreview("正在测试…");
        }
        TestButton.Content = MatchRun.Content = "停止";
        TestStatus.Text = "测试中";
        MatchDiagnosis.Visibility = Visibility.Collapsed;
        try
        {
            ClearBurstPreview();
            var tested = _vm.SelectedOperation;
            await _vm.TestSelectedAsync();
            if (_closed) return;
            if (tested == _vm.SelectedOperation && tested is { Driver: "ES Device Acquire", State: OpState.Ok })
            {
                _previewIndex = null;
                _previewIsCloud = null;
                _previewEditedInput = false;
                if (_vm.LastOpOutputs.TryGetValue(tested.Uuid, out var outputs) &&
                    outputs.Get("IM Out") is int start && outputs.Get("BurstCount") is int count)
                    SetBurstPreview(start, count);
                RefreshPreview();
            }
            if (IsMatchTool)
            {
                var operation = _vm.SelectedOperation;
                MatchState.Text = $"{(operation.State == OpState.Ok ? "通过" : "未通过")}    {operation.ElapsedMs:0.0} ms";
                if (_vm.LastOpOutputs.TryGetValue(operation.Uuid, out var matchOutput) &&
                    matchOutput.Get("Score") is double score)
                    MatchState.Text += $"    匹配 {matchOutput.Get("MatchCount") ?? 0} 个    得分 {score:0.000}";
                if (matchOutput?.Get("FeatureCoverage") is double coverage)
                    MatchState.Text += $"\n覆盖率 {coverage:P1}    综合置信度 {matchOutput.GetDouble("MatchConfidence"):0.000}    边缘偏差 {matchOutput.GetDouble("EdgeError"):0.00} px";
                ShowMatches(matchOutput, operation.ElapsedMs);
                MatchTabs.SelectedItem = MatchResults;
                OutputTitle.Text = ShapeSelected ? "输出参数 · 基于形状" : "输出参数 · 基于灰度";
                if (_vm.SelectedOperation is { State: OpState.Fail } failure)
                {
                    MatchDiagnosis.Text = string.IsNullOrWhiteSpace(failure.RuntimeSummary) ? failure.ErrorMessage : failure.RuntimeSummary;
                    if (!string.IsNullOrWhiteSpace(MatchDiagnosis.Text)) MatchDiagnosis.Visibility = Visibility.Visible;
                }
                else if (!string.IsNullOrWhiteSpace(_vm.SelectedOperation?.RuntimeSummary))
                {
                    MatchDiagnosis.Text = _vm.SelectedOperation.RuntimeSummary;
                    MatchDiagnosis.Visibility = Visibility.Visible;
                }
            }
            if (IsFrameMean || MainViewModel.IsDeepLearningInspection(_vm.SelectedOperation?.Driver) || IsPairTool(_vm.SelectedOperation?.Driver) || BoxActive)
            {
                RememberTestedFrame();
                // Testing ends ROI/input inspection. Display this run's result, or its input when inference failed.
                _previewIndex = null;
                _previewIsCloud = null;
                _previewEditedInput = false;
                RefreshPreview();
            }
            TestStatus.Text = _vm.SelectedResult;
            TestStatus.ToolTip = _vm.Status;
            if (IsFrameMean && tested == _vm.SelectedOperation && tested.State == OpState.Ok &&
                _vm.LastOpOutputs.TryGetValue(tested.Uuid, out var result) && result.Get("DuplicateCount") is int repeated && repeated > 0)
            {
                TestStatus.Text = "检测到重复帧";
                TestStatus.ToolTip = "请确认输入图像来自不同的曝光。重复图像无法通过融合增加细节。";
            }
            if (IsFrameMean && tested == _vm.SelectedOperation && tested.State == OpState.Ok &&
                _vm.LastOpOutputs.TryGetValue(tested.Uuid,out var fusion) && fusion.Get("FallbackFrame") is int frame && frame>0)
            {
                TestStatus.Text = $"未融合 · 第 {frame} 帧";
                TestStatus.ToolTip = fusion.Get("Message");
            }
        }
        catch (Exception ex)
        {
            if (_closed) return;
            TestStatus.Text = "测试失败";
            TestStatus.ToolTip = ex.Message;
        }
        finally
        {
            if (!_closed)
            {
                RefreshTestCaption();
                if (_closeAfterTest) Close();
            }
        }
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (HandlePairKey(e.Key)) { e.Handled = true; return; }
        if (e.Key == Key.Escape && OriginEditor.Visibility == Visibility.Visible) { CancelOrigin(sender, e); e.Handled = true; return; }
        if (_maskPixels != null && e.Key == Key.Escape)
        {
            if (_maskPath.Count > 0) ResetMaskPath();
            else CancelMask(sender, e);
            e.Handled = true;
            return;
        }
        if (_maskPixels != null && _maskPath.Count > 0 && e.Key == Key.Enter)
        {
            FinishPolygon();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _modelFrame != null) { CancelModel(sender, e); e.Handled = true; return; }
        if (e.Key == Key.Escape && ScriptHost.Content is ScriptToolEditor editor && editor.DismissCompletion())
        {
            e.Handled = true;
            return;
        }
        if ((e.Key==Key.Escape||Preview.IsKeyboardFocusWithin) && ((Preview.IsDrawingGeometry && Preview.HandleGeometryKey(e.Key)) || (Preview.IsDrawingCloudGeometry && Preview.HandleCloudGeometryKey(e.Key))))
        {
            if (IsFrameMean && e.Key==Key.Escape) RefreshPreview();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        else if (e.Key == Key.F1) { try{ManualCatalog.Open(ManualCatalog.UrlFor(_vm.SelectedOperation?.Driver));}catch(Exception ex){TestStatus.Text=ex.Message;}e.Handled=true; }
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && e.Key == Key.Enter)
        {
            OnTest(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && e.Key == Key.S)
        {
            OnSave(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void OnWindowClosing(object sender, CancelEventArgs e)
    {
        if (_vm.IsRunning)
        {
            _closeAfterTest = true;
            if (_vm.StopCommand.CanExecute(null)) _vm.StopCommand.Execute(null);
            TestStatus.Text = "正在停止";
            e.Cancel = true;
            return;
        }
        if (!_vm.HasParameterErrors) return;
        var answer = MessageBox.Show(this, "参数包含无效输入。是否放弃无效输入并关闭？\n已生效的有效修改会保留。",
            "参数未通过验证", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) { e.Cancel = true; _closeAfterTest = false; return; }
        _vm.DiscardInvalidParameterEdits();
    }

    private void OnViewModelChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedResult) && IsFrameMean && !_committingRoi &&
            _vm.SelectedOperation.State == OpState.None && Dispatcher.CheckAccess())
        {
            TestStatus.Text="参数已修改，请重新测试";
            TestStatus.ToolTip=TestStatus.Text;
            _previewIndex=null;
            _previewIsCloud=null;
            QueuePreviewRefresh();
        }
        if (e.PropertyName == nameof(MainViewModel.ToolWindowKind))
        {
            QueueLayout();
            QueuePreviewRefresh();
        }
        else if (e.PropertyName is nameof(MainViewModel.SelectedOperation) or nameof(MainViewModel.Is3DTool))
        {
            void Update()
            {
                CancelRoiEditing();
                if (e.PropertyName == nameof(MainViewModel.SelectedOperation)) { HideFrameSplit(); ClearBurstPreview(); }
                _renderedPreviewIndex = _renderedInputIndex = null;
                _previewEditedInput = false;
                _previewIndex = null;
                _previewIsCloud = null;
                QueuePreviewRefresh();
            }
            if (Dispatcher.CheckAccess()) Update();
            else Dispatcher.InvokeAsync(Update);
        }
        else if(e.PropertyName==nameof(MainViewModel.Status)&&_vm.CanEdit&&!_committingRoi)QueueEditedRoiRefresh();
        else if(e.PropertyName==nameof(MainViewModel.CanEdit)&&!_vm.CanEdit){_previewEditedInput=false;CancelRoiEditing();}
    }

    private void OnOutputExpanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TreeViewItem { DataContext: VarRow row }) row.Expand();
    }

    private void OnImageChanged(object sender, EventArgs e)
    {
        if (e is InspectionIdleEventArgs) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.InvokeAsync(QueuePreviewRefresh); return; }
        if (_writingPair || PreviewPane.Visibility != Visibility.Visible) return;
        if (e is ImageUpdateEventArgs update && update.Slot != PreviewIndex() && !(IsFrameMean && update.Slot == InputIndex())) return;
        RefreshPreview();
    }

    public void RefreshPreview()
    {
        if (_modelFrame != null) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.InvokeAsync(QueuePreviewRefresh); return; }
        _previewRefresh?.Abort(); _previewRefresh = null;
        if (_closed || _vm == null || Preview == null || _vm.ToolWindowKind is not ("image" or "list_image")) return;
        ClearPairPreview();
        var index = PreviewIndex();
        UpdateBurstPreview(index);
        Preview.ViewIndex = index;
        _renderedPreviewIndex=index;
        var input = _vm.SelectedPreviewInput();
        _renderedInputIndex = input.Slot;
        if (BoxActive) ObserveBoxFrame(input.Slot < 0 ? input.Image : _vm.Images.Get(input.Slot));
        var cloud = _vm.Clouds.Get(index);
        var mat = index < 0 ? input.Image : _vm.Images.Get(index);
        var selected = _vm.SelectedOperation;
        bool automatic = !_previewIndex.HasValue && !_previewEditedInput;
        bool showOverlays = _showOverlays;
        bool inference = MainViewModel.IsDeepLearningInspection(selected?.Driver);
        var report = inference && _vm.LastOpOutputs.TryGetValue(selected.Uuid, out var value) ? value : null;
        bool completed = selected?.State is (OpState.Ok or OpState.Fail) && report?.Get("InspectionCompleted") is true;
        bool showResult = automatic && completed && report.Get("Image") is OpenCvSharp.Mat { IsDisposed: false };
        if (showResult) mat = (OpenCvSharp.Mat)report.Get("Image");
        var preferCloud = _previewIsCloud ?? _vm.Is3DTool;
        var hasCloud = cloud != null && cloud.Count > 0;
        var hasImage = mat != null && !mat.IsDisposed && !mat.Empty();
        bool slotHasProfile = _vm.Profiles.TryGetValue(index, out var profile) && profile.Count > 0;
        // A later tool may replace the contents of IM Out with a profile or a cloud.
        var hasProfile = !showResult && slotHasProfile;
        var cloudMode = !showResult && hasCloud && (preferCloud || !hasImage);
        PreviewMode.Text = hasProfile ? "1D模式" : cloudMode || (!hasImage && _vm.Is3DTool) ? "3D模式" : "2D模式";
        var pane = ImageWorkspace.FindPaneLayout(_vm.SelectedProgram?.LayoutOwner, index);
        string title = index >= 0 ? ImageWorkspace.FormatPaneTitle(index, pane) : "上游输入图像";
        PreviewSlot.Text = showResult ? $"{title} · 检测结果" : title;
        bool failed = inference && selected.IsFail && !completed;
        PreviewFailure.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        if (failed)
        {
            var reason = selected.ErrorMessage;
            PreviewFailure.Text = $"推理失败 · {reason}";
            if (automatic && hasImage && index >= 0) PreviewSlot.Text = $"{title} · 上游输入图像";
        }
        string initialView = pane != null && pane.Children.TryGetValue("cloudView", out var view) ? view.ToString() : "Top";
        double zScale = ImageWorkspace.PaneZDisplayScale(pane);
        var cameraPane = (_vm.SelectedProgram, index, initialView, zScale);
        // 连续刷新（含空帧）沿用用户旋转、平移和缩放后的视角；切换 IM 时应用该槽位的初始视角。
        if (_previewCameraPane != cameraPane)
        {
            Preview.SetInitialCloudView(initialView);
            Preview.SetCloudZDisplayScale(zScale);
            _previewCameraPane = cameraPane;
        }
        bool regionPreview = !hasProfile && cloudMode && index == InputIndex() &&
            _vm.SelectedOperation?.Driver is "3D Radial Sampling Region" or "3D Connected Plane Region";
        if (!regionPreview) ResetRegionPreview();
        if (regionPreview) ShowRegionPreview(cloud, index);
        else if (hasProfile) Preview.ShowProfile(profile);
        else if (cloudMode)
            Preview.ShowCloud(cloud, showOverlays ? _vm.TextOverlays.Where(x => x.ViewIndex < 0 || x.ViewIndex == index) : null,
                showOverlays ? _vm.BoxOverlays.Where(x => x.ViewIndex < 0 || x.ViewIndex == index) : null,
                ImageWorkspace.PaneFrameSource(pane, _vm.Clouds));
        else if (hasImage) Preview.ShowMat(mat);
        else Preview.Clear();
        if (IsFrameMean && hasImage && !cloudMode && !hasProfile && !_vm.HasParameterErrors)
        {
            Preview.ShowGeometrySelection(showOverlays && (!IsReconstruction || index==input.Slot) ? FrameSelection() : null);
            if (index==input.Slot) PreviewFrameCrop();
            else if (!automatic || !ShowFrameResult(index,mat)) HideFrameSplit();
        }
        else HideFrameSplit();
        Preview.SetSourceLabel(index < 0 ? title : showResult ? "" : _vm.GetImageSourceLabel(index));
        bool liveBox = BoxActive && !_boxTested && BoxLive.IsChecked==true && _vm.CanEdit && index==input.Slot;
        if (!regionPreview) Preview.SetNativeOverlays(showOverlays ? _vm.NativeOverlays.Where(x =>
            (x.ViewIndex < 0 || x.ViewIndex == index) &&
            !(liveBox && Equals(x.Values.GetValueOrDefault("_owned_operation"),selected?.Uuid))) : null);
        if (IsMatchTool && !regionPreview) HighlightSelection();
        EmptyPreview.Visibility = hasImage || hasCloud || hasProfile ? Visibility.Collapsed : Visibility.Visible;
        PreviewTextOverlay.Visibility = showOverlays && !cloudMode && hasImage ? Visibility.Visible : Visibility.Collapsed;
        RefreshBoxFrame();
    }

    private void QueuePreviewRefresh()
    {
        if (_closed || _previewRefresh?.Status == System.Windows.Threading.DispatcherOperationStatus.Pending) return;
        _previewRefresh = Dispatcher.InvokeAsync(() => { _previewRefresh = null; RefreshPreview(); }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void OnFit(object sender, RoutedEventArgs e)
    {
        Preview.FitView();
        if (_frameSide?.HasImage == true) _frameSide.FitView();
    }

    private void OnToggleOverlays(object sender, RoutedEventArgs e)
    {
        _showOverlays = !_showOverlays;
        RefreshPreview();
    }

    // 仅借用本次测试的帧引用。槽位被后续操作重写后，不再将其标为同一批次。
    private int _burstStart;
    private OpenCvSharp.Mat[] _burstFrames = [];

    internal void SetBurstPreview(int start, int count)
    {
        ClearBurstPreview();
        if (count is < 2 or > 32 || start < 0 || start > 32 - count) return;
        _burstStart = start;
        _burstFrames = Enumerable.Range(start, count).Select(_vm.Images.Get).ToArray();
    }

    private void ClearBurstPreview()
    {
        _burstFrames = [];
        BurstNavigation.Visibility = Visibility.Collapsed;
    }

    private bool CurrentBurst()
    {
        if (_burstFrames.Length < 2 || _vm.IsRunning ||
            _vm.SelectedOperation is not { Driver: "ES Device Acquire", State: OpState.Ok }) return false;
        for (int i = 0; i < _burstFrames.Length; i++)
            if (_burstFrames[i] is not { IsDisposed: false } frame ||
                !ReferenceEquals(frame, _vm.Images.Get(_burstStart + i))) return false;
        return true;
    }

    private void UpdateBurstPreview(int slot)
    {
        if (!CurrentBurst()) { ClearBurstPreview(); return; }
        int position = slot - _burstStart;
        bool visible = position >= 0 && position < _burstFrames.Length && _previewIsCloud != true;
        BurstNavigation.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;
        FramePosition.Content = $"第 {position + 1} / {_burstFrames.Length} 张";
        BurstSlot.Text = $"IM{slot}";
        PreviousFrame.IsEnabled = position > 0;
        NextFrame.IsEnabled = position < _burstFrames.Length - 1;
    }

    private void ShowBurstFrame(int index)
    {
        if (!CurrentBurst()) { ClearBurstPreview(); return; }
        if (index < _burstStart || index >= _burstStart + _burstFrames.Length) return;
        CancelRoiEditing();
        _previewIndex = index;
        _previewIsCloud = false;
        RefreshPreview();
    }

    private void OnStepFrame(object sender, RoutedEventArgs e) =>
        ShowBurstFrame(PreviewIndex() + (sender == PreviousFrame ? -1 : 1));

    private void OnChooseFrame(object sender, RoutedEventArgs e)
    {
        if (!CurrentBurst()) { ClearBurstPreview(); return; }
        var menu = new ContextMenu();
        for (int i = 0; i < _burstFrames.Length; i++)
        {
            int slot = _burstStart + i;
            var choice = new MenuItem { Header = $"第 {i + 1} 张   IM{slot}", IsChecked = PreviewIndex() == slot };
            choice.Click += (_, _) => ShowBurstFrame(slot);
            menu.Items.Add(choice);
        }
        OpenMenu(menu, sender);
    }

    private void OnPreviewMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var automatic = new MenuItem { Header = "当前工具图像", IsCheckable = true, IsChecked = !_previewIndex.HasValue };
        automatic.Click += (_, _) => { CancelRoiEditing(); _previewIndex = null; _previewIsCloud = null; _previewEditedInput = false; RefreshPreview(); };
        menu.Items.Add(automatic);
        if (_vm.SelectedPreviewInput().Image is { IsDisposed: false })
        {
            var bound = new MenuItem { Header = "上游输入图像", IsCheckable = true, IsChecked = _previewIndex == -1 };
            bound.Click += (_, _) => { CancelRoiEditing(); _previewIndex = -1; _previewIsCloud = false; RefreshPreview(); };
            menu.Items.Add(bound);
        }
        foreach (var item in _vm.Images.All.OrderBy(p => p.Key))
        {
            if (item.Value == null || item.Value.IsDisposed || item.Value.Empty()) continue;
            var index = item.Key;
            var choice = new MenuItem { Header = $"{ImageWorkspace.PaneTitle(_vm.SelectedProgram?.LayoutOwner, index)}  图像  {item.Value.Width} × {item.Value.Height}", IsCheckable = true, IsChecked = _previewIndex == index && _previewIsCloud == false };
            choice.Click += (_, _) => { CancelRoiEditing(); _previewIndex = index; _previewIsCloud = false; RefreshPreview(); };
            menu.Items.Add(choice);
        }
        foreach (var item in _vm.Clouds.All.OrderBy(p => p.Key))
        {
            if (item.Value == null || item.Value.Count == 0) continue;
            var index = item.Key;
            var choice = new MenuItem { Header = $"{ImageWorkspace.PaneTitle(_vm.SelectedProgram?.LayoutOwner, index)}  点云  {item.Value.Count:N0} 点", IsCheckable = true, IsChecked = _previewIndex == index && _previewIsCloud == true };
            choice.Click += (_, _) => { CancelRoiEditing(); _previewIndex = index; _previewIsCloud = true; RefreshPreview(); };
            menu.Items.Add(choice);
        }
        OpenMenu(menu, sender);
    }

    private void OnDisplayMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var overlays = new MenuItem { Header = "显示结果标注", IsCheckable = true, IsChecked = _showOverlays };
        overlays.Click += (_, _) => { _showOverlays = overlays.IsChecked; RefreshPreview(); };
        menu.Items.Add(overlays);
        var fit = new MenuItem { Header = "适应窗口" };
        fit.Click += OnFit;
        menu.Items.Add(fit);
        var save = new MenuItem { Header = Preview.HasCloud ? "保存点云数据…" : "保存预览图像", IsEnabled = Preview.HasImage || Preview.HasCloud };
        save.Click += OnSavePreview;
        menu.Items.Add(save);
        if (Preview.HasCloud)
        {
            var screenshot = new MenuItem { Header = "保存视图截图…" };
            screenshot.Click += (_, _) => SavePreview(false);
            menu.Items.Add(screenshot);
        }
        OpenMenu(menu, sender);
    }

    private static void OpenMenu(ContextMenu menu, object sender)
    {
        menu.PlacementTarget = sender as UIElement;
        menu.IsOpen = true;
    }

    private void OnSavePreview(object sender, RoutedEventArgs e)
        => SavePreview(Preview.HasCloud);

    private void SavePreview(bool raw)
    {
        if (!Preview.HasImage && !Preview.HasCloud)
        {
            TestStatus.Text = "当前无图像";
            return;
        }
        var dialog = Preview.CreateSaveDialog(raw, "preview");
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            if (raw) Preview.SaveRaw(dialog.FileName);
            else Preview.SavePng(dialog.FileName);
            TestStatus.Text = Preview.HasCloud && raw ? "点云已保存" : "图像已保存";
        }
        catch (Exception ex) { TestStatus.Text = "保存失败"; TestStatus.ToolTip = ex.Message; }
    }

    public void OpenParameterBinding(ParameterNode node)
    {
        if (!_vm.CanEdit) return;
        ClearPairPreview();
        CreateParameterBindingDialog(node).ShowDialog();
    }

    private Window CreateParameterBindingDialog(ParameterNode node)
    {
        var choices = _vm.GetBindingChoices(node).ToArray();
        var dialog = new Window
        {
            Owner = this, Title = "参数绑定 · " + node.DisplayName, Width = 620, Height = 460,
            MinWidth = 420, MinHeight = 300, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)FindResource("Panel"), Foreground = (Brush)FindResource("Text"),
            FontFamily = FontFamily, FontSize = 13, ShowInTaskbar = false
        };
        var layout = new DockPanel { Margin = new Thickness(16) };
        dialog.Content = layout;
        var heading = new TextBlock { Text = node.DisplayName + "  ·  " + node.BindingLabel, Margin = new Thickness(0,0,0,12), TextWrapping = TextWrapping.Wrap };
        DockPanel.SetDock(heading, Dock.Top);
        layout.Children.Add(heading);
        var searchArea = new Grid { Margin = new Thickness(0,0,0,10) };
        var search = new TextBox { Style = (Style)FindResource("ToolTextBox"), ToolTip = "支持中文名称和原始字段名" };
        var hint = new TextBlock
        {
            Text = "搜索控件、中文字段名或英文原名", Foreground = (Brush)FindResource("TextDim"),
            Margin = new Thickness(11,0,8,0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };
        searchArea.Children.Add(search);
        searchArea.Children.Add(hint);
        DockPanel.SetDock(searchArea, Dock.Top);
        layout.Children.Add(searchArea);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,12,0,0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        var cancel = new Button { Content = "取消", Style = (Style)FindResource("ToolActionButton"), Margin = new Thickness(0,0,8,0), IsCancel = true };
        var accept = new Button { Content = "绑定", Style = (Style)FindResource("ToolActionButton"), IsDefault = true };
        footer.Children.Add(cancel);
        footer.Children.Add(accept);
        layout.Children.Add(footer);
        var list = new ListBox
        {
            Style = (Style)FindResource("ToolOutputList"), ItemsSource = choices,
            ItemTemplate = (DataTemplate)FindResource("OutputBindingChoice")
        };
        layout.Children.Add(list);
        var current = choices.FirstOrDefault(choice => choice.IsCurrent);
        if (current != null)
        {
            list.SelectedItem = current;
            list.Loaded += (_, _) => list.ScrollIntoView(current);
        }
        search.TextChanged += (_, _) =>
        {
            hint.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var text = search.Text.Trim();
            list.ItemsSource = text.Length == 0 ? choices : choices.Where(c =>
                c.Label.Contains(text, StringComparison.CurrentCultureIgnoreCase) ||
                c.MeasurementPreview?.Contains(text, StringComparison.CurrentCultureIgnoreCase) == true ||
                c.Variable?.Contains(text, StringComparison.OrdinalIgnoreCase) == true).ToArray();
        };
        accept.Click += (_, _) =>
        {
            if (list.SelectedItem is not ParameterBindingChoice choice) return;
            _vm.SetParameterBinding(node, choice);
            dialog.DialogResult = true;
        };
        list.MouseDoubleClick += (_, _) =>
        {
            if (list.SelectedItem is not ParameterBindingChoice choice) return;
            _vm.SetParameterBinding(node, choice);
            dialog.DialogResult = true;
        };
        return dialog;
    }
}


using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using static AiVisionStudio.Views.ImageWorkspace;

namespace AiVisionStudio.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private Point _toolDragStart;
    private Point _runDragStart;
    private Operation _runDragCandidate;
    private Operation _lastRunClick;
    private TimeSpan _lastCpuTime;
    private DateTime _lastCpuStamp = DateTime.Now;
    private DispatcherTimer _statusTimer;
    private DispatcherTimer _searchTimer;
    private LogWindow _logWindow;
    private GlobalVariablesWindow _globalsWindow;
    private RecipeManagerWindow _recipesWindow;
    private HmiWindow _hmiWindow;
    private HmiRuntimeBridge _hmiRuntime;
    private string _hmiProjectPath;
    private BindingBase _runSelectionBinding;
    private bool _resumeStudioDisplay;
    private bool _closeWhenStopped;
    private bool _closingNow, _closeQueued;
    private bool _startupCompleted;
    private bool _isClosed;
    /// <summary>
    /// 切换标记
    /// </summary>
    private bool _hiddenByHmi;

    public MainWindow()
    {
        InitializeComponent();
        WindowScreenBehavior.Attach(this);
        ResetWorkspaceSplits();
        ApplyPanelVisibility();
        SizeChanged += (_, _) => UpdateResponsiveLayout();
        DataContext = _vm;
        RefreshMenuSettings();
        _vm.ProjectFileReady += OnProjectFileReady;
        _vm.ConfirmCaptureResume = ConfirmCaptureResumeAsync;
        _vm.ConfirmInspectionFault = (message, token) => ConfirmCaptureResumeAsync(token, message);
#if false // EI400H 已停用
        _vm.ConfirmEi400 = board => Ei400Window.Confirm(this, board, board.Ei400.Sort ? "启动视觉分选" : "启动只读监视");
#endif
        _vm.NotifyInspectionOffline = ShowInspectionMessage;
        ImageSlotSelector.ItemsSource = Enumerable.Range(0, 32).Select(index => "IM" + index);
        ImageSlotSelector.SelectedIndex = 0;
        ImageWorkspace.ActionsRequested += ShowImageActions;
        ImageWorkspace.ViewSaveRequested += SaveView;
        RefreshImageViews();
        foreach (var tool in _vm.Tools) tool.IsExpanded = false;
        Closing += OnWindowClosing;
        Closed += (_, _) => { _isClosed = true; _statusTimer?.Stop(); _searchTimer?.Stop(); _logWindow?.Close(); _hmiWindow?.Close(); _hmiRuntime?.Dispose(); foreach (var view in ImageWorkspace.Viewers.Values) view.Clear(); _vm.Dispose(); };
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.IsRunning) or nameof(MainViewModel.IsCycling))
            {
                if (_resumeStudioDisplay) RestoreStudioDisplay();
                else if (_vm.CanEdit && StudioSettings.Current.FastMode) RefreshImageViews();
            }
            if (e.PropertyName is nameof(MainViewModel.IsRunning) or nameof(MainViewModel.IsCycling) or nameof(MainViewModel.IsConnectingDevices))
                QueueCloseAfterStop();
        };
        _vm.ImageChanged += (_, _) =>
        {
            if (_hmiWindow != null && _hmiProjectPath != null && _hmiProjectPath != _vm.ProjectPath)
            {
                _hmiWindow.Close();
                if (_hmiWindow != null)
                {
                    _hmiRuntime?.Disconnect("工程已切换：此 HMI 已断开运行数据，请保存布局后重新打开。");
                    _hmiProjectPath = null;
                    UpdateStudioPresentation();
                    return;
                }
                var hmiPath = HmiDocumentService.FindForProject(_vm.ProjectPath);
                if (hmiPath != null) OpenHmi(hmiPath);
            }
        };

        Loaded += async (_, _) =>
        {
            if (_startupCompleted) return;
            _startupCompleted = true;
            StartConnectionMonitor();
            _vm.RefreshSearch(SearchBox.Text);
            foreach (var t in _vm.Tools)
                t.IsExpanded = false;
            var args = Environment.GetCommandLineArgs();
            bool startupKnown = ReadStartupSetting();
            if (args.Length > 1 && File.Exists(args[1])) _vm.OpenProject(args[1]);
            else if (args.Length == 1 && RestoreLastProject.IsChecked)
                await RestoreSessionAsync();
            else if(args.Length==1 && startupKnown && !StartWithWindows.IsChecked)
            {
                var settings=StudioSettings.Current;
                if(settings.LoadProjectOnStartup)
                {
                    try
                    {
                        settings.Validate();_vm.OpenProject(settings.ProjectPath);
                        if(!string.IsNullOrWhiteSpace(settings.ProgramName))_vm.SelectedProgram=_vm.Programs.FirstOrDefault(p=>p.Name==settings.ProgramName)??throw new ArgumentException("默认程序不存在："+settings.ProgramName);
                        if(settings.OpenHmiOnStartup)OnShowHmi(this,null);
                        if(settings.RunOnStartup)
                        {
                            var initialProject=_vm.SelectedProgram?.Root;
                            await System.Threading.Tasks.Task.Delay(settings.StartupDelayMs);
                            if(!_isClosed&&!_closeWhenStopped&&_vm.CanEdit&&ReferenceEquals(initialProject,_vm.SelectedProgram?.Root))_ = _vm.RunContinuouslyAsync();
                        }
                    }
                    catch(Exception ex){_vm.Status="自动启动未完成："+ex.Message;}
                }
            }
            if (_isClosed || _closeWhenStopped) return;
            StartStatusTimer();
            if (args.Contains("--run"))
                await _vm.RunInteractiveAsync();
            if (_isClosed || _closeWhenStopped) return;
            if (args.Contains("--params"))
                OnShowParams(this, null);
            if (args.Contains("--log"))
                OnShowLog(this, null);
            if (args.Contains("--hmi"))
                OnShowHmi(this, null);
            if (args.Contains("--hmi-editor"))
                OnEditHmi(this, null);
            if (args.Contains("--recipes")) OnManageRecipes(this, null);
            if (args.Contains("--globals")) OnManageGlobals(this, null);
            if (args.Contains("--devices")) OnDevices(this, null);
            if (args.Contains("--weld-batch")) OnWeldBatch(this, null);
            if (args.Contains("--weld-folder")) OnWeldFolder(this, null);
        };

        _vm.ImageChanged += (_, e) =>
        {
            if (_vm.StudioRunDisplaySuspended || (e is InspectionIdleEventArgs && !_resumeStudioDisplay) ||
                (_resumeStudioDisplay && e is ImageUpdateEventArgs { IsIntermediate: true })) return;
            if (_resumeStudioDisplay && !(StudioSettings.Current.FastMode && (_vm.IsRunning || _vm.IsCycling)))
            {
                // FinishRun publishes a safe boundary even while IsRunning is still true.
                _resumeStudioDisplay = false;
                _vm.RefreshDeferredStudioRunPanels();
            }
            RefreshImageViews(e is ImageUpdateEventArgs update ? update.Slot : null);
        };
        _vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.SelectedProgram))
            {
                SelectProgramInTree();
                if (!_vm.StudioRunDisplaySuspended) SetWorkspaceLayout();
            }
            if (args.PropertyName is nameof(MainViewModel.SelectedProgram) or nameof(MainViewModel.PageResults))
                RefreshViewportResults();
        };
    }

    // A new scan can replace one image slot before the other has finished fitting.
    // Update the light-weight readout independently of the point-cloud rendering.
    private void RefreshViewportResults()
    {
        if (_vm.StudioRunDisplaySuspended) return;
        var slot = _vm.SelectedProgram?.ResultViewIndex;
        var results = _vm.PageResults;
        var show = slot.HasValue && results.Any(field => field.Value != "—");
        foreach (var (index, viewer) in ImageWorkspace.Viewers)
            viewer.SetViewportResults(show && index == slot ? results : null);
    }

    private void SetWorkspaceLayout(bool force = false)
    {
        ImageWorkspace.SetContext(_vm.ProjectPath + "|" + _vm.SelectedProgram?.Name);
        var owner = _vm.SelectedProgram?.LayoutOwner;
        ImageWorkspace.SetLayout(Child(owner, "layout"), force,
            stackPairOnNarrow: Child(owner, "compactLayout")?.ToString() == "stackPair");
    }

    private void RefreshImageViews(int? updatedSlot = null)
    {
        if (_vm.StudioRunDisplaySuspended) return;
        if(StudioSettings.Current.FastMode&&(_vm.IsRunning||_vm.IsCycling))return;
        SetWorkspaceLayout();
        ImageWorkspace.EnsureImagePanes(_vm.Images.All.Where(pair => pair.Value != null && !pair.Value.Empty()).Select(pair => pair.Key)
            .Concat(_vm.Clouds.All.Where(pair => pair.Value?.Count > 0).Select(pair => pair.Key))
            .Concat(_vm.Profiles.Where(pair => pair.Value?.Count > 0).Select(pair => pair.Key)));
        RefreshViewportResults();
        foreach (var (index, viewer) in ImageWorkspace.Viewers)
        {
            // Other panes still contain the previous complete frame. Recopying them at
            // every loader boundary wastes large images/clouds and can expose mixed results.
            if (updatedSlot.HasValue && updatedSlot.Value != index) continue;
            var cloud = _vm.Clouds.Get(index);
            var image = _vm.Images.Get(index);
            if (_vm.Profiles.TryGetValue(index, out var profile)) viewer.ShowProfile(profile);
            else if (cloud != null)
            {
                var pane = FindPaneLayout(_vm.SelectedProgram?.LayoutOwner, index);
                viewer.ShowCloud(cloud, _vm.TextOverlays.Where(x => x.ViewIndex < 0 || x.ViewIndex == index),
                    _vm.BoxOverlays.Where(x => x.ViewIndex < 0 || x.ViewIndex == index),
                    PaneFrameSource(pane, _vm.Clouds));
            }
            else if (image != null) { viewer.ShowMat(image); viewer.OverlayText = index == 0 ? _vm.DrawText : ""; }
            else viewer.Clear();
            viewer.SetSourceLabel(_vm.GetImageSourceLabel(index));
            viewer.SetNativeOverlays(_vm.NativeOverlays.Where(x => x.ViewIndex < 0 || x.ViewIndex == index));
        }
    }

    // ---------------- 窗口按钮 ----------------
    private void OnManageGlobals(object sender, RoutedEventArgs e)
    { if (_globalsWindow != null) { _globalsWindow.Activate(); return; } _globalsWindow = new GlobalVariablesWindow(_vm) { Owner = this }; _globalsWindow.Closed += (_, _) => _globalsWindow = null; _globalsWindow.Show(); }
    private void OnManageRecipes(object sender, RoutedEventArgs e)
    { if (_recipesWindow != null) { _recipesWindow.Activate(); return; } _recipesWindow = new RecipeManagerWindow(_vm) { Owner = this }; _recipesWindow.Closed += (_, _) => _recipesWindow = null; _recipesWindow.Show(); }
    private async void OnCycleRun(object sender, RoutedEventArgs e) => await _vm.RunContinuouslyAsync();
    private Task<bool> ConfirmCaptureResumeAsync(CancellationToken token) => ConfirmCaptureResumeAsync(token, null);
    private async Task<bool> ConfirmCaptureResumeAsync(CancellationToken token, string alarm)
    {
        if (token.IsCancellationRequested || _closeWhenStopped || _isClosed) return false;
        var window = new Window
        {
            Owner = _hmiWindow?.HasVisibleRuntimeSurface == true ? _hmiWindow : this,
            Title = alarm == null ? "恢复连续运行" : "检测报警 · 等待人工确认", ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };
        window.SetResourceReference(BackgroundProperty, "Bg");
        window.SetResourceReference(ForegroundProperty, "Text");
        var content = new StackPanel { Margin = new Thickness(20) };
        if (alarm == null)
            content.Children.Add(new TextBlock { Text = "已收到触发信号。恢复并执行一次当前流程？" });
        else
        {
            var detail = new TextBlock { Text = alarm, TextWrapping = TextWrapping.Wrap, Width = 470, FontSize = 15 };
            detail.SetResourceReference(TextBlock.ForegroundProperty, "Warn");
            content.Children.Add(new ScrollViewer { Content = detail, MaxHeight = 200, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            content.Children.Add(new TextBlock
            {
                Text = "请排除故障、核对本件并让 PLC 触发信号保持为 0。确认后仍须读到 0 才会接收下一件，不补发本件。此操作不会停止 PLC 或机械运动。",
                TextWrapping = TextWrapping.Wrap, Width = 470, Margin = new Thickness(0, 14, 0, 0)
            });
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var cancel = new Button { Content = alarm == null ? "保持暂停" : "停止检测", Padding = new Thickness(10, 4, 10, 4) };
        var resume = new Button { Content = alarm == null ? "恢复运行" : _vm.IsCycling ? "确认并等待回零" : "确认报警",
            Padding = cancel.Padding, Margin = new Thickness(8, 0, 0, 0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(resume);
        content.Children.Add(buttons);
        window.Content = content;
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool accepted = false;
        cancel.Click += (_, _) => window.Close();
        resume.Click += (_, _) => { accepted = true; window.Close(); };
        window.Closed += (_, _) => closed.TrySetResult(accepted);
        using var registration = token.Register(() => Dispatcher.InvokeAsync(() =>
        {
            if (window.IsVisible) window.Close();
        }));
        window.Show();
        cancel.Focus();
        return await closed.Task;
    }
    private void OnShowHmi(object sender, RoutedEventArgs e)
    {
        if (_hmiWindow != null) { _hmiWindow.IsDesignMode = false; _hmiWindow.Activate(); return; }
        var path = HmiDocumentService.FindForProject(_vm.ProjectPath);
        if (path != null) OpenHmi(path);
        else OnOpenHmi(sender, e);
    }
    private void OnOpenHmi(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "ES-Vision HMI (*.aivh)|*.aivh", Title = "打开 HMI 文件" };
        if (!string.IsNullOrEmpty(_vm.ProjectPath)) dialog.InitialDirectory = Path.GetDirectoryName(Path.GetFullPath(_vm.ProjectPath));
        if (dialog.ShowDialog(this) == true) OpenHmi(dialog.FileName);
    }
    private void OnEditHmi(object sender, RoutedEventArgs e)
    {
        if (_hmiWindow == null)
        {
            var path = HmiDocumentService.FindForProject(_vm.ProjectPath);
            if (path != null) OpenHmi(path); else { OnNewHmi(sender, e); return; }
        }
        if (_hmiWindow != null) { _hmiWindow.IsDesignMode = true; _hmiWindow.Activate(); }
    }
    private void OnNewHmi(object sender, RoutedEventArgs e)
    {
        try { OpenHmi("", HmiDocumentService.Create()); if (_hmiWindow != null) _hmiWindow.IsDesignMode = true; }
        catch (Exception ex) { _vm.Status = "HMI 创建失败：" + ex.Message; }
    }
    private void OpenHmi(string path, AiVisionStudio.Models.HmiDocument document = null)
    {
        HmiRuntimeBridge runtime = null;
        HmiWindow window = null;
        try
        {
            document ??= HmiDocumentService.Load(path);
            _hmiWindow?.Close();
            if (_hmiWindow != null) return; // The editor can cancel closing when it has unsaved changes.
            runtime = new HmiRuntimeBridge(_vm, captureOnCreate: false);
            runtime.OperatorEditorRequested += OpenHmiOperator;
            window = new HmiWindow(runtime, document) { Owner = this, SuggestedSavePath = string.IsNullOrEmpty(_vm.ProjectPath) ? null : Path.ChangeExtension(_vm.ProjectPath, ".aivh") };
            _hmiRuntime = runtime;
            _hmiProjectPath = _vm.ProjectPath;
            _hmiWindow = window;
            window.RuntimeSurfaceVisibilityChanged += OnHmiSurfaceVisibilityChanged;
            window.Editor.FileOpenedOrSaved += RememberHmi;
            window.Closed += (_, _) =>
            {
                window.RuntimeSurfaceVisibilityChanged -= OnHmiSurfaceVisibilityChanged;
                window.Editor.FileOpenedOrSaved -= RememberHmi;
                runtime.Dispose();
                if (ReferenceEquals(_hmiWindow, window))
                {
                    _hmiWindow = null;
                    _hmiRuntime = null;
                    UpdateStudioPresentation();
                }
            };
            window.Show();
            _vm.Status = "已连接 HMI：" + Path.GetFileName(path);
            RememberHmi();
        }
        catch (Exception ex)
        {
            runtime?.Dispose();
            if (ReferenceEquals(_hmiWindow, window)) { _hmiWindow = null; _hmiRuntime = null; }
            window?.Close();
            UpdateStudioPresentation();
            _vm.Status = "HMI 打开失败：" + ex.Message;
        }
    }

    private void OnHmiSurfaceVisibilityChanged(object sender, EventArgs e)
    {
        if (ReferenceEquals(sender, _hmiWindow)) UpdateStudioPresentation();
    }

   /// <summary>
   /// Hmi切换
   /// </summary>
    private void UpdateStudioPresentation()
    {
        if (_isClosed) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(SyncMainWindowForHmi));

        bool suspend = _hmiWindow?.HasVisibleRuntimeSurface == true && _hmiProjectPath == _vm.ProjectPath;
        if (_vm.StudioRunDisplaySuspended == suspend) return;
        _vm.StudioRunDisplaySuspended = suspend;
        if (suspend)
        {
            _resumeStudioDisplay = false;
            _statusTimer?.Stop();
            _runSelectionBinding = BindingOperations.GetBindingBase(RunList, Selector.SelectedItemProperty);
            BindingOperations.ClearBinding(RunList, Selector.SelectedItemProperty);
            RunList.DataContext = null;
            RunDisplayPauseNotice.Visibility = Visibility.Visible;
            return;
        }
        RunDisplayPauseNotice.Visibility = Visibility.Collapsed;
        RunList.ClearValue(DataContextProperty);
        if (_runSelectionBinding != null) RunList.SetBinding(Selector.SelectedItemProperty, _runSelectionBinding);
        _runSelectionBinding = null;
        _statusTimer?.Start();
        _resumeStudioDisplay = true;
        // Switching projects can close one HMI and immediately show another. Coalesce this transition,
        // and never enumerate a live image/point-cloud pool while a worker is writing the next frame.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RestoreStudioDisplay));
    }
    /// <summary>
    /// 切换方法
    /// </summary>
    private void SyncMainWindowForHmi()
    {
        if (_isClosed) return;

        if (_hmiWindow is { IsDesignMode: false, HasVisibleRuntimeSurface: true })
        {
            if (IsVisible)
            {
                _hiddenByHmi = true;
                Hide();
            }
            return;
        }

        // HMI 关闭或切回设计时恢复主窗口。仅最小化 HMI 时继续保持隐藏。
        if (_hiddenByHmi && (_hmiWindow == null || _hmiWindow.IsDesignMode))
        {
            _hiddenByHmi = false;
            Show();

            if (_hmiWindow == null) Activate();
            else _hmiWindow.Activate();
        }
    }

    private void RestoreStudioDisplay()
    {
        if (!_resumeStudioDisplay || _isClosed || _vm.StudioRunDisplaySuspended || _vm.IsRunning ||
            (StudioSettings.Current.FastMode && _vm.IsCycling)) return;
        _resumeStudioDisplay = false;
        _vm.RefreshDeferredStudioRunPanels();
        RefreshImageViews();
    }
    private void OpenHmiOperator(AiVisionStudio.Models.HmiElement element)
    {
        if (!_vm.CanEdit || !_vm.ApplyParameters()) return;
        var program = _vm.Programs.First(p => p.Name == element.GetString("option.bindPrograms"));
        var operation = program.Operations.First(op => op.Uuid == element.GetString("option.bindOperatorUUID"));
        var previousProgram = _vm.SelectedProgram; var previousOperation = _vm.SelectedOperation;
        try
        {
            _vm.SelectedProgram = program; _vm.SelectedOperation = operation;
            ShowParameterEditor((Window)_hmiWindow ?? this);
        }
        finally { if (_vm.CanEdit) { _vm.SelectedProgram = previousProgram; _vm.SelectedOperation = previousOperation; } }
    }
    private void OnTitleBarDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { ToggleMaximize(); return; }
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize()
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnNewClick(object sender, RoutedEventArgs e)
    {
        if (ConfirmPendingChanges()) _vm.NewProject();
    }

    private void OnOpenClick(object sender, RoutedEventArgs e)
    {
        if (ConfirmPendingChanges()) _vm.OpenCommand.Execute(null);
    }

    private void OnRecentProjectClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: string path } && ConfirmPendingChanges())
        {
            try { _vm.OpenRecentCommand.Execute(path); }
            catch (Exception ex) { _vm.Status = "打开失败：" + ex.Message; }
        }
        e.Handled = true;
    }

    private bool ConfirmPendingChanges()
    {
        if (!_vm.CanEdit) { _vm.Status = "请先停止运行，再切换工程"; return false; }
        if (_globalsWindow != null) { _globalsWindow.Close(); if (_globalsWindow != null) return false; }
        if (_recipesWindow != null) { _recipesWindow.Close(); if (_recipesWindow != null) return false; }
        var validHmiInput = _hmiWindow?.Inspector?.CommitPendingEdits() != false;
        if (_hmiWindow != null && (!validHmiInput || _hmiWindow.Editor.IsDirty))
        {
            _hmiWindow.Close();
            if (_hmiWindow != null) return false;
        }
        if (!_vm.IsDirty) return true;
        var result = MessageBox.Show(this, $"工程“{_vm.ProjectName}”有未保存的修改，是否保存？",
            "保存工程", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return result == MessageBoxResult.No || result == MessageBoxResult.Yes && _vm.TrySave();
    }

#if STUDIO_OFFLINE_LICENSE
    internal void StopForExpiration()
    {
        if (_vm.StopCommand.CanExecute(null)) _vm.StopCommand.Execute(null);
    }
#endif

    private bool ReadyToCloseAfterStop => _closeWhenStopped && !_closingNow && !_isClosed && _vm.CanEdit;

    private void QueueCloseAfterStop()
    {
        if (_closeQueued || !ReadyToCloseAfterStop) return;
        _closeQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _closeQueued = false;
            // 保存确认会嵌套处理消息。手动关闭或取消后，旧请求不能再调用 Close。
            if (ReadyToCloseAfterStop) Close();
        }));
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _closingNow = true;
        try { base.OnClosing(e); }
        finally
        {
            _closingNow = false;
            // 停止也可能在 Closing 事件内完成。等退出本次关闭后再继续。
            if (e.Cancel) QueueCloseAfterStop();
        }
    }

    private void OnWindowClosing(object sender, CancelEventArgs e)
    {
#if STUDIO_OFFLINE_LICENSE
        if (App.LicenseExpired) return;
#endif
        if (!_vm.CanEdit)
        {
            e.Cancel = true;
            _closeWhenStopped = true;
            _vm.StopCommand.Execute(null);
            _vm.Status = "正在停止运行...";
            return;
        }
        _closeWhenStopped = false;
        e.Cancel = !ConfirmPendingChanges();
        if (!e.Cancel && _hmiWindow != null) { _hmiWindow.Close(); e.Cancel = _hmiWindow != null; }
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
#if false // EI400H 已停用
        if (ReplayHost.Content != null)
        {
            if (e.Key == Key.Escape) { _vm.StopCommand.Execute(null); e.Handled = true; }
            return;
        }
#endif
        var control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var editingText = Keyboard.FocusedElement is TextBox;
        if(control&&e.Key==Key.F1&&_vm.RunCommand.CanExecute(null))_vm.RunCommand.Execute(null);
        else if(control&&e.Key==Key.F2&&_vm.StepCommand.CanExecute(null))_vm.StepCommand.Execute(null);
        else if(control&&e.Key==Key.F3)OnCycleRun(this,e);
        else if(control&&e.Key==Key.F4)OnPause(this,e);
        else if(control&&e.Key==Key.F6)OnClearResults(this,e);
        else if(control&&e.Key==Key.F7)OnManageGlobals(this,e);
        else if(control&&e.Key==Key.F8)OnDevices(this,e);
        else if(control&&e.Key==Key.F9)OnManageRecipes(this,e);
        else if(!control&&e.Key==Key.F1)OnManual(this,e);
        else if (control && e.Key == Key.N && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) OnNewProgram(this,e);
        else if (control && e.Key == Key.N) OnNewClick(this, e);
        else if (control && e.Key == Key.O) OnOpenClick(this, e);
        else if (control && e.Key == Key.S && _vm.CanEdit) _vm.TrySave(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        else if (!editingText && control && e.Key == Key.Z && _vm.UndoCommand.CanExecute(null)) _vm.UndoCommand.Execute(null);
        else if (!editingText && control && e.Key == Key.Y && _vm.RedoCommand.CanExecute(null)) _vm.RedoCommand.Execute(null);
        else if (!editingText && control && e.Key == Key.D) OnCtxDuplicate(this, e);
        else if (!editingText && e.Key == Key.Delete) OnCtxDelete(this, e);
        else if (e.Key == Key.F5 && _vm.RunCommand.CanExecute(null)) _vm.RunCommand.Execute(null);
        else if (e.Key == Key.F8) OnShowHmi(this, e);
        else if (e.Key == Key.F10 && _vm.StepCommand.CanExecute(null)) _vm.StepCommand.Execute(null);
        else return;
        e.Handled = true;
    }

    // ---------------- 工具树 ----------------
    /// <summary>
    /// 工具树节点加载后，按实际 TreeViewItem 祖先数量调整字体。
    /// 在 Loaded 中计算，可以避免绑定转换器在模板构建时读取到未完整生成的层级。
    /// 搜索、展开、折叠以及虚拟化重新创建节点时均会自动执行。
    /// </summary>
    private void OnToolNodeTextLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBlock textBlock)
            return;

        int level = 0;
        bool belongsToToolTree = false;
        DependencyObject current = textBlock;

        while (current != null)
        {
            if (current is TreeViewItem)
                level++;

            if (ReferenceEquals(current, ToolTree))
            {
                belongsToToolTree = true;
                break;
            }

            // WPF 模板已加载，此时可以可靠地获取 TreeViewItem 的视觉祖先。
            // 保留逻辑树回退，兼容自定义的 ControlTemplate。
            DependencyObject parent = current is Visual
                ? VisualTreeHelper.GetParent(current)
                : null;
            current = parent ?? LogicalTreeHelper.GetParent(current);
        }

        if (!belongsToToolTree || level == 0)
            return;

        textBlock.FontSize = level switch
        {
            1 => 18d,             // 一级：主目录
            2 => 15d,             // 二级：子目录
            _ => 13d              // 三级及更深：算法
        };

        textBlock.FontWeight = level switch
        {
            1 => FontWeights.SemiBold,
            2 => FontWeights.Medium,
            _ => FontWeights.Normal
        };
    }

    private void OnToolDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!_vm.CanEdit) return;
        _vm.AddTool(ToolTree.SelectedItem as ToolNode);
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_vm == null || SearchBox == null || _isClosed) return;
        if (_searchTimer == null)
        {
            _searchTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
            _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); if (!_isClosed) _vm.RefreshSearch(SearchBox.Text); };
        }
        _searchTimer.Stop(); _searchTimer.Start();
    }

    private void OnToolPreviewMouseDown(object sender, MouseButtonEventArgs e)
        => _toolDragStart = e.GetPosition(null);

    private void OnToolMouseMove(object sender, MouseEventArgs e)
    {
        if (!_vm.CanEdit) return;
        if (e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(null);
        if (Math.Abs(p.X - _toolDragStart.X) < 4 && Math.Abs(p.Y - _toolDragStart.Y) < 4) return;
        if (ToolTree.SelectedItem is ToolNode { IsLeaf: true } node)
            DragDrop.DoDragDrop(ToolTree, new DataObject("AivTool", node), DragDropEffects.Copy);
    }

    // ---------------- 运行列表 ----------------
    private static DependencyObject GestureParent(DependencyObject element)
        => element is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(element)
            : element is ContentElement content ? ContentOperations.GetParent(content) ?? (content as FrameworkContentElement)?.Parent
            : LogicalTreeHelper.GetParent(element);

    private static bool ExceedsDragThreshold(Point start, Point current)
        => Math.Abs(current.X - start.X) >= SystemParameters.MinimumHorizontalDragDistance
            || Math.Abs(current.Y - start.Y) >= SystemParameters.MinimumVerticalDragDistance;

    private ListBoxItem RunGestureItem(DependencyObject source)
    {
        for (var element = source; element != null && element != RunList; element = GestureParent(element))
        {
            if (element is ButtonBase or Expander or ScrollBar or Thumb) return null;
            if (element is ListBoxItem item)
                return ItemsControl.ItemsControlFromItemContainer(item) == RunList ? item : null;
        }
        return null;
    }

    private void OnRunPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        var item = RunGestureItem(e.OriginalSource as DependencyObject);
        var operation = item?.Content as Operation;
        _runDragCandidate = null;
        if (e.ClickCount == 1)
        {
            _lastRunClick = operation;
            if (operation != null && _vm.CanEdit)
            {
                _runDragCandidate = operation;
                _runDragStart = e.GetPosition(RunList);
            }
            return; // Let ListBox do its normal single-click selection.
        }
        bool open = e.ClickCount == 2 && operation != null && operation == _lastRunClick;
        _lastRunClick = null;
        if (!open) return;
        item.IsSelected = true;
        ShowOperationOutputs(operation);
        e.Handled = true;
        OnShowParams(sender, e);
    }

    private void OnRunPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        _runDragCandidate = null;
        // 拖动、行内按钮和执行指针跳转不改变查看对象。重复点击同一行也能从全局变量切回。
        if (e.ChangedButton == MouseButton.Left && _lastRunClick is { } op &&
            (e.OriginalSource == RunList || RunGestureItem(e.OriginalSource as DependencyObject)?.Content == op))
            ShowOperationOutputs(op);
    }

    private void ShowOperationOutputs(Operation op)
    {
        if (_vm.PinOperationOutputs(op) && OutputsTab.IsChecked == true) ScrollVariablesToTop();
        OutputsTab.IsChecked = true;
    }

    private void OnRunMouseLeave(object sender, MouseEventArgs e)
    {
        _runDragCandidate = null;
        _lastRunClick = null;
    }

    private void OnRunMouseMove(object sender, MouseEventArgs e)
    {
        if (!_vm.CanEdit || e.LeftButton != MouseButtonState.Pressed)
        {
            _runDragCandidate = null;
            return;
        }
        var op = _runDragCandidate;
        if (op == null || !ExceedsDragThreshold(_runDragStart, e.GetPosition(RunList))) return;
        _runDragCandidate = null;
        _lastRunClick = null;
        if (_vm.Operations.Contains(op))
            DragDrop.DoDragDrop(RunList, new DataObject("AivOp", op), DragDropEffects.Move);
    }

    private void OnRunDragOver(object sender, DragEventArgs e)
    {
        e.Effects = !_vm.CanEdit ? DragDropEffects.None
            : e.Data.GetDataPresent("AivTool") ? DragDropEffects.Copy
            : e.Data.GetDataPresent("AivOp") ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnRunDrop(object sender, DragEventArgs e)
    {
        if (!_vm.CanEdit) return;
        var idx = RunDropTarget(e.GetPosition(RunList));
        if (e.Data.GetData("AivTool") is ToolNode node)
        {
            _vm.InsertTool(node, idx);
            e.Handled = true;
        }
        else if (e.Data.GetData("AivOp") is Operation op)
        {
            _vm.MoveOperation(op, idx);
            e.Handled = true;
        }
    }

    private int RunDropTarget(Point pt)
    {
        for (int i = 0; i < RunList.Items.Count; i++)
        {
            if (RunList.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem { IsVisible: true } item)
            {
                var b = item.TransformToAncestor(RunList).TransformBounds(new Rect(item.RenderSize));
                var row = (Operation)item.Content;
                if (pt.Y < b.Top) return i;
                if (pt.Y >= b.Bottom) continue;
                if (pt.Y < b.Top + b.Height / 2) return i;
                return row.Folded && row.IsBlockStart ? row.BlockEnd + 1 : i + 1;
            }
        }
        return RunList.Items.Count;
    }

    private void OnRunPreviewMouseRightDown(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(RunList, (DependencyObject)e.OriginalSource) is ListBoxItem item)
            item.IsSelected = true;
    }

    // ---------------- 右键菜单 ----------------
    private void OnFoldBlock(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Operation op }) _vm.ToggleBlock(op);
        e.Handled = true;
    }

    private void OnInsertEnd(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string driver, Header: string label })
            _vm.InsertTool(new ToolNode { Label = driver, Cn = label }, _vm.SelectedOperation?.Index + 1 ?? _vm.Operations.Count);
    }
    private void OnCtxDelete(object sender, RoutedEventArgs e)
    {
        if (!_vm.CanEdit || RunList.SelectedItem is not Operation op) return;
        if (_vm.BlockForDeletion(op) == null) _vm.RemoveOperation(op);
        else
        {
            RunList.ContextMenu.PlacementTarget = RunList.ItemContainerGenerator.ContainerFromItem(op) as UIElement ?? RunList;
            RunList.ContextMenu.IsOpen = true;
        }
    }

    private void OnRunMenuOpened(object sender, RoutedEventArgs e)
    {
        var start = _vm.BlockForDeletion(RunList.SelectedItem as Operation);
        foreach (var menu in RunList.ContextMenu.Items.OfType<MenuItem>())
        {
            if (menu.Tag is not ("single" or "unwrap" or "whole")) continue;
            bool visible = Equals(menu.Tag, "single") == (start == null);
            menu.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (Equals(menu.Tag, "whole") && start != null)
                menu.Header = $"删除整块（共 {start.BlockEnd - start.Index + 1} 个节点）";
        }
    }

    private void OnDeleteBlock(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menu && _vm.BlockForDeletion(RunList.SelectedItem as Operation) is { } start)
            _vm.RemoveOperation(start, Equals(menu.Tag, "whole"));
    }

    private void OnCtxDuplicate(object sender, RoutedEventArgs e)
    {
        if (_vm.CanEdit) _vm.DuplicateOperation(RunList.SelectedItem as Operation);
    }

    private void OnCtxToggleEnabled(object sender, RoutedEventArgs e)
    {
        if (_vm.CanEdit) _vm.ToggleEnabled(RunList.SelectedItem as Operation);
    }

    private void OnCtxToggleBreakpoint(object sender, RoutedEventArgs e)
    {
        if (_vm.CanEdit) _vm.ToggleBreakpoint(RunList.SelectedItem as Operation);
    }

    // ---------------- 图像显示 ----------------
    private void OnRunSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RunList.SelectedItem is Operation op)
        {
            RunList.ScrollIntoView(op);
            ShowImageFor(op);
        }
    }

    private void ShowImageFor(Operation op)
    {
        var file = GetParam(op, "File");
        if (string.IsNullOrWhiteSpace(file) || file == "\"\"") return;
        var extension = Path.GetExtension(file).ToLowerInvariant();
        if (extension is not (".bmp" or ".png" or ".jpg" or ".jpeg" or ".tif" or ".tiff" or ".gif")) return;
        var full = file;
        if (!Path.IsPathRooted(full))
        {
            var dir = string.IsNullOrEmpty(_vm.ProjectPath) ? null : Path.GetDirectoryName(_vm.ProjectPath);
            if (dir == null) return;
            full = Path.GetFullPath(Path.Combine(dir, full));
        }
        var outputSlot = int.TryParse(GetParam(op, "IM Out"), out var slot) ? slot : 0;
        if (!File.Exists(full)) _vm.Status = "图像不存在：" + full;
        else if (ImageWorkspace.Viewers.TryGetValue(outputSlot, out var viewer)) viewer.Load(full);
    }

    private static string GetParam(Operation op, string key)
    {
        if (op?.ParametersRaw is not YamlDotNet.RepresentationModel.YamlMappingNode root) return null;
        var value = Child(root, "value") as YamlDotNet.RepresentationModel.YamlMappingNode;
        var node = Child(value, key) as YamlDotNet.RepresentationModel.YamlScalarNode;
        return node?.Value;
    }

    private static YamlDotNet.RepresentationModel.YamlNode Child(
        YamlDotNet.RepresentationModel.YamlMappingNode node, string key)
    {
        if (node == null) return null;
        foreach (var kv in node.Children)
            if (kv.Key.ToString() == key) return kv.Value;
        return null;
    }

    private void OnFitAll(object sender, RoutedEventArgs e) => ImageWorkspace.FitAll();

    private void SaveView(ImageView viewer, bool raw)
    {
        if (!viewer.HasImage && !viewer.HasCloud && !viewer.HasProfile) { _vm.Status = "当前视图没有可保存的图像"; return; }
        var dialog = viewer.CreateSaveDialog(raw, $"IM{viewer.ViewIndex}");
        if (dialog.ShowDialog(this) != true) return;
        try { if (raw) viewer.SaveRaw(dialog.FileName); else viewer.SaveScreenshot(dialog.FileName); _vm.Status = "已保存：" + dialog.FileName; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _vm.Status = "保存失败：" + ex.Message;
            MessageBox.Show(this, _vm.Status, "保存数据", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ShowImageActions(ImageView viewer, FrameworkElement button)
    {
        var menu = new ContextMenu { PlacementTarget = button };
        var fit = new MenuItem { Header = "适应窗口" };
        fit.Click += (_, _) => viewer.FitView();
        var save = new MenuItem { Header = viewer.HasCloud ? "保存点云数据..." : "保存图片...", IsEnabled = viewer.HasImage || viewer.HasCloud };
        save.Click += (_, _) => SaveView(viewer, viewer.HasCloud);
        var clear = new MenuItem { Header = "清空显示" };
        clear.Click += (_, _) => viewer.Clear();
        menu.Items.Add(fit); menu.Items.Add(save); menu.Items.Add(clear);
        if (viewer.HasCloud)
        {
            var screenshot = new MenuItem { Header = "保存视图截图..." };
            screenshot.Click += (_, _) => SaveView(viewer, false);
            menu.Items.Insert(2, screenshot);
        }
        var restore = new MenuItem { Header = "还原所有图像窗口" }; restore.Click += (_, _) => ImageWorkspace.RestorePanes(); menu.Items.Add(restore);
        menu.IsOpen = true;
    }

    // ---------------- 弹窗 ----------------
    private void OnShowParams(object sender, RoutedEventArgs e)
    {
        if (!_vm.CanEdit) { _vm.Status = "请先停止运行，再编辑参数"; return; }
        if (_vm.SelectedOperation == null) { _vm.Status = "请先选择一个算子"; return; }
        ShowParameterEditor(this);
    }

    private void OnShowRunHealth(object sender, RoutedEventArgs e) => RunHealthWindow.Open(this, _vm);
    private void OnShowLog(object sender, RoutedEventArgs e)
    {
        if (_logWindow != null) { _logWindow.Activate(); return; }
        _logWindow = new LogWindow(_vm) { Owner = this };
        _logWindow.Closed += (_, _) => _logWindow = null;
        _logWindow.Show();
    }

    // ---------------- 其它 ----------------
    private void OnProgramSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_vm.CanEdit && e.NewValue is ProgramModel p) _vm.SelectedProgram = p;
    }

    private void OnExitClick(object sender, RoutedEventArgs e) => Close();

    private void OnChineseLanguage(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item) item.IsChecked = true;
    }

    private void OnAboutClick(object sender, RoutedEventArgs e)
        => MessageBox.Show(this, "ES-Vision-Studio V1\n\nWPF 兼容复刻版本\n当前已实现的功能以界面和验证报告为准。",
            "关于", MessageBoxButton.OK, MessageBoxImage.Information);

    private void OnToggleProjectPanel(object sender, RoutedEventArgs e) => ApplyPanelVisibility();
    private void OnToggleToolPanel(object sender, RoutedEventArgs e) => ApplyPanelVisibility();
    private void OnToggleRunPanel(object sender, RoutedEventArgs e) => ApplyPanelVisibility();
    private void OnToggleVariablesPanel(object sender, RoutedEventArgs e) => ApplyPanelVisibility();
    private void OnHideProjectPanel(object sender, RoutedEventArgs e) { ProjectPanelMenu.IsChecked = false; ApplyPanelVisibility(); }
    private void OnHideToolPanel(object sender, RoutedEventArgs e) { ToolPanelMenu.IsChecked = false; ApplyPanelVisibility(); }
    private void OnHideRunPanel(object sender, RoutedEventArgs e) { RunPanelMenu.IsChecked = false; ApplyPanelVisibility(); }
    private void OnHideVariablesPanel(object sender, RoutedEventArgs e) { VariablesPanelMenu.IsChecked = false; ApplyPanelVisibility(); }

    // 隐藏时移出星号分配，避免不可见的列仍占用工作区。恢复时使用原权重。
    private readonly Dictionary<DefinitionBase, GridLength> _hiddenSplits = new();

    private void SetPanelVisible(DefinitionBase panel, bool visible)
    {
        var property = panel is RowDefinition ? RowDefinition.HeightProperty : ColumnDefinition.WidthProperty;
        if (!visible && _hiddenSplits.TryAdd(panel, (GridLength)panel.GetValue(property)))
            panel.SetValue(property, new GridLength(0));
        if (visible && _hiddenSplits.Remove(panel, out var length))
            panel.SetValue(property, length);
    }

    private void ApplyPanelVisibility()
    {
        var project = ProjectPanelMenu.IsChecked;
        var tools = ToolPanelMenu.IsChecked;
        var variables = VariablesPanelMenu.IsChecked;
        LeftPanels.Visibility = LeftSplitter.Visibility = project || tools ? Visibility.Visible : Visibility.Collapsed;
        ProjectPanel.Visibility = project ? Visibility.Visible : Visibility.Collapsed;
        ToolPanel.Visibility = tools ? Visibility.Visible : Visibility.Collapsed;
        ProjectSplitter.Visibility = project && tools ? Visibility.Visible : Visibility.Collapsed;
        RunPanel.Visibility = RunSplitter.Visibility = RunPanelMenu.IsChecked ? Visibility.Visible : Visibility.Collapsed;
        VariablesPanel.Visibility = VariablesSplitter.Visibility = variables ? Visibility.Visible : Visibility.Collapsed;

        SetPanelVisible(LeftColumn, project || tools);
        SetPanelVisible(RunColumn, RunPanelMenu.IsChecked);
        SetPanelVisible(ProjectRow, project);
        SetPanelVisible(ToolRow, tools);
        SetPanelVisible(VariablesRow, variables);
        ProjectRow.MinHeight = project ? 84 : 0;
        ToolRow.MinHeight = tools ? 140 : 0;
        VariablesRow.MinHeight = variables ? 122 : 0;
        UpdateResponsiveLayout();
    }

    private void OnResetLayout(object sender, RoutedEventArgs e)
    {
        ProjectPanelMenu.IsChecked = ToolPanelMenu.IsChecked = RunPanelMenu.IsChecked = VariablesPanelMenu.IsChecked = true;
        ResetWorkspaceSplits();
        ApplyPanelVisibility();
        SetWorkspaceLayout(force: true);
        RefreshImageViews();
        ImageWorkspace.FitAll();
        _vm.Status = "已恢复默认布局";
    }
    private void OnRestoreImagePanes(object sender, RoutedEventArgs e) => ImageWorkspace.RestorePanes();
    private void OnVariablesTabChecked(object sender, RoutedEventArgs e) => ScrollVariablesToTop();
    private void ScrollVariablesToTop()
    {
        // 仅切换步骤或页签时复位。同一步重新测试时保留当前阅读位置。
        if (VariablesTree?.Template?.FindName("_tv_scrollviewer_", VariablesTree) is ScrollViewer scroll)
            scroll.ScrollToTop();
    }
    private void OnVariableExpanded(object sender, RoutedEventArgs e)
    { if (e.OriginalSource is TreeViewItem { DataContext: VarRow row }) row.Expand(); }
    private void OnTileImages(object sender, RoutedEventArgs e) => ImageWorkspace.TilePanes();
    private void OnSwitchImagePane(object sender, RoutedEventArgs e)
    {
        if (ImageSlotSelector.SelectedIndex < 0) return;
        ShowImageLayer(ImageSlotSelector.SelectedIndex);
    }
    private void ShowImageLayer(int slot)
    {
        if (slot is < 0 or > 255) return;
        if (slot < ImageSlotSelector.Items.Count) ImageSlotSelector.SelectedIndex = slot;
        // 运行中只切换已有视图，由下一次完整帧发布来更新像素，避免与工作线程释放图像竞争。
        if (_vm.CanEdit) RefreshImageViews(slot);
        ImageWorkspace.FocusPane(slot);
    }
    private void OnShowLayers(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Operation op } button) return;
        var route = op.Layers;
        if (route.Second == null)
        {
            if ((route.Output ?? route.Input) is int slot && slot >= 0) ShowImageLayer(slot);
            else _vm.Status = "图层由参数绑定决定，请先执行该工具。";
            return;
        }
        var menu = new ContextMenu { PlacementTarget = button };
        foreach (var slot in new[] { route.Output, route.Second, route.Third }.OfType<int>().Where(i => i >= 0).Distinct())
        {
            var item = new MenuItem { Header = PaneTitle(_vm.SelectedProgram?.LayoutOwner, slot) };
            item.Click += (_, _) => ShowImageLayer(slot);
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.IsOpen = true;
        else _vm.Status = "图层由参数绑定决定，请先执行该工具。";
    }
    private void OnOpenImagePane(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = sender as FrameworkElement };
        for (var i = 0; i < ImageSlotSelector.Items.Count; i++)
        {
            var index = i; var item = new MenuItem { Header = "IM" + index };
            item.Click += (_, _) => { ImageWorkspace.OpenPane(index); RefreshImageViews(); }; menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    // ---------------- 状态栏 ----------------
    private void StartStatusTimer()
    {
        using var proc = System.Diagnostics.Process.GetCurrentProcess();
        _lastCpuTime = proc.TotalProcessorTime;
        _lastCpuStamp = DateTime.Now;

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _statusTimer.Tick += (_, _) =>
        {
            try
            {
                StorageAlert.Text = _vm.DeviceRuntime.RunHealth?.SpaceAlert ?? "";
                StorageAlert.Visibility = StorageAlert.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                var opt = _vm.DeviceRuntime.OptSummary();
                var queues = _vm.DeviceRuntime.GetQueueStatus();
#if false // EI400H 已停用
                var board = _vm.DeviceRuntime.Ei400Status;
                Ei400Text.Visibility = board == null ? Visibility.Collapsed : Visibility.Visible;
                if (board != null)
                {
                    Ei400Text.Text = board.Error != null ? "EI400H · 异常停止" : board.Sort
                        ? $"EI400H · {board.Phase}  OK {board.Good}  NG {board.Rejected}" : $"EI400H · {board.Phase}  来料 {board.Counts?.Found ?? 0}";
                    Ei400Text.ToolTip = board.Summary;
                    Ei400Text.SetResourceReference(TextBlock.ForegroundProperty, board.Error != null ? "Warn" : "Accent");
                }
#endif
                FrameQueueText.Visibility = queues.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                if (queues.Length > 0)
                {
                    var state = queues.Any(q => q.Error != null) ? "异常" : queues.All(q => q.Stopped) ? "已停止" :
                        queues.Any(q => q.Warning) ? "积压" : "运行中";
                    FrameQueueText.Text = $"图像队列{state} · {queues.Length} 台 · {queues.Sum(q => q.Depth)}/{queues.Sum(q => q.Capacity)} 张";
                    FrameQueueText.ToolTip = string.Join("\n\n", queues.Select(q => q.Description));
                    FrameQueueText.SetResourceReference(TextBlock.ForegroundProperty, state is "异常" or "积压" ? "Warn" : "TextDim");
                }
                OptStatusText.Text = opt.Summary;
                OptStatusText.Visibility = opt.Summary.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                OptStatusText.ToolTip = opt.Details;
                OptStatusText.SetResourceReference(TextBlock.ForegroundProperty,
                    opt.Summary.Contains("离线") || opt.Summary.Contains("失败") || opt.Summary.Contains("异常") ? "Warn" : "TextDim");
                using var p = System.Diagnostics.Process.GetCurrentProcess();
                var now = DateTime.Now;
                var cpuNow = p.TotalProcessorTime;
                var elapsed = (now - _lastCpuStamp).TotalMilliseconds;
                if (elapsed > 50)
                {
                    var used = (cpuNow - _lastCpuTime).TotalMilliseconds;
                    var pct = used / (elapsed * Environment.ProcessorCount) * 100;
                    _vm.CpuText = $"CPU:{Math.Clamp(pct, 0, 100):0.0}%";
                }
                _lastCpuTime = cpuNow;
                _lastCpuStamp = now;

                var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                if (GlobalMemoryStatusEx(ms))
                {
                    var total = ms.ullTotalPhys / 1073741824.0;
                    var avail = ms.ullAvailPhys / 1073741824.0;
                    _vm.MemText = $"系统内存:{total - avail:0.0}/{total:0.0} GB";
                }
            }
            catch { /* 忽略 */ }
        };
        if (!_vm.StudioRunDisplaySuspended) _statusTimer.Start();
    }

    [StructLayout(LayoutKind.Sequential)]
    private class MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);
}

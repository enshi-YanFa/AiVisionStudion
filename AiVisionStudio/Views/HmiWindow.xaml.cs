using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AiVisionStudio.Models;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

/// <summary>承载 HMI 运行与编辑视图，保留文档原有画布坐标并统一管理资源生命周期。</summary>
public sealed partial class HmiWindow : Window
{
    private readonly IHmiRuntimeContext _runtime;
    private readonly DispatcherTimer _timer;
    private readonly List<Window> _subwindows = [];
    private volatile bool _closed;
    [Flags] private enum RefreshKind { None = 0, State = 1, Timer = 2, Frame = 4 }
    private int _pendingRefresh;
    private volatile bool _hasVisibleRuntimeSurface;
    private HmiSnapshotSelection _snapshotSelection;
    public bool HasVisibleRuntimeSurface => _hasVisibleRuntimeSurface;
    public event EventHandler RuntimeSurfaceVisibilityChanged;
    private bool _locked;
    private bool _rebuildingSurface;
    public HmiDocument Document { get; }
    public string SuggestedSavePath { get; set; }
    public HmiSurface Surface { get; private set; }
    public bool IsDesignMode
    {
        get;
        set
        {
            if (field == value || (value && _locked)) return;
            if (!value && Inspector?.CommitPendingEdits() == false)
            {
                _editorRoot.DesignToggle.IsChecked = true;
                SetStatus("请先修正组件配置中的无效值。");
                return;
            }
            field = value;
            if (value) SyncSurfaceVisibility();
            else _snapshotSelection = HmiSnapshotSelection.FromDocument(Document);
            SwitchEditorMode();
            SyncSurfaceVisibility();
        }
    }
    public int CurrentPageIndex => Surface?.Page.Index ?? -1;
    public IReadOnlyList<string> RenderErrors => Surface?.Errors ?? (IReadOnlyList<string>)Array.Empty<string>();
    public HmiWindow(IHmiRuntimeContext runtime, HmiDocument document)
    {
        _runtime = runtime;
        Document = document ?? throw new ArgumentNullException(nameof(document));
        _snapshotSelection = HmiSnapshotSelection.FromDocument(Document);
        if (_runtime is HmiRuntimeBridge bridge) bridge.SetSnapshotPolicy(false, _snapshotSelection);
        Editor = new HmiEditorSession(Document);
        InitializeComponent();
        Title = "HMI · " + Path.GetFileNameWithoutExtension(document.SourcePath);
        InitializeEditor();
        if ((Document.MainPages.FirstOrDefault() ?? Document.Pages.FirstOrDefault()) is { } page)
            ShowPage(page);
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += OnRuntimeTick;
        if (_runtime != null) _runtime.Changed += RuntimeChanged;
        IsVisibleChanged += OnVisibilityChanged;
        StateChanged += OnWindowStateChanged;
    }

    /// <summary>先处理窗口级全屏快捷键，避免同一次 Esc 又触发画布的取消操作。</summary>
    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F11 && !(e.Key == Key.Escape && FullScreenWindows.TryGetValue(this, out _))) return;
        ToggleFullScreen(this);
        e.Handled = true;
    }

    /// <summary>窗口可见后刷新一次运行值，再启动低频状态刷新。</summary>
    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        SyncSurfaceVisibility();
        _timer.Start();
    }

    /// <summary>解除事件订阅、关闭子窗口并释放图像资源；排队回调由 _closed 拦截。</summary>
    private void OnWindowClosed(object sender, EventArgs e)
    {
        _closed = true;
        SyncSurfaceVisibility();
        _timer.Stop();
        _timer.Tick -= OnRuntimeTick;
        DetachEditorEvents();
        if (_runtime != null) _runtime.Changed -= RuntimeChanged;
        IsVisibleChanged -= OnVisibilityChanged;
        StateChanged -= OnWindowStateChanged;
        foreach (var window in _subwindows.ToArray()) window.Close();
        Surface?.Dispose();
    }

    /// <summary>定时器仅刷新现有组件，不重新加载文档。</summary>
    private void OnRuntimeTick(object sender, EventArgs e) => QueueRefresh(RefreshKind.Timer);

    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => SyncSurfaceVisibility();
    private void OnWindowStateChanged(object sender, EventArgs e) => SyncSurfaceVisibility();
    private static bool VisibleWindow(Window window) => window.IsVisible && window.WindowState != WindowState.Minimized;
    private void SyncSurfaceVisibility()
    {
        bool visible = !_closed && (VisibleWindow(this) && !IsDesignMode ||
            _subwindows.Any(window => VisibleWindow(window) && window.Content is Viewbox { Child: HmiSurface { IsDesignMode: false } }));
        if (_hasVisibleRuntimeSurface == visible) return;
        _hasVisibleRuntimeSurface = visible;
        if (_runtime is HmiRuntimeBridge bridge) bridge.SetSnapshotPolicy(visible, _snapshotSelection);
        RuntimeSurfaceVisibilityChanged?.Invoke(this, EventArgs.Empty);
        if (visible) QueueRefresh(RefreshKind.Frame);
    }

    /// <summary>运行时通过右键切换看板，按当前文档生成可选页面。</summary>
    private void OnRuntimeMenuOpened(object sender, RoutedEventArgs e)
    {
        _runtimePages.Items.Clear();
        foreach (var page in Document.MainPages)
        {
            var item = new MenuItem { Header = page.Title, IsChecked = page == Surface?.Page };
            item.Click += (_, _) => ShowPage(page);
            _runtimePages.Items.Add(item);
        }
        _runtimePages.Visibility = _runtimePages.Items.Count > 1 && !_locked ? Visibility.Visible : Visibility.Collapsed;
        _runtimeHealth.Visibility = !_locked && _runtime is HmiRuntimeBridge { MonitorSource: not null }
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnShowRunHealth(object sender, RoutedEventArgs e)
    {
        if (!_locked && _runtime is HmiRuntimeBridge { MonitorSource: { } vm }) RunHealthWindow.Open(this, vm);
    }

    /// <summary>主动刷新绑定数据和组件状态。</summary>
    private void OnRefreshRuntime(object sender, RoutedEventArgs e) => RefreshRuntime();

    /// <summary>切换当前宿主窗口的全屏状态。</summary>
    private void OnToggleFullScreen(object sender, RoutedEventArgs e) => ToggleFullScreen(this);

    /// <summary>恢复被 HMI 锁屏动作禁用的设计切换和画布交互。</summary>
    private void OnUnlock(object sender, RoutedEventArgs e) => Unlock();
    private void Unlock()
    {
        _locked = false;
        _runtimeUnlock.Visibility = Visibility.Collapsed;
        if (Surface != null) Surface.IsHitTestVisible = true;
        SetStatus("已解锁");
    }

    /// <summary>为文档动态菜单创建按钮；静态窗口布局定义在 XAML。</summary>
    internal static Button Button(string label, RoutedEventHandler click)
    {
        var button = new Button
        {
            Content = label,
            Margin = new Thickness(3),
            Padding = new Thickness(12, 5, 12, 5),
            Background = HmiVisuals.Brush("#3a3a40"),
            Foreground = Brushes.White,
            BorderBrush = HmiVisuals.Brush("#505058")
        };
        button.Click += click;
        return button;
    }

    /// <summary>运行数据通知可能来自后台线程，统一调度到 UI 线程刷新。</summary>
    private void RuntimeChanged(object sender, EventArgs args)
        => QueueRefresh(args is HmiStateChangedEventArgs ? RefreshKind.State : RefreshKind.Frame);

    private void QueueRefresh(RefreshKind kind)
    {
        if (_closed || !_hasVisibleRuntimeSurface || Interlocked.Or(ref _pendingRefresh, (int)kind) != 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            var pending = (RefreshKind)Interlocked.Exchange(ref _pendingRefresh, 0);
            if (!_closed && _hasVisibleRuntimeSurface) RefreshVisibleSurfaces(pending);
        }));
    }
    /// <summary>重建编辑会话当前选中的页面。</summary>
    private void Rebuild()
    {
        if (IsDesignMode && Editor.CurrentPage != null) ShowPage(Editor.CurrentPage);
    }
    /// <summary>取消未完成的指针编辑并释放旧画布，避免隐藏图像与事件留在内存中。</summary>
    public void ShowPage(HmiPage page)
    {
        if (_rebuildingSurface) return;
        _rebuildingSurface = true;
        try
        {
            if (Surface?.CancelPointerEdit() == true)
                page = Document.Pages.ElementAtOrDefault(page.Index) ?? Document.Pages.First();
            _viewbox.Child = null;
            DetachEditorSurface();
            Surface?.Dispose();
            Surface = new HmiSurface(Document, page, _runtime, IsDesignMode, HandleAction, SetStatus, IsDesignMode ? Editor : null);
            Surface.IsHitTestVisible = !_locked;
            if (IsDesignMode) AttachEditorSurface();
            else _viewbox.Child = Surface;
            RefreshStatusText();
        }
        finally
        {
            _rebuildingSurface = false;
        }
    }

    /// <summary>按普通看板索引导航，子窗口不参与此索引。</summary>
    public void NavigatePage(int regularIndex)
    {
        var page = Document.MainPages.ElementAtOrDefault(regularIndex);
        if (page == null)
        {
            SetStatus("看板不存在：" + regularIndex);
            return;
        }
        if (!IsDesignMode && page != Surface?.Page) ShowPage(page);
    }
    /// <summary>刷新已打开的主画布与子窗口，并保留最近的组件错误供定位。</summary>
    public void RefreshRuntime()
    {
        if (_closed) return;
        Surface?.Refresh();
        foreach (var window in _subwindows)
            if (window.Content is Viewbox { Child: HmiSurface surface }) surface.Refresh();
        RefreshStatusText();
    }
    private void RefreshVisibleSurfaces(RefreshKind kind)
    {
        void Update(HmiSurface surface)
        {
            if (surface == null || surface.IsDesignMode) return;
            if ((kind & RefreshKind.Frame) != 0) { surface.Refresh(); return; }
            if ((kind & RefreshKind.State) != 0) surface.RefreshStatus();
            if ((kind & RefreshKind.Timer) != 0)
            {
                if (_runtime is HmiRuntimeBridge) surface.RefreshTimer();
                else surface.Refresh(); // External contexts may deliver changes only through polling.
            }
        }
        if (VisibleWindow(this)) Update(Surface);
        foreach (var window in _subwindows)
            if (VisibleWindow(window) && window.Content is Viewbox { Child: HmiSurface sub }) Update(sub);
        RefreshStatusText();
    }
    private void RefreshStatusText()
    {
        _storageAlert.Text = (_runtime as HmiRuntimeBridge)?.MonitorSource?.DeviceRuntime.RunHealth?.SpaceAlert ?? "";
        _storageAlert.Visibility = _storageAlert.Text.Length == 0 || IsDesignMode ? Visibility.Collapsed : Visibility.Visible;
        if (Surface?.Errors.Count > 0) SetStatus(Surface.Errors[^1]);
        else _status.Text = IsDesignMode ? "设计模式 · Ctrl 多选 · 拖动/方向键移动 · Ctrl+S 保存 · Ctrl+Z 撤销" : _runtime?.Status ?? "运行模式";
    }
    /// <summary>运行外壳和设计外壳共用一份操作状态。</summary>
    private void SetStatus(string message)
    {
        _status.Text = message;
        if (_editorStatus != null) _editorStatus.Text = message;
    }

    /// <summary>验证当前属性输入后保存原生 HMI 文档；无路径时进入另存为。</summary>
    public void SaveDocument(string path = null)
    {
        if (IsDesignMode && Inspector?.CommitPendingEdits() == false)
        {
            SetStatus("保存未完成：请先修正组件配置中的无效值。");
            return;
        }
        try
        {
            if (string.IsNullOrWhiteSpace(path ?? Document.SourcePath))
            {
                SaveEditorAs();
                return;
            }
            Editor.Save(path ?? Document.SourcePath);
            UpdateEditorState();
            SetStatus("已保存：" + Document.SourcePath);
        }
        catch (Exception ex)
        {
            SetStatus("保存失败：" + ex.Message);
        }
    }

    /// <summary>先处理窗口级动作，再将设备、程序和变量动作交给运行上下文。</summary>
    internal async Task HandleAction(string action, HmiElement element, string target = null)
    {
        try
        {
            if (IsDesignMode) return;
            if (TryHandleWindowAction(action, element, target)) return;
            if ((action == "save" || action == "saveParams") && Surface?.CommitInputs() == false) return;
            if (_runtime != null) await _runtime.ExecuteAsync(action, element);
            QueueRefresh(action is "cycle" or "cycleOperation" or "syncRounded" or "suspend" or "stop" or "pause" or
                "pauseCircleSolid" or "step" or "run" or "runProgram" or "singleStepOperation" or "nextSolid"
                ? RefreshKind.State : RefreshKind.Frame);
        }
        catch (Exception ex)
        {
            SetStatus("操作失败：" + ex.Message);
        }
    }

    /// <summary>处理页面、子窗口、全屏和锁屏动作，返回是否已在宿主层完成。</summary>
    private bool TryHandleWindowAction(string action, HmiElement element, string target)
    {
        switch (action)
        {
            case "bulletinBoard":
                NavigatePage(int.TryParse(target, out var page) ? page : 0);
                return true;
            case "subwindow": case "SubwindowButton": case "openSubwindow":
                OpenSubwindow((int)HmiVisuals.Number(target, element?.GetNumber("option.bindSubwindowsIndex", 0) ?? 0));
                return true;
            case "baselineCropFree": case "twotoneZoomOutMap": case "twotoneZoomInMap": case "fullscreen": case "fullScreen":
                ToggleFullScreen(this);
                return true;
            case "outlineClear": case "close": case "closeSubwindow":
                Close();
                return true;
            case "IcRoundLockOpen": case "lockScreen":
                _locked = true;
                foreach (var monitor in OwnedWindows.OfType<RunHealthWindow>().ToArray()) monitor.Close();
                _runtimeUnlock.Visibility = Visibility.Visible;
                if (Surface != null) Surface.IsHitTestVisible = false;
                SetStatus("界面已锁定，点击右下角“解锁”恢复操作");
                return true;
            default:
                return false;
        }
    }

    /// <summary>按文档定义创建子窗口，其画布随窗口关闭释放，不与主画布共用组件实例。</summary>
    public void OpenSubwindow(int subwindowIndex)
    {
        var page = Document.Pages.Where(x => x.IsSubwindow).ElementAtOrDefault(subwindowIndex);
        if (page == null)
        {
            SetStatus("子窗口不存在：" + subwindowIndex);
            return;
        }
        var work = SystemParameters.WorkArea;
        var window = new Window
        {
            Title = page.Title ?? "子窗口",
            Owner = IsLoaded ? this : null,
            Width = Math.Clamp(page.GetNumber("editCanvasConfig.attr.w", page.Width), 120, work.Width),
            Height = Math.Clamp(page.GetNumber("editCanvasConfig.attr.h", page.Height), 100, work.Height),
            Background = HmiVisuals.Brush(page.Background),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var surface = new HmiSurface(Document, page, _runtime, IsDesignMode, async (action, element, target) =>
        {
            if (action is "outlineClear" or "close" or "closeSubwindow") { window.Close(); return; }
            if (action is "baselineCropFree" or "fullscreen" or "fullScreen") { ToggleFullScreen(window); return; }
            await HandleAction(action, element, target);
        }, SetStatus);
        window.Content = new Viewbox { Stretch = Stretch.Uniform, Child = surface };
        window.IsVisibleChanged += OnVisibilityChanged;
        window.StateChanged += OnWindowStateChanged;
        window.Closed += (_, _) =>
        {
            window.IsVisibleChanged -= OnVisibilityChanged;
            window.StateChanged -= OnWindowStateChanged;
            surface.Dispose();
            _subwindows.Remove(window);
            SyncSurfaceVisibility();
        };
        _subwindows.Add(window);
        window.Show();
    }
    private sealed record FullScreenState(WindowStyle Style, WindowState State);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, FullScreenState> FullScreenWindows = new();
    /// <summary>按窗口保存原样式和状态，退出全屏时恢复而不是强制普通窗口。</summary>
    private static void ToggleFullScreen(Window window)
    {
        if (FullScreenWindows.TryGetValue(window, out var previous))
        {
            FullScreenWindows.Remove(window);
            window.WindowStyle = previous.Style;
            window.WindowState = previous.State;
        }
        else
        {
            FullScreenWindows.Add(window, new FullScreenState(window.WindowStyle, window.WindowState));
            window.WindowStyle = WindowStyle.None;
            window.WindowState = WindowState.Maximized;
        }
    }
}

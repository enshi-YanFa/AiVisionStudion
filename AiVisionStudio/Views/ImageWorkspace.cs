using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AiVisionStudio.Algorithm;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Views;

/// <summary>Image windows positioned by the .aivs layout percentages and zIndex.</summary>
public sealed class ImageWorkspace : Panel
{
    private sealed record Pane(int Index, double Left, double Top, double Width, double Height, int ZIndex, Border Frame);
    private readonly List<Pane> _panes = new();
    private readonly Dictionary<int, ImageView> _viewers = new();
    private string _layoutSignature;
    private bool _stackPairOnNarrow;
    private string _context = "";
    private int? _maximized;
    private readonly HashSet<int> _hidden=new();
    private readonly Dictionary<string, Dictionary<int, CloudView3D.CameraState>> _cameras = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _cameraOrder = new();
    private const int CameraContextLimit = 32;

    public IReadOnlyDictionary<int, ImageView> Viewers => _viewers;
    public event Action<ImageView,bool> ViewSaveRequested;
    public event Action<ImageView, FrameworkElement> ActionsRequested;

    public ImageWorkspace() { ClipToBounds = true; }

    public void SetContext(string context)
    {
        context ??= "";
        if (_context == context) return;
        RememberCameras();
        _context = context;
        _layoutSignature = null;
        // The old controls belong to the previous project and must not overwrite this context.
        ReleaseViewers();
    }

    private void RememberCameras()
    {
        if (_viewers.Count == 0) return;
        _cameras[_context] = _viewers.ToDictionary(pair => pair.Key, pair => pair.Value.CaptureCloudCamera());
        var existing = _cameraOrder.First;
        while (existing != null && !string.Equals(existing.Value, _context, StringComparison.OrdinalIgnoreCase)) existing = existing.Next;
        if (existing != null) _cameraOrder.Remove(existing);
        _cameraOrder.AddLast(_context);
        while (_cameraOrder.Count > CameraContextLimit)
        {
            var oldest = _cameraOrder.First.Value;
            _cameraOrder.RemoveFirst(); _cameras.Remove(oldest);
        }
    }

    private void ReleaseViewers()
    {
        foreach (var viewer in _viewers.Values) viewer.Clear();
        _panes.Clear(); _viewers.Clear(); Children.Clear();
    }

    public void SetLayout(YamlNode layout, bool force = false)
        => SetLayout(layout, force, stackPairOnNarrow: false);

    internal void SetLayout(YamlNode layout, bool force, bool stackPairOnNarrow)
    {
        var signature = layout?.ToString() ?? "";
        if (!force && signature == _layoutSignature && _stackPairOnNarrow == stackPairOnNarrow) return;
        _stackPairOnNarrow = stackPairOnNarrow;
        RememberCameras();
        _layoutSignature = signature;
        _maximized=null;_hidden.Clear();
        ReleaseViewers();
        if (layout is YamlSequenceNode sequence)
        {
            foreach (var entry in sequence.Children.OfType<YamlMappingNode>())
            {
                var index = (int)Number(entry, "IM", -1);
                if (index < 0 || _viewers.ContainsKey(index)) continue;
                var left = Math.Clamp(Number(entry, "left", 0), 0, 100);
                var top = Math.Clamp(Number(entry, "top", 0), 0, 100);
                var width = Math.Clamp(Number(entry, "width", 100), 0, 100 - left);
                var height = Math.Clamp(Number(entry, "height", 100), 0, 100 - top);
                if (width <= 0 || height <= 0) continue;
                entry.Children.TryGetValue("cloudView", out var initialCloudView);
                bool showInfo = !entry.Children.TryGetValue("showInfo", out var info)
                    || !bool.TryParse(info.ToString(), out var configuredInfo) || configuredInfo;
                AddPane(index, left, top, width, height, (int)Number(entry, "zIndex", 0),
                    initialCloudView?.ToString(), FormatPaneTitle(index, entry), PaneZDisplayScale(entry), showInfo);
            }
        }
        if (_panes.Count == 0) AddPane(0, 0, 0, 100, 100, 0);
        InvalidateMeasure();
    }

    private static double Number(YamlMappingNode mapping, string key, double fallback)
        => mapping.Children.TryGetValue(new YamlScalarNode(key), out var value)
            && double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var result)
            && double.IsFinite(result) ? result : fallback;

    internal static YamlMappingNode FindPaneLayout(YamlMappingNode project, int index)
    {
        if (index < 0 || project == null || !project.Children.TryGetValue("layout", out var layout) || layout is not YamlSequenceNode panes)
            return null;
        return panes.Children.OfType<YamlMappingNode>().FirstOrDefault(entry => Number(entry, "IM", -1) == index);
    }

    /// <summary>取回布局指定的原始取景点云；没有有效来源时由视窗按当前点云取景。</summary>
    internal static PointCloud PaneFrameSource(YamlMappingNode entry, CloudPool clouds)
    {
        if (entry == null || !entry.Children.TryGetValue("cloudFrameFrom", out var node) ||
            node is not YamlScalarNode scalar || !byte.TryParse(scalar.Value, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var index)) return null;
        var source = clouds.Get(index);
        return source?.Count > 0 ? source : null;
    }

    internal static double PaneZDisplayScale(YamlMappingNode entry)
    {
        double scale = entry == null ? 1 : Number(entry, "zDisplayScale", 1);
        return scale is > 0 and <= 1000 ? scale : 1;
    }

    internal static string PaneTitle(YamlMappingNode project, int index) =>
        FormatPaneTitle(index, FindPaneLayout(project, index));

    internal static string FormatPaneTitle(int index, YamlMappingNode entry) =>
        entry != null && entry.Children.TryGetValue("title", out var node) && node is YamlScalarNode title && !string.IsNullOrWhiteSpace(title.Value)
            ? $"IM{index} · {title.Value.Trim()}" : $"IM{index}";

    private void AddPane(int index, double left, double top, double width, double height, int zIndex,
        string initialCloudView = null, string paneTitle = null, double zDisplayScale = 1, bool showInfo = true)
    {
        var viewer = new ImageView { ViewIndex = index, InformationVisible = showInfo };
        viewer.SaveRequested+= (view,raw)=>ViewSaveRequested?.Invoke(view,raw);
        viewer.SetCloudZDisplayScale(zDisplayScale);
        if (initialCloudView != null) viewer.SetInitialCloudView(initialCloudView);
        if (_cameras.TryGetValue(_context, out var saved) && saved.TryGetValue(index, out var camera))
            viewer.RestoreCloudCamera(camera);
        var dock = new DockPanel();
        var title = new Grid();
        title.Children.Add(new TextBlock
        {
            Text = paneTitle ?? $"IM{index}", FontSize = 17, FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource("Text"),
            Margin = paneTitle != null && paneTitle != $"IM{index}" ? new Thickness(30, 0, 84, 0) : new Thickness(0),
            TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = paneTitle ?? $"IM{index}"
        });
        var settings = HeaderButton("⚙", "图像操作");
        settings.HorizontalAlignment = HorizontalAlignment.Left;
        settings.Foreground = (Brush)FindResource("Accent");
        settings.Click += (_, _) => ActionsRequested?.Invoke(viewer, settings);
        title.Children.Add(settings);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var fit = HeaderButton("fit", "适应窗口");
        fit.Click += (_, _) => viewer.FitView();
        var maximize = HeaderButton("maximize", "最大化 / 还原图像窗口");
        maximize.Click += (_, _) => ToggleMaximize(index);
        var close = HeaderButton("close", "关闭图像窗口（视图菜单可恢复）");
        close.Click += (_, _) => ClosePane(index);
        buttons.Children.Add(fit);buttons.Children.Add(maximize);buttons.Children.Add(close);
        title.Children.Add(buttons);
        var header = new Border { Style = (Style)FindResource("ImagePanelHeader"), Child = title };
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header); dock.Children.Add(viewer);
        var frame = new Border { Style = (Style)FindResource("PanelBorder"), Child = dock, Margin = new Thickness(1.5) };
        SetZIndex(frame, zIndex);
        Children.Add(frame);
        _panes.Add(new Pane(index, left, top, width, height, zIndex, frame));
        _viewers.Add(index, viewer);
    }

    private Button HeaderButton(string text, string tip)
        => new() { Style = (Style)FindResource("CaptionButton"), Content = text=="⚙" ? text : ViewGlyph.Create(text), ToolTip = tip, FontSize = 18, VerticalAlignment = VerticalAlignment.Center };

    public void ToggleMaximize(int index)
    {if(!_viewers.ContainsKey(index))return;_hidden.Remove(index);_maximized=_maximized==index?null:index;UpdatePanes();}
    public void ClosePane(int index)
    {if(!_viewers.ContainsKey(index))return;_hidden.Add(index);if(_maximized==index)_maximized=null;UpdatePanes();}
    public void RestorePanes(){_hidden.Clear();_maximized=null;UpdatePanes();}
    public void FocusPane(int index)
    {
        if (index < 0 || index > 255) throw new ArgumentOutOfRangeException(nameof(index));
        if (!_viewers.ContainsKey(index)) AddPane(index, 0, 0, 100, 100, _panes.Count);
        _hidden.Remove(index); _maximized = index; UpdatePanes();
    }
    public void OpenPane(int index)
    {
        if(index<0||index>255)throw new ArgumentOutOfRangeException(nameof(index));
        if(!_viewers.ContainsKey(index))AddPane(index,0,0,100,100,_panes.Count);
        _hidden.Remove(index);TilePanes();
    }
    public void EnsureImagePanes(IEnumerable<int> indices)
    {
        var added=false;
        foreach(var index in indices.Where(i=>i>=0&&i<=255).Distinct().Order())
            if(!_viewers.ContainsKey(index)){AddPane(index,0,0,100,100,_panes.Count);added=true;}
        if(added)TilePanes();
    }
    public void TilePanes()
    {
        _maximized=null;var visible=_panes.Where(p=>!_hidden.Contains(p.Index)).ToArray();
        var columns=(int)Math.Ceiling(Math.Sqrt(visible.Length));var rows=(int)Math.Ceiling(visible.Length/(double)Math.Max(1,columns));
        for(var i=0;i<visible.Length;i++)
        {
            var item=visible[i];var at=_panes.FindIndex(p=>p.Index==item.Index);
            _panes[at]=item with{Left=(i%columns)*100d/columns,Top=(i/columns)*100d/rows,Width=100d/columns,Height=100d/rows};
        }
        UpdatePanes();
    }
    private void UpdatePanes()
    {
        foreach(var pane in _panes)pane.Frame.Visibility=_hidden.Contains(pane.Index)||_maximized.HasValue&&_maximized!=pane.Index?Visibility.Collapsed:Visibility.Visible;
        InvalidateMeasure();InvalidateArrange();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : 0;
        var height = double.IsFinite(availableSize.Height) ? availableSize.Height : 0;
        var size = new Size(width, height);
        foreach (var pane in _panes) pane.Frame.Measure(PaneBounds(pane, size).Size);
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var pane in _panes)
            pane.Frame.Arrange(PaneBounds(pane, finalSize));
        return finalSize;
    }

    private Rect PaneBounds(Pane pane, Size size)
    {
        if (_maximized == pane.Index) return new Rect(size);
        // Use the viewport owner's available size, so splitters, DPI and the result strip
        // all participate in the layout. Maximizing or closing a pane stays independent.
        if (_stackPairOnNarrow && _panes.Count == 2 && _maximized == null && _hidden.Count == 0
            && size.Width < 620 && size.Height > size.Width + 32)
        {
            double half = size.Height / 2;
            return new Rect(0, pane.Index == _panes[0].Index ? 0 : half, size.Width, half);
        }
        return new Rect(size.Width * pane.Left / 100, size.Height * pane.Top / 100,
            size.Width * pane.Width / 100, size.Height * pane.Height / 100);
    }

    public void FitAll() { foreach (var viewer in _viewers.Values) viewer.FitView(); }
}

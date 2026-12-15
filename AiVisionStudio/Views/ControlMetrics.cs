using System.Windows;
using System.Windows.Media;
using System.Windows.Data;
using System.Windows.Markup;

namespace AiVisionStudio.Views;

/// <summary>各分区按自己的可用尺寸调整留白和图标。字号和图像坐标系不参与缩放。</summary>
public sealed class ControlMetrics
{
    public static readonly DependencyProperty ReferenceProperty = DependencyProperty.RegisterAttached(
        "Reference", typeof(Size), typeof(ControlMetrics), new PropertyMetadata(Size.Empty, OnReferenceChanged));
    public static readonly DependencyProperty CurrentProperty = DependencyProperty.RegisterAttached(
        "Current", typeof(ControlMetrics), typeof(ControlMetrics),
        new FrameworkPropertyMetadata(new ControlMetrics(1), FrameworkPropertyMetadataOptions.Inherits));

    public static Size GetReference(DependencyObject d) => (Size)d.GetValue(ReferenceProperty);
    public static void SetReference(DependencyObject d, Size value) => d.SetValue(ReferenceProperty, value);
    public static ControlMetrics GetCurrent(DependencyObject d) => (ControlMetrics)d.GetValue(CurrentProperty);

    private static void OnReferenceChanged(DependencyObject d, DependencyPropertyChangedEventArgs args)
    {
        if (d is not FrameworkElement host) return;
        host.SizeChanged -= OnSizeChanged;
        if (!GetReference(host).IsEmpty) host.SizeChanged += OnSizeChanged;
    }

    private static void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var host = (FrameworkElement)sender;
        var reference = GetReference(host);
        if (e.NewSize.IsEmpty || e.NewSize.Width <= 0 || e.NewSize.Height <= 0) return;
        var ratio = Math.Min(e.NewSize.Width / reference.Width, e.NewSize.Height / reference.Height);
        // 只在尺寸档位变化时更新子控件；嵌套分区直接使用绝对比例，不逐层缩小。
        var index = (int)Math.Round(Math.Clamp((1 - ratio) * 30, 0, 10));
        host.SetValue(CurrentProperty, Steps[index]);
    }

    private static readonly ControlMetrics[] Steps = Enumerable.Range(0, 11).Select(i => new ControlMetrics(1 - i / 100d)).ToArray();

    private ControlMetrics(double scale)
    {
        Icon = new ScaleTransform(scale, scale);
        Icon.Freeze();
        ToolbarWidth = 36 * scale;
        ToolbarHeight = Math.Max(24, 26 * scale);
        HeaderHeight = 34 * scale;
        ButtonHeight = 31 * scale;
        ButtonPadding = new Thickness(12 * scale, 6 * scale, 12 * scale, 6 * scale);
        IconWidth = 28 * scale;
        IconHeight = 27 * scale;
    }

    public ScaleTransform Icon { get; }
    public double ToolbarWidth { get; }
    public double ToolbarHeight { get; }
    public double HeaderHeight { get; }
    public double ButtonHeight { get; }
    public Thickness ButtonPadding { get; }
    public double IconWidth { get; }
    public double IconHeight { get; }
}

public sealed class MetricExtension(string name) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => new Binding
    {
        Path = new PropertyPath("(0)." + name, ControlMetrics.CurrentProperty),
        RelativeSource = RelativeSource.Self,
        Mode = BindingMode.OneWay
    }.ProvideValue(serviceProvider);
}

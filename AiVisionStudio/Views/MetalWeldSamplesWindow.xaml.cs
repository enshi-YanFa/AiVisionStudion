using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

/// <summary>选择焊点示例工程，只返回所选样例，由主窗口处理工程切换。</summary>
public sealed partial class MetalWeldSamplesWindow : Window
{
    public MetalWeldSample SelectedSample { get; private set; }
    public IReadOnlyList<string> Modes { get; } = new[] { "全部", "2D", "3D", "2D + 3D" };
    public ICollectionView SamplesView { get; }
    private bool _ready;

    public MetalWeldSamplesWindow(MetalWeldSamples catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        SamplesView = new ListCollectionView(catalog.Entries);
        InitializeComponent();
        WindowScreenBehavior.Attach(this);
        _ready = true;
        SamplesView.Filter = MatchesMode;
        DataContext = this;
        SamplesGrid.SelectedIndex = 0;
    }

    /// <summary>按检测维度过滤目录，目录本身及人工真值保持不变。</summary>
    private bool MatchesMode(object value)
    {
        if (value is not MetalWeldSample sample) return false;
        var mode = ModeFilter.SelectedItem?.ToString();
        return string.IsNullOrEmpty(mode) || mode == "全部" || sample.Mode == mode;
    }

    /// <summary>切换检测维度后选择第一个可见样例。</summary>
    private void OnModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        SamplesView.Refresh();
        SamplesGrid.SelectedIndex = 0;
    }

    /// <summary>确认当前选择；空列表不关闭窗口。</summary>
    private void OnOpen(object sender, RoutedEventArgs e) => ChooseSelected();

    /// <summary>仅对样例数据行响应双击，避免双击表头误打开工程。</summary>
    private void OnSampleDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindRow(source) != null)
            ChooseSelected();
    }

    /// <summary>将选择作为模态结果交给主窗口，不在选择器内执行检测。</summary>
    private void ChooseSelected()
    {
        if (SamplesGrid.SelectedItem is not MetalWeldSample sample) return;
        SelectedSample = sample;
        DialogResult = true;
    }

    /// <summary>从事件源向上定位数据行，兼容文本和模板内的子元素。</summary>
    private static DataGridRow FindRow(DependencyObject current)
    {
        while (current != null)
        {
            if (current is DataGridRow row) return row;
            current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }
}

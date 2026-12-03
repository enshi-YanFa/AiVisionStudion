using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

/// <summary>以独立筛选视图展示手册核对记录，不改变原始目录和核对结论。</summary>
public sealed partial class ManualAuditWindow : Window
{
    public ICollectionView RowsView { get; }
    public IReadOnlyList<string> StatusOptions { get; }
    public string SummaryText { get; }
    private bool _ready;

    public ManualAuditWindow()
    {
        var rows = ManualCatalog.Read();
        // 每个窗口拥有自己的 CollectionView，多个窗口的筛选互不影响。
        RowsView = new ListCollectionView(rows.ToList());
        StatusOptions = new[] { "全部" }.Concat(rows.Select(row => row.Status).Distinct()).ToArray();
        SummaryText = $"共 {rows.Count} 个手册页面 · “已有实现”不代表所有模式和原版数值一致";
        InitializeComponent();
        WindowScreenBehavior.Attach(this);
        _ready = true;
        RowsView.Filter = MatchesFilter;
        DataContext = this;
    }

    /// <summary>组合状态和文本条件，只筛选显示，不修改手册记录。</summary>
    private bool MatchesFilter(object value)
    {
        if (value is not ManualFeature row) return false;
        var status = StatusFilter.SelectedItem?.ToString();
        var matchesStatus = string.IsNullOrEmpty(status) || status == "全部" || row.Status == status;
        var text = row.Title + row.Category + row.Status + row.Driver + row.Gaps;
        return matchesStatus && text.Contains(SearchBox.Text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>文本变化后刷新窗口自己的筛选结果。</summary>
    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_ready) RowsView.Refresh();
    }

    /// <summary>状态条件变化后保留文本条件，一起重新筛选。</summary>
    private void OnStatusChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ready) RowsView.Refresh();
    }

    /// <summary>显示所选功能的核对依据与原始手册链接。</summary>
    private void OnFeatureSelected(object sender, SelectionChangedEventArgs e)
    {
        if (FeatureGrid.SelectedItem is ManualFeature row)
            DetailText.Text = "依据：" + row.Evidence + "\n" + row.Url;
        else
            DetailText.Text = "";
    }

    /// <summary>通过统一手册入口校验域名，再交给系统浏览器打开。</summary>
    private void OnOpenManual(object sender, RoutedEventArgs e)
    {
        if (FeatureGrid.SelectedItem is not ManualFeature row) return;
        try
        {
            ManualCatalog.Open(row.Url);
        }
        catch (Exception ex)
        {
            DetailText.Text = ex.Message;
        }
    }
}

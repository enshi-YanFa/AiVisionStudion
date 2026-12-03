using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

/// <summary>
/// 批量检测窗口的交互与运行生命周期。
/// 静态界面位于 XAML，输入管理、预览读取和文件夹模式分别位于对应 partial 文件。
/// </summary>
public sealed partial class WeldBatchWindow : Window
{
    public ObservableCollection<WeldBatchRow> Rows { get; } = new();
    public IReadOnlyList<string> Modes { get; } = ["2D", "3D", "2D + 3D"];
    public IReadOnlyList<string> PairingModes { get; } = ["同名配对", "按列表文件名映射"];
    public WeldBatchSummary LastSummary { get; private set; }
    public bool IsRunning => cancellation != null;

    private readonly MetalWeldSamples catalog;
    private readonly WeldBatchRunner runner = new();
    private CancellationTokenSource cancellation;
    private bool closeAfterStop;
    private bool closed;
    private string Mode => mode.SelectedIndex switch { 0 => "2D", 1 => "3D", _ => "Joint" };

    /// <summary>初始化布局、输出目录和内置样本；检测不会在构造期间自动运行。</summary>
    public WeldBatchWindow(MetalWeldSamples catalog)
    {
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        InitializeComponent();
        WindowScreenBehavior.Attach(this);
        DataContext = this;
        output.Text = Path.Combine(AppContext.BaseDirectory, "UserData", "BatchResults");
        UpdateRecipes();
        LoadSamples();
    }

    /// <summary>以输入快照启动批量循环，UI 修改不会影响正在执行的一轮。</summary>
    public async Task StartAsync()
    {
        if (IsRunning)
            return;
        if (watchEnabled.IsChecked == true)
        {
            await StartFolderAsync();
            return;
        }
        if (!int.TryParse(cycles.Text, out var count) || count < 1
            || !int.TryParse(interval.Text, out var delay) || delay < 0 || delay > 60000)
        {
            status.Text = "次数请输入正整数，间隔请输入 0~60000 毫秒。";
            return;
        }

        var snapshot = Rows.ToArray();
        if (snapshot.Length == 0)
        {
            status.Text = "请先加入文件";
            return;
        }

        var options = new WeldBatchOptions(
            forever.IsChecked == true ? 0 : count,
            delay,
            continueErrors.IsChecked == true,
            keep.IsChecked == true);
        using var source = new CancellationTokenSource();
        cancellation = source;
        SetRunningControls(true);
        foreach (var row in snapshot)
            row.Update("待检测");
        LastSummary = null;

        try
        {
            LastSummary = await runner.RunAsync(
                snapshot.Select(row => row.Item).ToArray(), options, output.Text,
                update => Dispatcher.InvokeAsync(() => UpdateBatchProgress(snapshot, update)).Task,
                source.Token);
            status.Text = $"{(LastSummary.Cancelled ? "已停止" : "检测结束")}：完成 {LastSummary.Completed} 项，NG {LastSummary.Ng}，REVIEW {LastSummary.Review}，执行错误 {LastSummary.Errors}。结果：{LastSummary.Folder}";
        }
        catch (Exception error)
        {
            status.Text = "批量检测失败：" + error.Message;
        }
        finally
        {
            cancellation = null;
            SetRunningControls(false);
            foreach (var row in snapshot.Where(row => row.State == "待检测"))
                row.Update("未执行");
            if (closeAfterStop)
                Close();
        }
    }

    /// <summary>将后台进度合并到对应行，结果生成后才请求读取预览文件。</summary>
    private void UpdateBatchProgress(IReadOnlyList<WeldBatchRow> snapshot, WeldBatchProgress update)
    {
        var row = snapshot[update.Index];
        row.Update(update.Result?.State ?? update.Phase, update.Cycle, update.Result);
        status.Text = $"第 {update.Cycle} 轮 · {update.Index + 1}/{update.Total} · {row.Name} · {row.State} · 累计 {update.Completed} 项";
        progress.Maximum = update.Total;
        progress.Value = update.Index + (update.Result != null ? 1 : 0);
        if (table.SelectedItem == null)
            table.SelectedItem = row;
        if (ReferenceEquals(table.SelectedItem, row))
            _ = RefreshPreviewAsync();
    }

    /// <summary>协作停止当前检测；模型和图像由运行器清理后恢复编辑。</summary>
    public void Stop()
    {
        cancellation?.Cancel();
        stop.IsEnabled = false;
        status.Text = "正在停止并释放当前图像与模型…";
    }

    /// <summary>运行期间固定配方和输入集合，只允许停止和查看已有结果。</summary>
    private void SetRunningControls(bool running)
    {
        settings.IsEnabled = !running;
        start.IsEnabled = !running;
        stop.IsEnabled = running;
    }

    /// <summary>把同步输入或文件错误显示在状态栏，避免事件异常穿透 UI。</summary>
    private void Guard(Action action)
    {
        try { action(); }
        catch (Exception error) { status.Text = error.Message; }
    }

    /// <summary>小窗口先收起设置区，为表格与结果预览留出空间。</summary>
    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (setupGroup != null)
            setupGroup.IsExpanded = ActualHeight >= 760;
    }

    /// <summary>模式切换只刷新可选配方，不改写已经加入列表的项目。</summary>
    private void OnModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (recipe != null)
            UpdateRecipes();
    }

    /// <summary>持续循环不使用固定轮次，但保留输入框中的轮次数值。</summary>
    private void OnForeverChanged(object sender, RoutedEventArgs e)
    {
        if (cycles != null)
            cycles.IsEnabled = forever.IsChecked != true;
    }

    /// <summary>载入当前模式的内置样本。</summary>
    private void OnLoadSamples(object sender, RoutedEventArgs e) => Guard(LoadSamples);
    /// <summary>从文件对话框追加图片。</summary>
    private void OnAddPhotoFiles(object sender, RoutedEventArgs e) => Guard(() => AddFiles(false));
    /// <summary>从文件对话框追加 ECD 点云。</summary>
    private void OnAddScanFiles(object sender, RoutedEventArgs e) => Guard(() => AddFiles(true));
    /// <summary>移除选中行，不删除输入文件。</summary>
    private void OnRemoveSelected(object sender, RoutedEventArgs e) => Guard(() =>
    {
        foreach (var row in table.SelectedItems.Cast<WeldBatchRow>().ToArray())
            Rows.Remove(row);
    });
    /// <summary>清除待检测列表，不删除结果或输入文件。</summary>
    private void OnClearRows(object sender, RoutedEventArgs e) => Guard(Rows.Clear);
    /// <summary>保存批量列表或文件夹配方。</summary>
    private void OnSaveQueue(object sender, RoutedEventArgs e) => Guard(SaveQueue);
    /// <summary>载入批量列表或文件夹配方。</summary>
    private void OnLoadQueue(object sender, RoutedEventArgs e) => Guard(LoadQueue);
    /// <summary>从已有工程提取批量工具配方快照。</summary>
    private void OnImportRecipe(object sender, RoutedEventArgs e) => Guard(ImportRecipe);
    /// <summary>保留输入文件，将配方快照应用到同模式的选中行。</summary>
    private void OnApplyRecipe(object sender, RoutedEventArgs e) => Guard(ApplyRecipe);
    /// <summary>为选中行重新指定二维输入。</summary>
    private void OnReplacePhoto(object sender, RoutedEventArgs e) => Guard(() => ReplaceFile(false));
    /// <summary>为选中行重新指定三维输入。</summary>
    private void OnReplaceScan(object sender, RoutedEventArgs e) => Guard(() => ReplaceFile(true));
    /// <summary>选择所有检测报告的父目录。</summary>
    private void OnChooseOutputFolder(object sender, RoutedEventArgs e) => ChooseFolder(output);
    /// <summary>打开选中结果或最近一次运行的结果目录。</summary>
    private void OnOpenResults(object sender, RoutedEventArgs e) => Guard(OpenResults);
    /// <summary>启动当前配置的检测模式。</summary>
    private async void OnStart(object sender, RoutedEventArgs e) => await StartAsync();
    /// <summary>请求停止检测。</summary>
    private void OnStop(object sender, RoutedEventArgs e) => Stop();
    /// <summary>选择结果后异步读取对应报告，不显示前一行的旧图像。</summary>
    private async void OnResultSelected(object sender, SelectionChangedEventArgs e) => await RefreshPreviewAsync();

    /// <summary>运行中先停止，待运行器释放资源后再完成窗口关闭。</summary>
    private void OnWindowClosing(object sender, CancelEventArgs e)
    {
        if (!IsRunning)
            return;
        e.Cancel = true;
        closeAfterStop = true;
        Stop();
    }

    /// <summary>退出窗口时取消正在读取的预览，并解除控件对图像和点云的引用。</summary>
    private void OnWindowClosed(object sender, EventArgs e)
    {
        closed = true;
        previewCancellation?.Cancel();
        cloud.Reset();
        photo.Source = polar.Source = profile.Source = null;
    }
}

using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using AiVisionStudio.Services;
using Microsoft.Win32;

namespace AiVisionStudio.Views;

/// <summary>文件夹配方的配置读写与运行协调；表单布局统一定义在窗口 XAML。</summary>
public sealed partial class WeldBatchWindow
{
    private WeldBatchItem[] watchMappings;

    /// <summary>显式选择文件夹模式后才显示对应设置，不自动启动检测。</summary>
    private void OnFolderModeChanged(object sender, RoutedEventArgs e)
    {
        if (watchControls == null || start == null)
            return;
        bool enabled = watchEnabled.IsChecked == true;
        watchControls.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        start.Content = enabled ? "开始监控" : "开始检测";
        Title = enabled
            ? "ES-Vision-Studio · 焊点文件夹实时检测"
            : "ES-Vision-Studio · 焊点 2D / 3D 批量与循环检测";
    }

    /// <summary>选择二维图像来源目录。</summary>
    private void OnChoosePhotoFolder(object sender, RoutedEventArgs e) => ChooseFolder(watchPhoto);

    /// <summary>选择三维 ECD 来源目录。</summary>
    private void OnChooseScanFolder(object sender, RoutedEventArgs e) => ChooseFolder(watchScan);

    /// <summary>共用文件夹对话框，只更新对应输入框。</summary>
    private void ChooseFolder(TextBox target)
    {
        var dialog = new OpenFolderDialog();
        if (dialog.ShowDialog(this) == true)
            target.Text = dialog.FolderName;
    }

    /// <summary>为运行器创建不可变配置；历史结果行不覆盖已载入的文件映射。</summary>
    private WeldFolderRecipe ReadFolderRecipe()
    {
        if (!int.TryParse(watchPoll.Text, out int poll)
            || !int.TryParse(watchStable.Text, out int stable))
            throw new ArgumentException("扫描与稳定等待时间必须为整数毫秒");

        var template = CurrentTemplate();
        var mappings = Rows.Where(row => row.Item.Mode == template.Mode).Select(row => row.Item).ToArray();
        if (watchMappings != null && Rows.All(row => row.State != "待检测"))
            mappings = watchMappings;

        return new(template, new WeldFolderOptions
        {
            PhotoFolder = watchPhoto.Text.Trim(),
            ScanFolder = watchScan.Text.Trim(),
            PhotoSuffix = watchPhotoSuffix.Text.Trim(),
            ScanSuffix = watchScanSuffix.Text.Trim(),
            PollMs = poll,
            StableMs = stable,
            IncludeExisting = watchExisting.IsChecked == true,
            IncludeSubfolders = watchRecursive.IsChecked == true,
            RequireBothChanged = watchBoth.IsChecked == true,
            UseListMapping = watchPairing.SelectedIndex == 1,
            ResetHistory = watchReset.IsChecked == true,
            KeepInputCopies = watchCopy.IsChecked == true,
            ContinueOnError = continueErrors.IsChecked == true
        }, mappings);
    }

    /// <summary>载入文件夹检测模板与映射，保持待启动状态供用户确认目录。</summary>
    public void SetFolderRecipe(WeldFolderRecipe config)
    {
        if (IsRunning)
            throw new InvalidOperationException("请先停止监控");

        watchEnabled.IsChecked = true;
        mode.SelectedIndex = config.Template.Mode == "2D" ? 0 : config.Template.Mode == "3D" ? 1 : 2;
        imported = config.Template;
        recipe.ItemsSource = new[] { new MetalWeldSample { Title = config.Template.Name, Id = "imported" } };
        recipe.SelectedIndex = 0;

        var options = config.Options;
        watchPhoto.Text = options.PhotoFolder;
        watchScan.Text = options.ScanFolder;
        watchPhotoSuffix.Text = options.PhotoSuffix;
        watchScanSuffix.Text = options.ScanSuffix;
        watchPoll.Text = options.PollMs.ToString();
        watchStable.Text = options.StableMs.ToString();
        watchExisting.IsChecked = options.IncludeExisting;
        watchRecursive.IsChecked = options.IncludeSubfolders;
        watchBoth.IsChecked = options.RequireBothChanged;
        watchPairing.SelectedIndex = options.UseListMapping ? 1 : 0;
        watchReset.IsChecked = options.ResetHistory;
        watchCopy.IsChecked = options.KeepInputCopies;
        continueErrors.IsChecked = options.ContinueOnError;

        watchMappings = config.Mappings?.ToArray();
        Rows.Clear();
        if (options.UseListMapping && config.Mappings != null)
        {
            foreach (var item in config.Mappings)
                Add(item);
        }
        status.Text = "文件夹配方已载入。确认目录后点击“开始监控”，后续新文件会自动检测。";
    }

    /// <summary>保存列表、运行选项和可选文件夹配置，兼容现有版本 2 配方。</summary>
    public void SaveRecipe(string path)
    {
        var folder = watchEnabled.IsChecked == true ? ReadFolderRecipe() : null;
        var options = new WeldBatchOptions(
            folder != null || forever.IsChecked == true ? 0 : int.Parse(cycles.Text),
            folder != null ? 200 : int.Parse(interval.Text),
            continueErrors.IsChecked == true,
            keep.IsChecked == true);
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            Version = 2,
            FolderWatch = folder,
            OutputFolder = output.Text,
            options,
            items = Rows.Select(row => row.Item)
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>兼容批量列表、完整文件夹配方和独立模板，来源目录相对配方解析。</summary>
    public void LoadRecipe(string path)
    {
        if (IsRunning)
            throw new InvalidOperationException("请先停止检测");

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        if (root.TryGetProperty("FolderWatch", out var node) && node.ValueKind == JsonValueKind.Object
            || root.TryGetProperty("Template", out _) && root.TryGetProperty("Options", out _)
                && (node = root).ValueKind == JsonValueKind.Object)
        {
            var config = node.Deserialize<WeldFolderRecipe>(jsonOptions)
                ?? throw new InvalidDataException("文件夹配方为空");
            string Resolve(string value) => string.IsNullOrWhiteSpace(value)
                ? ""
                : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)), value));
            SetFolderRecipe(config with
            {
                Options = config.Options with
                {
                    PhotoFolder = Resolve(config.Options.PhotoFolder),
                    ScanFolder = Resolve(config.Options.ScanFolder)
                }
            });
        }
        else
        {
            watchEnabled.IsChecked = false;
            watchMappings = null;
            LoadBatchList(path);
        }

        if (root.TryGetProperty("OutputFolder", out var target)
            && !string.IsNullOrWhiteSpace(target.GetString()))
            output.Text = target.GetString();
        if (root.TryGetProperty("options", out var options))
        {
            var saved = options.Deserialize<WeldBatchOptions>(jsonOptions);
            forever.IsChecked = saved.Cycles == 0;
            cycles.Text = Math.Max(1, saved.Cycles).ToString();
            interval.Text = saved.IntervalMs.ToString();
            continueErrors.IsChecked = saved.ContinueOnError;
            keep.IsChecked = saved.KeepEveryCycle;
        }
    }

    /// <summary>验证输入目录后运行文件夹模式，停止完成后恢复编辑并处理延迟关闭。</summary>
    private async Task StartFolderAsync()
    {
        WeldFolderRecipe config;
        try
        {
            config = ReadFolderRecipe();
            WeldFolderMonitor.Validate(config, output.Text);
        }
        catch (Exception error)
        {
            status.Text = "监控配置：" + error.Message;
            return;
        }

        watchMappings = config.Mappings?.ToArray();
        watchReset.IsChecked = false;
        using var source = new CancellationTokenSource();
        cancellation = source;
        SetRunningControls(true);
        LastSummary = null;
        Rows.Clear();
        progress.IsIndeterminate = true;
        WeldBatchRow active = null;
        try
        {
            LastSummary = await new WeldFolderMonitor().RunAsync(
                config, output.Text,
                update => Dispatcher.InvokeAsync(() => active = UpdateFolderProgress(update, active)).Task,
                source.Token);
            status.Text = $"监控已停止：完成 {LastSummary.Completed} 项，NG {LastSummary.Ng}，REVIEW {LastSummary.Review}，错误 {LastSummary.Errors}。重启会跳过已处理的文件。";
        }
        catch (Exception error)
        {
            status.Text = "监控停止：" + error.Message;
        }
        finally
        {
            if (active?.State == "检测中")
                active.Update("已停止");
            cancellation = null;
            SetRunningControls(false);
            progress.IsIndeterminate = false;
            if (closeAfterStop)
                Close();
        }
    }

    /// <summary>限制历史行数量，结果就绪时刷新当前预览，避免持续监控积累 UI 对象。</summary>
    private WeldBatchRow UpdateFolderProgress(WeldFolderProgress update, WeldBatchRow active)
    {
        status.Text = update.Message;
        if (update.Phase == "检测中" && update.Item != null)
        {
            active = new(update.Item);
            active.Update("检测中");
            Rows.Add(active);
            while (Rows.Count > 200)
                Rows.RemoveAt(0);
            table.SelectedItem = active;
            table.ScrollIntoView(active);
        }
        if (update.Result != null && active != null)
        {
            active.Update(update.Result.State, update.Completed, update.Result);
            if (ReferenceEquals(table.SelectedItem, active))
                _ = RefreshPreviewAsync();
        }
        return active;
    }
}

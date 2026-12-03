using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

public sealed partial class WeldBatchWindow
{
    private readonly SemaphoreSlim previewGate = new(1, 1);
    private CancellationTokenSource previewCancellation;

    /// <summary>定位选中结果；没有选中结果时退回最近批次或默认输出目录。</summary>
    private void OpenResults()
    {
        var path = (table.SelectedItem as WeldBatchRow)?.Result?.Folder;
        if (string.IsNullOrEmpty(path))
            path = LastSummary?.Folder ?? output.Text;
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException("尚未生成结果目录");
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    /// <summary>异步读取已完成结果；切换行后取消旧读取，迟到结果不得覆盖当前选择。</summary>
    public async Task RefreshPreviewAsync()
    {
        if (closed)
            return;
        previewCancellation?.Cancel();
        var source = new CancellationTokenSource();
        previewCancellation = source;
        photo.Source = polar.Source = profile.Source = null;
        cloud.Reset();
        details.Clear();

        var result = (table.SelectedItem as WeldBatchRow)?.Result;
        previewTitle.Text = result == null
            ? "选择已完成的结果查看；运行中的输入不显示旧结果。"
            : $"第 {result.Cycle} 轮 · {result.Name} · {result.State} · {result.Message}";
        if (result == null || string.IsNullOrEmpty(result.Folder) || result.State is "ERROR" or "CANCELLED")
        {
            details.Text = result?.Message ?? "";
            previewCancellation = null;
            source.Dispose();
            return;
        }

        var entered = false;
        try
        {
            await previewGate.WaitAsync(source.Token);
            entered = true;
            var data = await Task.Run(() =>
            {
                source.Token.ThrowIfCancellationRequested();
                var images = new[]
                {
                    ReadPreviewImage(result.Folder, 1),
                    ReadPreviewImage(result.Folder, 4),
                    ReadPreviewImage(result.Folder, 5)
                };
                var cloudPath = Path.Combine(result.Folder, "cloud.bin");
                var points = File.Exists(cloudPath) ? WeldBatchRunner.ReadPreviewCloud(cloudPath) : null;
                var texts = points == null ? [] : WeldBatchRunner.ReadPreviewTexts(result.Folder);
                var report = File.ReadAllText(Path.Combine(result.Folder, "report.json"));
                return (images, points, texts, report);
            }, source.Token);

            source.Token.ThrowIfCancellationRequested();
            photo.Source = data.images[0];
            polar.Source = data.images[1];
            profile.Source = data.images[2];
            cloud.Show(data.points, data.texts);
            details.Text = data.report;
        }
        catch (OperationCanceledException)
        {
            // 切换结果或关闭窗口是正常取消；原图层已在开始读取时清空。
        }
        catch (Exception error)
        {
            if (!source.IsCancellationRequested)
                previewTitle.Text = "预览读取失败：" + error.Message;
        }
        finally
        {
            if (entered)
                previewGate.Release();
            if (ReferenceEquals(previewCancellation, source))
                previewCancellation = null;
            source.Dispose();
        }
    }

    /// <summary>图像一次读入并冻结，释放文件句柄后可安全交给 UI 线程显示。</summary>
    private static BitmapImage ReadPreviewImage(string folder, int slot)
    {
        var path = Path.Combine(folder, $"IM{slot}.png");
        if (!File.Exists(path))
            return null;
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>静态 XAML 中三组图像预览共用同一缩放行为。</summary>
    private (Image Image, ScrollViewer Scroll, Slider Zoom) PreviewControls(string key) => key switch
    {
        "Photo" => (photo, photoScroll, photoZoom),
        "Polar" => (polar, polarScroll, polarZoom),
        "Profile" => (profile, profileScroll, profileZoom),
        _ => default
    };

    /// <summary>随视口与缩放比例更新显示尺寸，不修改检测图像本身。</summary>
    private void ResizePreview(string key)
    {
        var controls = PreviewControls(key);
        if (controls.Image == null || controls.Scroll == null || controls.Zoom == null)
            return;
        controls.Image.Width = Math.Max(1, controls.Scroll.ActualWidth - 20) * controls.Zoom.Value;
        controls.Image.Height = Math.Max(1, controls.Scroll.ActualHeight - 20) * controls.Zoom.Value;
    }

    /// <summary>滑块变化后刷新其对应预览。</summary>
    private void OnPreviewZoomChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
        ResizePreview((sender as FrameworkElement)?.Tag?.ToString());

    /// <summary>窗口或标签布局变化后按新视口重算图像显示大小。</summary>
    private void OnPreviewSizeChanged(object sender, SizeChangedEventArgs e) =>
        ResizePreview((sender as FrameworkElement)?.Tag?.ToString());

    /// <summary>将指定图像恢复到适应当前视口的倍率。</summary>
    private void OnFitImage(object sender, RoutedEventArgs e)
    {
        var controls = PreviewControls((sender as FrameworkElement)?.Tag?.ToString());
        if (controls.Zoom != null)
            controls.Zoom.Value = 1;
    }
}

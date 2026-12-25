using AiVisionStudio.Services;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AiVisionStudio.Views;

public partial class Ei400ReplayView
{
    private readonly DispatcherTimer _progress = new() { Interval = TimeSpan.FromMilliseconds(175) };
    private long _reviewPart;
    private int _reviewStation;
    private bool _raw, _zoom;
    private Ei400SavedPart _picked;
    private readonly long[] _passed = new long[5];

    private void InitReview()
    {
        Loaded += (_, _) => _progress.Start();
        Unloaded += (_, _) => _progress.Stop();
        _progress.Tick += (_, _) => UpdateArchiveStatus();
        for (int i = 0; i < _names.Length; i++)
        {
            int k = i;
            var button = new Button { Height = 38, Margin = new Thickness(3, 0, 3, 0), Content = _names[i] };
            button.Click += (_, _) => { _reviewStation = k; DisplaySaved(); };
            ReviewLanes.Children.Add(button);
        }
    }

    internal void UpdateArchiveStatus()
    {
        var archive = _run.Archive;
        if (archive == null) return;
        Saved.Text = $"已存 {archive.Photos:N0} 拍";
        if (_run.CaptureOnly) Other.Text = archive.Photos.ToString("N0");
        if (_reviewPart == 0 || _picked != null) return;
        _picked = archive.Read(_reviewPart);
        if (_picked != null) DisplaySaved();
        else if (archive.LastRecorded >= _reviewPart) ReviewInfo.Text = "该件已移出最近记录，请打开存图目录查看。";
    }

    private void OnPhoto(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Tile tile }) Review(tile.Part, tile.Station);
    }

    private void OnMeasure(object sender, MouseButtonEventArgs e)
    {
        if (_history.Count != 0) Review(_history[0].Part, 1);
    }

    private void OnRecord(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Record row }) return;
        int k = Enumerable.Range(0, _names.Length).FirstOrDefault(i => (row.Mask & 1 << i) != 0);
        Review(row.Part, k);
    }

    internal void Review(long part, int station)
    {
        if (_archivePath == null || !_history.Any(h => h.Part == part)) return;
        _run.Pause(true);
        SetMode();
        ReviewPanel.Visibility = Visibility.Visible;
        _reviewPart = part;
        CopyPrefix.Content = "复制公共前缀";
        CopyPrefix.ToolTip = _run.Archive.Prefix(part);
        _reviewStation = station;
        _picked = null;
        _raw = false;
        ReviewPhoto.Source = null;
        ReviewInfo.Text = "正在保存本件图像…";
        ReviewPart.Text = $"回看    #{part:000000}";
        ReviewDetail.Text = "";
        Raw.IsEnabled = Marked.IsEnabled = Zoom.IsEnabled = false;
        for (int k = 0; k < _names.Length; k++)
        {
            var button = (Button)ReviewLanes.Children[k];
            button.Content = _names[k];
            button.IsEnabled = false;
        }
        Earlier.IsEnabled = _history.Any(h => h.Part == part - 1);
        Later.IsEnabled = _history.Any(h => h.Part == part + 1);
        SetZoom(false);
        UpdateArchiveStatus();
    }

    private void DisplaySaved()
    {
        if (_picked == null) return;
        var decision = _picked.Decision;
        var shot = _picked.Photos[_reviewStation];
        string status = _picked.CaptureOnly ? "仅存图" : _picked.UnknownMask != 0 ? "未识别" : decision.Ok ? "OK" : "NG";
        ReviewPart.Text = $"P{decision.Part:D9}     {status}" + (_picked.CaptureOnly ? "" :
            _picked.UnknownMask != 0 ? "    ·    未分选" : "    ·    " + decision.Target);
        ReviewPart.Foreground = StateColor(status);
        for (int k = 0; k < _names.Length; k++)
        {
            var button = (Button)ReviewLanes.Children[k];
            var frame = _picked.Photos[k];
            button.Content = $"{_names[k]}    {frame.State}";
            button.Foreground = StateColor(frame.State);
            button.FontWeight = k == _reviewStation ? FontWeights.Bold : FontWeights.Normal;
            button.SetResourceReference(BackgroundProperty, k == _reviewStation ? "AccentSoft" : "Bg");
            button.SetResourceReference(BorderBrushProperty, k == _reviewStation ? "Accent" : "Border");
            button.IsEnabled = true;
        }
        if (shot.Raw == null) _raw = false;
        if (shot.Marked == null) _raw = true;
        Raw.IsEnabled = shot.Raw != null;
        Marked.IsEnabled = shot.Marked != null;
        Raw.SetResourceReference(BackgroundProperty, _raw ? "AccentSoft" : "Bg");
        Marked.SetResourceReference(BackgroundProperty, _raw ? "Bg" : "AccentSoft");
        Raw.SetResourceReference(BorderBrushProperty, _raw ? "Accent" : "Border");
        Marked.SetResourceReference(BorderBrushProperty, _raw ? "Border" : "Accent");
        string path = _raw ? shot.Raw : shot.Marked;
        string detail = shot.Size != null ? $"长 × 宽    {shot.Size.Display}    ·    仅记录" :
            shot.Count.HasValue ? $"{shot.State}    ·    缺陷候选 {shot.Count} 处" : shot.State;
        string kind = path == null ? "未存图" : _raw ? "原图" : "结果图";
        ReviewDetail.Text = $"{_names[_reviewStation]}    帧 {shot.Frame}    ·    {kind}    ·    {detail}";
        ReviewDetail.ToolTip = path;
        ReviewPhoto.Source = null;
        ReviewInfo.Text = "";
        if (path == null)
        {
            Zoom.IsEnabled = false;
            ReviewInfo.Text = "该路按保存选项仅记录结果。";
            return;
        }
        try
        {
            // OnLoad 使切换图片后不占用文件。每次切换都读取保存的原图或实际标注结果。
            using var input = File.OpenRead(path);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = input;
            bitmap.EndInit();
            bitmap.Freeze();
            ReviewPhoto.Source = bitmap;
            Zoom.IsEnabled = true;
        }
        catch (Exception ex)
        {
            Zoom.IsEnabled = false;
            ReviewInfo.Text = "图片读取失败。 " + ex.Message;
        }
    }

    private void OnCopyPrefix(object sender, RoutedEventArgs e)
    {
        if (_reviewPart == 0 || _run.Archive == null) return;
        string stem = _run.Archive.Prefix(_reviewPart);
        try { Clipboard.SetText(stem); CopyPrefix.Content = "已复制前缀"; }
        catch (Exception) { MessageBox.Show(stem, "文件公共前缀"); }
    }

    private void OnPrevious(object sender, RoutedEventArgs e) => Review(_reviewPart - 1, _reviewStation);
    private void OnLater(object sender, RoutedEventArgs e) => Review(_reviewPart + 1, _reviewStation);
    private void OnRaw(object sender, RoutedEventArgs e) { _raw = true; DisplaySaved(); }
    private void OnMarked(object sender, RoutedEventArgs e) { _raw = false; DisplaySaved(); }
    private void OnZoom(object sender, RoutedEventArgs e) => SetZoom(!_zoom);
    private void SetZoom(bool zoom)
    {
        _zoom = zoom;
        ReviewScroll.HorizontalScrollBarVisibility = ReviewScroll.VerticalScrollBarVisibility =
            zoom ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        ReviewPhoto.Stretch = zoom ? System.Windows.Media.Stretch.None : System.Windows.Media.Stretch.Uniform;
        Zoom.Content = zoom ? "适应窗口" : "原始大小";
    }

    private void OnReturn(object sender, RoutedEventArgs e)
    {
        _reviewPart = 0;
        _picked = null;
        ReviewPhoto.Source = null;
        ReviewPanel.Visibility = Visibility.Collapsed;
        Hold.Focus();
    }
}

using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

public partial class Ei400ReplayView : UserControl
{
    private readonly Ei400ReplayRecipe _recipe;
    private readonly Ei400Replay _run;
    private readonly string[] _names;
    private readonly Action _stop;
    private readonly ContentControl[] _cards = new ContentControl[4];
    private readonly WriteableBitmap[] _bitmaps = new WriteableBitmap[5];
    private readonly int[] _faces;
    private string _archivePath;
    private readonly ObservableCollection<Record> _history = new();
    private static readonly SolidColorBrush Green = ColorBrush(87, 224, 176), Red = ColorBrush(255, 133, 133);
    private static readonly SolidColorBrush GreenBg = ColorBrush(21, 66, 64), RedBg = ColorBrush(83, 42, 57);
    private static readonly SolidColorBrush Normal = ColorBrush(56, 85, 117);
    private static readonly SolidColorBrush Gold = ColorBrush(255, 197, 104), GoldBg = ColorBrush(81, 61, 35);
    private static readonly SolidColorBrush Blue = ColorBrush(120, 217, 250), BlueBg = ColorBrush(26, 65, 90);
    private readonly long[] _missing = new long[5];
    private static SolidColorBrush StateColor(string state) => state switch
    {
        "未识别" => Gold, "NG" => Red, "仅存图" or "原图" => Blue, _ => Green
    };
    private static SolidColorBrush ColorBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
    private sealed record Tile(string Name, string Source, string State, string Index, string File, string Timing,
        string Detail, SolidColorBrush Ink, SolidColorBrush Edge, SolidColorBrush Badge, BitmapSource Bitmap,
        long Part, int Station, Cursor Pointer);
    private sealed record Record(string Id, string Outcome, string Outlet, SolidColorBrush Ink, SolidColorBrush[] Colors,
        long Part, int Mask, Cursor Pointer, string Hint);

    internal Ei400ReplayView(Ei400ReplayRecipe recipe, Ei400Replay run, string[] names, Action stop)
    {
        InitializeComponent();
        (_recipe, _run, _names, _stop) = (recipe, run, names, stop);
        InitReview();
        History.ItemsSource = _history;
        bool five = names.Length == 5;
        _faces = five ? [0, 2, 3, 4] : [0, 1, 2, 3];
        if (five)
        {
            StationLabels.Children.Add(new TextBlock { Text = "5", Style = (Style)FindResource("Hint") });
            Headline.Text = "EI400H  ·  五相机分选";
            MeasureRow.Height = new GridLength(.41, GridUnitType.Star);
            MeasurePanel.Visibility = Visibility.Visible;
            MeasureSource.Text = recipe.Lanes[1].Source;
            AlgorithmName.Text = recipe.DemoModel != null ? "ONNX  ·  离线演示模型" : "ONNX  ·  工程模型";
            Reason.Text = "正在加载四路模型…";
        }
        if (run.CaptureOnly)
        {
            Headline.Text = "五路只存图";
            CountTitle.Text = "采图组数";
            GoodMetric.Visibility = NgMetric.Visibility = Marked.Visibility = Visibility.Collapsed;
            OtherTitle.Text = "已存原图";
            Other.Foreground = Blue;
            MeasureTitle.Text = "CCD2   原图";
            AutomationProperties.SetName(MeasureImage, "CCD2 原图");
            MeasureState.Text = "只存原图";
            LengthTitle.Text = "图像宽度 · px";
            WidthTitle.Text = "图像高度 · px";
            OutcomeTitle.Text = "记录";
            OutletTitle.Text = "张数";
            AlgorithmName.Text = "五路原图  ·  PNG";
            Reason.Text = "正在读取本地图片…";
            HistoryTitle.Text = "采图回看";
        }
        for (int i = 0; i < 4; i++)
        {
            var control = new ContentControl
            {
                ContentTemplate = (DataTemplate)FindResource("Camera"),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
                Focusable = false
            };
            Panes.Children.Add(_cards[i] = control);
        }
        SetMode();
    }

    private void SetMode()
    {
        Mode.Text = _run.Paused ? "已暂停  ·  仅本地" : $"本地回放  ·  {_recipe.PerMinute} 件/分";
        Step.IsEnabled = _run.Paused;
        Hold.Content = _run.Paused ? "继续" : "暂停";
    }
    private void OnHold(object sender, RoutedEventArgs e) { _run.Pause(!_run.Paused); SetMode(); }
    private void OnStep(object sender, RoutedEventArgs e) => _run.Next();
    private void OnEnd(object sender, RoutedEventArgs e) => _stop();

    private void OnOpenArchive(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_archivePath) || !Directory.Exists(_archivePath))
                throw new DirectoryNotFoundException("找不到本批次的存图目录。");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_archivePath) { UseShellExecute = true });
        }
        catch (Exception error) { MessageBox.Show(error.Message, "存图目录", MessageBoxButton.OK, MessageBoxImage.Information); }
    }

    private void UpdateImage(int k, ReplayImage frame)
    {
        var image = frame.Preview;
        if (_bitmaps[k]?.PixelWidth != image.Width || _bitmaps[k].PixelHeight != image.Height)
            _bitmaps[k] = new WriteableBitmap(image.Width, image.Height, 96, 96, PixelFormats.Bgr24, null);
        int stride = checked((int)image.Step());
        _bitmaps[k].WritePixels(new Int32Rect(0, 0, image.Width, image.Height), image.Data,
            checked(stride * image.Height), stride);
    }

    // 一批图像只在一次 UI 调用中更新，预览从 Mat 拷贝后立即归还工作线程。
    internal void Present(ReplayBatch batch)
    {
        var d = batch.Result;
        var colors = new SolidColorBrush[_names.Length];
        var pointer = batch.ArchivePath == null ? Cursors.Arrow : Cursors.Hand;
        bool raw = _run.CaptureOnly, unknown = batch.UnknownMask != 0;
        for (int i = 0; i < _faces.Length; i++)
        {
            int k = _faces[i];
            var frame = batch.Images[k];
            UpdateImage(k, frame);
            bool missing = frame.Unrecognized, ng = (d.NgMask & (1 << k)) != 0;
            if (missing) ++_missing[k];
            else if (!raw && !ng) ++_passed[k];
            string state = raw ? "原图" : missing ? "未识别" : ng ? "NG" : "OK";
            colors[k] = StateColor(state);
            var lane = _recipe.Lanes[k];
            string stats = $"OK {_passed[k]}   NG {d.Part - _passed[k] - _missing[k]}   未识别 {_missing[k]}";
            string detail = raw ? $"{frame.Preview.Width} × {frame.Preview.Height} px    PNG" :
                missing ? stats : frame.Provider != null ? $"{frame.Provider} · 缺陷 {frame.Regions}     {stats}" :
                ng ? $"暗区 {frame.Regions} 处   ·   最大 {frame.Largest} px²" : "未见超限暗区";
            _cards[i].Content = new Tile(_names[k], $"图源 {lane.Source}   ·   {(d.Part - 1) % lane.Files.Length + 1} / {lane.Files.Length}",
                state, $"#{d.Part:000000}", frame.Path, $"{frame.CostMs:F1} ms", detail, colors[k],
                missing ? Gold : ng ? Red : Normal, raw ? BlueBg : missing ? GoldBg : ng ? RedBg : GreenBg,
                _bitmaps[k], d.Part, k, pointer);
        }
        if (_names.Length == 5)
        {
            var frame = batch.Images[1];
            UpdateImage(1, frame);
            MeasureImage.Source = _bitmaps[1];
            MeasureImage.ToolTip = frame.Path;
            MeasureImage.Cursor = pointer;
            MeasureTime.Text = $"#{d.Part:000000}    {frame.CostMs:F1} ms";
            colors[1] = frame.Unrecognized ? Gold : Blue;
            MeasureState.Foreground = colors[1];
            if (d.Size is { } size)
            {
                MeasureState.Text = "测量成功  ·  仅记录";
                LengthTitle.Text = $"长度  ·  {size.Unit}";
                WidthTitle.Text = $"宽度  ·  {size.Unit}";
                LengthValue.Text = size.LengthMm?.ToString("F3") ?? size.LengthPx.ToString("F2");
                WidthValue.Text = size.WidthMm?.ToString("F3") ?? size.WidthPx.ToString("F2");
            }
            else
            {
                MeasureState.Text = raw ? "只存原图" : $"未识别  ·  累计 {++_missing[1]}";
                LengthValue.Text = raw ? frame.Preview.Width.ToString() : "—";
                WidthValue.Text = raw ? frame.Preview.Height.ToString() : "—";
            }
        }
        if (!raw) Other.Text = batch.UnknownCount.ToString("N0");
        if (batch.ArchivePath != null)
        {
            _archivePath = batch.ArchivePath;
            OpenArchive.Visibility = Visibility.Visible;
            OpenArchive.ToolTip = _archivePath;
            HistoryTitle.Text = raw ? "采图回看" : "分选回看";
            UpdateArchiveStatus();
        }
        else Saved.Text = "存图已关闭";
        Count.Text = d.Part.ToString("N0");
        Good.Text = batch.Good.ToString("N0");
        Rejected.Text = batch.Rejected.ToString("N0");
        Rate.Text = batch.Rate > 0 ? batch.Rate.ToString("F1") : "—";
        Cost.Text = batch.BatchMs.ToString("F1");
        Piece.Text = $"工件  #{d.Part:000000}";
        OutcomeBox.Background = raw ? BlueBg : unknown ? GoldBg : d.Ok ? GreenBg : RedBg;
        Outcome.Text = raw ? "原图" : unknown ? "未识别" : d.Ok ? "OK" : "NG";
        var ink = StateColor(Outcome.Text);
        Outcome.Foreground = ink;
        Target.Text = raw ? "仅存图" : unknown ? "未分选" : d.Target;
        Reason.Text = raw ? $"P{d.Part:D9}    ·    {_names.Length} 路" :
            unknown ? "未识别工位   " + string.Join("、", Enumerable.Range(0, _names.Length)
                .Where(k => (batch.UnknownMask & (1 << k)) != 0).Select(k => k + 1)) :
            d.Ok ? "四路外观通过" : $"缺陷工位   {d.NgStations}";
        Ack.Text = raw ? "原图" : unknown ? "无收令" : $"已收令  {d.CommandCount:N0}";
        _history.Insert(0, new($"#{d.Part:000000}", Outcome.Text, raw ? $"{_names.Length} 张" : unknown ? "—" : $"{d.Outlet} 号", ink, colors,
            d.Part, unknown ? batch.UnknownMask : d.NgMask, pointer, batch.ArchivePath == null ? null :
            raw ? "点击暂停，查看本件五路原图" : "点击暂停，查看本件原图与结果图"));
        if (_history.Count > 50) _history.RemoveAt(_history.Count - 1);
        Timing.Text = $"累计 {d.Part * batch.Images.Length:N0} 帧   ·   节拍超时 {batch.Overruns}";
    }
}

public partial class MainWindow
{
    private async void OnLocalReplay(object sender, RoutedEventArgs e)
    {
        if (!_vm.CanEdit || ReplayHost.Content != null) return;
        try
        {
            var cameras = _vm.CheckReplay();
            string file = Path.ChangeExtension(_vm.ProjectPath, ".回放.json");
            if (!File.Exists(file))
            {
                var select = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择本地图像回放清单",
                    Filter = "回放清单|*.回放.json|JSON|*.json",
                    InitialDirectory = Path.GetDirectoryName(_vm.ProjectPath)
                };
                if (select.ShowDialog(this) != true) return;
                file = select.FileName;
            }
            var recipe = Ei400ReplayRecipe.Load(file);
            var run = _vm.PrepareReplay(recipe);
            var view = new Ei400ReplayView(recipe, run, cameras, () => _vm.StopCommand.Execute(null));
            ReplayHost.Content = view;
            WorkspaceGrid.Visibility = Visibility.Hidden;
            ReplayHost.Visibility = Visibility.Visible;
            StudioMenu.IsEnabled = false;
            await _vm.PlayImagesAsync(run, view.Present);
        }
        catch (Exception error)
        {
            _vm.Status = "回放未完成：" + error.GetBaseException().Message;
            if (!_isClosed && !_closeWhenStopped)
                MessageBox.Show(this, _vm.Status, "本地图像回放", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            ReplayHost.Visibility = Visibility.Collapsed;
            ReplayHost.Content = null;
            WorkspaceGrid.Visibility = Visibility.Visible;
            StudioMenu.IsEnabled = true;
        }
    }
}

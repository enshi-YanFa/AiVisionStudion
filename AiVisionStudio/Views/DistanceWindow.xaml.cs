using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Services;
using Microsoft.Win32;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;
using Size = OpenCvSharp.Size;
using Window = System.Windows.Window;

namespace AiVisionStudio.Views;

public partial class ParamsWindow
{
    private void OnDistanceGuide(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!FinishRoiBeforeTest()) return;
            Keyboard.ClearFocus();
            var calculator = new DistanceWindow(_vm) { Owner = this };
            calculator.ShowDialog();
            if (calculator.Applied is not double d) return;
            TestStatus.Text = $"有效物距 {d:F3} mm，记得保存工程";
            TestStatus.ToolTip = calculator.Usage.Text;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "反算有效物距", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
}

public partial class DistanceWindow : Window
{
    private sealed record Shot(Size Size, MatType Type, Point2d[] Centers, BitmapSource Preview, string Error);
    private readonly MainViewModel vm;
    private readonly DotPattern pattern;
    private readonly LengthCalibration calibration;
    private readonly string operation;
    private Shot first, second;
    private CancellationTokenSource active;
    private bool closing;
    internal double? Applied { get; private set; }
    internal DistanceEstimate Result { get; private set; }
    private DeviceProfile Camera => (Sources.SelectedItem as ComboBoxItem)?.Tag as DeviceProfile;

    internal DistanceWindow(MainViewModel vm)
    {
        this.vm = vm;
        if (!vm.CanEdit || vm.IsMultiShotProject || vm.IsExecutionPaused || !vm.ApplyParameters())
            throw new InvalidOperationException("请在流程空闲时检查参数，再开始反算。");
        var op = vm.SelectedOperation;
        operation = op.Uuid;
        bool apply = op.Driver == "2D Unit Conversion";
        var config = ParamBag.FromYaml((YamlNode)op.ParametersRaw);
        string[] fixedKeys = apply
            ? ["File", "Height Compensation", "Height Method", "Effective Distance"]
            : ["Columns", "Rows", "Spacing mm", "Diameter mm", "Light Dots", "Effective Distance", "Record Height", "Board Lift", "Board Thickness"];
        if (fixedKeys.Any(k => config.Bindings.ContainsKey(k) || config.Globals.ContainsKey(k)))
            throw new InvalidOperationException("反算需要固定标定板、标定文件和物距参数，请先检查这些参数的绑定。");
        if (apply)
        {
            if (!vm.AllParameterNodes.First(n => n.Name == "Height Compensation").IsVisible)
                throw new InvalidOperationException("校正图沿用上游的高度补偿，请在输出校正图的步骤反算。");
            var file = config.Str("File");
            if (string.IsNullOrWhiteSpace(file))
                throw new InvalidOperationException("请先加载原位单层 .escal 文件，或在“2D生成标定文件”中反算。");
            var dir = string.IsNullOrEmpty(vm.ProjectPath) ? AppContext.BaseDirectory : Path.GetDirectoryName(Path.GetFullPath(vm.ProjectPath));
            calibration = LengthCalibration.Load(Path.GetFullPath(file, dir));
            pattern = new DotPattern(calibration.Columns, calibration.Rows, calibration.SpacingMm, calibration.DiameterMm, config.Bool("Light Dots"));
        }
        else pattern = DotPattern.Read(config);

        InitializeComponent();
        WindowScreenBehavior.Attach(this);
        double? height = apply ? calibration.LiftMm + calibration.ThicknessMm : BoardElevation.Read(config)?.HeightMm;
        if (apply && height == null && !config.Bindings.ContainsKey("Board Height") && !config.Globals.ContainsKey("Board Height") &&
            double.TryParse(config.Str("Board Height"), NumberStyles.Float, CultureInfo.InvariantCulture, out double boardHeight) && boardHeight >= 0)
            height = boardHeight;
        Spec.Text = $"{pattern.Columns} × {pattern.Rows} 圆点　间距 {pattern.Spacing:G} mm　直径 {pattern.Diameter:G} mm";
        FirstHint.Text = height.HasValue ? $"图案面距基准面 {height:G} mm，与原始标定高度一致。" : "图案面与原始标定时等高，板厚不计入新增垫高量。";
        Light.IsChecked = pattern.Light;
        Light.IsEnabled = apply;
        UseButton.Content = apply ? "填入并启用单层估算" : "填入生成参数";
        Usage.Text = apply
            ? height.HasValue ? "仅更新当前步骤，不修改原文件。请核对图案面高度和产品高度，保存工程后复用。"
                : "文件无高度记录。填入后，请在当前步骤设置原位图案面总高度（底面垫高＋板厚，不能填 -1）及产品高度。"
            : "填入后将板放回原位，执行标定并导出单层文件。更换镜头或标定高度后需清零或重算。";
        foreach (var d in vm.ReadDevices().Where(d => d.Enabled && (d.IsAreaCamera ||
            d.Protocol is "USB / DirectShow" or "SDK 适配器" && d.Category == "相机")))
            Sources.Items.Add(new ComboBoxItem { Content = d.Name + " · " + d.Protocol, Tag = d });
        Sources.Items.Add(new ComboBoxItem { Content = "离线原图" });
        Sources.SelectedIndex = 0;
        Closing += (_, e) =>
        {
            if (active == null) return;
            e.Cancel = true;
            closing = true;
            active.Cancel();
        };
    }

    private void SourceChanged(object sender, SelectionChangedEventArgs e) => Reset(sender, e);
    private void Reset(object sender, RoutedEventArgs e)
    {
        first = second = null;
        Refresh();
    }
    private void LiftChanged(object sender, TextChangedEventArgs e)
    {
        if (UseButton != null) Refresh();
    }
    private bool ReadLift(out double lift) => double.TryParse(Lift.Text, NumberStyles.Float,
        CultureInfo.InvariantCulture, out lift) && double.IsFinite(lift) && lift > 0;

    private void Refresh()
    {
        bool idle = active == null;
        bool valid = ReadLift(out var lift);
        string verb = Camera == null ? "导入" : "拍摄";
        FirstButton.Content = verb + "原位图";
        SecondButton.Content = verb + "垫高图";
        FirstButton.IsEnabled = idle && valid;
        SecondButton.IsEnabled = idle && valid && first is { Error: null };
        ResetButton.IsEnabled = Sources.IsEnabled = Lift.IsEnabled = idle;
        Light.IsEnabled = idle && calibration != null;
        FirstImage.Source = first?.Preview;
        SecondImage.Source = second?.Preview;
        FirstEmpty.Visibility = first == null ? Visibility.Visible : Visibility.Collapsed;
        SecondEmpty.Visibility = second == null ? Visibility.Visible : Visibility.Collapsed;
        SecondEmpty.Text = first is { Error: null } ? "保持原位，向镜头垫高后拍摄" : "待原位图识别成功后拍摄";
        SecondHint.Text = valid ? $"向镜头垫高 {lift:G} mm，保持同一块板、同一朝向。" : "输入相对原位新增的垫高量。";
        string Info(Shot shot) => shot == null ? "待识别" : shot.Error != null ? "识别失败，请重拍" :
            $"{shot.Centers.Length} 个圆心 · {shot.Size.Width} × {shot.Size.Height}";
        FirstInfo.Text = Info(first);
        SecondInfo.Text = Info(second);
        Result = null;
        Distance.Text = "—";
        Metrics.Text = "自动识别整板圆心，完成两张后自动计算。";
        Status.Text = !valid ? "请输入大于 0 的新增垫高量，单位 mm。" :
            first == null ? $"第 1 步　{verb}原位图，确保图案完整清晰。" : $"第 2 步　向镜头垫高 {lift:G} mm 后{verb}第二张原图。";
        if (valid && (first?.Error ?? second?.Error) is string error)
            Status.Text = error;
        else if (idle && valid && first != null && second != null)
        {
            try
            {
                var r = DistanceEstimate.Calculate(first.Centers, second.Centers, first.Size, pattern.Columns, pattern.Rows, lift);
                Result = r;
                Distance.Text = r.DistanceMm.ToString("F4", CultureInfo.InvariantCulture);
                FirstInfo.Text += $"\n圆心距 {r.FirstPitchPx:F4} px";
                SecondInfo.Text += $"\n圆心距 {r.SecondPitchPx:F4} px";
                Metrics.Text = $"倍率 {r.Ratio:F7}　横向 {r.HorizontalMm:F3} mm　纵向 {r.VerticalMm:F3} mm\n" +
                    $"横纵差 {r.AxisSpreadPercent:F2}%　跨距增量离散 {r.SpanScatterPercent:F2}%　板中心位移 {r.CenterShiftPx:F2} px";
                Status.Text = string.IsNullOrEmpty(r.Warning) ? "此值为估算结果，请用另一高度的标准件复核。" : r.Warning;
                if (calibration != null)
                    Metrics.Text += $"\n原位圆心距与文件参考值相差 {r.FirstPitchPx / calibration.PitchPx - 1:+0.000%;-0.000%;0.000%}，请核对相机、板型及原位高度。";
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException) { Status.Text = ex.Message; }
        }
        UseButton.IsEnabled = Result != null;
    }

    private async void Take(object sender, RoutedEventArgs e)
    {
        string file = null;
        if (Camera == null)
        {
            var dialog = new OpenFileDialog {
                Title = sender == FirstButton ? "原位标定板原图" : "向镜头垫高后的原图",
                Filter = "原始图像|*.bmp;*.png;*.tif;*.tiff;*.jpg;*.jpeg"
            };
            if (dialog.ShowDialog(this) != true) return;
            file = dialog.FileName;
        }
        await AcquireAsync(sender == FirstButton, file, Camera);
    }

    // Manual acquisition only. Close the camera batch before fitting the dots.
    private async Task<Mat> CaptureAsync(DeviceProfile camera, CancellationToken stop)
    {
        if (calibration?.CameraSource is { Length: > 0 } id && BoardElevation.CameraId(BoardGuideWindow.SourceId(camera)) != id)
            throw new InvalidOperationException("当前相机与标定文件记录不一致，请选择原相机。");
        using var single = CancellationTokenSource.CreateLinkedTokenSource(stop);
        Mat shot = null;
        try
        {
            await vm.PreviewBoardAsync(camera, (frame, _) =>
            {
                shot = frame.Clone();
                single.Cancel();
                return Task.CompletedTask;
            }, single.Token);
            return shot ?? throw new OperationCanceledException();
        }
        catch { shot?.Dispose(); throw; }
    }

    internal async Task AcquireAsync(bool baseline, string file, DeviceProfile camera)
    {
        if (active != null || !ReadLift(out _) || !baseline && first is not { Error: null }) return;
        using var cts = new CancellationTokenSource();
        active = cts;
        if (baseline) first = null;
        second = null;
        Refresh();
        Status.Text = "正在读取原图并定位圆心…";
        string error = null;
        try
        {
            var token = cts.Token;
            var dots = pattern with { Light = Light.IsChecked == true };
            using var image = file == null ? await CaptureAsync(camera, token) :
                await Task.Run(() => Cv2.ImDecode(File.ReadAllBytes(file), ImreadModes.Unchanged), token);
            var shot = await Task.Run(() => Analyze(image, dots, token), token);
            token.ThrowIfCancellationRequested();
            if (baseline) first = shot;
            else second = shot;
        }
        catch (Exception ex)
        {
            error = ex is OperationCanceledException ? "已取消拍摄。" : ex.Message;
        }
        finally
        {
            active = null;
            Refresh();
            if (error != null) Status.Text = error;
            if (closing) _ = Dispatcher.InvokeAsync(Close);
        }
    }

    private Shot Analyze(Mat image, DotPattern dots, CancellationToken token)
    {
        if (image.Empty()) throw new InvalidDataException("图像为空或无法读取。");
        var size = image.Size();
        if (calibration != null && (size.Width != calibration.Width || size.Height != calibration.Height))
            throw new InvalidDataException($"请使用与原标定文件相同分辨率的原图（{calibration.Width} × {calibration.Height}）。");
        if (first != null && (size != first.Size || image.Type() != first.Type))
            throw new InvalidDataException("两张图的尺寸或像素格式不同，请核对相机、分辨率及裁剪设置。");
        Point2d[] points = [];
        string error = null;
        try { points = dots.Detect(image, token); }
        catch (InvalidDataException ex) { error = ex.Message; }
        token.ThrowIfCancellationRequested();
        if (points.Length != dots.Rows * dots.Columns) error ??= "未识别完整圆点阵列，请核对规格、明暗和清晰度。";
        // Mark subpixel detections on a reduced preview only. Never measure this copy.
        double scale = Math.Min(1, 1100d / Math.Max(size.Width, size.Height));
        using var small = new Mat();
        Cv2.Resize(image, small, new Size(), scale, scale, InterpolationFlags.Area);
        using var gray = Img.ToGray8(small);
        using var preview = new Mat();
        Cv2.CvtColor(gray, preview, ColorConversionCodes.GRAY2BGR);
        foreach (var p in points)
        {
            var pt = new OpenCvSharp.Point((int)Math.Round((p.X + .5) * preview.Width / size.Width - .5),
                (int)Math.Round((p.Y + .5) * preview.Height / size.Height - .5));
            Cv2.DrawMarker(preview, pt, new Scalar(40, 215, 255), MarkerTypes.Cross, 13, 2, LineTypes.AntiAlias);
        }
        return new Shot(size, image.Type(), points, ImageView.ToBitmap(preview, out _, out _), error);
    }

    internal void ApplyResult()
    {
        if (Result == null || !vm.CanEdit || vm.SelectedOperation?.Uuid != operation || !vm.ApplyParameters())
            throw new InvalidOperationException("请选择正确的标定步骤，并先完成两张图的反算。");
        void Set(string key, string value) => vm.AllParameterNodes.First(n => n.Name == key).Value = value;
        if (calibration != null)
        {
            Set("Height Compensation", "true");
            Set("Height Method", "单层有效物距估算");
        }
        Set("Effective Distance", Result.DistanceMm.ToString("R", CultureInfo.InvariantCulture));
        if (!vm.ApplyParameters()) throw new InvalidOperationException(vm.Status);
        Applied = Result.DistanceMm;
    }
    private void UseResult(object sender, RoutedEventArgs e)
    {
        try { ApplyResult(); Close(); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
    private void Dismiss(object sender, RoutedEventArgs e) => Close();
}

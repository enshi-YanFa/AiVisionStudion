using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AiVisionStudio.Algorithm.Impl;
using OpenCvSharp;

namespace AiVisionStudio.Views;

public partial class ParamsWindow
{
    private BitmapSource OriginBitmap => OriginImage.Source as BitmapSource;
    private Point2d? _pendingOrigin;

    private void BeginOrigin(object sender, RoutedEventArgs e)
    {
        if (_previewBytes == null || !_modelFile.CanEditValue) return;
        try
        {
            using var canvas = Cv2.ImDecode(_previewBytes, ImreadModes.Color);
            using var valid = TemplateSearch.ReadMask(_previewBytes);
            if (valid != null) TintExcluded(canvas, valid);
            int stride = checked((int)canvas.Step());
            OriginImage.Source = BitmapSource.Create(canvas.Width, canvas.Height, 96, 96, PixelFormats.Bgr24,
                null, canvas.Data, checked(stride * canvas.Height), stride);
            PreviewPane.IsEnabled = false;
            TrainingSettings.IsEnabled = TuneSettings.IsEnabled = false;
            RegionOverview.Visibility = Visibility.Collapsed;
            OriginSave.Content = _modelFrame == null ? "保存原点" : "应用到预览";
            OriginEditor.Visibility = Visibility.Visible;
            MatchInput.IsEnabled = MethodSelector.IsEnabled = SearchSettings.IsEnabled = DisplaySettings.IsEnabled = TestButton.IsEnabled = false;
            SetOrigin(TemplateOrigin.Read(_previewBytes, canvas.Width, canvas.Height) ?? new Point2d(canvas.Width / 2d, canvas.Height / 2d));
        }
        catch (Exception ex) { CancelOrigin(sender, e); TestStatus.Text = ex.Message; }
    }

    private void SetOrigin(Point2d point)
    {
        OriginX.Text = point.X.ToString("0.###");
        OriginY.Text = point.Y.ToString("0.###");
        UpdateOrigin();
    }

    private void ResetOrigin(object sender, RoutedEventArgs e) =>
        SetOrigin(new(OriginBitmap.PixelWidth / 2d, OriginBitmap.PixelHeight / 2d));

    private void OriginChanged(object sender, TextChangedEventArgs e) => UpdateOrigin();
    private void OriginResized(object sender, SizeChangedEventArgs e) => UpdateOrigin();

    private double OriginScale => Math.Min(OriginSurface.ActualWidth / OriginBitmap.PixelWidth,
        OriginSurface.ActualHeight / OriginBitmap.PixelHeight);

    private void UpdateOrigin()
    {
        if (OriginBitmap == null) return;
        int w = OriginBitmap.PixelWidth, h = OriginBitmap.PixelHeight;
        if (!double.TryParse(OriginX.Text, out double x) || !double.TryParse(OriginY.Text, out double y)
            || !(x >= 0 && x < w && y >= 0 && y < h))
        {
            OriginHint.Text = $"坐标范围   0 ≤ X < {w}，0 ≤ Y < {h}";
            OriginSave.IsEnabled = false;
            OriginMark.Visibility = Visibility.Hidden;
            return;
        }
        _pendingOrigin = x == w / 2d && y == h / 2d ? null : new Point2d(x, y);
        OriginHint.Text = (_pendingOrigin == null ? "模板中心" : "自定义原点") + $"    偏移 ({x-w/2d:0.###}, {y-h/2d:0.###}) px";
        OriginSave.IsEnabled = true;
        OriginMark.Visibility = Visibility.Visible;
        Canvas.SetLeft(OriginMark, OriginSurface.ActualWidth / 2 + (x - w / 2d) * OriginScale - 15);
        Canvas.SetTop(OriginMark, OriginSurface.ActualHeight / 2 + (y - h / 2d) * OriginScale - 15);
    }

    private void OriginDown(object sender, MouseButtonEventArgs e)
    {
        if (OriginSurface.CaptureMouse()) OriginMove(sender, e);
    }

    private void OriginMove(object sender, MouseEventArgs e)
    {
        if (!OriginSurface.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed || OriginBitmap == null || OriginScale <= 0) return;
        var pos = e.GetPosition(OriginSurface);
        int w = OriginBitmap.PixelWidth, h = OriginBitmap.PixelHeight;
        double x = (pos.X - OriginSurface.ActualWidth / 2) / OriginScale + w / 2d;
        double y = (pos.Y - OriginSurface.ActualHeight / 2) / OriginScale + h / 2d;
        if (x >= 0 && x < w && y >= 0 && y < h)
            SetOrigin(new(Math.Min(w - .001, Math.Round(x, 3)), Math.Min(h - .001, Math.Round(y, 3))));
    }

    private void OriginUp(object sender, MouseButtonEventArgs e) => OriginSurface.ReleaseMouseCapture();

    private void SaveOrigin(object sender, RoutedEventArgs e)
    {
        if (!OriginSave.IsEnabled) return;
        try
        {
            if (_modelFrame != null)
                _draftOrigin = _pendingOrigin is {} p ? new Point2d(p.X + _draftRect.X, p.Y + _draftRect.Y) : null;
            else StoreTemplate(TemplateOrigin.Write(_previewBytes, _pendingOrigin));
            CancelOrigin(sender, e);
            TestStatus.Text = _modelFrame == null ? "原点已保存，请重新测试" : "原点已应用，确认创建后保存";
        }
        catch (Exception ex) { TestStatus.Text = ex.Message; }
    }

    private void CancelOrigin(object sender, RoutedEventArgs e)
    {
        OriginSurface.ReleaseMouseCapture();
        OriginImage.Source = null;
        OriginEditor.Visibility = Visibility.Collapsed;
        FinishTemplateEdit();
    }
}

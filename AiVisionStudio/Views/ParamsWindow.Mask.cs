using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AiVisionStudio.Algorithm.Impl;
using OpenCvSharp;
using Point = OpenCvSharp.Point;

namespace AiVisionStudio.Views;

public partial class ParamsWindow
{
    private Mat _maskPixels, _maskGray;
    private Point? _lastMaskPoint;

    private static void TintExcluded(Mat canvas, Mat valid)
    {
        using var excluded = new Mat();
        Cv2.BitwiseNot(valid, excluded);
        using var red = new Mat(canvas.Size(), canvas.Type(), new Scalar(50, 48, 245));
        Cv2.AddWeighted(canvas, .38, red, .62, 0, red);
        red.CopyTo(canvas, excluded);
    }

    private void BeginMask(object sender, RoutedEventArgs e)
    {
        if (_previewBytes == null || !_modelFile.CanEditValue) return;
        try
        {
            _maskGray = Cv2.ImDecode(_previewBytes, ImreadModes.Grayscale);
            _maskPixels = TemplateSearch.ReadMask(_previewBytes) ?? new Mat(_maskGray.Size(), MatType.CV_8UC1, Scalar.All(255));
            SetTemplateView(MaskViewport, 1, 0, 0);
            MaskSave.Content = _modelFrame == null ? "保存掩膜" : "应用到预览";
            MaskPaint.IsChecked = MaskPen.IsChecked = true;
            PreviewPane.IsEnabled = false;
            TemplateForm.Visibility = Visibility.Collapsed;
            MaskEditor.Visibility = Visibility.Visible;
            MatchInput.IsEnabled = MethodSelector.IsEnabled = SearchSettings.IsEnabled = DisplaySettings.IsEnabled = TestButton.IsEnabled = false;
            MaskToolChanged(sender, e);
        }
        catch (Exception ex) { CancelMask(sender,e); TestStatus.Text = ex.Message; }
    }

    private void DrawMask()
    {
        using var canvas = new Mat();
        Cv2.CvtColor(_maskGray, canvas, ColorConversionCodes.GRAY2BGR);
        if (_selectionMask != null) Cv2.BitwiseAnd(_maskPixels, _selectionMask, _maskPixels);
        TintExcluded(canvas, _maskPixels);
        DrawMaskPath(canvas, false);
        int stride = checked((int)canvas.Step());
        MaskImage.Source = BitmapSource.Create(canvas.Width, canvas.Height, 96, 96, PixelFormats.Bgr24, null,
            canvas.Data, checked(stride * canvas.Height), stride);
    }

    private readonly List<Point> _maskPath = [];
    private Point? _maskCursor;
    private Scalar MaskValue => Scalar.All(MaskPaint.IsChecked == true ? 0 : 255);

    private void MaskToolChanged(object sender, RoutedEventArgs e) => SelectMaskTool();

    private void SelectMaskTool()
    {
        bool pen = MaskPen.IsChecked == true;
        BrushOptions.Visibility = pen ? Visibility.Visible : Visibility.Collapsed;
        MaskHint.Visibility = pen ? Visibility.Collapsed : Visibility.Visible;
        MaskHint.Text = MaskPolygon.IsChecked == true ? "左键逐点绘制，双击或右键闭合，Esc 取消本次绘制"
            : MaskLasso.IsChecked == true ? "单击画直线，按住拖动画曲线，双击闭合填充，Esc 取消"
            : MaskCircle.IsChecked == true ? "从圆心向外拖动，松开填充圆形"
            : "从一个角拖到对角，松开填充矩形";
        ResetMaskPath();
    }

    private void ResetMaskPath()
    {
        _maskPath.Clear();
        _maskCursor = _lastMaskPoint = null;
        MaskImage.ReleaseMouseCapture();
        if (_maskPixels != null) DrawMask();
    }

    // WPF maps pointer coordinates through the inverse render transform automatically.
    private Point? MaskPosition(MouseEventArgs e, bool clamp)
    {
        var pos = e.GetPosition(MaskImage);
        int w = _maskPixels.Width, h = _maskPixels.Height;
        double scale = Math.Min(MaskImage.ActualWidth / w, MaskImage.ActualHeight / h);
        if (scale <= 0) return null;
        int x = (int)Math.Floor((pos.X - MaskImage.ActualWidth / 2) / scale + w / 2d);
        int y = (int)Math.Floor((pos.Y - MaskImage.ActualHeight / 2) / scale + h / 2d);
        if (!clamp && (x < 0 || y < 0 || x >= w || y >= h)) return null;
        return new Point(Math.Clamp(x, 0, w - 1), Math.Clamp(y, 0, h - 1));
    }

    private void MaskDown(object sender, MouseButtonEventArgs e)
    {
        if (_maskPixels == null || MaskPosition(e, false) is not {} point) return;
        e.Handled = true;
        if (MaskLasso.IsChecked == true)
        {
            if (e.ClickCount == 2 || MaskImage.CaptureMouse()) LassoDown(point, e.ClickCount == 2);
            return;
        }
        if (MaskPolygon.IsChecked == true)
        {
            AddMaskPoint(point);
            if (e.ClickCount >= 2) FinishPolygon();
            else DrawMask();
            return;
        }
        if (!MaskImage.CaptureMouse()) return;
        if (MaskPen.IsChecked == true) StrokeMask(point);
        else { AddMaskPoint(point); DrawMask(); }
    }

    private void LassoDown(Point point, bool finish)
    {
        AddMaskPoint(point);
        if (finish)
        {
            if (_maskPath.Distinct().Take(3).Count() < 3 || Cv2.ContourArea(_maskPath.ToArray()) == 0)
                MaskHint.Text = "请围出一个区域，再双击闭合填充";
            else
            {
                DrawMaskPath(_maskPixels, true);
                SelectMaskTool();
                return;
            }
        }
        DrawMask();
    }

    private void LassoMove(Point point, bool drawing)
    {
        // A hover only previews the next straight segment. Drag samples are permanent vertices.
        if (drawing) AddMaskPoint(point);
        else _maskCursor = point;
        DrawMask();
    }

    private void AddMaskPoint(Point point)
    {
        _maskCursor = point;
        if (_maskPath.Count == 0 || _maskPath[^1] != point) _maskPath.Add(point);
    }

    private void MaskMove(object sender, MouseEventArgs e)
    {
        if (_maskPixels == null) return;
        if (MaskLasso.IsChecked == true && _maskPath.Count > 0 && MaskPosition(e, true) is {} cursor)
        {
            LassoMove(cursor, MaskImage.IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed);
            return;
        }
        if (MaskPolygon.IsChecked == true && _maskPath.Count > 0)
        {
            _maskCursor = MaskPosition(e, true);
            DrawMask();
            return;
        }
        if (!MaskImage.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;
        if (MaskPosition(e, MaskPen.IsChecked != true) is not {} point) { _lastMaskPoint = null; return; }
        if (MaskPen.IsChecked == true) { StrokeMask(point); return; }
        _maskCursor = point;
        DrawMask();
    }

    private void StrokeMask(Point point)
    {
        Cv2.Line(_maskPixels, _lastMaskPoint ?? point, point, MaskValue, (int)MaskBrush.Value);
        _lastMaskPoint = point;
        DrawMask();
    }

    private void DrawMaskPath(Mat canvas, bool fill)
    {
        if (_maskPath.Count == 0 || _maskCursor is not {} end) return;
        var start = _maskPath[0];
        var color = fill ? MaskValue : new Scalar(0, 225, 255);
        int thickness = fill ? -1 : Math.Max(1, canvas.Width / 350);
        if (MaskRect.IsChecked == true) Cv2.Rectangle(canvas, start, end, color, thickness);
        else if (MaskCircle.IsChecked == true)
        {
            double dx = end.X - start.X, dy = end.Y - start.Y;
            Cv2.Circle(canvas, start, (int)Math.Round(Math.Sqrt(dx * dx + dy * dy)), color, thickness);
        }
        else if (fill)
        {
            if (_maskPath.Count >= 3) Cv2.FillPoly(canvas, new[] { _maskPath.ToArray() }, color);
        }
        else
        {
            // Keep the hybrid lasso open until the final double-click.
            bool lasso = MaskLasso.IsChecked == true;
            var outline = _maskPath.Append(end).ToArray();
            Cv2.Polylines(canvas, new[] { outline }, !lasso, color, thickness);
            Cv2.Circle(canvas, start, thickness * 2, color, -1);
        }
    }

    private void MaskFinish(object sender, MouseButtonEventArgs e)
    {
        if (MaskPolygon.IsChecked != true) return;
        e.Handled = true;
        FinishPolygon();
    }

    private void FinishPolygon()
    {
        if (MaskPolygon.IsChecked != true || _maskPath.Count == 0) return;
        if (_maskPath.Distinct().Take(3).Count() < 3)
        {
            MaskHint.Text = "至少选择三个不同的点，再双击或右键闭合";
            return;
        }
        DrawMaskPath(_maskPixels, true);
        ResetMaskPath();
    }

    private void MaskUp(object sender, MouseButtonEventArgs e)
    {
        if (!MaskImage.IsMouseCaptured) return;
        if (_maskPath.Count > 0 && MaskPosition(e, true) is {} point)
        {
            if (MaskLasso.IsChecked == true) LassoMove(point, true);
            else
            {
                AddMaskPoint(point);
                DrawMaskPath(_maskPixels, true);
            }
        }
        MaskImage.ReleaseMouseCapture();
    }

    private void MaskLost(object sender, MouseEventArgs e)
    {
        _lastMaskPoint = null;
        if (_maskPath.Count > 0 && MaskLasso.IsChecked != true) ResetMaskPath();
    }

    private void ClearMask(object sender, RoutedEventArgs e)
    {
        _maskPixels.SetTo(Scalar.All(255));
        ResetMaskPath();
    }

    private static byte[] EncodeTemplate(Mat gray, Mat mask, Point2d? origin, Point2d? cropOffset)
    {
        byte[] bytes;
        if (mask == null || Cv2.CountNonZero(mask) == mask.Total())
            Cv2.ImEncode(".bmp", gray, out bytes);
        else
        {
            using var packed = new Mat();
            Cv2.Merge(new[] { gray, gray, gray, mask }, packed);
            Cv2.ImEncode(".png", packed, out bytes);
        }
        return TemplateOrigin.Write(TemplateOrigin.WithCropOffset(bytes, cropOffset), origin);
    }

    private void SaveMask(object sender, RoutedEventArgs e)
    {
        try
        {
            if (MaskLasso.IsChecked == true && _maskPath.Count > 0)
            {
                MaskHint.Text = "请先双击闭合套索，或按 Esc 取消本次绘制";
                return;
            }
            FinishPolygon();
            if (_maskPath.Count > 0) return;
            Cv2.MeanStdDev(_maskGray, out _, out var deviation, _maskPixels);
            if (deviation.Val0 < 1e-6) throw new ArgumentException("请保留有灰度变化的区域");
            if (ShapeSelected)
            {
                int Read(string key) => int.Parse(_featureFields.Single(f => f.Name == key).Value);
                var paths = TemplateSearch.Contours(_maskGray, Read("Edge Threshold"), Read("Min Contour Length"),
                    _featureFields.Single(f => f.Name == "Silhouette Only").BoolValue, Read("Edge Low"), OutlineMode);
                if (TemplateSearch.ClipPaths(paths, _maskPixels).SelectMany(c => c).Distinct().Take(4).Count() < 4)
                    throw new ArgumentException("掩膜后轮廓不足，请擦除部分掩膜");
            }
            if (_modelFrame != null)
            {
                _draftMask ??= new Mat(_modelFrame.Size(), MatType.CV_8UC1, Scalar.All(255));
                using var target = new Mat(_draftMask, _draftRect);
                _maskPixels.CopyTo(target, _selectionMask);
            }
            else StoreTemplate(EncodeTemplate(_maskGray, _maskPixels,
                TemplateOrigin.Read(_previewBytes, _maskGray.Width, _maskGray.Height),
                TemplateOrigin.ReadCropOffset(_previewBytes)));
            CancelMask(sender,e);
            TestStatus.Text = _modelFrame == null ? "掩膜已保存，请重新测试" : "掩膜已应用，确认创建后保存";
        }
        catch (Exception ex) { TestStatus.Text = ex.Message; }
    }

    private void ReleaseMask()
    {
        MaskViewport.ReleaseMouseCapture();
        MaskImage.ReleaseMouseCapture();
        _maskPath.Clear();
        _maskCursor = null;
        MaskImage.Source = null;
        _maskGray?.Dispose();
        _maskPixels?.Dispose();
        _maskGray = _maskPixels = null;
        _lastMaskPoint = null;
    }

    private void CancelMask(object sender, RoutedEventArgs e)
    {
        ReleaseMask();
        MaskEditor.Visibility = Visibility.Collapsed;
        FinishTemplateEdit();
    }
}

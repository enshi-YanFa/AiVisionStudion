using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace AiVisionStudio.Views;

public partial class ParamsWindow
{
    private Point? _templatePan;

    private MatrixTransform ViewTransform(FrameworkElement view) =>
        view == ModelViewport ? ModelTransform : MaskTransform;

    private void SetTemplateView(FrameworkElement view, double zoom, double x, double y)
    {
        var image = view == ModelViewport ? ModelThumbnail : MaskImage;
        double w = view.ActualWidth, h = view.ActualHeight;
        double maxX = w * (zoom - 1) / 2, maxY = h * (zoom - 1) / 2;
        // Keep an edge visible even when the fitted image has large empty margins.
        if (image.Source is { Width: > 0, Height: > 0 } source)
        {
            double fit = Math.Min(w / source.Width, h / source.Height);
            maxX = Math.Min(maxX, w / 2 + fit * source.Width * zoom * .4);
            maxY = Math.Min(maxY, h / 2 + fit * source.Height * zoom * .4);
        }
        ViewTransform(view).Matrix = new Matrix(zoom, 0, 0, zoom,
            Math.Clamp(x, -maxX, maxX), Math.Clamp(y, -maxY, maxY));
        if (view == ModelViewport)
        {
            ModelFit.Content = $"{zoom * 100:0}% · 复位";
            ModelFit.Visibility = zoom > 1 ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            MaskZoomLabel.Text = $"{zoom * 100:0}%";
            MaskFit.IsEnabled = zoom > 1;
        }
    }

    private void ResetModelView() => SetTemplateView(ModelViewport, 1, 0, 0);
    private void FitModel(object sender, RoutedEventArgs e) => ResetModelView();
    private void FitMask(object sender, RoutedEventArgs e) => SetTemplateView(MaskViewport, 1, 0, 0);

    private void TemplateZoomResized(object sender, SizeChangedEventArgs e)
    {
        var view = (FrameworkElement)sender;
        if (e.PreviousSize.Width <= 0 || e.PreviousSize.Height <= 0 || e.NewSize.Width <= 0 || e.NewSize.Height <= 0) return;
        var m = ViewTransform(view).Matrix;
        if (m.M11 > 1)
            SetTemplateView(view, m.M11, m.OffsetX * e.NewSize.Width / e.PreviousSize.Width,
                m.OffsetY * e.NewSize.Height / e.PreviousSize.Height);
    }

    private void TemplateWheel(object sender, MouseWheelEventArgs e)
    {
        var view = (FrameworkElement)sender;
        if ((view == ModelViewport ? ModelThumbnail : MaskImage).Source == null) return;
        e.Handled = true;
        if (_templatePan == null) ZoomTemplateAt(view, e.GetPosition(view), e.Delta);
    }

    private void ZoomTemplateAt(FrameworkElement view, Point pointer, int delta)
    {
        var m = ViewTransform(view).Matrix;
        double zoom = Math.Clamp(m.M11 * Math.Pow(1.2, delta / 120d), 1, 16);
        if (zoom < 1.000001) zoom = 1;
        double ratio = zoom / m.M11;
        double x = pointer.X - view.ActualWidth / 2;
        double y = pointer.Y - view.ActualHeight / 2;
        SetTemplateView(view, zoom, x + (m.OffsetX - x) * ratio, y + (m.OffsetY - y) * ratio);
    }

    private void TemplatePanStart(object sender, MouseButtonEventArgs e)
    {
        var view = (FrameworkElement)sender;
        if (e.ChangedButton != MouseButton.Middle || MaskImage.IsMouseCaptured ||
            ViewTransform(view).Matrix.M11 <= 1 || !view.CaptureMouse()) return;
        _templatePan = e.GetPosition(view);
        view.Cursor = Cursors.Hand;
        e.Handled = true;
    }

    private void TemplatePanMove(object sender, MouseEventArgs e)
    {
        var view = (FrameworkElement)sender;
        if (!view.IsMouseCaptured || _templatePan is not {} previous) return;
        var current = e.GetPosition(view);
        var m = ViewTransform(view).Matrix;
        SetTemplateView(view, m.M11, m.OffsetX + current.X - previous.X, m.OffsetY + current.Y - previous.Y);
        _templatePan = current;
        e.Handled = true;
    }

    private void TemplatePanEnd(object sender, MouseButtonEventArgs e)
    {
        if (_templatePan == null || e.ChangedButton != MouseButton.Middle) return;
        ((FrameworkElement)sender).ReleaseMouseCapture();
        e.Handled = true;
    }

    private void TemplatePanLost(object sender, MouseEventArgs e)
    {
        var view = (FrameworkElement)sender;
        if (view.IsMouseCaptured) return;
        _templatePan = null;
        view.Cursor = null;
    }
}

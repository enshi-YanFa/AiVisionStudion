using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

public partial class ImageView : UserControl
{
    private bool _dragging;
    private Point _dragOrigin;
    private Matrix _dragMatrix;
    private BitmapSource _bitmap;
    private bool _userMoved;


    private PixelBoundaryAdorner _pixelBoundaryAdorner;
    private AdornerLayer _pixelBoundaryLayer;
    private BitmapScalingMode? _lastPixelScalingMode;
    /// <summary>
    /// 显示网格
    /// </summary>
    public bool PixelGridEnabled { get; private set; } = false;
    public bool PixelSharpEnabled { get; private set; } = true;

    /// <summary>仅修改显示预览，不会修改 _rawImage、算法输入或导出原图。</summary>
    public enum PixelMaskPreviewMode
    {
        Original, Binary, BinaryInverted
    }
    public PixelMaskPreviewMode MaskPreviewMode { get; private set; } = PixelMaskPreviewMode.Original;
    public byte MaskPreviewThreshold { get; private set; } = 128;
    /// <summary>
    /// 构造页面
    /// </summary>
    public ImageView()
    {
        InitializeComponent();
        Native2D.ImageTransform = Mat;
        Geometry2D.ImageTransform = Mat;
        Cloud3D.ZDisplayScaleChanged += UpdateDepthScaleBar;
        BuildViewTools();
        InitializePixelBoundaryViewer();
        Cloud3D.ContextClick += ShowCloudSaveMenu;

        MouseWheel += OnWheel;
        MouseLeftButtonDown += OnDown;
        MouseLeftButtonUp += OnUp;
        MouseRightButtonDown += OnRightPanDown;
        MouseRightButtonUp += OnUp;
        PreviewKeyDown += (_, e) => { if (!e.Handled && HandleGeometryKey(e.Key)) e.Handled = true; };
        MouseLeave += (_, _) => UpdatePixelInformation(null);
        MouseMove += OnMove;
        LostMouseCapture += (_, _) => { _dragging = false; OnGeometryCaptureLost(); };
        MouseDoubleClick += (_, e) =>
        {
            if (_bitmap != null && !IsDrawingGeometry)
                Fit();
            else if (IsDrawingGeometry)
            {
                if (_drawingKind == "polygon2d" && e.ChangedButton == MouseButton.Left)
                    FinishGeometryDraw();
                e.Handled = true;
            }
        };

        Host.SizeChanged += (_, _) =>
        {
            if (_bitmap != null && !_userMoved && Cloud3D.Visibility != Visibility.Visible)
                Fit();
        };
    }

    public bool HasImage => _bitmap != null;
    public bool HasCloud => Cloud3D.Visibility == Visibility.Visible && Cloud3D.HasCloud;
    public bool HasProfile => Profile.Visibility == Visibility.Visible && Profile.HasProfile;
    public int ViewIndex
    {
        get; set;
    }
    internal void SetViewportResults(IReadOnlyList<PageResult> results)
    {
        if (!ReferenceEquals(ViewportResultsPanel.ItemsSource, results))
            ViewportResultsPanel.ItemsSource = results;
    }

    public string OverlayText
    {
        get => TextOverlay.Text; set => TextOverlay.Text = value ?? "";
    }

    private void SetSource(BitmapSource bs)
    {
        // Hidden renderers must not retain a preceding multi-million-point scan.
        if (Cloud3D.HasCloud || Cloud3D.Visibility == Visibility.Visible)
        {
            Cloud3D.Reset();
            _rotateTimer?.Stop();
        }
        if (Profile.HasProfile)
        {
            Profile.Show(null);
            Profile.SetOverlays(null);
        }
        // The canvas arranges the full source image before applying the view transform;
        // a Grid would clip the unscaled image to its layout slot in a narrow viewport.
        Img.Stretch = Stretch.Fill;
        Img.HorizontalAlignment = HorizontalAlignment.Left;
        Img.VerticalAlignment = VerticalAlignment.Top;
        Img.Source = bs;
        Img.Width = bs.PixelWidth;
        Img.Height = bs.PixelHeight;
        Img.Visibility = Visibility.Visible;
        Cloud3D.Visibility = Visibility.Collapsed;
        Profile.Visibility = Visibility.Collapsed;
        Native2D.Visibility = Visibility.Visible;
        Native2D.SetOverlays(null, bs.PixelWidth, bs.PixelHeight);
        Img.InvalidateMeasure();
        Img.InvalidateVisual();
        UpdatePixelBitmapScaling();
        _pixelBoundaryAdorner?.InvalidateVisual();
    }

    public void Load(string path)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            _bitmap = bmp;
            _rawImage?.Dispose();
            _rawImage = null;
            // Keep original samples for the cursor readout (including 16-bit TIFF).
            try
            {
                _rawImage = OpenCvSharp.Cv2.ImRead(path, OpenCvSharp.ImreadModes.Unchanged);
                if (_rawImage.Empty())
                {
                    _rawImage.Dispose();
                    _rawImage = null;
                }
            }
            catch { _rawImage?.Dispose(); _rawImage = null; }
            _resultOverlays = Array.Empty<NativeOverlay3D>();
            MeasurementEnabled = false;
            SetSource(bmp);
            ApplyMaskPreviewToDisplay();
            Placeholder.Visibility = Visibility.Collapsed;
            InfoBar.Visibility = Visibility.Visible;
            InfoText.Text = $"{Path.GetFileName(path)}   {bmp.PixelWidth} x {bmp.PixelHeight}   {bmp.Format}";
            SetSourceLabel(Path.GetFileName(path));
            _userMoved = false;
            Fit();
            UpdateViewTools();
        }
        catch (Exception ex)
        {
            Clear();
            Placeholder.Text = "无法加载图像：" + ex.Message;
            Placeholder.Visibility = Visibility.Visible;
        }
    }

    public void ShowMat(OpenCvSharp.Mat mat)
        => ShowMat(mat, fromHmiSnapshot: false);

    // 运行看板已经从算法池深拷贝。单独持有 OpenCV 引用，在桥接层换帧后仍可缩放和取色。
    internal void ShowMat(OpenCvSharp.Mat mat, bool fromHmiSnapshot)
    {
        if (mat == null || mat.Empty())
        {
            Clear();
            return;
        }
        try
        {
            var sameSize = _bitmap?.PixelWidth == mat.Width && _bitmap?.PixelHeight == mat.Height;
            var next = fromHmiSnapshot
                ? new OpenCvSharp.Mat(mat, new OpenCvSharp.Rect(0, 0, mat.Width, mat.Height))
                : mat.Clone();
            _rawImage?.Dispose();
            _rawImage = next;
            RenderImage();
            ApplyMaskPreviewToDisplay();
            var w = mat.Width;
            var h = mat.Height;
            Placeholder.Visibility = Visibility.Collapsed;
            InfoBar.Visibility = Visibility.Visible;
            UpdatePixelInformation(null);
            if (!sameSize)
            {
                _userMoved = false;
                Fit();
            }
            ApplyImageOverlays();
            UpdateViewTools();
        }
        catch (Exception ex)
        {
            Clear();
            Placeholder.Text = "显示失败：" + ex.Message;
            Placeholder.Visibility = Visibility.Visible;
        }
    }

    /// <summary>显示 3D 点云（含文字标注/包围盒），替代原版的 3D 视图。</summary>
    public void ShowCloud(PointCloud cloud, IEnumerable<Text3D> texts = null, IEnumerable<Box3> boxes = null)
        => ShowCloud(cloud, texts, boxes, null);

    internal void ShowCloud(PointCloud cloud, IEnumerable<Text3D> texts, IEnumerable<Box3> boxes, PointCloud frameSource,
        bool fromHmiSnapshot = false)
    {
        if (cloud == null || cloud.Count == 0)
        {
            Clear();
            return;
        }
        CancelGeometryDraw();
        MeasurementEnabled = false;
        _bitmap = null;
        _rawImage?.Dispose();
        _rawImage = null;
        OverlayText = "";
        Img.Source = null;
        Img.Visibility = Visibility.Collapsed;
        Cloud3D.Visibility = Visibility.Visible;
        if (Profile.HasProfile)
        {
            Profile.Show(null);
            Profile.SetOverlays(null);
        }
        Profile.Visibility = Visibility.Collapsed;
        Native2D.Visibility = Visibility.Collapsed;
        if (fromHmiSnapshot) Cloud3D.Show(cloud, texts, boxes);
        else Cloud3D.ShowSnapshot(cloud, texts, boxes, frameSource);
        Placeholder.Visibility = Visibility.Collapsed;
        InfoBar.Visibility = Visibility.Collapsed;
        string gestures = Cloud3D.IsFixedTopView ? FixedTopGestures : "左键旋转 / 右键平移 / 滚轮缩放";
        InfoText.Text = $"点云 {cloud.Count:N0} 点  ({gestures})";
        UpdateViewTools();
        _pixelBoundaryAdorner?.InvalidateVisual();
    }

    public void SetCloudOverlays(IEnumerable<Text3D> texts, IEnumerable<Box3> boxes = null)
        => Cloud3D.SetOverlays(texts, boxes);

    public void ShowProfile(ProfileData profile)
    {
        if (profile?.Count is null or 0)
        {
            Clear();
            return;
        }
        CancelGeometryDraw();
        MeasurementEnabled = false;
        _bitmap = null;
        Img.Source = null;
        Img.Visibility = Visibility.Collapsed;
        _rawImage?.Dispose();
        _rawImage = null;
        if (Cloud3D.HasCloud || Cloud3D.Visibility == Visibility.Visible)
        {
            Cloud3D.Reset();
            _rotateTimer?.Stop();
        }
        Cloud3D.Visibility = Visibility.Collapsed;
        Native2D.Visibility = Visibility.Collapsed;
        Profile.Visibility = Visibility.Visible;
        Profile.Show(profile.Clone());
        Placeholder.Visibility = Visibility.Collapsed;
        InfoBar.Visibility = Visibility.Collapsed;
        OverlayText = "";
        UpdateViewTools();
        _pixelBoundaryAdorner?.InvalidateVisual();
    }

    public CloudView3D.CameraState CaptureCloudCamera() => Cloud3D.CaptureCamera();
    internal void SetCloudZDisplayScale(double scale) => Cloud3D.ZDisplayScale = scale;
    internal void SetInitialCloudView(string view)
    {
        SetFixedCloudNavigation(view == "FixedTop");
        if (view != "FixedTop") Cloud3D.SetView(view);
    }

    internal void SetFixedCloudNavigation(bool fixedTop)
    {
        if (fixedTop == Cloud3D.IsFixedTopView) return;
        if (fixedTop)
        {
            _rotateTimer?.Stop();
            Cloud3D.SetInteractiveRendering(false);
        }
        Cloud3D.SetFixedTopView(fixedTop);
        UpdateViewTools();
    }
    public void RestoreCloudCamera(CloudView3D.CameraState state) => Cloud3D.RestoreCamera(state);


    public void SetNativeOverlays(IEnumerable<NativeOverlay3D> overlays)
    {
        var list = overlays?.ToArray() ?? Array.Empty<NativeOverlay3D>();
        _resultOverlays = list;
        Cloud3D.SetNativeOverlays(HasImage || HasProfile ? null : list);
        ApplyImageOverlays();
        Profile.SetOverlays(HasProfile ? list : null);
    }

    public void Clear()
    {
        CancelGeometryDraw();
        _sourceLabel = "";
        _dragging = false;
        _userMoved = false;
        ReleaseMouseCapture();
        _bitmap = null;
        _rawImage?.Dispose();
        _rawImage = null;
        _resultOverlays = Array.Empty<NativeOverlay3D>();
        _rotateTimer?.Stop();
        MeasurementEnabled = false;
        OverlayText = "";
        Img.Source = null;
        Img.Visibility = Visibility.Visible;
        Cloud3D.Visibility = Visibility.Visible;
        Cloud3D.Reset();
        Profile.Visibility = Visibility.Collapsed;
        Profile.Show(null);
        Profile.SetOverlays(null);
        Cloud3D.SetNativeOverlays(null);
        Native2D.SetOverlays(null, 0, 0);
        Placeholder.Text = "";
        Placeholder.Visibility = Visibility.Visible;
        InfoBar.Visibility = Visibility.Collapsed;
        Mat.Matrix = Matrix.Identity;
        UpdateViewTools();
        _pixelBoundaryAdorner?.InvalidateVisual();
    }

    internal void LinkViewport(ImageView other, Func<bool> enabled = null)
    {
        Mat.Changed += (_, _) =>
        {
            if (enabled?.Invoke() == false || other.Mat.Matrix == Mat.Matrix) return;
            other._userMoved = true;
            other.Mat.Matrix = Mat.Matrix;
        };
    }

    internal void ActualPixels()
    {
        if (_bitmap == null) return;
        var dpi = VisualTreeHelper.GetDpi(Host);
        var matrix = Mat.Matrix;
        matrix.ScaleAt(1 / (dpi.DpiScaleX * matrix.M11), 1 / (dpi.DpiScaleY * matrix.M22),
            Host.ActualWidth / 2, Host.ActualHeight / 2);
        _userMoved = true;
        Mat.Matrix = matrix;
    }

    public void FitView()
    {
        if (Cloud3D.Visibility == Visibility.Visible)
            Cloud3D.ResetView();
        else if (HasProfile)
            Profile.Fit();
        else
            Fit();
    }

    public BitmapSource RenderResultBitmap()
    {
        BitmapSource source = _bitmap;
        if (source != null && ResultsVisible && _resultOverlays.Length > 0)
        {
            source = CompositeResultOverlays(source, _resultOverlays);
        }
        if (source == null && (HasCloud || HasProfile))
        {
            FrameworkElement visual = ResultsVisible && ViewportResultsPanel.HasItems ? Host : HasProfile ? Profile : Cloud3D;
            source = CaptureSurface(visual);
        }
        if (source == null)
            throw new InvalidOperationException("当前视图没有图像");
        return source;
    }
    internal static NativeOverlay2D LayoutResultOverlay(IReadOnlyList<NativeOverlay3D> overlays, Size original, Size output)
    {
        var overlay = new NativeOverlay2D
        {
            ImageTransform = new MatrixTransform(output.Width / original.Width, 0, 0, output.Height / original.Height, 0, 0)
        };
        overlay.SetOverlays(overlays, original.Width, original.Height);
        overlay.Measure(output);
        overlay.Arrange(new Rect(output));
        return overlay;
    }

    internal static BitmapSource CompositeResultOverlays(BitmapSource source, IReadOnlyList<NativeOverlay3D> overlays,
        ProductionImageCaption caption = null, Size? originalSize = null)
    {
        var width = source.PixelWidth;
        var height = source.PixelHeight;
        var size = new Size(width, height);
        var original = originalSize ?? size;
        var bounds = new Rect(size);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(source, bounds);
            if (overlays.Count > 0)
            {
                var overlay = LayoutResultOverlay(overlays, original, size);
                if (original == size) dc.DrawRectangle(new VisualBrush(overlay), null, bounds);
                else dc.DrawDrawing(VisualTreeHelper.GetDrawing(overlay));
            }
            if (original != size) dc.PushTransform(new ScaleTransform(size.Width / original.Width, size.Height / original.Height));
            caption?.Draw(dc, original);
            if (original != size) dc.Pop();
        }
        var result = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        result.Render(visual);
        return result;
    }

    public void SavePng(string path)
    {
        var source = RenderResultBitmap();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var output = File.Create(path);
        encoder.Save(output);
    }

    public void Fit()
    {
        if (_bitmap == null)
            return;
        var vw = Host.ActualWidth;
        var vh = Host.ActualHeight;
        if (vw <= 1 || vh <= 1)
            return;
        var s = Math.Min(vw / _bitmap.PixelWidth, vh / _bitmap.PixelHeight) * 0.96;
        var m = Matrix.Identity;
        m.Scale(s, s);
        m.Translate((vw - _bitmap.PixelWidth * s) / 2, (vh - _bitmap.PixelHeight * s) / 2);
        Mat.Matrix = m;
        _userMoved = false;
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (_bitmap == null)
            return;
        var currentScale = Math.Abs(Mat.Matrix.M11);
        var targetScale = Math.Clamp(currentScale * (e.Delta > 0 ? 1.15 : 1 / 1.15), 0.001, 1000);
        var k = targetScale / currentScale;
        var pos = e.GetPosition(Host);
        var m = Mat.Matrix;
        m.ScaleAt(k, k, pos.X, pos.Y);
        Mat.Matrix = m;
        _userMoved = true;
        RefreshGeometryHandles();
        e.Handled = true;
    }

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        if (_bitmap == null)
            return;
        if (OnGeometryDown(e))
            return;
        if (MeasurementEnabled)
        {
            var inverse = Mat.Matrix;
            if (!inverse.HasInverse)
                return;
            inverse.Invert();
            MeasureImageAt(inverse.Transform(e.GetPosition(Host)));
            e.Handled = true;
            return;
        }
        _dragOrigin = e.GetPosition(Host);
        _panButton = MouseButton.Left;
        _dragging = true;
        _dragMatrix = Mat.Matrix;
        CaptureMouse();
    }

    private void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (OnGeometryUp(e))
            return;
        _dragging = false;
        ReleaseMouseCapture();
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (TryImagePoint(e.GetPosition(Host), out var image))
            UpdatePixelInformation(image);
        else
            UpdatePixelInformation(null);
        if (OnGeometryMove(e))
            return;
        if (!_dragging)
            return;
        if ((_panButton == MouseButton.Left ? e.LeftButton : e.RightButton) != MouseButtonState.Pressed)
        {
            _dragging = false;
            ReleaseMouseCapture();
            return;
        }
        PanImage(_dragMatrix, e.GetPosition(Host) - _dragOrigin);
    }

    internal void PanImage(System.Windows.Media.Matrix origin, Vector offset)
    {
        origin.Translate(offset.X, offset.Y);
        Mat.Matrix = origin;
        _userMoved = true;
    }

    internal static BitmapSource ToBitmap(OpenCvSharp.Mat mat, out int w, out int h)
    {
        var src = mat;
        using var normalized = new OpenCvSharp.Mat();
        using var bgr = new OpenCvSharp.Mat();
        // WPF Bgr24 requires 8-bit channels. Convert depth before expanding a
        // 16-bit grayscale image, otherwise its samples get interpreted as bytes.
        if (src.Depth() != OpenCvSharp.MatType.CV_8U)
        {
            OpenCvSharp.Cv2.Normalize(src, normalized, 0, 255,
                OpenCvSharp.NormTypes.MinMax, OpenCvSharp.MatType.CV_8U);
            src = normalized;
        }
        if (src.Channels() == 4)
        {
            OpenCvSharp.Cv2.CvtColor(src, bgr, OpenCvSharp.ColorConversionCodes.BGRA2BGR);
        }
        else if (src.Channels() is not (1 or 3))
            throw new NotSupportedException($"不支持显示 {src.Channels()} 通道图像");
        var use = bgr.Empty() ? src : bgr;
        w = use.Width;
        h = use.Height;
        var format = use.Channels() == 1 ? PixelFormats.Gray8 : PixelFormats.Bgr24;
        int stride = checked(w * use.Channels());
        BitmapSource bs;
        if (use.IsContinuous())
        {
            // BitmapSource owns a copy. Avoid the additional full-frame managed byte[]
            // that previously landed on the large-object heap for every refresh.
            bs = BitmapSource.Create(w, h, 96, 96, format, null, use.Data, checked(stride * h), stride);
        }
        else
        {
            var bytes = new byte[checked(stride * h)];
            // An OpenCV ROI can have padding between rows; copy only its own pixels.
            for (var row = 0; row < h; row++)
                System.Runtime.InteropServices.Marshal.Copy(use.Ptr(row), bytes, row * stride, stride);
            bs = BitmapSource.Create(w, h, 96, 96, format, null, bytes, stride);
        }
        bs.Freeze();
        return bs;
    }


    private void InitializePixelBoundaryViewer()
    {
        Focusable = true;
        PreviewMouseDown += (_, _) => Focus();
        Img.SnapsToDevicePixels = true;
        RenderOptions.SetEdgeMode(Img, EdgeMode.Aliased);
        UpdatePixelBitmapScaling();

        // Mat 同时控制图像、ROI、检测结果的缩放：这里只监听，绝不改变现有变换。
        Mat.Changed += (_, _) =>
        {
            UpdatePixelBitmapScaling();
            _pixelBoundaryAdorner?.InvalidateVisual();
        };

        Loaded += (_, _) => AttachPixelBoundaryAdorner();
        Unloaded += (_, _) => DetachPixelBoundaryAdorner();
        Host.SizeChanged += (_, _) => _pixelBoundaryAdorner?.InvalidateVisual();
        PreviewKeyDown += OnPixelViewerKeyDown;
    }

    /// <summary>
    /// 高倍率和 1:1 使用最近邻，显示真实像素；缩小时采用高质量缩放，减少摩尔纹。
    /// 设置 false 则任何倍率都使用平滑显示。
    /// </summary>
    public void SetPixelSharpEnabled(bool enabled)
    {
        PixelSharpEnabled = enabled;
        _lastPixelScalingMode = null;
        UpdatePixelBitmapScaling();
    }

    public void SetPixelGridEnabled(bool enabled)
    {
        PixelGridEnabled = enabled;
        _pixelBoundaryAdorner?.InvalidateVisual();
    }

    /// <summary>
    /// Binary / BinaryInverted 只更换 Img.Source 所显示的 BitmapSource；
    /// _rawImage、_bitmap、叠加层及算法输入都保持原样。
    /// </summary>
    public void SetMaskPreviewMode(PixelMaskPreviewMode mode, byte threshold = 128)
    {
        MaskPreviewMode = mode;
        MaskPreviewThreshold = threshold;
        ApplyMaskPreviewToDisplay();
    }

    private void UpdatePixelBitmapScaling()
    {
        double zoom = Math.Abs(Mat.Matrix.M11);
        var mode = PixelSharpEnabled && zoom >= 1.0
            ? BitmapScalingMode.NearestNeighbor
            : BitmapScalingMode.HighQuality;

        if (_lastPixelScalingMode == mode)
            return;
        RenderOptions.SetBitmapScalingMode(Img, mode);
        _lastPixelScalingMode = mode;
    }

    private void ApplyMaskPreviewToDisplay()
    {
        if (_bitmap == null)
            return;
        if (MaskPreviewMode == PixelMaskPreviewMode.Original || _rawImage == null || _rawImage.Empty())
        {
            Img.Source = _bitmap;
            return;
        }

        try
        {
            using var normalized = new OpenCvSharp.Mat();
            using var gray = new OpenCvSharp.Mat();
            using var binary = new OpenCvSharp.Mat();
            OpenCvSharp.Mat src = _rawImage;

            if (src.Depth() != OpenCvSharp.MatType.CV_8U)
            {
                OpenCvSharp.Cv2.Normalize(src, normalized, 0, 255,
                    OpenCvSharp.NormTypes.MinMax, OpenCvSharp.MatType.CV_8U);
                src = normalized;
            }

            if (src.Channels() == 3)
            {
                OpenCvSharp.Cv2.CvtColor(src, gray, OpenCvSharp.ColorConversionCodes.BGR2GRAY);
                src = gray;
            }
            else if (src.Channels() == 4)
            {
                OpenCvSharp.Cv2.CvtColor(src, gray, OpenCvSharp.ColorConversionCodes.BGRA2GRAY);
                src = gray;
            }
            else if (src.Channels() != 1)
            {
                Img.Source = _bitmap;
                return;
            }

            var thresholdType = MaskPreviewMode == PixelMaskPreviewMode.BinaryInverted
                ? OpenCvSharp.ThresholdTypes.BinaryInv
                : OpenCvSharp.ThresholdTypes.Binary;
            OpenCvSharp.Cv2.Threshold(src, binary, MaskPreviewThreshold, 255, thresholdType);
            Img.Source = ToBitmap(binary, out _, out _);
            Img.InvalidateVisual();
        }
        catch
        {
            // 原始图永远可用；显示预览失败不影响算法/采集。
            Img.Source = _bitmap;
        }
    }

    private void AttachPixelBoundaryAdorner()
    {
        if (_pixelBoundaryAdorner != null)
            return;
        var layer = AdornerLayer.GetAdornerLayer(Host);
        if (layer == null)
            return;
        _pixelBoundaryAdorner = new PixelBoundaryAdorner(this);
        _pixelBoundaryLayer = layer;
        layer.Add(_pixelBoundaryAdorner);
        _pixelBoundaryAdorner.InvalidateVisual();
    }

    private void DetachPixelBoundaryAdorner()
    {
        if (_pixelBoundaryAdorner == null)
            return;
        _pixelBoundaryLayer?.Remove(_pixelBoundaryAdorner);
        _pixelBoundaryAdorner = null;
        _pixelBoundaryLayer = null;
    }

    private void OnPixelViewerKeyDown(object sender, KeyEventArgs e)
    {
        // 不抢占 ROI 画图及普通文本输入；只使用组合快捷键。
        if (e.Handled || (Keyboard.Modifiers & ModifierKeys.Control) == 0)
            return;

        if (e.Key == Key.G && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SetPixelGridEnabled(!PixelGridEnabled);
            e.Handled = true;
        }
        else if (e.Key == Key.I && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SetPixelSharpEnabled(!PixelSharpEnabled);
            e.Handled = true;
        }
        else if (e.Key == Key.B && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SetMaskPreviewMode(MaskPreviewMode == PixelMaskPreviewMode.Binary
                ? PixelMaskPreviewMode.Original : PixelMaskPreviewMode.Binary, MaskPreviewThreshold);
            e.Handled = true;
        }
        else if (e.Key == Key.B && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            SetMaskPreviewMode(MaskPreviewMode == PixelMaskPreviewMode.BinaryInverted
                ? PixelMaskPreviewMode.Original : PixelMaskPreviewMode.BinaryInverted, MaskPreviewThreshold);
            e.Handled = true;
        }
    }

    /// <summary>只绘制可视范围内的网格。缩小是坐标网格，放大≥8倍是逐像素网格。</summary>
    private sealed class PixelBoundaryAdorner : Adorner
    {
        private readonly ImageView _view;
        private static readonly Pen MinorPen = MakePen(Color.FromArgb(110, 0, 166, 62), 0.65);
        private static readonly Pen MajorPen = MakePen(Color.FromArgb(185, 0, 156, 62), 0.95);

        public PixelBoundaryAdorner(ImageView view) : base(view.Host)
        {
            _view = view;
            IsHitTestVisible = false;
            Focusable = false;
        }

        private static Pen MakePen(Color color, double thickness)
        {
            var b = new SolidColorBrush(color);
            b.Freeze();
            var p = new Pen(b, thickness);
            p.Freeze();
            return p;
        }

        private static int ChooseStep(double zoom)
        {
            if (zoom >= 8.0)
                return 1;
            double minStep = 64.0 / zoom;
            double power = Math.Pow(10, Math.Floor(Math.Log10(minStep)));
            foreach (int f in new[] { 1, 2, 5, 10 })
            {
                double candidate = f * power;
                if (candidate >= minStep)
                    return Math.Max(1, (int)Math.Min(int.MaxValue, Math.Round(candidate)));
            }
            return Math.Max(1, (int)Math.Min(int.MaxValue, Math.Round(10 * power)));
        }
        /// <summary>
        /// 缩放
        /// </summary>
        /// <param name="dc"></param>
        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            if (!_view.PixelGridEnabled || _view._bitmap == null || _view.Cloud3D.Visibility == Visibility.Visible
                || _view.Profile.Visibility == Visibility.Visible)
                return;

            Matrix m = _view.Mat.Matrix;
            // 当前 2D 图像变换采用等比缩放和平移，不进行旋转或斜切。
            if (m.M11 <= 0 || m.M22 <= 0 || Math.Abs(m.M12) > 1e-6 || Math.Abs(m.M21) > 1e-6)
                return;
            double zoom = m.M11;
            double w = _view._bitmap.PixelWidth;
            double h = _view._bitmap.PixelHeight;
            var bounds = new Rect(0, 0, _view.Host.ActualWidth, _view.Host.ActualHeight);
            var imageRect = new Rect(m.OffsetX, m.OffsetY, w * zoom, h * m.M22);
            var clip = Rect.Intersect(bounds, imageRect);
            if (clip.IsEmpty || clip.Width <= 0 || clip.Height <= 0)
                return;

            int step = ChooseStep(zoom);
            int xFirst = Math.Max(0, (int)Math.Ceiling((clip.Left - m.OffsetX) / zoom / step));
            int xLast = Math.Min((int)Math.Floor(w / step),
                (int)Math.Floor((clip.Right - m.OffsetX) / zoom / step));
            int yFirst = Math.Max(0, (int)Math.Ceiling((clip.Top - m.OffsetY) / m.M22 / step));
            int yLast = Math.Min((int)Math.Floor(h / step),
                (int)Math.Floor((clip.Bottom - m.OffsetY) / m.M22 / step));

            dc.PushClip(new RectangleGeometry(clip));
            for (int i = xFirst; i <= xLast; i++)
            {
                double sx = m.OffsetX + (double)i * step * zoom;
                Pen pen = i % 5 == 0 ? MajorPen : MinorPen;
                dc.DrawLine(pen, new Point(sx, clip.Top), new Point(sx, clip.Bottom));
            }
            for (int i = yFirst; i <= yLast; i++)
            {
                double sy = m.OffsetY + (double)i * step * m.M22;
                Pen pen = i % 5 == 0 ? MajorPen : MinorPen;
                dc.DrawLine(pen, new Point(clip.Left, sy), new Point(clip.Right, sy));
            }
            dc.Pop();
        }
    }

}

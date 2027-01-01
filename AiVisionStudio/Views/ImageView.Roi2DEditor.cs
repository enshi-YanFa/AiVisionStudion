using System.Windows;
using System.Windows.Input;
using AiVisionStudio.Algorithm;
using Point = System.Windows.Point;

namespace AiVisionStudio.Views;

public partial class ImageView
{
    private string _drawingKind;
    private Point? _drawingStart;
    // The draft is transient. Only the normal commit path may modify a recipe.
    internal event Action<ImageGeometrySelection> GeometryDraftChanged;
    internal bool RequireCtrlForPan { get; set; }
    // Hold a Mat header and its reference count across an asynchronous preview. The view
    // owns this raw frame, independent of display filters, zoom and live camera buffers.
    internal OpenCvSharp.Mat RetainPreviewFrame() =>
        _rawImage is { IsDisposed:false } && !_rawImage.Empty()
        ? new OpenCvSharp.Mat(_rawImage,new OpenCvSharp.Rect(0,0,_rawImage.Width,_rawImage.Height)) : null;
    private Action<ImageGeometrySelection> _geometryCommit;
    private readonly List<Point> _polygonVertices = new();
    private ImageGeometrySelection _ringDraft, _editableGeometry, _adjustmentOriginal, _adjustmentPreview, _displayGeometry;
    private Point _adjustmentOrigin;
    private int _activeGeometryHandle = -2; // -1 moves the entire shape, -2 is idle.
    private bool _ringInnerPhase;
    public bool IsCreatingGeometry => _drawingKind != null;
    public bool IsEditingGeometry => _editableGeometry != null && _geometryCommit != null;
    public bool IsDrawingGeometry => IsCreatingGeometry || IsEditingGeometry;
    public ImageGeometrySelection GeometrySelection => _adjustmentPreview ?? _editableGeometry ?? _ringDraft ?? _displayGeometry;
    public string LastGeometryError { get; private set; } = "";
    public IReadOnlyList<Point> GeometryControlPoints => _editableGeometry == null ? Array.Empty<Point>() : Handles(_adjustmentPreview ?? _editableGeometry);

    private bool _axisAligned;
    public void BeginGeometryDraw(string kind, Action<ImageGeometrySelection> commit, bool axisAligned=false)
    {
        if (!HasImage) throw new InvalidOperationException("请先加载 2D 图像，再绘制区域。");
        if (kind is not ("point2d" or "segment2d" or "rect2d" or "circle2d" or "ellipse2d" or "ring2d" or "polygon2d"))
            throw new ArgumentException("暂不支持绘制：" + kind);
        ArgumentNullException.ThrowIfNull(commit);
        CancelGeometryDraw(); MeasurementEnabled = false; _axisAligned=axisAligned;
        _drawingKind = kind; _geometryCommit = commit;
        Cursor = Cursors.Cross; Focusable = true; Focus();
        SetGeometryHint(kind switch
        {
            "point2d" => "单击选择点 · 右键平移 · Esc 取消",
            "ring2d" => "拖动绘制外圆，松开后单击确定内圆 · Esc 取消",
            "polygon2d" => "逐点单击 · 双击/Enter 闭合 · Backspace 撤点 · Esc 取消",
            _ when RequireCtrlForPan => "左键拖动框选 · Ctrl + 右键拖动平移 · 滚轮缩放 · Esc 取消",
            _ => "左键拖动绘制 · 右键平移 · 滚轮缩放 · Esc 取消"
        });
    }

    public void BeginGeometryEdit(ImageGeometrySelection geometry, Action<ImageGeometrySelection> commit, bool axisAligned=false)
    {
        if (!HasImage) throw new InvalidOperationException("请先加载 2D 图像，再调整区域。");
        ArgumentNullException.ThrowIfNull(commit);
        geometry = ValidateGeometry(geometry);
        CancelGeometryDraw(); MeasurementEnabled = false; _axisAligned=axisAligned;
        _editableGeometry = geometry; _geometryCommit = commit;
        Focusable = true; Focus(); Cursor = Cursors.Arrow;
        DrawGeometry(geometry, true); SetEditHint();
    }

    /// <summary>Displays a stored ROI without taking ownership of the current drawing session.</summary>
    public void ShowGeometrySelection(ImageGeometrySelection geometry)
    {
        if (IsDrawingGeometry || !HasImage) return;
        _displayGeometry = geometry;
        if (geometry == null) Geometry2D.SetOverlays(null, 0, 0);
        else DrawGeometry(geometry, false);
    }

    public void CancelGeometryDraw()
    {
        if (_drawingStart!=null || _adjustmentPreview!=null) GeometryDraftChanged?.Invoke(null);
        _axisAligned=false;
        _drawingKind = null; _drawingStart = null; _geometryCommit = null;
        _polygonVertices.Clear(); _ringDraft = null; _ringInnerPhase = false;
        _editableGeometry = null; _adjustmentOriginal = null; _adjustmentPreview = null; _displayGeometry = null;
        _activeGeometryHandle = -2; LastGeometryError = "";
        Geometry2D.SetOverlays(null, 0, 0); Cursor = null;
        if (IsMouseCaptured && !_dragging) ReleaseMouseCapture();
    }

    /// <summary>The same path is used by pointer release and regression checks.</summary>
    public void CommitGeometryDraw(Point start, Point end)
    {
        if (!IsCreatingGeometry || !HasImage || _drawingKind == "polygon2d") return;
        var geometry = new ImageGeometrySelection(_drawingKind, ClampGeometryPoint(start), ClampGeometryPoint(end));
        _drawingStart = null; ReleaseMouseCapture();
        if (_drawingKind == "ring2d")
        {
            if (geometry.Radius < .5) { SetGeometryError("外圆半径太小，请重新拖动。"); return; }
            _ringDraft = geometry with { InnerRadius = geometry.Radius * .5 };
            _ringInnerPhase = true; DrawGeometry(_ringDraft, false);
            SetGeometryHint("外圆已确定：移动鼠标预览内圆，单击确认 · Esc 取消");
            return;
        }
        PublishGeometry(geometry);
    }

    public bool SetRingInnerRadius(Point imagePoint)
    {
        if (_drawingKind != "ring2d" || !_ringInnerPhase || _ringDraft == null) return false;
        double radius = (ClampGeometryPoint(imagePoint) - _ringDraft.Start).Length;
        if (radius >= _ringDraft.Radius) { SetGeometryError("内圆半径必须小于外圆，请在外圆内选择。"); return false; }
        return PublishGeometry(_ringDraft with { InnerRadius = radius });
    }

    public void AddGeometryVertex(Point imagePoint)
    {
        if (_drawingKind != "polygon2d" || !HasImage) return;
        var point = ClampGeometryPoint(imagePoint);
        if (_polygonVertices.Count > 0 && (_polygonVertices[^1] - point).Length < .5) return;
        if (_polygonVertices.Count >= 2048) { SetGeometryError("多边形最多支持 2048 个顶点。"); return; }
        _polygonVertices.Add(point); LastGeometryError = "";
        DrawPolygonDraft(null);
        SetGeometryHint($"已选 {_polygonVertices.Count} 点 · 双击/Enter 闭合 · Backspace 撤点 · Esc 取消");
    }

    public bool FinishGeometryDraw()
    {
        if (_drawingKind == "polygon2d")
        {
            var points = _polygonVertices.ToArray();
            if (points.Length > 1 && (points[0] - points[^1]).Length < .5) points = points[..^1];
            if (points.Length < 3) { SetGeometryError("多边形至少需要 3 个不同的顶点。"); return false; }
            return PublishGeometry(new("polygon2d", points[0], points[^1]) { Points = points });
        }
        if (_drawingKind == "ring2d" && _ringInnerPhase && _ringDraft != null) return PublishGeometry(_ringDraft);
        return false;
    }

    public bool HandleGeometryKey(Key key)
    {
        if (!IsDrawingGeometry) return false;
        if (key == Key.Escape)
        {
            var saved = _editableGeometry;
            CancelGeometryDraw(); ShowGeometrySelection(saved); UpdatePixelInformation(null);
            GeometryDraftChanged?.Invoke(null);
            return true;
        }
        if (key == Key.Enter && IsCreatingGeometry) { FinishGeometryDraw(); return true; }
        if (key == Key.Back && _drawingKind == "polygon2d")
        {
            if (_polygonVertices.Count > 0) _polygonVertices.RemoveAt(_polygonVertices.Count - 1);
            DrawPolygonDraft(null); SetGeometryHint($"已选 {_polygonVertices.Count} 点 · 双击/Enter 闭合 · Backspace 撤点 · Esc 取消");
            return true;
        }
        return false;
    }

    public bool BeginGeometryAdjustment(Point imagePoint)
    {
        if (!IsEditingGeometry) return false;
        var handles = Handles(_editableGeometry); double tolerance = 9 / GeometryScale;
        int handle = -1; double closest = tolerance;
        for (int i = 0; i < handles.Count; i++)
        {
            double distance = (handles[i] - imagePoint).Length;
            if (distance <= closest) { closest = distance; handle = i; }
        }
        if (handle < 0 && !ContainsGeometry(_editableGeometry, imagePoint, tolerance)) return false;
        _activeGeometryHandle = handle; _adjustmentOrigin = imagePoint;
        _adjustmentOriginal = _editableGeometry; _adjustmentPreview = _editableGeometry;
        LastGeometryError = ""; Cursor = handle < 0 ? Cursors.SizeAll : Cursors.Cross;
        return true;
    }

    public void UpdateGeometryAdjustment(Point imagePoint)
    {
        if (_activeGeometryHandle == -2 || _adjustmentOriginal == null) return;
        _adjustmentPreview = AdjustGeometry(_adjustmentOriginal, _activeGeometryHandle, _adjustmentOrigin, imagePoint);
        DrawGeometry(_adjustmentPreview, true);
    }

    public bool CompleteGeometryAdjustment()
    {
        if (_activeGeometryHandle == -2 || _adjustmentPreview == null) return false;
        var adjusted = _adjustmentPreview;
        _activeGeometryHandle = -2; _adjustmentOriginal = null; _adjustmentPreview = null;
        ReleaseMouseCapture(); Cursor = Cursors.Arrow;
        return PublishGeometry(adjusted);
    }

    private bool PublishGeometry(ImageGeometrySelection geometry)
    {
        try
        {
            if (_axisAligned)
            {
                Point Snap(Point point) => ClampGeometryPoint(new Point(Math.Round(point.X),Math.Round(point.Y)));
                geometry = geometry with { Start=Snap(geometry.Start), End=Snap(geometry.End), Rotation=0 };
            }
            geometry = ValidateGeometry(geometry);
            _geometryCommit?.Invoke(geometry);
            _editableGeometry = geometry; _drawingKind = null; _drawingStart = null;
            _ringDraft = null; _ringInnerPhase = false; _polygonVertices.Clear();
            LastGeometryError = ""; Cursor = Cursors.Arrow; ReleaseMouseCapture();
            DrawGeometry(geometry, true); SetEditHint(); return true;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or FormatException)
        {
            GeometryDraftChanged?.Invoke(null);
            SetGeometryError(error.Message);
            if (_editableGeometry != null) DrawGeometry(_editableGeometry, true);
            return false;
        }
    }

    private static ImageGeometrySelection ValidateGeometry(ImageGeometrySelection geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        static bool Finite(Point p) => double.IsFinite(p.X) && double.IsFinite(p.Y);
        if (!Finite(geometry.Start) || !Finite(geometry.End) || !double.IsFinite(geometry.Rotation)) throw new ArgumentException("ROI 坐标必须是有限值。");
        switch (geometry.Kind)
        {
            case "point2d": break;
            case "segment2d": case "circle2d":
                if (geometry.Radius < .5) throw new ArgumentException("ROI 尺寸过小。"); break;
            case "ring2d":
                if (!double.IsFinite(geometry.InnerRadius) || geometry.InnerRadius < 0 || geometry.Radius < .5 || geometry.InnerRadius >= geometry.Radius) throw new ArgumentException("圆环要求 0 ≤ 内半径 < 外半径。"); break;
            case "rect2d": case "ellipse2d":
                if (geometry.Width < .5 || geometry.Height < .5) throw new ArgumentException("ROI 宽度和高度必须大于零。"); break;
            case "polygon2d":
                var points = geometry.Points?.ToArray() ?? Array.Empty<Point>();
                if (points.Length < 3 || points.Length > 2048 || points.Any(p => !Finite(p))) throw new ArgumentException("多边形需要 3–2048 个有效顶点。");
                double area = 0;
                for (int i = 0; i < points.Length; i++)
                {
                    var a = points[i]; var b = points[(i + 1) % points.Length];
                    if ((a - b).Length < .5) throw new ArgumentException("多边形相邻顶点不能重合。");
                    area += a.X * b.Y - b.X * a.Y;
                    for (int j = i + 2; j < points.Length; j++)
                    {
                        if (i == 0 && j == points.Length - 1) continue;
                        if (SegmentsCross(a, b, points[j], points[(j + 1) % points.Length])) throw new ArgumentException("多边形边不能相交，请调整顶点。");
                    }
                }
                if (Math.Abs(area) < 1) throw new ArgumentException("多边形面积过小或所有点共线。");
                return geometry with { Start = points[0], End = points[^1], Points = points };
            default: throw new ArgumentException("不支持的 ROI 类型：" + geometry.Kind);
        }
        return geometry with { Points = geometry.Points?.ToArray() ?? Array.Empty<Point>() };
    }

    private static bool SegmentsCross(Point a, Point b, Point c, Point d)
    {
        static double Cross(Point p, Point q, Point r) => (q.X - p.X) * (r.Y - p.Y) - (q.Y - p.Y) * (r.X - p.X);
        static bool On(Point p, Point q, Point r) => r.X >= Math.Min(p.X, q.X) - 1e-8 && r.X <= Math.Max(p.X, q.X) + 1e-8 && r.Y >= Math.Min(p.Y, q.Y) - 1e-8 && r.Y <= Math.Max(p.Y, q.Y) + 1e-8;
        double abC = Cross(a, b, c), abD = Cross(a, b, d), cdA = Cross(c, d, a), cdB = Cross(c, d, b);
        return abC * abD < 0 && cdA * cdB < 0 || Math.Abs(abC) < 1e-8 && On(a, b, c) || Math.Abs(abD) < 1e-8 && On(a, b, d) || Math.Abs(cdA) < 1e-8 && On(c, d, a) || Math.Abs(cdB) < 1e-8 && On(c, d, b);
    }

    private double GeometryScale => Math.Max(.001, Math.Sqrt(Mat.Matrix.M11 * Mat.Matrix.M11 + Mat.Matrix.M12 * Mat.Matrix.M12));
    private Point ClampGeometryPoint(Point p)
    {
        if (!double.IsFinite(p.X) || !double.IsFinite(p.Y)) throw new ArgumentException("ROI 坐标必须是有限值。");
        int margin = _axisAligned ? 0 : 1;
        return new(Math.Clamp(p.X, 0, _bitmap.PixelWidth - margin), Math.Clamp(p.Y, 0, _bitmap.PixelHeight - margin));
    }
    private static Point RotateGeometryPoint(Point p, Point center, double degrees)
    {
        double angle = degrees * Math.PI / 180, c = Math.Cos(angle), s = Math.Sin(angle), x = p.X - center.X, y = p.Y - center.Y;
        return new(center.X + c * x - s * y, center.Y + s * x + c * y);
    }
    private IReadOnlyList<Point> Handles(ImageGeometrySelection g)
    {
        if (g.Kind == "point2d") return [g.Start];
        if (g.Kind == "segment2d") return [g.Start, g.End];
        if (g.Kind == "circle2d") return [g.Start, new(g.Start.X + g.Radius, g.Start.Y)];
        if (g.Kind == "ring2d") return [g.Start, new(g.Start.X + g.Radius, g.Start.Y), new(g.InnerCenter.X, g.InnerCenter.Y + g.InnerRadius)];
        if (g.Kind == "polygon2d") return g.Points;
        var center = g.Center; double x = g.Width / 2, y = g.Height / 2;
        return new[] { new Point(center.X - x, center.Y - y), new Point(center.X + x, center.Y - y), new Point(center.X + x, center.Y + y), new Point(center.X - x, center.Y + y), new Point(center.X, center.Y - y - 28 / GeometryScale) }
            .Take(_axisAligned ? 4 : 5).Select(p => RotateGeometryPoint(p, center, g.Rotation)).ToArray();
    }
    private static bool ContainsGeometry(ImageGeometrySelection g, Point point, double tolerance)
    {
        if (g.Kind == "point2d") return (point - g.Start).Length <= tolerance;
        if (g.Kind is "circle2d" or "ring2d") { double distance = (point - g.Start).Length; return distance <= g.Radius + tolerance && (g.Kind != "ring2d" || (point-g.InnerCenter).Length >= g.InnerRadius - tolerance); }
        if (g.Kind == "segment2d")
        {
            var d = g.End - g.Start; double t = Math.Clamp(Vector.Multiply(point - g.Start, d) / Math.Max(.000001, d.LengthSquared), 0, 1);
            return (point - (g.Start + d * t)).Length <= tolerance;
        }
        if (g.Kind == "polygon2d")
        {
            bool inside = false; var vertices = g.Points;
            for (int i = 0, j = vertices.Count - 1; i < vertices.Count; j = i++)
                if ((vertices[i].Y > point.Y) != (vertices[j].Y > point.Y) && point.X < (vertices[j].X - vertices[i].X) * (point.Y - vertices[i].Y) / (vertices[j].Y - vertices[i].Y) + vertices[i].X) inside = !inside;
            return inside;
        }
        var p = RotateGeometryPoint(point, g.Center, -g.Rotation); double x = p.X - g.Center.X, y = p.Y - g.Center.Y;
        if (g.Kind == "ellipse2d") return x * x / Math.Pow(g.Width / 2 + tolerance, 2) + y * y / Math.Pow(g.Height / 2 + tolerance, 2) <= 1;
        return Math.Abs(x) <= g.Width / 2 + tolerance && Math.Abs(y) <= g.Height / 2 + tolerance;
    }
    private ImageGeometrySelection AdjustGeometry(ImageGeometrySelection g, int handle, Point from, Point point)
    {
        if (handle < 0 || g.Kind == "point2d" || g.Kind is "circle2d" or "ring2d" && handle == 0)
        {
            var delta = point - from;
            if (_axisAligned && g.Width<=_bitmap.PixelWidth && g.Height<=_bitmap.PixelHeight)
            {
                delta.X=Math.Clamp(delta.X,-Math.Min(g.Start.X,g.End.X),_bitmap.PixelWidth-Math.Max(g.Start.X,g.End.X));
                delta.Y=Math.Clamp(delta.Y,-Math.Min(g.Start.Y,g.End.Y),_bitmap.PixelHeight-Math.Max(g.Start.Y,g.End.Y));
            }
            return g with { Start = g.Start + delta, End = g.End + delta, Points = g.Points.Select(p => p + delta).ToArray() };
        }
        if (g.Kind == "segment2d") return handle == 0 ? g with { Start = point } : g with { End = point };
        if (g.Kind is "circle2d" or "ring2d") return handle == 1 ? g with { End = point } : g with { InnerRadius = (point - g.InnerCenter).Length };
        if (g.Kind == "polygon2d") { var points = g.Points.ToArray(); points[handle] = point; return g with { Points = points, Start = points[0], End = points[^1] }; }
        if (handle == 4)
        {
            double angle = Math.Atan2(point.Y - g.Center.Y, point.X - g.Center.X) * 180 / Math.PI + 90;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) angle = Math.Round(angle / 15) * 15;
            return g with { Rotation = ((angle + 180) % 360 + 360) % 360 - 180 };
        }
        var local = RotateGeometryPoint(point, g.Center, -g.Rotation);
        var opposite = new Point(g.Center.X + (handle is 0 or 3 ? 1 : -1) * g.Width / 2, g.Center.Y + (handle is 0 or 1 ? 1 : -1) * g.Height / 2);
        var center = RotateGeometryPoint(new((local.X + opposite.X) / 2, (local.Y + opposite.Y) / 2), g.Center, g.Rotation);
        double width = Math.Abs(local.X - opposite.X), height = Math.Abs(local.Y - opposite.Y);
        return g with { Start = new(center.X - width / 2, center.Y - height / 2), End = new(center.X + width / 2, center.Y + height / 2) };
    }

    private void DrawGeometry(ImageGeometrySelection geometry, bool handles)
    {
        if (!HasImage) return;
        var data = new Dictionary<string, object> { ["_color"] = "#00A9C8", ["_thickness"] = 2 };
        if (geometry.Kind == "point2d") { data["X"] = geometry.Start.X; data["Y"] = geometry.Start.Y; data["_marker"] = "cross"; data["_size"] = 8; }
        else if (geometry.Kind == "segment2d") { data["Start"] = XY(geometry.Start.X, geometry.Start.Y); data["End"] = XY(geometry.End.X, geometry.End.Y); }
        else if (geometry.Kind is "circle2d" or "ring2d")
        {
            data["Center"] = XY(geometry.Start.X, geometry.Start.Y); data["Radius"] = geometry.Radius;
            data["Inner Radius"] = geometry.InnerRadius; data["Outer Radius"] = geometry.Radius;
        }
        else if (geometry.Kind == "polygon2d") { data["Points"] = geometry.Points.Select(p => XY(p.X, p.Y)).ToArray(); data["_fill"] = true; data["_fill_color"] = "#00A9C8"; }
        else
        {
            data["Center"] = XY(geometry.Center.X, geometry.Center.Y);
            data["Size"] = new Dictionary<string, object> { ["Width"] = geometry.Width, ["Height"] = geometry.Height };
            data["Long Axis"] = Math.Max(geometry.Width, geometry.Height); data["Short Axis"] = Math.Min(geometry.Width, geometry.Height);
            data["Rotation"] = geometry.Rotation + (geometry.Kind == "ellipse2d" && geometry.Height > geometry.Width ? 90 : 0);
        }
        var overlays = new List<NativeOverlay3D> { new() { Type = geometry.Kind, Values = data } };
        if (geometry.Kind=="ring2d" && geometry.InnerOffset.LengthSquared>0)
        {
            overlays[0].Type="circle2d";
            overlays.Add(new() { Type="circle2d", Values=new(data) {
                ["Center"]=XY(geometry.InnerCenter.X,geometry.InnerCenter.Y), ["Radius"]=geometry.InnerRadius } });
        }
        if (handles)
            foreach (var point in Handles(geometry)) overlays.Add(HandleOverlay(point));
        Geometry2D.SetOverlays(overlays, _bitmap.PixelWidth, _bitmap.PixelHeight);
        if (_drawingStart!=null || _activeGeometryHandle!=-2) GeometryDraftChanged?.Invoke(geometry);
    }
    private static NativeOverlay3D HandleOverlay(Point point) => new() { Type = "point2d", Values = new() { ["X"] = point.X, ["Y"] = point.Y, ["_color"] = "#FF9C24", ["_marker"] = "cross", ["_size"] = 5, ["_thickness"] = 2 } };
    private void DrawPolygonDraft(Point? hover)
    {
        var points = _polygonVertices.ToList(); if (hover is { } p && (points.Count == 0 || (points[^1] - p).Length > .1)) points.Add(p);
        var overlays = _polygonVertices.Select(HandleOverlay).ToList();
        if (points.Count >= 2) overlays.Insert(0, new() { Type = "trace2d", Values = new() { ["Points"] = points.Select(p => XY(p.X, p.Y)).ToArray(), ["_color"] = "#00A9C8", ["_thickness"] = 2 } });
        Geometry2D.SetOverlays(overlays, _bitmap.PixelWidth, _bitmap.PixelHeight);
    }
    private void SetGeometryHint(string text) { InfoBar.Visibility = Visibility.Visible; InfoText.Text = text; }
    private void SetGeometryError(string text) { LastGeometryError = text; SetGeometryHint(text + " · Esc 退出"); }
    private void SetEditHint() => SetGeometryHint(_axisAligned ? "拖动框内移动 · 拖动四角调整大小 · Esc 退出" : "拖动轮廓内侧移动 · 拖动橙色控制点调整 · 矩形/椭圆上方控制点旋转 · Esc 退出");
    private bool TryGeometryPoint(Point viewportPoint, out Point point)
    {
        point = default; if (!HasImage || !Mat.Matrix.HasInverse) return false;
        var inverse = Mat.Matrix; inverse.Invert(); point = inverse.Transform(viewportPoint); return true;
    }
    private bool OnGeometryDown(MouseButtonEventArgs e)
    {
        if (!IsDrawingGeometry || !TryGeometryPoint(e.GetPosition(Host), out var point)) return false;
        if (IsEditingGeometry)
        {
            if (BeginGeometryAdjustment(point)) CaptureMouse();
            e.Handled = true; return true;
        }
        if (!TryImagePoint(e.GetPosition(Host), out point)) { e.Handled = true; return true; }
        if (_drawingKind == "polygon2d") { AddGeometryVertex(point); if (e.ClickCount > 1) FinishGeometryDraw(); e.Handled = true; return true; }
        if (_ringInnerPhase) { SetRingInnerRadius(point); e.Handled = true; return true; }
        _drawingStart = point; DrawGeometry(new(_drawingKind, point, point), false); CaptureMouse(); e.Handled = true;
        if (_drawingKind == "point2d") CommitGeometryDraw(point, point);
        return true;
    }
    private bool OnGeometryUp(MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || !IsDrawingGeometry) return false;
        if (_activeGeometryHandle != -2)
        {
            if (TryGeometryPoint(e.GetPosition(Host), out var point)) UpdateGeometryAdjustment(point);
            CompleteGeometryAdjustment();
        }
        else if (_drawingStart is { } start && TryGeometryPoint(e.GetPosition(Host), out var point)) CommitGeometryDraw(start, point);
        e.Handled = true; return true;
    }
    private bool OnGeometryMove(MouseEventArgs e)
    {
        if (!IsDrawingGeometry || _dragging && _panButton == MouseButton.Right || !TryGeometryPoint(e.GetPosition(Host), out var point)) return false;
        if (_activeGeometryHandle != -2 && e.LeftButton == MouseButtonState.Pressed) UpdateGeometryAdjustment(point);
        else if (_drawingStart is { } start && e.LeftButton == MouseButtonState.Pressed) DrawGeometry(new(_drawingKind, start, ClampGeometryPoint(point)), false);
        else if (_drawingKind == "polygon2d") DrawPolygonDraft(ClampGeometryPoint(point));
        else if (_ringInnerPhase && _ringDraft != null)
        {
            double radius = Math.Min((_ringDraft.Start - point).Length, Math.Max(0, _ringDraft.Radius - .001));
            _ringDraft = _ringDraft with { InnerRadius = radius }; DrawGeometry(_ringDraft, false);
        }
        e.Handled = true; return true;
    }
    private void RefreshGeometryHandles()
    { if (_editableGeometry != null) DrawGeometry(_adjustmentPreview ?? _editableGeometry, true); }
    private void OnGeometryCaptureLost()
    {
        if (_activeGeometryHandle != -2)
        {
            _activeGeometryHandle = -2; _adjustmentOriginal = null; _adjustmentPreview = null;
            Cursor = Cursors.Arrow;
            GeometryDraftChanged?.Invoke(null);
            if (_editableGeometry != null) { DrawGeometry(_editableGeometry, true); SetEditHint(); }
        }
        else if (_drawingStart != null)
        {
            _drawingStart = null; Geometry2D.SetOverlays(null, 0, 0);
            GeometryDraftChanged?.Invoke(null);
            SetGeometryHint("本次拖动已取消 · 重新拖动绘制 · Esc 退出");
        }
    }
    private void OnRightPanDown(object sender, MouseButtonEventArgs e)
    {
        if (!HasImage || RequireCtrlForPan && !Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        _panButton = MouseButton.Right; _dragging = true; _dragOrigin = e.GetPosition(Host); _dragMatrix = Mat.Matrix;
        CaptureMouse(); e.Handled = true;
    }
}

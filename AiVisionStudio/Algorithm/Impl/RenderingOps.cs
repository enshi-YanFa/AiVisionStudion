using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

// ---------------- 拟合 ----------------

public class LineFitOp : IOperator
{
    public string Driver => "Basic Line Fit";

    public bool Run(OpContext ctx, ParamBag p)
    {
        DetectionOverlay2D.Begin(ctx,Driver);
        var pts = Geo.PointArray(p, "Points Array");
        if (pts.Count < 2) { ctx.Log("拟合直线：点数不足", true); return false; }
        var fit = FitLine(pts);
        var ang = Math.Atan2(fit.vy, fit.vx) * 180 / Math.PI;
        ctx.Vars.Set("LineFit.StartX", fit.x);
        ctx.Vars.Set("LineFit.StartY", fit.y);
        ctx.Vars.Set("LineFit.Vx", fit.vx);
        ctx.Vars.Set("LineFit.Vy", fit.vy);
        ctx.Vars.Set("LineFit.Angle", ang);
        ctx.Vars.Set("LineFit.Count", pts.Count);
        var origin=new Point2d(fit.x,fit.y);var direction=new Point2d(fit.vx,fit.vy);
        var projected=pts.Select(q=>(q.X-fit.x)*fit.vx+(q.Y-fit.y)*fit.vy).ToArray();
        var start=new Point2d(fit.x+projected.Min()*fit.vx,fit.y+projected.Min()*fit.vy);var end=new Point2d(fit.x+projected.Max()*fit.vx,fit.y+projected.Max()*fit.vy);
        ctx.Vars.Set("Segment",new SegmentObj{X1=start.X,Y1=start.Y,X2=end.X,Y2=end.Y});
        ctx.Vars.Set("Length", Geo.Dist(start, end));
        new PixelGeometry.Segment(start, end).Attach(ctx, p, "Length");
        DetectionOverlay2D.Line(ctx,p,Driver,"Through Line",origin,direction);DetectionOverlay2D.Segment(ctx,p,Driver,"Fitted Line",start,end);
        foreach(var point in pts)DetectionOverlay2D.Marker(ctx,p,Driver,"Input Point",point);
        ctx.Log($"拟合直线：{pts.Count} 点，角度 {ang:0.000}°，过点 ({fit.x:0.00},{fit.y:0.00})", false);
        return true;
    }

    /// <summary>总体最小二乘（PCA）直线拟合，返回过质心的方向。</summary>
    internal static (double x, double y, double vx, double vy) FitLine(IReadOnlyList<Point2d> pts)
    {
        double mx = 0, my = 0;
        foreach (var q in pts) { mx += q.X; my += q.Y; }
        mx /= pts.Count; my /= pts.Count;
        double sxx = 0, syy = 0, sxy = 0;
        foreach (var q in pts)
        {
            var dx = q.X - mx;
            var dy = q.Y - my;
            sxx += dx * dx; syy += dy * dy; sxy += dx * dy;
        }
        var theta = 0.5 * Math.Atan2(2 * sxy, sxx - syy);
        return (mx, my, Math.Cos(theta), Math.Sin(theta));
    }
}

public class CircleFitOp : IOperator
{
    public string Driver => "Basic Circle Fit";

    public bool Run(OpContext ctx, ParamBag p)
    {
        DetectionOverlay2D.Begin(ctx,Driver);
        var pts = Geo.PointArray(p, "Points Array");
        if (pts.Count < 3) { ctx.Log("拟合圆：点数不足", true); return false; }

        var (cx, cy, r) = Fit(pts);
        if (double.IsNaN(cx)) { ctx.Log("拟合圆：求解失败", true); return false; }
        ctx.Vars.Set("CircleFit.CenterX", cx);
        ctx.Vars.Set("CircleFit.CenterY", cy);
        PixelGeometry.CircleResult(ctx, p, new(cx, cy), r, "CircleFit.Radius");
        ctx.Vars.Set("CircleFit.Count", pts.Count);
        ctx.Vars.Set("Circle",new CircleObj{CenterX=cx,CenterY=cy,Radius=r});ctx.Vars.Set("Center",new PointObj{X=cx,Y=cy});
        DetectionOverlay2D.Circle(ctx,p,Driver,"Circle",new(cx,cy),r);DetectionOverlay2D.Marker(ctx,p,Driver,"Circle Center",new(cx,cy));
        foreach(var point in pts)DetectionOverlay2D.Marker(ctx,p,Driver,"Input Point",point);
        ctx.Log($"拟合圆：圆心 ({cx:0.000},{cy:0.000}) R={r:0.000}（{pts.Count} 点）", false);
        return true;
    }

    /// <summary>Kasa 最小二乘圆拟合。</summary>
    internal static (double cx, double cy, double r) Fit(IReadOnlyList<Point2d> pts)
    {
        double sx = 0, sy = 0, sxx = 0, syy = 0, sxy = 0, sxz = 0, syz = 0, sz = 0;
        foreach (var q in pts)
        {
            var z = q.X * q.X + q.Y * q.Y;
            sx += q.X; sy += q.Y; sxx += q.X * q.X; syy += q.Y * q.Y;
            sxy += q.X * q.Y; sxz += q.X * z; syz += q.Y * z; sz += z;
        }
        int n = pts.Count;
        double[,] a = { { sx, sy, n }, { sxx, sxy, sx }, { sxy, syy, sy } };
        double[] b = { sz, sxz, syz };
        var sol = Solve3(a, b);
        if (sol == null) return (double.NaN, double.NaN, 0);
        var cx = sol[0] / 2;
        var cy = sol[1] / 2;
        var r = Math.Sqrt(Math.Max(0, sol[2] + cx * cx + cy * cy));
        return (cx, cy, r);
    }

    private static double[] Solve3(double[,] a, double[] b)
    {
        var m = new double[3, 4];
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++) m[i, j] = a[i, j];
            m[i, 3] = b[i];
        }
        for (int i = 0; i < 3; i++)
        {
            var piv = i;
            for (int k = i + 1; k < 3; k++) if (Math.Abs(m[k, i]) > Math.Abs(m[piv, i])) piv = k;
            if (Math.Abs(m[piv, i]) < 1e-12) return null;
            if (piv != i)
                for (int j = 0; j < 4; j++) (m[i, j], m[piv, j]) = (m[piv, j], m[i, j]);
            for (int k = 0; k < 3; k++)
            {
                if (k == i) continue;
                var f = m[k, i] / m[i, i];
                for (int j = i; j < 4; j++) m[k, j] -= f * m[i, j];
            }
        }
        return new[] { m[0, 3] / m[0, 0], m[1, 3] / m[1, 1], m[2, 3] / m[2, 2] };
    }
}

public class EllipseFitOp : IOperator
{
    public string Driver => "Basic Ellipse Fit";

    public bool Run(OpContext ctx, ParamBag p)
    {
        DetectionOverlay2D.Begin(ctx,Driver);
        var pts = Geo.PointArray(p, "Points Array");
        if (pts.Count < 5) { ctx.Log("拟合椭圆：点数不足（至少 5 点）", true); return false; }
        var e = Cv2.FitEllipse(pts.Select(q => new Point2f((float)q.X, (float)q.Y)));
        ctx.Vars.Set("EllipseFit.CenterX", e.Center.X);
        ctx.Vars.Set("EllipseFit.CenterY", e.Center.Y);
        ctx.Vars.Set("EllipseFit.RadiusX", e.Size.Width / 2);
        ctx.Vars.Set("EllipseFit.RadiusY", e.Size.Height / 2);
        ctx.Vars.Set("EllipseFit.Angle", e.Angle);
        PixelGeometry.EllipseResult(ctx, p, e);
        ctx.Vars.Set("Ellipse",new Dictionary<string,object>{{"Center",DetectionOverlay2D.XY(e.Center.X,e.Center.Y)},{"Long Axis",(double)e.Size.Width},{"Short Axis",(double)e.Size.Height},{"Rotation",(double)e.Angle}});
        DetectionOverlay2D.Ellipse(ctx,p,Driver,"Ellipse",new(e.Center.X,e.Center.Y),e.Size.Width/2,e.Size.Height/2,e.Angle);
        DetectionOverlay2D.Marker(ctx,p,Driver,"Ellipse Center",new(e.Center.X,e.Center.Y));foreach(var point in pts)DetectionOverlay2D.Marker(ctx,p,Driver,"Input Point",point);
        ctx.Log($"拟合椭圆：中心 ({e.Center.X:0.00},{e.Center.Y:0.00}) 半径 {e.Size.Width / 2:0.00}×{e.Size.Height / 2:0.00} 角度 {e.Angle:0.000}°", false);
        return true;
    }
}

// ---------------- 几何构造 ----------------

/// <summary>1D Line：卡尺找边 + 拟合直线。</summary>
public class CaliperLineOp : IOperator
{
    public string Driver => "1D Line";

    public bool Run(OpContext ctx, ParamBag p)
    {
        DetectionOverlay2D.Begin(ctx,Driver);
        var src = ctx.Images.Get(p.Int("IM In", 0));
        if (src == null) { ctx.Log("1D直线：输入图像为空", true); return false; }
        var cal = p.Group("Caliper");
        if (cal == null) { ctx.Log("1D直线：未设置 Caliper", true); return false; }

        double Get(IReadOnlyDictionary<string, object> d, string k, double def)
            => d.TryGetValue(k, out var v) && v != null &&
               double.TryParse(v.ToString(), System.Globalization.NumberStyles.Any,
                   System.Globalization.CultureInfo.InvariantCulture, out var r) ? r : def;
        IReadOnlyDictionary<string, object> Sub(IReadOnlyDictionary<string, object> d, string k)
            => d.TryGetValue(k, out var v) && v is IReadOnlyDictionary<string, object> s ? s : null;

        var s = Sub(cal, "Start");
        var e = Sub(cal, "End");
        if (s == null || e == null) { ctx.Log("1D直线：Caliper 起点/终点缺失", true); return false; }
        var p1 = new Point2d(Get(s, "X", 0), Get(s, "Y", 0));
        var p2 = new Point2d(Get(e, "X", 0), Get(e, "Y", 0));
        var dir = cal.TryGetValue("Direction", out var dv) ? dv?.ToString() : "Down";
        var threshold = P.D(p, 50, "Threshold");
        var sigma = P.D(p, 2, "Sigma");

        using var gray = Img.ToGray8(src);
        using var blur = new Mat();
        Cv2.GaussianBlur(gray, blur, new Size(0, 0), Math.Max(0.5, sigma));

        var len = Geo.Dist(p1, p2);
        if (len < 1) { ctx.Log("1D直线：卡尺长度无效", true); return false; }

        // 搜索方向（垂直于卡尺）
        var dx = (p2.X - p1.X) / len;
        var dy = (p2.Y - p1.Y) / len;
        var (nx, ny) = dir?.ToLowerInvariant() switch
        {
            "up" => (0.0, -1.0),
            "left" => (-1.0, 0.0),
            "right" => (1.0, 0.0),
            "down" => (0.0, 1.0),
            _ => (dy, -dx) // 沿卡尺法向
        };

        var transform = AiVisionStudio.Views.ImageRoiTransform.From(p);
        const int search = 20;
        var edgePoints = new List<Point2d>();
        int samples = Math.Max(4, (int)len / 4);

        for (int i = 0; i <= samples; i++)
        {
            var t = i / (double)samples;
            var bx = p1.X + (p2.X - p1.X) * t;
            var by = p1.Y + (p2.Y - p1.Y) * t;
            double bestGrad = 0, bestOffset = 0;
            for (int k = -search; k <= search; k++)
            {
                var sample = transform.ToImage(bx + nx * k, by + ny * k);
                var x = (int)Math.Round(sample.X);
                var y = (int)Math.Round(sample.Y);
                if (x < 1 || y < 1 || x >= blur.Width - 1 || y >= blur.Height - 1) continue;
                var g = Math.Abs((int)blur.At<byte>(y, x + 1) - blur.At<byte>(y, x - 1))
                      + Math.Abs((int)blur.At<byte>(y + 1, x) - blur.At<byte>(y - 1, x));
                if (g > bestGrad) { bestGrad = g; bestOffset = k; }
            }
            if (bestGrad >= threshold)
                edgePoints.Add(transform.ToImage(bx + nx * bestOffset, by + ny * bestOffset));
        }

        if (edgePoints.Count < 2) { ctx.Log($"1D直线：有效边缘点 {edgePoints.Count} 个，未找到直线", true); return false; }

        var fit = LineFitOp.FitLine(edgePoints);
        var ang = Math.Atan2(fit.vy, fit.vx) * 180 / Math.PI;
        ctx.Vars.Set("1DLine.StartX", fit.x);
        ctx.Vars.Set("1DLine.StartY", fit.y);
        ctx.Vars.Set("1DLine.Vx", fit.vx);
        ctx.Vars.Set("1DLine.Vy", fit.vy);
        ctx.Vars.Set("1DLine.Angle", ang);
        ctx.Vars.Set("1DLine.Count", edgePoints.Count);
        var positions=edgePoints.Select(q=>(q.X-fit.x)*fit.vx+(q.Y-fit.y)*fit.vy).ToArray();var a=new Point2d(fit.x+positions.Min()*fit.vx,fit.y+positions.Min()*fit.vy);var b=new Point2d(fit.x+positions.Max()*fit.vx,fit.y+positions.Max()*fit.vy);
        ctx.Vars.Set("Segment",new SegmentObj{X1=a.X,Y1=a.Y,X2=b.X,Y2=b.Y});
        DetectionOverlay2D.Segment(ctx,p,Driver,"Segment",a,b);DetectionOverlay2D.Marker(ctx,p,Driver,"Mid Point",new((a.X+b.X)/2,(a.Y+b.Y)/2));DetectionOverlay2D.Marker(ctx,p,Driver,"End Point",a);DetectionOverlay2D.Marker(ctx,p,Driver,"End Point",b);
        ctx.Log($"1D直线：边缘点 {edgePoints.Count}，角度 {ang:0.000}°，过点 ({fit.x:0.00},{fit.y:0.00})", false);
        return true;
    }
}

/// <summary>两条线/点的几何构造（中垂线、平行线、垂线、角平分线）。</summary>
public class GeometryConstructOp : IOperator
{
    private readonly string _driver;
    private readonly string _kind;

    public GeometryConstructOp(string driver, string kind) { _driver = driver; _kind = kind; }
    public string Driver => _driver;

    public bool Run(OpContext ctx, ParamBag p)
    {
        DetectionOverlay2D.Begin(ctx,Driver);
        (Point2d a,Point2d b) Read(params string[] keys)=>Geo.Segment(p,keys.FirstOrDefault(p.Has)??keys[0]);
        Point2d a,b;
        string prefix;
        if(_kind=="bisector")
        {
            var first = Read("Segment1 Input", "Line 1 Input");
            var second = Read("Segment2 Input", "Line 2 Input");
            if (!Geometry2DMath.Intersection(first.a, first.b, second.a, second.b, out a))
                throw new InvalidOperationException("角平分线输入平行或长度无效");

            var firstAngle = OutwardAngle(first, a);
            var secondAngle = OutwardAngle(second, a);
            var angle = firstAngle + Math.IEEERemainder(secondAngle - firstAngle, 2 * Math.PI) / 2;
            var length = Math.Max(Geo.Dist(first.a, first.b), Geo.Dist(second.a, second.b));
            b = new(a.X + length * Math.Cos(angle), a.Y + length * Math.Sin(angle));
            prefix = "Bisector";
            DetectionOverlay2D.Segment(ctx,p,Driver,"Segment1 Overlay",first.a,first.b);DetectionOverlay2D.Segment(ctx,p,Driver,"Segment2 Overlay",second.a,second.b);DetectionOverlay2D.Segment(ctx,p,Driver,"Angle Bisector",a,b);DetectionOverlay2D.Marker(ctx,p,Driver,"Intersection Point",a);
        }
        else if(_kind=="middle")
        {
            var first=Read("First Line","Line 1 Input");var second=Read("Second Line","Line 2 Input");
            if((first.b.X-first.a.X)*(second.b.X-second.a.X)+(first.b.Y-first.a.Y)*(second.b.Y-second.a.Y)<0)second=(second.b,second.a);
            a=new((first.a.X+second.a.X)/2,(first.a.Y+second.a.Y)/2);b=new((first.b.X+second.b.X)/2,(first.b.Y+second.b.Y)/2);prefix="MiddleLine";
            DetectionOverlay2D.Segment(ctx,p,Driver,"First Line Overlay",first.a,first.b);DetectionOverlay2D.Segment(ctx,p,Driver,"Second Line Overlay",second.a,second.b);DetectionOverlay2D.Segment(ctx,p,Driver,"Middle Line Overlay",a,b);
        }
        else
        {
            var input=Read("Segment Input","Line Input");var length=Geo.Dist(input.a,input.b);if(length<1e-12)throw new InvalidOperationException("输入线段长度无效");
            var nx=-(input.b.Y-input.a.Y)/length;var ny=(input.b.X-input.a.X)/length;var point=Geo.Point(p,"Point Input");
            DetectionOverlay2D.Segment(ctx,p,Driver,"Segment Overlay",input.a,input.b);DetectionOverlay2D.Marker(ctx,p,Driver,"Point Overlay",point);
            if(_kind=="parallel")
            {
                var offset=P.D(p,10,"Offset","Distance");
                if(p.Str("Calculation Type").Contains("point",StringComparison.OrdinalIgnoreCase))offset=(point.X-input.a.X)*nx+(point.Y-input.a.Y)*ny;
                a=new(input.a.X+offset*nx,input.a.Y+offset*ny);b=new(input.b.X+offset*nx,input.b.Y+offset*ny);prefix="Parallel";
                DetectionOverlay2D.Segment(ctx,p,Driver,"Segment1 Result Overlay",a,b);DetectionOverlay2D.Segment(ctx,p,Driver,"Segment2 Result Overlay",new(input.a.X-offset*nx,input.a.Y-offset*ny),new(input.b.X-offset*nx,input.b.Y-offset*ny));
            }
            else
            {
                var foot=Geo.PointToLine(point,input.a,input.b).foot;a=point;b=foot;if(Geo.Dist(a,b)<1e-12)b=new(a.X+length*nx,a.Y+length*ny);prefix="Perp";
                DetectionOverlay2D.Marker(ctx,p,Driver,"Perpendicular Foot",foot);
            }
            DetectionOverlay2D.Segment(ctx,p,Driver,"Segment Result Overlay",a,b);
        }
        if(Geo.Dist(a,b)<1e-12)throw new InvalidOperationException("结果线段长度为零");
        ctx.Vars.Set("Segment",new SegmentObj{X1=a.X,Y1=a.Y,X2=b.X,Y2=b.Y});
        ctx.Vars.Set(prefix+".StartX",a.X);ctx.Vars.Set(prefix+".StartY",a.Y);ctx.Vars.Set(prefix+".EndX",b.X);ctx.Vars.Set(prefix+".EndY",b.Y);ctx.Vars.Set(prefix+".X",a.X);ctx.Vars.Set(prefix+".Y",a.Y);ctx.Vars.Set(prefix+".Angle",Geo.AngleDeg(a,b));
        ctx.Log(Driver+"：已发布结果线段",false);return true;
    }

    private static double OutwardAngle((Point2d a, Point2d b) segment, Point2d vertex)
    {
        var (start, end) = segment;
        // Use the arm that extends farther from the vertex, regardless of the drag direction.
        var difference = Geo.Dist(vertex, end) - Geo.Dist(vertex, start);
        bool towardEnd = Math.Abs(difference) <= 1e-12 * Geo.Dist(start, end)
            ? end.X > start.X || (end.X == start.X && end.Y > start.Y)
            : difference > 0;
        return towardEnd ? Math.Atan2(end.Y - start.Y, end.X - start.X)
                         : Math.Atan2(start.Y - end.Y, start.X - end.X);
    }
}

// ---------------- ROI / 匹配 ----------------

/// <summary>两条直线的交点（2D Line Intersection）。</summary>
public class LineIntersectionOp : IOperator
{
    public string Driver => "2D Line Intersection";

    private static (Point2d a, Point2d b) Seg(ParamBag p, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (p.Bound(k) is SegmentObj) return Geo.Segment(p, k);
            if (p.Group(k) != null) return Geo.Segment(p, k);
        }
        return (new Point2d(0, 0), new Point2d(0, 0));
    }

    public bool Run(OpContext ctx, ParamBag p)
    {
        DetectionOverlay2D.Begin(ctx,Driver);
        // 原版参数名是 First Line / Second Line；其它版本用 Line 1 Input 等
        var (a1, b1) = Seg(p, "First Line", "Line 1 Input", "Line 1", "Caliper 1", "Line A");
        var (a2, b2) = Seg(p, "Second Line", "Line 2 Input", "Line 2", "Caliper 2", "Line B");
        if (Geo.Dist(a1, b1) < 1e-9 || Geo.Dist(a2, b2) < 1e-9)
        {
            ctx.Log($"直线交点：直线长度无效（L1={Geo.Dist(a1, b1):0.###} L2={Geo.Dist(a2, b2):0.###} 绑定={p.Bindings.Count}）", true);
            return false;
        }

        double x1 = a1.X, y1 = a1.Y, x2 = b1.X, y2 = b1.Y;
        double x3 = a2.X, y3 = a2.Y, x4 = b2.X, y4 = b2.Y;
        var den = (x1 - x2) * (y3 - y4) - (y1 - y2) * (x3 - x4);
        if (Math.Abs(den) < 1e-9)
        {
            ctx.Log("直线交点：两线平行，无交点", true);
            return false;
        }
        var px = ((x1 * y2 - y1 * x2) * (x3 - x4) - (x1 - x2) * (x3 * y4 - y3 * x4)) / den;
        var py = ((x1 * y2 - y1 * x2) * (y3 - y4) - (y1 - y2) * (x3 * y4 - y3 * x4)) / den;

        ctx.Vars.Set("Intersection.X", px);
        ctx.Vars.Set("Intersection.Y", py);
        ctx.Vars.Set("Intersection",new PointObj{X=px,Y=py});
        DetectionOverlay2D.Segment(ctx,p,Driver,"First Line Overlay",a1,b1);DetectionOverlay2D.Segment(ctx,p,Driver,"Second Line Overlay",a2,b2);DetectionOverlay2D.Marker(ctx,p,Driver,"Line Intersection",new(px,py));
        ctx.Log($"直线交点：({px:0.000}, {py:0.000})", false);
        return true;
    }
}

/// <summary>灰度与形状模板匹配。</summary>
public class ShapeMatchOp : IOperator
{
    public string Driver => "Basic Shape Match";

    // One decoded template per operation. Compare file contents so an overwritten
    // model takes effect even when its filename, length and timestamp are unchanged.
    private sealed class CachedTemplate : IDisposable
    {
        private byte[] content;
        private Mat model, mask;
        private (bool Shape, int High, int Length, bool Silhouette, int Low, string Mode) contourKey;
        private Point[][] contours;

        internal Point[][] Paths(byte[] bytes, Mat source, Mat valid, bool shape, ParamBag p)
        {
            if (!shape && !p.Bool("Display Contours")) return [];
            var key = (shape, p.Int("Edge Threshold"), p.Int("Min Contour Length", 10),
                p.Bool("Silhouette Only", true), p.Int("Edge Low"), p.Str("Outline Mode", "LegacyOutline"));
            lock (this)
            {
                bool current = content != null && bytes.AsSpan().SequenceEqual(content);
                if (current && contours != null && key == contourKey) return contours;
                Point[][] paths;
                if (shape)
                    paths = TemplateSearch.Contours(source, key.Item2, key.Item3, key.Item4, key.Item5, key.Item6);
                else
                {
                    using var edges = new Mat();
                    Cv2.Canny(source, edges, 50, 150);
                    Cv2.FindContours(edges, out paths, out _, RetrievalModes.List, ContourApproximationModes.ApproxNone);
                }
                paths = TemplateSearch.ClipPaths(paths, valid);
                if (current) (contourKey, contours) = (key, paths);
                return paths;
            }
        }

        internal (Mat Model, Mat Mask) Read(OpContext context, string path, byte[] bytes, string approvedHash)
        {
            lock (this)
            {
                if (content == null || !bytes.AsSpan().SequenceEqual(content))
                {
                    using var decoded = approvedHash == null
                        ? DecodeTemplate(context, path, bytes)
                        : CheckedModel(context, (approvedHash, bytes));
                    using var alpha = TemplateSearch.ReadMask(bytes);
                    // Vendor models may refer to an external source image.
                    if (decoded.Empty() || bytes.AsSpan().StartsWith("S_Model"u8))
                        return (decoded.Clone(), alpha?.Clone());
                    Dispose();
                    model = View(decoded);
                    mask = View(alpha);
                    content = bytes;
                }
                return (View(model), View(mask));
            }
        }

        private static Mat View(Mat source) => source == null ? null : new Mat(source, new Rect(0, 0, source.Width, source.Height));

        public void Dispose()
        {
            model?.Dispose();
            mask?.Dispose();
            content = null;
            contours = null;
        }
    }

    public bool Run(OpContext ctx, ParamBag p)
    {
        DetectionOverlay2D.Begin(ctx,Driver);
        var src = ctx.Images.Get(p.Int("IM In", 0));
        if (src == null) { ctx.Log("形状匹配：输入图像为空", true); return false; }
        var requestedModel=p.Str("Model File");
        if(string.IsNullOrWhiteSpace(requestedModel))throw new ArgumentException("请先用模板创建工具绘制区域并保存，再选择模板文件或绑定其 Model File 输出");
        var modelPath = ctx.ResolvePath(requestedModel);
        var plan = ctx.Replay?.Plan ?? ctx.Inspection?.Multi?.Plan;
        if (plan == null && (string.IsNullOrEmpty(modelPath) || !File.Exists(modelPath)))
        {
            // 原工程里可能存的是作者机器的绝对路径，回退到当前工程目录同名文件
            var name = string.IsNullOrEmpty(modelPath) ? null : Path.GetFileName(modelPath);
            var alt = name != null ? Path.Combine(ctx.ProjectDir ?? ".", name) : null;
            if (alt != null && File.Exists(alt)) modelPath = alt;
            else
            {
                ctx.Log($"形状匹配：模板文件不存在 {modelPath}", true);
                return false;
            }
        }

        // Matching only reads the input. Keep submatrices isolated for OpenCV border handling.
        using var gray = src.Type() == MatType.CV_8UC1 && !src.IsSubmatrix()
            ? new Mat(src, new Rect(0, 0, src.Width, src.Height)) : Img.ToGray8(src);
        // Validate the path on every call, even on a cache hit. Image, mask and origin share the pinned bytes.
        var approved = plan?.Model(modelPath);
        var bytes = approved?.Data ?? File.ReadAllBytes(modelPath);
        var cache = ctx.GetOrCreateScopedResource("match-template/" + ctx.OperationUuid, () => new CachedTemplate());
        var decoded = cache.Read(ctx, modelPath, bytes, approved?.Hash);
        using var model = decoded.Model;
        using var valid = decoded.Mask;
        if (model.Empty()) { ctx.Log("形状匹配：模板解码失败", true); return false; }
        Cv2.MeanStdDev(model,out _,out var modelDeviation,valid);
        if(modelDeviation.Val0<1e-6)throw new ArgumentException("模板没有灰度变化，无法进行相关匹配，请重新选择包含目标特征的区域");
        bool allowBorder = p.Str("Match Method", "Gray") == "Shape" && p.Bool("Allow Border");
        if (!allowBorder && !p.Bool("Scale Search") && (model.Width > gray.Width || model.Height > gray.Height))
        {
            ctx.Log("形状匹配：模板大于图像", true);
            return false;
        }

        var timer = System.Diagnostics.Stopwatch.StartNew();
        bool shape = p.Str("Match Method", "Gray") switch
        {
            "Shape" => true, "Gray" => false, _ => throw new ArgumentException("未知匹配方式")
        };
        string key = shape ? "Shape " : "";
        double start = p.Dbl(shape ? "Shape Start Angle" : "Gray Start Angle", shape ? -180 : 0);
        double end = p.Dbl(shape ? "Shape End Angle" : "Gray End Angle", shape ? 180 : 0);
        double minScore = p.Dbl(key + "Min Score", shape ? .7 : .6);
        if (!double.IsFinite(minScore) || minScore < 0 || minScore > 1)
            throw new ArgumentException("匹配最小分数必须在0到1之间");
        int maximum = p.Int(key + "Num Matches", 1);
        maximum = maximum <= 0 ? 1000 : Math.Min(1000, maximum);
        bool checkCount = p.Bool("Check Count");
        int lower = p.Int("Count Lower", 1), upper = p.Int("Count Upper", 1);
        if (checkCount && (lower < 1 || upper < lower || upper > 1000))
            throw new ArgumentException("数量判定范围无效，最少允许个数应不大于最多允许个数，范围为 1～1000");
        int limit = checkCount ? Math.Max(maximum, upper + 1) : maximum;
        int timeout = p.Int("Match Timeout");
        if (timeout is < 0 or > 600000) throw new ArgumentException("搜索超时应为 0～600000 毫秒");
        double step = p.Dbl(shape ? "Shape Angle Step" : "Gray Angle Step");
        if (!double.IsFinite(step) || step != 0 && (step < .1 || step > 90))
            throw new ArgumentException("粗搜步长应为 0（自动）或 0.1～90 度");
        int levels = p.Bool("Limit Levels") ? p.Int("Num Levels", 4) : 6;
        if (levels is < 1 or > 10) throw new ArgumentException("金字塔层级应为 1～10");
        if (!Enum.TryParse<TemplateSearch.Profile>(p.Str("Search Profile", "Balanced"), out var profile) || !Enum.IsDefined(profile))
            throw new ArgumentException("未知匹配模式");
        var precision = new TemplateSearch.Precision(step, levels, p.Bool("Sub Pixel") || profile == TemplateSearch.Profile.Accurate, profile);
        if (shape)
        {
            precision = precision with { Contrast = p.Int("Search Contrast"), Grain = p.Str("Feature Grain", "AutoGrain"),
                Partial = p.Bool("Partial Match"), Border = allowBorder, Visible = p.Int("Visible Percent", 70) };
            if (precision.Contrast is < 0 or > 1020 || precision.Visible is < 30 or > 100)
                throw new ArgumentException("搜索最小对比度范围为 0～1020，可见比例范围为 30～100%");
        }
        double overlap = Math.Clamp(p.Dbl(key + "Max Overlap", .5), 0, .99);
        using var mask = p.Bool("Use Region") ? BlobDetectOp.RegionMask(gray.Size(), p.Raw("Region"), p) : null;
        if (mask != null && Cv2.CountNonZero(mask) == 0) throw new ArgumentException("模板搜索区域没有有效像素，请重新绘制区域");
        var paths = cache.Paths(bytes, model, valid, shape, p);
        TemplateSearch.Presence presence = null;
        List<TemplateSearch.Hit> hits;
        TemplateSearch.Hit? candidate = null;
        void Observe(TemplateSearch.Hit hit)
        {
            if (candidate == null || hit.Score > candidate.Value.Score) candidate = hit;
        }
        using (var deadline = timeout > 0 ? CancellationTokenSource.CreateLinkedTokenSource(ctx.CancellationToken) : null)
        {
            var token = deadline?.Token ?? ctx.CancellationToken;
            deadline?.CancelAfter(timeout);
            try
            {
                if (shape && p.Bool("Presence Check"))
                    presence = new(gray, model, valid, mask, paths, p);
                hits = presence?.Unusable == true ? [] :
                    SearchScales(gray, model, mask, valid, paths, shape, start, end, minScore, overlap, limit, precision, p, token, Observe, presence);
                if (presence != null && !presence.Unusable && hits.Count == 0 &&
                    (presence.Light || presence.Motion || p.Bool("Presence Occlusion", true)))
                {
                    using var enhanced = new Mat();
                    presence.Enhance(gray, enhanced);
                    var retry = p.Bool("Presence Occlusion", true) && !precision.Partial ?
                        precision with { Partial = true, Visible = Math.Max(precision.Border ? precision.Visible : 0, presence.Minimum) } : precision;
                    hits = SearchScales(enhanced, model, mask, valid, paths, shape, start, end, minScore, overlap, limit, retry, p, token, Observe, presence);
                }
                token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (!ctx.CancellationToken.IsCancellationRequested && deadline?.IsCancellationRequested == true)
            {
                throw new TimeoutException($"模板搜索超过 {timeout} 毫秒，未输出定位结果");
            }
        }
        // Only output coordinates move. Search, rectangles and contours stay centered.
        var origin = TemplateOrigin.Read(bytes, model.Width, model.Height);
        Dictionary<string, object> referencePose = null;
        ctx.Vars.Set("Reference Point", null);
        ctx.Vars.Set("Reference Point Status", "模板缺少原图坐标，请在示教图中重新框选并保存模板");
        if (TemplateOrigin.ReadCropOffset(bytes) is {} crop)
        {
            var reference = origin ?? new Point2d(model.Width / 2d, model.Height / 2d);
            referencePose = new Dictionary<string, object>
            {
                ["Point"] = DetectionOverlay2D.XY(crop.X + reference.X, crop.Y + reference.Y),
                ["Angle"] = 0d,
                ["ScaleX"] = 1d,
                ["ScaleY"] = 1d
            };
            ctx.Vars.Set("Reference Point", referencePose);
            ctx.Vars.Set("Reference Point Status", "可用");
        }
        Point2d Locate(TemplateSearch.Hit hit)
        {
            if (origin is not {} point) return new(hit.X, hit.Y);
            var (sin, cos) = Math.SinCos(hit.Angle * Math.PI / 180);
            double dx = (point.X - model.Width / 2d) * hit.Scale;
            double dy = (point.Y - model.Height / 2d) * hit.Scale;
            return new(hit.X + dx * cos - dy * sin, hit.Y + dx * sin + dy * cos);
        }
        string state = presence?.Confirm(ctx,p,hits,modelPath);
        int detected = hits.Count;
        bool countOK = !checkCount || detected >= lower && detected <= upper;
        if (detected > maximum) hits.RemoveRange(maximum, detected - maximum);
        hits = p.Str("Match Order", "BestScore") switch
        {
            "BestScore" => hits,
            "LeftFirst" => hits.OrderBy(r => r.X).ToList(),
            "RightFirst" => hits.OrderByDescending(r => r.X).ToList(),
            "TopFirst" => hits.OrderBy(r => r.Y).ToList(),
            "BottomFirst" => hits.OrderByDescending(r => r.Y).ToList(),
            "NearestCenter" => hits.OrderBy(r => Math.Pow(r.X - gray.Width / 2d, 2) + Math.Pow(r.Y - gray.Height / 2d, 2)).ToList(),
            _ => throw new ArgumentException("未知的匹配结果排序方式")
        };
        var matched = new List<object>();
        var fiducials = new List<object>();
        foreach (var hit in hits)
        {
            var center = Locate(hit);
            var xy = DetectionOverlay2D.XY(center.X, center.Y);
            matched.Add(new Dictionary<string,object> { ["Center"] = xy, ["Score"] = hit.Score, ["Angle"] = hit.Angle, ["Scale"] = hit.Scale });
            var pose = new Dictionary<string,object> { ["Point"] = xy, ["Angle"] = hit.Angle, ["ScaleX"] = hit.Scale, ["ScaleY"] = hit.Scale, ["Score"] = hit.Score };
            if (referencePose != null) pose["Reference Point"] = referencePose;
            fiducials.Add(pose);
            DetectionOverlay2D.Marker(ctx, p, Driver, "Display Center Point", center);
            if (p.Bool("Display Rect Region"))
                DetectionOverlay2D.Add(ctx, p, Driver, "rect2d", DetectionOverlay2D.Rect(new RotatedRect(
                    new((float)hit.X, (float)hit.Y), new((float)(model.Width * hit.Scale), (float)(model.Height * hit.Scale)), (float)hit.Angle)), "Display Rect Region Attribute");
            if (!p.Bool("Display Contours")) continue;
            var (sin, cos) = Math.SinCos(hit.Angle * Math.PI / 180);
            object Transform(Point q)
            {
                double x = (q.X - model.Width / 2d) * hit.Scale, y = (q.Y - model.Height / 2d) * hit.Scale;
                return DetectionOverlay2D.XY(hit.X + x * cos - y * sin, hit.Y + x * sin + y * cos);
            }
            foreach (var path in paths.Where(c => c.Length > 1))
                DetectionOverlay2D.Add(ctx, p, Driver, "trace2d", new() { ["Points"] = path.Select(Transform).ToArray() }, "Display Contours Attribute");
        }
        bool ok = hits.Count > 0;
        var best = hits.FirstOrDefault();
        if (presence != null)
        {
            var evidence = ok ? presence.Accepted[best] : presence.Rejected;
            ctx.Vars.Set("FeatureCoverage", evidence.Coverage);
            ctx.Vars.Set("KeyRegionCoverage", evidence.Regions);
            ctx.Vars.Set("MatchConfidence", ok ? evidence.Confidence : 0d);
        }
        var location = Locate(best);
        var vars = ctx.Vars;
        vars.Set("ShapeMatch.Score", best.Score);
        vars.Set("ShapeMatch.X", ok ? location.X : null);
        vars.Set("ShapeMatch.Y", ok ? location.Y : null);
        vars.Set("ShapeMatch.Angle", best.Angle);
        vars.Set("MatchMethod", shape ? "基于形状" : "基于灰度");
        vars.Set("Score", best.Score);
        vars.Set("ShapeMatch.OffsetX", ok ? location.X - gray.Width / 2d : null);
        vars.Set("ShapeMatch.OffsetY", ok ? location.Y - gray.Height / 2d : null);
        vars.Set("Center", ok ? new PointObj { X = location.X, Y = location.Y } : null);
        vars.Set("Matches", matched);
        vars.Set("Matched Num", hits.Count);
        vars.Set("FiducialPoint Array", fiducials);
        vars.Set("FiducialPoint", fiducials.FirstOrDefault());
        vars.Set("MatchStatus", ok && countOK);
        if (checkCount)
        {
            vars.Set("CountOK", countOK);
            vars.Set("DetectedCount", detected);
            vars.Set("CountLimitReached", detected == limit);
        }
        vars.Set("MatchCount", hits.Count);
        vars.Set("X", ok ? location.X : null);
        vars.Set("Y", ok ? location.Y : null);
        vars.Set("Angle", ok ? best.Angle : null);
        vars.Set("OffsetX", vars.Get("ShapeMatch.OffsetX"));
        vars.Set("OffsetY", vars.Get("ShapeMatch.OffsetY"));
        vars.Set("Scale", ok ? best.Scale : null);
        vars.Set("ShapeMatch.Scale", ok ? best.Scale : null);
        vars.Set("Width", ok ? (int)Math.Round(model.Width * best.Scale) : model.Width);
        vars.Set("Height", ok ? (int)Math.Round(model.Height * best.Scale) : model.Height);
        vars.Set("Results", matched);
        vars.Set("MatchTime", timer.Elapsed.TotalMilliseconds);
        DetectionOverlay2D.ReferencePoints(ctx, p, Driver);
        string diagnostic = "";
        if (!ok)
        {
            diagnostic = candidate is {} c
                ? $"最高候选 {c.Score:0.000}，要求 {minScore:0.000}，角度 {c.Angle:0.##}°，缩放 {c.Scale:0.###}。"
                : "没有有效候选。";
            var hints = new List<string>();
            if (candidate is {} peak)
            {
                if (p.Bool("Scale Search") && p.Dbl("Scale Minimum", .9) < p.Dbl("Scale Maximum", 1.1))
                {
                    if (Math.Abs(peak.Scale - p.Dbl("Scale Maximum", 1.1)) < 1e-6) hints.Add("候选接近缩放上限，可扩大上限");
                    if (Math.Abs(peak.Scale - p.Dbl("Scale Minimum", .9)) < 1e-6) hints.Add("候选接近缩放下限，可降低下限");
                }
                if (end > start && end-start < 360 && Math.Min(end-peak.Angle, peak.Angle-start) < .1)
                    hints.Add("候选在角度边界，检查角度范围");
            }
            if (hints.Count == 0 && candidate is {} close && minScore - close.Score < .03)
                hints.Add("候选接近阈值，建议对比合格与不合格样本的分数");
            if (hints.Count == 0)
            {
                Cv2.MeanStdDev(gray, out _, out var spread, mask);
                if (spread.Val0 < 3) hints.Add("搜索区域灰度变化很小，检查曝光和目标是否入镜");
                else if (shape)
                {
                    using var median = new Mat();
                    using var residual = new Mat();
                    Cv2.MedianBlur(gray, median, 3);
                    Cv2.Absdiff(gray, median, residual);
                    if (Cv2.Mean(residual, mask).Val0 > 10) hints.Add("图像高频变化较强，检查噪声或纹理干扰");
                }
            }
            if (hints.Count == 0)
                hints.Add(mask != null ? "检查搜索区域是否包含目标中心" :
                    precision.Partial || precision.Border ? "检查可见特征比例和遮挡范围" :
                    shape ? "检查目标尺寸、搜索对比度和工件是否出画" : "检查灰度对比度、角度和尺寸范围");
            diagnostic += string.Join("，", hints);
            ctx.OperationSummary = diagnostic;
        }
        if (presence != null)
        {
            diagnostic = $"{state}，{presence.Quality}。" + (state == "等待确认" ? "请继续采集新帧" :
                state == "无法判定" ? "请检查曝光与清晰度后重新采图" :
                !ok && presence.Rejected.Confidence > 0 ? "特征覆盖率或关键区域验证未通过" : diagnostic);
            ctx.OperationSummary = diagnostic;
        }
        vars.Set("MatchDiagnostic", diagnostic);
        vars.Set("CandidateScore", ok ? null : candidate?.Score);
        vars.Set("CandidateAngle", ok ? null : candidate?.Angle);
        vars.Set("CandidateScale", ok ? null : candidate?.Scale);
        if (!countOK && state is not ("无法判定" or "等待确认"))
        {
            var reason = $"数量判定 NG，检测到{(detected == limit ? "至少" : "")} {detected} 个，要求 {lower}～{upper} 个";
            if (!ok) reason += "。" + diagnostic;
            vars.Set("MatchDiagnostic", reason);
            ctx.OperationSummary = reason;
            ctx.Log(reason, true);
            return false;
        }
        ctx.Log(ok ? $"模板匹配：分数 {best.Score:0.000}，定位点 ({location.X:0.0},{location.Y:0.0})，角度 {best.Angle:0.##}°" : (presence == null ? "模板匹配：未找到目标。" : "模板匹配：") + diagnostic, !ok);
        // Only a confirmed miss may follow the active shot policy.
        if (state is "等待确认" or "无法判定") return false;
        return ok || ctx.NoDetection();
    }

    // Approved content stays fixed through the part. Only make a temporary Mat header per point.
    private static Mat CheckedModel(OpContext ctx, (string Hash, byte[] Data) model)
    {
        var cached = ctx.GetOrCreateResource("approved-ncc/" + model.Hash,
            () => Cv2.ImDecode(model.Data, ImreadModes.Grayscale));
        return new Mat(cached, new Rect(0, 0, cached.Width, cached.Height));
    }

    // Use the silhouette only to prioritize scales for an isolated part. Matching
    // still searches all positions and angles and verifies the original gradients.
    private static double? EstimatePartScale(Mat image, Point[][] paths)
    {
        if (paths is not { Length: > 0 } || image.Type() != MatType.CV_8UC1) return null;
        var outer = paths.MaxBy(path => Cv2.ContourArea(path));
        Cv2.MinEnclosingCircle(outer, out _, out float reference);
        if (reference < 40) return null;
        using var binary = new Mat();
        Cv2.GaussianBlur(image, binary, new Size(5, 5), 1.1);
        Cv2.Threshold(binary, binary, 0, 255, ThresholdTypes.Otsu | ThresholdTypes.Binary);
        using var inner = new Mat(binary, new Rect(1, 1, binary.Width - 2, binary.Height - 2));
        if (Cv2.CountNonZero(binary) - Cv2.CountNonZero(inner) > binary.Width + binary.Height - 2)
            Cv2.BitwiseNot(binary, binary);
        Cv2.FindContours(binary, out Point[][] parts, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        double area = Cv2.ContourArea(outer);
        if (area < 100) return null;
        double? estimate = null;
        foreach (var part in parts)
        {
            if (part.Length < 3 || Cv2.ContourArea(part) < area * .05) continue;
            var box = Cv2.BoundingRect(part);
            if (estimate.HasValue || box.X == 0 || box.Y == 0 || box.Right >= image.Width || box.Bottom >= image.Height)
                return null;
            Cv2.MinEnclosingCircle(part, out _, out float radius);
            estimate = radius / reference;
        }
        return estimate;
    }

    private static List<TemplateSearch.Hit> SearchScales(Mat image, Mat model, Mat region, Mat valid,
        Point[][] paths, bool shape, double start, double end, double minScore, double overlap, int limit,
        TemplateSearch.Precision precision, ParamBag p, CancellationToken token, Action<TemplateSearch.Hit> observe, TemplateSearch.Presence presence)
    {
        bool enabled = p.Bool("Scale Search");
        double min = enabled ? p.Dbl("Scale Minimum", .9) : 1;
        double max = enabled ? p.Dbl("Scale Maximum", 1.1) : 1;
        double step = enabled ? p.Dbl("Scale Increment") : 0;
        if (!double.IsFinite(min + max + step) || min < .25 || max > 4 || max < min ||
            step != 0 && (step < .01 || step > 1))
            throw new ArgumentException("缩放比例范围为 0.25～4，最小值不能超过最大值。步长为 0（自动）或 0.01～1。");
        if (step == 0) step = precision.Mode switch
        {
            TemplateSearch.Profile.Fast => .1, TemplateSearch.Profile.Accurate => .02, _ => .05
        };
        int w = model.Width, h = model.Height;
        var ratios = new SortedSet<double> { min, max };
        if (min <= 1 && max >= 1) ratios.Add(1);
        for (int i = 1; min + i * step < max; i++) ratios.Add(Math.Round(min + i * step, 8));
        var found = new List<TemplateSearch.Hit>();
        var sizes = new HashSet<Size>();
        int radius = (int)Math.Ceiling(Math.Sqrt((double)w * w + (double)h * h) * max / 2) + 3;
        using var pyramid = new TemplateSearch.ImagePyramid(image, shape, precision.Contrast, region, radius,
            ratios.Count == 1 && precision.Mode != TemplateSearch.Profile.Accurate);
        var estimate = shape && ratios.Count > 1 && limit == 1 && region == null && presence == null &&
            !precision.Border && !precision.Partial && precision.Mode != TemplateSearch.Profile.Accurate &&
            Math.Min(image.Width, image.Height) > 2
            ? EstimatePartScale(image, paths) : null;
        // Preserve the usual order for all other scales, including ties on fallback.
        var ordered = ratios.OrderBy(s => Math.Abs(1 - s)).ToArray();
        if (estimate.HasValue)
        {
            var nearest = ordered.MinBy(s => Math.Abs(estimate.Value - s));
            ordered = ordered.OrderByDescending(s => s == nearest).ToArray();
        }
        foreach (double ratio in ordered)
        {
            token.ThrowIfCancellationRequested();
            int width = (int)Math.Round(w * ratio), height = (int)Math.Round(h * ratio);
            var size = new Size(width, height);
            if (width < 1 || height < 1 || (!precision.Border && (width > image.Width || height > image.Height)) || !sizes.Add(size)) continue;
            using var scaled = new Mat();
            using var scaledMask = new Mat();
            var template = model;
            var included = valid;
            var contours = paths;
            if (size != model.Size())
            {
                Cv2.Resize(model, scaled, size, 0, 0, ratio < 1 ? InterpolationFlags.Area : InterpolationFlags.Linear);
                template = scaled;
                if (valid != null)
                {
                    Cv2.Resize(valid, scaledMask, size, 0, 0, ratio < 1 ? InterpolationFlags.Area : InterpolationFlags.Linear);
                    Cv2.Threshold(scaledMask, scaledMask, 254, 255, ThresholdTypes.Binary);
                    included = scaledMask;
                }
                Cv2.MeanStdDev(template, out _, out var deviation, included);
                if (deviation.Val0 < 1e-6) continue;
                if (shape)
                    contours = paths.Select(path => path.Select(q => new Point(
                        Math.Min(width - 1, (int)((q.X + .5) * width / w)),
                        Math.Min(height - 1, (int)((q.Y + .5) * height / h)))).ToArray()).ToArray();
            }
            void Track(TemplateSearch.Hit hit) => observe(hit with { Scale = ratio });
            // Keep near misses for refinement, but only publish poses meeting the original cutoff.
            double cutoff = precision.Mode == TemplateSearch.Profile.Accurate ? Math.Max(0, minScore - .12) : minScore;
            var candidates = !shape && start == 0 && end == 0 && precision.Mode != TemplateSearch.Profile.Fast
                ? GrayMatches(image, template, region, included, cutoff, overlap, limit, precision.SubPixel, token, Track)
                : TemplateSearch.Find(pyramid, template, region, contours, shape, start, end, cutoff, overlap, limit,
                    p.Str("Polarity"), precision, included, token, Track);
            found.AddRange(candidates.Select(c => c with { Scale = ratio }));
            if (estimate.HasValue && candidates.Count == 1 && candidates[0].Score >= Math.Max(.97, minScore)
                && Math.Abs(estimate.Value - ratio) <= Math.Min(step * .5, ratio * .02))
                break;
        }
        if (estimate.HasValue && found.Count > 1)
            found = found.OrderBy(c => Math.Abs(1 - c.Scale)).ThenBy(c => c.Scale).ToList();
        if (sizes.Count == 0) throw new ArgumentException("缩放后的模板无法放入图像，请调整比例范围");
        if (precision.Mode == TemplateSearch.Profile.Accurate)
        {
            TemplateSearch.Refine(found, pyramid, model, region, valid, paths, shape, precision, p.Str("Polarity"),
                start, end, min, max, step, token);
            foreach (var hit in found) observe(hit);
        }
        // Suppress duplicate detections of the same part across different scales.
        var results = new List<TemplateSearch.Hit>();
        foreach (var hit in found.Where(c => c.Score >= minScore).OrderByDescending(c => c.Score))
        {
            token.ThrowIfCancellationRequested();
            bool Duplicate(TemplateSearch.Hit other)
            {
                double small = Math.Min(hit.Scale, other.Scale), mid = (hit.Scale + other.Scale) / 2;
                double dx = Math.Clamp(w * mid - Math.Abs(hit.X - other.X), 0, w * small);
                double dy = Math.Clamp(h * mid - Math.Abs(hit.Y - other.Y), 0, h * small);
                return dx * dy > overlap * w * h * small * small;
            }
            if (!results.Any(Duplicate) && (presence == null || presence.Verify(hit))) results.Add(hit);
            if (results.Count == limit) break;
        }
        return results;
    }

    private static List<TemplateSearch.Hit> GrayMatches(Mat image, Mat model, Mat mask, Mat validPixels, double minScore,
        double overlap, int maximum, bool subPixel, CancellationToken token, Action<TemplateSearch.Hit> observe)
    {
        using var scores = new Mat();
        token.ThrowIfCancellationRequested();
        int w = model.Width, h = model.Height;
        // A region constrains template centers. Crop in score coordinates first, then
        // include the complete template footprint, even when it extends outside the ROI.
        var bounds = new Rect(0, 0, image.Width - w + 1, image.Height - h + 1);
        using var centers = mask == null ? null : new Mat(mask, new Rect(w / 2, h / 2, bounds.Width, bounds.Height));
        if (centers != null)
        {
            bounds = Cv2.BoundingRect(centers);
            if (bounds.Width == 0 || bounds.Height == 0) return [];
        }
        using var search = new Mat(image, new Rect(bounds.X, bounds.Y, bounds.Width + w - 1, bounds.Height + h - 1));
        // Score strips are disjoint. The source strips overlap by the full template
        // height minus one so matches crossing a strip boundary are evaluated once.
        int strips = Math.Min(8, Math.Min(Environment.ProcessorCount, bounds.Height / Math.Max(h, 256)));
        if (validPixels != null && (long)bounds.Width * bounds.Height >= 200_000)
            strips = Math.Min(4, Math.Min(Environment.ProcessorCount, bounds.Height / 128));
        if (strips < 2 || validPixels == null && (long)bounds.Width * bounds.Height < 1_000_000)
            Cv2.MatchTemplate(search, model, scores, TemplateMatchModes.CCoeffNormed, validPixels);
        else
        {
            scores.Create(bounds.Height, bounds.Width, MatType.CV_32FC1);
            var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = strips };
            Parallel.For(0, strips, options, i =>
            {
                int top = i * bounds.Height / strips, bottom = (i + 1) * bounds.Height / strips;
                using var input = search.RowRange(top, bottom + h - 1);
                using var output = scores.RowRange(top, bottom);
                using var localMask = validPixels?.Clone();
                Cv2.MatchTemplate(input, model, output, TemplateMatchModes.CCoeffNormed, localMask);
            });
        }
        if (validPixels != null)
        {
            var values = scores.AsRows<float>();
            int height = scores.Rows;
            for (int y = 0; y < height; y++)
                foreach (ref float v in values[y])
                    if (!float.IsFinite(v) || v > 1.001f) v = -2;
                    else if (v > 1) v = 1;
        }
        token.ThrowIfCancellationRequested();
        if (centers != null)
        {
            using var valid = new Mat(centers, bounds);
            using var invalid = new Mat();
            Cv2.Compare(valid, 0, invalid, CmpTypes.EQ);
            scores.SetTo(Scalar.All(-2), invalid);
        }
        var hits = new List<TemplateSearch.Hit>();
        int rows = scores.Height, cols = scores.Width;
        while (hits.Count < maximum)
        {
            token.ThrowIfCancellationRequested();
            Cv2.MinMaxLoc(scores, out _, out var score, out _, out var pos);
            if (hits.Count == 0 && score >= -1 && double.IsFinite(score))
                observe(new(bounds.X + pos.X + w / 2d, bounds.Y + pos.Y + h / 2d, 0, score));
            if (score < minScore) break;
            double dx = 0, dy = 0;
            if (subPixel)
            {
                if (pos.X > 0 && pos.X < cols - 1)
                    dx = TemplateSearch.PeakShift(scores.At<float>(pos.Y,pos.X-1), score, scores.At<float>(pos.Y,pos.X+1));
                if (pos.Y > 0 && pos.Y < rows - 1)
                    dy = TemplateSearch.PeakShift(scores.At<float>(pos.Y-1,pos.X), score, scores.At<float>(pos.Y+1,pos.X));
            }
            hits.Add(new(bounds.X + pos.X + w / 2d + dx, bounds.Y + pos.Y + h / 2d + dy, 0, score));
            if (hits.Count == maximum) break;
            for (int y = Math.Max(0, pos.Y-h+1); y < Math.Min(rows, pos.Y+h); y++)
                for (int x = Math.Max(0, pos.X-w+1); x < Math.Min(cols, pos.X+w); x++)
                    if ((double)(w-Math.Abs(x-pos.X))*(h-Math.Abs(y-pos.Y)) > overlap*w*h) scores.Set<float>(y,x,-2);
        }
        return hits;
    }


    /// <summary>
    /// .aiv2dmodel 有两种形态：本项目自产的 BMP 字节，以及厂商 "S_Model" 二进制模型（6MB 级，OpenCV 解不出）。
    /// 后者按工程约定回退到同目录模板源图（muban.png / 模板.png），保证流程能继续执行。
    /// </summary>
    private static Mat DecodeTemplate(OpContext ctx, string modelPath, byte[] bytes)
    {
        var direct = Cv2.ImDecode(bytes, ImreadModes.Grayscale);
        if (!direct.Empty()) return direct;
        direct.Dispose();
        var vendor = bytes.Length >= 7 && System.Text.Encoding.ASCII.GetString(bytes, 0, 7) == "S_Model";
        if (!vendor) return new Mat();
        var dir = Path.GetDirectoryName(modelPath);
        if (string.IsNullOrEmpty(dir)) dir = ctx.ProjectDir ?? ".";
        var stem = Path.GetFileNameWithoutExtension(modelPath);
        var candidates = new List<string>();
        foreach (var name in new[] { stem, "muban", "模板" })
            foreach (var ext in new[] { ".png", ".bmp", ".jpg", ".jpeg", ".tif", ".tiff" })
                candidates.Add(Path.Combine(dir, name + ext));
        foreach (var file in candidates)
        {
            if (!File.Exists(file)) continue;
            var image = Cv2.ImRead(file, ImreadModes.Grayscale);
            if (image.Empty()) { image.Dispose(); continue; }
            ctx.Log($"形状匹配：厂商 S_Model 模型无法直接解码，回退使用 {Path.GetFileName(file)} 作为模板图像", false);
            return image;
        }
        throw new NotSupportedException("原版 S_Model 无法由本地NCC直接解码；请用模板创建工具重新制作，或提供同名、muban、模板源图片");
    }
}

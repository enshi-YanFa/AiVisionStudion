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
                var x = (int)Math.Round(bx + nx * k);
                var y = (int)Math.Round(by + ny * k);
                if (x < 1 || y < 1 || x >= blur.Width - 1 || y >= blur.Height - 1) continue;
                var g = Math.Abs((int)blur.At<byte>(y, x + 1) - blur.At<byte>(y, x - 1))
                      + Math.Abs((int)blur.At<byte>(y + 1, x) - blur.At<byte>(y - 1, x));
                if (g > bestGrad) { bestGrad = g; bestOffset = k; }
            }
            if (bestGrad >= threshold)
                edgePoints.Add(new Point2d(bx + nx * bestOffset, by + ny * bestOffset));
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

/// <summary>形状匹配（模板匹配，NCC）。</summary>
public class ShapeMatchOp : IOperator
{
    public string Driver => "Basic Shape Match";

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

        using var gray = Img.ToGray8(src);
        using var model = plan == null ? DecodeTemplate(ctx, modelPath, File.ReadAllBytes(modelPath))
            : CheckedModel(ctx, plan.Model(modelPath));
        if (model.Empty()) { ctx.Log("形状匹配：模板解码失败", true); return false; }
        Cv2.MeanStdDev(model,out _,out var modelDeviation);
        if(modelDeviation.Val0<1e-6)throw new ArgumentException("模板没有灰度变化，无法进行相关匹配，请重新选择包含目标特征的区域");
        if (model.Width > gray.Width || model.Height > gray.Height)
        {
            ctx.Log("形状匹配：模板大于图像", true);
            return false;
        }

        using var result = new Mat();
        ctx.CancellationToken.ThrowIfCancellationRequested();
        Cv2.MatchTemplate(gray, model, result, TemplateMatchModes.CCoeffNormed);
        ctx.CancellationToken.ThrowIfCancellationRequested();
        Cv2.MinMaxLoc(result, out _, out var maxVal, out _, out var maxLoc);
        // 坐标回到图像中心
        var cx = maxLoc.X + model.Width / 2.0;
        var cy = maxLoc.Y + model.Height / 2.0;
        var offX = cx - gray.Width / 2.0;
        var offY = cy - gray.Height / 2.0;

        var minScore = P.D(p, 0.6, "Min Score");
        if(!double.IsFinite(minScore)||minScore<0||minScore>1)throw new ArgumentException("匹配最小分数必须在0到1之间");
        ctx.Vars.Set("ShapeMatch.Score", maxVal);
        ctx.Vars.Set("ShapeMatch.X", cx);
        ctx.Vars.Set("ShapeMatch.Y", cy);
        ctx.Vars.Set("ShapeMatch.OffsetX", offX);
        ctx.Vars.Set("ShapeMatch.OffsetY", offY);
        var ok = maxVal >= minScore;
        var matched=new List<object>();
        var scores=result;
        var scoreWidth=scores.Width;var scoreHeight=scores.Height;var modelWidth=model.Width;var modelHeight=model.Height;
        if(p.Bool("Use Region"))
        {
            using var mask=BlobDetectOp.RegionMask(gray.Size(),p.Raw("Region"),p);
            if(Cv2.CountNonZero(mask)==0)throw new ArgumentException("模板搜索区域没有有效像素，请重新绘制区域");
            for(var y=0;y<scoreHeight;y++){ctx.CancellationToken.ThrowIfCancellationRequested();for(var x=0;x<scoreWidth;x++)if(mask.At<byte>(y+modelHeight/2,x+modelWidth/2)==0)scores.Set<float>(y,x,-2);}
        }
        Point[][] contours = [];
        if (p.Bool("Display Contours"))
        {
            using var modelEdges = new Mat();
            Cv2.Canny(model, modelEdges, 50, 150);
            Cv2.FindContours(modelEdges, out contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
        }
        var maximum=p.Int("Num Matches",1);if(maximum<=0)maximum=1000;
        for(var index=0;index<Math.Min(1000,maximum);index++)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            Cv2.MinMaxLoc(scores,out _,out var score,out _,out var location);if(score<minScore)break;
            var center=new Point2d(location.X+model.Width/2.0,location.Y+model.Height/2.0);
            matched.Add(new Dictionary<string,object>{{"Center",DetectionOverlay2D.XY(center.X,center.Y)},{"Score",score}});
            DetectionOverlay2D.Marker(ctx,p,Driver,"Display Center Point",center);
            if(p.Bool("Display Rect Region"))DetectionOverlay2D.Add(ctx,p,Driver,"rect2d",DetectionOverlay2D.Rect(new RotatedRect(new((float)center.X,(float)center.Y),new(model.Width,model.Height),0)),"Display Rect Region Attribute");
            if(p.Bool("Display Contours"))foreach(var contour in contours.Where(c=>c.Length>1))DetectionOverlay2D.Add(ctx,p,Driver,"trace2d",new(){{"Points",contour.Select(q=>(object)DetectionOverlay2D.XY(q.X+location.X,q.Y+location.Y)).ToArray()}},"Display Contours Attribute");
            if(index==0){cx=center.X;cy=center.Y;maxVal=score;}
            if (index + 1 >= maximum) break;
            var overlap=Math.Clamp(p.Dbl("Max Overlap",.5),0,.99);
            for(var y=Math.Max(0,location.Y-modelHeight+1);y<Math.Min(scoreHeight,location.Y+modelHeight);y++)
                for(var x=Math.Max(0,location.X-modelWidth+1);x<Math.Min(scoreWidth,location.X+modelWidth);x++)
                    if((double)(modelWidth-Math.Abs(x-location.X))*(modelHeight-Math.Abs(y-location.Y))/(modelWidth*modelHeight)>overlap)scores.Set<float>(y,x,-2);
        }
        ok=matched.Count>0;
        if(!ok){maxVal=0;cx=cy=double.NaN;}
        offX=cx-gray.Width/2.0;offY=cy-gray.Height/2.0;
        ctx.Vars.Set("ShapeMatch.Score",maxVal);ctx.Vars.Set("Score",maxVal);ctx.Vars.Set("ShapeMatch.X",ok?cx:null);ctx.Vars.Set("ShapeMatch.Y",ok?cy:null);ctx.Vars.Set("ShapeMatch.OffsetX",ok?offX:null);ctx.Vars.Set("ShapeMatch.OffsetY",ok?offY:null);
        ctx.Vars.Set("Center",ok?new PointObj{X=cx,Y=cy}:null);
        ctx.Vars.Set("Matches",matched);ctx.Vars.Set("Matched Num",matched.Count);
        // 原版把匹配结果作为定位点数组交给下游（Lua 里按 Result[i].Point.X/.Y/.Angle 取用）。
        var fiducials=new List<object>();
        foreach(var entry in matched)
        {
            var map=(Dictionary<string,object>)entry;
            var center=(Dictionary<string,object>)map["Center"];
            fiducials.Add(new Dictionary<string,object>{
                ["Point"]=new Dictionary<string,object>{["X"]=center["X"],["Y"]=center["Y"]},
                ["Angle"]=0.0,["ScaleX"]=1.0,["ScaleY"]=1.0,["Score"]=map["Score"]});
        }
        ctx.Vars.Set("FiducialPoint Array",fiducials);
        ctx.Vars.Set("FiducialPoint",fiducials.Count>0?fiducials[0]:null);
        ctx.Vars.Set("ShapeMatch.Angle",0.0);
        DetectionOverlay2D.ReferencePoints(ctx,p,Driver);
        ctx.Log($"形状匹配：分数 {maxVal:0.000}，中心 ({cx:0.0},{cy:0.0})，偏移 ({offX:0.00},{offY:0.00})", !ok);
        return ok || ctx.NoDetection();
    }

    // Approved content stays fixed through the part. Only make a temporary Mat header per point.
    private static Mat CheckedModel(OpContext ctx, (string Hash, byte[] Data) model)
    {
        var cached = ctx.GetOrCreateResource("approved-ncc/" + model.Hash,
            () => Cv2.ImDecode(model.Data, ImreadModes.Grayscale));
        return new Mat(cached, new Rect(0, 0, cached.Width, cached.Height));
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

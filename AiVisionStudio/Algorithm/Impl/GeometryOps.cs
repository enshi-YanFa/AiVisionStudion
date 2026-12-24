using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

internal static class Params2
{
    public static double Nested(ParamBag p, string group, string sub, string key, double def)
    {
        var g = p.Group(group);
        if (g == null || !g.TryGetValue(sub, out var v)) return def;
        if (v is not Dictionary<string, object> d || !d.TryGetValue(key, out var x) || x == null) return def;
        return double.TryParse(x.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var r) ? r : def;
    }

    public static bool GroupBool(ParamBag p, string group, string key, bool def)
    {
        var g = p.Group(group);
        if (g == null || !g.TryGetValue(key, out var v) || v == null) return def;
        return v is bool b ? b : bool.TryParse(v.ToString(), out var r) && r;
    }
}

/// <summary>查找线（Basic Line Find）：Region=line_caliper 的卡尺找边 + 拟合。</summary>
public class LineFindOp : IOperator
{
    public string Driver => "Basic Line Find";

    public bool Run(OpContext ctx, ParamBag p)
    {
        DetectionOverlay2D.Begin(ctx, Driver);
        var src = ctx.Images.Get(p.Int("IM In", 0));
        if (src == null) { ctx.Log("查找线：输入为空", true); return false; }

        using var gray = Img.ToGray8(src);
        using var blur = new Mat();
        Cv2.GaussianBlur(gray, blur, new Size(0, 0), 1.0);

        var minContrast = P.D(p, 10, "Min Contrast");
        var fitMethod = P.S(p, "Not Ignore", "Fit Method");

        static double N(IReadOnlyDictionary<string, object> d, string k, double def)
            => d != null && d.TryGetValue(k, out var v) && v != null &&
               double.TryParse(v.ToString(), System.Globalization.NumberStyles.Any,
                   System.Globalization.CultureInfo.InvariantCulture, out var r) ? r : def;

        var region = p.Group("Region");
        var cal = region != null && region.TryGetValue("line_caliper", out var rv) &&
                  rv is IReadOnlyDictionary<string, object> c ? c : null;

        var pts = new List<Point2d>();
        double x1, y1, x2, y2;

        var transform = AiVisionStudio.Views.ImageRoiTransform.From(p);
        if (cal != null)
        {
            var s = cal.TryGetValue("Start", out var sv) ? sv as IReadOnlyDictionary<string, object> : null;
            var e = cal.TryGetValue("End", out var ev) ? ev as IReadOnlyDictionary<string, object> : null;
            x1 = N(s, "X", 0); y1 = N(s, "Y", 0);
            x2 = N(e, "X", 0); y2 = N(e, "Y", 0);
            var count = Math.Max(4, (int)N(cal, "Caliper Count", 20));
            var height = Math.Max(2, N(cal, "Caliper Height", 30));

            var len = Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1));
            if (len < 1) { ctx.Log("查找线：卡尺长度无效", true); return false; }
            var nx = -(y2 - y1) / len;
            var ny = (x2 - x1) / len;

            for (int i = 0; i < count; i++)
            {
                var t = (i + 0.5) / count;
                var bx = x1 + (x2 - x1) * t;
                var by = y1 + (y2 - y1) * t;
                double best = 0, bestOff = 0;
                for (double off = -height / 2; off <= height / 2; off += 1)
                {
                    var sample = transform.ToImage(bx + nx * off, by + ny * off);
                    var x = (int)Math.Round(sample.X);
                    var y = (int)Math.Round(sample.Y);
                    if (x < 1 || y < 1 || x >= blur.Width - 1 || y >= blur.Height - 1) continue;
                    var gx = Math.Abs((int)blur.At<byte>(y, x + 1) - blur.At<byte>(y, x - 1));
                    var gy = Math.Abs((int)blur.At<byte>(y + 1, x) - blur.At<byte>(y - 1, x));
                    var g = gx + gy;
                    if (g > best) { best = g; bestOff = off; }
                }
                if (best >= minContrast)
                    pts.Add(transform.ToImage(bx + nx * bestOff, by + ny * bestOff));
            }
        }
        else
        {
            // 无卡尺区域：整图 Hough 兜底
            using var edges = new Mat();
            Cv2.Canny(gray, edges, 50, 150);
            var lines = Cv2.HoughLinesP(edges, 1, Math.PI / 180, 60, 40, 12);
            if (lines.Length == 0) { ctx.Log("查找线：未找到直线", true); return false; }
            var best = lines.OrderByDescending(l =>
            {
                var dx = l.P2.X - l.P1.X;
                var dy = l.P2.Y - l.P1.Y;
                return dx * dx + dy * dy;
            }).First();
            x1 = best.P1.X; y1 = best.P1.Y; x2 = best.P2.X; y2 = best.P2.Y;
            pts.Add(new Point2d(x1, y1));
            pts.Add(new Point2d(x2, y2));
        }

        if (pts.Count < 2) { ctx.Log($"查找线：有效边缘点 {pts.Count} 个，不足", true); return false; }

        var fit = LineFitOp.FitLine(pts);

        // Auto Ignore：剔除离群点后重新拟合
        if (fitMethod.Contains("Auto", StringComparison.OrdinalIgnoreCase) && pts.Count >= 5)
        {
            var dists = pts.Select(q => Math.Abs((q.X - fit.x) * fit.vy - (q.Y - fit.y) * fit.vx)).ToList();
            var mean = dists.Average();
            var std = Math.Sqrt(dists.Select(d => (d - mean) * (d - mean)).Average());
            var keep = new List<Point2d>();
            for (int i = 0; i < pts.Count; i++)
                if (dists[i] <= mean + 2.5 * std) keep.Add(pts[i]);
            if (keep.Count >= 2) { pts = keep; fit = LineFitOp.FitLine(pts); }
        }

        if (cal != null)
        {
            var start = transform.ToImage(x1, y1);
            var end = transform.ToImage(x2, y2);
            (x1, y1, x2, y2) = (start.X, start.Y, end.X, end.Y);
        }

        // 将当前图上的卡尺端点投影到拟合线上。
        var t1 = (x1 - fit.x) * fit.vx + (y1 - fit.y) * fit.vy;
        var t2 = (x2 - fit.x) * fit.vx + (y2 - fit.y) * fit.vy;
        var seg = new SegmentObj
        {
            X1 = fit.x + t1 * fit.vx,
            Y1 = fit.y + t1 * fit.vy,
            X2 = fit.x + t2 * fit.vx,
            Y2 = fit.y + t2 * fit.vy
        };

        ctx.Vars.Set("Segment", seg);
        ctx.Vars.Set("Angle", seg.Angle);
        ctx.Vars.Set("Length", seg.Length);
        ctx.Vars.Set("EdgePointCount", pts.Count);
        if (p.Bool("Display Segment", true))
            DetectionOverlay2D.Add(ctx, p, Driver, "segment2d", new() { ["Start"] = DetectionOverlay2D.XY(seg.X1, seg.Y1), ["End"] = DetectionOverlay2D.XY(seg.X2, seg.Y2) });
        if (p.Bool("Display Points")) foreach (var point in pts) DetectionOverlay2D.Point(ctx, p, Driver, point.X, point.Y);
        DetectionOverlay2D.ReferencePoints(ctx, p, Driver);
        ctx.Log($"查找线：边缘点 {pts.Count}，角度 {seg.Angle:0.000}°，长度 {seg.Length:0.0}", false);
        return true;
    }
}

/// <summary>查找圆（Basic Circle Find）：Region=circle_caliper 的环形卡尺 + 拟合。</summary>
public class CircleFindOp : IOperator
{
    public string Driver => "Basic Circle Find";

    public bool Run(OpContext ctx, ParamBag p)
    {
        DetectionOverlay2D.Begin(ctx, Driver);
        var src = ctx.Images.Get(p.Int("IM In", 0));
        if (src == null) { ctx.Log("查找圆：输入为空", true); return false; }

        using var gray = Img.ToGray8(src);
        using var blur = new Mat();
        Cv2.GaussianBlur(gray, blur, new Size(0, 0), 1.0);

        static double N(IReadOnlyDictionary<string, object> d, string k, double def)
            => d != null && d.TryGetValue(k, out var v) && v != null &&
               double.TryParse(v.ToString(), System.Globalization.NumberStyles.Any,
                   System.Globalization.CultureInfo.InvariantCulture, out var r) ? r : def;

        var region = p.Group("Region");
        var cal = region != null && region.TryGetValue("circle_caliper", out var rv) &&
                  rv is IReadOnlyDictionary<string, object> c ? c : null;

        var minContrast = P.D(p, 10, "Min Contrast");
        var pts = new List<Point2d>();
        double cx0, cy0, r0;

        var transform = AiVisionStudio.Views.ImageRoiTransform.From(p);
        if (cal != null)
        {
            var ctr = cal.TryGetValue("Center", out var cv) ? cv as IReadOnlyDictionary<string, object> : null;
            cx0 = N(ctr, "X", gray.Width / 2.0);
            cy0 = N(ctr, "Y", gray.Height / 2.0);
            r0 = N(cal, "Radius", Math.Min(gray.Width, gray.Height) / 4.0);
            var count = Math.Max(6, (int)N(cal, "Caliper Count", 20));
            var height = Math.Max(2, N(cal, "Caliper Height", 30));

            for (int i = 0; i < count; i++)
            {
                var ang = 2 * Math.PI * i / count;
                var ca = Math.Cos(ang);
                var sa = Math.Sin(ang);
                double best = 0, bestR = 0;
                for (double off = -height / 2; off <= height / 2; off += 1)
                {
                    var rr = r0 + off;
                    var sample = transform.ToImage(cx0 + ca * rr, cy0 + sa * rr);
                    var x = (int)Math.Round(sample.X);
                    var y = (int)Math.Round(sample.Y);
                    if (x < 1 || y < 1 || x >= blur.Width - 1 || y >= blur.Height - 1) continue;
                    var gx = Math.Abs((int)blur.At<byte>(y, x + 1) - blur.At<byte>(y, x - 1));
                    var gy = Math.Abs((int)blur.At<byte>(y + 1, x) - blur.At<byte>(y - 1, x));
                    var g = gx + gy;
                    if (g > best) { best = g; bestR = rr; }
                }
                if (best >= minContrast)
                    pts.Add(transform.ToImage(cx0 + ca * bestR, cy0 + sa * bestR));
            }
        }
        else
        {
            using var blurred2 = new Mat();
            Cv2.MedianBlur(gray, blurred2, 5);
            var circles = Cv2.HoughCircles(blurred2, HoughModes.Gradient, 1, 30, 100, 30, 5, 500);
            if (circles.Length == 0) { ctx.Log("查找圆：未找到圆", true); return ctx.NoDetection(); }
            var best = circles.OrderByDescending(x => x.Radius).First();
            cx0 = best.Center.X; cy0 = best.Center.Y; r0 = best.Radius;
            for (int i = 0; i < 24; i++)
            {
                var ang = 2 * Math.PI * i / 24;
                pts.Add(new Point2d(cx0 + Math.Cos(ang) * r0, cy0 + Math.Sin(ang) * r0));
            }
        }

        if (pts.Count < 3) { ctx.Log($"查找圆：有效边缘点 {pts.Count} 个，不足", true); return ctx.NoDetection(); }

        var fit = CircleFitOp.Fit(pts);
        var circle = new CircleObj { CenterX = fit.cx, CenterY = fit.cy, Radius = fit.r };
        ctx.Vars.Set("Circle", circle);
        ctx.Vars.Set("Center", new PointObj { X = fit.cx, Y = fit.cy });
        ctx.Vars.Set("Radius", fit.r);
        ctx.Vars.Set("EdgePointCount", pts.Count);
        if (p.Bool("Display Circle", true))
            DetectionOverlay2D.Add(ctx, p, Driver, "circle2d", new() { ["Center"] = DetectionOverlay2D.XY(fit.cx, fit.cy), ["Radius"] = fit.r });
        if (p.Bool("Display Points")) foreach (var point in pts) DetectionOverlay2D.Point(ctx, p, Driver, point.X, point.Y);
        DetectionOverlay2D.ReferencePoints(ctx, p, Driver);
        ctx.Log($"查找圆：圆心 ({fit.cx:0.00},{fit.cy:0.00}) R={fit.r:0.00}（{pts.Count} 点）", false);
        return true;
    }
}

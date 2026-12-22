using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>图像像素坐标。圆用 A 表示圆心，线段用 A、B 表示两个端点。</summary>
internal sealed record PairFeature(Point2d A, Point2d B, double Radius = 0)
{
    internal static PairFeature Circle(Point2d center, double radius) => new(center, center, radius);
    internal bool IsCircle => Radius > 0;
    internal double Length => A.DistanceTo(B);
    internal Point2d Middle => (A + B) * .5;
    internal Point2d Projection(Point2d p)
    {
        var v = B - A;
        return A + v * Math.Clamp((p - A).DotProduct(v) / v.DotProduct(v), 0, 1);
    }
    internal double EdgeDistance(Point2d p) => IsCircle ? Math.Abs(p.DistanceTo(A) - Radius) : p.DistanceTo(Projection(p));
    internal bool SameEdge(PairFeature other)
    {
        if (other == null || IsCircle != other.IsCircle) return false;
        if (IsCircle) return A.DistanceTo(other.A) < 1 && Math.Abs(Radius - other.Radius) < 1;
        var shorter = Length < other.Length ? this : other;
        var longer = shorter == this ? other : this;
        return longer.EdgeDistance(shorter.Middle) < 1 && Geo.LineAngle(A, B, other.A, other.B) < 1 &&
               Geo.PointToLine(shorter.A, longer.A, longer.B).dist < 1 &&
               Geo.PointToLine(shorter.B, longer.A, longer.B).dist < 1;
    }
}

internal static class DistancePair
{
    internal const string Circles = "Basic C2C Measure", Lines = "Basic L2L Measure";
    internal const string Mode = "Line Distance Mode", Shortest = "线段最短距离", Baseline = "中点到基准线";
    internal const string Range = "Search Range", Contrast = "Min Contrast";
    internal static string Name(bool circle, int n) => (circle ? "圆 " : "线 ") + n;
    internal static string Input(bool circle, int n) => (circle ? "Circle" : "Line") + n + " Input";
    internal static string Legacy(bool circle, int n) => (circle ? "Circle " : "Line ") + n + " Input";
    internal static string Find(int n) => "Find " + n;
    internal static bool HasBinding(ParamBag p, string key) =>
        p.Bindings.Keys.Concat(p.Globals.Keys).Any(k => k == key || k.StartsWith(key + ".", StringComparison.Ordinal));

    // Early recipes used "Line 1 Input", the actual editor declares "Line1 Input".
    // A live binding must never silently fall back to a literal or last frame.
    internal static string Key(ParamBag p, bool circle, int n)
    {
        string key = Input(circle,n), legacy = Legacy(circle,n);
        if (HasBinding(p,key)) return key;
        return HasBinding(p,legacy) || (!p.Has(key) && p.Has(legacy)) ? legacy : key;
    }

    internal static bool Search(ParamBag p, bool circle, int n) =>
        p.Bool(Find(n)) && !HasBinding(p,Key(p,circle,n));

    internal static PairFeature Read(ParamBag p, bool circle, int n)
    {
        var key = Key(p, circle, n);
        try
        {
            if (circle)
            {
                var (center, radius) = Geo.Circle(p, key);
                return PairFeature.Circle(center, radius);
            }
            var (a,b) = Geo.Segment(p, key);
            return new(a,b);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            var message = HasBinding(p, key) ? "请检查上游绑定和本帧输出" : "请直接查找、绘制或绑定参数";
            throw new ArgumentException($"{Name(circle,n)} 无效，{message}。{ex.Message}", ex);
        }
    }

    internal static (PairFeature First, PairFeature Second) Resolve(OpContext ctx, ParamBag p, bool circle)
    {
        var a = Read(p,circle,1);
        var b = Read(p,circle,2);
        bool findA = Search(p,circle,1), findB = Search(p,circle,2);
        if (!findA && !findB) return (a,b);
        var image = ctx.Images.Get(p.Int("IM In"));
        if (image == null || image.IsDisposed || image.Empty()) throw new ArgumentException("直接查找需要有效的输入图层。");
        using var gray = PairEdgeFinder.Gray(image);
        PairFeature Fit(PairFeature seed, int n) =>
            PairEdgeFinder.Refine(gray,seed,p.Int(Range),p.Int(Contrast,12),ctx.CancellationToken)
            ?? throw new ArgumentException($"{Name(circle,n)} 附近未找到可靠边缘，请检查图层、查找范围或重新选取。");
        if (findA) a = Fit(a,1);
        if (findB) b = Fit(b,2);
        if (a.SameEdge(b)) throw new ArgumentException("两个目标落在同一条边上，请缩小查找范围或重新选取。");
        return (a,b);
    }

    // The viewer uses finite segments. Retain midpoint-to-infinite-line for older recipes.
    internal static PairFeature Connector(PairFeature first, PairFeature second, string mode)
    {
        if (first.IsCircle) return new(first.A, second.A);
        if (mode == Baseline) return new(Geo.PointToLine(second.Middle,first.A,first.B).foot, second.Middle);
        if (mode != Shortest) throw new ArgumentException("线距方式无效，请重新选择。");
        var u = first.B - first.A;
        var v = second.B - second.A;
        var w = second.A - first.A;
        static double Cross(Point2d x,Point2d y) => x.X*y.Y - x.Y*y.X;
        double den = Cross(u,v);
        if (Math.Abs(den) > first.Length * second.Length * 1e-13)
        {
            double s = Cross(w,v)/den, t = Cross(w,u)/den;
            if (s is >= 0 and <= 1 && t is >= 0 and <= 1)
            {
                var hit = first.A + u*s;
                return new(hit,hit);
            }
        }
        else
        {
            double x = w.DotProduct(u)/u.DotProduct(u), y = (second.B-first.A).DotProduct(u)/u.DotProduct(u);
            double lo = Math.Max(0,Math.Min(x,y)), hi = Math.Min(1,Math.Max(x,y));
            if (lo <= hi)
            {
                var p = first.A + u*((lo+hi)*.5);
                return new(p,second.Projection(p));
            }
        }
        PairFeature[] endpoints = [
            new(first.A,second.Projection(first.A)), new(first.B,second.Projection(first.B)),
            new(first.Projection(second.A),second.A), new(first.Projection(second.B),second.B)
        ];
        return endpoints.MinBy(x=>x.Length);
    }

    internal static string Readout(PairFeature connector, double? scale) =>
        scale is double k ? $"{connector.Length*k:0.000} mm  ·  {connector.Length:0.000} px" : $"{connector.Length:0.000} px";

    internal static void Display(OpContext ctx, ParamBag p, string driver, PairFeature link)
    {
        var scale = FieldMeasurement.ScaleFor(ctx.Images.Get(p.Int("IM In")));
        if (scale is double k) ctx.Vars.Set("实际距离mm",link.Length*k);
        DetectionOverlay2D.Segment(ctx,p,driver,"Segment Result",link.A,link.B);
        if (p.Bool("Distance Text"))
            DetectionOverlay2D.Add(ctx,p,driver,"text2d",new()
            {
                ["Position"]=DetectionOverlay2D.XY(link.Middle.X,link.Middle.Y),
                ["Text"]=Readout(link,scale), ["_screen_font"]=true, ["_distance_label"]=true
            },"Distance Text Attribute");
    }
}

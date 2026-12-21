using System.Runtime.CompilerServices;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm;

/// <summary>与一个像素测量值对应的原始几何。保留坐标，不持有整张相机图像。</summary>
internal abstract record PixelGeometry
{
    internal sealed record Segment(Point2d Start, Point2d End) : PixelGeometry;
    internal sealed record MeanWidth(Point2d[] First, Point2d[] Second) : PixelGeometry;
    internal sealed record Contour(Point[] Points) : PixelGeometry;
    internal sealed record Ellipse(Point2d Center, Point2d U, Point2d V) : PixelGeometry;

    private static readonly ConditionalWeakTable<Mat, object> Frames = new();
    private object _frame;

    internal static void CopyFrame(Mat source, Mat copy) => Frames.Add(copy, Frames.GetOrCreateValue(source));
    internal bool Matches(Mat image) => _frame != null && ReferenceEquals(_frame, Frames.GetOrCreateValue(image));

    internal void Attach(OpContext ctx, ParamBag p, params ReadOnlySpan<string> keys)
    {
        var image = ctx.Images.Get(p.Int("IM In"));
        if (image != null) _frame = Frames.GetOrCreateValue(image);
        foreach (var key in keys) ctx.Vars.AttachGeometry(key, this);
    }

    internal static void CircleResult(OpContext ctx, ParamBag p, Point2d center, double radius, string radiusKey)
    {
        ctx.Vars.Set(radiusKey, radius);
        ctx.Vars.Set("Diameter", 2 * radius);
        ctx.Vars.Set("Area", Math.PI * radius * radius);
        new Ellipse(center, new(radius, 0), new(0, radius)).Attach(ctx, p, radiusKey, "Diameter", "Area");
    }

    internal static void EllipseResult(OpContext ctx, ParamBag p, RotatedRect fit)
    {
        var center = new Point2d(fit.Center.X, fit.Center.Y);
        var (sin, cos) = Math.SinCos(fit.Angle * Math.PI / 180);
        double a = fit.Size.Width / 2d, b = fit.Size.Height / 2d;
        var u = new Point2d(a * cos, a * sin);
        var v = new Point2d(-b * sin, b * cos);
        ctx.Vars.Set("Area", Math.PI * a * b);
        new Ellipse(center, u, v).Attach(ctx, p, "Area");
    }
}

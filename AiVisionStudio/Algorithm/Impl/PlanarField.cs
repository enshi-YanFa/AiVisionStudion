using System.IO;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

// Inverse planar mapping in millimetres. Normalized coordinates keep the
// cubic terms and the fifth-order radial term well scaled on large sensors.
internal sealed record PlanarField(double[] Coefficients, double[] Hull, int PhotoCount,
    double RegionMaxMm, double BeforeMaxMm, double CoveragePercent, double[] ZoneErrorsMm)
{
    internal const int N = 10;
    internal static double[] Basis(double x, double y, bool vertical)
    {
        double r = x*x + y*y;
        return [x, y, x*x, x*y, y*y, x*x*x, x*x*y, x*y*y, y*y*y, (vertical ? y : x)*r*r];
    }

    internal static Point2d Normalize(Point2d p, Size size) =>
        new((2*p.X + 1 - size.Width) / size.Width, (2*p.Y + 1 - size.Height) / size.Height);

    internal Point2d Map(Point2d pixel, Size size)
    {
        var p = Normalize(pixel, size);
        return Evaluate(p.X, p.Y, out _, out _);
    }

    // 格林公式的边界积分项。先减去区域附近的原点，减少远离图心的小面积相减误差。
    internal double AreaIntegrand(Point2d pixel, Point2d tangent, Point2d origin, Size size)
    {
        var p = Normalize(pixel, size);
        var q = Evaluate(p.X, p.Y, out var dx, out var dy);
        double u = tangent.X / size.Width, v = tangent.Y / size.Height;
        // Normalize 的导数包含 2，正好抵消面积公式中的 1/2。
        return (q.X - origin.X) * (dx.Y * u + dy.Y * v) - (q.Y - origin.Y) * (dx.X * u + dy.X * v);
    }

    // Evaluate both partial derivatives for inverse image sampling.
    private Point2d Evaluate(double x, double y, out Point2d dx, out Point2d dy)
    {
        double xx = x*x, xy = x*y, yy = y*y, r = xx + yy;
        double Axis(int i, bool vertical, out double u, out double v)
        {
            var b = Coefficients;
            double w = vertical ? y : x;
            u = b[i] + 2*x*b[i+2] + y*b[i+3] + 3*xx*b[i+5] + 2*xy*b[i+6] + yy*b[i+7]
                + b[i+9]*r*((vertical ? 0 : r) + 4*x*w);
            v = b[i+1] + x*b[i+3] + 2*y*b[i+4] + xx*b[i+6] + 2*xy*b[i+7] + 3*yy*b[i+8]
                + b[i+9]*r*((vertical ? r : 0) + 4*y*w);
            return b[i]*x + b[i+1]*y + b[i+2]*xx + b[i+3]*xy + b[i+4]*yy +
                b[i+5]*xx*x + b[i+6]*xx*y + b[i+7]*xy*y + b[i+8]*yy*y + b[i+9]*w*r*r;
        }
        double a = Axis(0, false, out double ax, out double ay);
        double b = Axis(N, true, out double bx, out double by);
        dx = new(ax, bx);
        dy = new(ay, by);
        return new(a, b);
    }

    internal bool TryInverse(double x, double y, Size size, double scale, out Point2d pixel)
    {
        double u = x * 2 / (scale * size.Width), v = y * 2 / (scale * size.Height);
        for (int i = 0; i < 10; i++)
        {
            var p = Evaluate(u, v, out var dx, out var dy);
            double a = p.X - x, b = p.Y - y, det = dx.X*dy.Y - dx.Y*dy.X;
            if (!(det > 0)) break;
            if (Math.Abs(a) + Math.Abs(b) < scale * .0001)
            {
                pixel = new(((u + 1)*size.Width - 1)/2, ((v + 1)*size.Height - 1)/2);
                return pixel.X >= 0 && pixel.Y >= 0 && pixel.X <= size.Width-1 && pixel.Y <= size.Height-1;
            }
            u -= (a*dy.Y - b*dy.X) / det;
            v -= (b*dx.X - a*dx.Y) / det;
            if (Math.Abs(u) > 2 || Math.Abs(v) > 2) break;
        }
        pixel = default;
        return false;
    }

    internal Point2f[] Boundary()
    {
        var result = new Point2f[Hull.Length/2];
        for (int i = 0; i < result.Length; i++) result[i] = new((float)Hull[2*i], (float)Hull[2*i+1]);
        return result;
    }

    internal void Check(Size size, double scale)
    {
        if ((PhotoCount != 1 && PhotoCount < 9) || Coefficients is not { Length: 2*N } || Coefficients.Any(x => !double.IsFinite(x))
            || Hull is not { Length: >= 6 } || Hull.Length % 2 != 0 ||
            Hull.Where((x,i) => !double.IsFinite(x) || x < 0 || x >= (i%2 == 0 ? size.Width : size.Height)).Any()
            || !(RegionMaxMm >= 0 && BeforeMaxMm >= 0 && double.IsFinite(RegionMaxMm + BeforeMaxMm))
            || !(CoveragePercent > 0 && CoveragePercent <= 100) || ZoneErrorsMm is not { Length: 9 }
            || ZoneErrorsMm.Any(e => e < 0 || !double.IsFinite(e)) || ZoneErrorsMm.Max() != RegionMaxMm)
            throw new InvalidDataException("全视野标定文件缺少有效的模型、覆盖范围或验证数据。");
        var boundary = Boundary();
        if (!Cv2.IsContourConvex(boundary) || Math.Abs(Cv2.ContourArea(boundary) * 100 / size.Width / size.Height - CoveragePercent) > 1e-4)
            throw new InvalidDataException("全视野标定覆盖边界无效。");
        for (int i = -12; i <= 12; i++)
        for (int j = -12; j <= 12; j++)
        {
            var value = Evaluate(i/12d, j/12d, out var dx, out var dy);
            double det = dx.X*dy.Y - dx.Y*dy.X;
            if (!(dx.X > 0 && dy.Y > 0 && det > 0 && double.IsFinite(det + value.X + value.Y)))
                throw new InvalidDataException("平面映射发生折叠，请检查样本高度、圆点间距和覆盖范围。");
        }
        if (Math.Abs(2*Math.Sqrt(Coefficients[0]*Coefficients[N+1]/size.Width/size.Height) / scale - 1) > 1e-8)
            throw new InvalidDataException("校正图比例与标定参数不一致。");
    }

    internal void Publish(OpContext ctx)
    {
        ctx.Vars.Set("标定照片数", PhotoCount);
        ctx.Vars.Set("覆盖率百分比", CoveragePercent);
        ctx.Vars.Set("分区验证最大误差mm", RegionMaxMm);
        ctx.Vars.Set("补偿前最大误差mm", BeforeMaxMm);
        ctx.Vars.Set("误差最大区域", PlanarFieldFit.Zones[Array.IndexOf(ZoneErrorsMm, RegionMaxMm)]);
        ctx.Vars.Set("各区验证误差mm", PlanarFieldFit.Zones.Select((name,i) => (name,i))
            .ToDictionary(p => p.name, p => (object)ZoneErrorsMm[p.i]));
    }
}

using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>把同一测量输出的端点或区域边界映射到标定平面。凸包外的结果必须显式允许外推。</summary>
internal sealed class FieldMetric
{
    private readonly PlanarField _field;
    private readonly Size _size;
    private readonly Point2f[] _hull;
    private readonly double _orientation;
    internal bool Outside { get; private set; }

    internal FieldMetric(PlanarField field, Size size)
    {
        _field = field;
        _size = size;
        _hull = field.Boundary();
        _orientation = Math.Sign(Cv2.ContourArea(_hull, true));
    }

    // 对椭圆使用投影半径检查整个边界，不能只检查圆心或几个采样点。
    private void Check(Point2d center, Point2d u = default, Point2d v = default)
    {
        double Radius(double x, double y)
        {
            double a = x * u.X + y * u.Y, b = x * v.X + y * v.Y;
            return Math.Sqrt(a * a + b * b);
        }
        double rx = Radius(1, 0), ry = Radius(0, 1);
        if (!double.IsFinite(center.X + center.Y + rx + ry) || center.X < rx || center.Y < ry ||
            center.X + rx > _size.Width - 1 || center.Y + ry > _size.Height - 1)
            throw new ArgumentException("测量范围超出原图，请检查输入图层和绑定结果。");
        if (Outside) return;
        var a = _hull[^1];
        foreach (var b in _hull)
        {
            double nx = _orientation * ((double)a.Y - b.Y), ny = _orientation * ((double)b.X - a.X);
            if (nx * (center.X - a.X) + ny * (center.Y - a.Y) < Radius(nx, ny))
            {
                Outside = true;
                return;
            }
            a = b;
        }
    }

    internal double Distance(Point2d a, Point2d b)
    {
        Check(a);
        Check(b);
        return _field.Map(a, _size).DistanceTo(_field.Map(b, _size));
    }

    internal double Area(PixelGeometry.Ellipse ellipse)
    {
        var (center, u, v) = ellipse;
        Check(center, u, v);
        var origin = _field.Map(center, _size);
        // 五次映射后的被积函数最高为十次谐波，16 个等距相位覆盖一个完整周期。
        const int count = 16;
        double sum = 0;
        for (int i = 0; i < count; i++)
        {
            var (sin, cos) = Math.SinCos(Math.Tau * i / count);
            var q = new Point2d(center.X + u.X * cos + v.X * sin, center.Y + u.Y * cos + v.Y * sin);
            var tangent = new Point2d(v.X * cos - u.X * sin, v.Y * cos - u.Y * sin);
            sum += _field.AreaIntegrand(q, tangent, origin, _size);
        }
        return Math.Abs(sum * Math.Tau / count);
    }

    internal double Area(Point[] contour, CancellationToken token)
    {
        if (contour.Length < 3) throw new ArgumentException("面积轮廓至少需要三个点。");
        // 一条直边映射后可能成为曲线。五点高斯积分对最高九次的边界积分精确。
        ReadOnlySpan<double> nodes = [0.046910077030668, 0.230765344947158, .5, 0.769234655052842, 0.953089922969332];
        ReadOnlySpan<double> weights = [0.118463442528095, 0.239314335249683, 0.284444444444444, 0.239314335249683, 0.118463442528095];
        var a = contour[^1];
        var origin = _field.Map(new(a.X, a.Y), _size);
        double sum = 0;
        for (int i = 0; i < contour.Length; i++)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            var b = contour[i];
            Check(new(b.X, b.Y));
            var d = new Point2d(b.X - a.X, b.Y - a.Y);
            for (int j = 0; j < nodes.Length; j++)
            {
                var q = new Point2d(a.X + nodes[j] * d.X, a.Y + nodes[j] * d.Y);
                sum += weights[j] * _field.AreaIntegrand(q, d, origin, _size);
            }
            a = b;
        }
        return Math.Abs(sum);
    }
}

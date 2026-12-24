using System.IO;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

// Distance to the pattern plane in the FIRST exposure. Both shots use the same
// grid, so physical dot pitch and board thickness cancel in the magnification.
internal sealed record DistanceEstimate(double DistanceMm, double FirstPitchPx, double SecondPitchPx,
    double HorizontalMm, double VerticalMm, double Ratio, double CenterShiftPx,
    double AxisSpreadPercent, double SpanScatterPercent, int SkippedPairs, string Warning)
{
    private sealed record Grid(Point2d Center, Point2d U, Point2d V, double[] Horizontal,
        double[] Vertical, int Rejected)
    {
        public double Pitch => (U.DistanceTo(default) + V.DistanceTo(default)) / 2;
    }

    public static DistanceEstimate Calculate(Point2d[] first, Point2d[] second, Size size,
        int columns, int rows, double liftMm)
    {
        if (!(liftMm > 0 && double.IsFinite(liftMm)))
            throw new ArgumentException("请输入向镜头方向垫高的实际高度差（mm），必须大于零。");
        if (size.Width <= 0 || size.Height <= 0 || columns is < 2 or > 100 || rows is < 2 or > 100 ||
            first?.Length != columns * rows || second?.Length != columns * rows)
            throw new ArgumentException("请使用相同分辨率和同一块完整圆点板，检查行列数。");
        if (first.Concat(second).Any(p => !(p.X >= 0 && p.X < size.Width && p.Y >= 0 && p.Y < size.Height)))
            throw new ArgumentException("圆心坐标无效或超出图像，请保证两次都拍到完整阵列。");

        var a = Fit(first, columns, rows);
        var b = Fit(second, columns, rows);
        double ratio = b.Pitch / a.Pitch;
        double gain = ratio - 1;
        double shortSpan = a.Pitch * (Math.Min(columns, rows) - 1);
        if (gain <= 0)
            throw new InvalidDataException("垫高后圆距没有增大。请先拍基准图，再向镜头方向垫高，保持相机和焦距不变。");
        // Reject ill-conditioned inversions at subpixel changes across the board.
        if (gain * shortSpan < 0.5)
            throw new InvalidDataException("两图圆距变化太小，无法可靠反算。请在清晰成像范围内增大垫高量，远心镜头不适合此方法。");

        // Grid detection can reverse either axis or swap the axes on square boards.
        bool swap = rows == columns && Math.Abs(Dot(a.U, b.V)) > Math.Abs(Dot(a.U, b.U));
        var horizontal = Pair(a.Horizontal, swap ? b.Vertical : b.Horizontal, Dot(a.V, swap ? b.U : b.V) < 0);
        var vertical = Pair(a.Vertical, swap ? b.Horizontal : b.Vertical, Dot(a.U, swap ? b.V : b.U) < 0);
        double rx = Median(horizontal), ry = Median(vertical);
        double scatter = 1.4826 * Median(horizontal.Concat(vertical).Select(r => Math.Abs(r - ratio)));
        // Compare disagreement with the signal (gain), not with magnification.
        // A small mismatch in scale can dominate the entire inferred distance.
        if (Math.Max(scatter, Math.Max(Math.Abs(rx - ratio), Math.Abs(ry - ratio))) > gain * 0.5)
            throw new InvalidDataException("横纵或各行列放大变化不一致，无法可靠反算。请检查板面是否倾斜、翘曲或移动，并保持焦距不变。");

        var imageCenter = new Point2d((size.Width - 1) * 0.5, (size.Height - 1) * 0.5);
        double shift = a.Center.DistanceTo(b.Center);
        // A board away from the optical axis naturally moves radially when lifted.
        double drift = (imageCenter + (a.Center - imageCenter) * ratio).DistanceTo(b.Center);
        if (drift > 0.5 * shortSpan)
            throw new InvalidDataException("两次标定板位置相差过大，镜头畸变可能影响倍率。请在画面中心原位垂直垫高重拍。");

        double Distance(double r) => liftMm * (r / (r - 1));
        double d = Distance(ratio), dx = Distance(rx), dy = Distance(ry);
        if (!double.IsFinite(d) || !double.IsFinite(dx) || !double.IsFinite(dy) || d <= liftMm)
            throw new InvalidDataException("反算物距超出有效范围，请检查垫高量和拍摄条件。");

        double spreadPercent = 100 * (Math.Abs(dx - dy) / d);
        double scatterPercent = 100 * (scatter / gain);
        int skipped = rows + columns - horizontal.Length - vertical.Length;
        var warnings = new List<string>();
        if (gain * shortSpan < 2) warnings.Add("短边全跨距增量不足 2 px，建议增大垫高量后复测。");
        if (spreadPercent > 5 || scatterPercent > 5)
            warnings.Add("各方向反算一致性偏低，建议检查板面平行度并重复拍摄。");
        if (drift > 0.05 * shortSpan || a.Center.DistanceTo(imageCenter) > Math.Min(size.Width, size.Height) * 0.25)
            warnings.Add("板面偏离中心或发生横移，镜头畸变可能影响物距。建议在画面中心原位垫高。");
        if (a.Rejected + b.Rejected > 0)
            warnings.Add($"已剔除 {a.Rejected + b.Rejected} 个异常圆心，跳过 {skipped} 组跨距，请检查图像清晰度。");
        return new(d, a.Pitch, b.Pitch, dx, dy, ratio, shift, spreadPercent, scatterPercent, skipped,
            string.Join(" ", warnings));
    }

    private static double[] Pair(double[] before, double[] after, bool reverse)
    {
        var ratios = before.Select((value, i) => after[reverse ? after.Length - 1 - i : i] / value)
            .Where(r => r > 0 && double.IsFinite(r)).ToArray();
        if (ratios.Length < 2 || ratios.Length * 2 < before.Length)
            throw new InvalidDataException("可用的圆心跨距不足，请清洁标定板并重新拍摄。");
        return ratios;
    }

    private static Grid Fit(Point2d[] points, int columns, int rows)
    {
        // Start with robust local steps so a bad dot cannot pull the fit toward it.
        var indices = Enumerable.Range(0, points.Length).ToArray();
        var u = MedianVector(indices.Where(i => i % columns != 0).Select(i => points[i] - points[i - 1]));
        var v = MedianVector(indices.Skip(columns).Select(i => points[i] - points[i - columns]));
        Point2d Offset(int i) => points[i] - u * (i % columns) - v * (i / columns);
        var origin = MedianVector(indices.Select(Offset));
        var residuals = indices.Select(i => Offset(i).DistanceTo(origin)).ToArray();
        double typical = Median(residuals);
        var valid = residuals.Select(e => e <= Math.Max(0.5, 4 * typical)).ToArray();
        var good = indices.Where(i => valid[i]).ToArray();
        if (good.Length < points.Length * 0.8)
            throw new InvalidDataException("异常圆心过多，请检查标定板、对焦和光照。");

        // Refit both step vectors with all retained centers, including interior dots.
        double mx = good.Average(i => i % columns), my = good.Average(i => i / columns);
        var center = new Point2d(good.Average(i => points[i].X), good.Average(i => points[i].Y));
        double xx = 0, xy = 0, yy = 0;
        Point2d px = default, py = default;
        foreach (int i in good)
        {
            double x = i % columns - mx, y = i / columns - my;
            xx += x * x;
            xy += x * y;
            yy += y * y;
            px += (points[i] - center) * x;
            py += (points[i] - center) * y;
        }
        double det = xx * yy - xy * xy;
        if (!(det > 0)) throw new InvalidDataException("圆心阵列退化，请重新识别。");
        u = (px * yy - py * xy) * (1 / det);
        v = (py * xx - px * xy) * (1 / det);
        double du = u.DistanceTo(default), dv = v.DistanceTo(default);
        if (!(du > 0 && dv > 0) || Math.Abs(Dot(u, v)) > 0.1 * du * dv ||
            Math.Abs(du - dv) > 0.1 * Math.Min(du, dv) ||
            typical > 0.04 * Math.Min(du * (columns - 1), dv * (rows - 1)))
            throw new InvalidDataException("圆点阵列形变过大，请检查行列数，保持标定板平整且与成像面平行。");
        center += u * ((columns - 1) * 0.5 - mx) + v * ((rows - 1) * 0.5 - my);
        double Span(int i, int j) => valid[i] && valid[j] ? points[i].DistanceTo(points[j]) : double.NaN;
        var horizontal = Enumerable.Range(0, rows).Select(r => Span(r * columns, (r + 1) * columns - 1)).ToArray();
        var vertical = Enumerable.Range(0, columns).Select(c => Span(c, (rows - 1) * columns + c)).ToArray();
        return new(center, u, v, horizontal, vertical, points.Length - good.Length);
    }

    private static double Dot(Point2d a, Point2d b) => a.X * b.X + a.Y * b.Y;

    private static Point2d MedianVector(IEnumerable<Point2d> values)
    {
        var data = values.ToArray();
        return new(Median(data.Select(p => p.X)), Median(data.Select(p => p.Y)));
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) * 0.5;
    }
}

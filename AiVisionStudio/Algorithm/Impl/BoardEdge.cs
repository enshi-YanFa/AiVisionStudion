using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

// Coarse external contour for pose only. Measure normal profiles at full resolution.
internal static class BoardEdge
{
    internal static (Point2d Start, Point2d End) Locate(Mat image, Mat gray, string side,
        double contrast, List<Point2d> points, CancellationToken token)
    {
        double scale = Math.Min(1, 1100d / Math.Max(gray.Width, gray.Height));
        using var small = new Mat();
        Cv2.Resize(gray, small, new Size(), scale, scale, InterpolationFlags.Area);
        using var mask = new Mat();
        Cv2.Threshold(small, mask, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        Point2d[] corners = null;
        foreach (var contour in contours.OrderByDescending(c => Cv2.ContourArea(c)))
        {
            token.ThrowIfCancellationRequested();
            double area = Cv2.ContourArea(contour);
            if (area < small.Width * small.Height * .006) break;
            var q = Cv2.ApproxPolyDP(contour, .012 * Cv2.ArcLength(contour, true), true);
            if (q.Length != 4 || !Cv2.IsContourConvex(q) || Math.Abs(Cv2.ContourArea(q) / area - 1) > .06) continue;
            var vertices = q.Select(v => new Point2d((v.X+.5)*gray.Width/small.Width-.5,
                (v.Y+.5)*gray.Height/small.Height-.5)).ToArray();
            if (!Enumerable.Range(0,4).All(i =>
            {
                var u = vertices[(i+1)%4] - vertices[i];
                var v = vertices[(i+3)%4] - vertices[i];
                return u.DistanceTo(default) > 60 && Math.Abs(u.X*v.X+u.Y*v.Y) <
                    .14 * u.DistanceTo(default) * v.DistanceTo(default);
            })) continue;
            if (corners != null) throw new ArgumentException("发现多块亮色矩形，请仅保留一块标定板。");
            corners = vertices;
        }
        if (corners == null) throw new ArgumentException("未找到完整白板外边，请将白板放在深色背景上并移入校正有效区。");
        var center = new Point2d(corners.Average(q => q.X), corners.Average(q => q.Y));
        var edges = Enumerable.Range(0,4).Select(i =>
        {
            var a = corners[i]; var b = corners[(i+1)%4];
            var delta = b - a;
            double length = a.DistanceTo(b);
            var normal = new Point2d(-delta.Y/length, delta.X/length);
            var inner = center - (a+b)*.5;
            if (inner.X*normal.X + inner.Y*normal.Y < 0) normal *= -1;
            string label = Math.Abs(normal.X) > Math.Abs(normal.Y)
                ? (normal.X > 0 ? "左边" : "右边") : (normal.Y > 0 ? "上边" : "下边");
            return (a,b,normal,label,length);
        }).ToArray();
        if (edges.Select(e => e.label).Distinct().Count() != 4)
            throw new ArgumentException("外边方向接近 45°，请将标定板稍微转正。");
        foreach (var q in corners)
        {
            var test = q + (q - center) * .02;
            if (test.X < 2 || test.Y < 2 || test.X >= gray.Width-2 || test.Y >= gray.Height-2 ||
                !FieldMeasurement.IsSampled(image, test))
                throw new ArgumentException("白板外边接近或越过有效范围，请把整块板移至覆盖区内，留出背景。");
        }
        var edge = edges.Single(e => e.label == side);
        int range = (int)Math.Clamp(edges.Min(e => e.length)*.025, 8, 80);
        double Sample(Point2d q)
        {
            int x = (int)q.X, y = (int)q.Y;
            double fx = q.X-x, fy = q.Y-y;
            var row = gray.RowSpan<byte>(y);
            var next = gray.RowSpan<byte>(y+1);
            return (1-fy)*((1-fx)*row[x]+fx*row[x+1]) + fy*((1-fx)*next[x]+fx*next[x+1]);
        }
        const int count = 160;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var start = edge.a + (edge.b-edge.a)*(.06 + .88*(i+.5)/count);
            var from = start - edge.normal*range;
            if (from.X < 1 || from.Y < 1 || from.X >= gray.Width-2 || from.Y >= gray.Height-2 ||
                !FieldMeasurement.IsSampled(image,from)) continue;
            double At(double z) => Sample(start + edge.normal*z);
            double dark = At(-range), light = At(range);
            if (light-dark < Math.Max(12,contrast)) continue;
            double half = (dark+light)/2, previous = dark;
            for (int j = 1-range; j <= range; j++)
            {
                double value = At(j);
                if (previous < half && value >= half)
                {
                    points.Add(start + edge.normal*(j-1+(half-previous)/(value-previous)));
                    break;
                }
                previous = value;
            }
        }
        if (points.Count < count*.70) throw new ArgumentException(side+"的有效边缘不足，请检查反光、遮挡及覆盖区。");
        // Trim isolated crossings before the final orthogonal fit in the line tool.
        for (int pass = 0; pass < 3; pass++)
        {
            var fit = LineFitOp.FitLine(points);
            double Residual(Point2d q) => Math.Abs((q.X-fit.x)*fit.vy-(q.Y-fit.y)*fit.vx);
            var median = points.Select(Residual).Order().ElementAt(points.Count/2);
            if (points.RemoveAll(q => Residual(q)>Math.Max(1,3.5*median)) == 0) break;
        }
        if (points.Count < count*.65) throw new ArgumentException(side+"的直线拟合不稳定，请调整照明或板的位置。");
        return (edge.a,edge.b);
    }
}

using System.IO;
using OpenCvSharp;
using static AiVisionStudio.Algorithm.Impl.PlanarField;

namespace AiVisionStudio.Algorithm.Impl;

// Each placement has its own translation and rotation. Translation cancels
// by centering each grid. Rotation is eliminated independently at each step.
internal static class PlanarFieldFit
{
    private const int D = 2 * N;
    internal static readonly string[] Zones = ["左上", "上中", "右上", "左中", "中心", "右中", "左下", "下中", "右下"];
    private sealed class View
    {
        public int Region;
        public Point2d[] Points, Grid;
        public double[][] X, Y;
        public double Scale;

        public View(Point2d[] points, Size size, int cols, int rows, double spacing, double diameter,
            int omit = -1)
        {
            Points = points;
            Region = (int)(3 * points.Average(p => p.X) / size.Width) +
                3 * (int)(3 * points.Average(p => p.Y) / size.Height);
            Scale = LengthCalibration.Fit(size, cols, rows, spacing, diameter, points).Scale;
            var u = points[cols-1] - points[0];
            var v = points[^cols] - points[0];
            int sign = Math.Sign(u.X*v.Y - u.Y*v.X);
            if (sign == 0) throw new InvalidDataException("圆点排列退化。");
            Grid = points.Select((_,i) => new Point2d((i%cols - (cols-1)*.5)*spacing,
                sign*(i/cols - (rows-1)*.5)*spacing)).ToArray();
            if (omit >= 0)
            {
                var indices = Enumerable.Range(0, points.Length).Where(i => Zone(points[i], size) != omit).ToArray();
                Points = indices.Select(i => points[i]).ToArray();
                var grid = Grid;
                var mean = new Point2d(indices.Average(i => grid[i].X), indices.Average(i => grid[i].Y));
                Grid = indices.Select(i => grid[i] - mean).ToArray();
                var center = new Point2d(Points.Average(q => q.X), Points.Average(q => q.Y));
                double dot = 0, cross = 0, norm = 0;
                for (int i = 0; i < Grid.Length; i++)
                {
                    var p = Points[i] - center;
                    var q = Grid[i];
                    dot += p.X*q.X + p.Y*q.Y;
                    cross += p.Y*q.X - p.X*q.Y;
                    norm += q.X*q.X + q.Y*q.Y;
                }
                Scale = norm / Math.Sqrt(dot*dot + cross*cross);
            }
            var normalized = Points.Select(p => Normalize(p, size)).ToArray();
            X = Center(false);
            Y = Center(true);
            double[][] Center(bool vertical)
            {
                var features = normalized.Select(p => Basis(p.X, p.Y, vertical)).ToArray();
                for (int k = 0; k < N; k++)
                {
                    double mean = features.Average(f => f[k]);
                    foreach (var f in features) f[k] -= mean;
                }
                return features;
            }
        }

        public Point2d[] Predict(double[] coefficients, out Point2d[] target)
        {
            var predicted = new Point2d[Points.Length];
            double a = 0, b = 0;
            for (int i = 0; i < Points.Length; i++)
            {
                double x = 0, y = 0;
                for (int k = 0; k < N; k++)
                {
                    x += X[i][k]*coefficients[k];
                    y += Y[i][k]*coefficients[k+N];
                }
                predicted[i] = new(x, y);
                a += x*Grid[i].X + y*Grid[i].Y;
                b += y*Grid[i].X - x*Grid[i].Y;
            }
            var (s,c) = Math.SinCos(Math.Atan2(b, a));
            target = Grid.Select(p => new Point2d(c*p.X - s*p.Y, s*p.X + c*p.Y)).ToArray();
            return predicted;
        }

        public void Accumulate(double[] coeff, double[,] normal, double[] rhs)
        {
            var mapped = Predict(coeff, out var target);
            var tangent = new double[D];
            double moment = 0;
            for (int i = 0; i < mapped.Length; i++)
            {
                var t = target[i];
                var residual = t - mapped[i];
                moment += t.X*t.X + t.Y*t.Y;
                for (int k = 0; k < N; k++)
                {
                    double x = X[i][k], y = Y[i][k];
                    rhs[k] += x * residual.X;
                    rhs[N+k] += y * residual.Y;
                    tangent[k] -= x * t.Y;
                    tangent[N+k] += y * t.X;
                    for (int j = 0; j < N; j++)
                    {
                        normal[k,j] += x * X[i][j];
                        normal[N+k,N+j] += y * Y[i][j];
                    }
                }
            }
            // Schur complement of the board's single in-plane rotation.
            for (int k = 0; k < D; k++)
            for (int j = 0; j < D; j++)
                normal[k,j] -= tangent[k] * tangent[j] / moment;
        }
    }

    private static double[] Solve(View[] views, Size size, CancellationToken token)
    {
        double scale = views.Average(v => v.Scale);
        var coeff = new double[D];
        coeff[0] = scale * size.Width * .5;
        coeff[N+1] = scale * size.Height * .5;
        using var matrix = new Mat(D, D, MatType.CV_64F);
        using var vector = new Mat(D, 1, MatType.CV_64F);
        using var step = new Mat();
        for (int iter = 0; iter < 25; iter++)
        {
            var normal = new double[D,D];
            var rhs = new double[D];
            foreach (var view in views)
            {
                token.ThrowIfCancellationRequested();
                view.Accumulate(coeff, normal, rhs);
            }
            // Fix the free global rotation by aligning the central X tangent.
            for (int i = 0; i < D; i++)
            {
                vector.Set(i, 0, i == N ? 0d : rhs[i]);
                for (int j = 0; j < D; j++)
                    matrix.Set(i, j, i == N || j == N ? (i == j ? 1d : 0d) : normal[i,j]);
            }
            if (!Cv2.Solve(matrix, vector, step, DecompTypes.Cholesky))
                throw new InvalidDataException("采样位置不足以确定平面畸变，请分散摆放标定板。");
            double change = 0;
            for (int i = 0; i < D; i++)
            {
                double delta = step.At<double>(i,0);
                coeff[i] += delta;
                change = Math.Max(change, Math.Abs(delta));
            }
            if (change < scale * 1e-6) return coeff;
        }
        throw new InvalidDataException("全视野标定未收敛，请核对拍摄高度和成像设置。");
    }

    private static int Zone(Point2d p, Size size) =>
        (int)(3*p.X / size.Width) + 3*(int)(3*p.Y / size.Height);

    public static void CheckSingle(Point2d[] points, Size size, int cols, int rows)
    {
        if (cols < 5 || rows < 5)
            throw new InvalidDataException("大板单张分区拟合要求至少 5×5 个圆点，请使用更密集的阵列或多位置采集。");
        var absent = Zones.Where((_,i) => !points.Any(p => Zone(p,size) == i)).ToArray();
        if (absent.Length > 0) throw new InvalidDataException("圆心未覆盖九宫格，请调整大板或改用多位置模式。缺少：" + string.Join("、",absent));
    }

    public static LengthCalibration Fit(List<Point2d[]> samples, Size size, int cols, int rows,
        double spacing, double diameter, CancellationToken token, bool single = false)
    {
        var views = samples.Select(p => new View(p, size, cols, rows, spacing, diameter)).ToArray();
        var missing = Zones.Where((_,i) => !views.Any(v => v.Region == i)).ToArray();
        if (single) CheckSingle(samples.Single(), size, cols, rows);
        else if (missing.Length > 0)
            throw new InvalidDataException("按圆点阵列中心划分九宫格，请补拍：" + string.Join("、", missing));
        var coeff = Solve(views, size, token);
        double sx = 2*coeff[0]/size.Width, sy = 2*coeff[N+1]/size.Height;
        double scale = Math.Sqrt(sx*sy);
        double squared = 0, maxStep = 0, before = 0;
        var errors = new double[Zones.Length];
        for (int zone = 0; zone < 9; zone++)
        {
            var training = single
                ? new[] { new View(samples[0], size, cols, rows, spacing, diameter, zone) }
                : views.Where(v => v.Region != zone).ToArray();
            var heldOut = Solve(training, size, token);
            double baseline = training.Average(v => v.Scale);
            foreach (var view in views.Where(v => single || v.Region == zone))
            {
                var fit = view.Predict(coeff, out var target);
                var test = view.Predict(heldOut, out _);
                for (int i = 0; i < fit.Length; i++)
                {
                    if (single && Zone(view.Points[i], size) != zone) continue;
                    var residual = fit[i] - target[i];
                    squared += residual.X*residual.X + residual.Y*residual.Y;
                    if (i % cols > 0) Step(i-1);
                    if (i >= cols) Step(i-cols);
                    void Step(int j) => maxStep = Math.Max(maxStep, Math.Abs(fit[i].DistanceTo(fit[j]) - spacing));
                    // Validate short spans and distances to the four outer corners.
                    if (i % cols > 0) Compare(i-1);
                    if (i >= cols) Compare(i-cols);
                    Compare(0); Compare(cols-1); Compare(fit.Length-cols); Compare(fit.Length-1);
                    void Compare(int j)
                    {
                        double nominal = view.Grid[i].DistanceTo(view.Grid[j]);
                        errors[zone] = Math.Max(errors[zone], Math.Abs(test[i].DistanceTo(test[j]) - nominal));
                        before = Math.Max(before, Math.Abs(view.Points[i].DistanceTo(view.Points[j])*baseline - nominal));
                    }
                }
            }
        }
        var hull = Cv2.ConvexHull(samples.SelectMany(p => p).Select(p => new Point2f((float)p.X, (float)p.Y)).ToArray());
        var model = new PlanarField(coeff, hull.SelectMany(p => new[] { (double)p.X, p.Y }).ToArray(),
            views.Length, errors.Max(), before, 100*Cv2.ContourArea(hull)/size.Width/size.Height, errors);
        return new LengthCalibration(LengthCalibration.FieldVersion, size.Width, size.Height, cols, rows,
            spacing, diameter, spacing/scale, spacing/sx, spacing/sy,
            Math.Sqrt(squared / (views.Length * (double)cols * rows)), 0, maxStep) { Field = model };
    }
}

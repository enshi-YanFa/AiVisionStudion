using System.IO;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>XY cell mean heights in world coordinates. Empty cells retain NaN through projection and leveling.</summary>
internal sealed record XyHeightGrid(int Width, int Height, double X0, double Y0,
    double Pitch, double[] Heights, PlaneObj Datum = null)
{
    public override string ToString() => $"{Width} × {Height}，间距 {Pitch:0.####} mm";

    public Point2d World(int x, int y) => new(X0 + x * Pitch, Y0 + y * Pitch);

    public double Sample(Point2d point)
    {
        int x = (int)Math.Round((point.X - X0) / Pitch);
        int y = (int)Math.Round((point.Y - Y0) / Pitch);
        return (uint)x < Width && (uint)y < Height ? Heights[y * Width + x] : double.NaN;
    }

    public static XyHeightGrid Project(PointCloud cloud, double minPitch, double maxPitch, CancellationToken token,
        int minimumPoints = 3, double minimumSpan = 0)
    {
        if (!double.IsFinite(minPitch) || !double.IsFinite(maxPitch) || minPitch <= 0 || maxPitch < minPitch)
            throw new ArgumentException("栅格间距上下限无效");
        if (cloud is null || cloud.Count < 3 || cloud.Y.Count != cloud.Count || cloud.Z.Count != cloud.Count)
            throw new InvalidDataException("输入点云为空或 XYZ 坐标数量不一致");
        double xmin = double.PositiveInfinity, xmax = double.NegativeInfinity, ymin = xmin, ymax = xmax;
        int count = 0;
        for (int i = 0; i < cloud.Count; i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            var x = cloud.X[i]; var y = cloud.Y[i];
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(cloud.Z[i])) continue;
            xmin = Math.Min(xmin, x); xmax = Math.Max(xmax, x);
            ymin = Math.Min(ymin, y); ymax = Math.Max(ymax, y);
            count++;
        }
        double width = xmax - xmin, height = ymax - ymin;
        if (count < minimumPoints || width <= 0 || height <= 0 || width < minimumSpan || height < minimumSpan)
            throw new InvalidDataException("XY 投影有效范围不足");
        double pitch = Math.Clamp(2 * Math.Sqrt(width * height / count), minPitch, maxPitch);
        double cols = Math.Ceiling(width / pitch) + 1, rows = Math.Ceiling(height / pitch) + 1;
        if (cols * rows > 4_000_000) throw new InvalidDataException("栅格超过四百万格，请增加间距或裁取工件区域");
        var grid = new XyHeightGrid((int)cols, (int)rows, xmin, ymin, pitch, new double[(int)cols * (int)rows]);
        var hits = new int[grid.Heights.Length];
        for (int i = 0; i < cloud.Count; i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            var x = cloud.X[i]; var y = cloud.Y[i]; var z = cloud.Z[i];
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) continue;
            int index = (int)Math.Round((y - ymin) / pitch) * grid.Width + (int)Math.Round((x - xmin) / pitch);
            grid.Heights[index] += z;
            hits[index]++;
        }
        for (int i = 0; i < hits.Length; i++)
            grid.Heights[i] = hits[i] > 0 ? grid.Heights[i] / hits[i] : double.NaN;
        return grid;
    }

    /// <summary>Estimate the dominant plane with iterative MAD clipping, then return an independent grid of signed normal distances.</summary>
    public XyHeightGrid Level(double minResidual, int iterations, CancellationToken token, int minimumSamples = 200)
    {
        if (!double.IsFinite(minResidual) || minResidual <= 0 || iterations is < 1 or > 100 || minimumSamples < 3)
            throw new ArgumentException("校平的最小残差须为正值，迭代次数须在 1 至 100 之间，有效点数至少为 3");
        var samples = new PointCloud();
        int stride = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(Heights.Length / 16000.0)));
        for (int y = 0; y < Height; y += stride)
            for (int x = 0; x < Width; x += stride)
            {
                double z = Heights[y * Width + x];
                if (!double.IsFinite(z)) continue;
                var xy = World(x, y);
                samples.Add((float)xy.X, (float)xy.Y, (float)z);
            }
        var all = Enumerable.Range(0, samples.Count).ToArray();
        int[] used = all;
        var residuals = new double[samples.Count];
        PlaneObj plane = null;
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            token.ThrowIfCancellationRequested();
            if (used.Length < minimumSamples) throw new InvalidDataException("栅格内平面有效采样不足");
            plane = PlaneOp.FitPlane(samples, used);
            if (plane is null || Math.Abs(plane.NZ) < .65) throw new InvalidDataException("栅格主平面无法拟合或倾角过大");
            foreach (int i in all)
                residuals[i] = Math.Sign(plane.NZ) * (plane.NX * samples.X[i] + plane.NY * samples.Y[i] + plane.NZ * samples.Z[i] + plane.D);
            double median = Quantile(residuals, .5);
            double gate = Math.Max(minResidual, 3 * Quantile(residuals.Select(v => Math.Abs(v - median)), .5));
            used = all.Where(i => Math.Abs(residuals[i] - median) <= gate).ToArray();
        }
        var leveled = new double[Heights.Length];
        for (int y = 0; y < Height; y++)
        {
            if ((y & 127) == 0) token.ThrowIfCancellationRequested();
            for (int x = 0; x < Width; x++)
            {
                int i = y * Width + x;
                var xy = World(x, y);
                leveled[i] = Math.Sign(plane.NZ) * (plane.NX * xy.X + plane.NY * xy.Y + plane.NZ * Heights[i] + plane.D);
            }
        }
        return this with { Heights = leveled, Datum = plane };
    }

    internal static double Quantile(IEnumerable<double> values, double fraction)
    {
        var sorted = values.Order().ToArray();
        if (sorted.Length == 0) return double.NaN;
        if (fraction == .5) return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) * .5;
        return sorted[(int)Math.Round((sorted.Length - 1) * fraction)];
    }
}

internal sealed class XyHeightGridOp : IOperator
{
    public string Driver => "3D XY Height Grid";

    public bool Run(OpContext context, ParamBag p)
    {
        if (p.Bindings.ContainsKey("Source") && string.IsNullOrWhiteSpace(p.Input("Source") as string))
            throw new InvalidDataException("本轮点云来源为空");
        var grid = XyHeightGrid.Project(context.Clouds.Get(p.Int("IM In")), p.Dbl("Minimum Pitch", .055),
            p.Dbl("Maximum Pitch", .15), context.CancellationToken);
        context.Vars.Set("Grid", grid);
        context.Vars.Set("Width", grid.Width);
        context.Vars.Set("Height", grid.Height);
        context.Vars.Set("Pitch", grid.Pitch);
        return true;
    }
}

internal sealed class LevelHeightGridOp : IOperator
{
    public string Driver => "3D Level Height Grid";

    public bool Run(OpContext context, ParamBag p)
    {
        var grid = p.Input("Grid") as XyHeightGrid ?? throw new ArgumentException("请绑定 XY 高度栅格");
        var leveled = grid.Level(p.Dbl("Minimum Residual", .023), p.Int("Iterations", 6), context.CancellationToken,
            p.Int("Minimum Samples", 200));
        context.Vars.Set("Grid", leveled);
        context.Vars.Set("Plane", leveled.Datum);
        return true;
    }
}

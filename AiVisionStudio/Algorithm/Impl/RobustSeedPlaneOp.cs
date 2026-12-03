using System.IO;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Deterministic least-median plane seed, followed by median-absolute-deviation clipping.</summary>
internal sealed record SeedPlaneOptions(int MinimumCells, double MinimumTriangleArea, int Trials = 100,
    double MinimumNormalZ = .65, double MaximumMedianError = .045,
    double MinimumTolerance = .020, double MaximumTolerance = .075, double SigmaMultiplier = 3.5)
{
    internal (PlaneObj Plane, double Tolerance) Fit(PointCloud cloud, IReadOnlyList<int> seeds, CancellationToken token)
    {
        if (MinimumCells < 3 || Trials < 1 || !double.IsFinite(MinimumTriangleArea) || MinimumTriangleArea < 0 ||
            !(MinimumNormalZ > 0 && MinimumNormalZ <= 1) || !double.IsFinite(MaximumMedianError) || MaximumMedianError < 0 ||
            !double.IsFinite(MinimumTolerance) || MinimumTolerance <= 0 || !double.IsFinite(MaximumTolerance) ||
            MaximumTolerance < MinimumTolerance || !double.IsFinite(SigmaMultiplier) || SigmaMultiplier <= 0)
            throw new InvalidDataException("稳健平面拟合的样本数、误差阈值或法向门限无效");
        if (seeds.Count < MinimumCells)
            throw new InvalidDataException($"可用平面种子 {seeds.Count} 个，至少需要 {MinimumCells} 个");
        var random = new Random(537);
        int stride = Math.Max(1, seeds.Count / 350);
        var scores = new double[(seeds.Count + stride - 1) / stride];
        PlaneObj bestPlane = null;
        double best = double.PositiveInfinity;
        for (int attempt = 0; attempt < Trials; attempt++)
        {
            token.ThrowIfCancellationRequested();
            int i = seeds[random.Next(seeds.Count)], j = seeds[random.Next(seeds.Count)], k = seeds[random.Next(seeds.Count)];
            double ux = (double)cloud.X[j] - cloud.X[i], uy = (double)cloud.Y[j] - cloud.Y[i], uz = (double)cloud.Z[j] - cloud.Z[i];
            double vx = (double)cloud.X[k] - cloud.X[i], vy = (double)cloud.Y[k] - cloud.Y[i], vz = (double)cloud.Z[k] - cloud.Z[i];
            double det = ux * vy - uy * vx;
            if (det == 0 || Math.Abs(det) < 2 * MinimumTriangleArea) continue;
            double a = (uz * vy - uy * vz) / det, b = (ux * vz - uz * vx) / det;
            double norm = Math.Sqrt(1 + a * a + b * b);
            if (1 / norm < MinimumNormalZ) continue;
            var plane = new PlaneObj
            {
                NX = -a / norm, NY = -b / norm, NZ = 1 / norm,
                D = (a * cloud.X[i] + b * cloud.Y[i] - cloud.Z[i]) / norm
            };
            for (int s = 0; s < scores.Length; s++)
                scores[s] = Math.Abs(Residual(plane, cloud, seeds[s * stride]));
            Array.Sort(scores);
            double score = scores[scores.Length / 2];
            if (score >= best) continue;
            best = score;
            bestPlane = plane;
        }
        if (bestPlane == null || best > MaximumMedianError)
            throw new InvalidDataException("区域内未找到占主导的平面，请检查遮挡或点云噪声");

        double tolerance = 0;
        for (int iteration = 0; iteration < 2; iteration++)
        {
            token.ThrowIfCancellationRequested();
            var errors = seeds.Select(i => Residual(bestPlane, cloud, i)).Order().ToArray();
            double median = (errors[(errors.Length - 1) / 2] + errors[errors.Length / 2]) * .5;
            for (int i = 0; i < errors.Length; i++) errors[i] = Math.Abs(errors[i] - median);
            Array.Sort(errors);
            tolerance = Math.Clamp(SigmaMultiplier * 1.4826 * errors[errors.Length / 2], MinimumTolerance, MaximumTolerance);
            var kept = seeds.Where(i => Math.Abs(Residual(bestPlane, cloud, i) - median) <= tolerance).ToList();
            bestPlane = PlaneOp.FitPlane(cloud, kept) ?? throw new InvalidDataException("区域平面拟合失败");
        }
        return (bestPlane, tolerance);
    }

    internal static double Residual(PlaneObj plane, PointCloud cloud, int index) =>
        plane.NX * cloud.X[index] + plane.NY * cloud.Y[index] + plane.NZ * cloud.Z[index] + plane.D;
}

internal sealed class RobustSeedPlaneOp : IOperator
{
    public string Driver => "3D Robust Seed Plane";

    public bool Run(OpContext context, ParamBag p)
    {
        var samples = p.Input("Samples") as RadialSamples ?? throw new InvalidDataException("请绑定径向工具的采样区");
        var cloud = samples.Grid.Cloud;
        if (!ReferenceEquals(cloud, context.Clouds.Get(p.Int("IM In"))))
            throw new InvalidDataException("采样区与当前点云不匹配");
        var settings = new SeedPlaneOptions(p.Int("Minimum Cells", 3), p.Dbl("Minimum Triangle Area", 0),
            p.Int("Trials", 100), p.Dbl("Minimum Normal Z", .65), p.Dbl("Maximum Median Error", .045),
            p.Dbl("Minimum Tolerance", .020), p.Dbl("Maximum Tolerance", .075), p.Dbl("Sigma Multiplier", 3.5));
        var fit = settings.Fit(cloud, samples.Seeds, context.CancellationToken);
        context.Vars.Set("Plane", fit.Plane);
        context.Vars.Set("Tolerance", fit.Tolerance);
        context.Vars.Set("Inlier Count", fit.Plane.Inliers);
        return true;
    }
}

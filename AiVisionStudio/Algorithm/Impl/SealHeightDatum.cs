using System.IO;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Qualify the measurement footprint and robustly fit the plate around one seal.</summary>
internal static class SealHeightDatum
{
    // Part-family dimensions (mm), shared with the cap and recessed-land ROIs in the recipe.
    private const double PlateInner = 4.5, PlateOuter = 7, Cell = .20;
    private const int GridWidth = 71, Angles = 36, Bands = 8;

    internal static (PlaneObj Plate, double SurfaceCoverage) Measure(PointCloud cloud, SealGeometry seal, CancellationToken token)
    {
        var sampled = new int[GridWidth * GridWidth];
        Array.Fill(sampled, -1);
        var distances = new double[sampled.Length];
        var occupied = new bool[Angles * Bands];
        var plateIndices = new List<int>();
        double inner = seal.IsOpen ? 2.05 : 0, outer = seal.IsOpen ? 2.45 : 1.90;
        double holeLimit = Math.Pow(seal.HoleRadius + .15, 2);

        for (int i = 0; i < cloud.Count; i++)
        {
            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
            double x = cloud.X[i] - seal.CenterX, y = cloud.Y[i] - seal.CenterY, r2 = x * x + y * y;
            if (!double.IsFinite(r2) || !float.IsFinite(cloud.Z[i])) continue;
            if (r2 >= PlateInner * PlateInner && r2 <= PlateOuter * PlateOuter)
            {
                plateIndices.Add(i);
                // Equal weight per XY cell keeps dense scan lines from dominating outlier rejection.
                int col = (int)Math.Floor((x + PlateOuter) / Cell), row = (int)Math.Floor((y + PlateOuter) / Cell);
                int cell = row * GridWidth + col;
                double dx = x + PlateOuter - (col + .5) * Cell, dy = y + PlateOuter - (row + .5) * Cell;
                double offset = dx * dx + dy * dy;
                if (sampled[cell] < 0 || offset < distances[cell])
                {
                    sampled[cell] = i;
                    distances[cell] = offset;
                }
            }
            else if (r2 >= inner * inner && r2 <= outer * outer)
            {
                double hx = cloud.X[i] - seal.HoleX, hy = cloud.Y[i] - seal.HoleY;
                if (seal.IsOpen && hx * hx + hy * hy <= holeLimit) continue;
                // Equal-area polar bins measure spatial support, independent of input ordering / raster pitch.
                int band = Math.Min(Bands - 1, (int)((r2 - inner * inner) / (outer * outer - inner * inner) * Bands));
                occupied[band * Angles + Sector(x, y)] = true;
            }
        }
        double coverage = occupied.Count(v => v) / (double)occupied.Length;
        if (coverage < .85)
            throw new InvalidDataException($"测高区域覆盖不足（{coverage:P0}），请补扫工件表面");
        var reps = sampled.Where(i => i >= 0).ToArray();
        if (reps.Length < 100)
            throw new InvalidDataException("工件周围可用于基准拟合的板面不足");
        var plate = RobustPlate(cloud, seal, reps, plateIndices, token);
        return (plate, coverage);
    }

    /// <summary>Seed from non-collinear cell triples, then refit actual board points around the median residual.</summary>
    private static PlaneObj RobustPlate(PointCloud cloud, SealGeometry seal, int[] reps, List<int> indices, CancellationToken token)
    {
        var rng = new Random(631);
        var scores = new double[(reps.Length + 5) / 6];
        double best = double.PositiveInfinity, a = 0, b = 0, c = 0;
        for (int trial = 0; trial < 96; trial++)
        {
            token.ThrowIfCancellationRequested();
            int i = reps[rng.Next(reps.Length)], j = reps[rng.Next(reps.Length)], k = reps[rng.Next(reps.Length)];
            double ux = (double)cloud.X[j] - cloud.X[i], uy = (double)cloud.Y[j] - cloud.Y[i], uz = (double)cloud.Z[j] - cloud.Z[i];
            double vx = (double)cloud.X[k] - cloud.X[i], vy = (double)cloud.Y[k] - cloud.Y[i], vz = (double)cloud.Z[k] - cloud.Z[i];
            double det = ux * vy - uy * vx;
            if (Math.Abs(det) < 4) continue;
            double aa = (uz * vy - uy * vz) / det, bb = (ux * vz - uz * vx) / det;
            double cc = cloud.Z[i] - aa * cloud.X[i] - bb * cloud.Y[i];
            for (int s = 0; s < scores.Length; s++)
            {
                int p = reps[s * 6];
                scores[s] = Math.Abs(cloud.Z[p] - aa * cloud.X[p] - bb * cloud.Y[p] - cc);
            }
            Array.Sort(scores);
            double median = scores[scores.Length / 2];
            if (median < best) { best = median; a = aa; b = bb; c = cc; }
        }
        if (best > .06 || !double.IsFinite(best))
            throw new InvalidDataException("周围板面未形成一致平面，请检查工件位置或基面遮挡");
        double Residual(int i) => cloud.Z[i] - a * cloud.X[i] - b * cloud.Y[i] - c;
        var deviations = reps.Select(Residual).ToArray();
        Array.Sort(deviations);
        double offset = deviations[deviations.Length / 2];
        for (int s = 0; s < deviations.Length; s++) deviations[s] = Math.Abs(deviations[s] - offset);
        Array.Sort(deviations);
        double limit = Math.Clamp(4.5 * 1.4826 * deviations[deviations.Length / 2], .025, .12);
        var bySector = new int[Angles];
        foreach (int i in reps)
            if (Math.Abs(Residual(i) - offset) <= limit)
                bySector[Sector(cloud.X[i] - seal.CenterX, cloud.Y[i] - seal.CenterY)]++;
        // Require usable board on all sides, to avoid extrapolating a datum from a small patch.
        for (int quadrant = 0; quadrant < 4; quadrant++)
            if (bySector.Skip(quadrant * 9).Take(9).Count(n => n >= 3) < 3)
                throw new InvalidDataException("工件周围基准板面的角向覆盖不足");
        int count = 0;
        for (int s = 0; s < indices.Count; s++)
        {
            if ((s & 16383) == 0) token.ThrowIfCancellationRequested();
            int i = indices[s];
            if (Math.Abs(Residual(i) - offset) <= limit) indices[count++] = i;
        }
        indices.RemoveRange(count, indices.Count - count);
        return PlaneOp.FitPlane(cloud, indices) ?? throw new InvalidDataException("周围板面拟合失败");
    }

    private static int Sector(double x, double y) =>
        Math.Min(Angles - 1, (int)((Math.Atan2(y, x) + Math.PI) * (Angles / (2 * Math.PI))));
}

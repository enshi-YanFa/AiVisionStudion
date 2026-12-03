using System.IO;

namespace AiVisionStudio.Algorithm.Impl;

internal sealed record SealSectionBin(double DistanceMm, double? ZMm, int Count, string Region);

internal sealed record SealDirectionalMeasurement(double AngleDegrees, double HeightMm, double CenterCapZ,
    double CenterBaseZ, double CapSlope, double BaseSlope, int LeftCount, int RightCount, int CapCount,
    int LeftBins, int RightBins, int CapBins, IReadOnlyList<SealSectionBin> Profile);

/// <summary>Measure the cap against both top-cover flanks on one narrow scan-XY section through the detected center.</summary>
internal static class SealDirectionalProfile
{
    private const double BinPitch = .04, HalfWidth = .12, HalfLength = 6.6;
    private const int HalfBins = 165;

    internal static SealDirectionalMeasurement Measure(PointCloud cloud, SealGeometry seal, double angleDegrees,
        CancellationToken token = default)
    {
        if (seal.IsOpen) throw new InvalidDataException("中央无盖面，无法计算盖面剖面高差");
        if (!double.IsFinite(angleDegrees)) throw new ArgumentException("剖面方向必须为有限角度");
        // Retain direction sense so 'left' and 'right' correspond to the configured angle even for 180°.
        double angle = ((angleDegrees % 360) + 360) % 360;
        var bins = SectionBins(cloud, seal, angle * Math.PI / 180, token);
        double boardStart = seal.StepRadius + 1.08;
        double capEnd = Math.Min(1.90, .60 * seal.StepRadius);
        var populated = bins.Where(b => b.Count >= 3).ToArray();
        var left = populated.Where(b => b.DistanceMm <= -boardStart).ToArray();
        var right = populated.Where(b => b.DistanceMm >= boardStart).ToArray();
        var center = populated.Where(b => Math.Abs(b.DistanceMm) <= capEnd).ToArray();
        var capLeft = center.Where(b => b.DistanceMm < 0).ToArray();
        var capRight = center.Where(b => b.DistanceMm >= 0).ToArray();
        var board = FitBalanced(left, right, minPerSide: 5, "顶盖", token);
        var cap = FitBalanced(capLeft, capRight, minPerSide: (int)(capEnd / BinPitch * .68), "中央盖面", token);

        // Validate actual connected material on both flanks even when the camera frame ends close to the weld.
        if (!HasRun(board.Left, 5) || !HasRun(board.Right, 5))
            throw new InvalidDataException("剖面两侧顶盖的连续有效区不足");
        // A local pit can be a real return without belonging to the nominal cap line.
        // Check for missing acquisition data on the original observed bins, before outlier removal.
        if (capLeft[^1].DistanceMm < -.16 || capRight[0].DistanceMm > .16)
            throw new InvalidDataException("剖面中心缺少实测盖面点");
        var leftUsed = board.Left.ToHashSet();
        var rightUsed = board.Right.ToHashSet();
        var centerUsed = cap.Left.Concat(cap.Right).ToHashSet();
        var profile = bins.Select(b => b with { Region = leftUsed.Contains(b) ? "left"
                                  : rightUsed.Contains(b) ? "right" : centerUsed.Contains(b) ? "center" : "sample" }).ToArray();
        double height = (cap.Z0 - board.Z0) / Math.Sqrt(1 + board.Slope * board.Slope);
        return new SealDirectionalMeasurement(angle, height, cap.Z0, board.Z0, cap.Slope, board.Slope,
            board.Left.Sum(b => b.Count), board.Right.Sum(b => b.Count), centerUsed.Sum(b => b.Count),
            board.Left.Length, board.Right.Length, centerUsed.Count, profile);
    }

    // The profile contains heights of actual point returns, binned across a 0.24 mm strip.
    // Missing bins stay null for the graph; fit lines never generate replacement data.
    private static SealSectionBin[] SectionBins(PointCloud cloud, SealGeometry seal, double radians, CancellationToken token)
    {
        const int n = 2 * HalfBins + 1;
        var heights = new List<float>[n];
        var distances = new double[n];
        double cos = Math.Cos(radians), sin = Math.Sin(radians);
        for (int i = 0; i < cloud.Count; i++)
        {
            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
            double x = cloud.X[i] - seal.CenterX, y = cloud.Y[i] - seal.CenterY;
            double u = x * cos + y * sin, v = -x * sin + y * cos;
            if (!double.IsFinite(u) || !double.IsFinite(v) || Math.Abs(v) > HalfWidth ||
                    Math.Abs(u) > HalfLength || !float.IsFinite(cloud.Z[i])) continue;
            int bin = HalfBins + (int)Math.Round(u / BinPitch);
            (heights[bin] ??= []).Add(cloud.Z[i]);
            distances[bin] += u;
        }
        var result = new SealSectionBin[n];
        for (int i = 0; i < n; i++)
        {
            var z = heights[i];
            if (z == null)
                result[i] = new((i - HalfBins) * BinPitch, null, 0, "sample");
            else
            {
                z.Sort();
                double median = ((double)z[(z.Count - 1) / 2] + z[z.Count / 2]) / 2;
                result[i] = new(distances[i] / z.Count, median, z.Count, "sample");
            }
        }
        return result;
    }

    private sealed record SectionFit(double Z0, double Slope, SealSectionBin[] Left, SealSectionBin[] Right);

    /// <summary>Equal total weight per flank, even when one side has a short measured span. Reject outliers on each side separately.</summary>
    private static SectionFit FitBalanced(SealSectionBin[] left, SealSectionBin[] right, int minPerSide,
        string material, CancellationToken token)
    {
        if (left.Length < minPerSide || right.Length < minPerSide)
            throw new InvalidDataException($"剖面{material}双侧覆盖不足（左 {left.Length} 格，右 {right.Length} 格）");
        double dx = Median(right.Select(b => b.DistanceMm)) - Median(left.Select(b => b.DistanceMm));
        double slope = (Median(right.Select(b => b.ZMm.Value)) - Median(left.Select(b => b.ZMm.Value))) / dx;
        var l = left;
        var r = right;
        double intercept = 0;
        for (int k = 0; k < 3; k++)
        {
            token.ThrowIfCancellationRequested();
            l = Inliers(left, slope);
            r = Inliers(right, slope);
            if (l.Length < minPerSide || r.Length < minPerSide)
                throw new InvalidDataException($"剖面{material}有效拟合点不足");
            double mx = (l.Average(b => b.DistanceMm) + r.Average(b => b.DistanceMm)) / 2;
            double mz = (l.Average(b => b.ZMm.Value) + r.Average(b => b.ZMm.Value)) / 2;
            double covariance(SealSectionBin b) => (b.DistanceMm - mx) * (b.ZMm.Value - mz);
            double variance(SealSectionBin b) => (b.DistanceMm - mx) * (b.DistanceMm - mx);
            slope = (l.Average(covariance) + r.Average(covariance)) / (l.Average(variance) + r.Average(variance));
            intercept = mz - mx * slope;
        }
        return new(intercept, slope, l, r);
    }

    private static SealSectionBin[] Inliers(SealSectionBin[] bins, double slope)
    {
        var residuals = bins.Select(b => b.ZMm.Value - slope * b.DistanceMm).ToArray();
        double center = Median(residuals);
        double mad = Median(residuals.Select(r => Math.Abs(r - center)));
        if (mad > .035)
            throw new InvalidDataException("剖面选定表面离散过大，无法稳定拟合");
        double tolerance = Math.Clamp(3.5 * 1.4826 * mad, .012, .065);
        return bins.Where((b, i) => Math.Abs(residuals[i] - center) <= tolerance).ToArray();
    }

    private static bool HasRun(IReadOnlyList<SealSectionBin> bins, int required)
    {
        int length = 0;
        for (int i = 0; i < bins.Count; i++)
        {
            length = i > 0 && bins[i].DistanceMm - bins[i - 1].DistanceMm > 1.6 * BinPitch ? 1 : length + 1;
            if (length >= required) return true;
        }
        return false;
    }

    private static double Median(IEnumerable<double> values)
    {
        var data = values.Order().ToArray();
        return (data[(data.Length - 1) / 2] + data[data.Length / 2]) / 2;
    }
}

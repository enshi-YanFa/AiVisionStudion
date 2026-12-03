using System.IO;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>An oriented circular step recovered from XY cross-sections of a leveled height map.</summary>
internal readonly record struct CircularStep(Point2d Center, double Radius, double Coverage, int Sign, double EdgeHeight = 0)
{
    public Dictionary<string, object> Native(XyHeightGrid grid)
    {
        var plane = grid.Datum;
        var z = plane == null ? EdgeHeight :
            (Math.Sign(plane.NZ) * EdgeHeight - plane.NX * Center.X - plane.NY * Center.Y - plane.D) / plane.NZ;
        return new()
        {
            ["Type"] = "circle3d", ["_type"] = "circle3d",
            ["Center"] = new MeasureVector3(Center.X, Center.Y, z).Native(),
            ["Radius"] = Radius, ["Coverage"] = Coverage, ["Polarity"] = Sign > 0 ? "Recess" : "Rise",
            ["Normal"] = new MeasureVector3(0, 0, 1).Native()
        };
    }
}

internal sealed record StepSearch(double MinimumHeight = .20, double MinimumRadius = 2.55,
    double MaximumRadius = 4.1, double MinimumCoverage = .70, string Polarity = "Auto",
    double MinimumArea = 9, double MaximumArea = 64, int RayCount = 144)
{
    public static StepSearch From(ParamBag p) => new(p.Dbl("Minimum Height", .20), p.Dbl("Minimum Radius", 2.55),
        p.Dbl("Maximum Radius", 4.1), p.Dbl("Minimum Coverage", .70), p.Str("Polarity", "Auto"),
        p.Dbl("Minimum Area", 9), p.Dbl("Maximum Area", 64), p.Int("Ray Count", 144));

    /// <summary>Segment connected relief features, fit a half-height edge on radial probes, and check angular support.</summary>
    public IEnumerable<CircularStep> Find(XyHeightGrid grid, CancellationToken token)
    {
        if (!(MinimumHeight > 0 && MinimumRadius > 0 && MaximumRadius >= MinimumRadius &&
              MinimumCoverage > 0 && MinimumCoverage <= 1 && MinimumArea >= 0 && MaximumArea > MinimumArea) ||
            !double.IsFinite(MinimumHeight + MaximumRadius + MaximumArea) || RayCount is < 12 or > 4096 ||
            Polarity is not ("Auto" or "Recess" or "Rise"))
            throw new ArgumentException("圆边缘的半径、高度、面积、覆盖率或搜索方向无效");
        if (MaximumRadius < .5 * grid.Pitch)
            throw new InvalidDataException("圆的半径小于栅格分辨率，请减小栅格间距");
        var directions = Rays(RayCount);
        foreach (int sign in Polarity switch { "Recess" => new[] { 1 }, "Rise" => [-1], _ => [1, -1] })
        {
            var mask = new byte[grid.Heights.Length];
            for (int i = 0; i < mask.Length; i++)
            {
                if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
                if (sign * grid.Heights[i] < -MinimumHeight) mask[i] = 255;
            }
            using var mat = Mat.FromPixelData(grid.Height, grid.Width, MatType.CV_8UC1, mask);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
            using var closed = new Mat();
            Cv2.MorphologyEx(mat, closed, MorphTypes.Close, kernel);
            Cv2.FindContours(closed, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            foreach (var contour in contours)
            {
                token.ThrowIfCancellationRequested();
                double area = Cv2.ContourArea(contour) * grid.Pitch * grid.Pitch;
                if (area <= 0 || area < MinimumArea || area > MaximumArea) continue;
                var moment = Cv2.Moments(contour);
                var seed = new Point2d(grid.X0 + moment.M10 / moment.M00 * grid.Pitch,
                                       grid.Y0 + moment.M01 / moment.M00 * grid.Pitch);
                if (Fit(grid, seed, sign, directions, token) is { } step) yield return step;
            }
        }
    }

    internal static Point2d[] Rays(int count) => Enumerable.Range(0, count)
        .Select(i => new Point2d(Math.Cos(i * Math.Tau / count), Math.Sin(i * Math.Tau / count))).ToArray();

    private CircularStep? Fit(XyHeightGrid grid, Point2d seed, int sign, Point2d[] directions, CancellationToken token)
    {
        // Scale the radial caliper window and edge tolerances with the configured radius range.
        double innerScale = MinimumRadius / 2.55, outerScale = MaximumRadius / 4.1;
        double start = 2 * innerScale, end = 4.6 * outerScale;
        double increment = .035 * outerScale;
        var depths = new List<double>();
        foreach (var d in directions)
        {
            token.ThrowIfCancellationRequested();
            for (double r = start; r < 4 * outerScale; r += .12 * outerScale)
            {
                double z = sign * grid.Sample(seed + d * r);
                if (z < -MinimumHeight) depths.Add(z);
            }
        }
        if (depths.Count < directions.Length) return null;
        double threshold = .5 * XyHeightGrid.Quantile(depths, .25);
        var center = seed;
        double radius = 0, coverage = 0;
        var shoulderOffsets = new[] { .25 * outerScale, .45 * outerScale, .65 * outerScale, .85 * outerScale };
        for (int iteration = 0; iteration < 3; iteration++)
        {
            var edge = new List<Point2d>();
            foreach (var d in directions)
            {
                token.ThrowIfCancellationRequested();
                double last = double.NaN;
                for (double r = start; r <= end; r += increment)
                    if (sign * grid.Sample(center + d * r) < threshold) last = r;
                if (!double.IsFinite(last)) continue;
                // A return beyond the boundary distinguishes a physical step from a cropped point cloud.
                if (shoulderOffsets.Any(offset => sign * grid.Sample(center + d * (last + offset)) > -MinimumHeight * .6))
                    edge.Add(center + d * (last + .5 * increment));
            }
            if (edge.Count < Math.Max(3, directions.Length * Math.Min(1, MinimumCoverage + .02))) return null;
            (center, radius) = ProfileMath.FitCircle(edge);
            var inliers = edge.Where(q => Math.Abs(q.DistanceTo(center) - radius) <= .55 * outerScale).ToList();
            coverage = (double)inliers.Count / directions.Length;
            if (inliers.Count < 3 || coverage < MinimumCoverage || inliers.Count < edge.Count * .75) return null;
            (center, radius) = ProfileMath.FitCircle(inliers);
            if (!double.IsFinite(radius) || radius < MinimumRadius || radius > MaximumRadius || center.DistanceTo(seed) > 1.25 * outerScale)
                return null;
        }
        return new(center, radius, coverage, sign, sign * threshold);
    }
}

internal sealed class CircularStepOp : IOperator
{
    public string Driver => "3D Circular Step";

    public bool Run(OpContext context, ParamBag p)
    {
        var grid = p.Input("Grid") as XyHeightGrid ?? throw new ArgumentException("请绑定校平后的 XY 高度栅格");
        var candidates = StepSearch.From(p).Find(grid, context.CancellationToken).ToList();
        if (candidates.Count == 0) throw new InvalidDataException("未找到半径和边缘覆盖率符合设置的圆形台阶");
        context.Vars.Set("Count", candidates.Count);
        var circles = candidates.Select(s => (object)s.Native(grid)).ToList();
        context.Vars.Set("Circle", candidates.Count == 1 ? circles[0] : circles);
        if (candidates.Count == 1)
        {
            var circle = candidates[0];
            context.Vars.Set("Center X", circle.Center.X);
            context.Vars.Set("Center Y", circle.Center.Y);
            context.Vars.Set("Radius", circle.Radius);
            context.Vars.Set("Coverage", circle.Coverage);
            context.Vars.Set("Polarity", circle.Sign > 0 ? "Recess" : "Rise");
        }
        return true;
    }
}

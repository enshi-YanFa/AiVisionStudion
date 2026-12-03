using System.IO;

namespace AiVisionStudio.Algorithm.Impl;

internal sealed record SealFaceMeasurement(PlaneObj GreenPlane, PlaneObj YellowPlane,
    IReadOnlyList<int> GreenPoints, IReadOnlyList<int> YellowPoints, double HeightMm,
    double GreenRmsMm, double YellowRmsMm, double GreenCoverage, double YellowCoverage);

internal sealed record SealFaceSelection(IReadOnlyList<int> GreenPoints, IReadOnlyList<int> YellowPoints,
    double GreenCoverage, double YellowCoverage);

/// <summary>Signed height in mm along the reference normal oriented toward the input cloud's +Z axis.</summary>
internal static class SealFacePlanes
{
    internal static SealFaceMeasurement Measure(PointCloud cloud, SealGeometry seal, CancellationToken token = default)
    {
        var regions = Select(cloud, seal, token);
        var green = PlaneOp.FitPlane(cloud, regions.GreenPoints);
        var yellow = PlaneOp.FitPlane(cloud, regions.YellowPoints);
        if (green == null || yellow == null) throw new InvalidDataException("测量区域无法拟合平面");
        double height = yellow.NX * green.CX + yellow.NY * green.CY + yellow.NZ * green.CZ + yellow.D;
        return FromFits(cloud, seal, regions, green, yellow, height, token);
    }

    internal static SealFaceSelection Select(PointCloud cloud, SealGeometry seal, CancellationToken token)
    {
        var grid = RadialSamplingGrid.Create(cloud, seal.CenterX, seal.CenterY, .12, 75, token);
        double radius = seal.StepRadius;
        double excludeRadius = !seal.OpeningKnown ? 2.5 : seal.IsOpen ? seal.HoleRadius + .18 : 0;
        double excludeX = seal.OpeningKnown ? seal.HoleX : seal.CenterX;
        double excludeY = seal.OpeningKnown ? seal.HoleY : seal.CenterY;
        var inner = RadialSamples.Create(grid, radius, 0, radius - .12, -1, (seal.OpeningKnown ? .72 : .86) * radius,
            excludeX, excludeY, excludeRadius, token);
        var outer = RadialSamples.Create(grid, radius, radius + .75, 9, radius + 1.20, 10, 0, 0, 0, token);
        var innerSeed = new SeedPlaneOptions(95, .35).Fit(cloud, inner.Seeds, token);
        var outerSeed = new SeedPlaneOptions(240, 1.5).Fit(cloud, outer.Seeds, token);
        var green = new ConnectedPlaneOptions(95, 2, 36).Select(inner, innerSeed.Plane, innerSeed.Tolerance, .4, token);
        var yellow = new ConnectedPlaneOptions(240, 5, 13).Select(outer, outerSeed.Plane, outerSeed.Tolerance, 1.6, token);
        return new(green.Indices, yellow.Indices, green.Coverage, yellow.Coverage);
    }

    internal static SealFaceMeasurement FromFits(PointCloud cloud, SealGeometry seal, SealFaceSelection regions,
        PlaneObj green, PlaneObj yellow, double height, CancellationToken token)
    {
        double greenRms = FitRms(cloud, regions.GreenPoints, green, "绿色面", token);
        double yellowRms = FitRms(cloud, regions.YellowPoints, yellow, "黄色顶盖", token);
        double expected = yellow.NX * green.CX + yellow.NY * green.CY + yellow.NZ * green.CZ + yellow.D;
        if (!double.IsFinite(height) || !double.IsFinite(expected) || Math.Abs(expected - height) > 1e-8)
            throw new InvalidDataException("有符号距离与绑定的测量面和基准面不一致");
        if (seal.ObservedLandHeight is double observed && Math.Abs(observed - height) > .12)
            throw new InvalidDataException("孔缘受遮挡且外侧拟合面与可见台面高度不符，请补扫绿色材料面");
        return new(green, yellow, regions.GreenPoints, regions.YellowPoints, height, greenRms, yellowRms,
            regions.GreenCoverage, regions.YellowCoverage);
    }

    private static double FitRms(PointCloud cloud, IReadOnlyList<int> inliers, PlaneObj plane, string face, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (plane == null || plane.NZ < .65 || plane.Inliers != inliers.Count)
            throw new InvalidDataException($"{face}法向无效，请检查扫描方向或遮挡");
        double sumSq = 0;
        for (int n = 0; n < inliers.Count; n++)
        {
            if ((n & 16383) == 0) token.ThrowIfCancellationRequested();
            double residual = SeedPlaneOptions.Residual(plane, cloud, inliers[n]);
            sumSq += residual * residual;
        }
        return Math.Sqrt(sumSq/inliers.Count);
    }
}

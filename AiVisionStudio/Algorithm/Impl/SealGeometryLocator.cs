namespace AiVisionStudio.Algorithm.Impl;

internal sealed record SealGeometry(double CenterX, double CenterY, double StepRadius, bool IsOpen,
    double HoleX, double HoleY, double HoleRadius, double CircleCoverage, double CenterCoverage)
{
    public bool OpeningKnown { get; init; } = true;
    internal double? ObservedLandHeight { get; init; }
}

/// <summary>Legacy recipe adapter for the same XY projection, plane leveling, circular edge, and aperture tools.</summary>
internal static class SealGeometryLocator
{
    public static SealGeometry Locate(PointCloud cloud, CancellationToken token = default) =>
        LocateCore(cloud, false, token);

    public static SealGeometry LocateMaterialFace(PointCloud cloud, CancellationToken token = default) =>
        LocateCore(cloud, true, token);

    private static SealGeometry LocateCore(PointCloud cloud, bool materialOnly, CancellationToken token)
    {
        var grid = XyHeightGrid.Project(cloud, .055, .15, token, minimumPoints: 500, minimumSpan: 6)
            .Level(.023, 6, token);
        var steps = new StepSearch(Polarity: materialOnly ? "Auto" : "Recess").Find(grid, token);
        var result = new ApertureSearch(MinimumMaterialCoverage: materialOnly ? .55 : .90, AllowPartial: materialOnly)
            .MeasureUnique(grid, steps, token);
        return new(result.Step.Center.X, result.Step.Center.Y, result.Step.Radius, result.IsOpen,
            result.Center.X, result.Center.Y, result.Radius, result.Step.Coverage, result.CenterCoverage)
        {
            OpeningKnown = result.Known,
            ObservedLandHeight = result.Known ? null : result.BandHeight
        };
    }
}

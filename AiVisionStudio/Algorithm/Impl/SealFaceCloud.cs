namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Copy the actual fitted points into an independent XYZ/intensity/RGB result, in input coordinates.</summary>
internal static class SealFaceCloud
{
    internal const uint Green = 0x29c57a, Yellow = 0xffca3a;

    internal static PointCloud Build(PointCloud source, IReadOnlyList<int> greenPoints,
        IReadOnlyList<int> yellowPoints, CancellationToken token) =>
        ColoredRegionCloud.Build(source, greenPoints, Green, yellowPoints, Yellow, token);
}

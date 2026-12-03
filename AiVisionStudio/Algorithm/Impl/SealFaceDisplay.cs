namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Describe the signed height dimension in the coordinate system of the coloured result cloud.</summary>
internal static class SealFaceDisplay
{
    public static NativeOverlay3D CreateResultOverlay(PointCloud source, PointCloud resultCloud,
        SealGeometry seal, SealFaceMeasurement measurement, int resultSlot, string owner, CancellationToken token)
    {
        // The material colours are already stored on the result cloud. Only choose the
        // two representative returns here; the fitted planes determine the signed height.
        double greenRadius = seal.StepRadius * (seal.IsOpen || !seal.OpeningKnown ? .78 : .40);
        int greenSample = Pick(measurement.GreenPoints, seal.CenterX + greenRadius);
        int yellowSample = Pick(measurement.YellowPoints, seal.CenterX + 1.6 * seal.StepRadius);

        var green = measurement.GreenPlane;
        var datum = measurement.YellowPlane;
        double height = measurement.HeightMm;
        var anchors = new Dictionary<string, object>
        {
            ["GreenSample"] = Point(source.X[greenSample], source.Y[greenSample], source.Z[greenSample]),
            ["ReferencePoint"] = Point(source.X[yellowSample], source.Y[yellowSample], source.Z[yellowSample]),
            ["GreenPoint"] = Point(green.CX, green.CY, green.CZ),
            ["DatumPoint"] = Point(green.CX - height * datum.NX, green.CY - height * datum.NY, green.CZ - height * datum.NZ),
            ["HeightMm"] = height,
            ["_owned_operation"] = owner
        };
        return new() { Type = "sealheight", ViewIndex = resultSlot, Cloud = resultCloud, Values = anchors };

        int Pick(IReadOnlyList<int> indices, double targetX)
        {
            double nearest = double.PositiveInfinity;
            int sample = indices[0];
            for (int i = 0; i < indices.Count; i++)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                int index = indices[i];
                double dx = source.X[index] - targetX, dy = source.Y[index] - seal.CenterY;
                double distanceSquared = dx * dx + dy * dy;
                if (distanceSquared < nearest)
                {
                    nearest = distanceSquared;
                    sample = index;
                }
            }
            return sample;
        }
    }

    private static Dictionary<string, object> Point(double x, double y, double z) =>
        new() { ["X"] = x, ["Y"] = y, ["Z"] = z };
}

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Pack two selections in source coordinates and assign their configured RGB colors.</summary>
internal static class ColoredRegionCloud
{
    internal static PointCloud Build(PointCloud source, IReadOnlyList<int> first, uint firstColor,
        IReadOnlyList<int> second, uint secondColor, CancellationToken token)
    {
        int count = checked(first.Count + second.Count);
        var result = new PointCloud
        {
            X = new List<float>(count), Y = new List<float>(count), Z = new List<float>(count),
            I = new List<float>(count), ColorsRgb = new uint[count]
        };
        Copy(first, firstColor);
        Copy(second, secondColor);
        token.ThrowIfCancellationRequested();
        return result;

        void Copy(IReadOnlyList<int> indices, uint color)
        {
            for (int i = 0; i < indices.Count; i++)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                int index = indices[i];
                result.ColorsRgb[result.Count] = color;
                result.Add(source.X[index], source.Y[index], source.Z[index],
                    index < source.I.Count ? source.I[index] : 0f);
            }
        }
    }
}

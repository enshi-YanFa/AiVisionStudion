using System.IO;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>XY sampling grid centred on a detected or configured location. Each occupied cell retains its nearest actual return.</summary>
internal sealed record RadialSamplingGrid(PointCloud Cloud, double CenterX, double CenterY,
    double Pitch, int HalfSize, int[] Representatives)
{
    public int Width => HalfSize * 2 + 1;

    public int Cell(double x, double y)
    {
        x -= CenterX;
        y -= CenterY;
        if (!double.IsFinite(x) || !double.IsFinite(y) || Math.Abs(x) > HalfSize * Pitch || Math.Abs(y) > HalfSize * Pitch)
            return -1;
        return (HalfSize + (int)Math.Round(y / Pitch)) * Width + HalfSize + (int)Math.Round(x / Pitch);
    }

    public static RadialSamplingGrid Create(PointCloud cloud, double cx, double cy, double pitch, int halfSize,
        CancellationToken token)
    {
        if (!double.IsFinite(cx) || !double.IsFinite(cy) || !double.IsFinite(pitch) || pitch <= 0 ||
            halfSize < 1 || halfSize > 2047 || !double.IsFinite(halfSize * pitch))
            throw new InvalidDataException("XY 格点中心、采样间距或网格尺寸无效（每侧 1 到 2047 格）");
        int width = 2 * halfSize + 1;
        var representatives = new int[width * width];
        Array.Fill(representatives, -1);
        var grid = new RadialSamplingGrid(cloud, cx, cy, pitch, halfSize, representatives);
        var distances = new double[representatives.Length];
        int count = cloud.Count;
        var xs = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(cloud.X);
        var ys = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(cloud.Y).Slice(0, count);
        var zs = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(cloud.Z).Slice(0, count);
        double limit = halfSize * pitch;
        for (int i = 0; i < xs.Length; i++)
        {
            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
            if (!float.IsFinite(zs[i])) continue;
            // Same cell as Cell(x, y), keeping its column and row so the offsets below need no division.
            double x = xs[i] - cx, y = ys[i] - cy;
            if (!double.IsFinite(x) || !double.IsFinite(y) || Math.Abs(x) > limit || Math.Abs(y) > limit) continue;
            int column = (int)Math.Round(x / pitch), row = (int)Math.Round(y / pitch);
            int cell = (halfSize + row) * width + halfSize + column;
            double dx = x - column * pitch;
            double dy = y - row * pitch;
            double distance = dx * dx + dy * dy;
            if (representatives[cell] >= 0 && distance >= distances[cell]) continue;
            representatives[cell] = i;
            distances[cell] = distance;
        }
        return grid;
    }
}

/// <summary>Candidate XY cells and seed returns on one source scan, optionally masked by an eccentric circular exclusion.</summary>
internal sealed record RadialSamples(RadialSamplingGrid Grid, double Radius, double ExcludeX, double ExcludeY,
    double ExcludeRadius, bool[] Candidates, List<int> Seeds)
{
    public bool Excludes(double x, double y)
    {
        if (ExcludeRadius == 0) return false;
        double dx = x - ExcludeX, dy = y - ExcludeY;
        return dx * dx + dy * dy <= ExcludeRadius * ExcludeRadius;
    }

    public static RadialSamples Create(RadialSamplingGrid grid, double radius, double minimum, double maximum,
        double seedMinimum, double seedMaximum, double excludeX, double excludeY, double excludeRadius,
        CancellationToken token)
    {
        if (!double.IsFinite(radius) || radius <= 0 || !double.IsFinite(minimum) || !double.IsFinite(maximum) ||
            minimum < 0 || maximum <= minimum || !double.IsFinite(seedMinimum) || !double.IsFinite(seedMaximum) ||
            seedMaximum <= seedMinimum || seedMinimum >= maximum || seedMaximum <= minimum ||
            !double.IsFinite(excludeX) || !double.IsFinite(excludeY) || !double.IsFinite(excludeRadius) || excludeRadius < 0)
            throw new InvalidDataException("径向采样的半径、种子范围或排除圆无效");
        var samples = new RadialSamples(grid, radius, excludeX, excludeY, excludeRadius,
            new bool[grid.Representatives.Length], new List<int>());
        var cloud = grid.Cloud;
        for (int cell = 0; cell < samples.Candidates.Length; cell++)
        {
            if ((cell & 16383) == 0) token.ThrowIfCancellationRequested();
            int i = grid.Representatives[cell];
            if (i < 0) continue;
            double x = cloud.X[i], y = cloud.Y[i], dx = x - grid.CenterX, dy = y - grid.CenterY;
            double r = Math.Sqrt(dx * dx + dy * dy);
            if (r < minimum || r > maximum || samples.Excludes(x, y)) continue;
            samples.Candidates[cell] = true;
            if (r > seedMinimum && r < seedMaximum) samples.Seeds.Add(i);
        }
        return samples;
    }

    public override string ToString() => $"径向采样区，{Seeds.Count:N0} 个种子，间距 {Grid.Pitch:G5}";
}

internal sealed class RadialSamplingRegionOp : IOperator
{
    public string Driver => "3D Radial Sampling Region";

    public bool Run(OpContext context, ParamBag p)
    {
        var cloud = CloudSetOp.Require(context, p.Int("IM In"));
        var token = context.CancellationToken;
        double radius = p.Dbl("Radius", 1), pitch = p.Dbl("Pitch", .12);
        int half = p.Int("Half Size", 75);
        double outerScale = p.Bool("Primary Seed Scale", true)
            ? p.Dbl("Seed Maximum Scale", 1) : p.Dbl("Alternate Seed Maximum Scale", 1);
        var grid = RadialSamplingGrid.Create(cloud, p.Dbl("Center X"), p.Dbl("Center Y"), pitch, half, token);
        var samples = RadialSamples.Create(grid, radius,
            radius * p.Dbl("Minimum Scale") + p.Dbl("Minimum Offset"),
            radius * p.Dbl("Maximum Scale", 1) + p.Dbl("Maximum Offset"),
            radius * p.Dbl("Seed Minimum Scale") + p.Dbl("Seed Minimum Offset", -1),
            radius * outerScale + p.Dbl("Seed Maximum Offset"),
            p.Dbl("Exclude X"), p.Dbl("Exclude Y"), p.Dbl("Exclude Radius"), token);
        int[] candidates = grid.Representatives.Where((_, cell) => samples.Candidates[cell]).ToArray();
        context.Vars.Set("Samples", samples);
        context.Vars.Set("Seed Points", new PointSet3D(cloud, samples.Seeds));
        context.Vars.Set("Candidate Points", new PointSet3D(cloud, candidates));
        context.Vars.Set("Seed Count", samples.Seeds.Count);
        context.Vars.Set("Candidate Count", candidates.Length);
        return true;
    }
}

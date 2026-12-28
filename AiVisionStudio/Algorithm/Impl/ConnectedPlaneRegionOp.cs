using System.Buffers;
using System.IO;

namespace AiVisionStudio.Algorithm.Impl;

internal sealed record ConnectedPlaneSelection(int[] Indices, double Coverage, int SampleIndex);

/// <summary>Grow the largest continuous low-slope patch near an input plane and recover its full-resolution returns.</summary>
internal sealed record ConnectedPlaneOptions(int MinimumCells, int MinimumSectorCells, int MaximumMissingSectors,
    double MinimumCoverage = .55, double MaximumSlope = .32, int SectorCount = 36, int MinimumNeighbors = 2)
{
    internal ConnectedPlaneSelection Select(RadialSamples samples, PlaneObj plane, double tolerance,
        double sampleRadiusScale, CancellationToken token)
    {
        if (!double.IsFinite(tolerance) || tolerance <= 0 || !double.IsFinite(MaximumSlope) || MaximumSlope < 0 ||
            !(MinimumCoverage >= 0 && MinimumCoverage <= 1) || MinimumCells < 3 || MinimumSectorCells < 1 ||
            SectorCount < 1 || SectorCount > 65536 || MaximumMissingSectors < 0 || MaximumMissingSectors > SectorCount ||
            MinimumNeighbors < 0 || MinimumNeighbors > 4 || !double.IsFinite(sampleRadiusScale))
            throw new InvalidDataException("平面连通区域的容差、覆盖率或邻域参数无效");
        if (plane == null || !double.IsFinite(plane.NX) || !double.IsFinite(plane.NY) ||
            !double.IsFinite(plane.NZ) || !double.IsFinite(plane.D) ||
            Math.Abs(plane.NX * plane.NX + plane.NY * plane.NY + plane.NZ * plane.NZ - 1) > 1e-6)
            throw new InvalidDataException("种子平面法向无效");
        var grid = samples.Grid;
        var cloud = grid.Cloud;
        var errors = new double[samples.Candidates.Length];
        for (int cell = 0; cell < errors.Length; cell++)
        {
            if ((cell & 16383) == 0) token.ThrowIfCancellationRequested();
            double residual = samples.Candidates[cell] ? SeedPlaneOptions.Residual(plane, cloud, grid.Representatives[cell]) : double.NaN;
            errors[cell] = Math.Abs(residual) <= tolerance ? residual : double.NaN;
        }
        var smooth = new bool[errors.Length];
        Span<int> neighbors = stackalloc int[4];
        for (int cell = 0; cell < errors.Length; cell++)
        {
            if (!double.IsFinite(errors[cell])) continue;
            int count = Neighbors(grid.Width, errors.Length, cell, neighbors), joined = 0;
            for (int k = 0; k < count; k++)
                if (Math.Abs(errors[cell] - errors[neighbors[k]]) <= grid.Pitch * MaximumSlope) joined++;
            smooth[cell] = joined >= MinimumNeighbors;
        }
        var connected = LargestComponent(grid.Width, smooth, token);
        if (connected.Count < MinimumCells)
            throw new InvalidDataException($"连续平坦区域仅 {connected.Count} 格，至少需要 {MinimumCells} 格");
        var cells = new bool[errors.Length];
        var sectors = new int[SectorCount];
        foreach (int cell in connected)
        {
            cells[cell] = true;
            int i = grid.Representatives[cell];
            double theta = Math.Atan2(cloud.Y[i] - grid.CenterY, cloud.X[i] - grid.CenterX);
            sectors[Math.Min(SectorCount - 1, (int)((theta + Math.PI) * SectorCount / Math.Tau))]++;
        }
        double coverage = sectors.Count(n => n >= MinimumSectorCells) / (double)SectorCount;
        int gap = 0, longestGap = 0;
        for (int i = 0; i < 2 * SectorCount; i++)
        {
            gap = sectors[i % SectorCount] < MinimumSectorCells ? gap + 1 : 0;
            longestGap = Math.Max(longestGap, Math.Min(SectorCount, gap));
        }
        if (coverage < MinimumCoverage || longestGap > MaximumMissingSectors)
            throw new InvalidDataException($"平面覆盖不足，有效方位覆盖 {coverage:P1}，最大连续缺失 {longestGap} 个扇区");

        // A dense plane can contain millions of points. Only the exact-size index array
        // escapes this call. Every membership flag is initialized before the second pass.
        int length = cloud.Count;
        var selected = ArrayPool<bool>.Shared.Rent(length);
        try
        {
            int selectedCount = 0, sampleIndex = -1;
            double bestDistance = double.PositiveInfinity, targetX = grid.CenterX + samples.Radius * sampleRadiusScale;
            for (int i = 0; i < length; i++)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                selected[i] = false;
                if (!float.IsFinite(cloud.Z[i])) continue;
                double x = cloud.X[i], y = cloud.Y[i];
                int cell = grid.Cell(x, y);
                if (cell < 0 || !cells[cell] || samples.Excludes(x, y) || Math.Abs(SeedPlaneOptions.Residual(plane, cloud, i)) > tolerance) continue;
                selected[i] = true;
                selectedCount++;
                double dx = x - targetX, dy = y - grid.CenterY, distance = dx * dx + dy * dy;
                if (distance >= bestDistance) continue;
                bestDistance = distance;
                sampleIndex = i;
            }
            if (selectedCount < 3) throw new InvalidDataException("连通区域的实测点不足");
            var indices = new int[selectedCount];
            for (int i = 0, next = 0; i < length; i++)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                if (selected[i]) indices[next++] = i;
            }
            return new(indices, coverage, sampleIndex);
        }
        finally { ArrayPool<bool>.Shared.Return(selected); }
    }

    private static int Neighbors(int width, int length, int cell, Span<int> output)
    {
        int count = 0;
        if (cell % width != 0) output[count++] = cell - 1;
        if (cell % width != width - 1) output[count++] = cell + 1;
        if (cell >= width) output[count++] = cell - width;
        if (cell < length - width) output[count++] = cell + width;
        return count;
    }

    private static List<int> LargestComponent(int width, bool[] pending, CancellationToken token)
    {
        var largest = new List<int>();
        Span<int> neighbors = stackalloc int[4];
        for (int cell = 0; cell < pending.Length; cell++)
        {
            if ((cell & 16383) == 0) token.ThrowIfCancellationRequested();
            if (!pending[cell]) continue;
            var component = new List<int> { cell };
            pending[cell] = false;
            for (int front = 0; front < component.Count; front++)
            {
                if ((front & 16383) == 0) token.ThrowIfCancellationRequested();
                int count = Neighbors(width, pending.Length, component[front], neighbors);
                for (int k = 0; k < count; k++)
                {
                    int next = neighbors[k];
                    if (!pending[next]) continue;
                    component.Add(next);
                    pending[next] = false;
                }
            }
            if (component.Count > largest.Count) largest = component;
        }
        return largest;
    }
}

internal sealed class ConnectedPlaneRegionOp : IOperator
{
    public string Driver => "3D Connected Plane Region";

    public bool Run(OpContext context, ParamBag p)
    {
        var samples = p.Input("Samples") as RadialSamples ?? throw new InvalidDataException("请绑定径向工具的采样区");
        var cloud = samples.Grid.Cloud;
        if (!ReferenceEquals(cloud, context.Clouds.Get(p.Int("IM In"))))
            throw new InvalidDataException("采样区与当前点云不匹配");
        var plane = p.Input("Plane") as PlaneObj ?? throw new InvalidDataException("请绑定种子平面");
        int sectorCount = p.Int("Sector Count", 36);
        var options = new ConnectedPlaneOptions(p.Int("Minimum Cells", 3), p.Int("Minimum Sector Cells", 1),
            p.Int("Maximum Missing Sectors", sectorCount), p.Dbl("Minimum Coverage", .55), p.Dbl("Maximum Slope", .32),
            sectorCount, p.Int("Minimum Neighbors", 2));
        var selection = options.Select(samples, plane, p.Dbl("Tolerance", .05), p.Dbl("Sample Radius Scale", .5), context.CancellationToken);
        int sample = selection.SampleIndex;
        context.Vars.Set("Region", PointSet3D.FromOwnedOrderedIndices(cloud, selection.Indices));
        context.Vars.Set("Point Count", selection.Indices.Length);
        context.Vars.Set("Coverage", selection.Coverage);
        context.Vars.Set("Sample Point", new Dictionary<string, object>
        {
            ["X"] = (double)cloud.X[sample], ["Y"] = (double)cloud.Y[sample], ["Z"] = (double)cloud.Z[sample]
        });
        return true;
    }
}

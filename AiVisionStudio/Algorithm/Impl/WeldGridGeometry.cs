namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Read geometry from valid grid cells; never invent spacing when the borders are missing.</summary>
internal sealed record WeldGridGeometry(double OriginX, double OriginY, double Dx, double Dy)
{
    public static bool TryRead(PointCloud cloud, out WeldGridGeometry geometry, out string error)
    {
        geometry = null; error = "焊道检测需要规则、沿 XY 轴正向排列的有序点云；请先转换点云坐标";
        var grid = cloud.OrderedGrid;
        if (grid == null || grid.PointIndices.Length != (long)grid.Width * grid.Height || cloud.X.Count != cloud.Z.Count || cloud.Y.Count != cloud.Z.Count) return false;
        double dx = double.NaN, dy = double.NaN;
        int first = -1, maxColSpan = 0, maxRowSpan = 0; var firstByColumn = Enumerable.Repeat(-1, grid.Width).ToArray();
        for (int row = 0; row < grid.Height; row++)
        {
            int prevCol = -1;
            for (int col = 0; col < grid.Width; col++)
            {
                int cell = row * grid.Width + col, index = grid.PointIndices[cell];
                if (index < 0) continue;
                if (index >= cloud.Count || !float.IsFinite(cloud.X[index]) || !float.IsFinite(cloud.Y[index])) return false;
                if (first < 0) first = cell;
                if (prevCol >= 0 && col - prevCol > maxColSpan)
                { maxColSpan = col - prevCol; dx = ((double)cloud.X[index] - cloud.X[grid.PointIndices[row * grid.Width + prevCol]]) / maxColSpan; }
                if (firstByColumn[col] >= 0 && row - firstByColumn[col] / grid.Width > maxRowSpan)
                { maxRowSpan = row - firstByColumn[col] / grid.Width; dy = ((double)cloud.Y[index] - cloud.Y[grid.PointIndices[firstByColumn[col]]]) / maxRowSpan; }
                if (firstByColumn[col] < 0) firstByColumn[col] = cell;
                if (prevCol < 0) prevCol = col;
            }
        }
        if (first < 0 || !double.IsFinite(dx) || !double.IsFinite(dy) || dx <= 1e-9 || dy <= 1e-9) return false;
        int firstIndex = grid.PointIndices[first];
        geometry = new(cloud.X[firstIndex] - first % grid.Width * dx, cloud.Y[firstIndex] - first / grid.Width * dy, dx, dy);
        // Check the full mapping: a rotated or distorted acquisition grid cannot use an XY radial sampler.
        for (int cell = 0; cell < grid.PointIndices.Length; cell++)
        {
            int index = grid.PointIndices[cell]; if (index < 0) continue;
            if (index >= cloud.Count || !float.IsFinite(cloud.X[index]) || !float.IsFinite(cloud.Y[index]) ||
                Math.Abs(cloud.X[index] - (geometry.OriginX + cell % grid.Width * dx)) > Math.Max(.0002, dx * .05) ||
                Math.Abs(cloud.Y[index] - (geometry.OriginY + cell / grid.Width * dy)) > Math.Max(.0002, dy * .05))
            { geometry = null; return false; }
        }
        error = ""; return true;
    }
}

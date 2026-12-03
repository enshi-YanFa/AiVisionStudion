using System.Text.Json;
using OpenCvSharp;
using SealInspection.Contracts;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Unit-preserving boundary between the scanner kernel and framework pools.</summary>
public static class SealInspectionData
{
    public static PointCloud ToCloud(ScanGrid scan)
    {
        // Count the valid returns first so the four coordinate buffers are allocated once
        // instead of doubling through the large-object heap on every scan.
        var z = scan.Z; var valid = scan.Valid; var gray = scan.Gray;
        int points = 0;
        for (int i = 0; i < z.Length; i++) if (valid[i] && float.IsFinite(z[i])) points++;
        var cloud = new PointCloud(points); var indices = new int[z.Length];
        int width = scan.Width; double dx = scan.Dx, dy = scan.Dy;
        for (int i = 0, row = 0, column = 0; i < indices.Length; i++)
        {
            if (valid[i] && float.IsFinite(z[i]))
            {
                indices[i] = cloud.Count;
                cloud.Add((float)(column * dx), (float)(row * dy), z[i], gray[i]);
            }
            else indices[i] = -1;
            if (++column == width) { column = 0; row++; }
        }
        cloud.OrderedGrid = new(scan.Width, scan.Height, indices);
        cloud.Raster = new(scan.Width, scan.Height, 0, 0, scan.Dx, scan.Dy, indices);
        return cloud;
    }

    public static ScanGrid FromCloud(PointCloud cloud)
    {
        if (!WeldGridGeometry.TryRead(cloud, out var geometry, out var error)) throw new ArgumentException(error);
        var grid = cloud.OrderedGrid; var raster = cloud.Raster;
        double dx = geometry.Dx, dy = geometry.Dy;
        if (raster != null && raster.Width == grid.Width && raster.Height == grid.Height &&
            raster.OriginX == 0 && raster.OriginY == 0 &&
            Math.Abs(raster.ResolutionX - dx) < 1e-6 && Math.Abs(raster.ResolutionY - dy) < 1e-6)
        { dx = raster.ResolutionX; dy = raster.ResolutionY; }
        if (Math.Abs(geometry.OriginX) > .0002 || Math.Abs(geometry.OriginY) > .0002)
            throw new ArgumentException("密封钉配方采用扫描坐标原点 (0,0)，请使用原始有序点云或 ECD 文件");
        var z = Enumerable.Repeat(float.NaN, grid.PointIndices.Length).ToArray(); var gray = new byte[z.Length]; var valid = new bool[z.Length];
        for (int i = 0; i < z.Length; i++)
        {
            int j = grid.PointIndices[i]; if (j < 0 || !float.IsFinite(cloud.Z[j])) continue;
            z[i] = cloud.Z[j]; valid[i] = true; gray[i] = (byte)Math.Clamp(j < cloud.I.Count ? cloud.I[j] : 0, 0, 255);
        }
        return new(grid.Width, grid.Height, dx, dy, z, gray, valid);
    }

    public static ImageRgb ToRgb(Mat input)
    {
        if (input == null || input.Empty() || input.Depth() != MatType.CV_8U) throw new ArgumentException("2D 分割需要有效的 8 位相机图像");
        var conversion = input.Channels() switch
        {
            1 => ColorConversionCodes.GRAY2RGB,
            3 => ColorConversionCodes.BGR2RGB,
            4 => ColorConversionCodes.BGRA2RGB,
            _ => throw new ArgumentException("仅支持灰度/RGB/RGBA 图像")
        };
        // Write directly to the managed RGB tensor source, avoiding an intermediate full frame.
        var bytes = GC.AllocateUninitializedArray<byte>(checked(input.Width * input.Height * 3));
        using var rgb = Mat.FromPixelData(input.Height, input.Width, MatType.CV_8UC3, bytes);
        Cv2.CvtColor(input, rgb, conversion);
        return new(input.Width, input.Height, bytes);
    }

    // Export only documented measurements; JsonIgnore prevents masks and point arrays
    // from becoming huge variable trees. No NaN and no fabricated zero measurements.
    public static object Output(object value) => Convert(JsonSerializer.SerializeToElement(value));
    private static object Convert(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => Convert(p.Value)),
        JsonValueKind.Array => e.EnumerateArray().Select(Convert).ToArray(),
        JsonValueKind.String => e.GetString(), JsonValueKind.True => true, JsonValueKind.False => false,
        JsonValueKind.Number => e.TryGetInt64(out long n) ? (object)n : e.GetDouble(), _ => null
    };
}

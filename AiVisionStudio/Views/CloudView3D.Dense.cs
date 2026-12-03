using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows.Media.Media3D;
using AiVisionStudio.Algorithm;
using Vector = System.Numerics.Vector;

namespace AiVisionStudio.Views;

public sealed partial class CloudView3D
{
    /// <summary>Calculate exact bounds of a dense XYZ cloud. A nonfinite coordinate excludes the entire point.</summary>
    private static Rect3D DenseBounds(PointCloud cloud, out double minimumZ, out double maximumZ)
    {
        var xs = CollectionsMarshal.AsSpan(cloud.X);
        var ys = CollectionsMarshal.AsSpan(cloud.Y);
        var zs = CollectionsMarshal.AsSpan(cloud.Z);
        int count = xs.Length, width = Vector<float>.Count;
        var positive = new Vector<float>(float.PositiveInfinity);
        var negative = new Vector<float>(float.NegativeInfinity);
        var limit = new Vector<float>(float.MaxValue);
        var allValid = new Vector<int>(-1);
        var minX = positive; var minY = positive; var minZ = positive;
        var maxX = negative; var maxY = negative; var maxZ = negative;
        int i = 0;
        for (; i <= count - width; i += width)
        {
            var x = new Vector<float>(xs.Slice(i, width));
            var y = new Vector<float>(ys.Slice(i, width));
            var z = new Vector<float>(zs.Slice(i, width));
            var valid = Vector.LessThanOrEqual(Vector.Abs(x), limit) &
                        Vector.LessThanOrEqual(Vector.Abs(y), limit) &
                        Vector.LessThanOrEqual(Vector.Abs(z), limit);
            if (valid == allValid)
            {
                minX = Vector.Min(minX, x); minY = Vector.Min(minY, y); minZ = Vector.Min(minZ, z);
                maxX = Vector.Max(maxX, x); maxY = Vector.Max(maxY, y); maxZ = Vector.Max(maxZ, z);
            }
            else
            {
                minX = Vector.Min(minX, Vector.ConditionalSelect(valid, x, positive));
                minY = Vector.Min(minY, Vector.ConditionalSelect(valid, y, positive));
                minZ = Vector.Min(minZ, Vector.ConditionalSelect(valid, z, positive));
                maxX = Vector.Max(maxX, Vector.ConditionalSelect(valid, x, negative));
                maxY = Vector.Max(maxY, Vector.ConditionalSelect(valid, y, negative));
                maxZ = Vector.Max(maxZ, Vector.ConditionalSelect(valid, z, negative));
            }
        }
        double x1 = float.PositiveInfinity, y1 = x1, z1 = x1;
        double x2 = float.NegativeInfinity, y2 = x2, z2 = x2;
        for (int lane = 0; lane < width; lane++)
        {
            x1 = Math.Min(x1, minX[lane]); y1 = Math.Min(y1, minY[lane]); z1 = Math.Min(z1, minZ[lane]);
            x2 = Math.Max(x2, maxX[lane]); y2 = Math.Max(y2, maxY[lane]); z2 = Math.Max(z2, maxZ[lane]);
        }
        for (; i < count; i++)
        {
            float x = xs[i], y = ys[i], z = zs[i];
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) continue;
            x1 = Math.Min(x1, x); y1 = Math.Min(y1, y); z1 = Math.Min(z1, z);
            x2 = Math.Max(x2, x); y2 = Math.Max(y2, y); z2 = Math.Max(z2, z);
        }
        minimumZ = z1; maximumZ = z2;
        return double.IsFinite(x1) ? new Rect3D(x1, y1, z1, x2 - x1, y2 - y1, z2 - z1) : Rect3D.Empty;
    }

    /// <summary>Orthographic top view. Test all sampled points, then colour only the depth winner at each pixel.</summary>
    private void RasterTopHeight(PointCloud cloud, int stride, int width, int height, double dpiX, double dpiY,
        double colorMin, double colorMax)
    {
        var xs = CollectionsMarshal.AsSpan(cloud.X); var ys = CollectionsMarshal.AsSpan(cloud.Y);
        var zs = CollectionsMarshal.AsSpan(cloud.Z);
        double scaleX = _scale * dpiX, scaleY = _scale * dpiY, ox = _ox * dpiX, oy = _oy * dpiY;
        double cx = _cx, cy = _cy, cz = _cz, zScale = ZDisplayScale;
        var pixels = _pixels; var depths = _depths;
        int rendered = 0, sampled = 0;
        for (int i = 0; i < xs.Length; i += stride)
        {
            double x = xs[i] - cx, y = ys[i] - cy, z = zs[i] - cz;
            if (!double.IsFinite(x + y + z)) continue;
            sampled++;
            double px = ox + x * scaleX, py = oy - y * scaleY;
            if (px < 0 || py < 0 || px >= width || py >= height) continue;
            int pixel = (int)py * width + (int)px;
            double depth = z * zScale;
            if (depth >= depths[pixel])
            {
                depths[pixel] = (float)depth;
                pixels[pixel] = i + 1;
            }
            rendered++;
        }
        var scalars = cloud.DisplayScalars?.Length == xs.Length ? cloud.DisplayScalars.AsSpan() : zs;
        double inverse = 1 / Math.Max(1e-12, colorMax - colorMin);
        for (int pixel = 0; pixel < pixels.Length; pixel++)
        {
            int index = pixels[pixel] - 1;
            if (index < 0) continue;
            double scalar = scalars[index];
            double fraction = double.IsFinite(scalar) ? (scalar - colorMin) * inverse : .5;
            pixels[pixel] = HeightPalette[Math.Clamp((int)Math.Floor(fraction * 1275), 0, 1275)];
        }
        _cachedSampledPoints = sampled;
        _cachedRenderedPoints = rendered;
    }
}

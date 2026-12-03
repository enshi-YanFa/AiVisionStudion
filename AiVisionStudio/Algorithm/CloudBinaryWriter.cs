using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace AiVisionStudio.Algorithm;

/// <summary>分块写出小端 XYZ、强度和可选 RGB。按四点交织坐标，编码缓冲区循环复用。</summary>
internal static class CloudBinaryWriter
{
    public static void Write(Stream file, PointCloud cloud, bool ply, CancellationToken token)
    {
        int count = cloud.Count;
        if (count == 0) return;
        var xs = CollectionsMarshal.AsSpan(cloud.X);
        var ys = CollectionsMarshal.AsSpan(cloud.Y);
        var zs = CollectionsMarshal.AsSpan(cloud.Z);
        var intensities = CollectionsMarshal.AsSpan(cloud.I);
        var rgb = cloud.ColorsRgb;
        int stride = rgb == null ? 16 : ply ? 19 : 20;
        const int blockPoints = 16384;
        var bytes = ArrayPool<byte>.Shared.Rent(Math.Min(blockPoints, count) * stride);
        try
        {
            for (int start = 0; start < count;)
            {
                token.ThrowIfCancellationRequested();
                int length = Math.Min(blockPoints, count - start);
                int written = 0;
                if (Sse.IsSupported)
                {
                    int available = Math.Clamp(intensities.Length - start, 0, length);
                    written = InterleaveFour(xs[start..], ys[start..], zs[start..],
                        intensities.Slice(Math.Min(start, intensities.Length), available), bytes, stride);
                    if (rgb != null)
                    {
                        for (int offset = 0; offset < written; offset++)
                            WriteColor(bytes.AsSpan(offset * stride + 16, stride - 16), rgb[start + offset], ply);
                    }
                }
                for (int offset = written; offset < length; offset++)
                {
                    int i = start + offset;
                    var point = bytes.AsSpan(offset * stride, stride);
                    BinaryPrimitives.WriteSingleLittleEndian(point, xs[i]);
                    BinaryPrimitives.WriteSingleLittleEndian(point[4..], ys[i]);
                    BinaryPrimitives.WriteSingleLittleEndian(point[8..], zs[i]);
                    BinaryPrimitives.WriteSingleLittleEndian(point[12..], i < intensities.Length ? intensities[i] : 0);
                    if (rgb != null) WriteColor(point[16..], rgb[i], ply);
                }
                file.Write(bytes, 0, length * stride);
                start += length;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    /// <summary>Transpose four channel vectors into four binary records. SSE is only available on little-endian x86/x64.</summary>
    private static unsafe int InterleaveFour(ReadOnlySpan<float> x, ReadOnlySpan<float> y,
        ReadOnlySpan<float> z, ReadOnlySpan<float> intensity, Span<byte> destination, int stride)
    {
        int count = intensity.Length & ~3;
        fixed (float* px = x, py = y, pz = z, pi = intensity)
        fixed (byte* data = destination)
        {
            var dst = data;
            for (int k = 0; k < count; k += 4, dst += stride * 4)
            {
                var xv = Sse.LoadVector128(px + k); var yv = Sse.LoadVector128(py + k);
                var zv = Sse.LoadVector128(pz + k); var iv = Sse.LoadVector128(pi + k);
                var xyLow = Sse.UnpackLow(xv, yv); var ziLow = Sse.UnpackLow(zv, iv);
                var xyHigh = Sse.UnpackHigh(xv, yv); var ziHigh = Sse.UnpackHigh(zv, iv);
                Sse.Store((float*)dst, Sse.MoveLowToHigh(xyLow, ziLow));
                Sse.Store((float*)(dst + stride), Sse.MoveHighToLow(ziLow, xyLow));
                Sse.Store((float*)(dst + 2 * stride), Sse.MoveLowToHigh(xyHigh, ziHigh));
                Sse.Store((float*)(dst + 3 * stride), Sse.MoveHighToLow(ziHigh, xyHigh));
            }
        }
        return count;
    }

    private static void WriteColor(Span<byte> bytes, uint color, bool ply)
    {
        if (ply)
        {
            bytes[0] = (byte)(color >> 16);
            bytes[1] = (byte)(color >> 8);
            bytes[2] = (byte)color;
        }
        else BinaryPrimitives.WriteUInt32LittleEndian(bytes, color & 0xffffff);
    }
}

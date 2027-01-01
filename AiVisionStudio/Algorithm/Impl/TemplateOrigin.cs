using System.Buffers.Binary;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

// Optional .aiv2dmodel footer. Leave image pixels and mask intact for legacy decoders.
public static class TemplateOrigin
{
    private static ReadOnlySpan<byte> Signature => "AIV_ORIGIN_1"u8;
    private static bool HasOrigin(byte[] data) => data.Length >= 16 + Signature.Length && data.AsSpan().EndsWith(Signature);

    internal static byte[] WithoutOrigin(byte[] data) => HasOrigin(data) ? Write(data, null) : data;

    public static Point2d? Read(byte[] data, int width, int height)
    {
        if (!HasOrigin(data)) return null;
        var values = data.AsSpan(data.Length - Signature.Length - 16);
        double x = BinaryPrimitives.ReadDoubleLittleEndian(values);
        double y = BinaryPrimitives.ReadDoubleLittleEndian(values[8..]);
        if (!(x >= 0 && x < width && y >= 0 && y < height))
            throw new ArgumentException("模板原点超出图像范围");
        return new Point2d(x, y);
    }

    public static byte[] Write(byte[] data, Point2d? origin)
    {
        int length = HasOrigin(data) ? data.Length - Signature.Length - 16 : data.Length;
        if (origin is not {} point) return data[..length];
        var result = new byte[length + 16 + Signature.Length];
        data.AsSpan(0, length).CopyTo(result);
        BinaryPrimitives.WriteDoubleLittleEndian(result.AsSpan(length), point.X);
        BinaryPrimitives.WriteDoubleLittleEndian(result.AsSpan(length + 8), point.Y);
        Signature.CopyTo(result.AsSpan(length + 16));
        return result;
    }
}

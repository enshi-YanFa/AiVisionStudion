using System.Buffers.Binary;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

// Optional .aiv2dmodel footer. Leave image pixels and mask intact for legacy decoders.
public static class TemplateOrigin
{
    private static ReadOnlySpan<byte> Signature => "AIV_ORIGIN_1"u8;
    private static ReadOnlySpan<byte> CropSignature => "AIV_CROP_1"u8;
    private static bool HasOrigin(byte[] data) => data.Length >= 16 + Signature.Length && data.AsSpan().EndsWith(Signature);

    public static Point2d? ReadCropOffset(byte[] data)
    {
        int end = HasOrigin(data) ? data.Length - 16 - Signature.Length : data.Length;
        var payload = data.AsSpan(0, end);
        if (payload.Length < 8 + CropSignature.Length || !payload.EndsWith(CropSignature)) return null;
        var values = payload[(end - 8 - CropSignature.Length)..];
        int x = BinaryPrimitives.ReadInt32LittleEndian(values);
        int y = BinaryPrimitives.ReadInt32LittleEndian(values[4..]);
        return x >= 0 && y >= 0 ? new Point2d(x, y) : null;
    }

    public static byte[] WithCropOffset(byte[] image, Point2d? offset)
    {
        if (offset is not {} point) return image;
        int length = image.Length;
        var result = new byte[length + 8 + CropSignature.Length];
        image.CopyTo(result, 0);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(length), checked((int)point.X));
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(length + 4), checked((int)point.Y));
        CropSignature.CopyTo(result.AsSpan(length + 8));
        return result;
    }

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

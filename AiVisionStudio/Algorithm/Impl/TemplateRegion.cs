using System.Buffers.Binary;
using System.Text.Json;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

// Keep the optional legacy origin last, so older readers can still locate it.
internal sealed record TemplateRegion(string Kind, double X, double Y, double Width, double Height,
    double Rotation, double Inner, double[] Vertices, int Left, int Top, double Angle = 0,
    double Start = 0, double Sweep = 360, double? CompositeSigma = null, double InnerX = 0, double InnerY = 0)
{
    private static ReadOnlySpan<byte> Tag => "AIV_ROI_1"u8;
    private static int Payload(byte[] data, out int length)
    {
        length = 0;
        if (!data.AsSpan().EndsWith(Tag)) return data.Length;
        int end = data.Length - Tag.Length - sizeof(int);
        if (end < 0 || (length = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(end))) < 0 ||
            length > Math.Min(end, 256 * 1024)) throw new ArgumentException("模板区域数据损坏");
        return end - length;
    }

    public static TemplateRegion Read(byte[] bytes)
    {
        if (bytes == null) return null;
        var data = TemplateOrigin.WithoutOrigin(bytes);
        int offset = Payload(data, out int length);
        if (length == 0) return null;
        // This footer is read before the first frame. Avoid constructing the
        // reflection serializer contract for a single small, fixed schema.
        using var document = JsonDocument.Parse(data.AsMemory(offset, length));
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty(nameof(Vertices), out var points) ||
            points.ValueKind != JsonValueKind.Array || points.GetArrayLength() > 4096 ||
            points.GetArrayLength() % 2 != 0)
            throw new ArgumentException("模板区域或原点无效");
        double Number(string name, double fallback = 0) =>
            root.TryGetProperty(name, out var field) ? field.GetDouble() : fallback;
        int Integer(string name) => root.TryGetProperty(name, out var field) &&
            field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var value) ? value : -1;
        var region = new TemplateRegion(
            root.TryGetProperty(nameof(Kind), out var kind) ? kind.GetString() : null,
            Number(nameof(X)), Number(nameof(Y)), Number(nameof(Width)), Number(nameof(Height)),
            Number(nameof(Rotation)), Number(nameof(Inner)), points.EnumerateArray().Select(p => p.GetDouble()).ToArray(),
            Integer(nameof(Left)), Integer(nameof(Top)), Number(nameof(Angle)), Number(nameof(Start)), Number(nameof(Sweep), 360),
            root.TryGetProperty(nameof(CompositeSigma), out var sigma) && sigma.ValueKind != JsonValueKind.Null ? sigma.GetDouble() : null,
            Number(nameof(InnerX)), Number(nameof(InnerY)));
        if (Math.Abs(region.Angle) > 360)
            throw new ArgumentException("模板区域或原点无效");
        // Missing coordinates must not turn into a reference at the source image's top left.
        return string.IsNullOrWhiteSpace(region.Kind) || region.Left < 0 || region.Top < 0
            ? region with { Kind = "legacy" } : region;
    }

    internal static TemplateRegion ReadOrCrop(byte[] bytes, int width, int height)
    {
        var region = Read(bytes);
        if (region != null || bytes == null) return region;
        // Older templates saved the source crop but not the shape. The alpha mask stays in the image.
        if (TemplateOrigin.ReadCropOffset(bytes) is not { } offset) return null;
        return new("rect2d", offset.X + width / 2d, offset.Y + height / 2d,
            width, height, 0, 0, [], (int)offset.X, (int)offset.Y);
    }

    public byte[] Attach(byte[] bytes, Point2d? origin)
    {
        var data = TemplateOrigin.WithoutOrigin(bytes);
        int pos = Payload(data, out _);
        var json = JsonSerializer.SerializeToUtf8Bytes(this);
        var result = new byte[pos + json.Length + sizeof(int) + Tag.Length];
        data.AsSpan(0, pos).CopyTo(result);
        json.CopyTo(result, pos);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(pos + json.Length), json.Length);
        Tag.CopyTo(result.AsSpan(result.Length - Tag.Length));
        return TemplateOrigin.Write(result, origin);
    }
}

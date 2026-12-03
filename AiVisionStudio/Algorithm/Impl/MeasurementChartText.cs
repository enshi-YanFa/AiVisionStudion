using System.Collections.Concurrent;
using System.Windows.Media;
using OpenCvSharp;
using Point = OpenCvSharp.Point;

namespace AiVisionStudio.Algorithm.Impl;

// Hershey fonts have no Chinese glyphs. Rasterize the installed typeface outlines into the
// result Mat so screenshots, HMI and saved images carry the same labels, without a UI dispatcher.
internal sealed class MeasurementChartText
{
    private sealed record Glyph(int Left, int Top, int Width, int Height, byte[] Mask, double Advance);
    private static readonly ConcurrentDictionary<(char, int), Glyph> Cache = new();
    private readonly GlyphTypeface typeface;

    public MeasurementChartText()
    {
        if (!new Typeface("Microsoft YaHei UI").TryGetGlyphTypeface(out typeface)
            && !new Typeface("Microsoft YaHei").TryGetGlyphTypeface(out typeface)
            && !new Typeface("Segoe UI").TryGetGlyphTypeface(out typeface))
            throw new InvalidOperationException("缺少可用于测量结果图的系统字体");
    }

    public int MeasureWidth(string text, int size)
    {
        double width = 0;
        foreach (char c in text)
        {
            typeface.CharacterToGlyphMap.TryGetValue(c, out ushort index);
            width += typeface.AdvanceWidths[index] * size;
        }
        return (int)Math.Ceiling(width);
    }

    public unsafe void Draw(Mat image, string text, int left, int baseline, int size, Scalar color)
    {
        double x = left;
        int rows = image.Rows, cols = image.Cols;
        foreach (char c in text)
        {
            var glyph = Cache.GetOrAdd((c, size), k => MakeGlyph(k.Item1, k.Item2));
            int start = (int)Math.Round(x) + glyph.Left, top = baseline + glyph.Top;
            for (int gy = Math.Max(0, -top); gy < glyph.Height && top + gy < rows; gy++)
            {
                byte* row = (byte*)image.Ptr(top + gy);
                for (int gx = Math.Max(0, -start); gx < glyph.Width && start + gx < cols; gx++)
                {
                    int alpha = glyph.Mask[gy * glyph.Width + gx];
                    if (alpha == 0) continue;
                    byte* pixel = row + (start + gx) * 3;
                    pixel[0] = (byte)(((255 - alpha) * pixel[0] + alpha * color.Val0) / 255);
                    pixel[1] = (byte)(((255 - alpha) * pixel[1] + alpha * color.Val1) / 255);
                    pixel[2] = (byte)(((255 - alpha) * pixel[2] + alpha * color.Val2) / 255);
                }
            }
            x += glyph.Advance;
            if (x >= cols) break;
        }
    }

    private Glyph MakeGlyph(char c, int size)
    {
        if (!typeface.CharacterToGlyphMap.TryGetValue(c, out var index)) index = 0;
        const int scale = 4;
        double advance = typeface.AdvanceWidths[index] * size;
        var shape = typeface.GetGlyphOutline(index, size, size).GetFlattenedPathGeometry(.15, ToleranceType.Absolute);
        if (shape.Bounds.IsEmpty) return new Glyph(0, 0, 0, 0, [], advance);
        int left = (int)Math.Floor(shape.Bounds.Left) - 1, top = (int)Math.Floor(shape.Bounds.Top) - 1;
        int width = (int)Math.Ceiling(shape.Bounds.Right) - left + 1, height = (int)Math.Ceiling(shape.Bounds.Bottom) - top + 1;
        var paths = new List<Point[]>();
        foreach (var figure in shape.Figures)
        {
            var points = new List<System.Windows.Point> { figure.StartPoint };
            foreach (var segment in figure.Segments)
            {
                if (segment is PolyLineSegment poly) points.AddRange(poly.Points);
                else if (segment is LineSegment line) points.Add(line.Point);
            }
            if (points.Count >= 3)
                paths.Add(points.Select(p => new Point((int)Math.Round((p.X - left) * scale), (int)Math.Round((p.Y - top) * scale))).ToArray());
        }
        if (paths.Count == 0) return new Glyph(0, 0, 0, 0, [], advance);
        using var large = new Mat(height * scale, width * scale, MatType.CV_8UC1, Scalar.Black);
        Cv2.FillPoly(large, paths, Scalar.White);
        using var small = new Mat();
        Cv2.Resize(large, small, new Size(width, height), interpolation:InterpolationFlags.Area);
        var mask = new byte[width * height];
        System.Runtime.InteropServices.Marshal.Copy(small.Data, mask, 0, mask.Length);
        return new Glyph(left, top, width, height, mask, advance);
    }
}

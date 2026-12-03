using System.Globalization;
using System.Windows;
using System.Windows.Media;
using static AiVisionStudio.Views.NativeOverlayData;

namespace AiVisionStudio.Views;

public sealed partial class CloudView3D
{
    private static readonly Color GreenMark = System.Windows.Media.Color.FromRgb(143, 255, 224);
    private static readonly Color DatumMark = System.Windows.Media.Color.FromRgb(255, 226, 138);
    private static readonly Brush MarkBackground = new SolidColorBrush(System.Windows.Media.Color.FromArgb(235, 18, 32, 40));
    private static readonly Pen MarkOutline = new(MarkBackground, 3.5);
    private static readonly Pen GreenStroke = new(new SolidColorBrush(GreenMark), 1.6);
    private static readonly Pen DatumStroke = new(new SolidColorBrush(DatumMark), 1.6);
    private static readonly Pen HeightStroke = new(Brushes.White, 1.25);

    static CloudView3D()
    {
        MarkOutline.Freeze();
        GreenStroke.Freeze();
        DatumStroke.Freeze();
        HeightStroke.Freeze();
    }

    /// <summary>The markers have fixed screen sizes. Only the segment between the fitted centroid
    /// and its perpendicular foot represents measured height. The sample symbols mark real returns.</summary>
    private void DrawDimension(DrawingContext dc, IReadOnlyDictionary<string, object> data, bool legacy)
    {
        Point Position(string key) => NativePoint(Vector(data, key, defaultZ: double.NaN));
        var center = Position(legacy ? "GreenPoint" : "Start Point");
        var foot = Position(legacy ? "DatumPoint" : "End Point");
        string first = legacy ? "GreenSample" : "First Sample", second = legacy ? "ReferencePoint" : "Second Sample";
        Point? greenSample = data.ContainsKey(first) ? Position(first) : null;
        Point? referenceSample = data.ContainsKey(second) ? Position(second) : null;
        double height = Number(data, legacy ? "HeightMm" : "Dimension Value");
        string Label(string key, string fallback) => data.GetValueOrDefault(key)?.ToString() ?? fallback;
        var occupied = new List<Rect>(7);
        foreach (var point in new Point?[] { center, foot, greenSample, referenceSample })
            if (point is Point p) occupied.Add(new Rect(p.X - 9, p.Y - 9, 18, 18));

        DrawMarkedLine(dc, center, foot, HeightStroke);
        var middle = center + (foot - center) * .5;
        string reading = height.ToString("+0.00000;-0.00000;0.00000", CultureInfo.InvariantCulture);
        DrawHeightCallout(dc, middle, Text($"{Label("Caption", "高差")} {reading} {Label("Unit", "mm")}", 12, Colors.White, FontWeights.SemiBold),
            Text(Label("Legend", "＋ 拟合重心   □ 基准投影"), 10.5, Colors.Gainsboro, FontWeights.Normal), HeightStroke, occupied);
        if (greenSample is Point green)
            DrawHeightCallout(dc, green, Text(Label("First Label", "绿面实测点"), 11, GreenMark, FontWeights.Normal), null, GreenStroke, occupied);
        if (referenceSample is Point reference)
            DrawHeightCallout(dc, reference, Text(Label("Second Label", "基准实测点"), 11, DatumMark, FontWeights.Normal), null, DatumStroke, occupied);

        // The larger open square remains visible around the cross even in a top view.
        var square = new Rect(foot.X - 6, foot.Y - 6, 12, 12);
        dc.DrawRectangle(null, MarkOutline, square);
        dc.DrawRectangle(null, DatumStroke, square);
        DrawMarkedLine(dc, center + new Vector(-3.5, 0), center + new Vector(3.5, 0), GreenStroke);
        DrawMarkedLine(dc, center + new Vector(0, -3.5), center + new Vector(0, 3.5), GreenStroke);

        if (greenSample is Point g)
        {
            var diamond = Polygon([g + new Vector(0, -9), g + new Vector(9, 0),
                g + new Vector(0, 9), g + new Vector(-9, 0)]);
            dc.DrawGeometry(null, MarkOutline, diamond);
            dc.DrawGeometry(null, GreenStroke, diamond);
        }
        if (referenceSample is Point r)
        {
            var triangle = Polygon([r + new Vector(0, -7), r + new Vector(6, 4), r + new Vector(-6, 4)]);
            dc.DrawGeometry(null, MarkOutline, triangle);
            dc.DrawGeometry(null, DatumStroke, triangle);
        }
    }

    private static void DrawMarkedLine(DrawingContext dc, Point start, Point end, Pen stroke)
    {
        dc.DrawLine(MarkOutline, start, end);
        dc.DrawLine(stroke, start, end);
    }

    // Keep labels close to their projected anchors while leaving every marker and earlier label visible.
    private void DrawHeightCallout(DrawingContext dc, Point anchor, FormattedText title, FormattedText detail,
        Pen stroke, List<Rect> occupied)
    {
        var viewport = new Rect(RenderSize);
        double width = Math.Ceiling(Math.Max(title.Width, detail?.Width ?? 0)) + 12;
        double height = Math.Ceiling(title.Height + (detail?.Height ?? 0)) + 5;
        if (!viewport.Contains(anchor) || width + 6 > viewport.Width || height + 6 > viewport.Height) return;
        foreach (double dy in new[] { -height - 14, 14, -height / 2, -height - 34, 34 })
        {
            foreach (double dx in new[] { 19d, -width - 19 })
            {
                var rect = new Rect(
                    Math.Clamp(anchor.X + dx, 3, viewport.Width - width - 3),
                    Math.Clamp(anchor.Y + dy, 3, viewport.Height - height - 3), width, height);
                if (occupied.Any(rect.IntersectsWith)) continue;
                var edge = new Point(Math.Clamp(anchor.X, rect.Left, rect.Right),
                    Math.Clamp(anchor.Y, rect.Top + 2, rect.Bottom - 2));
                DrawMarkedLine(dc, anchor, edge, stroke);
                dc.DrawRoundedRectangle(MarkBackground, null, rect, 3, 3);
                var at = rect.TopLeft + new Vector(6, 2);
                dc.DrawText(title, at);
                if (detail != null) dc.DrawText(detail, at + new Vector(0, title.Height));
                occupied.Add(rect);
                RenderedLabelCount++;
                RenderedMaxLabelSize = Math.Max(RenderedMaxLabelSize, detail == null ? 11 : 12);
                return;
            }
        }
    }
}

using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using AiVisionStudio.Models;

namespace AiVisionStudio.Views;

internal static partial class StudioIcons
{
    private const uint Aqua = 0x54E5FF, Mint = 0x66EDB5, Sky = 0x86C3FF, Gold = 0xFFDA69,
        Orange = 0xFFAE60, Violet = 0xC1A6FF, Pink = 0xFF9FD4, Red = 0xFF7A85;
    private readonly record struct Icon(string Shape, uint Color, string Mark = null);
    private static readonly ConcurrentDictionary<Icon, DrawingImage> Cache = new();

    private static SolidColorBrush BrushFor(uint rgb) =>
        new(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    internal static DrawingImage For(string id, string name = null)
    {
        if (!Catalog.TryGetValue(id ?? "", out var icon))
            icon = new("extension", Aqua);

        // An explicit script title may describe its role. Keep the code mark and original tooltip.
        if (icon.Shape is "code" or "sharp" && !string.IsNullOrWhiteSpace(name))
        {
            var role = name.TrimStart().Split(new[] { ' ', '·', '：', ':' }, 2)[0] switch
            {
                "读取点表" or "读取拍位点表" or "读取表格" => "table",
                "双基准校正" or "坐标校正" or "位置校正" => "axes",
                "修正点位" or "定位补偿" => "target",
                "有无判定" or "结果判定" => "test",
                "核对检测数量" or "数量统计" => "bars",
                "整件判定" or "结果汇总" => "checklist",
                _ => null
            };
            if (role != null) icon = new(role, Pink, "code");
        }
        return Cache.GetOrAdd(icon, Draw);
    }

    internal static string Hint(string driver)
    {
        var label = DriverCatalog.Translate(driver);
        return string.IsNullOrEmpty(label) || label == driver ? driver : $"{label}  ·  {driver}";
    }

    private static DrawingImage Draw(Icon icon)
    {
        var group = new DrawingGroup();
        var shape = Shapes[icon.Shape];
        var accent = BrushFor(icon.Color);
        using (var dc = group.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 24, 24));
            if (icon.Mark != null) dc.PushTransform(new ScaleTransform(.81, .81));
            Stroke(dc, shape.Outline, BrushFor(0xE8F3FF), 1.95);
            Stroke(dc, shape.Highlight, accent, 2.1);
            if (shape.Fill.Length != 0) dc.DrawGeometry(accent, null, Geometry.Parse(shape.Fill));
            if (icon.Mark != null)
            {
                dc.Pop();
                dc.PushTransform(new TranslateTransform(18, 18));
                var ink = BrushFor(0x14223B);
                dc.DrawEllipse(accent, new Pen(ink, .75), new Point(), 5.6, 5.6);
                if (Marks.TryGetValue(icon.Mark, out var mark))
                    Stroke(dc, mark, ink, 1.6);
                else
                {
                    // Initials distinguish device families and named filter variants.
                    if (icon.Mark.Length != 1) throw new InvalidOperationException(icon.Mark);
                    var text = new FormattedText(icon.Mark, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                        new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                        9, ink, 1);
                    dc.DrawGeometry(ink, null, text.BuildGeometry(new Point(-text.Width / 2, -text.Height / 2)));
                }
                dc.Pop();
            }
        }
        var result = new DrawingImage(group);
        result.Freeze();
        return result;
    }

    private static void Stroke(DrawingContext dc, string data, Brush brush, double width)
    {
        if (data.Length == 0) return;
        var pen = new Pen(brush, width)
        {
            StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
        };
        dc.DrawGeometry(null, pen, Geometry.Parse(data));
    }
}

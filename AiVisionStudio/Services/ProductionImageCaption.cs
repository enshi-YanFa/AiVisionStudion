using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace AiVisionStudio.Services;

internal sealed record ProductionImageCaption(IReadOnlyList<CaptionBlock> Blocks)
{
    public ProductionImageCaption(bool? isOk, string detail) : this([new CaptionBlock(isOk, detail)]) { }

    public void Draw(DrawingContext drawing, Size imageSize, Func<Point3D, Point> project = null)
    {
        foreach (var block in Blocks) block.Draw(drawing, imageSize, project);
    }
}

internal sealed record CaptionBlock(bool? IsOk, string Detail, Point3D? Position = null)
{
    public void Draw(DrawingContext drawing, Size imageSize, Func<Point3D, Point> project = null)
    {
        if (!IsOk.HasValue && string.IsNullOrEmpty(Detail)) return;
        double scale = Math.Min(imageSize.Width, imageSize.Height) / 720;
        double margin = 14 * scale;
        double padding = 10 * scale;
        double gap = IsOk.HasValue && !string.IsNullOrEmpty(Detail) ? 4 * scale : 0;
        double textWidth = imageSize.Width - 2 * (margin + padding);
        var typeface = new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var statusBrush = new SolidColorBrush(IsOk == true ? Color.FromRgb(125, 231, 164) : Color.FromRgb(255, 145, 152));
        var status = !IsOk.HasValue ? null : new FormattedText(ProductionArchive.Status(IsOk), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            typeface, 36 * scale, statusBrush, 1) { MaxTextWidth = textWidth };
        double statusHeight = status?.Height ?? 0;
        var detail = string.IsNullOrEmpty(Detail) ? null : new FormattedText(Detail, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            typeface, 24 * scale, Brushes.White, 1)
        {
            MaxTextWidth = textWidth,
            MaxTextHeight = imageSize.Height - 2 * (margin + padding) - statusHeight - gap,
            Trimming = TextTrimming.CharacterEllipsis
        };
        var width = Math.Max(status?.Width ?? 0, detail?.Width ?? 0) + 2 * padding;
        var height = statusHeight + 2 * padding + gap + (detail?.Height ?? 0);
        var background = new SolidColorBrush(Color.FromArgb(232, 14, 22, 36));
        var origin = new Point(margin, margin);
        if (Position is { } point)
        {
            origin = project == null ? new Point(point.X, point.Y) : project(point);
            origin.X = Math.Clamp(origin.X, 0, Math.Max(0, imageSize.Width - width));
            origin.Y = Math.Clamp(origin.Y, 0, Math.Max(0, imageSize.Height - height));
        }
        drawing.DrawRoundedRectangle(background, null, new Rect(origin.X, origin.Y, width, height), 4 * scale, 4 * scale);
        if (status != null) drawing.DrawText(status, new Point(origin.X + padding, origin.Y + padding));
        if (detail != null)
            drawing.DrawText(detail, new Point(origin.X + padding, origin.Y + padding + statusHeight + gap));
    }
}

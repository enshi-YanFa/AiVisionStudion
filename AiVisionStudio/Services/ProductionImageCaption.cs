using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace AiVisionStudio.Services;

internal sealed record ProductionImageCaption(bool IsOk, string Detail)
{
    public void Draw(DrawingContext drawing, Size imageSize)
    {
        double scale = Math.Min(imageSize.Width, imageSize.Height) / 720;
        double margin = 14 * scale;
        double padding = 10 * scale;
        double gap = 4 * scale;
        double textWidth = imageSize.Width - 2 * (margin + padding);
        var typeface = new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var statusBrush = new SolidColorBrush(IsOk ? Color.FromRgb(125, 231, 164) : Color.FromRgb(255, 145, 152));
        var status = new FormattedText(IsOk ? "OK" : "NG", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            typeface, 36 * scale, statusBrush, 1) { MaxTextWidth = textWidth };
        var detail = string.IsNullOrEmpty(Detail) ? null : new FormattedText(Detail, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            typeface, 24 * scale, Brushes.White, 1)
        {
            MaxTextWidth = textWidth,
            MaxTextHeight = imageSize.Height - 2 * (margin + padding) - status.Height - gap,
            Trimming = TextTrimming.CharacterEllipsis
        };
        var width = Math.Max(status.Width, detail?.Width ?? 0) + 2 * padding;
        var height = status.Height + 2 * padding + (detail == null ? 0 : gap + detail.Height);
        var background = new SolidColorBrush(Color.FromArgb(232, 14, 22, 36));
        drawing.DrawRoundedRectangle(background, null, new Rect(margin, margin, width, height), gap, gap);
        drawing.DrawText(status, new Point(margin + padding, margin + padding));
        if (detail != null)
            drawing.DrawText(detail, new Point(margin + padding, margin + padding + status.Height + gap));
    }
}

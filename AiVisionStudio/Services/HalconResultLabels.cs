#if HALCON_DL
using AiVisionStudio.Algorithm.Impl;
using OpenCvSharp;
using System.Security.Cryptography.Pkcs;

namespace AiVisionStudio.Services;

/// <summary>Embeds readable model class names in the inference frame shared by the viewer and archive.</summary>
internal static class HalconResultLabels
{
    private readonly record struct Label(int ClassId, string Text, Rect Region);

    internal static void Draw(HalconDlResult result, Rect area, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (result.Candidates.Count == 0 && result.ClassId == null) return;
        var image = result.MarkedImage;
        var frame = new Rect(0, 0, image.Width, image.Height);
        area = area.Intersect(frame);
        if (area.Width <= 0 || area.Height <= 0 || frame.Width < 12 || frame.Height < 12) return;

        var font = new MeasurementChartText();
        // Approximately 15 px at a 1200 px fit, including on multi-megapixel camera images.
        int size = Math.Clamp(Math.Max(image.Width, image.Height) / 77, 14, 96);
        size = Math.Min(size, Math.Min(frame.Height * 2 / 3, frame.Width / 2));
        int padding = Math.Max(2, size / 5);
        int strip = Math.Max(2, size / 8);
        int height = Math.Min(frame.Height, size + 2 * padding);
        var occupied = new List<Rect>();

        foreach (var label in GetLabels(result, area))
        {
            token.ThrowIfCancellationRequested();
            int inset = strip + 2 * padding;
            // A tiny inspection ROI still has a class. Its caption can sit just outside it on the result frame.
            var limit = font.MeasureWidth(label.Text, size) + inset <= area.Width && height <= area.Height ? area : frame;
            string text = FitText(font, label.Text, size, limit.Width - inset);
            if (text.Length == 0) continue;
            int width = Math.Min(limit.Width, font.MeasureWidth(text, size) + inset);
            var plate = Place(label.Region, limit, width, height, padding, occupied);
            if (plate.Width == 0 && limit != frame)
                plate = Place(label.Region, frame, width, height, padding, occupied);
            if (plate.Width == 0) continue;
            occupied.Add(plate);
            using var patch = image.SubMat(plate);
            patch.SetTo(new Scalar(35, 31, 30));
            using var bar = patch.SubMat(new Rect(0, 0, strip, height));
            bar.SetTo(HalconDlInference.ClassColor(label.ClassId));
            font.Draw(patch, text, strip + padding, padding + (int)Math.Ceiling(size * .86), size, Scalar.White);
        }
    }

    private static IEnumerable<Label> GetLabels(HalconDlResult result, Rect area)
    {
        if (result.ModelType == "classification" && result.ClassId is int id)
        {
            string label = Name(result.ClassName, id);
            if (result.ClassConfidence is double score) label += FormattableString.Invariant($" {score:F3}");
            yield return new Label(id, label, new Rect(area.X, area.Y, 1, 1));
            yield break;
        }
        if (result.ModelType == "segmentation")
        {
            // Adjacent speckles from one defect can produce many small connected regions of the same class.
            foreach (var group in result.Candidates.GroupBy(candidate => candidate.ClassId))
            {
                var largest = group.MaxBy(candidate => candidate.AreaPixels);
                string label = Name(largest.ClassName, group.Key);
                int count = group.Count();
                if (count > 1) label += $" ×{count}";
                yield return new Label(group.Key, label, Bounds(largest));
            }
            yield break;
        }
        foreach (var candidate in result.Candidates)
        {
            var label = FormattableString.Invariant($"{Name(candidate.ClassName, candidate.ClassId)} {candidate.Confidence:F3}");
            yield return new Label(candidate.ClassId, label, Bounds(candidate));
        }
    }

    private static string Name(string name, int id) => string.IsNullOrWhiteSpace(name) ? $"ID {id}" : name;
    private static Rect Bounds(HalconDlPrediction candidate) => new(candidate.X, candidate.Y, candidate.Width, candidate.Height);

    private static string FitText(MeasurementChartText font, string text, int size, int limit)
    {
        if (font.MeasureWidth(text, size) <= limit) return text;
        int available = limit - font.MeasureWidth("…", size);
        if (available < 0) return "";
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (font.MeasureWidth(text[..mid], size) <= available) lo = mid;
            else hi = mid - 1;
        }
        return text[..lo] + "…";
    }

    private static Rect Place(Rect target, Rect area, int width, int height, int gap, List<Rect> occupied)
    {
        int x = target.X + (target.Width - width) / 2;
        int y = target.Y + (target.Height - height) / 2;
        Rect Position(int left, int top) => new(Math.Clamp(left, area.X, area.Right - width),
            Math.Clamp(top, area.Y, area.Bottom - height), width, height);
        bool IsFree(Rect plate) => !occupied.Any(other => other.X < plate.Right && other.Right > plate.X
            && other.Y < plate.Bottom && other.Bottom > plate.Y);

        Rect[] around =
        [
            Position(x, target.Y - height - gap), Position(x, target.Bottom + gap),
            Position(target.Right + gap, y), Position(target.X - width - gap, y)
        ];
        foreach (var plate in around)
        {
            var collision = target.Intersect(plate);
            if ((collision.Width == 0 || collision.Height == 0) && IsFree(plate)) return plate;
        }
        // Clustered regions may share an edge. Stack next to an existing label so both names stay legible.
        foreach (var other in occupied)
        {
            var above = Position(x, other.Y - height - gap);
            if (IsFree(above)) return above;
            var below = Position(x, other.Bottom + gap);
            if (IsFree(below)) return below;
        }
        var vacant = around.FirstOrDefault(IsFree);
        if (vacant.Width > 0) return vacant;
        // In a dense column, use another column only after all anchored positions are occupied.
        for (int row = area.Y; row <= area.Bottom - height; row += height + gap)
            for (int col = area.X; col <= area.Right - width; col += width + gap)
            {
                var plate = new Rect(col, row, width, height);
                if (IsFree(plate)) return plate;
            }
        return default;
    }
}
#endif

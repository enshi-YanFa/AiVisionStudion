using System.Globalization;
using OpenCvSharp;
using Point = OpenCvSharp.Point;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Render the measured direction profiles into IM1. Blank bins break the trace.</summary>
internal static class SealSectionDisplay
{
    private const int Width = 840, RowHeight = 250, X0 = 87, X1 = 810;
    private static readonly Scalar Paper = new(250, 249, 247), Ink = new(61, 45, 30);
    private static readonly Scalar Grid = new(226, 223, 218), Trace = new(130, 111, 90);
    private static readonly Scalar Plate = new(127, 134, 9), Cap = new(62, 125, 229), Fit = new(29, 60, 164);

    internal static Mat Render(IReadOnlyList<SealDirectionalMeasurement> profiles, string message = null)
    {
        int count = profiles.Count;
        var image = new Mat(120 + Math.Max(1, count) * RowHeight, Width, MatType.CV_8UC3, Paper);
        try
        {
            var font = new MeasurementChartText();
            font.Draw(image, "盖心方向剖面与两侧顶盖基准", 24, 38, 24, Ink);
            if (count == 0)
            {
                font.Draw(image, string.IsNullOrWhiteSpace(message) ? "本轮无有效盖面剖面" : message, 28, 140, 24, Ink);
                return image;
            }

            if (!string.IsNullOrWhiteSpace(message) && message != "有效")
                font.Draw(image, message, 25, 55, 14, Ink);
            // Keep both directions on the same height scale so their shapes can be compared directly.
            double low = 0, high = 0;
            foreach (var profile in profiles)
                foreach (var bin in profile.Profile)
                    if (bin.ZMm is double z && double.IsFinite(z))
                    {
                        double h = RelativeHeight(profile, bin.DistanceMm, z);
                        low = Math.Min(low, h);
                        high = Math.Max(high, h);
                        if (bin.Region == "center")
                        {
                            double fit = CapHeight(profile, bin.DistanceMm);
                            low = Math.Min(low, fit);
                            high = Math.Max(high, fit);
                        }
                    }
            double margin = Math.Max(.01, (high - low) * .09);
            for (int i = 0; i < count; i++)
                DrawSection(image, font, profiles[i], 68 + i * RowHeight, low - margin, high + margin);

            int bottom = image.Rows - 22;
            Legend(image, font, 24, bottom, Trace, "实测剖面");
            Legend(image, font, 163, bottom, Plate, "两侧顶盖取样");
            Legend(image, font, 334, bottom, Cap, "中央盖面取样");
            Legend(image, font, 509, bottom, Fit, "中央盖面拟合");
            Legend(image, font, 682, bottom, Plate, "顶盖基准 = 0", true);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static void DrawSection(Mat image, MeasurementChartText font, SealDirectionalMeasurement section, int top, double lo, double hi)
    {
        const int plotHeight = 135;
        int bottom = top + 46 + plotHeight;
        var bins = section.Profile;
        double minU = bins[0].DistanceMm, maxU = bins[^1].DistanceMm;
        int X(double u) => X0 + (int)Math.Round((u - minU) / (maxU - minU) * (X1 - X0));
        int Y(double h) => bottom - (int)Math.Round((h - lo) / (hi - lo) * plotHeight);
        font.Draw(image, FormattableString.Invariant($"方向 {section.AngleDegrees:0.#}°"), 25, top + 8, 19, Ink);
        font.Draw(image, FormattableString.Invariant($"中心高差 {section.HeightMm:+0.0000;-0.0000;0.0000} mm"), 178, top + 8, 19, Ink);
        font.Draw(image, "相对高度 (mm)", 20, top + 35, 15, Ink);
        for (int j = 0; j <= 4; j++)
        {
            double h = lo + (hi - lo) * j / 4, u = minU + (maxU - minU) * j / 4;
            Cv2.Line(image, new Point(X0, Y(h)), new Point(X1, Y(h)), Grid, 1);
            Cv2.Line(image, new Point(X(u), top + 46), new Point(X(u), bottom), Grid, 1);
            font.Draw(image, h.ToString("0.000", CultureInfo.InvariantCulture), 18, Y(h) + 5, 14, Ink);
            font.Draw(image, u.ToString("0.#", CultureInfo.InvariantCulture), X(u) - 12, bottom + 20, 14, Ink);
        }
        int zero = Y(0);
        for (int x = X0; x < X1; x += 13)
            Cv2.Line(image, new Point(x, zero), new Point(Math.Min(X1, x + 7), zero), Plate, 1);
        font.Draw(image, "距盖心的有符号距离 (mm)", 355, bottom + 41, 15, Ink);

        Point? previous = null;
        string priorRegion = "";
        foreach (var bin in bins)
        {
            if (bin.ZMm is not double z || !double.IsFinite(z))
            {
                previous = null;
                priorRegion = "";
                continue;
            }
            int x = X(bin.DistanceMm);
            var point = new Point(x, Y(RelativeHeight(section, bin.DistanceMm, z)));
            bool isPlate = bin.Region is "left" or "right", isCap = bin.Region == "center";
            Scalar color = isPlate ? Plate : isCap ? Cap : Trace;
            // Mark actual contributing bins, including isolated visible points on either side.
            if (previous is Point prior)
                Cv2.Line(image, prior, point, priorRegion == bin.Region ? color : Trace, 2, LineTypes.AntiAlias);
            Cv2.Circle(image, point, isPlate || isCap ? 2 : 1, color, -1, LineTypes.AntiAlias);
            previous = point;
            priorRegion = bin.Region;
        }
        // Draw the fit over the actual cap samples, with gaps so near-coincident data stays visible.
        for (int i = 1; i < bins.Count; i++)
        {
            var prev = bins[i - 1];
            var cur = bins[i];
            if (prev.Region != "center" || cur.Region != "center" || prev.ZMm == null || cur.ZMm == null || i % 5 == 0) continue;
            Cv2.Line(image, new Point(X(prev.DistanceMm), Y(CapHeight(section, prev.DistanceMm))),
                new Point(X(cur.DistanceMm), Y(CapHeight(section, cur.DistanceMm))), Fit, 1, LineTypes.AntiAlias);
        }
    }

    private static double RelativeHeight(SealDirectionalMeasurement section, double u, double z)
        => (z - section.CenterBaseZ - section.BaseSlope * u) / Math.Sqrt(1 + section.BaseSlope * section.BaseSlope);

    private static double CapHeight(SealDirectionalMeasurement section, double u)
        => RelativeHeight(section, u, section.CenterCapZ + section.CapSlope * u);

    private static void Legend(Mat image, MeasurementChartText font, int x, int y, Scalar color, string name, bool dashed = false)
    {
        Cv2.Line(image, new Point(x, y - 5), new Point(x + (dashed ? 9 : 27), y - 5), color, 2, LineTypes.AntiAlias);
        if (dashed) Cv2.Line(image, new Point(x + 17, y - 5), new Point(x + 27, y - 5), color, 2);
        font.Draw(image, name, x + 33, y, 15, Ink);
    }
}

using System.Runtime.InteropServices;
using OpenCvSharp;
using SealInspection.Contracts;
using SealInspection.Geometry;
using Point = OpenCvSharp.Point;

namespace AiVisionStudio.Algorithm.Impl;

internal static class SealInspectionDisplay
{
    public static Mat Photo(Mat source, Annulus roi, AppearanceResult result, string state)
    {
        var image = new Mat();
        if (source.Channels() == 1) Cv2.CvtColor(source, image, ColorConversionCodes.GRAY2BGR);
        else if (source.Channels() == 4) Cv2.CvtColor(source, image, ColorConversionCodes.BGRA2BGR);
        else source.CopyTo(image);
        if (result.Candidates.Count > 0 && result.Labels is {} labels)
        {
            using var mask = Mat.FromPixelData(source.Height, source.Width, MatType.CV_8UC1, labels);
            var bounds = Cv2.BoundingRect(mask);
            if (bounds.Width > 0 && bounds.Height > 0)
            {
                using var patch = new Mat(image, bounds);
                using var selected = new Mat(mask, bounds);
                using var tinted = new Mat(bounds.Size, image.Type(), new Scalar(0, 120, 255));
                Cv2.AddWeighted(patch, .65, tinted, .35, 0, tinted);
                tinted.CopyTo(patch, selected);
            }
        }
        int thickness = Math.Max(2, source.Width / 1400);
        if (roi != null)
        {
            foreach (double radius in new[] { roi.InnerRadius, roi.OuterRadius })
                Cv2.Circle(image, new Point(roi.Cx, roi.Cy), (int)Math.Round(radius), new Scalar(255, 225, 50), thickness, LineTypes.AntiAlias);
        }
        double labelScale = Math.Clamp(roi == null ? source.Width / 2400d : roi.OuterRadius / 600, .6, 1.2);
        if (result.Candidates.Count > 0)
        {
            var font = new MeasurementChartText();
            int size = (int)Math.Round(22 * labelScale);
            var color = new Scalar(20, 150, 255);
            foreach (var c in result.Candidates)
            {
                Cv2.Rectangle(image, new Rect(c.X, c.Y, c.Width, c.Height), color, thickness);
                string label = $"J{c.Id}  {c.ClassName}  {c.Confidence:P0}";
                int left = Math.Clamp(c.X, 0, Math.Max(0, image.Width - size * label.Length));
                font.Draw(image, label, left, Math.Max(size, c.Y - 6), size, color);
            }
        }
        Cv2.PutText(image, $"{state} | ONNX | candidates {result.Candidates.Count}", new Point(30, 65), HersheyFonts.HersheySimplex, source.Width / 1900d, new Scalar(20, 180, 255), thickness, LineTypes.AntiAlias);
        return image;
    }

    public static void Surface(OpContext ctx, int slot, GeometryResult result, JointInspectionResult joint, string state)
    {
        var s = result.Surface; var cloud = SealInspectionData.ToCloud(s); var colors = new uint[cloud.Count];
        var finite = s.Z.Where(float.IsFinite).Order().ToArray();
        double lo = finite.Length > 0 ? finite[(int)((finite.Length - 1) * .02)] : 0, hi = finite.Length > 0 ? finite[(int)((finite.Length - 1) * .98)] : 1;
        var kinds = result.Candidates.ToDictionary(c => c.Id, c => c.Kind);
        for (int i = 0; i < s.Z.Length; i++)
        {
            int j = cloud.OrderedGrid.PointIndices[i]; if (j < 0) continue;
            double t = Math.Clamp((s.Z[i] - lo) / Math.Max(.001, hi - lo), 0, 1), light = .38 + .62 * s.Gray[i] / 255;
            uint r = (uint)(255 * (.15 + .35 * t) * light), g = (uint)(255 * (.40 + .40 * t) * light), b = (uint)(255 * (.66 - .20 * t) * light);
            colors[j] = r << 16 | g << 8 | b;
            if (joint != null && joint.ScanProjectionLabels.Length == s.Z.Length && joint.ScanProjectionLabels[i] > 0) colors[j] = 0xD98D35;
            if (result.Labels[i] > 0) colors[j] = kinds[result.Labels[i]] switch { "BLAST_CANDIDATE" => 0xFFD700, "PINHOLE_CANDIDATE" => 0xFF50D8, _ => 0xFF6035 };
        }
        cloud.ColorsRgb = colors; ctx.Images.Remove(slot); ctx.Profiles.Remove(slot); ctx.Clouds.Set(slot, cloud);
        string owner = ctx.OperationUuid + "Seal.";
        // Semantic defect colors remain visible even if the operator chooses a height palette.
        var marks = new PointCloud(); var markColors = new List<uint>();
        for (int i = 0; i < s.Z.Length; i++)
        {
            int j = cloud.OrderedGrid.PointIndices[i];
            if (j >= 0 && (result.Labels[i] > 0 || joint?.ScanProjectionLabels.Length == s.Z.Length && joint.ScanProjectionLabels[i] > 0))
            { marks.Add(cloud.X[j], cloud.Y[j], cloud.Z[j]); markColors.Add(colors[j]); }
        }
        if (marks.Count > 0) { marks.ColorsRgb = markColors.ToArray(); ctx.NativeOverlays.Add(new NativeOverlay3D { Type = "pointset", ViewIndex = slot, Cloud = marks, Values = new() { ["_weldOwner"] = owner } }); }
        foreach (double radius in new[] { result.Roi.InnerRadius, result.Roi.OuterRadius })
        {
            var points = new List<object>();
            void Flush() { if (points.Count >= 2) ctx.NativeOverlays.Add(new NativeOverlay3D { Type = "trace3d", ViewIndex = slot, Values = new() { ["_weldOwner"] = owner, ["_color"] = "#40D9E9", ["Points"] = points.ToArray(), ["Closed"] = false } }); points.Clear(); }
            for (int a = 0; a <= 720; a++)
            {
                double angle = a * Math.PI / 360, x = result.Roi.Cx + radius * Math.Cos(angle), y = result.Roi.Cy + radius * Math.Sin(angle);
                if (GeometricDetector.TrySample(s, x, y, out double z)) points.Add(new Dictionary<string, object> { ["X"] = x, ["Y"] = y, ["Z"] = z }); else Flush();
            }
            Flush();
        }
        void Label(double x, double y, double z, string text, string color) => ctx.Texts.Add(new Text3D { Owner = owner, ViewIndex = slot, X = x, Y = y, Z = z, Text = text, Color = color, Size = 13, SizeIsPixels = true });
        foreach (var c in result.Candidates) Label(c.Xmm, c.Ymm, c.Zmm, $"G{c.Id} {c.DepthOrHeightMm:0.000} mm", "#FFD080");
        if (joint != null) foreach (var c in joint.Candidates)
            if (c.ScanXmm is double x && c.ScanYmm is double y && c.DisplayAnchorHeightMm is double z)
                Label(x, y, z, c.Id + " ~", "#FFAA55"); // Anchor is display-only, never a measured depth.
        if (cloud.Count > 0) Label(cloud.X[0], cloud.Y[0], cloud.Z[0], $"{state} | geometry {result.Candidates.Count} | observed {result.ContinuityObservedPercent:0.0}%", "#FFBE70");
    }

    public static Mat Polar(GeometryResult result)
    {
        var image = new Mat(240, 1080, MatType.CV_8UC3, new Scalar(37, 24, 15));
        if (result.PolarMap is not {} map) return image;
        var values = map.Heights.Where(float.IsFinite).Order().ToArray();
        double lo = values.Length > 0 ? values[(int)((values.Length - 1) * .02)] : 0, hi = values.Length > 0 ? values[(int)((values.Length - 1) * .98)] : 1;
        using var raster = new Mat(map.RadialSamples, map.Angles, MatType.CV_8UC3); var pixels = new byte[map.Heights.Length * 3];
        for (int a = 0; a < map.Angles; a++) for (int r = 0; r < map.RadialSamples; r++)
        {
            int i = a * map.RadialSamples + r, j = (r * map.Angles + a) * 3;
            double t = Math.Clamp((map.Heights[i] - lo) / Math.Max(.001, hi - lo), 0, 1);
            pixels[j] = map.Valid[i] ? (byte)(255 * (.66 - .20 * t)) : (byte)61;
            pixels[j + 1] = map.Valid[i] ? (byte)(255 * (.40 + .40 * t)) : (byte)47;
            pixels[j + 2] = map.Valid[i] ? (byte)(255 * (.15 + .35 * t)) : (byte)46;
        }
        Marshal.Copy(pixels, 0, raster.Data, pixels.Length);
        using (var target = new Mat(image, new Rect(65, 35, 990, 110))) Cv2.Resize(raster, target, target.Size(), 0, 0, InterpolationFlags.Nearest);
        for (int a = 0; a <= 6; a++) Cv2.PutText(image, $"{a * 60} deg", new Point(55 + a * 165, 22), HersheyFonts.HersheySimplex, .4, Scalar.White);
        for (int i = 0; i < result.Sectors.Count; i++)
        {
            var color = result.Sectors[i].State switch { "PRESENT" => new Scalar(110, 190, 55), "NO_PEAK" => new Scalar(70, 110, 255), "STRUCTURE_REVIEW" => new Scalar(120, 120, 120), _ => new Scalar(90, 50, 60) };
            int x = 65 + i * 990 / result.Sectors.Count, right = 65 + (i + 1) * 990 / result.Sectors.Count;
            Cv2.Rectangle(image, new Point(x, 155), new Point(right - 1, 170), color, -1);
        }
        Cv2.PutText(image, $"Height {lo:0.000} .. {hi:0.000} mm | observed {result.ContinuityObservedPercent:0.0}% | coverage {result.WeldCoveragePercent?.ToString("0.0") ?? "N/A"}%", new Point(65, 197), HersheyFonts.HersheySimplex, .46, Scalar.White);
        Cv2.PutText(image, "Green: weld peak | Orange: absent peak | Gray: structure review | Dark: unknown", new Point(65, 224), HersheyFonts.HersheySimplex, .43, Scalar.White);
        return image;
    }

    public static Mat Profiles(GeometryCandidate candidate)
    {
        var image = new Mat(300, 1000, MatType.CV_8UC3, new Scalar(37, 24, 15));
        if (candidate == null) { Cv2.PutText(image, "No validated cross-section measurement (not zero depth)", new Point(40, 150), HersheyFonts.HersheySimplex, .7, new Scalar(80, 180, 255)); return image; }
        Cv2.PutText(image, $"G{candidate.Id} | {candidate.Kind} | {candidate.DepthOrHeightMm:0.000} mm | shoulder {candidate.ShoulderWidthMm:0.000} mm", new Point(25, 25), HersheyFonts.HersheySimplex, .58, Scalar.White);
        for (int n = 0; n < Math.Min(2, candidate.Profiles.Length); n++)
        {
            var p = candidate.Profiles[n]; int left = 50 + n * 490;
            double minX = p.Distance.Min(), spanX = p.Distance.Max() - minX, minY = Math.Min(p.Height.Min(), p.Reference.Min()), spanY = Math.Max(p.Height.Max(), p.Reference.Max()) - minY;
            Point Map(int i, double y) => new(left + (p.Distance[i] - minX) / Math.Max(.00001, spanX) * 400, 245 - (y - minY) / Math.Max(.00001, spanY) * 170);
            for (int i = 1; i < p.Distance.Length; i++)
            { Cv2.Line(image, Map(i - 1, p.Height[i - 1]), Map(i, p.Height[i]), new Scalar(190, 220, 70), 1, LineTypes.AntiAlias); Cv2.Line(image, Map(i - 1, p.Reference[i - 1]), Map(i, p.Reference[i]), new Scalar(70, 170, 255), 1, LineTypes.AntiAlias); }
            Cv2.PutText(image, $"X {minX:0.00}..{p.Distance.Max():0.00} mm  Z {minY:0.000}..{minY + spanY:0.000} mm", new Point(left, 278), HersheyFonts.HersheySimplex, .4, Scalar.White);
        }
        return image;
    }
}

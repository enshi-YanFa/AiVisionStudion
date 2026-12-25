using System.IO;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

internal sealed record PartSize(double LengthPx, double WidthPx, double? LengthMm, double? WidthMm)
{
    internal string Unit => LengthMm.HasValue ? "mm" : "px";
    internal string Display => LengthMm.HasValue ? $"{LengthMm:F3} × {WidthMm:F3} mm" : $"{LengthPx:F2} × {WidthPx:F2} px";
    internal static PartSize Read(VarPool pool)
    {
        if (pool?.Get("InspectionCompleted") is not true || pool.Get("Measured") is not true ||
            pool.Get("LengthPx") is not double l || pool.Get("WidthPx") is not double w ||
            !double.IsFinite(l + w) || l <= 0 || w <= 0) throw new InvalidDataException("本帧未完成长宽测量。");
        double? lm = pool.Get("LengthMm") as double?, wm = pool.Get("WidthMm") as double?;
        if (lm.HasValue != wm.HasValue || (lm.HasValue && (!double.IsFinite(lm.Value + wm.Value) || lm <= 0 || wm <= 0)))
            throw new InvalidDataException("标定换算结果不完整。");
        return new(l, w, lm, wm);
    }
}

// 单片矩形件，取四边中部的多条法向剖面。按几何长短轴测量，不以水平外接框代替长宽。
internal sealed class PartDimensionsOp : IInspectionOperator
{
    internal const string Id = "ES Part Dimensions";
    public string Driver => Id;

    // 保留原异常类型和消息，供离线界面区分工件定位失败与配置错误。
    private static InvalidDataException Missing(string message) => new(message) { Data = { ["PartNotLocated"] = true } };
    internal static bool NotLocated(InvalidDataException error) => error.Data["PartNotLocated"] is true;

    public bool Run(OpContext ctx, ParamBag p)
    {
        int input = p.Int("IM In", 1), output = p.Int("IM Out", 6);
        if (input == output || input is < 0 or > 31 || output is < 0 or > 31) throw new ArgumentException("请选择不同的有效输入、结果图层。");
        ctx.ClearCaptureSlot(output);
        foreach (string key in new[] { "LengthPx", "WidthPx", "LengthMm", "WidthMm", "Unit", "Image", "Result" })
            ctx.Vars.Set(key, null);
        ctx.Vars.Set("State", "测量未完成");
        ctx.Vars.Set("Measured", false);
        ctx.Vars.Set("InspectionCompleted", false);
        using var gray = new Mat();
        var source = ctx.Images.Get(input);
        if (source == null || source.Empty() || source.Depth() != MatType.CV_8U || source.Channels() is not (1 or 3 or 4))
            throw new InvalidDataException("长宽测量需要 8 位图像。");
        if (source.Channels() == 1) source.CopyTo(gray);
        else Cv2.CvtColor(source, gray, source.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        ctx.CancellationToken.ThrowIfCancellationRequested();
        string path = ctx.ResolvePath(p.Str("File"));
        LengthCalibration calibration = path == null ? null : LengthCalibration.Load(path);
        var size = Measure(gray, p.Str("Polarity", "自动"), p.Int("Threshold", -1), p.Int("Min Area", 5), calibration, out var preview);
        try { ctx.SetImage(output, preview); }
        catch { preview.Dispose(); throw; }
        ctx.PublishImageOutput(preview);
        ctx.Vars.Set("LengthPx", size.LengthPx);
        ctx.Vars.Set("WidthPx", size.WidthPx);
        ctx.Vars.Set("LengthMm", size.LengthMm);
        ctx.Vars.Set("WidthMm", size.WidthMm);
        ctx.Vars.Set("Unit", size.Unit);
        ctx.Vars.Set("State", "测量完成");
        ctx.Vars.Set("Measured", true);
        ctx.Vars.Set("InspectionCompleted", true);
        // 仅表示获得有效测量，绝不比较长宽与公差。
        ctx.Vars.Set("Result", true);
        ctx.OperationSummary = size.Display;
        return true;
    }

    internal static PartSize Measure(Mat gray, string polarity, int threshold, int minArea, LengthCalibration calibration, out Mat marked)
    {
        if (gray.Empty() || gray.Type() != MatType.CV_8UC1 || gray.Width < 48 || gray.Height < 48 ||
            threshold is < -1 or > 254 || minArea is < 1 or > 90)
            throw new ArgumentException("请检查灰度图、分割阈值和工件最小面积占比。");
        if (calibration != null && (gray.Width != calibration.Width || gray.Height != calibration.Height))
            throw new InvalidDataException("尺寸图与标定分辨率不一致。");
        using var smooth = new Mat();
        Cv2.Blur(gray, smooth, new Size(5, 5));
        using var mask = new Mat();
        var limit = Cv2.Threshold(smooth, mask, Math.Max(threshold, 0), 255,
            ThresholdTypes.Binary | (threshold < 0 ? ThresholdTypes.Otsu : 0));
        bool invert = polarity switch
        {
            "暗件亮底" => true,
            "亮件暗底" => false,
            "自动" => new[]{mask.At<byte>(1,1),mask.At<byte>(1,mask.Width-2),
                mask.At<byte>(mask.Height-2,1),mask.At<byte>(mask.Height-2,mask.Width-2)}.Count(b => b > 0) >= 3,
            _ => throw new ArgumentException("未知的工件极性。")
        };
        if (invert) Cv2.BitwiseNot(mask, mask);
        var found = Cv2.FindContoursAsArray(mask, RetrievalModes.External, ContourApproximationModes.ApproxSimple)
            .Where(c => Cv2.ContourArea(c) >= minArea * .01 * mask.Width * mask.Height).ToArray();
        if (found.Length != 1) throw Missing("尺寸图中未找到唯一完整的工件。");
        var bound = Cv2.BoundingRect(found[0]);
        if (bound.Left < 3 || bound.Top < 3 || bound.Right > gray.Width - 3 || bound.Bottom > gray.Height - 3)
            throw Missing("工件接触图像边界，无法测量完整长宽。");
        var rect = Cv2.MinAreaRect(found[0]);
        var a = rect.Size.Width;
        var b = rect.Size.Height;
        if (Math.Min(a, b) < 16 || Cv2.ContourArea(found[0]) < .72 * a * b) throw Missing("长宽定位失败，请核对矩形片轮廓。");
        double angle = (rect.Angle + (a < b ? 90 : 0)) * Math.PI / 180;
        var center = new Point2d(rect.Center.X, rect.Center.Y);
        var along = new Point2d(Math.Cos(angle), Math.Sin(angle));
        var across = new Point2d(-along.Y, along.X);
        double length = Math.Max(a, b) + 1, width = Math.Min(a, b) + 1;
        var left = Edge(along, across, length, width, -1);
        var right = Edge(along, across, length, width, 1);
        var top = Edge(across, along, width, length, -1);
        var bottom = Edge(across, along, width, length, 1);
        double lp = left.DistanceTo(right), wp = top.DistanceTo(bottom);
        double? lm = Length(left, right), wm = Length(top, bottom);
        if (!double.IsFinite(lp + wp + (lm ?? 0) + (wm ?? 0)) || lp < wp || wp <= 0 || lm < wm || lm <= 0 || wm <= 0) throw new InvalidDataException("长短边方向或换算异常。");
        var value = new PartSize(lp, wp, lm, wm);
        var preview = new Mat();
        try
        {
            Cv2.CvtColor(gray, preview, ColorConversionCodes.GRAY2BGR);
            var cyan = new Scalar(240, 210, 30);
            var gold = new Scalar(22, 174, 255);
            int line = Math.Max(2, gray.Width / 600);
            var points = rect.Points().Select(q => new Point((int)Math.Round(q.X), (int)Math.Round(q.Y))).ToArray();
            Cv2.Polylines(preview, new[] { points }, true, new Scalar(76, 190, 100), line, LineTypes.AntiAlias);
            Axis(left, right, cyan);
            Axis(top, bottom, gold);
            double font = Math.Clamp(gray.Width / 1440d, .42, 2);
            string text = lm.HasValue ? $"L {lm:F3}   W {wm:F3} mm" : $"L {lp:F2}   W {wp:F2} px";
            var here = new Point(12, Math.Min(60, gray.Height / 7));
            Cv2.PutText(preview, text, here, HersheyFonts.HersheySimplex, font, Scalar.Black, line + 3, LineTypes.AntiAlias);
            Cv2.PutText(preview, text, here, HersheyFonts.HersheySimplex, font, cyan, line, LineTypes.AntiAlias);
            marked = preview;
            return value;
            void Axis(Point2d start, Point2d end, Scalar color)
            {
                var p = new Point((int)Math.Round(start.X), (int)Math.Round(start.Y));
                var q = new Point((int)Math.Round(end.X), (int)Math.Round(end.Y));
                Cv2.Line(preview, p, q, color, line, LineTypes.AntiAlias);
                Cv2.Circle(preview, p, 3 * line, color, -1);
                Cv2.Circle(preview, q, 3 * line, color, -1);
            }
        }
        catch { preview.Dispose(); throw; }

        Point2d Edge(Point2d normal, Point2d tangent, double span, double side, int sign)
        {
            var distances = new List<double>(31);
            double range = Math.Clamp(span * .08, 5, 80);
            for (int i = -15; i <= 15; i++)
            {
                var s = center + tangent * (side * i / 50);
                double start = span * .5 - range;
                double prev = Sample(s + normal * (sign * start));
                for (double u = start + 1; u <= span * .5 + range; u++)
                {
                    double current = Sample(s + normal * (sign * u));
                    if (prev > 0 && current <= 0)
                    {
                        distances.Add(u - 1 + prev / (prev - current));
                        break;
                    }
                    prev = current;
                }
            }
            if (distances.Count < 20) throw Missing("有效边缘点不足，请调整照明或分割阈值。");
            distances.Sort();
            return center + normal * (sign * distances[distances.Count / 2]);
        }
        double Sample(Point2d q)
        {
            int x = (int)Math.Floor(q.X), y = (int)Math.Floor(q.Y);
            if (x < 0 || y < 0 || x >= smooth.Width - 1 || y >= smooth.Height - 1) return double.NaN;
            double fx = q.X - x, fy = q.Y - y;
            double g = (1 - fy) * ((1 - fx) * smooth.At<byte>(y, x) + fx * smooth.At<byte>(y, x + 1)) +
                fy * ((1 - fx) * smooth.At<byte>(y + 1, x) + fx * smooth.At<byte>(y + 1, x + 1));
            return (g - limit - .5) * (invert ? -1 : 1);
        }
        double? Length(Point2d p, Point2d q)
        {
            if (calibration == null) return null;
            if (calibration.Field is not { } field) return p.DistanceTo(q) * calibration.Scale;
            var hull = field.Boundary();
            foreach (var pt in new[] { p, q })
                if (Cv2.PointPolygonTest(hull, new Point2f((float)pt.X, (float)pt.Y), false) < 0)
                    throw new InvalidDataException("尺寸端点超出标定区域。");
            return field.Map(p, gray.Size()).DistanceTo(field.Map(q, gray.Size()));
        }
    }
}

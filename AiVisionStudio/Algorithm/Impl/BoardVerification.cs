using System.IO;
using System.Text;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

internal static class BoardVerification
{
    const string Driver = "2D Unit Conversion";
    const string Header = "阵列方向,序号,起点号,终点号,起点Xpx,起点Ypx,终点Xpx,终点Ypx,标称mm,实测mm,偏差mm,绝对偏差mm,上限mm,判定,含外推";
    record Sample(string Axis, int Line, int Start, int End, Point2d A, Point2d B,
        double Nominal, double Measured, bool Outside)
    {
        public double Error => Math.Abs(Measured - Nominal);
        public string Position => $"第{Line}{Axis} 第{Start}至{End}点";
    }

    internal static bool Run(OpContext ctx, ParamBag p, LengthCalibration data, Mat image)
    {
        if (FieldMeasurement.IsRectified(image))
            throw new ArgumentException("标定验证请使用圆点板原图，不能重复校正。");
        double limit = LengthCalibration.Number(p, "Check Limit", 0);
        string path = ctx.ResolveOutputPath(p.Str("Check CSV"));
        int cols = data.Columns, rows = data.Rows;
        using var gray = Img.ToGray8(image);
        if (p.Bool("Light Dots")) Cv2.BitwiseNot(gray, gray);
        var points = DotBoardCalibrationOp.FindGrid(gray, cols, rows,
            data.DiameterMm / data.SpacingMm, ctx.CancellationToken);
        var hull = data.Field?.Boundary();
        var outside = points.Select(q => hull != null &&
            Cv2.PointPolygonTest(hull, new Point2f((float)q.X, (float)q.Y), false) < 0).ToArray();
        bool extrapolated = outside.Any(b => b);
        if (extrapolated && !p.Bool("Allow Extrapolation"))
            throw new ArgumentException("圆点超出标定覆盖区，请将圆点阵列移回覆盖区，或补拍边缘位置。");
        var mm = points.Select(q => data.Field?.Map(q, image.Size()) ?? q * data.Scale).ToArray();
        var samples = new List<Sample>();
        var spans = new List<Sample>();
        void Scan(string axis, int lines, int count, int step, int offset)
        {
            for (int i = 0; i < lines; i++)
            {
                int first = i * offset;
                Sample Pair(int a, int b)
                {
                    int x = first + a * step, y = first + b * step;
                    return new(axis, i + 1, a + 1, b + 1, points[x], points[y],
                        (b - a) * data.SpacingMm, mm[x].DistanceTo(mm[y]), outside[x] || outside[y]);
                }
                for (int k = 1; k < count; k++) samples.Add(Pair(k-1, k));
                var span = Pair(0, count-1);
                spans.Add(span);
                if (count > 2) samples.Add(span);
            }
        }
        Scan("行", rows, cols, 1, cols);
        Scan("列", cols, rows, cols, 1);
        var worst = samples.MaxBy(s => s.Error);
        bool Failed(Sample s) => limit > 0 && s.Error > limit;
        int failures = samples.Count(Failed);
        ctx.CancellationToken.ThrowIfCancellationRequested();
        if (path != null)
        {
            if (!Path.HasExtension(path)) path += ".csv";
            if (!path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("验证报告请选择 CSV 文件。");
            Write(path, samples, limit);
        }
        data.Publish(ctx);
        ctx.Vars.Set("识别圆点数", points.Length);
        ctx.Vars.Set("验证距离数", samples.Count);
        ctx.Vars.Set("验证最大偏差mm", worst.Error);
        ctx.Vars.Set("验证最大偏差位置", worst.Position);
        ctx.Vars.Set("验证平均绝对偏差mm", samples.Average(s => s.Error));
        string Values(string axis) => string.Join(" / ", spans.Where(s => s.Axis == axis).Select(s => s.Measured.ToString("F5")));
        ctx.Vars.Set("横向跨度mm", Values("行"));
        ctx.Vars.Set("纵向跨度mm", Values("列"));
        ctx.Vars.Set("超限数", failures);
        ctx.Vars.Set("验证报告", path ?? "");
        ctx.Vars.Set("含外推区域", extrapolated);
        ctx.Vars.Set("Warning", extrapolated || failures > 0 || data.Field is {} f && f.RegionMaxMm >= f.BeforeMaxMm);
        foreach (var q in points) DetectionOverlay2D.Point(ctx, p, Driver, q.X, q.Y);
        foreach (var s in spans.Concat(samples.Where(s => Failed(s) && s.End-s.Start == 1 &&
                     (s.Axis == "行" ? cols : rows) > 2)))
        {
            bool ok = !Failed(s);
            DetectionOverlay2D.Add(ctx, p, Driver, "segment2d", new()
            {
                ["Start"] = DetectionOverlay2D.XY(s.A.X,s.A.Y), ["End"] = DetectionOverlay2D.XY(s.B.X,s.B.Y),
                ["_color"] = ok ? (s.Outside ? "#FFB020" : "#38CFFF") : "#FF3030", ["_thickness"] = ok ? 1 : 3
            });
            if (s.End-s.Start == 1 && (s.Axis == "行" ? cols : rows) > 2 || spans.Count > 40) continue;
            var at = s.B + (s.B - s.A) * (0.28 / (s.End-s.Start));
            DetectionOverlay2D.Add(ctx, p, Driver, "text2d", new()
            {
                ["Position"] = DetectionOverlay2D.XY(at.X,at.Y), ["Text"] = $"{s.Measured:F4} mm"
            }, ok:ok);
        }
        ctx.OperationSummary = $"{points.Length} 个圆心，{samples.Count} 组距离，最大绝对偏差 {worst.Error:F6} mm（{worst.Position}）。" +
            (limit == 0 ? "未设上限，仅显示误差。" : $"超限 {failures} 组。") +
            (extrapolated ? "含外推点，采样范围外精度未经验证。" : "");
        ctx.Vars.Set("Message", ctx.OperationSummary);
        if (failures > 0) ctx.Log(ctx.OperationSummary, true);
        ctx.Vars.Set("InspectionCompleted", true);
        return failures == 0;
    }

    static void Write(string path, List<Sample> samples, double limit)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        bool replace = File.Exists(path);
        if (replace && File.ReadLines(path).FirstOrDefault() != Header)
            throw new IOException("已有文件不是标定验证报告，请另选 CSV 文件名。");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var writer = new StreamWriter(temp, false, new UTF8Encoding(true)))
            {
                writer.WriteLine(Header);
                foreach (var s in samples)
                {
                    string result = limit == 0 ? "未判定" : s.Error > limit ? "NG" : "OK";
                    writer.WriteLine(FormattableString.Invariant($"{s.Axis},{s.Line},{s.Start},{s.End},{s.A.X:F5},{s.A.Y:F5},{s.B.X:F5},{s.B.Y:F5},{s.Nominal:G12},{s.Measured:F7},{s.Measured-s.Nominal:F7},{s.Error:F7},{limit:G12},{result},{(s.Outside ? "是" : "否")}"));
                }
            }
            File.Move(temp, path, replace);
        }
        finally { File.Delete(temp); }
    }
}

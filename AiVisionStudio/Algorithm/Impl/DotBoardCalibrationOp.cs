using System.IO;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

internal sealed class DotBoardCalibrationOp : IOperator
{
    public string Driver => "2D Calib Trans";

    public bool Run(OpContext ctx, ParamBag p)
    {
        p.Context ??= ctx;
        DetectionOverlay2D.Begin(ctx, Driver);
        int cols = p.Int("Columns", p.Has("Columns") ? 0 : 7);
        int rows = p.Int("Rows", p.Has("Rows") ? 0 : 7);
        double spacing = LengthCalibration.Number(p, "Spacing mm", 2.5);
        double diameter = LengthCalibration.Number(p, "Diameter mm", 1.25);
        double limit = LengthCalibration.Number(p, "Max Error mm", 0);
        if (cols is < 2 or > 100 || rows is < 2 or > 100 || diameter <= 0 || diameter >= spacing)
            throw new ArgumentException("请核对圆点行列数，圆点直径必须大于零且小于圆心距。");
        var photo = ctx.ResolvePath(p.Str("File"));
        var output = ctx.ResolveOutputPath(p.Str("Export File"));
        if (output != null && string.IsNullOrEmpty(Path.GetExtension(output))) output += ".escal";
        bool largeBoard = p.Bool("Full Field") && p.Bool("Single Board");
        if (p.Bool("Full Field") && !largeBoard)
            return GenerateField(ctx, p, output, cols, rows, spacing, diameter, limit);
        using var loaded = photo == null ? null : Cv2.ImDecode(File.ReadAllBytes(photo), ImreadModes.Unchanged);
        var image = loaded ?? ctx.Images.Get(p.Int("IM In"));
        if (image == null || image.Empty()) throw new ArgumentException("请选择标定板照片，或在输入图层加载圆点板原图。");
        using var gray = Img.ToGray8(image);
        if (p.Bool("Light Dots")) Cv2.BitwiseNot(gray, gray);
        var token = ctx.CancellationToken;
        token.ThrowIfCancellationRequested();
        var points = FindGrid(gray, cols, rows, diameter / spacing, token);
        var data = largeBoard
            ? PlanarFieldFit.Fit([points], gray.Size(), cols, rows, spacing, diameter, token, true)
            : LengthCalibration.Fit(gray.Size(), cols, rows, spacing, diameter, points);
        Services.BoardCapturePlan plan = null;
        if (photo != null && File.Exists(Path.Combine(Path.GetDirectoryName(photo)!,Services.BoardCapturePlan.Manifest)))
        {
            var group = Services.BoardCapturePlan.Read(Path.GetDirectoryName(photo)!);
            if (Enumerable.Range(0,group.Count).Any(i => string.Equals(group.Name(i),Path.GetFileName(photo),StringComparison.OrdinalIgnoreCase)))
            {
                if (group.Pattern != Services.DotPattern.Read(p))
                    throw new InvalidDataException("图像所属拍摄组的圆点规格与当前参数不一致，请核对圆心距和直径。");
                plan = group;
            }
        }
        data = BoardElevation.Attach(data,p,plan);
        data.Check();
        token.ThrowIfCancellationRequested();
        double error = data.Field?.RegionMaxMm ?? data.MaxLeaveOneOutMm;
        if (limit > 0 && Math.Max(data.MaxStepErrorMm, error) > limit)
            throw new InvalidOperationException($"验证最大误差 {error:G6} mm，最大间距误差 {data.MaxStepErrorMm:G6} mm，超过上限 {limit:G6} mm，未写入标定文件。");
        int inputLayer = p.Int("IM In"), outputLayer = p.Int("IM Out", -1);
        bool showPhoto = photo != null && outputLayer >= 0 && outputLayer != inputLayer;
        if (showPhoto)
        {
            var copy = image.Clone();
            try { ctx.SetImage(outputLayer, copy); }
            catch { copy.Dispose(); throw; }
            ctx.InputSourceLabels.Remove(outputLayer);
            ctx.NativeOverlays.RemoveAll(o => o.ViewIndex == outputLayer);
            ctx.Texts.RemoveAll(t => t.ViewIndex == outputLayer);
            ctx.Boxes.RemoveAll(b => b.ViewIndex == outputLayer);
        }
        if (output != null) data.Save(output);
        if ((photo == null || showPhoto) && p.Bool("Show Centers", true))
            foreach (var point in points)
                DetectionOverlay2D.Point(ctx, p, Driver, point.X, point.Y, view: showPhoto ? outputLayer : inputLayer);
        data.Publish(ctx);
        ctx.Vars.Set("圆点数", points.Length);
        ctx.Vars.Set("沿列方向间距px", data.RowPitchPx);
        ctx.Vars.Set("沿行方向间距px", data.ColumnPitchPx);
        ctx.Vars.Set("标定文件", output ?? "");
        ctx.Vars.Set("Warning", output == null || data.Field is {} f && f.RegionMaxMm >= f.BeforeMaxMm);
        ctx.OperationSummary = $"{cols}×{rows} 圆点，{gray.Width}×{gray.Height}，{data.Scale:G9} mm/px，" +
            $"拟合 RMS {data.RmsMm:G5} mm，" +
            (largeBoard ? $"大板单张，覆盖 {data.Field.CoveragePercent:F1}%，分区最大误差 {error:G5} mm，" : $"留点最大误差 {error:G5} mm，") +
            (output == null ? "仅预览，请选择导出路径后再运行" : "已保存 " + output);
        ctx.Vars.Set("Message", ctx.OperationSummary);
        return true;
    }

    private static bool GenerateField(OpContext ctx, ParamBag p, string output, int cols, int rows,
        double spacing, double diameter, double limit)
    {
        var folder = ctx.ResolvePath(p.Str("Field Directory"));
        if (!Directory.Exists(folder)) throw new ArgumentException("请选择包含九宫格标定原图的文件夹。");
        var files = Directory.EnumerateFiles(folder)
            .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".bmp" or ".jpg" or ".jpeg" or ".png" or ".tif" or ".tiff")
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var plan = Services.BoardCapturePlan.CheckSet(folder,files,new Services.DotPattern(cols,rows,spacing,diameter,p.Bool("Light Dots")));
        if (files.Length < 9) throw new ArgumentException($"找到 {files.Length} 张照片，全视野标定至少需要九宫格每区一张。");
        var samples = new List<Point2d[]>();
        Size size = default;
        var token = ctx.CancellationToken;
        foreach (var path in files)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var image = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Unchanged);
                if (image.Empty()) throw new InvalidDataException("无法读取原图。");
                if (samples.Count == 0) size = image.Size();
                if (image.Size() != size) throw new InvalidDataException($"分辨率不同，应为 {size.Width}×{size.Height}。");
                using var gray = Img.ToGray8(image);
                if (p.Bool("Light Dots")) Cv2.BitwiseNot(gray, gray);
                samples.Add(FindGrid(gray, cols, rows, diameter / spacing, token));
            }
            catch (Exception e) when (e is IOException or InvalidDataException or OpenCVException)
            { throw new InvalidDataException(Path.GetFileName(path) + "：" + e.Message, e); }
        }
        var data = PlanarFieldFit.Fit(samples, size, cols, rows, spacing, diameter, token);
        data = BoardElevation.Attach(data,p,plan);
        data.Check();
        var field = data.Field;
        if (limit > 0 && Math.Max(field.RegionMaxMm, data.MaxStepErrorMm) > limit)
            throw new InvalidOperationException($"分区验证最大误差 {field.RegionMaxMm:G6} mm，最大间距误差 {data.MaxStepErrorMm:G6} mm，超过上限 {limit:G6} mm，未写入标定文件。");
        token.ThrowIfCancellationRequested();
        if (output != null) data.Save(output);
        data.Publish(ctx);
        ctx.Vars.Set("圆点数", samples.Count * cols * rows);
        ctx.Vars.Set("标定文件", output ?? "");
        ctx.Vars.Set("Warning", output == null || field.RegionMaxMm >= field.BeforeMaxMm);
        ctx.OperationSummary = $"九宫格 {samples.Count} 张，覆盖 {field.CoveragePercent:F1}%，分区验证最大误差 " +
            $"{field.BeforeMaxMm:G5} → {field.RegionMaxMm:G5} mm，最大误差在{ctx.Vars.Get("误差最大区域")}。" +
            (field.RegionMaxMm >= field.BeforeMaxMm ? "补偿后误差未降低，请复核采集条件。" : "") +
            (output == null ? "仅预览，尚未导出。" : "已保存 " + output);
        ctx.Vars.Set("Message", ctx.OperationSummary);
        return true;
    }

    internal static Point2d[] FindGrid(Mat gray, int cols, int rows, double ratio, CancellationToken token)
    {
        // Locate the grid on a reduced image. All edge measurements use the original pixels.
        double scale = Math.Min(1, 1600d / Math.Max(gray.Width, gray.Height));
        using var view = new Mat();
        Cv2.Resize(gray, view, new Size(), scale, scale, InterpolationFlags.Area);
        using var detector = SimpleBlobDetector.Create(new SimpleBlobDetector.Params
        {
            MinThreshold = 5, MaxThreshold = 250, ThresholdStep = 8,
            FilterByArea = true, MinArea = 12, MaxArea = 100000,
            FilterByCircularity = true, MinCircularity = 0.65f,
            FilterByConvexity = true, MinConvexity = 0.8f,
            FilterByInertia = true, MinInertiaRatio = 0.5f,
            FilterByColor = true, BlobColor = 0, MinDistBetweenBlobs = 4
        });
        string message = $"未识别完整的 {cols}×{rows} 对称圆点阵列，请检查行列数、圆点颜色、对焦和遮挡。";
        Point2f[] centers;
        try
        {
            if (!Cv2.FindCirclesGrid(view, new Size(cols, rows), out centers,
                FindCirclesGridFlags.SymmetricGrid, detector) || centers.Length != cols * rows)
                throw new InvalidDataException(message);
        }
        catch (OpenCVException ex) { throw new InvalidDataException(message, ex); }

        var original = centers.Select(c => new Point2d((c.X + .5) / scale - .5, (c.Y + .5) / scale - .5)).ToArray();
        var result = new Point2d[original.Length];
        for (int i = 0; i < original.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var center = original[i];
            double pitch = (center.DistanceTo(original[i % cols == 0 ? i + 1 : i - 1]) +
                            center.DistanceTo(original[i < cols ? i + cols : i - cols])) / 2;
            result[i] = Refine(gray, center, pitch * ratio / 2);
        }
        return result;
    }

    // The glass can produce a second edge outside the printed dot. Use the
    // first inward-contrast crossing on each ray, interpolated in original pixels.
    private static Point2d Refine(Mat gray, Point2d center, double radius)
    {
        if (radius < 3 || radius > Math.Min(gray.Width, gray.Height) / 2d)
            throw new InvalidDataException("圆点尺寸不足或参数有误，请核对直径、圆心距并使用清晰原图。");
        int half = (int)Math.Ceiling(1.35 * radius) + 5;
        int x0 = (int)center.X - half, y0 = (int)center.Y - half;
        if (x0 < 0 || y0 < 0 || x0 + 2 * half >= gray.Width || y0 + 2 * half >= gray.Height)
            throw new InvalidDataException("圆点边缘超出原图，请拍全标定板。");
        using var region = new Mat(gray, new Rect(x0, y0, 2 * half + 1, 2 * half + 1));
        using var smooth = new Mat();
        region.ConvertTo(smooth, MatType.CV_32F);
        Cv2.GaussianBlur(smooth, smooth, new Size(0, 0), Math.Clamp(radius / 15, .7, 1.4));
        double Sample(double x, double y)
        {
            x -= x0;
            y -= y0;
            int ix = (int)x, iy = (int)y;
            double dx = x - ix, dy = y - iy;
            var a = smooth.RowSpan<float>(iy);
            var b = smooth.RowSpan<float>(iy + 1);
            return (a[ix] * (1 - dx) + a[ix + 1] * dx) * (1 - dy) +
                   (b[ix] * (1 - dx) + b[ix + 1] * dx) * dy;
        }

        const int rays = 96;
        var edges = new List<Point2f>(rays);
        for (int i = 0; i < rays; i++)
        {
            var (sin, cos) = Math.SinCos(2 * Math.PI * i / rays);
            double At(double r) => Sample(center.X + cos * r, center.Y + sin * r);
            double inside = (At(.25 * radius) + At(.35 * radius) + At(.45 * radius)) / 3;
            double outside = (At(1.25 * radius) + At(1.30 * radius) + At(1.35 * radius)) / 3;
            if (outside <= inside) continue;
            double level = inside + .30 * (outside - inside);
            double first = radius * .55, last = At(first);
            for (double r = first + .5; r <= 1.35 * radius; r += .5)
            {
                double current = At(r);
                if (last < level && current >= level)
                {
                    double position = r - .5 + .5 * (level - last) / (current - last);
                    edges.Add(new((float)(cos * position), (float)(sin * position)));
                    break;
                }
                last = current;
            }
        }
        if (edges.Count < rays / 2) throw new InvalidDataException("圆点边缘不足，请核对直径与圆心距，检查反光或遮挡。");
        var ellipse = Cv2.FitEllipse(edges);
        // Ignore scratches and glare outside the fitted edge band. Use the
        // median absolute radial residual so a few outliers cannot set the band.
        for (int pass = 0; pass < 2; pass++)
        {
            var (s, c) = Math.SinCos(ellipse.Angle * Math.PI / 180);
            double Residual(Point2f point)
            {
                var d = point - ellipse.Center;
                double x = 2 * (c * d.X + s * d.Y) / ellipse.Size.Width;
                double y = 2 * (c * d.Y - s * d.X) / ellipse.Size.Height;
                return Math.Abs(Math.Sqrt(x * x + y * y) - 1) * radius;
            }
            double band = Math.Max(.5, 3 * edges.Select(Residual).Order().ElementAt(edges.Count / 2));
            var inliers = edges.Where(p => Residual(p) <= band).ToArray();
            if (inliers.Length < rays / 2) throw new InvalidDataException("圆点边缘不稳定，请检查反光或遮挡。");
            ellipse = Cv2.FitEllipse(inliers);
        }
        return center + new Point2d(ellipse.Center.X, ellipse.Center.Y);
    }
}

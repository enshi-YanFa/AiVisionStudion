using System.Runtime.CompilerServices;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

internal static class FieldMeasurement
{
    // A length in corrected pixels is meaningful only on the matching rectified
    // layer. Weak keys do not keep prior frames or their native storage alive.
    private sealed record Stamp(PlanarField Field, bool Extrapolated, double Scale, HeightCompensation Height = null);
    private static readonly ConditionalWeakTable<Mat, Stamp> Rectified = new();
    public static bool IsRectified(Mat image) => Rectified.TryGetValue(image, out _);
    internal static void CopyStamp(Mat source, Mat copy)
    {
        if (Rectified.TryGetValue(source, out var stamp)) Rectified.Add(copy, stamp);
    }

    internal static bool CheckedRectification(Mat image, LengthCalibration data)
    {
        if (!Rectified.TryGetValue(image, out var stamp) || data.Field == null || stamp.Scale != data.Scale ||
            !stamp.Field.Coefficients.SequenceEqual(data.Field.Coefficients) || !stamp.Field.Hull.SequenceEqual(data.Field.Hull))
            throw new ArgumentException("请选择同一标定文件生成的校正图层。若在原图上量距离，请选“直接换算长度”并绑定距离。");
        return stamp.Extrapolated;
    }
    internal static HeightCompensation HeightFor(Mat image) => Rectified.TryGetValue(image, out var stamp) ? stamp.Height : null;
    internal static double? ScaleFor(Mat image) =>
        image != null && Rectified.TryGetValue(image, out var stamp) ? stamp.Scale : null;
    internal static bool IsSampled(Mat image, Point2d p)
    {
        if (!Rectified.TryGetValue(image, out var stamp)) return true;
        return stamp.Field.TryInverse((p.X - (image.Width-1)*.5)*stamp.Scale,
                   (p.Y - (image.Height-1)*.5)*stamp.Scale, image.Size(), stamp.Scale, out var raw) &&
               Cv2.PointPolygonTest(stamp.Field.Boundary(),new Point2f((float)raw.X,(float)raw.Y),false) >= 0;
    }

    public static bool Run(OpContext ctx, ParamBag p, LengthCalibration data, Mat image, HeightCompensation height = null)
    {
        var field = data.Field;
        var size = image.Size();
        bool extend = p.Bool("Allow Extrapolation");
        bool corrected = IsRectified(image);
        string action = p.Str("Field Action");
        if (corrected && action != "校正图长度换算")
            throw new ArgumentException("输入图层已经校正，禁止重复补偿。");
        data.Publish(ctx);
        bool outside = false;
        double pixels, length;
        switch (action)
        {
            case "原图两点补偿":
                var a = Geo.Point(p, "Point1 Input");
                var b = Geo.Point(p, "Point2 Input");
                var hull = field.Boundary();
                foreach (var point in new[] { a, b })
                {
                    if (point.X < 0 || point.Y < 0 || point.X > size.Width-1 || point.Y > size.Height-1)
                        throw new ArgumentException("测量端点超出原图。");
                    outside |= Cv2.PointPolygonTest(hull, new Point2f((float)point.X, (float)point.Y), false) < 0;
                }
                if (outside && !extend)
                    throw new ArgumentException("测量端点超出圆心覆盖范围，请补拍边缘位置，或显式允许外推。");
                pixels = a.DistanceTo(b);
                if (pixels == 0) throw new ArgumentException("请选择两个不同的原图端点。");
                length = field.Map(a, size).DistanceTo(field.Map(b, size));
                break;
            case "输出校正图":
                int layer = p.Int("IM Out", -1);
                if (layer is < 0 or > 31 || layer == p.Int("IM In"))
                    throw new ArgumentException("请为校正图指定独立的输出图层，例如 IM1，保留原图。");
                var maps = ctx.GetOrCreateResource("field-map/" + ctx.OperationUuid, () => new RemapCache());
                var result = maps.Transform(image, data, extend, ctx.CancellationToken);
                try { ctx.SetImage(layer, result); }
                catch { result.Dispose(); throw; }
                Rectified.Add(result, new(field, extend, data.Scale, height));
                ctx.NativeOverlays.RemoveAll(m => m.ViewIndex == layer);
                ctx.Texts.RemoveAll(t => t.ViewIndex == layer);
                ctx.Boxes.RemoveAll(b => b.ViewIndex == layer);
                ctx.InputSourceLabels.Remove(layer);
                ctx.Vars.Set("IM Out", layer);
                outside = extend;
                ctx.OperationSummary = $"校正图 IM{layer}，{data.Scale:G9} mm/px。" +
                    (extend ? "包含外推区。" : "圆心覆盖范围外置黑。");
                Finish();
                return true;
            case "校正图长度换算":
                outside = CheckedRectification(image, data);
                pixels = LengthCalibration.Number(p, "Pixel Length", double.NaN);
                length = pixels * data.Scale;
                break;
            default:
                throw new ArgumentException("全视野文件需要原图端点或校正图。单个原图像素长度缺少位置和方向，无法补偿。");
        }
        if (!double.IsFinite(length)) throw new ArgumentException("请检查像素长度与标定文件。");
        ctx.Vars.Set("像素长度", pixels);
        ctx.Vars.Set("实际长度mm", length);
        if (action == "校正图长度换算" && p.Str("Size Label") is "外宽" or "外高")
        {
            var label = p.Str("Size Label");
            DetectionOverlay2D.Add(ctx, p, "2D Unit Conversion", "text2d", new()
            {
                ["Position"] = DetectionOverlay2D.XY(size.Width * .05, size.Height * (label == "外宽" ? .06 : .13)),
                ["Text"] = $"{label}  {length:F4} mm", ["_color"] = "#52E8FF", ["_size"] = 18
            });
        }
        ctx.OperationSummary = $"{action}，{pixels:0.####} px → {length:0.######} mm";
        Finish();
        return true;

        void Finish() => PublishWarnings(ctx, field, outside);
    }

    internal static void PublishWarnings(OpContext ctx, PlanarField field, bool outside)
    {
        bool degraded = field != null && field.RegionMaxMm >= field.BeforeMaxMm;
        ctx.Vars.Set("含外推区域", outside);
        ctx.Vars.Set("Warning", outside || degraded);
        if (outside) ctx.OperationSummary += " 采样范围外精度未经验证。";
        if (degraded) ctx.OperationSummary += " 分区验证最大误差未降低。";
        ctx.Vars.Set("Message", ctx.OperationSummary);
    }

    private sealed class RemapCache : IDisposable
    {
        private readonly Mat xMap = new(), yMap = new();
        private Stamp current;

        public Mat Transform(Mat image, LengthCalibration data, bool extend, CancellationToken token)
        {
            var size = image.Size();
            var field = data.Field;
            if (current == null || current.Scale != data.Scale || current.Extrapolated != extend || xMap.Size() != size ||
                !current.Field.Coefficients.SequenceEqual(field.Coefficients) || !current.Field.Hull.SequenceEqual(field.Hull))
            {
                current = null;
                xMap.Create(size, MatType.CV_32FC1);
                yMap.Create(size, MatType.CV_32FC1);
                using var mask = new Mat(size, MatType.CV_8UC1, Scalar.Black);
                Cv2.FillConvexPoly(mask, field.Boundary().Select(p => new Point((int)Math.Round(p.X), (int)Math.Round(p.Y))).ToArray(), Scalar.White);
                Parallel.For(0, size.Height, new ParallelOptions { CancellationToken = token }, row =>
                {
                    var mx = xMap.RowSpan<float>(row);
                    var my = yMap.RowSpan<float>(row);
                    double y = (row - (size.Height-1)*.5)*data.Scale;
                    for (int col = 0; col < size.Width; col++)
                    {
                        double x = (col - (size.Width-1)*.5)*data.Scale;
                        if (!field.TryInverse(x, y, size, data.Scale, out var q) ||
                            (!extend && mask.At<byte>((int)Math.Round(q.Y), (int)Math.Round(q.X)) == 0))
                        {
                            mx[col] = my[col] = -1;
                            continue;
                        }
                        mx[col] = (float)q.X;
                        my[col] = (float)q.Y;
                    }
                });
                current = new(field, extend, data.Scale);
            }
            var output = new Mat();
            try
            {
                Cv2.Remap(image, output, xMap, yMap, InterpolationFlags.Cubic, BorderTypes.Constant, Scalar.Black);
                token.ThrowIfCancellationRequested();
                return output;
            }
            catch { output.Dispose(); throw; }
        }

        public void Dispose() { xMap.Dispose(); yMap.Dispose(); }
    }
}

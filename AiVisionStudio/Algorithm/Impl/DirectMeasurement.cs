using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>直接使用所选输出。单图和校正图有统一比例，全视野原图必须使用该结果自己的几何。</summary>
internal static class DirectMeasurement
{
    internal const string Length = "直接换算长度";
    internal const string Area = "直接换算面积";
    internal static bool IsDirect(string action) => action is Length or Area;

    internal static bool IsArea(string key) => key is "Area" or "AreaPixels" or "像素面积" ||
        key.EndsWith(".Area", StringComparison.OrdinalIgnoreCase);

    internal static bool IsLength(string key) => key is "Length" or "Distance" or "AbsDistance" or "DistanceStart"
        or "DistanceEnd" or "Center Distance" or "Closest Distance" or "Farthest Distance" or "Gap"
        or "Radius" or "Diameter" or "CircleFit.Radius" or "Edge.Width" or "像素长度" ||
        key.EndsWith(".Distance", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("Blob[", StringComparison.Ordinal) && (key.EndsWith(".Width") || key.EndsWith(".Height"));

    internal static bool Accepts(string name, bool area) =>
        name is not ("Time" or "Message" or "Result" or "Warning" or "Angle" or "Count" or "IM Out") &&
        !name.EndsWith("mm", StringComparison.OrdinalIgnoreCase) && !name.EndsWith("mm²", StringComparison.OrdinalIgnoreCase) &&
        !name.EndsWith("mm2", StringComparison.OrdinalIgnoreCase) && !(area ? IsLength(name) : IsArea(name));

    private static (double Pixels, PixelGeometry Geometry, string Name) Input(OpContext ctx, ParamBag p, Mat image, bool area)
    {
        var key = area ? "Pixel Area" : "Pixel Length";
        var label = area ? "面积" : "长度";
        string name = null;
        PixelGeometry geometry = null;
        if (p.Bindings.TryGetValue(key, out var source))
        {
            if (!ctx.OpOutputs.TryGetValue(source.Uuid, out var pool))
                throw new ArgumentException($"绑定的{label}尚无结果，请先运行对应的测量控件。");
            name = source.Var;
            if (p.BindingPaths.TryGetValue(key, out var path) && path.Count > 1)
                name = path is [{ Name: "Blobs", Index: int i }, { Name: "Area", Index: null }]
                    ? $"Blob[{i}].Area" : path[^1].Name;
            if (!Accepts(name, area))
                throw new ArgumentException($"所选结果不是像素{label}，请重新绑定{label}。");
            if (!pool.TryGet(source.Var, out _))
                throw new ArgumentException($"上游未输出所选{label}，请检查检测结果与序号，重新运行后再换算。");
            if (name == source.Var || source.Var == "Blobs") geometry = pool.GeometryFor(name);
            if (geometry != null && !geometry.Matches(image))
                throw new ArgumentException("所选结果来自另一图层或上一帧，请选择测量时的输入图层并重新运行测量。");
        }
        double pixels = LengthCalibration.Number(p, key, double.NaN);
        if (!double.IsFinite(pixels) || pixels == 0 && name == null && !p.Globals.ContainsKey(key))
            throw new ArgumentException($"请点击像素{label}旁的链条，选择上游控件的{label}结果。");
        return (pixels, geometry, name);
    }

    private static double ConvertValue(LengthCalibration data, Mat image, bool area, double pixels,
        PixelGeometry geometry, string name, CancellationToken token, out bool outside)
    {
        var corrected = FieldMeasurement.IsRectified(image);
        outside = corrected && FieldMeasurement.CheckedRectification(image, data);
        if (corrected || data.Field == null)
            return area ? pixels * data.Scale * data.Scale : pixels * data.Scale;

        var metric = new FieldMetric(data.Field, image.Size());
        double value = (area, geometry) switch
        {
            (true, PixelGeometry.Contour c) => metric.Area(c.Points, token),
            (true, PixelGeometry.Ellipse e) => metric.Area(e),
            (false, PixelGeometry.Segment s) => metric.Distance(s.Start, s.End),
            (false, PixelGeometry.MeanWidth w) => w.First.Zip(w.Second, metric.Distance).Average(),
            (false, PixelGeometry.Ellipse e) when name is "Radius" or "CircleFit.Radius" or "Diameter" =>
                Math.Sqrt(metric.Area(e) / Math.PI) * (name == "Diameter" ? 2 : 1),
            _ => throw new ArgumentException(area
                ? "全视野原图需要区域边界。请直接绑定斑点、圆或椭圆的面积，或先输出校正图再测量面积。"
                : "全视野原图需要测量位置。请直接绑定点到点距离等测量结果，或先输出校正图再测量长度。")
        };
        outside = metric.Outside;
        return value;
    }

    internal static bool Run(OpContext ctx, ParamBag p, LengthCalibration data, Mat image)
    {
        bool area = p.Str("Field Action") == Area;
        var (pixels, geometry, name) = Input(ctx, p, image, area);
        double value = ConvertValue(data, image, area, pixels, geometry, name, ctx.CancellationToken, out bool outside);
        bool corrected = FieldMeasurement.IsRectified(image);
        if (!corrected && outside && !p.Bool("Allow Extrapolation"))
            throw new ArgumentException("测量范围超出标定圆心覆盖区域，请补拍边缘位置，或显式允许外推。");
        if (!double.IsFinite(value)) throw new ArgumentException("换算结果超出范围，请核对标定文件和测量结果。");

        ctx.Vars.Set(area ? "实际面积mm²" : "实际长度mm", value);
        ctx.Vars.Set(area ? "像素面积" : "像素长度", pixels);
        data.Publish(ctx);
        string mode = corrected ? "校正图" : data.Field == null ? "单图比例" : "原图补偿";
        if (!area && !corrected && data.Field != null && geometry is PixelGeometry.Ellipse) mode += "（等面积圆）";
        ctx.OperationSummary = area
            ? $"{mode}，{pixels:0.####} px² → {value:0.######} mm²"
            : $"{mode}，{pixels:0.####} px → {value:0.######} mm";
        FieldMeasurement.PublishWarnings(ctx, data.Field, outside);
        return true;
    }

    internal static void PublishReference(OpContext ctx, ParamBag p, LengthCalibration first, Mat image)
    {
        bool area = p.Str("Field Action") == Area;
        var (pixels, geometry, name) = Input(ctx, p, image, area);
        double before = ConvertValue(first, image, area, pixels, geometry, name, ctx.CancellationToken, out bool outside);
        if (outside || !double.IsFinite(before)) return;
        double value = ctx.Vars.GetDouble(area ? "实际面积mm²" : "实际长度mm");
        ctx.Vars.Set(area ? "最低层参考面积mm²" : "最低层参考长度mm", before);
        ctx.Vars.Set(area ? "面积补偿量mm²" : "长度补偿量mm", value - before);
    }
}

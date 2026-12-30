using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Converts geometry numerics for downstream ROI bindings while preserving point-set IDs.</summary>
internal static class RoiGeometryValue
{
    public static object ConvertValue(object value)
    {
        if (value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal)
            return Convert.ToDouble(value, CultureInfo.InvariantCulture);
        if (value is IReadOnlyDictionary<string, object> map)
            return map.ToDictionary(pair => pair.Key,
                pair => pair.Key is "IM" or "Index" || pair.Key.StartsWith("_", StringComparison.Ordinal)
                    ? pair.Value : ConvertValue(pair.Value));
        if (value is IEnumerable<object> items) return items.Select(ConvertValue).ToList();
        return value;
    }
}

/// <summary>
/// 2D ROI: extract the original image pixels inside the enabled shapes.
/// IM Out is the cropped union bounding rectangle, not a binary mask.
/// </summary>
public sealed class CreateRoi2DOp : IOperator
{
    public string Driver => "Basic Create ROI";

    public bool Run(OpContext ctx, ParamBag p)
    {
        var input = p.Int("IM In");
        var output = p.Int("IM Out", 1);
        var src = ctx.Images.Get(input);
        if (src == null || src.IsDisposed || src.Empty())
            throw new InvalidOperationException($"2D ROI：输入图像 IM{input} 不存在或为空");

        DetectionOverlay2D.Begin(ctx, Driver);
        var size = src.Size();
        Mat mask = null;
        Mat result = null;
        try
        {
            var regionsOut = new List<object>();
            var shapeCount = 0;
            foreach (var (name, type) in new[]
            {
                ("Rect", "rect2d"), ("Circle", "circle2d"), ("Ellipse", "ellipse2d"),
                ("Polygon", "polygon2d"), ("Sector", "sector2d"), ("Ring", "ring2d")
            })
            {
                if (!p.Bool("Enable " + name + " Region")) continue;
                if (p.Group(name + " Region")?.GetValueOrDefault(type + " array") is not IEnumerable<object> shapes)
                    throw new InvalidOperationException($"{name} ROI 缺少区域数组");
                foreach (var item in shapes)
                {
                    if (item is not IReadOnlyDictionary<string, object> shape)
                        throw new InvalidOperationException($"{name} ROI 区域数据无效");
                    var region = new Dictionary<string, object> { ["Type"] = type, [type] = shape };
                    if (p.Bool("Position Fix"))
                    {
                        region["Position Fix"] = true;
                        region["Points Information"] = p.Group("Points Information");
                    }
                    var part = BlobDetectOp.RegionMask(size, region, p);
                    // The first shape is the union so far; a single-shape ROI needs no second full-frame mask.
                    if (mask == null) mask = part;
                    else using (part) Cv2.BitwiseOr(mask, part, mask);
                    shapeCount++;
                    regionsOut.Add(RoiGeometryValue.ConvertValue(region));
                }
            }

            // One pass over the mask yields the extent and tells whether any shape meets the image.
            var bounds = mask == null ? default : Cv2.BoundingRect(mask);
            if (shapeCount == 0 || bounds.Width == 0 || bounds.Height == 0)
                throw new InvalidOperationException("2D ROI：请绘制与输入图像相交的有效区域");

            using var croppedSource = new Mat(src, bounds);
            using var croppedMask = new Mat(mask, bounds);
            if (Cv2.CountNonZero(croppedMask) == bounds.Width * bounds.Height)
                result = croppedSource.Clone(); // An axis-aligned rectangle keeps every pixel.
            else
            {
                // Preserve RGB / gray pixels, including non-rectangular ROI shapes.
                result = new Mat(bounds.Size, src.Type(), Scalar.All(0));
                croppedSource.CopyTo(result, croppedMask);
            }
            DetectionOverlay2D.MaskOutline(ctx, p, Driver, mask, "Display ROI", bounds);
            ctx.SetImage(output, result);
            result = null; // ImagePool now owns the Mat.

            ctx.PublishImageOutput(ctx.Images.Get(output));
            ctx.Vars.Set("ROI", regionsOut);
            ctx.Vars.Set("ROI.ShapeCount", shapeCount);
            ctx.Vars.Set("ROI.Count", shapeCount);
            ctx.Log($"2D ROI：{shapeCount} 个区域，提取图像 {bounds.Width}x{bounds.Height} → IM{output}", false);
            return true;
        }
        finally
        {
            result?.Dispose();
            mask?.Dispose();
        }
    }
}

/// <summary>
/// 3D ROI: publish native region objects, render persistent wireframes and
/// highlight selected cloud points on IM In when Display ROI is enabled.
/// No 2D image or mask is created and no source point cloud is mutated.
/// </summary>
public sealed class CreateRoi3DOp : IOperator
{
    public string Driver => "CreateROI";

    public bool Run(OpContext ctx, ParamBag p)
    {
        if (!p.Str("Mode", "region").Equals("region", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("3D ROI：尚未实现从配方创建区域");

        var reference = p.Group("Reference");
        var input = p.Int("IM In");
        var writeCloud = p.Bool("Output Selected Cloud");
        var outputSlot = p.Int("IM Out", 1);
        if (writeCloud)
        {
            if (outputSlot is < 0 or >= 32 || outputSlot == input)
                throw new ArgumentException("3D ROI 输出点云需要选择与输入不同的 IM0～IM31 窗口");
            ctx.Clouds.Remove(outputSlot);
            ctx.Images.Remove(outputSlot);
            ctx.Profiles.Remove(outputSlot);
        }
        var rawRegions = CloudRegionSelector.SplitRegions(p.Raw("Region"));
        var published = rawRegions.Select(region =>
        {
            var output = new Dictionary<string, object> { ["Region"] = region, ["Reference"] = reference };
            if (region is IReadOnlyDictionary<string, object> map)
            {
                var type = map.TryGetValue("Type", out var value) ? value?.ToString()?.ToLowerInvariant() : null;
                if (type == null && map.ContainsKey("Start") && map.ContainsKey("End"))
                    type = C3.Sub(map, "Start")?.ContainsKey("Z") == true ? "box" : "window2d";
                var geometry = type == null ? map : C3.Sub(map, type) ?? map;
                foreach (var pair in geometry)
                    if (pair.Key is not ("Region" or "Reference"))
                        output[pair.Key] = RoiGeometryValue.ConvertValue(pair.Value);
                if (type != null) { output["Type"] = type; output["_type"] = type; }
                output["_im"] = input;
                output["_color"] = "";
            }
            return (object)output;
        }).ToList();

        // Validate the geometry, including shapes used by downstream bindings,
        // without requiring an input point cloud to create the ROI variable.
        CloudRegionSelector.SelectGroups(new PointCloud(), published, ctx);
        var cloud = ctx.Clouds.Get(input);
        var groups = cloud is { Count: > 0 }
            ? CloudRegionSelector.SelectGroups(cloud, published, ctx)
            : new List<List<int>>();
        var selected = groups.SelectMany(group => group).Distinct().OrderBy(i => i).ToArray();

        DetectionOverlay2D.Begin(ctx, Driver);
        if (p.Bool("Display ROI"))
        {
            for (var i = 0; i < rawRegions.Count; i++)
                CloudRoiDrawing.Draw(ctx, p, Driver, input, rawRegions[i],
                    reference, cloud, groups.Count > i ? groups[i] : null);

            if (cloud != null && selected.Length > 0)
            {
                // Bounded preview size; the full selection remains available to algorithms.
                var stride = Math.Max(1, (int)Math.Ceiling(selected.Length / 80000d));
                var highlight = new PointCloud();
                for (var j = 0; j < selected.Length; j += stride)
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    var index = selected[j];
                    highlight.Add(cloud.X[index], cloud.Y[index], cloud.Z[index], cloud.I[index]);
                }
                DetectionOverlay2D.Add(ctx, p, Driver, "pointset",
                    new() { ["_color"] = "#FFCE32" }, view: input);
                ctx.NativeOverlays[^1].Cloud = highlight;
            }
        }

        ctx.Vars.Set("ROI", published);
        ctx.Vars.Set("ROI.Count", published.Count);
        ctx.Vars.Set("ROI.SelectedPointCount", selected.Length);
        ctx.Vars.Set("ROI.PointCounts", groups.Select(g => (object)(double)g.Count).ToList());
        if (writeCloud)
        {
            if (cloud == null || selected.Length == 0)
            {
                ctx.Log("3D ROI：没有选中点，输出窗口已清空", true);
                return false;
            }

            var outputCloud = new PointCloud(selected.Length);
            foreach (var index in selected)
            {
                ctx.CancellationToken.ThrowIfCancellationRequested();
                outputCloud.Add(cloud.X[index], cloud.Y[index], cloud.Z[index], cloud.I[index]);
            }
            ctx.Clouds.Set(outputSlot, outputCloud);
        }
        ctx.Log($"3D ROI：{published.Count} 个区域，选中 {selected.Length} 个点" +
                (writeCloud ? $" → IM{outputSlot}" : "") +
                (cloud is not { Count: > 0 } ? "（未加载点云，仅输出几何变量）" : ""), false);
        return published.Count > 0;
    }
}

/// <summary>Draws 3D ROI contours in world coordinates; no hard-coded plane Z or lost Reference rotations.</summary>
internal static class CloudRoiDrawing
{
    private static MeasureVector3 Point(IReadOnlyDictionary<string, object> map, string key, double fallbackZ = 0)
    {
        var values = C3.Sub(map, key) ?? throw new InvalidOperationException("3D ROI 缺少坐标：" + key);
        return new(C3.N(values, "X", 0), C3.N(values, "Y", 0), C3.N(values, "Z", fallbackZ));
    }

    private static MeasureVector3 Rotate(MeasureVector3 p, MeasureVector3 deg)
    {
        var rx = deg.X * Math.PI / 180; var ry = deg.Y * Math.PI / 180; var rz = deg.Z * Math.PI / 180;
        var y = Math.Cos(rx) * p.Y - Math.Sin(rx) * p.Z;
        var z = Math.Sin(rx) * p.Y + Math.Cos(rx) * p.Z;
        var x = Math.Cos(ry) * p.X + Math.Sin(ry) * z;
        z = -Math.Sin(ry) * p.X + Math.Cos(ry) * z;
        return new(Math.Cos(rz) * x - Math.Sin(rz) * y,
                   Math.Sin(rz) * x + Math.Cos(rz) * y, z);
    }

    private static double PlaneZ(PointCloud cloud, IReadOnlyList<int> indices, IReadOnlyDictionary<string, object> reference)
    {
        if (cloud == null || cloud.Count == 0) return 0;
        var count = indices is { Count: > 0 } ? indices.Count : cloud.Count;
        var step = Math.Max(1, (int)Math.Ceiling(count / 256d));
        var min = double.PositiveInfinity; var max = double.NegativeInfinity;
        for (var j = 0; j < count; j += step)
        {
            var i = indices is { Count: > 0 } ? indices[j] : j;
            var z = CloudRegionSelector.ToReference(cloud.X[i], cloud.Y[i], cloud.Z[i], reference).Z;
            if (!double.IsFinite(z)) continue;
            min = Math.Min(min, z); max = Math.Max(max, z);
        }
        return double.IsFinite(min) && double.IsFinite(max) ? (min + max) / 2 : 0;
    }

    public static void Draw(OpContext ctx, ParamBag p, string driver, int view, object rawRegion,
        IReadOnlyDictionary<string, object> reference, PointCloud cloud, IReadOnlyList<int> selected)
    {
        if (rawRegion is not IReadOnlyDictionary<string, object> region)
            throw new InvalidOperationException("3D ROI 区域数据无效");
        var type = region.GetValueOrDefault("Type")?.ToString()?.ToLowerInvariant();
        if (type == null && region.ContainsKey("Start") && region.ContainsKey("End"))
            type = C3.Sub(region, "Start")?.ContainsKey("Z") == true ? "box" : "window2d";
        var body = type == null ? region : C3.Sub(region, type) ?? region;
        var zPlane = PlaneZ(cloud, selected, reference);

        void Trace(IEnumerable<MeasureVector3> local, bool closed)
        {
            var values = new Dictionary<string, object>
            {
                ["Points"] = local.Select(q => (object)CreateRoiArrayOp.Forward(q, reference).Native()).ToArray(),
                ["Closed"] = closed,
                ["_color"] = "#00E5FF"
            };
            DetectionOverlay2D.Add(ctx, p, driver, "trace3d", values, view: view);
        }
        void Circle(double x, double y, double z, double radius)
        {
            Trace(Enumerable.Range(0, 72).Select(i =>
            {
                var angle = i * Math.PI * 2 / 72;
                return new MeasureVector3(x + radius * Math.Cos(angle), y + radius * Math.Sin(angle), z);
            }), true);
        }
        void Box(IReadOnlyList<MeasureVector3> corners)
        {
            foreach (var (a, b) in new (int A, int B)[]
            {
                (0,1),(0,2),(1,3),(2,3),(4,5),(4,6),
                (5,7),(6,7),(0,4),(1,5),(2,6),(3,7)
            }) Trace(new[] { corners[a], corners[b] }, false);
        }
        switch (type)
        {
            case "box":
            {
                var a = Point(body, "Start"); var b = Point(body, "End");
                Box(Enumerable.Range(0, 8).Select(i => new MeasureVector3(
                    (i & 1) == 0 ? a.X : b.X,
                    (i & 2) == 0 ? a.Y : b.Y,
                    (i & 4) == 0 ? a.Z : b.Z)).ToArray());
                break;
            }
            case "orientedbox":
            {
                var center = Point(body, "Center"); var size = Point(body, "Size"); var rotation = Point(body, "Rotation");
                Box(Enumerable.Range(0, 8).Select(i => center + Rotate(new(
                    ((i & 1) == 0 ? -1 : 1) * size.X / 2,
                    ((i & 2) == 0 ? -1 : 1) * size.Y / 2,
                    ((i & 4) == 0 ? -1 : 1) * size.Z / 2), rotation)).ToArray());
                break;
            }
            case "window2d":
            {
                var a = Point(body, "Start"); var b = Point(body, "End");
                Trace(new[] { new MeasureVector3(a.X, a.Y, zPlane), new(b.X, a.Y, zPlane),
                              new(b.X, b.Y, zPlane), new(a.X, b.Y, zPlane) }, true);
                break;
            }
            case "circlewindow2d":
            {
                var center = Point(body, "Center");
                Circle(center.X, center.Y, zPlane, C3.N(body, "Radius", 0));
                break;
            }
            case "cylinderbox":
            {
                var bottom = Point(body, "Bottom");
                var radius = C3.N(body, "Radius", 0); var height = C3.N(body, "Height", 0);
                Circle(bottom.X, bottom.Y, bottom.Z, radius);
                Circle(bottom.X, bottom.Y, bottom.Z + height, radius);
                for (var i = 0; i < 4; i++)
                {
                    var angle = i * Math.PI / 2;
                    var x = bottom.X + radius * Math.Cos(angle); var y = bottom.Y + radius * Math.Sin(angle);
                    Trace(new[] { new MeasureVector3(x, y, bottom.Z), new(x, y, bottom.Z + height) }, false);
                }
                break;
            }
            case "polygon2d":
            {
                if (body.GetValueOrDefault("Points") is not IEnumerable<object> rawPoints)
                    throw new InvalidOperationException("3D ROI 多边形缺少顶点");
                Trace(rawPoints.Select(item =>
                {
                    var point = item as IReadOnlyDictionary<string, object>
                        ?? throw new InvalidOperationException("3D ROI 多边形顶点无效");
                    return new MeasureVector3(C3.N(point, "X", 0), C3.N(point, "Y", 0), zPlane);
                }), true);
                break;
            }
            default:
                throw new NotSupportedException("3D ROI 不支持的形状：" + (type ?? "未指定"));
        }
    }
}

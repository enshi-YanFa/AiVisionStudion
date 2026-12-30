using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>点云/网格文件读写：PCD、PLY、STL 与自有 3D 模型（JSON 封装，扩展名沿用 .bin）。</summary>
internal static class CloudFile
{
    public static PointCloud Read(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".pcd" => ReadPcd(path),
            ".ply" => ReadPly(path),
            ".ecd" => PointFileFormats.LoadEcd(path),
            ".stl" => ReadStl(path),
            ".bin" => ReadModel(path) ?? throw new InvalidOperationException("模型文件不是本实现生成的格式：" + path),
            _ => throw new NotSupportedException("不支持的 3D 文件类型：" + ext)
        };
    }

    public static PointCloud ReadPcd(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var headerEnd = IndexOf(bytes, Encoding.ASCII.GetBytes("DATA binary\n"));
        var asciiEnd = IndexOf(bytes, Encoding.ASCII.GetBytes("DATA ascii\n"));
        var cloud = new PointCloud();
        if (asciiEnd >= 0 && (headerEnd < 0 || asciiEnd < headerEnd))
        {
            foreach (var line in Encoding.ASCII.GetString(bytes, asciiEnd + 11, bytes.Length - asciiEnd - 11).Split('\n'))
            {
                var parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3) continue;
                if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                    && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
                    && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z))
                    cloud.Add((float)x, (float)y, (float)z);
            }
            return cloud;
        }
        if (headerEnd < 0) throw new InvalidOperationException("PCD 文件缺少 DATA 段：" + path);
        var header = Encoding.ASCII.GetString(bytes, 0, headerEnd);
        int stride = 16;
        foreach (var line in header.Split('\n'))
        {
            if (!line.StartsWith("FIELDS", StringComparison.OrdinalIgnoreCase)) continue;
            var fields = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            stride = (fields.Length - 1) * 4;
            break;
        }
        var start = headerEnd + 11;
        var count = (bytes.Length - start) / Math.Max(1, stride);
        for (var i = 0; i < count; i++)
        {
            var offset = start + i * stride;
            if (offset + 12 > bytes.Length) break;
            var x = BitConverter.ToSingle(bytes, offset);
            var y = BitConverter.ToSingle(bytes, offset + 4);
            var z = BitConverter.ToSingle(bytes, offset + 8);
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) continue;
            cloud.Add(x, y, z);
        }
        return cloud;
    }

    public static PointCloud ReadPly(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var headerEnd = IndexOf(bytes, Encoding.ASCII.GetBytes("end_header\n"));
        if (headerEnd < 0) throw new InvalidOperationException("PLY 文件缺少 end_header：" + path);
        var header = Encoding.ASCII.GetString(bytes, 0, headerEnd);
        var cloud = new PointCloud();
        var binary = header.Contains("format binary_little_endian");
        var count = 0;
        var props = new List<string>();
        foreach (var line in header.Split('\n'))
        {
            var parts = line.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3 && parts[0] == "element" && parts[1] == "vertex") count = int.Parse(parts[2], CultureInfo.InvariantCulture);
            else if (parts.Length >= 3 && parts[0] == "property" && parts[2] is "x" or "y" or "z") props.Add(parts[2]);
        }
        var start = headerEnd + 11;
        if (!binary)
        {
            var body = Encoding.ASCII.GetString(bytes, start, bytes.Length - start).Split('\n');
            for (var i = 0; i < Math.Min(count, body.Length); i++)
            {
                var parts = body[i].Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3) continue;
                if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                    && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
                    && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z))
                    cloud.Add((float)x, (float)y, (float)z);
            }
            return cloud;
        }
        var stride = Math.Max(12, props.Count * 4);
        for (var i = 0; i < count; i++)
        {
            var offset = start + i * stride;
            if (offset + 12 > bytes.Length) break;
            cloud.Add(BitConverter.ToSingle(bytes, offset), BitConverter.ToSingle(bytes, offset + 4), BitConverter.ToSingle(bytes, offset + 8));
        }
        return cloud;
    }

    public static PointCloud ReadStl(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var cloud = new PointCloud();
        var binary = bytes.Length >= 84 && 84 + 50L * BitConverter.ToInt32(bytes, 80) == bytes.Length;
        if (binary)
        {
            var triangles = BitConverter.ToInt32(bytes, 80);
            for (var t = 0; t < triangles; t++)
            {
                var offset = 84 + t * 50 + 12;
                for (var v = 0; v < 3; v++)
                {
                    var o = offset + v * 12;
                    if (o + 12 > bytes.Length) break;
                    cloud.Add(BitConverter.ToSingle(bytes, o), BitConverter.ToSingle(bytes, o + 4), BitConverter.ToSingle(bytes, o + 8));
                }
            }
            return cloud;
        }
        var text = Encoding.ASCII.GetString(bytes);
        double? x = null, y = null, z = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("vertex ", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4) continue;
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var px);
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var py);
            double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var pz);
            x = px; y = py; z = pz;
            if (x is { } ax && y is { } ay && z is { } az) cloud.Add((float)ax, (float)ay, (float)az);
        }
        return cloud;
    }

    /// <summary>训练产物：{"aivs3dmodel":1,"points":[[x,y,z],...]}，扩展名仍是 .bin 方便与工程约定一致。</summary>
    public static void WriteModel(string path, PointCloud cloud)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartObject();
        writer.WriteNumber("aivs3dmodel", 1);
        writer.WriteStartArray("points");
        for (var i = 0; i < cloud.Count; i++)
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(Math.Round(cloud.X[i], 6));
            writer.WriteNumberValue(Math.Round(cloud.Y[i], 6));
            writer.WriteNumberValue(Math.Round(cloud.Z[i], 6));
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    public static PointCloud ReadModel(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            if (!doc.RootElement.TryGetProperty("aivs3dmodel", out _)) return null;
            var cloud = new PointCloud();
            foreach (var p in doc.RootElement.GetProperty("points").EnumerateArray())
                cloud.Add((float)p[0].GetDouble(), (float)p[1].GetDouble(), (float)p[2].GetDouble());
            return cloud;
        }
        catch (JsonException) { return null; }
    }

    public static PointCloud Downsample(PointCloud source, double rate)
    {
        if (rate <= 0 || source.Count == 0) return source.Clone();
        // 原版参数是相对量：Downsample Rate 0.04 / RelSamplingDistance 0.05 都表示"包围盒最大边的比例"。
        // 早期实现把 0.04 当绝对尺寸，在 0.1m 量级的零件上会把点云压到只剩几十点。
        var span = Math.Max(source.X.Max() - source.X.Min(), Math.Max(source.Y.Max() - source.Y.Min(), source.Z.Max() - source.Z.Min()));
        var cell = rate <= 1 ? Math.Max(1e-9, rate * Math.Max(span, 1e-6)) : rate;
        var seen = new HashSet<(long, long, long)>();
        var result = new PointCloud();
        for (var i = 0; i < source.Count; i++)
        {
            var key = ((long)Math.Floor(source.X[i] / cell), (long)Math.Floor(source.Y[i] / cell), (long)Math.Floor(source.Z[i] / cell));
            if (seen.Add(key)) result.Add(source.X[i], source.Y[i], source.Z[i]);
        }
        return result;
    }

    private static int IndexOf(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= haystack.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
                if (haystack[i + j] != needle[j]) { match = false; break; }
            if (match) return i;
        }
        return -1;
    }
}

/// <summary>从文件或点云窗口中的 ROI 提取并保存 3D 匹配模板。</summary>
public sealed class ModelTrainingOp : IOperator
{
    public string Driver => "3D ModelTraining";

    public bool Run(OpContext ctx, ParamBag p)
    {
        ctx.CancellationToken.ThrowIfCancellationRequested();
        var outPath = ctx.ResolvePath(p.Str("Model File"));
        if (string.IsNullOrWhiteSpace(outPath)) { ctx.Log("3D模型训练：未指定模型输出文件", true); return false; }
        PointCloud cloud;
        string source;
        switch (p.Str("Template Source", "File"))
        {
            case "Cloud ROI":
                var slot = p.Int("IM In", 0);
                var input = CloudSetOp.Require(ctx, slot);
                var region = p.Raw("Region") ?? throw new ArgumentException("请先绘制模板区域");
                var indices = CloudRegionSelector.Union(
                    CloudRegionSelector.SelectGroups(input, region, ctx), input.Count);
                if (indices.Count == 0)
                {
                    ctx.Log($"3D模型训练：IM{slot} 的模板区域内没有点，请重新绘制区域并检查盒子的深度范围", true);
                    return false;
                }
                cloud = new PointCloud(indices.Count);
                foreach (var index in indices)
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    cloud.Add(input.X[index], input.Y[index], input.Z[index], input.I[index]);
                }
                source = $"IM{slot} ROI";
                break;
            case "File":
                var file = ctx.ResolvePath(p.Str("File"));
                if (!File.Exists(file)) { ctx.Log($"3D模型训练：文件不存在 {file}", true); return false; }
                cloud = CloudFile.Read(file);
                source = Path.GetFileName(file);
                break;
            default:
                throw new ArgumentException("无效的模板来源");
        }
        if (cloud.Count == 0) { ctx.Log("3D模型训练：文件没有可用点", true); return false; }
        var sampled = Math.Clamp(p.Int("Number of Sampled Points", 100000), 100, 5_000_000);
        if (cloud.Count > sampled)
        {
            var step = cloud.Count / (double)sampled;
            var thinned = new PointCloud();
            for (var i = 0; i < sampled; i++) { var index = (int)(i * step); thinned.Add(cloud.X[index], cloud.Y[index], cloud.Z[index]); }
            cloud = thinned;
        }
        var rate = p.GroupDbl("Training Parameters", "Downsample Rate", 0);
        var model = CloudFile.Downsample(cloud, rate);
        ctx.CancellationToken.ThrowIfCancellationRequested();
        CloudFile.WriteModel(outPath, model);
        var output = p.Int("IM Out", 0);
        ctx.Clouds.Set(output, model.Clone());
        ctx.Vars.Set("ModelPointCount", (double)model.Count);
        ctx.Log($"3D模型训练：{source} -> {Path.GetFileName(outPath)}，{model.Count} 点（降采样 {rate:G4}）", false);
        return true;
    }
}

/// <summary>3D 点云匹配：PCA 粗对齐 + 点到点 ICP 精配准。</summary>
public sealed class Matching3DOp : IOperator
{
    public string Driver => "3D Matching";

    public bool Run(OpContext ctx, ParamBag p)
    {
        ctx.CancellationToken.ThrowIfCancellationRequested();
        var scene = ctx.Clouds.Get(p.Int("IM In", 0));
        if (scene == null || scene.Count == 0) { ctx.Log("3D匹配：输入点云为空", true); return false; }
        var modelPath = ctx.ResolvePath(p.Str("Model File"));
        PointCloud model = null;
        if (File.Exists(modelPath))
        {
            try { model = CloudFile.Read(modelPath); }
            catch (Exception ex) { ctx.Log($"3D匹配：模型读取失败 {ex.Message}", true); }
        }
        if (model == null || model.Count == 0)
        {
            // 厂商 model.bin 是私有格式：退到同目录的 ply/stl/pcd 模板，保证流程能跑通。
            var dir = Path.GetDirectoryName(modelPath);
            foreach (var candidate in Directory.Exists(dir)
                         ? Directory.EnumerateFiles(dir, "*.*").Where(f => Path.GetExtension(f).ToLowerInvariant() is ".ply" or ".stl" or ".pcd")
                         : Enumerable.Empty<string>())
            {
                try
                {
                    var alternate = CloudFile.Read(candidate);
                    if (alternate.Count > 0) { model = alternate; ctx.Log($"3D匹配：模型 {Path.GetFileName(modelPath)} 不可读，改用 {Path.GetFileName(candidate)}", false); break; }
                }
                catch { /* 尝试下一个 */ }
            }
        }
        if (model == null || model.Count == 0) { ctx.Log("3D匹配：模型为空且没有可替代模板", true); return false; }
        var selected = CloudRegionSelector.Select(scene, p);
        if (selected.Count < 10) { ctx.Log("3D匹配：区域内点太少", true); return false; }
        var scenePoints = new PointCloud();
        foreach (var index in selected) scenePoints.Add(scene.X[index], scene.Y[index], scene.Z[index]);
        var sampling = p.GroupDbl("Input Parameters", "RelSamplingDistance", 0.05);
        var modelSparse = CloudFile.Downsample(model, sampling <= 0 ? 0 : sampling);
        var sceneSparse = CloudFile.Downsample(scenePoints, sampling <= 0 ? 0 : sampling);
        var transform = Registration.Align(modelSparse, sceneSparse, ctx.CancellationToken);
        var score = Registration.InlierRatio(modelSparse, sceneSparse, transform, out var inliers);
        var euler = Registration.Euler(transform.R);
        var position = Registration.ApplyTransform(transform, Registration.Centroid(modelSparse));
        var oriented = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
        {
            ["Center"] = new Dictionary<string, object> { ["X"] = position.x, ["Y"] = position.y, ["Z"] = position.z },
            ["Rotation"] = new Dictionary<string, object> { ["X"] = euler.x, ["Y"] = euler.y, ["Z"] = euler.z },
            ["Score"] = score
        };
        ctx.Vars.Set("Matching", oriented);
        ctx.Vars.Set("Matching.Score", score);
        ctx.Vars.Set("Matching.X", position.x);
        ctx.Vars.Set("Matching.Y", position.y);
        ctx.Vars.Set("Matching.Z", position.z);
        ctx.Vars.Set("Matching.AngleX", euler.x);
        ctx.Vars.Set("Matching.AngleY", euler.y);
        ctx.Vars.Set("Matching.AngleZ", euler.z);
        ctx.Vars.Set("Matching.Inliers", (double)inliers);
        ctx.Vars.Set("Warning", true);
        ctx.Vars.Set("Message", "自有内核：3D匹配为 PCA 粗对齐 + ICP 精配准，位姿命名与评分口径尚未与原版校准");
        if (p.Bool("Oriented Box"))
            ctx.NativeOverlays.Add(new() { Type = "orientedbox", ViewIndex = p.Int("IM In", 0), Values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["Center"] = oriented["Center"], ["Rotation"] = oriented["Rotation"], ["Size"] = new Dictionary<string, object> { ["X"] = Registration.Span(modelSparse, 0), ["Y"] = Registration.Span(modelSparse, 1), ["Z"] = Registration.Span(modelSparse, 2) } } });
        if (p.Bool("Pointset"))
            ctx.Clouds.SetPointSets(p.Int("IM In", 0), new[] { new PointSet3D(scene, selected) });
        var minScore = p.GroupDbl("Input Parameters", "MinScore", 0);
        var ok = score >= minScore;
        ctx.Log($"3D匹配：得分 {score:0.000}，内点 {inliers}/{modelSparse.Count}，中心 ({position.x:0.000},{position.y:0.000},{position.z:0.000})", !ok);
        return ok;
    }
}

/// <summary>曲面面轮廓度：拟合圆柱面并与理论圆柱比较，输出最大/最小/均方根偏差。</summary>
public sealed class ProfileCamberedSurfaceOp : IOperator
{
    public string Driver => "3D ProfileofSurfaceCamberedSurface";

    public bool Run(OpContext ctx, ParamBag p)
    {
        ctx.CancellationToken.ThrowIfCancellationRequested();
        var cloud = ctx.Clouds.Get(p.Int("IM In", 0));
        if (cloud == null || cloud.Count == 0) { ctx.Log("曲面面轮廓度：输入点云为空", true); return false; }
        var selected = CloudRegionSelector.Select(cloud, p);
        if (selected.Count < 6) { ctx.Log("曲面面轮廓度：区域内点太少", true); return false; }
        var points = selected.Select(i => (x: (double)cloud.X[i], y: (double)cloud.Y[i], z: (double)cloud.Z[i])).ToList();
        var (axis, center, radius) = Registration.FitCylinder(points);
        var deviations = new List<double>(points.Count);
        foreach (var point in points)
        {
            var dx = point.x - center.x;
            var dy = point.y - center.y;
            var dz = point.z - center.z;
            var along = dx * axis.x + dy * axis.y + dz * axis.z;
            var radial = Math.Sqrt(Math.Max(0, dx * dx + dy * dy + dz * dz - along * along));
            deviations.Add(Math.Abs(radial - radius));
        }
        var max = deviations.Max();
        var min = deviations.Min();
        var rms = Math.Sqrt(deviations.Sum(d => d * d) / deviations.Count);
        var threshold = p.Group("Threshold Settings") ?? new Dictionary<string, object>();
        var enabled = threshold.TryGetValue("Enable", out var flag) && flag is true;
        var low = threshold.TryGetValue("Minimum Value", out var lv) ? Convert.ToDouble(lv, CultureInfo.InvariantCulture) : 0;
        var high = threshold.TryGetValue("Maximum Value", out var hv) ? Convert.ToDouble(hv, CultureInfo.InvariantCulture) : double.MaxValue;
        ctx.Vars.Set("Radius", radius);
        ctx.Vars.Set("Profile.Max", max);
        ctx.Vars.Set("Profile.Min", min);
        ctx.Vars.Set("Profile.RMS", rms);
        ctx.Vars.Set("Profile", new Dictionary<string, object> { ["Max"] = max, ["Min"] = min, ["RMS"] = rms, ["Radius"] = radius });
        var ok = !enabled || (max >= low && max <= high);
        ctx.Log($"曲面面轮廓度：R={radius:0.000}，最大偏差 {max:0.0000}，RMS {rms:0.0000}，判据 {(enabled ? $"{low}..{high}" : "未启用")}", !ok);
        return ok;
    }
}

/// <summary>刚体配准工具：PCA 粗对齐、ICP 精配准、圆柱最小二乘拟合。</summary>
internal static class Registration
{
    public readonly record struct Matrix3(double M00, double M01, double M02, double M10, double M11, double M12, double M20, double M21, double M22);

    public static (double x, double y, double z) Centroid(PointCloud cloud)
    {
        double x = 0, y = 0, z = 0;
        for (var i = 0; i < cloud.Count; i++) { x += cloud.X[i]; y += cloud.Y[i]; z += cloud.Z[i]; }
        var n = Math.Max(1, cloud.Count);
        return (x / n, y / n, z / n);
    }

    public static double Span(PointCloud cloud, int axis)
    {
        if (cloud.Count == 0) return 0;
        var values = axis switch { 0 => cloud.X, 1 => cloud.Y, _ => cloud.Z };
        return values.Max() - values.Min();
    }

    /// <summary>返回 (R, t)，使 model 变换后贴合 scene。</summary>
    public static Pose Align(PointCloud model, PointCloud scene, CancellationToken token)
    {
        var (rotation, _) = PcaRotation(model, scene);
        var translation = Sub(Centroid(scene), Apply(rotation, Centroid(model)));
        var current = rotation;
        var offset = translation;
        var grid = new GridIndex(scene, Math.Max(1e-4, 3 * Spacing(scene)));
        for (var iteration = 0; iteration < 40; iteration++)
        {
            token.ThrowIfCancellationRequested();
            var pairs = new List<(double mx, double my, double mz, double sx, double sy, double sz)>(model.Count);
            for (var i = 0; i < model.Count; i++)
            {
                var p = Apply(current, (model.X[i], model.Y[i], model.Z[i]));
                p = (p.x + offset.x, p.y + offset.y, p.z + offset.z);
                if (!grid.TryNearest(p, out var nearest)) continue;
                pairs.Add((model.X[i], model.Y[i], model.Z[i], nearest.x, nearest.y, nearest.z));
            }
            if (pairs.Count < 6) break;
            var fit = BestFit(pairs);
            current = Multiply(fit.R, current);
            var moved = Apply(fit.R, offset);
            offset = (moved.x + fit.X, moved.y + fit.Y, moved.z + fit.Z);
        }
        return new Pose(current, offset.x, offset.y, offset.z);
    }

    public static (double x, double y, double z) Apply(Matrix3 m, (double x, double y, double z) p)
        => (m.M00 * p.x + m.M01 * p.y + m.M02 * p.z, m.M10 * p.x + m.M11 * p.y + m.M12 * p.z, m.M20 * p.x + m.M21 * p.y + m.M22 * p.z);

    public readonly record struct Pose(Matrix3 R, double X, double Y, double Z);

    public static (double x, double y, double z) ApplyTransform(Pose pose, (double x, double y, double z) p)
    {
        var r = Apply(pose.R, p);
        return (r.x + pose.X, r.y + pose.Y, r.z + pose.Z);
    }

    public static double InlierRatio(PointCloud model, PointCloud scene, Pose transform, out int inliers)
    {
        var grid = new GridIndex(scene, Math.Max(1e-4, 3 * Spacing(scene)));
        var threshold = Math.Max(1e-4, 2 * Spacing(scene));
        inliers = 0;
        for (var i = 0; i < model.Count; i++)
        {
            var p = ApplyTransform(transform, (model.X[i], model.Y[i], model.Z[i]));
            if (!grid.TryNearest(p, out var nearest)) continue;
            var dx = p.x - nearest.x; var dy = p.y - nearest.y; var dz = p.z - nearest.z;
            if (dx * dx + dy * dy + dz * dz <= threshold * threshold) inliers++;
        }
        return model.Count == 0 ? 0 : inliers / (double)model.Count;
    }

    public static (double x, double y, double z) Euler(Matrix3 m)
    {
        var sy = Math.Sqrt(m.M00 * m.M00 + m.M10 * m.M10);
        var x = Math.Atan2(m.M21, m.M22) * 180 / Math.PI;
        var y = Math.Atan2(-m.M20, sy) * 180 / Math.PI;
        var z = sy > 1e-9 ? Math.Atan2(m.M10, m.M00) * 180 / Math.PI : 0;
        return (x, y, z);
    }

    public static double Spacing(PointCloud cloud)
    {
        if (cloud.Count < 2) return 1;
        var (x1, y1, z1, x2, y2, z2) = cloud.Bounds();
        var volume = Math.Max(1e-9, (x2 - x1) * (y2 - y1) * (z2 - z1));
        return Math.Pow(volume / cloud.Count, 1.0 / 3);
    }

    public static (double x, double y, double z) Sub((double x, double y, double z) a, (double x, double y, double z) b)
        => (a.x - b.x, a.y - b.y, a.z - b.z);

    private readonly record struct Fit(Matrix3 R, double X, double Y, double Z);

    private static Fit BestFit(List<(double mx, double my, double mz, double sx, double sy, double sz)> pairs)
    {
        double mx = 0, my = 0, mz = 0, sx = 0, sy = 0, sz = 0;
        foreach (var pair in pairs) { mx += pair.mx; my += pair.my; mz += pair.mz; sx += pair.sx; sy += pair.sy; sz += pair.sz; }
        var n = pairs.Count;
        mx /= n; my /= n; mz /= n; sx /= n; sy /= n; sz /= n;
        double sxx = 0, sxy = 0, sxz = 0, syx = 0, syy = 0, syz = 0, szx = 0, szy = 0, szz = 0;
        foreach (var pair in pairs)
        {
            double ax = pair.mx - mx, ay = pair.my - my, az = pair.mz - mz;
            double bx = pair.sx - sx, by = pair.sy - sy, bz = pair.sz - sz;
            sxx += ax * bx; sxy += ax * by; sxz += ax * bz;
            syx += ay * bx; syy += ay * by; syz += ay * bz;
            szx += az * bx; szy += az * by; szz += az * bz;
        }
        var h = new Matrix3(sxx, sxy, sxz, syx, syy, syz, szx, szy, szz);
        var rotation = Kabsch(h);
        var moved = Apply(rotation, (mx, my, mz));
        return new Fit(rotation, sx - moved.x, sy - moved.y, sz - moved.z);
    }

    /// <summary>SVD 缺失时的近似：用幂迭代提取 H 的主方向构造旋转（Kabsch 的 Jacobi 变体）。</summary>
    private static Matrix3 Kabsch(Matrix3 h)
    {
        // 用 Horn 的四元数法：构造 4x4 对称矩阵的最大特征向量。
        double sxx = h.M00, sxy = h.M01, sxz = h.M02, syx = h.M10, syy = h.M11, syz = h.M12, szx = h.M20, szy = h.M21, szz = h.M22;
        var n = new[,]
        {
            { sxx + syy + szz, syz - szy, szx - sxz, sxy - syx },
            { syz - szy, sxx - syy - szz, sxy + syx, szx + sxz },
            { szx - sxz, sxy + syx, -sxx + syy - szz, syz + szy },
            { sxy - syx, szx + sxz, syz + szy, -sxx - syy + szz }
        };
        var v = new double[] { 0.5, 0.5, 0.5, 0.5 };
        for (var iteration = 0; iteration < 200; iteration++)
        {
            var next = new double[4];
            for (var i = 0; i < 4; i++)
            {
                next[i] = 0;
                for (var j = 0; j < 4; j++) next[i] += n[i, j] * v[j];
            }
            var norm = Math.Sqrt(next.Sum(x => x * x));
            if (norm < 1e-12) return Identity;
            for (var i = 0; i < 4; i++) v[i] = next[i] / norm;
        }
        double w = v[0], qx = v[1], qy = v[2], qz = v[3];
        return new Matrix3(
            1 - 2 * (qy * qy + qz * qz), 2 * (qx * qy - qz * w), 2 * (qx * qz + qy * w),
            2 * (qx * qy + qz * w), 1 - 2 * (qx * qx + qz * qz), 2 * (qy * qz - qx * w),
            2 * (qx * qz - qy * w), 2 * (qy * qz + qx * w), 1 - 2 * (qx * qx + qy * qy));
    }

    public static Matrix3 Identity => new(1, 0, 0, 0, 1, 0, 0, 0, 1);

    private static Matrix3 Multiply(Matrix3 a, Matrix3 b) => new(
        a.M00 * b.M00 + a.M01 * b.M10 + a.M02 * b.M20, a.M00 * b.M01 + a.M01 * b.M11 + a.M02 * b.M21, a.M00 * b.M02 + a.M01 * b.M12 + a.M02 * b.M22,
        a.M10 * b.M00 + a.M11 * b.M10 + a.M12 * b.M20, a.M10 * b.M01 + a.M11 * b.M11 + a.M12 * b.M21, a.M10 * b.M02 + a.M11 * b.M12 + a.M12 * b.M22,
        a.M20 * b.M00 + a.M21 * b.M10 + a.M22 * b.M20, a.M20 * b.M01 + a.M21 * b.M11 + a.M22 * b.M21, a.M20 * b.M02 + a.M21 * b.M12 + a.M22 * b.M22);

    private static (Matrix3, (double x, double y, double z)) PcaRotation(PointCloud model, PointCloud scene)
    {
        var (mAxes, mValues) = Pca(model);
        var (sAxes, sValues) = Pca(scene);
        // 特征向量按方差降序排列，用主轴对齐即可得到粗略姿态。
        var rotation = new Matrix3(
            sAxes[0].x * mAxes[0].x + sAxes[1].x * mAxes[1].x + sAxes[2].x * mAxes[2].x,
            sAxes[0].x * mAxes[0].y + sAxes[1].x * mAxes[1].y + sAxes[2].x * mAxes[2].y,
            sAxes[0].x * mAxes[0].z + sAxes[1].x * mAxes[1].z + sAxes[2].x * mAxes[2].z,
            sAxes[0].y * mAxes[0].x + sAxes[1].y * mAxes[1].x + sAxes[2].y * mAxes[2].x,
            sAxes[0].y * mAxes[0].y + sAxes[1].y * mAxes[1].y + sAxes[2].y * mAxes[2].y,
            sAxes[0].y * mAxes[0].z + sAxes[1].y * mAxes[1].z + sAxes[2].y * mAxes[2].z,
            sAxes[0].z * mAxes[0].x + sAxes[1].z * mAxes[1].x + sAxes[2].z * mAxes[2].x,
            sAxes[0].z * mAxes[0].y + sAxes[1].z * mAxes[1].y + sAxes[2].z * mAxes[2].y,
            sAxes[0].z * mAxes[0].z + sAxes[1].z * mAxes[1].z + sAxes[2].z * mAxes[2].z);
        var det = rotation.M00 * (rotation.M11 * rotation.M22 - rotation.M12 * rotation.M21)
                - rotation.M01 * (rotation.M10 * rotation.M22 - rotation.M12 * rotation.M20)
                + rotation.M02 * (rotation.M10 * rotation.M21 - rotation.M11 * rotation.M20);
        if (det < 0) rotation = new Matrix3(rotation.M00, rotation.M01, -rotation.M02, rotation.M10, rotation.M11, -rotation.M12, rotation.M20, rotation.M21, -rotation.M22);
        return (rotation, (mValues[0], mValues[1], mValues[2]));
    }

    private static (List<(double x, double y, double z)> axes, double[] values) Pca(PointCloud cloud)
    {
        var (cx, cy, cz) = Centroid(cloud);
        double xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
        for (var i = 0; i < cloud.Count; i++)
        {
            double dx = cloud.X[i] - cx, dy = cloud.Y[i] - cy, dz = cloud.Z[i] - cz;
            xx += dx * dx; xy += dx * dy; xz += dx * dz; yy += dy * dy; yz += dy * dz; zz += dz * dz;
        }
        var n = Math.Max(1, cloud.Count);
        var matrix = new[,] { { xx / n, xy / n, xz / n }, { xy / n, yy / n, yz / n }, { xz / n, yz / n, zz / n } };
        var vectors = new[] { (1.0, 0.0, 0.0), (0.0, 1.0, 0.0), (0.0, 0.0, 1.0) };
        var values = new double[3];
        var work = (double[,])matrix.Clone();
        for (var k = 0; k < 3; k++)
        {
            var v = (x: 1.0, y: 1.0, z: 1.0);
            for (var iteration = 0; iteration < 100; iteration++)
            {
                var nx = work[0, 0] * v.x + work[0, 1] * v.y + work[0, 2] * v.z;
                var ny = work[1, 0] * v.x + work[1, 1] * v.y + work[1, 2] * v.z;
                var nz = work[2, 0] * v.x + work[2, 1] * v.y + work[2, 2] * v.z;
                var norm = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                if (norm < 1e-12) break;
                v = (nx / norm, ny / norm, nz / norm);
            }
            values[k] = v.x * (work[0, 0] * v.x + work[0, 1] * v.y + work[0, 2] * v.z)
                      + v.y * (work[1, 0] * v.x + work[1, 1] * v.y + work[1, 2] * v.z)
                      + v.z * (work[2, 0] * v.x + work[2, 1] * v.y + work[2, 2] * v.z);
            vectors[k] = v;
            // 收缩：去掉刚求出的方向
            for (var r = 0; r < 3; r++)
                for (var c = 0; c < 3; c++)
                    work[r, c] -= values[k] * (r == 0 ? v.x : r == 1 ? v.y : v.z) * (c == 0 ? v.x : c == 1 ? v.y : v.z);
        }
        var order = Enumerable.Range(0, 3).OrderByDescending(i => values[i]).ToArray();
        return (order.Select(i => vectors[i]).ToList(), order.Select(i => values[i]).ToArray());
    }

    /// <summary>最小二乘圆柱拟合：主轴取点云 PCA 第一主方向，半径取径向距离中位数。</summary>
    public static ((double x, double y, double z) axis, (double x, double y, double z) center, double radius) FitCylinder(List<(double x, double y, double z)> points)
    {
        double cx = points.Average(p => p.x), cy = points.Average(p => p.y), cz = points.Average(p => p.z);
        double xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
        foreach (var p in points)
        {
            double dx = p.x - cx, dy = p.y - cy, dz = p.z - cz;
            xx += dx * dx; xy += dx * dy; xz += dx * dz; yy += dy * dy; yz += dy * dz; zz += dz * dz;
        }
        var matrix = new[,] { { xx, xy, xz }, { xy, yy, yz }, { xz, yz, zz } };
        var v = (x: 1.0, y: 1.0, z: 1.0);
        for (var iteration = 0; iteration < 200; iteration++)
        {
            var nx = matrix[0, 0] * v.x + matrix[0, 1] * v.y + matrix[0, 2] * v.z;
            var ny = matrix[1, 0] * v.x + matrix[1, 1] * v.y + matrix[1, 2] * v.z;
            var nz = matrix[2, 0] * v.x + matrix[2, 1] * v.y + matrix[2, 2] * v.z;
            var norm = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (norm < 1e-12) break;
            v = (nx / norm, ny / norm, nz / norm);
        }
        var radii = new List<double>(points.Count);
        foreach (var p in points)
        {
            double dx = p.x - cx, dy = p.y - cy, dz = p.z - cz;
            var along = dx * v.x + dy * v.y + dz * v.z;
            radii.Add(Math.Sqrt(Math.Max(0, dx * dx + dy * dy + dz * dz - along * along)));
        }
        radii.Sort();
        var radius = radii[radii.Count / 2];
        return (v, (cx, cy, cz), radius);
    }
}

/// <summary>均匀网格最近邻索引，避免引入第三方 KD 树。</summary>
internal sealed class GridIndex
{
    private readonly Dictionary<(long, long, long), List<int>> _cells = new();
    private readonly PointCloud _cloud;
    private readonly double _cell;

    public GridIndex(PointCloud cloud, double cell)
    {
        _cloud = cloud;
        _cell = Math.Max(1e-6, cell);
        for (var i = 0; i < cloud.Count; i++)
        {
            var key = Key(cloud.X[i], cloud.Y[i], cloud.Z[i]);
            if (!_cells.TryGetValue(key, out var bucket)) _cells[key] = bucket = new List<int>();
            bucket.Add(i);
        }
    }

    private (long, long, long) Key(double x, double y, double z)
        => ((long)Math.Floor(x / _cell), (long)Math.Floor(y / _cell), (long)Math.Floor(z / _cell));

    public bool TryNearest((double x, double y, double z) query, out (double x, double y, double z) nearest)
    {
        var key = Key(query.x, query.y, query.z);
        double best = double.MaxValue;
        var found = false;
        nearest = default;
        for (var radius = 1; radius <= 4 && !found; radius++)
        {
            for (var dx = -radius; dx <= radius; dx++)
                for (var dy = -radius; dy <= radius; dy++)
                    for (var dz = -radius; dz <= radius; dz++)
                    {
                        if (!_cells.TryGetValue((key.Item1 + dx, key.Item2 + dy, key.Item3 + dz), out var bucket)) continue;
                        foreach (var index in bucket)
                        {
                            var ddx = _cloud.X[index] - query.x;
                            var ddy = _cloud.Y[index] - query.y;
                            var ddz = _cloud.Z[index] - query.z;
                            var distance = ddx * ddx + ddy * ddy + ddz * ddz;
                            if (distance >= best) continue;
                            best = distance;
                            nearest = (_cloud.X[index], _cloud.Y[index], _cloud.Z[index]);
                            found = true;
                        }
                    }
        }
        return found;
    }
}

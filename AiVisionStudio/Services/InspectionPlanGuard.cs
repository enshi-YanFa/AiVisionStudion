using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using OpenCvSharp;

namespace AiVisionStudio.Services;

/// <summary>
/// Optional, per-session check against an independently reviewed list of required point IDs.
/// The trigger owns shot order/retry policy. This guard checks the contents of each shot.
/// </summary>
internal sealed class InspectionPlanGuard
{
    private sealed record ModelFile(string File, string Sha256);
    private sealed record Crop(int Width, int Height);
    private sealed record ApprovedShot(int Pos, Dictionary<string, string> Points);
    private sealed record Manifest(int SchemaVersion, string Revision, string Table, string TableSha256,
        int Width, int Height, int Total, int PointCount, Crop TargetWindow, Crop AnchorWindow,
        double MinimumSpacing, double MinimumAnchorDistance, Dictionary<string, ModelFile> Templates,
        ModelFile[] AnchorTemplates, ApprovedShot[] Shots);
    private sealed record Threshold(double Score, double CoreMin, double CoreMax, double Contrast);
    private sealed record Coordinate(int X, int Y);
    private sealed record Target(string Id, string Type, int X, int Y);
    private sealed record View(int Pos, Target[] Points, Coordinate A = null, Coordinate B = null);
    private sealed record Table(int Width, int Height, Dictionary<string, Threshold> Thresholds, View[] Shots);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false
    };

    private readonly Dictionary<int, HashSet<string>> _required = new();
    private readonly Dictionary<string, string> _hashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> _templates = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _remaining = new(StringComparer.Ordinal);
    private int _position;

    internal int Total => _required.Count;
    internal int PointCount { get; }
    internal int Width { get; }
    internal int Height { get; }
    internal string Revision { get; }

    // No implicit discovery by filename: unrelated recipes may share the same folder.
    internal static InspectionPlanGuard Load(string projectDir, string manifestPath, int shots)
    {
        if (string.IsNullOrWhiteSpace(manifestPath)) return null;
        if (string.IsNullOrWhiteSpace(projectDir)) throw new InvalidOperationException("启用必检清单前请先保存工程");
        try { return new InspectionPlanGuard(Path.GetFullPath(projectDir), manifestPath, shots); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or JsonException or OpenCVException or NotSupportedException)
        {
            throw new InvalidOperationException($"必检清单加载失败（{manifestPath}）{error.Message}", error);
        }
    }

    private InspectionPlanGuard(string root, string manifestPath, int shots)
    {
        var file = ProjectFilePath(root, manifestPath);
        var manifestBytes = File.ReadAllBytes(file);
        var plan = Parse<Manifest>(manifestBytes, file);
        _hashes.Add(file, Hash(manifestBytes));
        Require(plan.SchemaVersion == 1 && !string.IsNullOrWhiteSpace(plan.Revision), "必检清单格式或版本号无效");
        Require(plan.Total > 0 && plan.Shots?.Length == plan.Total && plan.Total == shots,
            $"触发拍数 {shots} 与必检清单 {plan.Total} 拍不一致，请核对配方");
        Require(plan.Width > 0 && plan.Height > 0 && plan.PointCount > 0 &&
            plan.MinimumSpacing > 0 && plan.MinimumAnchorDistance >= 0, "必检清单的尺寸、点数或间距无效");
        Width = plan.Width;
        Height = plan.Height;
        Revision = plan.Revision;
        CheckWindow(plan.TargetWindow, "检测");
        Require(plan.Templates is { Count: > 0 } && plan.AnchorTemplates != null, "必检清单缺少模板配置");
        if (plan.AnchorTemplates.Length != 0)
        {
            Require(plan.AnchorTemplates.Length == 2, "必须同时配置两个基准模板");
            CheckWindow(plan.AnchorWindow, "基准");
        }

        var path = ProjectFilePath(root, plan.Table);
        var bytes = File.ReadAllBytes(path);
        var table = Parse<Table>(bytes, path);
        ValidateFrame(table.Width, table.Height);
        Require(table.Shots?.Length == shots && table.Thresholds != null, "示教点表的拍数或阈值配置不符合必检清单");
        var all = new HashSet<string>(StringComparer.Ordinal);
        for (int pos = 1; pos <= shots; pos++)
        {
            var approved = plan.Shots[pos - 1];
            var view = table.Shots[pos - 1];
            Require(approved?.Pos == pos && view?.Pos == pos, $"必检清单或示教点表的 P{pos:00} 拍位缺失或顺序错误");
            Require(approved.Points is { Count: > 0 } && view.Points?.Length == approved.Points.Count,
                $"P{pos:00} 应检 {approved.Points?.Count ?? 0} 点，示教点表有 {view.Points?.Length ?? 0} 点");
            if (plan.AnchorTemplates.Length != 0)
            {
                Require(view.A != null && view.B != null && Fits(view.A.X, view.A.Y, plan.AnchorWindow) &&
                    Fits(view.B.X, view.B.Y, plan.AnchorWindow), $"P{pos:00} 基准缺失或基准窗口越界");
                Require(Distance(view.A.X, view.A.Y, view.B.X, view.B.Y) > plan.MinimumAnchorDistance,
                    $"P{pos:00} 两基准距离不足");
            }

            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < view.Points.Length; i++)
            {
                var point = view.Points[i];
                Require(point != null && !string.IsNullOrWhiteSpace(point.Id) && point.Id == point.Id.Trim()
                    && !string.IsNullOrWhiteSpace(point.Type), $"P{pos:00} 第 {i + 1} 个点缺少有效编号或类型");
                var label = $"P{pos:00} {point.Id}";
                Require(all.Add(point.Id), $"{label} 编号在整件中重复");
                Require(approved.Points.TryGetValue(point.Id, out var expected) && expected == point.Type,
                    $"{label} 编号、类型或所属拍位与必检清单不一致");
                Require(plan.Templates.ContainsKey(point.Type) && table.Thresholds.TryGetValue(point.Type, out var t)
                    && t != null && t.Score is >= 0 and <= 1 && t.CoreMin >= 0 && t.CoreMax <= 255 &&
                    t.CoreMin <= t.CoreMax && t.Contrast is >= 0 and <= 255, $"{label} 缺少模板或阈值无效");
                Require(Fits(point.X, point.Y, plan.TargetWindow), $"{label} 检测窗口越界");
                for (int j = 0; j < i; j++)
                {
                    var other = view.Points[j];
                    if (Distance(point.X, point.Y, other.X, other.Y) < plan.MinimumSpacing)
                        throw new InvalidOperationException($"{label} 与 {other.Id} 坐标重复或间距小于 {plan.MinimumSpacing} 像素");
                }
                ids.Add(point.Id);
            }
            _required.Add(pos, ids);
        }
        PointCount = all.Count;
        Require(PointCount == plan.PointCount, $"必检清单要求 {plan.PointCount} 点，实际 {PointCount} 点");
        Pin(path, bytes, plan.TableSha256);
        foreach (var model in plan.Templates.Values) CheckTemplate(root, model, plan.TargetWindow);
        foreach (var model in plan.AnchorTemplates) CheckTemplate(root, model, plan.AnchorWindow);
    }

    private static T Parse<T>(byte[] bytes, string path) where T : class
    {
        ReadOnlySpan<byte> data = bytes;
        if (data.StartsWith("\uFEFF"u8)) data = data[3..];
        try
        {
            return JsonSerializer.Deserialize<T>(data, Json)
                ?? throw new InvalidOperationException($"{Path.GetFileName(path)} 内容为空");
        }
        catch (JsonException error)
        {
            throw new InvalidOperationException($"{Path.GetFileName(path)} 格式错误，位置 {error.Path}，{error.Message}", error);
        }
    }

    private static string ProjectFilePath(string root, string name)
    {
        Require(!string.IsNullOrWhiteSpace(name), "必检清单的文件路径为空");
        var full = Path.GetFullPath(name, root);
        var relative = Path.GetRelativePath(root, full);
        Require(!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar),
            $"必检文件须在当前工程目录内，路径 {name}");
        return full;
    }

    private void CheckWindow(Crop window, string name) =>
        Require(window != null && window.Width > 0 && window.Width <= Width && window.Height > 0 &&
            window.Height <= Height, $"{name}窗口尺寸无效");

    private bool Fits(int x, int y, Crop window) =>
        x >= window.Width / 2.0 && x <= Width - window.Width / 2.0 &&
        y >= window.Height / 2.0 && y <= Height - window.Height / 2.0;

    private static double Distance(double x, double y, double x2, double y2) =>
        Math.Sqrt((x - x2) * (x - x2) + (y - y2) * (y - y2));

    private void CheckTemplate(string root, ModelFile model, Crop window)
    {
        Require(model != null, "必检清单中存在空模板");
        string path = ProjectFilePath(root, model.File);
        var bytes = File.ReadAllBytes(path);
        Pin(path, bytes, model.Sha256);
        using var image = Cv2.ImDecode(bytes, ImreadModes.Grayscale);
        Require(!image.Empty() && image.Width <= window.Width && image.Height <= window.Height,
            $"模板 {model.File} 无法解码或超出搜索窗口");
        Cv2.MinMaxLoc(image, out double min, out double max);
        Require(max > min, $"模板 {model.File} 缺少灰度变化");
        _templates[path] = bytes;
    }

    internal (string Hash, byte[] Data) Model(string path)
    {
        path = Path.GetFullPath(path);
        if (!_templates.TryGetValue(path, out var data))
            throw new InvalidOperationException($"匹配模板不在已核验清单内：{path}");
        return (_hashes[path], data);
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    private void Pin(string path, byte[] data, string expected)
    {
        var actual = Hash(data);
        Require(actual.Equals(expected, StringComparison.OrdinalIgnoreCase),
            $"{Path.GetFileName(path)} 与必检清单 {Revision} 不一致，请复核版本");
        _hashes[path] = actual;
    }

    internal void VerifyVersion()
    {
        foreach (var (file, expected) in _hashes)
        {
            try
            {
                using var stream = File.OpenRead(file);
                Require(Convert.ToHexString(SHA256.HashData(stream)) == expected,
                    $"{Path.GetFileName(file)} 已变更，禁止混用配方。请复核必检清单并重新打开工程");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"无法复核 {Path.GetFileName(file)}，{error.Message}", error);
            }
        }
    }

    internal void ValidateFrame(int width, int height) =>
        Require(width == Width && height == Height, $"图像尺寸 {width}×{height} 不符合必检清单 {Width}×{Height}");

    internal void BeginShot(int position)
    {
        _position = 0;
        _remaining.Clear();
        Require(_required.TryGetValue(position, out var expected), $"必检清单不包含第 {position} 拍");
        VerifyVersion();
        _remaining.UnionWith(expected);
        _position = position;
    }

    internal void Record(string pointId)
    {
        Require(_position != 0, "尚未锁定当前拍位，无法记录必检点");
        Require(!string.IsNullOrWhiteSpace(pointId) && _required[_position].Contains(pointId),
            $"P{_position:00} 检测到空编号或非本拍必检点 {pointId}");
        Require(_remaining.Remove(pointId), $"P{_position:00} 重复检测 {pointId}");
    }

    internal void CompleteShot()
    {
        Require(_position != 0, "尚未锁定当前拍位，无法核对必检点");
        if (_remaining.Count != 0)
            throw new InvalidOperationException($"P{_position:00} 漏检 {_remaining.Count} 点，包含 {string.Join("、", _remaining.Take(6))}");
        VerifyVersion();
        _position = 0;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

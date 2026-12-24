using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

// Both quantities refer to the same support surface. Thickness is the distance
// from the board's underside to the printed pattern, not a second product offset.
internal sealed record HeightLayer(double LiftMm, double ThicknessMm, LengthCalibration Calibration)
{
    public double HeightMm { get; init; } = LiftMm + ThicknessMm;

    internal void Check()
    {
        if (Calibration == null || Calibration.IsHeightInterpolation || Calibration.IsHeightEstimate)
            throw new InvalidDataException("每个高度都需要独立实拍的单层标定。");
        if (LiftMm < 0 || ThicknessMm < 0 || !double.IsFinite(HeightMm) || HeightMm != LiftMm + ThicknessMm)
            throw new InvalidDataException("垫高和标定板有效厚度必须非负，图案面高度应等于两者之和。");
        Calibration.Check();
        if (Calibration.LiftMm.HasValue && (Calibration.LiftMm != LiftMm || Calibration.ThicknessMm != ThicknessMm))
            throw new InvalidDataException("标定层的垫高或板厚与文件记录冲突，请核对图案面高度。");
        // PlanarFieldFit fixes translation at the image centre and the central
        // X tangent along positive X. Do not blend maps in different frames.
        if (Calibration.Field is {} field && field.Coefficients[PlanarField.N] != 0)
            throw new InvalidDataException("全视野坐标方向与标定规范不一致，请重新标定。");
    }
}

internal sealed record HeightCalibration(string Format, HeightLayer[] Layers)
{
    internal const string Version = "ES-Vision.DotGrid.Height/1";
    [JsonIgnore] public double MinHeightMm => Layers[0].HeightMm;
    [JsonIgnore] public double MaxHeightMm => Layers[^1].HeightMm;

    public static HeightCalibration Create(IEnumerable<HeightLayer> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        var result = new HeightCalibration(Version, layers.OrderBy(layer => layer?.HeightMm).ToArray());
        result.Check();
        return result;
    }

    // Account for round-off in sums such as 0.1 + 0.2 versus 0.3. This is
    // solely a floating-point comparison, not an allowance for extrapolation.
    private static bool SameHeight(double a, double b) =>
        Math.Abs(a - b) <= 2e-15 * Math.Max(Math.Abs(a), Math.Abs(b));

    internal void Check()
    {
        if (Format != Version || Layers is not { Length: >= 2 } || Layers.Any(layer => layer == null))
            throw new InvalidDataException("多高度标定至少需要两个不同的实拍高度。");
        string source = null;
        for (int i = 0; i < Layers.Length; i++)
        {
            var layer = Layers[i];
            layer.Check();
            if (!string.IsNullOrWhiteSpace(layer.Calibration.CameraSource))
            {
                source ??= layer.Calibration.CameraSource;
                if (source != layer.Calibration.CameraSource)
                    throw new InvalidDataException("多高度文件的相机来源不一致，请使用同一相机采集。");
            }
            if (i == 0) continue;
            var last = Layers[i-1];
            if (layer.HeightMm < last.HeightMm || SameHeight(layer.HeightMm, last.HeightMm))
                throw new InvalidDataException("图案面高度重复或顺序错误，请检查垫高和标定板厚度。");
            var a = last.Calibration;
            var b = layer.Calibration;
            if (a.Width != b.Width || a.Height != b.Height)
                throw new InvalidDataException("各高度必须使用相同相机和图像分辨率。");
            if (a.Format != b.Format)
                throw new InvalidDataException("多高度标定不能混用单图比例与全视野标定。");
            if (a.Columns != b.Columns || a.Rows != b.Rows || a.SpacingMm != b.SpacingMm || a.DiameterMm != b.DiameterMm)
                throw new InvalidDataException("各高度的圆点阵列规格、圆心距和直径必须相同。");
            if (a.Field != null) CommonArea(a.Field, b.Field);
        }
    }

    public LengthCalibration At(double heightMm, out HeightLayer lower, out HeightLayer upper)
    {
        if (!double.IsFinite(heightMm) || heightMm < 0)
            throw new ArgumentException("产品被测面高度必须是非负有限数。");
        for (int i = 0; i < Layers.Length; i++)
        {
            if (SameHeight(heightMm, Layers[i].HeightMm))
            {
                lower = upper = Layers[i];
                return lower.Calibration;
            }
            if (heightMm > Layers[i].HeightMm) continue;
            if (i == 0) break;
            lower = Layers[i-1];
            upper = Layers[i];
            return Interpolate(lower.Calibration, upper.Calibration,
                (heightMm - lower.HeightMm) / (upper.HeightMm - lower.HeightMm));
        }
        throw new ArgumentOutOfRangeException(nameof(heightMm),
            $"产品被测面高度 {heightMm:G12} mm 超出标定范围 {MinHeightMm:G12} 至 {MaxHeightMm:G12} mm，请补拍对应高度，禁止高度外推。");
    }

    private static Point2f[] CommonArea(PlanarField a, PlanarField b)
    {
        var first = a.Boundary();
        if (a.Hull.SequenceEqual(b.Hull)) return first;
        var second = b.Boundary();
        var area = Cv2.IntersectConvexConvex(first, second, out Point2f[] overlap, true);
        if (!(area > 0) || overlap is not { Length: >= 3 } ||
            overlap.Any(p => !float.IsFinite(p.X) || !float.IsFinite(p.Y)))
            throw new InvalidDataException("相邻高度的标定区域无有效交集，请在共同视野内重新采集。");
        // Coincident vertices and collinear edges can be repeated by clipping.
        var hull = Cv2.ConvexHull(overlap);
        if (hull.Length < 3 || !(Cv2.ContourArea(hull) > 0))
            throw new InvalidDataException("相邻高度缺少有效共同覆盖区。");
        return hull;
    }

    private static LengthCalibration Interpolate(LengthCalibration a, LengthCalibration b, double t)
    {
        double Lerp(double x, double y) => x + (y - x) * t;
        // Interpolate physical distances at a fixed pixel, not pixels per mm.
        double Pitch(double x, double y) => a.SpacingMm / Lerp(a.SpacingMm / x, a.SpacingMm / y);
        double scale = Lerp(a.Scale, b.Scale);
        double colPitch = Pitch(a.ColumnPitchPx, b.ColumnPitchPx);
        double rowPitch = Pitch(a.RowPitchPx, b.RowPitchPx);
        PlanarField field = null;
        if (a.Field is {} f && b.Field is {} g)
        {
            // Both maps use the same normalized sensor coordinates. Linear
            // interpolation of their coefficients interpolates every mapped
            // point, including the height-dependent spatial distortion.
            var coefficients = f.Coefficients.Zip(g.Coefficients, Lerp).ToArray();
            double sx = 2 * coefficients[0] / a.Width;
            double sy = 2 * coefficients[PlanarField.N + 1] / a.Height;
            scale = Math.Sqrt(sx * sy);
            colPitch = a.SpacingMm / sx;
            rowPitch = a.SpacingMm / sy;
            var hull = CommonArea(f, g);
            double coverage = 100 * Cv2.ContourArea(hull) / a.Width / a.Height;
            var errors = f.ZoneErrorsMm.Zip(g.ZoneErrorsMm, Math.Max).ToArray();
            field = new PlanarField(coefficients, hull.SelectMany(p => new[] { (double)p.X, p.Y }).ToArray(),
                Math.Max(f.PhotoCount, g.PhotoCount), errors.Max(), Math.Max(f.BeforeMaxMm, g.BeforeMaxMm),
                coverage, errors);
        }
        var result = a with
        {
            LiftMm = null, ThicknessMm = null, EffectiveDistanceMm = null, IsHeightInterpolation = true, Field = field,
            PitchPx = a.SpacingMm / scale, ColumnPitchPx = colPitch, RowPitchPx = rowPitch,
            RmsMm = Math.Max(a.RmsMm, b.RmsMm),
            MaxStepErrorMm = Math.Max(a.MaxStepErrorMm, b.MaxStepErrorMm),
            MaxLeaveOneOutMm = Math.Max(a.MaxLeaveOneOutMm, b.MaxLeaveOneOutMm)
        };
        result.Check();
        return result;
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        WriteIndented = true
    };

    public static HeightCalibration LoadAny(string file, out LengthCalibration single)
    {
        single = null;
        if (string.IsNullOrWhiteSpace(file) || !file.EndsWith(".escal", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择“2D生成标定文件”导出的 .escal 文件。");
        try
        {
            using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
            if (root.TryGetProperty("Format", out var format) && format.ValueKind == JsonValueKind.String &&
                format.GetString() == Version)
            {
                var profile = root.Deserialize<HeightCalibration>(Options);
                profile.Check();
                return profile;
            }
            if (root.TryGetProperty("Layers", out _))
                throw new InvalidDataException("多高度文件版本不兼容。");
            var data = root.Deserialize<LengthCalibration>(Options);
            data.Check();
            single = data;
            return null;
        }
        catch (JsonException e) { throw new InvalidDataException("标定文件内容不完整或版本不兼容。", e); }
    }

    public static HeightCalibration Load(string file) => LoadAny(file, out _) ??
        throw new InvalidDataException("这是单层标定文件，请选择多高度文件。");

    public void Save(string file)
    {
        Check();
        bool replace = File.Exists(file);
        if (replace && LoadAny(file, out _) == null)
            throw new InvalidOperationException("请将多高度标定另存为新文件，原单层文件已保留。");
        Write(file, this, replace);
    }

    internal static void Write<T>(string file, T data, bool replace)
    {
        if (string.IsNullOrWhiteSpace(file) || !file.EndsWith(".escal", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("导出标定文件请使用 .escal 扩展名。");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(data, Options));
            File.Move(temp, file, replace);
        }
        finally { File.Delete(temp); }
    }
}

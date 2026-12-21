using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

// A scalar length has no location or direction. Fit one similarity scale and
// measure its errors directly, without hiding perspective behind a homography.
internal sealed record LengthCalibration(string Format, int Width, int Height, int Columns, int Rows,
    double SpacingMm, double DiameterMm, double PitchPx, double ColumnPitchPx, double RowPitchPx,
    double RmsMm, double MaxLeaveOneOutMm, double MaxStepErrorMm)
{
    private const string Version = "ES-Vision.DotGrid.Length/1";
    internal const string FieldVersion = "ES-Vision.DotGrid.PlanarField/2";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PlanarField Field { get; init; }
    [JsonIgnore] public double Scale => SpacingMm / PitchPx;

    public static LengthCalibration Fit(Size size, int cols, int rows, double spacing, double diameter, Point2d[] points)
    {
        var center = new Point2d(points.Average(p => p.X), points.Average(p => p.Y));
        Point2d Grid(int i) => new(i % cols - (cols - 1) / 2d, i / cols - (rows - 1) / 2d);
        Point2d u = default, v = default;
        double xx = 0, yy = 0;
        for (int i = 0; i < points.Length; i++)
        {
            var g = Grid(i);
            u += (points[i] - center) * g.X;
            v += (points[i] - center) * g.Y;
            xx += g.X * g.X;
            yy += g.Y * g.Y;
        }
        // Allow either ordering of the rows returned by the detector.
        double sign = Math.Sign(u.X * v.Y - u.Y * v.X);
        if (sign == 0) throw new InvalidDataException("圆点阵列退化，请重新拍摄。");
        var xStep = new Point2d(u.X + sign * v.Y, u.Y - sign * v.X) * (1 / (xx + yy));
        var yStep = new Point2d(-sign * xStep.Y, sign * xStep.X);
        double pitch = xStep.DistanceTo(default);
        double scale = spacing / pitch;
        double squared = 0, worst = 0, stepError = 0;
        for (int i = 0; i < points.Length; i++)
        {
            var g = Grid(i);
            double residual = points[i].DistanceTo(center + xStep * g.X + yStep * g.Y) * scale;
            squared += residual * residual;
            // For this centered similarity fit the 2x2 diagonal leverage block is h*I.
            // PRESS gives the prediction error of refitting without this point.
            double h = 1d / points.Length + (g.X * g.X + g.Y * g.Y) / (xx + yy);
            worst = Math.Max(worst, residual / (1 - h));
            if (i % cols > 0) CheckStep(i - 1);
            if (i >= cols) CheckStep(i - cols);
            void CheckStep(int j) => stepError = Math.Max(stepError,
                Math.Abs(points[i].DistanceTo(points[j]) * scale - spacing));
        }
        return new(Version, size.Width, size.Height, cols, rows, spacing, diameter, pitch,
            u.DistanceTo(default) / xx, v.DistanceTo(default) / yy,
            Math.Sqrt(squared / points.Length), worst, stepError);
    }

    public void Check()
    {
        if (Format != (Field == null ? Version : FieldVersion) || Width <= 0 || Height <= 0 || Columns is < 2 or > 100 || Rows is < 2 or > 100 ||
            !(DiameterMm > 0 && DiameterMm < SpacingMm) || !(PitchPx > 0 && ColumnPitchPx > 0 && RowPitchPx > 0) ||
            !(Scale > 0 && double.IsFinite(Scale)) || !(RmsMm >= 0 && (Field != null || MaxLeaveOneOutMm >= RmsMm) && MaxStepErrorMm >= 0) ||
            !double.IsFinite(RmsMm + MaxLeaveOneOutMm + MaxStepErrorMm + RowPitchPx + ColumnPitchPx))
            throw new InvalidDataException("平面标定数据无效，请用“2D生成标定文件”重新生成。");
        Field?.Check(new Size(Width, Height), Scale);
    }

    public static LengthCalibration Load(string file)
    {
        if (string.IsNullOrWhiteSpace(file) || !file.EndsWith(".escal", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择“2D生成标定文件”导出的 .escal 文件。");
        try
        {
            using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var data = JsonSerializer.Deserialize<LengthCalibration>(stream,
                ReadOptions) ?? throw new InvalidDataException("标定文件为空。");
            data.Check();
            return data;
        }
        catch (JsonException e) { throw new InvalidDataException("标定文件内容不完整或版本不兼容。", e); }
    }

    private static readonly JsonSerializerOptions ReadOptions = new() { RespectRequiredConstructorParameters = true };

    public void Save(string file)
    {
        if (!file.EndsWith(".escal", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("导出标定文件请使用 .escal 扩展名。");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        if (File.Exists(file))
        {
            var previous = Load(file);
            if (previous.Format != Format) throw new InvalidOperationException("单图比例与全视野标定请分别保存，原文件已保留。");
            if (previous == this) return;
        }
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }
    }

    public void Publish(OpContext ctx)
    {
        ctx.Vars.Set("毫米每像素", Scale);
        ctx.Vars.Set("圆心距像素", PitchPx);
        ctx.Vars.Set("拟合RMSmm", RmsMm);
        if (Field == null) ctx.Vars.Set("留点最大误差mm", MaxLeaveOneOutMm);
        else Field.Publish(ctx);
        ctx.Vars.Set("全视野标定", Field != null);
        ctx.Vars.Set("最大间距误差mm", MaxStepErrorMm);
    }

    public static double Number(ParamBag p, string key, double fallback)
    {
        if (!p.Has(key)) return fallback;
        if (!double.TryParse(Convert.ToString(p.Raw(key), CultureInfo.InvariantCulture), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value) || value < 0)
            throw new ArgumentException(Models.DriverCatalog.Translate(key, "2D Calib Trans") + " 必须是非负有限数值。");
        return value;
    }
}

internal sealed class ApplyLengthCalibrationOp : IInspectionOperator
{
    public string Driver => "2D Unit Conversion";
    public bool Run(OpContext ctx, ParamBag p)
    {
        p.Context ??= ctx;
        DetectionOverlay2D.Begin(ctx, Driver);
        var data = LengthCalibration.Load(ctx.ResolvePath(p.Str("File")));
        var image = ctx.Images.Get(p.Int("IM In"));
        if (image == null || image.Empty()) throw new ArgumentException("请选择测量图层，需核对标定分辨率。");
        if (image.Width != data.Width || image.Height != data.Height)
            throw new ArgumentException($"标定为 {data.Width}×{data.Height}，测量图为 {image.Width}×{image.Height}，请用相同相机和分辨率重新标定。");
        if (p.Str("Field Action") == "一键标定验证")
            return BoardVerification.Run(ctx, p, data, image);
        if (data.Field != null) return FieldMeasurement.Run(ctx, p, data, image);
        if (FieldMeasurement.IsRectified(image)) throw new ArgumentException("校正图请使用生成该图的全视野文件。");
        if (p.Str("Field Action", "单图比例换算") != "单图比例换算")
            throw new ArgumentException("当前文件只有单图比例，请先用九宫格多位置原图生成全视野标定文件。");
        if (!p.Has("Pixel Length")) throw new ArgumentException("请绑定上游测量结果或输入像素长度。");
        double pixels = LengthCalibration.Number(p, "Pixel Length", 0);
        double length = pixels * data.Scale;
        if (!double.IsFinite(length)) throw new ArgumentException("换算长度超出范围。");
        data.Publish(ctx);
        ctx.Vars.Set("像素长度", pixels);
        ctx.Vars.Set("实际长度mm", length);
        ctx.OperationSummary = $"{pixels:0.####} px × {data.Scale:G9} mm/px = {length:0.######} mm";
        ctx.Vars.Set("Message", ctx.OperationSummary);
        return true;
    }
}

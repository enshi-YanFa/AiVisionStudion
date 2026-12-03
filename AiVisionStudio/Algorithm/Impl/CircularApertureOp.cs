using System.IO;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

internal sealed record ApertureMeasurement(CircularStep Step, bool Known, bool IsOpen, Point2d Center,
    double Radius, double CenterCoverage, double BandHeight);

/// <summary>Inspect the valid returns inside a circle and locate a circular opening relative to the surrounding material band.</summary>
internal sealed record ApertureSearch(double MinimumRadius = .7, double MaximumRadius = 1.85, double MaximumOffset = .65,
    double MinimumMaterialCoverage = .55, bool AllowPartial = true, double BandStart = 2.05, double BandEnd = 2.45,
    double CoreRadius = 1, double HeightTolerance = .35, double MinimumStepDepth = .45, int RayCount = 144,
    bool PreferSolidCenter = false)
{
    public static ApertureSearch From(ParamBag p) => new(p.Dbl("Minimum Radius", .7), p.Dbl("Maximum Radius", 1.85),
        p.Dbl("Maximum Offset", .65), p.Dbl("Minimum Material Coverage", .55), p.Bool("Allow Partial", true),
        p.Dbl("Band Start", 2.05), p.Dbl("Band End", 2.45), p.Dbl("Core Radius", 1),
        p.Dbl("Height Tolerance", .35), p.Dbl("Minimum Step Depth", .45), p.Int("Ray Count", 144),
        p.Bool("Prefer Solid Center", false));

    public ApertureMeasurement MeasureUnique(XyHeightGrid grid, IEnumerable<CircularStep> candidates, CancellationToken token)
    {
        if (!(MinimumRadius > 0 && MaximumRadius >= MinimumRadius && MaximumOffset >= 0 &&
              MinimumMaterialCoverage > 0 && MinimumMaterialCoverage <= 1 && CoreRadius > 0 &&
              BandStart > CoreRadius && BandEnd > BandStart && HeightTolerance > 0 && MinimumStepDepth > 0) ||
            !double.IsFinite(MaximumRadius + MaximumOffset + BandEnd + MinimumStepDepth + HeightTolerance) ||
            RayCount is < 12 or > 4096 || BandEnd / grid.Pitch > Math.Max(grid.Width, grid.Height))
            throw new ArgumentException("孔径范围、中心范围、外侧采样带或覆盖率无效");
        ApertureMeasurement first = null;
        ApertureMeasurement solid = null;
        int count = 0;
        InvalidDataException rejection = null;
        foreach (var candidate in candidates)
        {
            ApertureMeasurement result;
            try { result = Inspect(grid, candidate, token); }
            catch (InvalidDataException error) when (AllowPartial)
            {
                rejection ??= error;
                continue;
            }
            first ??= result;
            count++;
            if (!PreferSolidCenter && count > 1)
                throw new InvalidDataException("存在多个符合设置的圆或高度方向，请限制每次测量的区域");
            if (PreferSolidCenter && result.Known && !result.IsOpen)
            {
                if (solid != null) throw new InvalidDataException("存在多个已确认的实心盖面，请限定测量区域");
                solid = result;
            }
        }
        if (solid != null) return solid;
        if (count > 1) throw new InvalidDataException("多个圆形特征中未确认唯一实心盖面，请限定测量区域");
        return first ?? throw (rejection ?? new InvalidDataException("没有符合设置的圆形特征"));
    }

    private ApertureMeasurement Inspect(XyHeightGrid grid, CircularStep step, CancellationToken token)
    {
        var core = new List<double>();
        var band = new List<double>();
        int expectedCore = 0, expectedBand = 0;
        int spread = (int)Math.Ceiling(BandEnd / grid.Pitch);
        for (int y = -spread; y <= spread; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = -spread; x <= spread; x++)
            {
                double r2 = ((double)x * x + (double)y * y) * grid.Pitch * grid.Pitch;
                double z = step.Sign * grid.Sample(step.Center + new Point2d(x * grid.Pitch, y * grid.Pitch));
                if (r2 <= CoreRadius * CoreRadius)
                {
                    expectedCore++;
                    if (double.IsFinite(z)) core.Add(z);
                }
                if (r2 >= BandStart * BandStart && r2 <= BandEnd * BandEnd)
                {
                    expectedBand++;
                    if (double.IsFinite(z)) band.Add(z);
                }
            }
        }
        if (expectedBand == 0 || band.Count < expectedBand * MinimumMaterialCoverage)
            throw new InvalidDataException("圆周材料采样带内有效点不足");
        double coverage = (double)core.Count / expectedCore;
        double bandHeight = XyHeightGrid.Quantile(band, .5);
        ApertureMeasurement Result(bool known, bool open, Point2d center = default, double radius = 0) =>
            new(step, known, open, center, radius, coverage, step.Sign * bandHeight);

        if (coverage >= .92 && Math.Abs(XyHeightGrid.Quantile(core, .5)) < HeightTolerance && bandHeight > -MinimumStepDepth)
            return Result(true, false);
        if (bandHeight > -MinimumStepDepth || core.Count(z => z >= bandHeight - HeightTolerance) > expectedCore * .15)
        {
            if (AllowPartial && bandHeight <= -MinimumStepDepth) return Result(false, false);
            throw new InvalidDataException("中心覆盖或外侧高度不足以可靠区分孔与漏扫");
        }

        // Probe from the opening towards two consecutive material returns and refine the fitted center.
        var directions = StepSearch.Rays(RayCount);
        var center = step.Center;
        double radius = 0;
        double scale = MaximumRadius / 1.85;
        double searchEnd = Math.Min(2.4 * scale, double.Hypot(grid.Width, grid.Height) * grid.Pitch);
        for (int iteration = 0; iteration < 3; iteration++)
        {
            var boundary = new List<Point2d>();
            foreach (var ray in directions)
            {
                token.ThrowIfCancellationRequested();
                for (double r = .45 * (MinimumRadius / .7); r < searchEnd; r += grid.Pitch / 2)
                {
                    if (!(step.Sign * grid.Sample(center + ray * r) >= bandHeight - HeightTolerance &&
                          step.Sign * grid.Sample(center + ray * (r + .10 * scale)) >= bandHeight - HeightTolerance)) continue;
                    boundary.Add(center + ray * (r - .25 * grid.Pitch));
                    break;
                }
            }
            if (boundary.Count < RayCount * (AllowPartial ? .65 : .90))
            {
                if (AllowPartial) return Result(false, false);
                throw new InvalidDataException("中心缺点区没有形成完整孔缘");
            }
            (center, radius) = ProfileMath.FitCircle(boundary);
            double deviation = XyHeightGrid.Quantile(boundary.Select(q => Math.Abs(q.DistanceTo(center) - radius)), .95);
            if (!double.IsFinite(radius) || radius < MinimumRadius || radius > MaximumRadius ||
                center.DistanceTo(step.Center) > MaximumOffset || deviation > .16 * scale)
            {
                if (AllowPartial) return Result(false, false);
                throw new InvalidDataException("中心缺点区的轮廓超出孔径、偏心或圆度要求");
            }
        }
        return Result(true, true, center, radius);
    }
}

internal sealed class CircularApertureOp : IOperator
{
    public string Driver => "3D Circular Aperture";

    public bool Run(OpContext context, ParamBag p)
    {
        var grid = p.Input("Grid") as XyHeightGrid ?? throw new ArgumentException("请绑定校平后的 XY 高度栅格");
        double clearance = p.Dbl("Exclusion Margin", .18);
        if (!double.IsFinite(clearance) || clearance < 0) throw new ArgumentException("孔缘安全距离须大于等于零");
        object circles = p.Input("Circle");
        var candidates = (circles as IEnumerable<object> ?? new[] { circles }).Select(ReadCircle);
        var search = ApertureSearch.From(p);
        var result = search.MeasureUnique(grid, candidates, context.CancellationToken);
        var step = result.Step;
        context.Vars.Set("Center X", step.Center.X);
        context.Vars.Set("Center Y", step.Center.Y);
        context.Vars.Set("Radius", step.Radius);
        context.Vars.Set("Circle Coverage", step.Coverage);
        context.Vars.Set("Center Coverage", result.CenterCoverage);
        context.Vars.Set("Opening Known", result.Known);
        context.Vars.Set("Has Opening", result.IsOpen);
        context.Vars.Set("Center Status", !result.Known ? "中央盖面未确认" : result.IsOpen ? "中央无盖面" : "实心盖");
        context.Vars.Set("Opening X", result.Center.X);
        context.Vars.Set("Opening Y", result.Center.Y);
        context.Vars.Set("Opening Radius", result.Radius);
        context.Vars.Set("Has Observed Height", !result.Known);
        context.Vars.Set("Observed Height", result.BandHeight);
        // The unresolved case excludes the entire allowed aperture footprint including possible eccentricity.
        var exclusionCenter = result.IsOpen ? result.Center : step.Center;
        double exclusionRadius = result.IsOpen ? result.Radius + clearance :
            result.Known ? 0 : search.MaximumRadius + search.MaximumOffset;
        context.Vars.Set("Exclusion X", exclusionCenter.X);
        context.Vars.Set("Exclusion Y", exclusionCenter.Y);
        context.Vars.Set("Exclusion Radius", exclusionRadius);
        return true;
    }

    private static CircularStep ReadCircle(object value)
    {
        if (value is not IReadOnlyDictionary<string, object> circle || C3.Sub(circle, "Center") is not { } center)
            throw new ArgumentException("请绑定一个或多个含圆心和半径的三维圆");
        double x = C3.N(center, "X", double.NaN), y = C3.N(center, "Y", double.NaN), radius = C3.N(circle, "Radius", double.NaN),
            coverage = C3.N(circle, "Coverage", 1);
        string polarity = Convert.ToString(circle.GetValueOrDefault("Polarity") ?? "Recess");
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(radius) || radius <= 0 ||
            !double.IsFinite(coverage) || polarity is not ("Recess" or "Rise"))
            throw new ArgumentException("输入三维圆的圆心、半径或高度方向无效");
        return new(new(x, y), radius, coverage, polarity == "Recess" ? 1 : -1);
    }
}

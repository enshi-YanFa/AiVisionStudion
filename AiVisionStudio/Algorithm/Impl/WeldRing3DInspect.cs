using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>
/// 环形焊道 3D 检测（主判据）+ 2D 灰度辅助（焊黑）。
///
/// 3D 主判据：在点云的「极坐标焊道图」上逐角度量焊道峰值高度。
///   · 每条射线沿半径采样 Z，遇到无效点整条射线作废（不插值填补，缺测就是缺测）
///   · 两侧肩面（内/外 1/8）取中值，肩面有台阶或过粗 → 该角度只能复核，不判缺陷
///   · 焊道峰值高度 = 剖面最大值 − 两肩连线在该处的插值
///   · 峰值 ≥ WeldProminenceMm 记 PRESENT，否则 NO_PEAK
///   · 5 条射线一组：全无峰 → 缺焊；≥3 有峰 → 有焊
///   · 连续缺焊弧段 ≥ MinGapArcDeg 判缺口；整体覆盖率 < MinWeldCoverage 判漏焊
///
/// 2D 辅助：沿焊道脊线统计灰度，明显发黑的角度段记「疑似焊黑」，只做提示，不改 3D 结论。
///
/// 算法来源：参考 SealInspection（CSharp_TukeyPlane_TwoProfiles_PolarMultiRay_v2）的焊道连续性做法，
/// 简化为本平台的点云栅格结构。
/// </summary>
public static class WeldRing3DInspect
{
    public sealed class Options
    {
        public double ProminenceMm = 0.08;        // 焊道相对两肩的凸起高度
        public double ShoulderLevelMm = 0.15;     // 内外肩面高差超过它 → 结构复核
        public double ShoulderRoughnessMm = 0.08; // 肩面粗糙度上限
        public double MinGapArcDeg = 15;          // 最短缺口弧长
        public double MinWeldCoverage = 0.85;     // 焊道覆盖率下限（0~1）
        public double InnerFactor = 0.82;         // 环带内边界（相对检测圆半径，要框进两侧肩面）
        public double OuterFactor = 1.22;         // 环带外边界
        public bool UseFixedCircle = false;       // 固定工位：用标定圆心/半径（mm）
        public double FixedCx, FixedCy, FixedR;
        public bool UseFixedAnnulus = false;      // 直接给内外半径（焊道配方 ROI）
        public double FixedInner, FixedOuter;
        public double MinValidRayFraction = 0.80; // 整条射线有效点占比下限（结构光常有小缺口）
        public int MaxGapFillSamples = 4;         // 射线内 ≤N 个连续缺测点用线性插值补上
        public double MinObservedPercent = 65;
        public bool RefineCenter;
        public bool AutoFlipRoi;
    }

    public sealed record Arc(double FromDeg, double ToDeg)
    {
        public double Span => Math.Abs(ToDeg - FromDeg) >= 359.999 ? 360 : (ToDeg - FromDeg + 360) % 360;
        public override string ToString() => $"{FromDeg:0.#}°~{ToDeg:0.#}°（{Span:0.#}°）";
    }

    public sealed class Result
    {
        public bool Ok;
        public string State = "REVIEW";   // OK / NG / REVIEW（数据不足以下结论）
        public double Cx, Cy, Radius;         // mm
        public double InnerRadius, OuterRadius;
        public double ObservedPercent;   // 有效可测量角占比
        public double CoveragePercent;   // 有焊道角占比（相对可测量）
        public double MedianProminence = double.NaN;
        public double MissingPercent;          // 缺测角占比（点云没扫到）
        public int StructureReviewSectors;
        public int RayPresent, RayNoPeak, RayReview, RayUnknown;   // 射线级诊断计数
        public List<Arc> Gaps = new();
        public List<Arc> DarkArcs = new();     // 2D 灰度可疑发黑段（辅助）
        public double DarkPercent;
        public string Message = "";
        public string[] RayStates = [];
        public double[] RayProminences = [];
        public double[] RayValidFractions = [];
        public Point3d?[][] SurfaceRings = [];
    }

    // ─────────────────────────── 主入口 ───────────────────────────

    public static Result Inspect(PointCloud cloud, Options options, out Mat overlay, System.Threading.CancellationToken cancellationToken = default)
    {
        options ??= new Options();
        overlay = null;
        var result = new Result();
        if (cloud?.OrderedGrid == null)
        {
            result.Message = "点云没有栅格结构（需 ECD/结构化 PLY）";
            return result;
        }

        int w = cloud.OrderedGrid.Width, h = cloud.OrderedGrid.Height;
        var z = new float[w * h];
        var gray = new byte[w * h];
        var valid = new bool[w * h];
        if (!WeldGridGeometry.TryRead(cloud, out var geometry, out var geometryError))
        { result.Message = geometryError; return result; }
        double dx = geometry.Dx, dy = geometry.Dy;
        for (int r = 0; r < h; r++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int c = 0; c < w; c++)
            {
                int idx = cloud.OrderedGrid.PointIndices[r * w + c];
                if (idx < 0 || !float.IsFinite(cloud.Z[idx])) { z[r * w + c] = float.NaN; continue; }
                z[r * w + c] = cloud.Z[idx];
                gray[r * w + c] = cloud.I.Count > idx && float.IsFinite(cloud.I[idx]) ? (byte)Math.Clamp(cloud.I[idx], 0, 255) : (byte)0;
                valid[r * w + c] = true;
            }
        }
        using var grayMat = new Mat(h, w, MatType.CV_8UC1);
        grayMat.SetArray(gray);

        // ① 定位焊道圆：优先用标定值，否则在灰度图上找最靠近画面中心的圆
        if (options.UseFixedCircle && options.FixedR > 0)
        {
            result.Cx = options.FixedCx - geometry.OriginX; result.Cy = options.FixedCy - geometry.OriginY; result.Radius = options.FixedR;
        }
        else if (!FindRing(grayMat, z, valid, w, h, dx, dy, options, out var cx, out var cy, out var radius))
        {
            result.Message = "找不到焊道圆";
            return result;
        }
        else
        {
            result.Cx = cx; result.Cy = cy; result.Radius = radius;
        }

        // 配方 ROI 的坐标约定可能和本平台相反（ECD 的 Y 轴有的厂商从上往下、有的从下往上），
        // 四种翻转组合都试一遍，取环带内有效点最多的那个
        if (options.UseFixedAnnulus && options.AutoFlipRoi)
        {
            double bestFraction = -1;
            foreach (var (fx, fy) in new[] { (false, false), (false, true), (true, false), (true, true) })
            {
                double localX = options.FixedCx - geometry.OriginX, localY = options.FixedCy - geometry.OriginY;
                double tx = fx ? (w - 1) * dx - localX : localX;
                double ty = fy ? (h - 1) * dy - localY : localY;
                int ok = 0, total = 0;
                for (int a = 0; a < 72; a++)
                {
                    double t = (a + 0.5) * Math.PI / 36.0;
                    for (int k = 0; k < 24; k++)
                    {
                        double rr = options.FixedInner + (options.FixedOuter - options.FixedInner) * k / 23.0;
                        total++;
                        if (TrySample(z, valid, w, h, dx, dy, tx + rr * Math.Cos(t), ty + rr * Math.Sin(t), out _)) ok++;
                    }
                }
                double fraction = (double)ok / total;
                if (fraction > bestFraction) { bestFraction = fraction; result.Cx = tx; result.Cy = ty; }
            }
            result.Radius = (options.FixedInner + options.FixedOuter) / 2;
        }

        // 配方给的圆心是它自己坐标系下的值，和本平台栅格原点可能不一致：
        // 用 Z 的径向梯度在本图里重新找一圈（半径先验来自配方），把圆心对齐到真实环上
        if ((!options.UseFixedCircle || options.RefineCenter) && RefineCenterByZ(z, valid, w, h, dx, dy, result.Cx, result.Cy, result.Radius, out var rcx, out var rcy))
        {
            result.Cx = rcx; result.Cy = rcy;
        }

        result.InnerRadius = options.UseFixedAnnulus ? options.FixedInner : result.Radius * options.InnerFactor;
        result.OuterRadius = options.UseFixedAnnulus ? options.FixedOuter : result.Radius * options.OuterFactor;
        if (options.UseFixedAnnulus) result.Radius = (result.InnerRadius + result.OuterRadius) / 2;
        if (result.InnerRadius <= 0 || result.OuterRadius <= result.InnerRadius)
        {
            result.Message = "环带半径无效";
            return result;
        }

        // ①b 鲁棒平面校正：掉掉倾角和弧面趋势，肩面才能对齐
        FlattenPlane(z, valid, w, h, dx, dy, result.Cx, result.Cy, result.InnerRadius, result.OuterRadius, out double planeTilt);

        // ② 极坐标逐角度量焊道峰值
        const int angles = 360;
        int radial = Math.Clamp((int)Math.Ceiling((result.OuterRadius - result.InnerRadius) / Math.Min(dx, dy)) + 1, 9, 4096);
        var states = new string[angles];
        var prominence = new double[angles];
        useDoubleNaN(prominence);
        var validFraction = new double[angles];
        int shoulder = Math.Clamp(radial / 8, 3, 10);

        var profile = new double[radial];
        for (int a = 0; a < angles; a++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double t = (a + 0.5) * Math.PI / 180.0;
            int ok = 0;
            for (int k = 0; k < radial; k++)
            {
                double rr = result.InnerRadius + (result.OuterRadius - result.InnerRadius) * k / (radial - 1);
                double x = result.Cx + rr * Math.Cos(t);
                double y = result.Cy + rr * Math.Sin(t);
                if (TrySample(z, valid, w, h, dx, dy, x, y, out double v)) { profile[k] = v; ok++; }
                else profile[k] = double.NaN;
            }
            // 小缺口（≤MaxGapFillSamples 个连续缺测）用两端线性插值补上，大缺口仍算缺测
            ok = FillSmallGaps(profile, options.MaxGapFillSamples);
            validFraction[a] = (double)ok / radial;
            states[a] = "UNKNOWN";
            if (validFraction[a] < options.MinValidRayFraction) continue;

            Smooth1(profile);
            var left = profile.Take(shoulder).ToArray();
            var right = profile.Skip(radial - shoulder).ToArray();
            double zl = Median(left), zr = Median(right);
            if (Math.Abs(zr - zl) > options.ShoulderLevelMm ||
                left.Max() - left.Min() > options.ShoulderRoughnessMm ||
                right.Max() - right.Min() > options.ShoulderRoughnessMm)
            {
                states[a] = "STRUCTURE_REVIEW";
                continue;
            }
            double leftPos = (shoulder - 1) / 2.0, rightPos = radial - 1 - leftPos;
            double peak = double.NegativeInfinity;
            for (int k = shoulder; k < radial - shoulder; k++)
            {
                double baseline = zl + (zr - zl) * (k - leftPos) / Math.Max(1e-9, rightPos - leftPos);
                peak = Math.Max(peak, profile[k] - baseline);
            }
            prominence[a] = peak;
            states[a] = peak >= options.ProminenceMm ? "PRESENT" : "NO_PEAK";
        }

        // ③ 5 条射线一组
        const int raysPerSector = 5;
        var sectorState = new List<string>();
        for (int a = 0; a < angles; a += raysPerSector)
        {
            int present = 0, absent = 0, unknown = 0, review = 0;
            for (int k = 0; k < raysPerSector; k++)
            {
                switch (states[a + k])
                {
                    case "PRESENT": present++; break;
                    case "NO_PEAK": absent++; break;
                    case "STRUCTURE_REVIEW": review++; break;
                    default: unknown++; break;
                }
            }
            sectorState.Add(absent == raysPerSector ? "NO_PEAK"
                : present >= 3 ? "PRESENT"
                : review == raysPerSector ? "STRUCTURE_REVIEW" : "UNKNOWN");
        }
        result.StructureReviewSectors = sectorState.Count(s => s == "STRUCTURE_REVIEW");
        result.RayPresent = states.Count(s => s == "PRESENT");
        result.RayNoPeak = states.Count(s => s == "NO_PEAK");
        result.RayReview = states.Count(s => s == "STRUCTURE_REVIEW");
        result.RayUnknown = states.Count(s => s == "UNKNOWN");
        int sectors = sectorState.Count;
        int observed = sectorState.Count(s => s is "PRESENT" or "NO_PEAK");
        int covered = sectorState.Count(s => s == "PRESENT");
        result.ObservedPercent = 100.0 * observed / sectors;
        result.CoveragePercent = observed > 0 ? 100.0 * covered / observed : 0;
        result.MissingPercent = 100.0 - result.ObservedPercent;

        var peaks = prominence.Where(p => !double.IsNaN(p)).ToArray();
        result.MedianProminence = peaks.Length > 0 ? MedianValue(peaks) : double.NaN;

        result.Gaps = FindArcs(sectorState, 360.0 / sectors, options.MinGapArcDeg);

        // ④ 2D 辅助：沿焊道脊线的灰度，明显偏低的角度段记「疑似焊黑」
        var ridge = new double[angles];
        for (int a = 0; a < angles; a++)
        {
            double t = (a + 0.5) * Math.PI / 180.0;
            double best = double.NaN, bestZ = double.NegativeInfinity;
            for (int k = 0; k < radial; k++)
            {
                double rr = result.InnerRadius + (result.OuterRadius - result.InnerRadius) * k / (radial - 1);
                if (!TrySampleGray(gray, valid, w, h, dx, dy, result.Cx + rr * Math.Cos(t), result.Cy + rr * Math.Sin(t), out double g)) continue;
                if (!TrySample(z, valid, w, h, dx, dy, result.Cx + rr * Math.Cos(t), result.Cy + rr * Math.Sin(t), out double zz)) continue;
                if (double.IsNaN(zz)) continue;
                if (zz > bestZ) { bestZ = zz; best = g; }
            }
            ridge[a] = best;
        }
        var darkMask = new bool[angles];
        var ridgeValid = ridge.Where(v => !double.IsNaN(v)).ToArray();
        if (ridgeValid.Length > angles / 2)
        {
            double med = MedianValue(ridgeValid);
            for (int a = 0; a < angles; a++)
                darkMask[a] = !double.IsNaN(ridge[a]) && ridge[a] < med * 0.55;
            result.DarkArcs = FindArcsFromMask(darkMask, 360.0 / angles, Math.Max(options.MinGapArcDeg, 20));
            result.DarkPercent = 100.0 * result.DarkArcs.Sum(x => x.Span) / 360.0;
        }

        // ⑤ 结论：3D 为主，2D 只提示
        bool gapNg = result.Gaps.Count > 0;
        bool coverageNg = result.ObservedPercent >= options.MinObservedPercent && result.CoveragePercent / 100.0 < options.MinWeldCoverage;
        // 可测角度太少（结构不是焊道、扫描缺测）→ REVIEW，不给 OK/NG 结论
        result.State = result.ObservedPercent < options.MinObservedPercent ? "REVIEW" : (!gapNg && !coverageNg ? "OK" : "NG");
        // 整圈都量不到焊道凸起 → 环带里根本不是焊道（或扫描缺失），不是"局部漏焊"，只能 REVIEW；
        // 否则非焊道结构会被判成 NG，产线上就是误杀。
        bool noBeadAnywhere = result.CoveragePercent < 20 && !(result.MedianProminence > 0.02);
        if (noBeadAnywhere && result.State == "NG") result.State = "REVIEW";
        result.Ok = result.State == "OK";
        var parts = new List<string>
        {
            result.State == "REVIEW" ? $"可测角不足 {options.MinObservedPercent:0.#}%，本次不下 OK/NG 结论（REVIEW）" : "",
            noBeadAnywhere ? "整圈均无焊道凸起（<0.02mm），疑似非焊道结构或扫描缺失" : "",
            $"焊道覆盖率 {result.CoveragePercent:0.0}%（可测 {result.ObservedPercent:0.0}%，缺测 {result.MissingPercent:0.0}%）",
            double.IsFinite(result.MedianProminence) ? $"焊道高度中值 {result.MedianProminence:0.000} mm" : "焊道高度未测得"
        };
        if (gapNg) parts.Add($"缺口 {result.Gaps.Count} 段：{string.Join("、", result.Gaps.Select(g => g.ToString()))}");
        if (coverageNg) parts.Add($"覆盖率低于 {options.MinWeldCoverage * 100:0}%");
        if (result.DarkArcs.Count > 0) parts.Add($"2D 疑似焊黑 {result.DarkPercent:0.0}%（辅助，不影响判定）");
        if (result.StructureReviewSectors > 0) parts.Add($"{result.StructureReviewSectors} 个扇区结构需复核");
        parts.Add($"射线分布 有焊{result.RayPresent}/无峰{result.RayNoPeak}/复核{result.RayReview}/缺测{result.RayUnknown}");
        result.Message = string.Join("；", parts.Where(p => !string.IsNullOrEmpty(p)));

        result.RayStates = states;
        result.RayProminences = prominence;
        result.RayValidFractions = validFraction;
        result.SurfaceRings = new[] { result.InnerRadius, result.Radius, result.OuterRadius }.Select(radius =>
            Enumerable.Range(0, angles).Select(a =>
            {
                double t = (a + .5) * Math.PI / 180;
                int col = (int)Math.Round((result.Cx + radius * Math.Cos(t)) / dx);
                int row = (int)Math.Round((result.Cy + radius * Math.Sin(t)) / dy);
                if (col < 0 || row < 0 || col >= w || row >= h) return (Point3d?)null;
                int index = cloud.OrderedGrid.PointIndices[row * w + col];
                return index < 0 || !float.IsFinite(cloud.Z[index]) ? null : (Point3d?)new Point3d(cloud.X[index], cloud.Y[index], cloud.Z[index]);
            }).ToArray()).ToArray();
        overlay = RenderOverlay(grayMat, result, options, dx, dy);
        result.Cx += geometry.OriginX;
        result.Cy += geometry.OriginY;
        return result;
    }

    private static void useDoubleNaN(double[] values)
    {
        for (int i = 0; i < values.Length; i++) values[i] = double.NaN;
    }

    // ─────────────────────────── 圆定位 ───────────────────────────

    /// <summary>
    /// 在灰度图上找焊道圆：候选圆按「环带内有效 3D 点占比 × 环带贴合度」打分，取最高分。
    /// 只按图像中心挑会把视野里的第二个工件选进来（本数据有双工位）。
    /// </summary>
    private static bool FindRing(Mat gray, float[] z, bool[] valid, int w, int h, double dx, double dy,
        Options options, out double cxMm, out double cyMm, out double radiusMm)
    {
        cxMm = cyMm = radiusMm = 0;
        const double scale = 4.0;
        using var small = new Mat();
        Cv2.Resize(gray, small, new Size(Math.Max(1, gray.Width / 4), Math.Max(1, gray.Height / 4)), 0, 0, InterpolationFlags.Area);
        using var blur = new Mat();
        Cv2.GaussianBlur(small, blur, new Size(5, 5), 1.5);
        var circles = Cv2.HoughCircles(blur, HoughModes.Gradient, 1.5, 60, 120, 40, 25, 220);
        if (circles.Length == 0) return false;

        double bestScore = -1;
        foreach (var circle in circles)
        {
            double cx = circle.Center.X * scale * dx;
            double cy = circle.Center.Y * scale * dy;
            double radius = circle.Radius * scale * (dx + dy) / 2;
            if (radius < 1) continue;
            double inner = radius * options.InnerFactor, outer = radius * options.OuterFactor;
            // 环带内 3D 有效点占比
            int ok = 0, total = 0;
            for (int a = 0; a < 72; a++)
            {
                double t = (a + 0.5) * Math.PI / 36.0;
                for (int k = 0; k < 24; k++)
                {
                    double rr = inner + (outer - inner) * k / 23.0;
                    total++;
                    if (TrySample(z, valid, w, h, dx, dy, cx + rr * Math.Cos(t), cy + rr * Math.Sin(t), out _)) ok++;
                }
            }
            double score = (double)ok / total;
            if (score > bestScore) { bestScore = score; cxMm = cx; cyMm = cy; radiusMm = radius; }
        }
        return bestScore > 0.5 && radiusMm > 1;
    }

    // ─────────────────────────── 采样 ───────────────────────────

    private static bool TrySample(float[] z, bool[] valid, int w, int h, double dx, double dy, double xMm, double yMm, out double value)
    {
        value = double.NaN;
        double fc = xMm / dx, fr = yMm / dy;
        int c0 = (int)Math.Floor(fc), r0 = (int)Math.Floor(fr);
        if (c0 < 0 || r0 < 0 || c0 >= w || r0 >= h) return false;
        value = z[r0 * w + c0];
        return valid[r0 * w + c0];
    }

    private static bool TrySampleGray(byte[] gray, bool[] valid, int w, int h, double dx, double dy, double xMm, double yMm, out double value)
    {
        value = double.NaN;
        double fc = xMm / dx, fr = yMm / dy;
        int c0 = (int)Math.Floor(fc), r0 = (int)Math.Floor(fr);
        if (c0 < 0 || r0 < 0 || c0 >= w || r0 >= h) return false;
        value = gray[r0 * w + c0];
        return valid[r0 * w + c0];
    }

    /// <summary>
    /// 用 Z 的径向梯度找环：360 条射线在 [0.6R,1.4R] 内找 |dZ/dr| 最强点，Kasa 圆拟合迭代 2 次。
    /// 配方 ROI 的坐标系和栅格原点未必一致，靠这一步把圆心拉回真实环心。
    /// </summary>
    private static bool RefineCenterByZ(float[] z, bool[] valid, int w, int h, double dx, double dy,
        double cx, double cy, double radiusPrior, out double outCx, out double outCy)
    {
        outCx = cx; outCy = cy;
        for (int pass = 0; pass < 2; pass++)
        {
            var px = new List<double>(); var py = new List<double>();
            for (int a = 0; a < 360; a++)
            {
                double t = (a + 0.5) * Math.PI / 180.0;
                double bestGrad = 0, bestR = 0;
                for (double rr = radiusPrior * 0.6; rr <= radiusPrior * 1.4; rr += Math.Min(dx, dy))
                {
                    double x0 = cx + rr * Math.Cos(t), y0 = cy + rr * Math.Sin(t);
                    double xin = cx + (rr - 2 * Math.Min(dx, dy)) * Math.Cos(t), yin = cy + (rr - 2 * Math.Min(dx, dy)) * Math.Sin(t);
                    double xout = cx + (rr + 2 * Math.Min(dx, dy)) * Math.Cos(t), yout = cy + (rr + 2 * Math.Min(dx, dy)) * Math.Sin(t);
                    if (!TrySample(z, valid, w, h, dx, dy, xin, yin, out double zi)) continue;
                    if (!TrySample(z, valid, w, h, dx, dy, xout, yout, out double zo)) continue;
                    double grad = Math.Abs(zo - zi);
                    if (grad > bestGrad) { bestGrad = grad; bestR = rr; }
                }
                if (bestGrad <= 0.005) continue;
                px.Add(cx + bestR * Math.Cos(t)); py.Add(cy + bestR * Math.Sin(t));
            }
            if (px.Count < 90) return pass > 0;
            if (!FitCircleKasa(px, py, out cx, out cy, out _)) return pass > 0;
        }
        outCx = cx; outCy = cy;
        return true;
    }

    private static bool FitCircleKasa(List<double> xs, List<double> ys, out double cx, out double cy, out double r)
    {
        cx = cy = r = 0;
        int n = xs.Count;
        if (n < 3) return false;
        double mx = xs.Average(), my = ys.Average();
        double suu = 0, svv = 0, suv = 0, suuu = 0, svvv = 0, suvv = 0, svuu = 0;
        for (int i = 0; i < n; i++)
        {
            double u = xs[i] - mx, v = ys[i] - my;
            suu += u * u; svv += v * v; suv += u * v;
            suuu += u * u * u; svvv += v * v * v; suvv += u * v * v; svuu += v * u * u;
        }
        double det = suu * svv - suv * suv;
        if (Math.Abs(det) < 1e-9) return false;
        double uc = (0.5 * (suuu + suvv) * svv - 0.5 * (svvv + svuu) * suv) / det;
        double vc = (0.5 * (svvv + svuu) * suu - 0.5 * (suuu + suvv) * suv) / det;
        cx = uc + mx; cy = vc + my;
        double sum = 0;
        for (int i = 0; i < n; i++) sum += Math.Sqrt((xs[i] - cx) * (xs[i] - cx) + (ys[i] - cy) * (ys[i] - cy));
        r = sum / n;
        return true;
    }

    /// <summary>
    /// 鲁棒平面校正：在环带内取有效点拟合 z=a·x+b·y+c，迭代剔除离群点后从 z 里减去。
    /// 工件有倾角时，内外肩面高差会超过门限，导致所有射线都被判"结构复核"。
    /// </summary>
    private static void FlattenPlane(float[] z, bool[] valid, int w, int h, double dx, double dy,
        double cx, double cy, double inner, double outer, out double tilt)
    {
        tilt = 0;
        var xs = new List<double>(); var ys = new List<double>(); var zs = new List<double>();
        int step = Math.Max(1, (int)(0.2 / Math.Min(dx, dy)));
        for (int r = 0; r < h; r += step)
        {
            for (int c = 0; c < w; c += step)
            {
                if (!valid[r * w + c]) continue;
                double x = c * dx, y = r * dy;
                double d = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                if (d < inner || d > outer) continue;
                xs.Add(x); ys.Add(y); zs.Add(z[r * w + c]);
            }
        }
        if (xs.Count < 50) return;

        double a = 0, b = 0, c0 = 0;
        var keep = Enumerable.Repeat(true, xs.Count).ToArray();
        for (int iter = 0; iter < 3; iter++)
        {
            double sx = 0, sy = 0, sz = 0, sxx = 0, syy = 0, sxy = 0, sxz = 0, syz = 0; int n = 0;
            for (int i = 0; i < xs.Count; i++)
            {
                if (!keep[i]) continue;
                double x = xs[i], y = ys[i], v = zs[i];
                n++; sx += x; sy += y; sz += v; sxx += x * x; syy += y * y; sxy += x * y; sxz += x * v; syz += y * v;
            }
            if (n < 20) return;
            // 解 3x3 正规方程
            double[,] m = { { sxx, sxy, sx }, { sxy, syy, sy }, { sx, sy, n } };
            double[] rhs = { sxz, syz, sz };
            if (!Solve3(m, rhs, out var coef)) return;
            a = coef[0]; b = coef[1]; c0 = coef[2];

            var resid = new double[xs.Count];
            for (int i = 0; i < xs.Count; i++) resid[i] = zs[i] - (a * xs[i] + b * ys[i] + c0);
            var sorted = resid.OrderBy(v => v).ToArray();
            double med = sorted[sorted.Length / 2];
            double mad = resid.Select(v => Math.Abs(v - med)).OrderBy(v => v).ElementAt(resid.Length / 2) * 1.4826 + 1e-6;
            for (int i = 0; i < xs.Count; i++) keep[i] = Math.Abs(resid[i] - med) < 3.0 * mad;
        }

        for (int r = 0; r < h; r++)
            for (int c = 0; c < w; c++)
                if (valid[r * w + c]) z[r * w + c] -= (float)(a * (c * dx) + b * (r * dy) + c0);
        tilt = Math.Sqrt(a * a + b * b);
    }

    private static bool Solve3(double[,] m, double[] v, out double[] solution)
    {
        int n = 3;
        var a = new double[n, n + 1];
        for (int i = 0; i < n; i++) { for (int j = 0; j < n; j++) a[i, j] = m[i, j]; a[i, n] = v[i]; }
        for (int col = 0; col < n; col++)
        {
            int pivot = col;
            for (int row = col + 1; row < n; row++) if (Math.Abs(a[row, col]) > Math.Abs(a[pivot, col])) pivot = row;
            if (Math.Abs(a[pivot, col]) < 1e-12) { solution = Array.Empty<double>(); return false; }
            if (pivot != col) for (int j = col; j <= n; j++) (a[col, j], a[pivot, j]) = (a[pivot, j], a[col, j]);
            for (int row = col + 1; row < n; row++)
            {
                double f = a[row, col] / a[col, col];
                if (f == 0) continue;
                for (int j = col; j <= n; j++) a[row, j] -= f * a[col, j];
            }
        }
        solution = new double[n];
        for (int row = n - 1; row >= 0; row--)
        {
            double sum = a[row, n];
            for (int j = row + 1; j < n; j++) sum -= a[row, j] * solution[j];
            solution[row] = sum / a[row, row];
        }
        return true;
    }

    /// <summary>把 ≤maxGap 个连续 NaN 用两端线性插值补上，返回补完后有效点个数。</summary>
    private static int FillSmallGaps(double[] values, int maxGap)
    {
        int n = values.Length;
        for (int i = 0; i < n; i++)
        {
            if (!double.IsNaN(values[i])) continue;
            int start = i;
            while (i < n && double.IsNaN(values[i])) i++;
            int end = i - 1;                       // 缺口 [start, end]
            int length = end - start + 1;
            if (start == 0 || end == n - 1 || length > maxGap) continue;
            double left = values[start - 1], right = values[end + 1];
            if (double.IsNaN(left) || double.IsNaN(right)) continue;
            for (int k = start; k <= end; k++)
                values[k] = left + (right - left) * (k - start + 1) / (length + 1);
        }
        return values.Count(v => !double.IsNaN(v));
    }

    private static void Smooth1(double[] values)
    {
        var copy = (double[])values.Clone();
        for (int i = 1; i < values.Length - 1; i++)
            if (!double.IsNaN(copy[i - 1]) && !double.IsNaN(copy[i]) && !double.IsNaN(copy[i + 1]))
                values[i] = (copy[i - 1] + 2 * copy[i] + copy[i + 1]) / 4.0;
    }

    // ─────────────────────────── 统计 ───────────────────────────

    private static double Median(double[] values)
    {
        var sorted = values.Where(v => !double.IsNaN(v)).OrderBy(v => v).ToArray();
        if (sorted.Length == 0) return 0;
        return sorted[sorted.Length / 2];
    }

    private static double MedianValue(double[] values) => values.Length == 0 ? 0 : values.OrderBy(v => v).ElementAt(values.Length / 2);

    private static List<Arc> FindArcs(List<string> sectorStates, double sectorDeg, double minSpanDeg)
    {
        var arcs = new List<Arc>();
        int n = sectorStates.Count;
        if (n == 0) return arcs;
        if (sectorStates.All(s => s == "NO_PEAK")) { arcs.Add(new Arc(0, 360)); return arcs; }
        for (int i = 0; i < n; i++)
        {
            if (sectorStates[i] != "NO_PEAK") continue;
            if (sectorStates[(i + n - 1) % n] == "NO_PEAK") continue;   // 段起点
            int count = 1;
            while (count < n && sectorStates[(i + count) % n] == "NO_PEAK") count++;
            double span = count * sectorDeg;
            if (span >= minSpanDeg)
                arcs.Add(new Arc(Math.Round(i * sectorDeg, 1), Math.Round(((i + count) % n) * sectorDeg, 1)));
        }
        return arcs;
    }

    private static List<Arc> FindArcsFromMask(bool[] mask, double binDeg, double minSpanDeg)
    {
        return FindArcs(mask.Select(v => v ? "NO_PEAK" : "PRESENT").ToList(), binDeg, minSpanDeg);
    }

    // ─────────────────────────── 出图 ───────────────────────────

    /// <summary>标注图：绿圈=检测环带，红弧=缺焊段，品红弧=2D 疑似焊黑，十字=圆心。</summary>
    public static Mat RenderOverlay(Mat gray, Result result, Options options, double dx, double dy)
    {
        var color = new Mat();
        Cv2.CvtColor(gray, color, ColorConversionCodes.GRAY2BGR);
        if (result.Radius <= 0) return color;
        var center = new Point((int)(result.Cx / dx), (int)(result.Cy / dy));
        // 栅格 XY 间距通常不等（0.005×0.015），圆在像素上就是椭圆，按各自轴长画
        Size Radius(double mm, double scale = 1.0) => new((int)(mm * scale / dx), (int)(mm * scale / dy));
        Cv2.Ellipse(color, center, Radius(result.Radius), 0, 0, 360, new Scalar(0, 255, 255), 2);
        Cv2.Ellipse(color, center, Radius(result.InnerRadius), 0, 0, 360, new Scalar(0, 200, 0), 2);
        Cv2.Ellipse(color, center, Radius(result.OuterRadius), 0, 0, 360, new Scalar(0, 200, 0), 2);
        Cv2.DrawMarker(color, center, new Scalar(0, 0, 255), MarkerTypes.Cross, 30, 2);

        foreach (var arc in result.Gaps)
            Cv2.Ellipse(color, center, Radius(result.Radius, 1.04), 0, arc.FromDeg, arc.FromDeg + arc.Span, new Scalar(0, 0, 255), 4);
        foreach (var arc in result.DarkArcs)
            Cv2.Ellipse(color, center, Radius(result.Radius, 0.96), 0, arc.FromDeg, arc.FromDeg + arc.Span, new Scalar(255, 0, 255), 3);

        string title = $"{result.State}  weld coverage {result.CoveragePercent:0.0}%  observed {result.ObservedPercent:0.0}%";
        Cv2.PutText(color, title, new Point(20, 40), HersheyFonts.HersheySimplex, 1.0,
            result.State == "REVIEW" ? new Scalar(0, 190, 255) : result.Ok ? new Scalar(0, 255, 0) : new Scalar(0, 0, 255), 2);
        int line = 75;
        foreach (var arc in result.Gaps)
        {
            Cv2.PutText(color, $"gap {arc.FromDeg:0.0}-{arc.ToDeg:0.0} deg", new Point(20, line), HersheyFonts.HersheySimplex, 0.8, new Scalar(0, 0, 255), 2);
            line += 30;
        }
        return color;
    }
}

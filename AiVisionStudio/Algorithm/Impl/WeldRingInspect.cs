using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>
/// 环形焊点检测（漏焊/缺焊、焊黑）。
///
/// 思路：工件上有一圈环形焊缝，围绕凸台。先在图上定位凸台圆心与半径，
/// 再把 r∈[k0,k1]·R 的环带展开成「角度 × 半径」条带；每个角度沿半径找焊珠最亮处
/// （跟着焊珠走，抵消同心度和轻微倾斜），统计焊珠对比度与亮度：
///   · 对比度显著偏低 → 焊珠缺失（漏焊 / 缺焊）
///   · 焊珠处亮度显著偏低 → 焊黑
/// 用中值 + MAD 做稳健阈值，连续超过最小角度宽度才判缺陷。
/// </summary>
public static class WeldRingInspect
{
    public const int AngleBins = 1440;          // 0.25°/bin
    private const int BandRows = 240;           // 半径方向采样数

    /// <summary>检测参数（算子面板可调，默认值即现场标定值）。</summary>
    public sealed class Options
    {
        public double BandInner = 1.00;         // 环带内边界（相对半径）
        public double BandOuter = 1.62;         // 环带外边界
        public int RidgeWindow = 25;            // 焊珠脊线窗口（半径方向像素）
        public double GapContrastRatio = 0.50;  // 对比度跌到基线 50% 以下 → 漏焊/缺焊
        public double GapBrightRatio = 0.62;    // 亮度跌到基线 62% 以下 → 焊黑
        public double GapBrightLow = 0.45;      // 漏焊判据的亮度下限（排除笔迹/阴影）
        public double GapBrightHigh = 1.25;     // 漏焊判据的亮度上限
        public double MinSegmentDeg = 12.0;     // 最短缺陷弧长（再短的多半是笔迹/反光）
        public double MinCoveragePercent = 95.0;// 覆盖率下限，低于它即使没成段也判 NG
    }

    public sealed record Segment(double FromDeg, double ToDeg)
    {
        public double Length => Math.Abs(ToDeg - FromDeg) >= 359.999 ? 360 : (ToDeg - FromDeg + 360) % 360;
        public override string ToString() => $"{FromDeg:0.#}°~{ToDeg:0.#}°（{Length:0.#}°）";
    }

    public sealed class Report
    {
        public string File = "";
        public bool Ok;
        public double CenterX, CenterY, Radius;
        public double CoveragePercent;          // 焊珠覆盖角度占比
        public double BlackPercent;             // 焊黑角度占比
        public double ContrastMedian;
        public double BrightnessMedian;
        public double BrightnessCv;             // 焊珠亮度离散度（%），反映焊接一致性
        public List<Segment> Gaps = new();
        public List<Segment> Blacks = new();
        public string Message = "";

        public string ToCsvRow() => string.Join("\t", new[]
        {
            Path.GetFileName(File), Ok ? "OK" : "NG",
            CenterX.ToString("0.0", CultureInfo.InvariantCulture),
            CenterY.ToString("0.0", CultureInfo.InvariantCulture),
            Radius.ToString("0.0", CultureInfo.InvariantCulture),
            CoveragePercent.ToString("0.0", CultureInfo.InvariantCulture),
            BlackPercent.ToString("0.0", CultureInfo.InvariantCulture),
            BrightnessCv.ToString("0.0", CultureInfo.InvariantCulture),
            string.Join(";", Gaps.Select(s => s.ToString())),
            string.Join(";", Blacks.Select(s => s.ToString())),
            Message
        });
    }

    public static Report Inspect(string path) => Inspect(path, null);

    /// <summary>检测一个文件；overlayDir 非空时输出标注图。</summary>
    public static Report Inspect(string path, string overlayDir)
    {
        using var gray = Cv2.ImRead(path, ImreadModes.Grayscale);
        if (gray.Empty()) return new Report { File = path, Message = "图像读取失败" };
        return Inspect(gray, new Options(), path, overlayDir);
    }

    /// <summary>检测一张已解码的灰度图（工程内算子走这个入口）。</summary>
    public static Report Inspect(Mat gray, Options options, string label, string overlayDir = null,
        Point2d? fixedCenter = null, double fixedRadius = 0)
    {
        options ??= new Options();
        var report = new Report { File = label ?? "" };
        if (gray == null || gray.Empty()) { report.Message = "图像读取失败"; return report; }

        double cx, cy, radius;
        if (fixedCenter.HasValue && fixedRadius > 0)
        {
            // 固定工位：直接用标定值，避免霍夫在光照变化时圈到别的环
            cx = fixedCenter.Value.X; cy = fixedCenter.Value.Y; radius = fixedRadius;
        }
        else if (!FindBossCircle(gray, out cx, out cy, out radius))
        {
            report.Message = "找不到凸台圆";
            return report;
        }
        report.CenterX = cx; report.CenterY = cy; report.Radius = radius;
        if (cx - radius * options.BandOuter < 0 || cy - radius * options.BandOuter < 0 ||
            cx + radius * options.BandOuter >= gray.Width || cy + radius * options.BandOuter >= gray.Height)
        {
            report.Radius = 0;
            report.Message = "检测环带超出图像，请调整圆心、半径或环带范围";
            return report;
        }

        using var band = Unwrap(gray, cx, cy, radius, options);
        if (band.Empty()) { report.Message = "环带展开失败"; return report; }

        int rows = band.Rows, cols = band.Cols;
        using var smooth = new Mat();
        // 沿半径（列方向）平滑，压掉高频噪声，保留焊珠的宏观起伏
        Cv2.GaussianBlur(band, smooth, new Size(1, 9), 0);

        // 1) 每个角度先找焊珠脊线位置（纹理最亮处），再用全图中值锁定一条共同脊线半径
        var ridge = new int[cols];
        var rowValues = new double[rows];
        for (int c = 0; c < cols; c++)
        {
            double max = double.MinValue; int argMax = 0;
            for (int r = 0; r < rows; r++)
            {
                double v = smooth.At<byte>(r, c);
                if (v > max) { max = v; argMax = r; }
            }
            ridge[c] = argMax;
        }
        int ridgeRow = (int)Median(ridge.Select(v => (double)v).ToArray());

        // 2) 在脊线 ±WinRows 的窗口内统计"焊珠亮度"和"焊珠对比度"（相对窗口自身中值）
        int win = Math.Max(3, options.RidgeWindow);
        var beadBright = new double[cols];
        var beadContrast = new double[cols];
        for (int c = 0; c < cols; c++)
        {
            int lo = Math.Max(0, ridgeRow - win), hi = Math.Min(rows - 1, ridgeRow + win);
            int n = hi - lo + 1;
            for (int r = lo; r <= hi; r++) rowValues[r - lo] = smooth.At<byte>(r, c);
            var sorted = rowValues.Take(n).OrderBy(v => v).ToArray();
            double median = sorted[n / 2];
            // 取最亮 30% 的均值当焊珠亮度，抗单点噪声
            int top = Math.Max(1, (int)(n * 0.3));
            double sum = 0; for (int i = n - top; i < n; i++) sum += sorted[i];
            beadBright[c] = sum / top;
            beadContrast[c] = beadBright[c] - median;
        }

        // 3) 用低频傅里叶模型拟合"这条焊缝本该有的样子"（光照不均属于低频，缺陷是局部的），
        //    只剔除"偏低"的离群点，避免缺陷把基线拽下来。
        var baseBright = FitBaseline(beadBright, 3, 3);
        var baseContrast = FitBaseline(beadContrast, 3, 3);
        var ratioBright = new double[cols];
        var ratioContrast = new double[cols];
        for (int c = 0; c < cols; c++)
        {
            ratioBright[c] = baseBright[c] > 1e-6 ? beadBright[c] / baseBright[c] : 1;
            ratioContrast[c] = baseContrast[c] > 1e-6 ? beadContrast[c] / baseContrast[c] : 1;
        }

        if (Environment.GetEnvironmentVariable("AIVS_WELD_DUMP") is string dumpMode && dumpMode != "0")
        {
            string bandPath = Path.Combine(Path.GetTempPath(), "weld_band_" + Path.GetFileNameWithoutExtension(report.File) + ".png");
            using var bandView = new Mat();
            Cv2.Normalize(band, bandView, 0, 255, NormTypes.MinMax, MatType.CV_8U);
            Cv2.ImWrite(bandPath, bandView);
        }
        if (Environment.GetEnvironmentVariable("AIVS_WELD_DUMP") == "1")
        {
            var dump = new List<string> { $"#ridgeRow={ridgeRow}", "angle	beadBright	beadContrast	baseB	baseC	ratioB	ratioC" };
            for (int c = 0; c < cols; c++)
                dump.Add($"{c * 360.0 / cols:0.00}	{beadBright[c]:0.00}	{beadContrast[c]:0.00}	{baseBright[c]:0.00}	{baseContrast[c]:0.00}	{ratioBright[c]:0.000}	{ratioContrast[c]:0.000}");
            File.WriteAllLines(Path.Combine(Path.GetTempPath(), "weld_dump_" + Path.GetFileNameWithoutExtension(report.File) + ".tsv"), dump);
        }

        // 4) 判据：
        //    漏焊 = 焊珠对比度塌（rc 低）但该处仍有金属（亮度接近正常，排除笔迹/阴影）
        //    焊黑 = 焊珠亮度整体塌到基线 62% 以下
        var gapMask = new bool[cols];
        var blackMask = new bool[cols];
        for (int c = 0; c < cols; c++)
        {
            gapMask[c] = ratioContrast[c] < options.GapContrastRatio && ratioBright[c] > options.GapBrightLow && ratioBright[c] < options.GapBrightHigh;
            blackMask[c] = !gapMask[c] && ratioBright[c] < options.GapBrightRatio;
        }

        report.Gaps = Segments(gapMask, cols, options.MinSegmentDeg);
        report.Blacks = Segments(blackMask, cols, options.MinSegmentDeg);
        // 只把"连续成段"的缺陷算进占比：单点噪声/笔迹反光不算缺陷
        double gapDeg = report.Gaps.Sum(s => s.Length);
        double blackDeg = report.Blacks.Sum(s => s.Length);
        report.CoveragePercent = 100.0 - gapDeg / 360.0 * 100.0;
        report.BlackPercent = blackDeg / 360.0 * 100.0;
        report.ContrastMedian = Median(beadContrast);
        report.BrightnessMedian = Median(beadBright);
        double mean = beadBright.Average();
        double sd = Math.Sqrt(beadBright.Select(v => (v - mean) * (v - mean)).Average());
        report.BrightnessCv = mean > 1e-6 ? sd / mean * 100 : 0;

        report.Ok = report.Gaps.Count == 0 && report.Blacks.Count == 0
                    && report.CoveragePercent >= options.MinCoveragePercent;
        report.Message = report.Ok ? "环形焊缝连续，未见焊黑" :
            $"漏焊 {report.Gaps.Count} 段，焊黑 {report.Blacks.Count} 段" +
            (report.CoveragePercent < options.MinCoveragePercent ? $"，覆盖率 {report.CoveragePercent:0.0}% 低于下限" : "");

        if (!string.IsNullOrEmpty(overlayDir))
            SaveOverlay(label, overlayDir, gray, report, options);
        return report;
    }

    // ───────────────────────── 几何 ─────────────────────────

    /// <summary>定位凸台：先小图霍夫圆，再按"径向梯度最强点"做鲁棒圆拟合精修。</summary>
    public static bool FindBossCircle(Mat gray, out double cx, out double cy, out double radius)
    {
        cx = cy = radius = 0;
        double scale = 4.0;
        using var small = new Mat();
        Cv2.Resize(gray, small, new Size(gray.Width / 4, gray.Height / 4), 0, 0, InterpolationFlags.Area);
        using var blur = new Mat();
        Cv2.GaussianBlur(small, blur, new Size(5, 5), 1.5);
        var circles = Cv2.HoughCircles(blur, HoughModes.Gradient, 1.5, 60, 120, 40, 40, 110);
        if (circles.Length == 0) return false;

        // 取最靠近画面中心的那个（工件就在视野中间）
        double mx = small.Width / 2.0, my = small.Height / 2.0;
        var best = circles.OrderBy(c => (c.Center.X - mx) * (c.Center.X - mx) + (c.Center.Y - my) * (c.Center.Y - my)).First();
        cx = best.Center.X * scale; cy = best.Center.Y * scale; radius = best.Radius * scale;

        for (int pass = 0; pass < 2; pass++)
        {
            var px = new List<double>(); var py = new List<double>();
            const int rays = 720;
            int r0 = (int)(radius * 0.85), r1 = (int)(radius * 1.15);
            for (int i = 0; i < rays; i++)
            {
                double t = i * 2 * Math.PI / rays;
                double cos = Math.Cos(t), sin = Math.Sin(t);
                double bestGrad = 0; int bestR = 0;
                for (int r = r0; r < r1; r++)
                {
                    int x = (int)(cx + cos * r), y = (int)(cy + sin * r);
                    if (x < 3 || y < 3 || x >= gray.Width - 3 || y >= gray.Height - 3) continue;
                    // 用 ±3px 的差代替求导，抗噪
                    double g = Math.Abs(gray.At<byte>(y, x + 3) - gray.At<byte>(y, x - 3))
                             + Math.Abs(gray.At<byte>(y + 3, x) - gray.At<byte>(y - 3, x));
                    if (g > bestGrad) { bestGrad = g; bestR = r; }
                }
                if (bestGrad <= 0) continue;
                px.Add(cx + cos * bestR); py.Add(cy + sin * bestR);
            }
            if (px.Count < 60) break;
            if (!FitCircle(px, py, out cx, out cy, out radius)) break;
        }
        return radius > 20;
    }

    /// <summary>代数最小二乘圆拟合（Kasa），带一轮离群剔除。</summary>
    private static bool FitCircle(List<double> xs, List<double> ys, out double cx, out double cy, out double r)
    {
        cx = cy = r = 0;
        bool keepAll = true;
        for (int round = 0; round < 2; round++)
        {
            int n = xs.Count;
            if (n < 3) return false;
            double sx = 0, sy = 0;
            for (int i = 0; i < n; i++) { sx += xs[i]; sy += ys[i]; }
            double mx = sx / n, my = sy / n;
            double suu = 0, svv = 0, suv = 0, suuu = 0, svvv = 0, suvv = 0, svuu = 0;
            for (int i = 0; i < n; i++)
            {
                double u = xs[i] - mx, v = ys[i] - my;
                suu += u * u; svv += v * v; suv += u * v;
                suuu += u * u * u; svvv += v * v * v; suvv += u * v * v; svuu += v * u * u;
            }
            double det2 = suu * svv - suv * suv;
            if (Math.Abs(det2) < 1e-9) return false;
            double uc = (0.5 * (suuu + suvv) * svv - 0.5 * (svvv + svuu) * suv) / det2;
            double vc = (0.5 * (svvv + svuu) * suu - 0.5 * (suuu + suvv) * suv) / det2;
            cx = uc + mx; cy = vc + my;
            double rr = 0;
            for (int i = 0; i < n; i++)
            {
                double dx = xs[i] - cx, dy = ys[i] - cy;
                rr += Math.Sqrt(dx * dx + dy * dy);
            }
            r = rr / n;

            if (!keepAll) break;
            // 剔除偏离 > 2.5 倍标准差的点
            var dev = new double[n];
            for (int i = 0; i < n; i++)
                dev[i] = Math.Abs(Math.Sqrt((xs[i] - cx) * (xs[i] - cx) + (ys[i] - cy) * (ys[i] - cy)) - r);
            double mean = dev.Average();
            double sd = Math.Sqrt(dev.Select(d => (d - mean) * (d - mean)).Average());
            double limit = Math.Max(3.0, 2.5 * sd);
            var kx = new List<double>(); var ky = new List<double>();
            for (int i = 0; i < n; i++) if (dev[i] <= limit) { kx.Add(xs[i]); ky.Add(ys[i]); }
            if (kx.Count < 60 || kx.Count == n) { keepAll = false; continue; }
            xs = kx; ys = ky;
        }
        return r > 20;
    }

    /// <summary>把环带展开成 (半径行 × 角度列)。</summary>
    public static Mat Unwrap(Mat gray, double cx, double cy, double radius, Options options)
    {
        var mapX = new Mat(BandRows, AngleBins, MatType.CV_32F);
        var mapY = new Mat(BandRows, AngleBins, MatType.CV_32F);
        for (int r = 0; r < BandRows; r++)
        {
            double rr = radius * (options.BandInner + (options.BandOuter - options.BandInner) * r / (BandRows - 1));
            for (int a = 0; a < AngleBins; a++)
            {
                double t = a * 2 * Math.PI / AngleBins;
                mapX.Set(r, a, (float)(cx + Math.Cos(t) * rr));
                mapY.Set(r, a, (float)(cy + Math.Sin(t) * rr));
            }
        }
        var band = new Mat();
        Cv2.Remap(gray, band, mapX, mapY, InterpolationFlags.Linear, BorderTypes.Replicate);
        return band;
    }

    // ───────────────────────── 判定 ─────────────────────────

    private static bool[] RobustLow(double[] values, double k)
    {
        var mask = new bool[values.Length];
        double med = Median(values);
        var dev = values.Select(v => Math.Abs(v - med)).ToArray();
        double mad = Median(dev) * 1.4826 + 1e-6;
        for (int i = 0; i < values.Length; i++)
            mask[i] = (values[i] - med) / mad <= -k;
        return mask;
    }

    private static List<Segment> Segments(bool[] mask, int bins, double minSegmentDeg)
    {
        var list = new List<Segment>();
        if (bins == 0) return list;
        if (mask.All(v => v)) return new() { new Segment(0, 360) };
        // Merge cyclic runs BEFORE applying the minimum arc length. Do not join unrelated final runs.
        for (int i = 0; i < bins; i++)
        {
            if (!mask[i] || mask[(i + bins - 1) % bins]) continue;
            int count = 1;
            while (count < bins && mask[(i + count) % bins]) count++;
            if (count * 360.0 / bins >= minSegmentDeg)
                list.Add(new Segment(i * 360.0 / bins, ((i + count) % bins) * 360.0 / bins));
        }
        return list;
    }

    private static double Deg(int bin, int bins) => Math.Round(bin * 360.0 / bins, 1);

    /// <summary>
    /// 低频傅里叶基线：用 1..harmonics 次谐波最小二乘拟合，迭代剔除"偏低"的离群点
    /// （缺陷只会让亮度/对比度变低，不会变高，所以只单向剔）。
    /// </summary>
    private static double[] FitBaseline(double[] values, int harmonics, int iterations)
    {
        int n = values.Length;
        var baseline = new double[n];
        Array.Copy(values, baseline, n);
        var keep = new bool[n];
        for (int i = 0; i < n; i++) keep[i] = true;

        int terms = 1 + 2 * harmonics;
        var basis = new double[n, terms];
        for (int i = 0; i < n; i++)
        {
            double t = 2 * Math.PI * i / n;
            basis[i, 0] = 1;
            for (int k = 1; k <= harmonics; k++)
            {
                basis[i, 2 * k - 1] = Math.Cos(k * t);
                basis[i, 2 * k] = Math.Sin(k * t);
            }
        }

        var normal = new double[terms, terms];
        var rhs = new double[terms];
        for (int iter = 0; iter < iterations; iter++)
        {
            Array.Clear(normal); Array.Clear(rhs);
            for (int i = 0; i < n; i++)
            {
                if (!keep[i]) continue;
                for (int a = 0; a < terms; a++)
                {
                    double ba = basis[i, a];
                    rhs[a] += ba * values[i];
                    for (int b = 0; b < terms; b++) normal[a, b] += ba * basis[i, b];
                }
            }
            if (!SolveLinear(normal, rhs, out var coef)) break;

            var residual = new double[n];
            for (int i = 0; i < n; i++)
            {
                double fit = 0;
                for (int a = 0; a < terms; a++) fit += coef[a] * basis[i, a];
                baseline[i] = fit;
                residual[i] = values[i] - fit;
            }
            var sortedResidual = residual.OrderBy(v => v).ToArray();
            double median = sortedResidual[n / 2];
            var dev = residual.Select(v => Math.Abs(v - median)).OrderBy(v => v).ToArray();
            double mad = dev[n / 2] * 1.4826 + 1e-6;
            for (int i = 0; i < n; i++) keep[i] = residual[i] > -2.0 * mad;
        }
        return baseline;
    }

    /// <summary>高斯消元解线性方程组（带部分主元）。</summary>
    private static bool SolveLinear(double[,] matrix, double[] vector, out double[] solution)
    {
        int n = vector.Length;
        var a = new double[n, n + 1];
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < n; j++) a[i, j] = matrix[i, j];
            a[i, n] = vector[i];
        }
        for (int col = 0; col < n; col++)
        {
            int pivot = col;
            for (int row = col + 1; row < n; row++)
                if (Math.Abs(a[row, col]) > Math.Abs(a[pivot, col])) pivot = row;
            if (Math.Abs(a[pivot, col]) < 1e-12) { solution = Array.Empty<double>(); return false; }
            if (pivot != col)
                for (int j = col; j <= n; j++) (a[col, j], a[pivot, j]) = (a[pivot, j], a[col, j]);
            for (int row = col + 1; row < n; row++)
            {
                double factor = a[row, col] / a[col, col];
                if (factor == 0) continue;
                for (int j = col; j <= n; j++) a[row, j] -= factor * a[col, j];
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

    private static double Median(double[] values)
    {
        var copy = values.OrderBy(v => v).ToArray();
        return copy.Length == 0 ? 0 : copy[copy.Length / 2];
    }

    // ───────────────────────── 出图 ─────────────────────────

    /// <summary>生成标注图（BGR）：绿圈=检测环带，红弧=漏焊，品红弧=焊黑。</summary>
    public static Mat RenderOverlay(Mat gray, Report report, Options options)
    {
        options ??= new Options();
        // 注意：这里不能用 using，返回的 Mat 归调用方（图像池）所有，using 会在 return 时把它释放掉
        var color = new Mat();
        Cv2.CvtColor(gray, color, ColorConversionCodes.GRAY2BGR);
        var center = new Point((int)report.CenterX, (int)report.CenterY);
        int r = (int)report.Radius;
        Cv2.Circle(color, center, r, new Scalar(0, 255, 255), 3);
        Cv2.Circle(color, center, (int)(r * options.BandInner), new Scalar(0, 200, 0), 2);
        Cv2.Circle(color, center, (int)(r * options.BandOuter), new Scalar(0, 200, 0), 2);
        Cv2.DrawMarker(color, center, new Scalar(0, 0, 255), MarkerTypes.Cross, 40, 3);

        foreach (var seg in report.Gaps)
            Cv2.Ellipse(color, center, new Size((int)(r * 1.3), (int)(r * 1.3)), 0, seg.FromDeg, seg.FromDeg + seg.Length,
                new Scalar(0, 0, 255), 10);
        foreach (var seg in report.Blacks)
            Cv2.Ellipse(color, center, new Size((int)(r * 1.2), (int)(r * 1.2)), 0, seg.FromDeg, seg.FromDeg + seg.Length,
                new Scalar(255, 0, 255), 10);

        // OpenCV 的 putText 不支持中文，标注图上只用 ASCII，中文结论写进变量/CSV
        string title = $"{(report.Ok ? "OK" : "NG")}  ring coverage {report.CoveragePercent:0.0}%  black {report.BlackPercent:0.0}%";
        Cv2.PutText(color, title, new Point(30, 70), HersheyFonts.HersheySimplex, 2.0,
            report.Ok ? new Scalar(0, 255, 0) : new Scalar(0, 0, 255), 4);
        int line = 140;
        foreach (var seg in report.Gaps)
        {
            Cv2.PutText(color, $"gap {seg.FromDeg:0.0}-{seg.ToDeg:0.0} deg", new Point(30, line), HersheyFonts.HersheySimplex, 1.4, new Scalar(0, 0, 255), 3);
            line += 55;
        }
        foreach (var seg in report.Blacks)
        {
            Cv2.PutText(color, $"black {seg.FromDeg:0.0}-{seg.ToDeg:0.0} deg", new Point(30, line), HersheyFonts.HersheySimplex, 1.4, new Scalar(255, 0, 255), 3);
            line += 55;
        }
        return color;
    }

    private static void SaveOverlay(string path, string dir, Mat gray, Report report, Options options)
    {
        try
        {
            Directory.CreateDirectory(dir);
            using var color = RenderOverlay(gray, report, options);
            Cv2.ImWrite(Path.Combine(dir, Path.GetFileNameWithoutExtension(path) + "_weld.png"), color);
        }
        catch (Exception error)
        {
            report.Message += "（出图失败：" + error.Message + "）";
        }
    }
}

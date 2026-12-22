using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

internal static partial class BoxSearch
{
    // Region boundaries are only starting estimates. Each candidate is re-measured on the
    // original pixels using signed radial profiles, including the inner edges of rings.
    private static List<PairFeature> CircleSeeds(Field image, Settings s, CancellationToken token)
    {
        using var small = image.Reduced(640, out double scale);
        int side = Math.Min(small.Width, small.Height);
        var candidates = new List<(PairFeature f, double quality)>();
        using var smoothed = new Mat();
        using var scaled = new Mat();
        using var mask = new Mat();
        var factorX = image.W / (double)small.Width;
        var factorY = image.H / (double)small.Height;
        foreach (var sigma in new[] { Math.Clamp(side * .022, 2, 14), Math.Clamp(side * .006, 1.2, 4.5), .7 }.Distinct())
        {
            token.ThrowIfCancellationRequested();
            Cv2.GaussianBlur(small, smoothed, new Size(0, 0), sigma);
            Cv2.MeanStdDev(smoothed, out var mean, out var std);
            if (std.Val0 < .08) continue;
            double gain = 40 / Math.Max(.5, std.Val0);
            smoothed.ConvertTo(scaled, MatType.CV_8UC1, gain, 128 - mean.Val0 * gain);
            double split = Cv2.Threshold(scaled, mask, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
            Collect(sigma);
            foreach (var value in new[] { Math.Max(1, split - 38), Math.Min(254, split + 38) })
            {
                if (value == split) continue;
                Cv2.Threshold(scaled, mask, value, 255, ThresholdTypes.Binary);
                Collect(sigma);
            }
            // One local threshold at the finest scale also covers unevenly lit arrays of holes.
            if (sigma == .7 && side >= 50)
            {
                Cv2.AdaptiveThreshold(scaled, mask, 255, AdaptiveThresholdTypes.MeanC, ThresholdTypes.Binary,
                    (side / 6) | 1, 8);
                Collect(sigma);
            }
        }

        void Collect(double sigma)
        {
            token.ThrowIfCancellationRequested();
            // A dark disk touching the crop after thresholding need not be a closed hole.
            // Look at both foregrounds and omit artificial perimeter points from the seed fit.
            Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
            Cv2.BitwiseNot(mask, mask);
            Cv2.FindContours(mask, out Point[][] inverted, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            foreach (var contour in contours.Concat(inverted))
            {
                if (contour.Length < 6) continue;
                var r = Cv2.BoundingRect(contour);
                if (r.Width < 5 || r.Height < 5) continue;
                if (Math.Abs(r.Width - r.Height) > .28 * Math.Max(r.Width, r.Height)) continue;
                double radius = (r.Width + r.Height) * scale * .25;
                if (radius < .75 * s.MinRadius || (s.MaxRadius > 0 && radius > 1.3 * s.MaxRadius)) continue;
                double ratio = Cv2.ContourArea(contour) / (r.Width * r.Height);
                if (ratio < .46 || ratio > .95) continue;
                var interior = r.X > 0 && r.Y > 0 && r.Right < small.Width && r.Bottom < small.Height ? contour :
                    contour.Where(p => p.X > 0 && p.Y > 0 && p.X < small.Width - 1 && p.Y < small.Height - 1).ToArray();
                if (interior.Length < 6) continue;
                var ellipse = Cv2.FitEllipse(interior);
                if (Math.Abs(ellipse.Size.Width - ellipse.Size.Height) > .24 * Math.Max(ellipse.Size.Width, ellipse.Size.Height)) continue;
                double rad = (ellipse.Size.Width + ellipse.Size.Height) * scale * .25;
                var center = new Point2d((ellipse.Center.X + .5) * factorX - .5, (ellipse.Center.Y + .5) * factorY - .5);
                if (!(rad > 2) || !InsideCircle(image, center, rad * .92)) continue;
                double quality = rad / (1 + Math.Abs(ellipse.Size.Width - ellipse.Size.Height) * scale / rad * 8
                    + Math.Abs(.785 - ratio) * 4 + sigma * scale * 3 / rad);
                candidates.Add((PairFeature.Circle(center, rad), quality));
            }
        }

        // Prioritise distinct locations before trying more scales at the same location.
        var kept = new List<PairFeature>();
        var alternate = new List<PairFeature>();
        int budget = Math.Max(28, 3 * s.Limit);
        foreach (var (f, _) in candidates.OrderByDescending(item => item.quality))
        {
            double tol = Math.Max(1.6, f.Radius * .021);
            if (kept.Any(q => q.A.DistanceTo(f.A) < tol && Math.Abs(q.Radius - f.Radius) < tol)) continue;
            if (kept.Any(q => q.A.DistanceTo(f.A) < 3 * tol && Math.Abs(q.Radius - f.Radius) < f.Radius * .3))
            {
                if (alternate.Count < budget && !alternate.Any(q => q.A.DistanceTo(f.A) < tol && Math.Abs(q.Radius - f.Radius) < tol))
                    alternate.Add(f);
            }
            else kept.Add(f);
            if (kept.Count >= budget) break;
        }
        kept.AddRange(alternate.Take(budget - kept.Count));
        return kept;
    }

    private static bool InsideCircle(Field image, Point2d c, double radius) =>
        c.X >= radius && c.Y >= radius && c.X + radius <= image.W - 1 && c.Y + radius <= image.H - 1;

    private static int RadialBand(double radius) => (int)Math.Clamp(Math.Ceiling(radius * .08), 2, 48);

    // A blurred or eccentric outline must not make the automatic tolerance arbitrarily large.
    private static int DriftLimit(double radius) => Math.Clamp((int)Math.Ceiling(radius * .035), 3, 32);

    private static IEnumerable<(int half, int offset, double change)> RadialScales(Field image, PairFeature seed, Settings s)
    {
        int band = RadialBand(seed.Radius);
        int maxHalf = s.Scale > 0 ? Math.Max(1, (int)Math.Round(s.Scale)) : (int)Math.Clamp(seed.Radius * .13, 2, 48);
        int count = Math.Clamp((int)(seed.Radius * 3), 32, 540);
        int span = band + maxHalf + maxHalf / 3;
        var profile = new double[2 * span + 1];
        var weights = new int[profile.Length];
        for (int i = 0; i < count; i++)
        {
            var n = Unit(i * 360.0 / count);
            for (int j = -span; j <= span; j++)
            {
                double r = seed.Radius + j;
                if (r <= 0) continue;
                var pos = seed.A + n * r;
                if (!image.Inside(pos)) continue;
                profile[j + span] += image.At(pos);
                weights[j + span]++;
            }
        }
        var sum = new double[profile.Length + 1];
        for (int j = 0; j < profile.Length; j++) sum[j + 1] = sum[j] + profile[j] / Math.Max(1, weights[j]);
        (int, int, double) rising = default, falling = default;
        double up = 0, down = 0;
        int[] scales = s.Scale > 0 ? [maxHalf] : [1, 2, 3, 5, 8, 12, 18, 27, 40];
        foreach (int half in scales)
        {
            if (half > maxHalf) break;
            int width = half + half / 3;
            for (int j = -band; j <= band; j++)
            {
                if (weights[span + j - width] < count * .65 || weights[span + j + width] < count * .65) continue;
                double diff = Response(sum, span + j, half, false);
                double strength = Math.Abs(diff) / Math.Sqrt(half) / (1 + .08 * j * j / (band * band));
                if (diff > 0 && strength > up) { up = strength; rising = (half, j, diff); }
                if (diff < 0 && strength > down) { down = strength; falling = (half, j, diff); }
            }
        }
        // A narrow ring can have both signs in one radial band. Keep both real peaks
        // so that direction, polarity and first/last ordering still select the right rim.
        if (up > 0 && up >= .1 * down) yield return rising;
        if (down > 0 && down >= .1 * up) yield return falling;
    }

    // A short true arc plus unrelated peaks in noise can resemble a second, offset
    // circle. Check the unshifted signal around the rim, before local maximisation.
    private static bool SupportedArcs(List<Hit> hits, int stations, double aligned, double coverage)
    {
        int sectors = Math.Clamp(stations / 8, 1, 12);
        int supported = hits.GroupBy(h => h.Station * sectors / stations)
            .Count(arc => arc.Average(h => h.Aligned) / aligned >= .3);
        return supported >= sectors * Math.Min(.8, coverage);
    }

    private static List<Match> Circles(Field image, Settings s, CancellationToken token, out string rejection)
    {
        var found = new List<Match>();
        var seeds = CircleSeeds(image, s, token);
        string fineFailure = null, firstFailure = null;
        bool hasScale = false;
        string ContrastHint() => $"请检查最小对比度（当前 {s.MinContrast:0.###}）和明暗变化";
        static string TooFew(int count, int stations, int minimum) =>
            $"有效点 {count}/{stations}，至少需 {minimum} 个。请检查取样半距和最小覆盖率";

        foreach (var seed in seeds)
        foreach (var sample in RadialScales(image, seed, s))
        {
            token.ThrowIfCancellationRequested();
            var (half, offset, change) = sample;
            hasScale = true;
            if (s.Polarity * s.RadialSign * change < 0) continue;
            var f = PairFeature.Circle(seed.A, seed.Radius + offset);
            int stations = Math.Min(s.Samples, (int)Math.Ceiling(2 * Math.PI * f.Radius));
            int minimum = Math.Max(7, (int)Math.Ceiling(stations * s.MinCoverage));
            int strip = (int)Math.Clamp(f.Radius * Math.PI / stations + half * .45, 1, Math.Min(32, Math.Max(1, f.Radius * .1)));
            int sign = Math.Sign(change);
            int band = (int)Math.Clamp(Math.Max(half * .8, seed.Radius * .034), 2, 48);
            var hits = Scan(image, s, f, half, band, sign, stations, strip, token, out _);
            // Coarse samples locate the rim. Only the final pass decides coverage.
            // The radius already includes the measured radial shift from the threshold contour.
            int initial = s.Scale == 0 ? Math.Min(minimum, Math.Max(7, stations / 2)) : minimum;
            var coarse = RobustFit(hits, true, initial, Math.Max(1.3, band));
            if (coarse == null)
            {
                // A high contrast floor can reject every station before a fit exists.
                if (hits.Count == 0 && s.MinContrast > 0) firstFailure ??= ContrastHint();
                else if (hits.Count > 0 && hits.Count < initial) firstFailure ??= "粗定位" + TooFew(hits.Count, stations, initial);
                continue;
            }
            if (coarse.A.DistanceTo(f.A) > band * 1.7 || Math.Abs(coarse.Radius - f.Radius) > band * 2) continue;
            f = coarse;
            // At the edge of the radial search band, distant flanks can exaggerate the width.
            if (s.Scale == 0 && half >= 4 && Math.Abs(offset) >= .75 * RadialBand(seed.Radius))
            {
                var adjusted = RadialScales(image, f, s).FirstOrDefault(q => q.change * sign > 0);
                if (adjusted.half == 0) continue;
                f = PairFeature.Circle(f.A, f.Radius + adjusted.offset);
                half = adjusted.half;
            }
            if (half > 3)
                f = CenterTransition(image, f, sign, half, token);
            if (s.Scale == 0)
                half = Math.Max(half, DriftHalf(hits, coarse, DriftLimit(f.Radius)));
            hits = Scan(image, s, f, half, (int)Math.Clamp(Math.Ceiling(half * .63), 2, 32), sign, stations, strip, token, out double aligned);
            double minSupport = Math.Max(.22, Math.Max(.5 * s.MinContrast, 4 * image.Noise / Math.Sqrt(2 * Math.PI * f.Radius * (1 + half / 3))));
            if (aligned * sign < minSupport)
            {
                if (s.MinContrast > 0) firstFailure ??= ContrastHint();
                continue;
            }
            // Few independent samples on a tiny noisy blob can accidentally fit a circle.
            // Require stronger evidence for these than for an extended, well-supported rim.
            if (s.MinContrast == 0 && f.Radius < 18 && aligned * sign < Math.Max(1, image.Noise) * 8 / Math.Sqrt(f.Radius)) continue;
            // A shorter local baseline on a diffuse edge gives proportionally less contrast.
            hits.RemoveAll(h => h.Change * sign < Math.Abs(aligned) * .3 * h.Half / half);
            f = RobustFit(hits, true, minimum, Math.Max(1.25, half * .7));
            if (f == null)
            {
                if (hits.Count < minimum) firstFailure ??= TooFew(hits.Count, stations, minimum);
                continue;
            }
            if (!InsideCircle(image, f.A, f.Radius)) { firstFailure ??= "圆周超出范围，请框住完整圆周"; continue; }
            if (!SupportedArcs(hits, stations, aligned, s.MinCoverage)) continue;
            if (f.Radius < s.MinRadius || s.MaxRadius > 0 && f.Radius > s.MaxRadius)
            {
                fineFailure ??= $"半径 {f.Radius:0.00} px，超出设定范围";
                continue;
            }
            change = Median(hits.Select(h => h.Change)) * s.RadialSign;
            double error = Rms(hits, f);
            double maxError = s.MaxError > 0 ? s.MaxError : Math.Max(.85, .43 * Math.Min(half, DriftLimit(f.Radius)));
            if (!s.Accept(change))
            {
                fineFailure ??= $"对比度 {Math.Abs(change):0.00}，低于下限 {s.MinContrast:0.00}";
                continue;
            }
            if (error > maxError)
            {
                fineFailure ??= $"拟合均方根误差 {error:0.00##} px，超过上限 {maxError:0.00##} px";
                continue;
            }
            double coverage = (double)hits.Count / stations;
            double score = Math.Abs(aligned) * Math.Sqrt(f.Radius) * coverage / Math.Sqrt(half + .5 + error);
            double tol = Math.Max(1.35, Math.Min(half * .7, 2 + error * 2));
            var other = found.Find(q => q.Shape.A.DistanceTo(f.A) < tol && Math.Abs(q.Shape.Radius - f.Radius) < tol && q.Change * change > 0);
            if (other != null)
            {
                if (other.Score >= score) continue;
                found.Remove(other);
            }
            found.Add(new(f, hits.Select(q => q.Point).ToArray(), change, coverage, error, score,
                f.Radius * s.RadialSign, new(s.RadialSign, 0), hits.Max(h => h.Half)));
        }
        rejection = fineFailure ?? firstFailure ??
            (seeds.Count > 0 && !hasScale && s.Scale > 0 ? "取样空间不足，请减小取样半距或设为 0 自动选择" :
             hasScale && s.Polarity != 0 ? "请检查查找方向和明暗变化。暗孔向外找选由暗到亮，向内找选由亮到暗" :
             "请框住完整圆周，检查半径范围和明暗变化");
        return found;
    }
}

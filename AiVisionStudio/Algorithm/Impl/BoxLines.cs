using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

internal static partial class BoxSearch
{
    private readonly record struct LineSeed(double Angle, double Offset, int Half, double Change, double Strength);

    private static PairFeature Chord(Field image, Point2d point, Point2d tangent, double normalMargin = 0)
    {
        double low = double.NegativeInfinity, high = double.PositiveInfinity;
        bool Clip(double c, double v, int size, double margin)
        {
            if (margin * 2 > size - 1) return false;
            if (Math.Abs(v) < 1e-10) return c >= margin && c <= size - 1 - margin;
            double a = (margin - c) / v, b = (size - 1 - margin - c) / v;
            low = Math.Max(low, Math.Min(a, b));
            high = Math.Min(high, Math.Max(a, b));
            return high > low;
        }
        return Clip(point.X, tangent.X, image.W, normalMargin * Math.Abs(tangent.Y))
            && Clip(point.Y, tangent.Y, image.H, normalMargin * Math.Abs(tangent.X))
            ? new PairFeature(point + tangent * low, point + tangent * high) : null;
    }

    // Project onto the normal of each admissible angle. This integrates a weak, extended
    // transition before taking differences: isolated blemishes do not set the edge threshold.
    private static List<LineSeed> Projections(Field image, Settings s, CancellationToken token)
    {
        using var reduced = image.Reduced(s.Thin ? 360 : 224, out double scale);
        reduced.GetArray(out float[] values);
        int w = reduced.Width, h = reduced.Height;
        int mid = (int)Math.Ceiling(Math.Sqrt(w * w + h * h) / 2) + 3, size = mid * 2;
        var weight = new double[size];
        var bins = new double[size];
        var sum = new double[size + 1];
        var seeds = new List<LineSeed>();
        int maxHalf = Math.Max(1, Math.Min(s.Thin ? 10 : 28, Math.Max(w, h) / 6));
        int[] scales = s.Scale > 0 ? [Math.Max(1, (int)Math.Round(s.Scale / scale))]
            : new[] { 1, 2, 3, 5, 8, 13, 21, 28 }.Where(v => v <= maxHalf).ToArray();
        double minLen = Math.Max(7, (s.MinLength > 0 ? s.MinLength : Math.Max(w, h) * scale * .24) / scale);
        double delta = s.Thin ? .5 : 1;
        var angles = new List<double>();
        for (double a = -90; a < 90; a += delta) if (s.InAngle(a)) angles.Add(a);
        if (!angles.Contains(s.Angle)) angles.Add(s.Angle);
        foreach (double degrees in angles)
        {
            token.ThrowIfCancellationRequested();
            var n = Normal(Unit(degrees));
            double scan = n.DotProduct(s.Axis(n));
            if (Math.Abs(scan) < .12) continue;
            Array.Clear(bins);
            Array.Clear(weight);
            double dx = n.X * image.W / (w * scale), dy = n.Y * image.H / (h * scale);
            double first = mid - (w - 1) * dx / 2 - (h - 1) * dy / 2;
            for (int y = 0, idx = 0; y < h; y++)
            {
                double f = first + dy * y;
                for (int x = 0; x < w; x++, f += dx)
                {
                    int b = (int)f;
                    double a = f - b, v = values[idx++];
                    bins[b] += v * (1 - a); weight[b] += 1 - a;
                    bins[b + 1] += v * a; weight[b + 1] += a;
                }
            }
            for (int j = 0; j < size; j++) sum[j + 1] = sum[j] + (weight[j] > .1 ? bins[j] / weight[j] : 0);
            foreach (int half in scales)
            {
                int span = half + half / 3;
                double prev = 0, curr = 0;
                for (int k = span; k < size - span; k++)
                {
                    double next = weight[k - span] >= minLen * .6 && weight[k + span] >= minLen * .6
                        ? Response(sum, k, half, s.Thin) : 0;
                    int j = k - 1;
                    if (Math.Abs(curr) >= Math.Abs(prev) && Math.Abs(curr) > Math.Abs(next) && weight[j] >= minLen)
                    {
                        double change = s.Thin ? curr : curr * Math.Sign(scan);
                        double support = weight[j];
                        double min = Math.Max(.25, Math.Max(s.MinContrast * .12, 2.8 * image.Noise / Math.Sqrt(support * scale * scale * (1 + half / 3))));
                        if (Math.Abs(change) >= min && (s.Polarity == 0 || change * s.Polarity > 0))
                        {
                            double sub = .5 * (next - prev) / (2 * curr - next - prev);
                            double rho = (j + Math.Clamp(sub, -.5, .5) - mid) * scale;
                            double score = Math.Abs(curr) * Math.Pow(support, .85) / Math.Pow(half, s.Thin ? .5 : .3);
                            if (!s.Thin)
                            {
                                int distant = half * 3 + 1;
                                int margin = distant + distant / 3;
                                if (j >= margin && j < size - margin && weight[j - margin] > minLen * .5 && weight[j + margin] > minLen * .5)
                                    score *= Math.Clamp(Response(sum, j, distant, false) / curr, .15, 1);
                            }
                            seeds.Add(new(degrees, rho, (int)Math.Max(1, Math.Round(half * scale)), curr, score));
                        }
                    }
                    prev = curr; curr = next;
                }
            }
        }
        var kept = new List<LineSeed>();
        foreach (var seed in seeds.OrderByDescending(q => q.Strength))
        {
            double tol = Math.Max(1.5, seed.Half * .8);
            if (kept.Any(q =>
            {
                double angle = Math.Abs(q.Angle - seed.Angle);
                int flip = angle > 90 ? -1 : 1;
                return Math.Abs(Math.IEEERemainder(angle, 180)) < Math.Max(2, seed.Half * 110.0 / Math.Max(image.W, image.H)) &&
                    Math.Abs(q.Offset * flip - seed.Offset) < tol && q.Change * seed.Change * (s.Thin ? 1 : flip) > 0;
            })) continue;
            kept.Add(seed);
            if (kept.Count >= Math.Max(16, s.Limit * 2)) break;
        }
        return kept;
    }

    private static int StepWidth(Field image, PairFeature chord, int estimate, int sign)
    {
        int range = Math.Clamp(estimate * 2, 10, 85);
        int span = range + range / 3;
        var axis = (chord.B - chord.A) * (1 / chord.Length);
        var n = Normal(axis);
        var sum = new double[2 * span + 2];
        int count = 0;
        int rays = Math.Clamp((int)chord.Length, 24, 480);
        for (int i = 0; i < rays; i++)
        {
            var p = chord.A + (chord.B - chord.A) * ((i + .5) / rays);
            if (!image.Inside(p - n * span) || !image.Inside(p + n * span)) continue;
            for (int j = -span; j <= span; j++) sum[j + span + 1] += image.At(p + n * j);
            count++;
        }
        if (count < rays / 3) return estimate;
        for (int k = 1; k < sum.Length; k++) sum[k] += sum[k - 1];
        double best = 0;
        for (int half = 1; half <= range; half++)
        {
            double score = Response(sum, span, half, false) * sign / Math.Sqrt(half);
            if (score > best) { best = score; estimate = half; }
        }
        return estimate;
    }

    // The edge of a thin scratch has two opposing gradients. Prefer the boundary that
    // separates two sustained grey levels without hiding the flanks as selectable edges.
    private static double StepPersistence(Field image, PairFeature fit, Point2d n, double signed, int half)
    {
        double near = half * 2.0 + 2, far = near * 1.75;
        var delta = new List<double>(16);
        for (int section = 0; section < 16; section++)
        {
            double total = 0;
            int samples = 0;
            for (int k = 0; k < 16; k++)
            {
                var p = fit.A + (fit.B - fit.A) * ((section * 16 + k + .5) / 256);
                if (!image.Inside(p - n * far) || !image.Inside(p + n * far)) continue;
                for (int j = 0; j < 4; j++)
                {
                    var off = n * (near + (far - near) * j / 3);
                    total += image.At(p + off) - image.At(p - off);
                    samples++;
                }
            }
            if (samples >= 24) delta.Add(total / samples);
        }
        return delta.Count < 6 ? 1 : Math.Clamp(Median(delta) / signed, .08, 1);
    }

    // Discard short fragments separated from the supported edge. Multiple aligned
    // reflections at one end can otherwise extend a segment across empty space.
    private static void TrimDetachedEnds(List<Hit> hits, int gap)
    {
        int first = 0, end = hits.Count;
        for (int i = 1; i < hits.Count; i++)
        {
            if (hits[i].Station - hits[i - 1].Station <= gap) continue;
            if (hits[i - 1].Station - hits[first].Station < gap) first = i;
            else if (hits[^1].Station - hits[i].Station < gap) { end = i; break; }
        }
        hits.RemoveRange(end, hits.Count - end);
        hits.RemoveRange(0, first);
    }

    // Smooth, connected runs near the tips of a long edge may deviate more than
    // the straight middle. Require consecutive measurements and a strong response.
    private static int TrimLineHits(List<Hit> hits, PairFeature fit, double limit, double cap, double contrast)
    {
        var n = Normal((fit.B - fit.A) * (1 / fit.Length));
        double Distance(Hit h) => Math.Abs((h.Point - fit.A).DotProduct(n));
        bool Supported(Hit h) => Math.Abs(h.Change) >= contrast && Distance(h) <= cap;
        bool Connected(Hit a, Hit b)
        {
            if (b.Station != a.Station + 1 || !Supported(b)) return false;
            // Limit transverse motion to about four degrees of local drift,
            // with pixel bounds for very dense or very sparse sampling.
            var delta = b.Point - a.Point;
            return Math.Abs(delta.DotProduct(n)) <= Math.Clamp(b.Point.DistanceTo(a.Point) * .07, .65, 1.5);
        }
        int kept = 0;
        for (int start = 0, end; start < hits.Count; start = end)
        {
            end = start + 1;
            if (Supported(hits[start]))
                while (end < hits.Count && Connected(hits[end - 1], hits[end])) end++;
            int inliers = 0;
            for (int i = start; i < end; i++)
                if (Distance(hits[i]) <= limit) inliers++;
            // Require at least three ordinary inliers covering at least half of the run.
            bool keep = end - start >= 6 && 2 * inliers >= end - start;
            for (int i = start; i < end; i++)
                if (keep || Distance(hits[i]) <= limit) hits[kept++] = hits[i];
        }
        int removed = hits.Count - kept;
        hits.RemoveRange(kept, removed);
        return removed;
    }

    private static int FineBand(int half) => Math.Clamp((int)Math.Ceiling(half * FineBandRatio), 2, 48);

    private static List<Match> Lines(Field image, Settings s, CancellationToken token, out string rejection)
    {
        rejection = null;
        string coarseRejection = null;
        bool autoStep = !s.Thin && s.Scale == 0;
        static string TooFew(int count, int stations, int minimum) =>
            $"有效点 {count}/{stations}，至少需 {minimum} 个。请检查取样半距和最小覆盖率";
        var results = new List<Match>();
        foreach (var seed in Projections(image, s, token))
        {
            token.ThrowIfCancellationRequested();
            var d = Unit(seed.Angle);
            var n = Normal(d);
            var chord = Chord(image, image.Center + n * seed.Offset, d);
            if (chord == null || chord.Length < 7) continue;
            int stations = Math.Min(s.Samples, (int)chord.Length);
            int half = s.Scale > 0 ? (int)Math.Round(s.Scale) : seed.Half;
            half = Math.Clamp(half, 1, 256);
            // A strong seed close to a side can survive projection at a scale that
            // leaves no room for both sampling bands at full resolution. Shorten
            // only the automatic step profile, never the line or the user's ROI.
            if (autoStep)
            {
                while (half > 1)
                {
                    var usable = Chord(image, chord.Middle, d, half + half / 3 + 1);
                    if (usable != null && usable.Length >= chord.Length * s.MinCoverage - 1e-6) break;
                    half /= 2;
                }
            }
            int strip = (int)Math.Clamp(chord.Length / stations * .65 + half * .45, 1, 32);
            int band = Math.Clamp((int)Math.Ceiling(half * .86 + chord.Length * (s.Thin ? .003 : .006)), 2, 72);
            int sign = Math.Sign(seed.Change);
            var hits = Scan(image, s, chord, half, band, sign, stations, strip, token, out double aligned);
            double minSupport = Math.Max(.25, Math.Max(s.MinContrast * .45, 4.0 * image.Noise / Math.Sqrt(chord.Length * (1 + half / 3))));
            if (aligned * sign < minSupport) continue;
            int minimum = Math.Max(5, (int)Math.Ceiling(stations * s.MinCoverage));
            var fit = RobustFit(hits, false, minimum, Math.Max(1.4, band * .95));
            if (fit == null)
            {
                if (hits.Count < minimum && hits.Count >= Math.Max(5, minimum / 2))
                    coarseRejection ??= TooFew(hits.Count, stations, minimum);
                continue;
            }
            // Re-sample about the fitted direction; fine-scale sampling recovers narrow edges
            // after the low-resolution projection pass on a large image.
            var tangent = (fit.B - fit.A) * (1 / fit.Length);
            if (tangent.DotProduct(d) < 0) tangent *= -1;
            var corrected = Chord(image, fit.Middle, tangent);
            if (corrected == null || corrected.Length < 7) continue;
            if (!s.Thin && half > 3)
            {
                var centered = CenterTransition(image, corrected, sign, half, token);
                tangent = (centered.B - centered.A) * (1 / centered.Length);
                if (tangent.DotProduct(d) < 0) tangent *= -1;
                corrected = Chord(image, centered.Middle, tangent);
                if (corrected == null) continue;
            }
            // Limit the line adjustment by its length and its coarse scale.
            int minimumHalf = autoStep ? DriftHalf(hits, fit, Math.Min(half, (int)Math.Ceiling(fit.Length / 320))) : 1;
            if (autoStep && half >= 5)
            {
                half = Math.Max(minimumHalf, StepWidth(image, corrected, half, sign));
                if (half > 3)
                {
                    var centered = CenterTransition(image, corrected, sign, half, token);
                    tangent = (centered.B - centered.A) * (1 / centered.Length);
                    if (tangent.DotProduct(d) < 0) tangent *= -1;
                    corrected = Chord(image, centered.Middle, tangent);
                    if (corrected == null) continue;
                }
                strip = (int)Math.Clamp(corrected.Length / stations * .65 + half * .45, 1, 32);
            }
            int probeHalf = Math.Max(2, minimumHalf);
            if (autoStep && half > probeHalf)
            {
                int sampleCount = Math.Min(48, stations);
                var probe = Scan(image, s, corrected, probeHalf, FineBand(probeHalf), sign, sampleCount, strip, token, out double small);
                if (probe.Count >= sampleCount * s.MinCoverage && small * sign > .72 * Math.Abs(aligned)) half = probeHalf;
            }
            int finalBand = FineBand(half);
            hits = Scan(image, s, corrected, half, finalBand, sign, stations, strip, token, out aligned, refineStep: !s.Thin);
            if (aligned * sign < minSupport) continue;
            double peak = Median(hits.Select(q => Math.Abs(q.Change)));
            double floor = Math.Max(Math.Abs(aligned) * .34, peak * .25);
            hits.RemoveAll(q => q.Change * sign < floor);
            // Do not extend a finite scratch to a stray response far beyond either end.
            int gap = Math.Max(3, stations / 25);
            if (autoStep) TrimDetachedEnds(hits, gap);
            else if (hits.Count > minimum)
            {
                while (hits.Count > minimum && hits[1].Station - hits[0].Station > gap) hits.RemoveAt(0);
                while (hits.Count > minimum && hits[^1].Station - hits[^2].Station > gap) hits.RemoveAt(hits.Count - 1);
            }
            double endContrast = Math.Max(Math.Max(10, 2.5 * image.Noise), peak * .5);
            fit = RobustFit(hits, false, minimum, Math.Max(1.25, half * .65),
                autoStep && peak >= endContrast ? endContrast : 0);
            if (fit == null)
            {
                if (hits.Count < minimum && hits.Count >= Math.Max(5, minimum / 2))
                    rejection ??= TooFew(hits.Count, stations, minimum);
                continue;
            }
            if (fit.Length < s.MinLength)
            {
                rejection ??= $"线长 {fit.Length:0.00} px，低于最短线长 {s.MinLength:0.00} px";
                continue;
            }
            var axis = (fit.B - fit.A) * (1 / fit.Length);
            double angle = Math.Atan2(axis.Y, axis.X) * 180 / Math.PI;
            if (!s.InAngle(angle)) continue;
            var normal = Normal(axis);
            if (normal.DotProduct(n) < 0) normal *= -1;
            var scan = s.Axis(normal);
            double proj = normal.DotProduct(scan);
            if (Math.Abs(proj) < .12) continue;
            double change = Median(hits.Select(q => q.Change)) * (s.Thin ? 1 : Math.Sign(proj));
            double coverage = (double)hits.Count / stations;
            double error = Rms(hits, fit);
            if (!s.Accept(change)) continue;
            double maxError = s.MaxError > 0 ? s.MaxError : Math.Max(.85, .42 * half);
            if (error > maxError)
            {
                rejection ??= $"拟合均方根误差 {error:0.00} px，超过上限 {maxError:0.00} px";
                continue;
            }
            if (!image.Inside(fit.A) || !image.Inside(fit.B)) continue;
            double score = Math.Abs(aligned) * Math.Pow(fit.Length, 1.18) * coverage * coverage /
                (Math.Sqrt(1 + error * .14) * Math.Pow(half, .24));
            if (!s.Thin) score *= StepPersistence(image, fit, normal, aligned, half);
            double order = (fit.Middle - image.Center).DotProduct(normal) / proj;
            var match = new Match(fit, hits.Select(q => q.Point).ToArray(), change, coverage, error, score, order, scan, half);
            results.Add(match);
        }
        rejection ??= coarseRejection;
        // Suppress multiple scales of a single diffuse step. Preserve opposite sides of
        // a stripe and parallel sharp lines, whose uncertainty is much smaller.
        var unique = new List<Match>();
        foreach (var m in results.OrderByDescending(q => q.Score))
        {
            if (unique.Any(q =>
            {
                if (q.Change * m.Change <= 0) return false;
                double separation = Math.Min(q.Half, m.Half);
                double tol = s.Thin ? Math.Clamp(separation * .6, 1.2, 3) : Math.Max(1.4, separation * 1.3);
                double length = Math.Min(q.Shape.Length, m.Shape.Length);
                double angle = Geo.LineAngle(m.Shape.A, m.Shape.B, q.Shape.A, q.Shape.B);
                return angle < Math.Min(8, Math.Max(1.2, 155 * tol / length))
                    && Geo.PointToLine(m.Shape.Middle, q.Shape.A, q.Shape.B).dist < tol;
            })) continue;
            unique.Add(m);
        }
        return unique;
    }
}

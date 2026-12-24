using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

internal static partial class BoxSearch
{
    private readonly record struct Hit(Point2d Point, double Change, int Station, int Half = 0, double Aligned = 0);

    // A sharp transition can still vary in position along a long edge or a rim.
    // Keep 90% of the initial inliers inside the fine scan, up to a shape-specific cap.
    private const double FineBandRatio = .56;
    private static int DriftHalf(List<Hit> hits, PairFeature fit, int limit)
    {
        if (limit <= 2) return 1;
        var offsets = hits.Select(h => Residual(fit, h.Point)).ToArray();
        Array.Sort(offsets);
        double spread = offsets[(int)(.9 * (offsets.Length - 1))];
        return Math.Clamp((int)Math.Ceiling(spread / FineBandRatio), 1, limit);
    }

    // Signed, spatially averaged differences. For a ridge both flanks must support the same
    // bright/dark centre. A lone brightness step is not a thin line.
    private static double Response(double[] sum, int j, int half, bool thin)
    {
        double Avg(int i, int radius) => (sum[i + radius + 1] - sum[i - radius]) / (2 * radius + 1);
        int w = half / 3;
        double left = Avg(j - half, w), right = Avg(j + half, w);
        if (!thin) return right - left;
        double peak = Avg(j, half / 5);
        double a = peak - left, b = peak - right;
        return a * b <= 0 ? 0 : Math.CopySign(Math.Min(Math.Abs(a), Math.Abs(b)), a);
    }

    // Wide calipers that straddle a sharp edge can report almost identical contrast over
    // a long plateau. Accept a point only at the actual crossing of the two flank levels.
    private static bool StepCrossing(double[] sum, int center, int half, int range, int at,
        int smooth, double change, out double position)
    {
        int w = half / 3;
        double Level(int j, int r) => (sum[center + j + r + 1] - sum[center + j - r]) / (2 * r + 1);
        double mid = Level(at - half, w) + change * .5;
        int low = Math.Max(-range - 1, at - half);
        int high = Math.Min(range + 1, at + half);
        double prev = Level(low, smooth), best = 0;
        position = 0;
        for (int j = low; j < high; j++)
        {
            double next = Level(j + 1, smooth);
            double slope = (next - prev) / change;
            if (slope >= .25 / half && (prev - mid) * change <= 0 && (next - mid) * change >= 0)
            {
                double x = j + (mid - prev) / (next - prev);
                double delta = (x - at) / half;
                double score = slope / (1 + 4 * delta * delta);
                if (Math.Abs(x) <= range + .5 && score > best) { best = score; position = x; }
            }
            prev = next;
        }
        return best > 0;
    }

    // At each station collect a short strip normal to the candidate, averaging along the tangent.
    // The search is restricted to a band around the seed to avoid jumping to a neighbouring edge.
    private static List<Hit> Scan(Field image, Settings s, PairFeature seed, int targetHalf, int band, int sign,
        int stations, int strip, CancellationToken token, out double aligned, bool refineStep = false)
    {
        var hits = new List<Hit>(stations);
        int span = band + targetHalf + targetHalf / 3 + 1;
        var sum = new double[2 * span + 2];
        var response = new double[2 * band + 3];
        Point2d tangent = seed.IsCircle ? default : (seed.B - seed.A) * (1 / seed.Length);
        double strongEdge = Math.Max(10, 2.5 * image.Noise);
        double aggregate = 0;
        int valid = 0, consistent = 0;
        for (int i = 0; i < stations; i++)
        {
            if ((i & 15) == 0) token.ThrowIfCancellationRequested();
            double t = (i + .5) / stations;
            var n = seed.IsCircle ? Unit(360 * t) : Normal(tangent);
            var c = seed.IsCircle ? seed.A + n * seed.Radius : seed.A + (seed.B - seed.A) * t;
            var v = seed.IsCircle ? Normal(n) : tangent;
            // Shrink a near-border profile instead of extrapolating or sampling across the ROI.
            int extent = span;
            while (extent > 0 && (!image.Inside(c + n * extent) || !image.Inside(c - n * extent))) extent--;
            // Preserve fixed calipers. In automatic mode use the available radial
            // baseline independently at each angle instead of dropping an entire arc.
            int half = targetHalf;
            if (seed.IsCircle && s.Scale == 0)
            {
                int reserve = Math.Min(band, Math.Max(1, targetHalf / 3));
                while (half > 1 && half + half / 3 + 1 + reserve > extent) half--;
            }
            int range = Math.Min(band, extent - half - half / 3 - 1);
            if (range < 0) continue;
            int lateral = strip;
            while (lateral > 0 && (!image.Inside(c + v * lateral + n * extent) || !image.Inside(c + v * lateral - n * extent)
                || !image.Inside(c - v * lateral + n * extent) || !image.Inside(c - v * lateral - n * extent))) lateral--;
            int stride = Math.Max(1, lateral / 14);
            int samples = 2 * (lateral / stride) + 1;
            sum[span - extent] = 0;
            for (int j = -extent; j <= extent; j++)
            {
                var q = c + n * j;
                double val = image.At(q);
                for (int a = stride; a <= lateral; a += stride) val += image.At(q + v * a) + image.At(q - v * a);
                sum[j + span + 1] = sum[j + span] + val / samples;
            }
            double best = 0, centerChange = 0;
            int at = 0;
            for (int j = -range - 1; j <= range + 1; j++)
            {
                double diff = Response(sum, j + span, half, s.Thin);
                // On diffuse edges distant bands can have identical contrast over many
                // pixels. Centre using the inner gradient and the mid-grey crossing.
                var quality = diff;
                if (!s.Thin && (seed.IsCircle ? half >= 2 && Math.Abs(diff) > strongEdge : half >= 4))
                {
                    var inner = seed.IsCircle ? Math.Max(1, half / 3) : Math.Max(2, half / 2);
                    double near = Response(sum, j + span, inner, false);
                    var w = half / 3;
                    double Average(int k) => (sum[k + w + 1] - sum[k - w]) / (2 * w + 1);
                    double imbalance = 2 * Average(j + span) - Average(j + span - half) - Average(j + span + half);
                    quality = seed.IsCircle
                        ? (.3 * diff + .7 * near) / (1 + .8 * Math.Abs(imbalance) / (Math.Abs(diff) + 1))
                        : (.55 * diff + .45 * near) / (1 + .4 * Math.Abs(imbalance) / (Math.Abs(diff) + 1));
                }
                response[band + 1 + j] = quality;
                if (j == 0)
                {
                    centerChange = diff;
                    aggregate += diff;
                    valid++;
                    var expected = image.Noise / Math.Sqrt(samples * (1 + 2 * (half / 3)));
                    if (diff * sign > Math.Max(expected * .5, s.MinContrast * .35)) consistent++;
                }
                if (Math.Abs(j) > range) continue;
                double score = quality * sign / (1 + (seed.IsCircle ? .55 : .35) * j * j / ((band + 1.0) * (band + 1.0)));
                if (score > best) { best = score; at = j; }
            }
            int idx = band + 1 + at;
            double change = Response(sum, at + span, half, s.Thin);
            if (best <= 0 || change * sign < Math.Max(.15, s.MinContrast * .5)) continue;
            double prev = response[idx - 1], next = response[idx + 1], den = 2 * response[idx] - prev - next;
            // A strong response still rising beyond the search band is not a local peak.
            if (seed.IsCircle && half >= 3 && range == band && Math.Abs(at) == band &&
                (at < 0 ? prev : next) * sign > response[idx] * sign && Math.Abs(change) > strongEdge) continue;
            double offset = den * sign > 1e-8 ? Math.Clamp(.5 * (next - prev) / den, -.5, .5) : 0;
            double position = at + offset;
            if (refineStep && half >= 4)
            {
                // On noisy, low-contrast strips the averaged peak is more reliable than a
                // single crossing. Use the latter only when its two levels are separable.
                int smooth = Math.Min(8, half / 5);
                double noise = image.Noise / Math.Sqrt(samples * (2 * smooth + 1));
                if (Math.Abs(change) >= Math.Max(1, 4 * noise))
                {
                    if (!StepCrossing(sum, span, half, range, at, smooth, change, out position)) continue;
                    int measured = Math.Clamp((int)Math.Round(position), -range, range);
                    change = Response(sum, span + measured, half, false);
                    if (change * sign < Math.Max(.15, s.MinContrast * .5)) continue;
                }
            }
            hits.Add(new(c + n * position, change, i, half, centerChange));
        }
        // A set of independently maximised local responses is positively biased in noise.
        // The aligned score, sampled before maximisation, must support the edge as well.
        aligned = consistent >= valid * Math.Min(.58, s.MinCoverage) ? aggregate / Math.Max(1, valid) : 0;
        return hits;
    }

    // For a broad edge, maximising the contrast of two distant bands alone produces a
    // plateau. Locate its 50% transition across several independent strips before the
    // final fine scan. Averages of neighbouring rays keep the circle curvature intact.
    private static PairFeature CenterTransition(Field image, PairFeature seed, int sign, int half, CancellationToken token)
    {
        double length = seed.IsCircle ? Math.PI * seed.Radius * 2 : seed.Length;
        int sections = Math.Clamp((int)(length / Math.Max(32, 4 * half)), 9, 24);
        int rays = Math.Clamp((int)(length / sections), 4, 64);
        int span = Math.Min(100, half * 2);
        int width = Math.Max(1, span / 5);
        int count = 2 * span + 1;
        var sum = new double[count + 1];
        var centers = new List<Hit>();
        var direction = seed.IsCircle ? default : (seed.B - seed.A) * (1 / length);
        var normal = Normal(direction);
        for (int k = 0; k < sections; k++)
        {
            token.ThrowIfCancellationRequested();
            Array.Clear(sum);
            int samples = 0;
            for (int i = 0; i < rays; i++)
            {
                double pos = (k + (i + .5) / rays) / sections;
                var n = seed.IsCircle ? Unit(360 * pos) : normal;
                var c = seed.IsCircle ? seed.A + n * seed.Radius : seed.A + (seed.B - seed.A) * pos;
                if (!image.Inside(c - n * span) || !image.Inside(c + n * span)) continue;
                samples++;
                for (int j = -span; j <= span; j++) sum[1 + j + span] += image.At(c + n * j);
            }
            if (samples < rays / 2) continue;
            for (int j = 1; j <= count; j++) sum[j] += sum[j - 1];
            double Level(int at) => (sum[at + width + 1] - sum[at - width]) / (samples * (2 * width + 1));
            double low = Level(width), high = Level(count - width - 1);
            if ((high - low) * sign < Math.Max(.25, 2 * image.Noise / Math.Sqrt(samples * (2 * width + 1)))) continue;
            double target = (low + high) * .5, best = 0, offset = 0;
            for (int j = width; j < count - width - 1; j++)
            {
                double a = Level(j), b = Level(j + 1);
                if ((a - target) * sign > 0 || (b - target) * sign < 0 || (b - a) * sign <= 0) continue;
                double quality = Math.Abs(b - a) / (1 + Math.Pow((j - span) / (double)half, 2));
                if (quality > best) { best = quality; offset = j - span + (target - a) / (b - a); }
            }
            if (best <= 0 || Math.Abs(offset) > half * 1.3) continue;
            double t = (k + .5) / sections;
            var q = seed.IsCircle ? seed.A + Unit(360 * t) * (seed.Radius + offset) : seed.A + (seed.B - seed.A) * t + normal * offset;
            centers.Add(new(q, high - low, k));
        }
        var fit = RobustFit(centers, seed.IsCircle, Math.Max(6, sections / 2), half);
        if (fit == null) return seed;
        if (seed.IsCircle) return Math.Abs(fit.Radius - seed.Radius) + fit.A.DistanceTo(seed.A) < half * 1.6 ? fit : seed;
        return (fit.B - fit.A).DotProduct(direction) < 0 ? new(fit.B, fit.A) : fit;
    }

    private static PairFeature Fit(IReadOnlyList<Hit> hits, bool circle)
    {
        var pts = hits.Select(q => q.Point).ToArray();
        if (circle)
        {
            var origin = pts[0];
            var fit = CircleFitOp.Fit(pts.Select(p => p - origin).ToArray());
            if (!double.IsFinite(fit.cx + fit.cy + fit.r) || fit.r <= 0) return null;
            return PairFeature.Circle(origin + new Point2d(fit.cx, fit.cy), fit.r);
        }
        var f = LineFitOp.FitLine(pts);
        var p0 = new Point2d(f.x, f.y);
        var d = new Point2d(f.vx, f.vy);
        var along = pts.Select(p => (p - p0).DotProduct(d)).ToArray();
        return new(p0 + d * along.Min(), p0 + d * along.Max());
    }

    private static double Residual(PairFeature f, Point2d p) => f.IsCircle
        ? f.EdgeDistance(p) : Geo.PointToLine(p, f.A, f.B).dist;

    private static PairFeature RobustFit(List<Hit> hits, bool circle, int minimum, double cap, double endContrast = 0)
    {
        for (int iter = 0; iter < 4; iter++)
        {
            if (hits.Count < minimum) return null;
            var fit = Fit(hits, circle);
            if (fit == null || (!circle && fit.Length < 1)) return null;
            if (iter == 3) return fit;
            double mad = Median(hits.Select(h => Residual(fit, h.Point)));
            double limit = Math.Max(.65, Math.Min(cap, 3.8 * mad));
            // Only automatic step edges can retain a continuous drift, bounded
            // by both the sampling scale and the observed segment length.
            int removed = !circle && endContrast > 0 && cap > limit
                ? TrimLineHits(hits, fit, limit, Math.Min(cap, 1 + fit.Length * .002), endContrast)
                : hits.RemoveAll(h => Residual(fit, h.Point) > limit);
            if (removed == 0) return fit;
        }
        return null;
    }

    private static double Rms(List<Hit> hits, PairFeature fit) =>
        Math.Sqrt(hits.Average(q => Math.Pow(Residual(fit, q.Point), 2)));

    // Signed calipers for saved projects. "Forward" follows the caliper normal or the radial
    // vector, "Backward" reverses it. Traverse in scan order before applying First/Last.
    internal static bool Caliper(Mat gray, ParamBag p, Point2d c, Point2d n, double height, double contrast,
        AiVisionStudio.Views.ImageRoiTransform transform, out Point2d point, double minOffset = double.NegativeInfinity)
    {
        point = default;
        int pol = Sign(p.Str("Polarity"));
        string mode = p.Str("Selection");
        int sign = p.Str("Search Direction") switch
        {
            "Forward" when minOffset == double.NegativeInfinity => n.Y < 0 ? -1 : 1,
            "Backward" when minOffset == double.NegativeInfinity => n.Y < 0 ? 1 : -1,
            "Backward" => -1,
            "LeftToRight" => n.X < 0 ? -1 : 1,
            "RightToLeft" => n.X < 0 ? 1 : -1,
            "Auto" => (Math.Abs(n.X) > Math.Abs(n.Y) ? n.X : n.Y) < 0 ? -1 : 1,
            _ => 1
        };
        // Choose the traversal order in the saved ROI. Map the full scan to the
        // current image by transforming its center and its (scaled) step vector.
        if (!transform.IsIdentity)
        {
            c = transform.ToImage(c.X, c.Y);
            n = transform.ToImageVector(n.X, n.Y);
        }
        double half = Math.Min(height * .5, Math.Max(gray.Width, gray.Height) * 2.0);
        double best = 0;
        double Value(double off)
        {
            if (off <= minOffset) return 0;
            var pos = c + n * off;
            double Sample(double delta)
            {
                var v = pos + n * delta;
                if (v.X < 0 || v.Y < 0 || v.X >= gray.Width - 1 || v.Y >= gray.Height - 1) return double.NaN;
                int x = (int)v.X, y = (int)v.Y;
                double a = v.X - x, b = v.Y - y;
                return (gray.At<byte>(y, x) * (1 - a) + gray.At<byte>(y, x + 1) * a) * (1 - b)
                    + (gray.At<byte>(y + 1, x) * (1 - a) + gray.At<byte>(y + 1, x + 1) * a) * b;
            }
            double diff = sign * (Sample(1) - Sample(-1));
            if (!double.IsFinite(diff)) return 0;
            return pol == 0 ? Math.Abs(diff) : diff * pol;
        }
        double prior = 0, current = Value(-half * sign);
        for (double t = -half; t <= half; t++)
        {
            double next = t + 1 <= half ? Value((t + 1) * sign) : 0;
            if (current >= contrast && current > 0 && current >= prior && current >= next &&
                (mode == "Last" || current > best))
            {
                var den = 2 * current - next - prior;
                double extra = den > 1e-6 ? Math.Clamp(.5 * (next - prior) / den, -.5, .5) : 0;
                point = c + n * (Math.Clamp(t + extra, -half, half) * sign);
                best = current;
                if (mode == "First") break;
            }
            prior = current; current = next;
        }
        return best > 0;
    }
}

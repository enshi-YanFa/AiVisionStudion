using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

internal static partial class TemplateSearch
{
    // Refine on the original image, independent of the integer sizes in the scale pyramid.
    internal static void Refine(List<Hit> hits, ImagePyramid pyramid, Mat model, Mat region, Mat valid, Point[][] paths,
        bool shape, Precision precision, string polarity, double start, double end, double minScale,
        double maxScale, double scaleStep, CancellationToken token)
    {
        // Avoid shifting an already aligned, nearly perfect discrete match.
        const double converged = .99999;
        if (hits.Count == 0 || hits.All(h => h.Score >= converged)) return;
        var pixels = pyramid.Get(1).Data;
        var samples = Features(model, paths, shape, valid);
        int w = pyramid.OriginalSize.Width, h = pyramid.OriginalSize.Height;
        int count = Math.Min(samples.Length, 16384);
        int required = (int)Math.Ceiling(count * precision.Visible / 100d);
        bool local = polarity == "Ignore Local Polarity", global = polarity == "Ignore Global Polarity";
        double offsetX = model.Width % 2 * .5, offsetY = model.Height % 2 * .5;

        double Evaluate(Hit pose)
        {
            token.ThrowIfCancellationRequested();
            if (pose.X < 0 || pose.Y < 0 || pose.X >= w || pose.Y >= h ||
                (region != null && region.At<byte>((int)pose.Y, (int)pose.X) == 0)) return -1;
            var (s, c) = Math.SinCos(pose.Angle * Math.PI / 180);
            double sum = 0, aa = 0, bb = 0, a = 0, b = 0;
            int visible = 0, positive = 0, negative = 0;
            double aligned = 0, inverted = 0;
            int posRegions = 0, negRegions = 0, posDirs = 0, negDirs = 0;
            for (int i = 0; i < count; i++)
            {
                var p = samples[(int)((long)i * samples.Length / count)];
                double dx = p.X - offsetX, dy = p.Y - offsetY;
                double x = pose.X + dx * c * pose.Scale - dy * s * pose.ScaleY;
                double y = pose.Y + dx * s * pose.Scale + dy * c * pose.ScaleY;
                if (x < 0 || x > w-1 || y < 0 || y > h-1)
                {
                    if (precision.Border) continue;
                    return -1;
                }
                visible++;
                int ix = (int)x, iy = (int)y;
                double fx = x-ix, fy = y-iy;
                int j = iy*w+ix, k = ix == w-1 ? j : j+1, row = iy == h-1 ? 0 : w;
                double Interpolate(float tl, float tr, float bl, float br) =>
                    (tl + fx*(tr-tl))*(1-fy) + (bl + fx*(br-bl))*fy;
                double u = Interpolate(pixels[j].U, pixels[k].U, pixels[j+row].U, pixels[k+row].U);
                if (!shape)
                {
                    a += p.U; b += u; aa += p.U*p.U; bb += u*u; sum += p.U*u;
                    continue;
                }
                double v = Interpolate(pixels[j].V, pixels[k].V, pixels[j+row].V, pixels[k+row].V);
                double dot = (c*p.U-s*p.V)*u + (s*p.U+c*p.V)*v;
                if (local) dot = Math.Abs(dot);
                sum += dot;
                if (!precision.Partial) continue;
                int quadrant = 1 << ((x < pose.X ? 1 : 0) + (y < pose.Y ? 2 : 0));
                double nx = c*p.U-s*p.V, ny = s*p.U+c*p.V;
                int direction = Math.Abs(nx) > .92 ? 1 : Math.Abs(ny) > .92 ? 2 : nx*ny > 0 ? 4 : 8;
                if (dot >= .6) { aligned += dot; positive++; posRegions |= quadrant; posDirs |= direction; }
                if (dot <= -.6) { inverted -= dot; negative++; negRegions |= quadrant; negDirs |= direction; }
            }
            if (!shape)
            {
                double norm = (aa-a*a/count)*(bb-b*b/count);
                return norm <= 0 ? -1 : Math.Clamp((sum-a*b/count)/Math.Sqrt(norm), -1, 1);
            }
            if (visible < required) return -1;
            if (!precision.Partial) return Math.Min(1, (global ? Math.Abs(sum) : sum)/visible);
            bool flip = global && inverted > aligned;
            int support = flip ? negative : positive, regions = flip ? negRegions : posRegions, dirs = flip ? negDirs : posDirs;
            if (support < required || (regions & (regions-1)) == 0 || (dirs & (dirs-1)) == 0) return -1;
            return Math.Min(1, (flip ? inverted : aligned)/Math.Sqrt((double)visible*support));
        }

        for (int i = 0; i < hits.Count; i++)
        {
            var seed = hits[i];
            if (seed.Score >= converged) continue;
            var best = seed with { Score = Evaluate(seed) };
            double angular = Math.Clamp(120d / Math.Max(model.Width, model.Height), .25, 2);
            for (int pass = 0; pass < 6; pass++)
            {
                double step = 1d / (1 << pass);
                void Try(Hit test)
                {
                    if (test.Angle < start || test.Angle > end || test.Scale < minScale || test.Scale > maxScale) return;
                    double score = Evaluate(test);
                    if (score > best.Score + 1e-9) best = test with { Score = score };
                }
                var p = best;
                if (maxScale > minScale)
                {
                    Try(p with { Scale = p.Scale - scaleStep * step / 2 });
                    Try(p with { Scale = p.Scale + scaleStep * step / 2 });
                }
                p = best;
                if (end > start)
                {
                    Try(p with { Angle = p.Angle - angular * step });
                    Try(p with { Angle = p.Angle + angular * step });
                }
                p = best;
                Try(p with { X = p.X-step }); Try(p with { X = p.X+step });
                p = best;
                Try(p with { Y = p.Y-step }); Try(p with { Y = p.Y+step });
            }
            if (best.Score > seed.Score) hits[i] = best;
        }
    }
}

using OpenCvSharp;
using FloatVector = System.Numerics.Vector<float>;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Template coordinates are relative to the center. Positive angles turn clockwise in image coordinates.</summary>
internal static partial class TemplateSearch
{
    internal readonly record struct Hit(double X, double Y, double Angle, double Score, double Scale = 1);

    internal static Mat ReadMask(byte[] bytes)
    {
        // Masked templates are lossless BGRA PNGs. Legacy BMP templates have no alpha channel.
        if (bytes.Length < 26 || bytes[0] != 137 || bytes[1] != 80 || bytes[25] != 6) return null;
        using var rgba = Cv2.ImDecode(bytes, ImreadModes.Unchanged);
        if (rgba.Type() != MatType.CV_8UC4) return null;
        using var alpha = new Mat();
        Cv2.ExtractChannel(rgba, alpha, 3);
        var valid = new Mat();
        Cv2.Threshold(alpha, valid, 127, 255, ThresholdTypes.Binary);
        return valid;
    }

    internal static Point[][] ClipPaths(Point[][] paths, Mat valid)
    {
        if (valid == null) return paths;
        var output = new List<Point[]>();
        foreach (var path in paths)
        {
            var segment = new List<Point>();
            foreach (var pt in path)
            {
                if (valid.At<byte>(pt.Y, pt.X) != 0) segment.Add(pt);
                else
                {
                    if (segment.Count > 1) output.Add(segment.ToArray());
                    segment.Clear();
                }
            }
            if (segment.Count > 1) output.Add(segment.ToArray());
        }
        return output.ToArray();
    }
    private readonly record struct Sample(double X, double Y, float U, float V);
    private readonly record struct Tap(int Offset, float U, float V, int X = 0, int Y = 0);
    internal readonly record struct Pixel(float U, float V);

    // The preview and the matcher use exactly the same contour selection.
    internal static Point[][] Contours(Mat model, int threshold, int length, bool silhouette, int low = 0, string extraction = "LegacyOutline")
        => ExtractContours(model, threshold, length, silhouette, low, extraction, out _);

    internal static Point[][] ExtractContours(Mat model, int threshold, int length, bool silhouette,
        int low, string extraction, out string selectedMode)
    {
        using var smooth = new Mat();
        using var edges = new Mat();
        Cv2.GaussianBlur(model, smooth, new Size(3, 3), 0.8);
        if (threshold < 0 || threshold > 1020 || low < 0 || low > 1020 || threshold > 0 && low > threshold)
            throw new ArgumentException("边缘阈值范围为 0～1020，低阈值不能大于高阈值");
        if (threshold == 0)
        {
            Cv2.MeanStdDev(smooth, out _, out var std);
            threshold = Math.Clamp((int)(std.Val0 * 1.5), 12, 160);
        }
        threshold = Math.Max(threshold, low);
        double weak = low == 0 ? threshold * .4 : low;
        Cv2.Canny(smooth, edges, weak, threshold, 3, true);
        if (extraction == "LegacyOutline") extraction = silhouette ? "MainOutline" : "AllEdges";
        if (extraction != "AllEdges")
        {
            if (extraction is not ("AutoOutline" or "MainOutline" or "EnhancedOutline" or "OuterOnly"))
                throw new ArgumentException("无效的特征提取模式");
            var main = Silhouette(smooth, edges, length, extraction, weak, out selectedMode);
            if (main.Length > 0 || extraction != "AutoOutline") return main;
        }
        selectedMode = "AllEdges";
        Cv2.FindContours(edges, out Point[][] paths, out _, RetrievalModes.List, ContourApproximationModes.ApproxNone);
        return paths.Where(c => c.Length >= 2 && Cv2.ArcLength(c, false) >= length).ToArray();
    }

    // Infer background polarity from the crop border. Only retain closed boundaries
    // of substantial foreground regions and holes, not internal surface gradients.
    private static Point[][] Silhouette(Mat smooth, Mat edges, int length, string extraction, double weak, out string selectedMode)
    {
        selectedMode = extraction == "AutoOutline" ? "MainOutline" : extraction;
        using var mask = new Mat();
        Cv2.Threshold(smooth, mask, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        int w = mask.Width, h = mask.Height;
        if (w < 3 || h < 3) return [];
        using var inner = new Mat(mask, new Rect(1, 1, w - 2, h - 2));
        bool dark = Cv2.CountNonZero(mask) - Cv2.CountNonZero(inner) > w + h - 2;
        if (dark) Cv2.BitwiseNot(mask, mask);

        // When global segmentation misses gradient runs, blend locally contrasted
        // foreground with edge support. Do not manufacture edges at mask boundaries.
        if (extraction is "EnhancedOutline" or "AutoOutline" or "OuterOnly")
        {
            using var boundary = new Mat();
            using var neighborhood = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
            Cv2.MorphologyEx(mask, boundary, MorphTypes.Gradient, neighborhood);
            Cv2.BitwiseAnd(boundary, edges, boundary);
            if (extraction != "AutoOutline" || Cv2.CountNonZero(boundary) < .75 * Cv2.CountNonZero(edges))
            {
                if (extraction == "AutoOutline") selectedMode = "EnhancedOutline";
                using var local = new Mat();
                int block = Math.Clamp(Math.Min(w, h) / 6, 9, 61) | 1;
                Cv2.AdaptiveThreshold(smooth, local, 255, AdaptiveThresholdTypes.GaussianC,
                    dark ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary, block,
                    (dark ? 1 : -1) * Math.Max(2, weak / 5));
                using var nearby = new Mat();
                Cv2.Dilate(edges, nearby, neighborhood);
                Cv2.BitwiseAnd(local, nearby, local);
                Cv2.BitwiseOr(mask, local, mask);
                Cv2.BitwiseOr(mask, edges, mask);
            }
        }

        int radius = Math.Clamp(Math.Min(w, h) / 80, 1, 5);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2 * radius + 1, 2 * radius + 1));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
        Cv2.FindContours(mask, out Point[][] paths, out HierarchyIndex[] hierarchy,
            RetrievalModes.Tree, ContourApproximationModes.ApproxNone);
        if (paths.Length == 0) return [];
        var areas = paths.Select(c => Cv2.ContourArea(c)).ToArray();
        double largest = areas.Max();
        using var support = new Mat();
        Cv2.Dilate(edges, support, kernel);
        var selected = new List<Point[]>();
        for (int i = 0; i < paths.Length; i++)
        {
            int parent = hierarchy[i].Parent;
            if (extraction == "OuterOnly" && parent >= 0) continue;
            if (parent >= 0 && (hierarchy[parent].Parent >= 0 || areas[parent] < largest * .05)) continue;
            if (areas[i] < Math.Max(4, largest * (parent < 0 ? .05 : .01))) continue;
            var path = paths[i];
            if (Cv2.ArcLength(path, true) < length) continue;
            if (path.Count(q => support.At<byte>(q.Y, q.X) != 0) < path.Length * .5) continue;
            selected.Add(path);
        }
        return selected.ToArray();
    }

    private static Pixel[] Pixels(Mat image, bool shape, int contrast = 5, Rect? area = null, Rect[] tiles = null, Pixel[] buffer = null)
    {
        int height = image.Rows, width = image.Cols;
        var data = buffer ?? new Pixel[checked(height * width)];
        if (!shape)
        {
            var rows = image.AsRows<byte>();
            for (int y = 0, i = 0; y < height; y++)
                foreach (var b in rows[y]) data[i++] = new(b, 0);
            return data;
        }
        using var smooth = new Mat();
        Cv2.GaussianBlur(image, smooth, new Size(5, 5), 1.1);
        if (contrast == 0)
        {
            // Median absolute high-frequency residual: sparse edges do not dominate.
            using var noise = new Mat();
            Cv2.Absdiff(image, smooth, noise);
            var bins = new int[256];
            void CountRows(int start, int stride, int[] counts)
            {
                var rows = noise.AsRows<byte>();
                for (int y = start; y < height; y += stride)
                {
                    var row = rows[y];
                    for (int x = 0; x < width; x += 2) counts[row[x]]++;
                }
            }
            if (noise.Total() < 1_000_000) CountRows(0, 2, bins);
            else Parallel.For(0, 8, part =>
            {
                var local = new int[256];
                CountRows(part * 2, 16, local);
                lock (bins)
                    for (int i = 0; i < bins.Length; i++) bins[i] += local[i];
            });
            int half = ((width + 1) / 2) * ((height + 1) / 2) / 2;
            int median = 0;
            while (median < 255 && (half -= bins[median]) >= 0) median++;
            // Avoid suppressing weak but coherent responses when the image is noisy.
            contrast = Math.Clamp(median, 5, 18);
            if (median >= 5)
            {
                using var denoised = new Mat();
                Cv2.MedianBlur(image, denoised, 3);
                Cv2.GaussianBlur(denoised, smooth, new Size(5, 5), 1.1);
            }
        }
        // Keep noise estimation global. Sobel on a submatrix still sees the parent
        // border pixels, so directions at the edges of the active area stay identical.
        if (tiles != null)
            Parallel.ForEach(tiles, new ParallelOptions { MaxDegreeOfParallelism = 8 }, Gradients);
        else
            Gradients(area ?? new Rect(0, 0, width, height));
        return data;

        void Gradients(Rect active)
        {
            using var dx = new Mat();
            using var dy = new Mat();
            using var view = new Mat(smooth, active);
            Cv2.Sobel(view, dx, MatType.CV_32F, 1, 0);
            Cv2.Sobel(view, dy, MatType.CV_32F, 0, 1);
            void Normalize(int y)
            {
                int i = (active.Y + y) * width + active.X;
                var a = dx.AsRows<float>()[y];
                var b = dy.AsRows<float>()[y];
                for (int x = 0; x < active.Width; x++)
                {
                    float magnitude = MathF.Sqrt(a[x] * a[x] + b[x] * b[x]);
                    data[i] = magnitude >= contrast ? new(a[x] / magnitude, b[x] / magnitude) : default;
                    i++;
                }
            }
            if (tiles == null && active.Width * active.Height >= 262144)
                Parallel.For(0, active.Height, new ParallelOptions { MaxDegreeOfParallelism = 8 }, Normalize);
            else
                for (int y = 0; y < active.Height; y++) Normalize(y);
        }
    }

    private static Sample[] Features(Mat model, Point[][] contours, bool shape, Mat valid)
    {
        var data = shape ? Pixels(model, true) : null;
        int width = model.Width, height = model.Height;
        var samples = new List<Sample>();
        void Add(int x, int y)
        {
            if (valid != null && valid.At<byte>(y, x) == 0) return;
            var v = data[y * width + x];
            if (v != default) samples.Add(new(x - width / 2, y - height / 2, v.U, v.V));
        }
        if (shape)
        {
            foreach (var p in contours.SelectMany(c => c).Distinct()) Add(p.X, p.Y);
            if (samples.Count < 4) throw new ArgumentException("形状特征不足，请降低边缘阈值或最小轮廓长度，或重新框选目标");
        }
        else
        {
            int stride = Math.Max(1, (int)Math.Sqrt((valid == null ? model.Total() : Cv2.CountNonZero(valid)) / 16384.0));
            var rows = model.AsRows<byte>();
            for (int y = 0; y < height; y += stride)
            {
                var row = rows[y];
                ReadOnlySpan<byte> allowed = valid == null ? default : valid.AsRows<byte>()[y];
                for (int x = 0; x < width; x += stride)
                    if (allowed.IsEmpty || allowed[x] != 0)
                        samples.Add(new(x - width / 2, y - height / 2, row[x], 0));
            }
        }
        if (samples.Count < 2) throw new ArgumentException("掩膜后有效特征不足");
        return samples.ToArray();
    }

    // Rotate both positions and normals. Linear offsets are safe only inside the calculated bounds.
    private sealed class Kernel
    {
        private readonly Tap[] taps;
        private readonly int polarity;
        private readonly bool shape;
        private readonly double mean, norm;
        private readonly int imageWidth, imageHeight, required;
        private readonly bool allowBorder, partial, verify;
        internal readonly int Left, Right, Top, Bottom;
        internal Kernel(Sample[] points, int count, double angle, int scale, int width, int height, bool shape, int polarity, Precision precision)
        {
            this.shape = shape;
            imageWidth = width;
            imageHeight = height;
            allowBorder = shape && precision.Border;
            partial = shape && precision.Partial;
            verify = count == 16384;
            this.polarity = polarity;
            var (s, c) = Math.SinCos(angle * Math.PI / 180);
            taps = new Tap[Math.Min(points.Length, count)];
            required = Math.Max(Math.Min(4, taps.Length), (int)Math.Ceiling(taps.Length * precision.Visible / 100d));
            Right = width - 1;
            Bottom = height - 1;
            double sum = 0, squares = 0;
            for (int i = 0; i < taps.Length; i++)
            {
                // Vary the sample within each bin so a regular grid cannot repeatedly hit the same columns.
                int first = (int)((long)i * points.Length / taps.Length);
                int next = (int)((long)(i + 1) * points.Length / taps.Length);
                var p = points[first + (int)(unchecked((uint)i * 2654435769u) % (next - first))];
                int x = (int)Math.Round((p.X * c - p.Y * s) / scale);
                int y = (int)Math.Round((p.X * s + p.Y * c) / scale);
                Left = Math.Max(Left, -x);
                Top = Math.Max(Top, -y);
                Right = Math.Min(Right, width - 1 - x);
                Bottom = Math.Min(Bottom, height - 1 - y);
                taps[i] = shape ? new(y * width + x, (float)(c * p.U - s * p.V), (float)(s * p.U + c * p.V), x, y)
                                : new(y * width + x, p.U, 0);
                sum += p.U;
                squares += p.U * p.U;
            }
            if (allowBorder)
            {
                // Quantiles bound the search without requiring every point to fit.
                var offsets = taps.Select(t => t.X).ToArray();
                Array.Sort(offsets);
                Left = Math.Max(0, -offsets[taps.Length - required]);
                Right = Math.Min(width - 1, width - 1 - offsets[required - 1]);
                for (int i = 0; i < taps.Length; i++) offsets[i] = taps[i].Y;
                Array.Sort(offsets);
                Top = Math.Max(0, -offsets[taps.Length - required]);
                Bottom = Math.Min(height - 1, height - 1 - offsets[required - 1]);
            }
            mean = sum / taps.Length;
            norm = squares - sum * mean;
        }

        private double VisibleScore(Pixel[] image, int center)
        {
            int cx = center % imageWidth, cy = center / imageWidth;
            int visible = 0, positive = 0, negative = 0;
            double sum = 0, aligned = 0, inverted = 0;
            int posRegions = 0, negRegions = 0;
            int posDirections = 0, negDirections = 0;
            foreach (var t in taps)
            {
                if (allowBorder && ((uint)(cx + t.X) >= imageWidth || (uint)(cy + t.Y) >= imageHeight)) continue;
                visible++;
                var v = image[center + t.Offset];
                double d = t.U * v.U + t.V * v.V;
                if (polarity == 2) d = Math.Abs(d);
                sum += d;
                if (!partial) continue;
                int region = 1 << ((t.X < 0 ? 1 : 0) + (t.Y < 0 ? 2 : 0));
                int direction = Math.Abs(t.U) > .92 ? 1 : Math.Abs(t.V) > .92 ? 2 : t.U * t.V > 0 ? 4 : 8;
                if (d >= .6) { positive++; aligned += d; posRegions |= region; posDirections |= direction; }
                if (d <= -.6) { negative++; inverted -= d; negRegions |= region; negDirections |= direction; }
            }
            if (visible < required) return -1;
            if (!partial) return Math.Min(1, (polarity == 1 ? Math.Abs(sum) : sum) / visible);
            bool flip = polarity == 1 && inverted > aligned;
            int supported = flip ? negative : positive;
            int regions = flip ? negRegions : posRegions;
            // During coarse search allow imperfect alignment. Enforce coverage on final poses.
            int directions = flip ? negDirections : posDirections;
            if (verify && (supported < required || (regions & (regions - 1)) == 0 ||
                           (directions & (directions - 1)) == 0)) return -1;
            return Math.Min(1, (flip ? inverted : aligned) / Math.Sqrt(visible * (double)Math.Max(1, supported)));
        }

        // Each lane evaluates a neighboring center. Tap order and float rounding
        // match the scalar scorer; the caller only batches fully visible poses.
        internal FloatVector ShapeScores(float[] u, float[] v, int center)
        {
            var dot = FloatVector.Zero;
            foreach (ref readonly var t in taps.AsSpan())
            {
                int offset = center + t.Offset;
                var d = new FloatVector(u, offset) * t.U + new FloatVector(v, offset) * t.V;
                dot += polarity == 2 ? System.Numerics.Vector.Abs(d) : d;
            }
            if (polarity == 1) dot = System.Numerics.Vector.Abs(dot);
            return System.Numerics.Vector.Min(FloatVector.One, dot / new FloatVector(taps.Length));
        }

        internal double Score(Pixel[] image, int center)
        {
            if (shape)
            {
                if (allowBorder || partial) return VisibleScore(image, center);
                float dot = 0;
                foreach (var t in taps)
                {
                    var v = image[center + t.Offset];
                    float d = t.U * v.U + t.V * v.V;
                    dot += polarity == 2 ? Math.Abs(d) : d;
                }
                return Math.Min(1, (polarity == 1 ? Math.Abs(dot) : dot) / taps.Length);
            }
            double sum = 0, squares = 0, product = 0;
            foreach (var t in taps)
            {
                double v = image[center + t.Offset].U;
                sum += v;
                squares += v * v;
                product += v * t.U;
            }
            double variance = squares - sum * sum / taps.Length;
            return variance <= 0 || norm <= 0 ? -1 : Math.Min(1, (product - sum * mean) / Math.Sqrt(variance * norm));
        }
    }

    // Fit a parabola only around a valid, concave peak. Do not interpolate across a mask boundary.
    internal static double PeakShift(double left, double peak, double right)
    {
        double curvature = 2 * peak - left - right;
        if (left < -1 || right < -1 || peak < left || peak < right || curvature < 1e-7 || peak >= .999999) return 0;
        return Math.Clamp(.5 * (right - left) / curvature, -.5, .5);
    }

    internal enum Profile { Fast, Balanced, Accurate }
    internal readonly record struct Precision(double AngleStep, int Levels, bool SubPixel, Profile Mode,
        int Contrast = 0, string Grain = "AutoGrain", bool Partial = false, bool Border = false, int Visible = 70);

    // One search invocation only: never reuse gradients across frames or exposure retries.
    internal sealed class ImagePyramid(Mat image, bool shape, int contrast, Mat region, int radius, bool singleSearch) : IDisposable
    {
        private readonly List<Pixel[]> rented = [];

        public void Dispose()
        {
            foreach (var buffer in rented) System.Buffers.ArrayPool<Pixel>.Shared.Return(buffer);
            rented.Clear();
            levels.Clear();
            foreach (var (u, v) in planes.Values)
            {
                System.Buffers.ArrayPool<float>.Shared.Return(u);
                System.Buffers.ArrayPool<float>.Shared.Return(v);
            }
            planes.Clear();
        }

        private readonly Dictionary<int, (Pixel[] Data, Size Size)> levels = new();
        internal Size OriginalSize => image.Size();
        private readonly Dictionary<int, (float[] U, float[] V)> planes = [];

        // Split gradients once per level for all template sizes. Pad the last
        // vector so a 7-wide refinement row can use one 8-lane load.
        internal (float[] U, float[] V) Planes(int scale)
        {
            if (planes.TryGetValue(scale, out var cached)) return cached;
            var (data, size) = levels[scale];
            int count = checked(size.Width * size.Height);
            var pool = System.Buffers.ArrayPool<float>.Shared;
            var u = pool.Rent(count + FloatVector.Count);
            var v = pool.Rent(count + FloatVector.Count);
            planes[scale] = (u, v);
            for (int i = 0; i < count; i++)
            {
                u[i] = data[i].U;
                v[i] = data[i].V;
            }
            return (u, v);
        }

        internal (Pixel[] Data, Size Size) Get(int scale, List<Hit> seeds = null)
        {
            if (levels.TryGetValue(scale, out var level)) return level;
            using var resized = new Mat();
            if (scale > 1) Cv2.Resize(image, resized, new Size(), 1d / scale, 1d / scale, InterpolationFlags.Area);
            var source = scale == 1 ? image : resized;
            Rect? active = null;
            if (shape && region != null && scale == 1)
            {
                // All orientations, all requested scales and the bilinear refinement footprint.
                var centers = Cv2.BoundingRect(region);
                int x = Math.Max(0, centers.X - radius), y = Math.Max(0, centers.Y - radius);
                active = new Rect(x, y, Math.Min(image.Width, centers.Right + radius) - x,
                    Math.Min(image.Height, centers.Bottom + radius) - y);
            }
            Rect[] tiles = null;
            if (singleSearch && shape && region == null && seeds is { Count: > 0 } && source.Total() >= 262144)
            {
                // After the exhaustive first level, only the 7x7 refinement windows
                // can be visited. Cover every rotated tap plus final and subpixel offsets.
                const int side = 256;
                int margin = (radius + scale - 1) / scale + 6;
                int width = source.Width, height = source.Height;
                var blocks = new HashSet<Rect>();
                foreach (var seed in seeds)
                {
                    int cx = (int)seed.X / scale, cy = (int)seed.Y / scale;
                    for (int y = Math.Max(0, cy - margin) / side * side; y <= cy + margin && y < height; y += side)
                        for (int x = Math.Max(0, cx - margin) / side * side; x <= cx + margin && x < width; x += side)
                            blocks.Add(new Rect(x, y, Math.Min(side, width - x), Math.Min(side, height - y)));
                }
                tiles = blocks.ToArray();
            }
            // Large refinement layers are sparse. Each covered tile overwrites both
            // nonzero and zero gradients before any scoring workers can read it.
            Pixel[] buffer = null;
            // Fully populated levels can also be rented. Keep masked levels
            // zero-initialized outside their active rectangle.
            if (tiles != null || (shape && active == null && source.Total() >= 16384))
            {
                buffer = System.Buffers.ArrayPool<Pixel>.Shared.Rent(checked((int)source.Total()));
                rented.Add(buffer);
            }
            return levels[scale] = (Pixels(source, shape, contrast, active, tiles, buffer), source.Size());
        }
    }

    internal static List<Hit> Find(ImagePyramid pyramid, Mat model, Mat mask, Point[][] paths, bool shape,
        double start, double end, double minScore, double overlap, int maximum, string polarity, Precision precision, Mat valid, CancellationToken token, Action<Hit> observe)
    {
        if (!double.IsFinite(start) || !double.IsFinite(end) || start > end || start < -360 || end > 360 || end - start > 360)
            throw new ArgumentException("角度范围无效，起始角度应小于等于结束角度，跨度不超过 360°");
        var samples = Features(model, paths, shape, valid);
        var (coarse, fine, candidatesPerTarget, angleFactor) = precision.Mode switch
        {
            Profile.Fast => (48, 256, 3, 1.5),
            Profile.Accurate => (144, 1024, 10, .5),
            _ => (80, 512, 6, 1.0)
        };
        var coarseSamples = samples;
        if (shape)
        {
            // Thin dense contour runs in the first pass only. Keep different
            // gradient directions in each cell, then refine with the full model.
            int pitch = precision.Grain switch
            {
                "CoarseGrain" => 8,
                "MediumGrain" => 4,
                "FineGrain" => 1,
                "AutoGrain" => Math.Clamp((int)Math.Sqrt(samples.Length / 100d), 1, 8),
                _ => throw new ArgumentException("未知特征粒度")
            };
            if (pitch > 1)
            {
                var sparse = samples.DistinctBy(s => ((int)Math.Floor(s.X / pitch), (int)Math.Floor(s.Y / pitch),
                    (int)Math.Round(Math.Atan2(s.V, s.U) * 4 / Math.PI))).ToArray();
                if (sparse.Length >= Math.Min(24, samples.Length)) coarseSamples = sparse;
            }
            double density = precision.Grain switch
            {
                "CoarseGrain" => .65,
                "MediumGrain" => 1,
                "FineGrain" => 1.6,
                _ => Math.Clamp(Math.Sqrt(coarseSamples.Length / 240d), .8, 1.4)
            };
            coarse = (int)Math.Round(coarse * density);
            fine = (int)Math.Round(fine * density);
        }
        int mode = polarity switch { "Ignore Global Polarity" => 1, "Ignore Local Polarity" => 2, _ => 0 };
        int w = model.Width, h = model.Height;
        int imageWidth = pyramid.OriginalSize.Width, imageHeight = pyramid.OriginalSize.Height;
        int scale = 1;
        while (Math.Min(w, h) >= scale * 36 && scale < (1 << (precision.Levels - 1)) &&
            (precision.Border ? Math.Min(imageWidth, imageHeight) >= scale * 36 : imageWidth - w >= scale * 2 && imageHeight - h >= scale * 2)) scale *= 2;
        double step = precision.AngleStep > 0 ? precision.AngleStep : Math.Clamp(110.0 * scale / Math.Max(w, h), 1, 6) * angleFactor;
        int intervals = (int)Math.Ceiling((end - start) / step);
        var angles = Enumerable.Range(0, intervals + 1).Select(i => precision.AngleStep > 0
            ? Math.Min(end, start + i * step) : start + (end - start) * i / Math.Max(1, intervals)).ToList();
        if (start <= 0 && end >= 0 && !angles.Contains(0)) angles.Add(0);
        var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8) };
        List<Hit> seeds = [];
        Pixel[] full = null;
        float[] fullU = null, fullV = null;
        bool first = true;
        for (; scale >= 1; scale /= 2)
        {
            token.ThrowIfCancellationRequested();
            var (pixels, size) = pyramid.Get(scale, seeds);
            int width = size.Width, height = size.Height;
            if (scale == 1) full = pixels;
            using var reduced = new Mat();
            if (mask != null && scale > 1)
            {
                using var expanded = new Mat();
                using var box = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(scale * 2 + 1, scale * 2 + 1));
                Cv2.Dilate(mask, expanded, box);
                Cv2.Resize(expanded, reduced, size, 0, 0, InterpolationFlags.Nearest);
            }
            var allowed = scale > 1 && mask != null ? reduced : mask;
            var bounds = allowed == null ? new Rect(0, 0, width, height) : Cv2.BoundingRect(allowed);
            float[] u = null, v = null;
            if (shape && allowed == null && !precision.Border && !precision.Partial &&
                System.Numerics.Vector.IsHardwareAccelerated && width >= FloatVector.Count &&
                (first || (width * (long)height <= 1048576 && maximum <= 4)))
                (u, v) = pyramid.Planes(scale);
            if (scale == 1) (fullU, fullV) = (u, v);
            var groups = new List<Hit>[first ? angles.Count : seeds.Count];
            // Keep the best pose per spatial cell, then refine distinct positions and orientations.
            int cell = Math.Max(3, Math.Min(w, h) / (4 * scale));
            Parallel.For(0, groups.Length, options, index =>
            {
                var best = new Dictionary<(int, int), Hit>();
                Hit seed = first ? new(0, 0, angles[index], 0) : seeds[index];
                var candidates = first ? new[] { seed.Angle } : Enumerable.Range(-2, 5)
                    .Select(i => Math.Clamp(seed.Angle + i * step, start, end)).Distinct().ToArray();
                foreach (var angle in candidates)
                {
                    var k = new Kernel(first ? coarseSamples : samples, first ? coarse : scale > 1 ? coarse * 2 : fine, angle, scale, width, height, shape, mode, precision);
                    int x0 = Math.Max(k.Left, bounds.X), x1 = Math.Min(k.Right, bounds.Right - 1);
                    int y0 = Math.Max(k.Top, bounds.Y), y1 = Math.Min(k.Bottom, bounds.Bottom - 1);
                    if (!first)
                    {
                        int x = (int)seed.X / scale, y = (int)seed.Y / scale;
                        x0 = Math.Max(x0, x - 3); x1 = Math.Min(x1, x + 3);
                        y0 = Math.Max(y0, y - 3); y1 = Math.Min(y1, y + 3);
                    }
                    for (int y = y0; y <= y1; y++)
                    {
                        token.ThrowIfCancellationRequested();
                        ReadOnlySpan<byte> row = allowed == null ? default : allowed.AsRows<byte>()[y];
                        int vectorEnd = u == null ? x0 : x1 + 1;
                        var batch = FloatVector.Zero;
                        for (int x = x0; x <= x1; x++)
                        {
                            if (!row.IsEmpty && row[x] == 0) continue;
                            double score;
                            if (x < vectorEnd)
                            {
                                int lane = (x - x0) % FloatVector.Count;
                                if (lane == 0) batch = k.ShapeScores(u, v, y * width + x);
                                score = batch[lane];
                            }
                            else score = k.Score(pixels, y * width + x);
                            if (score <= 0) continue;
                            var key = (x / cell, y / cell);
                            if (!best.TryGetValue(key, out var old) || score > old.Score)
                                best[key] = new(x * scale, y * scale, angle, score);
                        }
                    }
                }
                groups[index] = best.Values.OrderByDescending(r => r.Score).Take(Math.Max(5, maximum * 2)).ToList();
            });
            seeds = [];
            foreach (var hit in groups.SelectMany(g => g).OrderByDescending(v => v.Score).ThenBy(v => Math.Abs(v.Angle)))
            {
                if (seeds.Any(v => Math.Abs(v.X - hit.X) < cell * scale && Math.Abs(v.Y - hit.Y) < cell * scale &&
                    Math.Abs(v.Angle - hit.Angle) < step * 1.5)) continue;
                seeds.Add(hit);
                if (seeds.Count >= Math.Max(4, maximum) * candidatesPerTarget) break;
            }
            if (seeds.Count == 0) return [];
            first = false;
            step /= 2;
        }
        // Evaluate full-resolution kernels independently, then publish in seed order
        // to preserve tie breaking and keep the observer on the calling thread.
        var verified = new Hit[seeds.Count];
        Parallel.For(0, seeds.Count, options, index =>
        {
            var seed = seeds[index];
            token.ThrowIfCancellationRequested();
            var best = seed with { Score = -1 };
            var nearby = new[] { seed.Angle, seed.Angle - step, seed.Angle + step, Math.Round(seed.Angle) };
            foreach (double angle in nearby.Distinct().OrderBy(a => Math.Abs(a)))
            {
                if (angle < start || angle > end) continue;
                var k = new Kernel(samples, 16384, angle, 1, imageWidth, imageHeight, shape, mode, precision);
                int left = Math.Max(k.Left, (int)seed.X - 1), right = Math.Min(k.Right, (int)seed.X + 1);
                if (left > right) continue;
                for (int y = Math.Max(k.Top, (int)seed.Y - 1); y <= Math.Min(k.Bottom, seed.Y + 1); y++)
                {
                    var row = fullU == null ? default : k.ShapeScores(fullU, fullV, y * imageWidth + left);
                    for (int x = left; x <= right; x++)
                    {
                        if (mask != null && mask.At<byte>(y, x) == 0) continue;
                        double score = fullU == null ? k.Score(full, y * imageWidth + x) : row[x - left];
                        if (score > best.Score || (score == best.Score && angle == best.Angle &&
                            Math.Abs(x - seed.X) + Math.Abs(y - seed.Y) < Math.Abs(best.X - seed.X) + Math.Abs(best.Y - seed.Y)))
                            best = new(x, y, angle, score);
                    }
                }
            }
            verified[index] = best;
        });
        var final = new List<Hit>();
        foreach (var best in verified)
        {
            if (best.Score >= 0) observe(best);
            if (best.Score >= minScore) final.Add(best);
        }
        var results = new List<Hit>();
        foreach (var hit in final.OrderByDescending(r => r.Score).ThenBy(r => Math.Abs(r.Angle)))
        {
            if (results.Any(v => Math.Max(0, w - Math.Abs(v.X - hit.X)) * Math.Max(0, h - Math.Abs(v.Y - hit.Y)) > overlap * w * h)) continue;
            results.Add(hit);
            if (results.Count >= maximum) break;
        }
        return results.Select(r =>
        {
            double dx = 0, dy = 0;
            if (precision.SubPixel)
            {
                token.ThrowIfCancellationRequested();
                var k = new Kernel(samples, 16384, r.Angle, 1, imageWidth, imageHeight, shape, mode, precision);
                int x = (int)r.X, y = (int)r.Y;
                double SampleAt(int u, int v) => u < k.Left || u > k.Right || v < k.Top || v > k.Bottom ||
                    (mask != null && mask.At<byte>(v, u) == 0) ? -2 : k.Score(full, v * imageWidth + u);
                dx = PeakShift(SampleAt(x - 1, y), r.Score, SampleAt(x + 1, y));
                dy = PeakShift(SampleAt(x, y - 1), r.Score, SampleAt(x, y + 1));
            }
            return r with { X = r.X + (w % 2) * .5 + dx, Y = r.Y + (h % 2) * .5 + dy };
        }).ToList();
    }
}

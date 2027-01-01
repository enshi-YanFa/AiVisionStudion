using OpenCvSharp;
using TemplateMatch.Kernel;
using FloatVector = System.Numerics.Vector<float>;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Template coordinates are relative to the center. Positive angles turn clockwise in image coordinates.</summary>
internal static partial class TemplateSearch
{
    internal readonly record struct Hit(double X, double Y, double Angle, double Score, double Scale = 1, double? VerticalScale = null)
    {
        internal double ScaleY => VerticalScale ?? Scale;
    }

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
    internal readonly record struct Pixel(float U, float V);

    internal readonly record struct Training(Point[][] Paths, double Sigma, string Mode, int Count,
        Point[][] Interior=null, int Missing=0, bool Recovered=false);
    internal const string NoFeatures = "有效区域内没有足够的稳定边缘。请扩大选区、调整降噪尺度或降低边缘阈值。";

    // Estimate noise inside the ROI. Sparse object edges should not trigger smoothing.
    private static double NoiseScale(Mat model, Mat valid)
    {
        using var median = new Mat();
        using var residual = new Mat();
        Cv2.MedianBlur(model, median, 3);
        Cv2.Absdiff(model, median, residual);
        using var changed = new Mat();
        Cv2.Threshold(residual, changed, 12, 255, ThresholdTypes.Binary);
        double fraction = Cv2.Mean(changed, valid).Val0 / 255;
        double sigma = fraction switch { > .42 => 4, > .28 => 3, > .16 => 1.5, _ => 0 };
        return Math.Min(sigma, Math.Min(model.Width, model.Height) / 80d);
    }

    internal static void Smooth(Mat source, Mat target, double sigma)
    {
        if (sigma > 0) Cv2.GaussianBlur(source, target, new Size(0, 0), sigma);
    }

    // Select after clipping. Never use the boundary of the binary mask as a training edge.
    internal static Training Train(Mat model, Mat valid, int high, int length, bool silhouette,
        int low, string mode, string filter, double manual)
    {
        double first = filter switch
        {
            "Adaptive" => NoiseScale(model, valid),
            "Disabled" => 0,
            "Gaussian" when double.IsFinite(manual) && manual is >= 0 and <= 10 => manual,
            _ => throw new ArgumentException("无效的降噪方式或尺度，σ 应为 0～10 px")
        };
        bool auto = mode == "AutoOutline";
        Training best = new([], first, mode, 0);
        double[] scales = filter == "Adaptive" && auto
            ? [first, first * .65, 0] : [first];
        foreach (double sigma in scales.Distinct())
        {
            using var blurred = new Mat();
            Smooth(model, blurred, sigma);
            var input = sigma > 0 ? blurred : model;
            var pixels = Pixels(input, true);
            foreach (var method in auto ? new[] { mode, "AllEdges" } : new[] { mode })
            {
                var paths = ExtractContours(input, high, length, silhouette, low, method, out var selected, valid);
                if (auto || valid != null)
                {
                    int w = model.Width, h = model.Height;
                    bool Border(Point q) => q.X == 0 || q.Y == 0 || q.X == w-1 || q.Y == h-1;
                    paths = paths.Where(c => c.Count(Border) < .9 * c.Length).ToArray();
                }
                paths = ClipPaths(paths, valid);
                var points = paths.SelectMany(c => c).Distinct()
                    .Where(q => pixels[q.Y * model.Width + q.X] != default).ToArray();
                int count = points.Length;
                if (method is "AutoOutline" or "EnhancedOutline" or "AllEdges" or "MainOutline")
                {
                    var all = method=="AllEdges" ? paths :
                        ClipPaths(ExtractContours(input,high,length,silhouette,low,"AllEdges",out _,valid),valid);
                    var interior = InteriorContours(all,input.Size(),valid);
                    if (interior.Length>0)
                    {
                        var initial = new Training(paths,sigma,selected,count,interior,MissingContours(points,interior));
                        if (!auto && method!="EnhancedOutline") return initial;
                        if (auto || initial.Missing*2>=interior.Length)
                        {
                            var choices = new List<Training> {initial};
                            void Consider(string kind,Point[][] candidate)
                            {
                                var active=candidate.SelectMany(c=>c).Distinct()
                                    .Where(q=>pixels[q.Y*model.Width+q.X]!=default).ToArray();
                                if(active.Length>=12)
                                    choices.Add(new(candidate,sigma,kind,active.Length,interior,MissingContours(active,interior)));
                            }
                            Consider("AllEdges",all);
                            if(auto)
                            {
                                string alternative=selected=="MainOutline"?"EnhancedOutline":"MainOutline";
                                Consider(alternative,ClipPaths(ExtractContours(input,high,length,silhouette,low,alternative,out _,valid),valid));
                            }
                            if(choices.Count>1)
                            {
                                // Among similarly discriminative sets, favor more independent
                                // gradient samples. Cap the bonus so noise cannot dominate.
                                int peak=choices.Max(t=>t.Count);
                                var winner=choices.Where(t=>t.Count>=12).OrderBy(t=>t.Missing)
                                    .ThenByDescending(t=>Distinctiveness(t.Paths,input.Size(),pixels)
                                        + .30*Math.Sqrt((double)t.Count/peak)).First();
                                return winner with {Recovered=winner.Missing<initial.Missing};
                            }
                        }
                        if(count>=12) return initial;
                    }
                }
                if (count > best.Count) best = new(paths, sigma, selected, count);
                if (!auto || (count >= 12 && points.Select(q =>
                        (4*q.X/model.Width, 4*q.Y/model.Height)).Distinct().Take(3).Count() >= 3))
                    return new(paths, sigma, selected, count);
                if (selected == "AllEdges") break;
            }
        }
        return best;
    }

    // The preview and the matcher use exactly the same contour selection.
    internal static Point[][] Contours(Mat model, int threshold, int length, bool silhouette, int low = 0, string extraction = "LegacyOutline")
        => ExtractContours(model, threshold, length, silhouette, low, extraction, out _);

    internal static Point[][] ExtractContours(Mat model, int threshold, int length, bool silhouette,
        int low, string extraction, out string selectedMode, Mat valid = null)
    {
        using var smooth = new Mat();
        using var edges = new Mat();
        Cv2.GaussianBlur(model, smooth, new Size(3, 3), 0.8);
        if (threshold < 0 || threshold > 1020 || low < 0 || low > 1020 || threshold > 0 && low > threshold)
            throw new ArgumentException("边缘阈值范围为 0～1020，低阈值不能大于高阈值");
        if (threshold == 0)
        {
            Cv2.MeanStdDev(smooth, out _, out var std, valid);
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
            var main = Silhouette(smooth, edges, length, extraction, weak, out selectedMode, valid);
            if (main.Length > 0 || extraction != "AutoOutline") return main;
        }
        selectedMode = "AllEdges";
        Cv2.FindContours(edges, out Point[][] paths, out _, RetrievalModes.List, ContourApproximationModes.ApproxNone);
        return paths.Where(c => c.Length >= 2 && Cv2.ArcLength(c, false) >= length).ToArray();
    }

    // Infer background polarity from the crop border. Only retain closed boundaries
    // of substantial foreground regions and holes, not internal surface gradients.
    private static Point[][] Silhouette(Mat smooth, Mat edges, int length, string extraction, double weak, out string selectedMode, Mat valid)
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
        // A closed background around the entire crop must not set the minimum
        // area for a masked part, or exclude holes that belong to that part.
        if (valid != null)
        {
            for (int i = 0; i < paths.Length; i++)
                if (!paths[i].Any(q => valid.At<byte>(q.Y, q.X) != 0))
                    areas[i] = 0;
        }
        double largest = areas.Max();
        using var support = new Mat();
        Cv2.Dilate(edges, support, kernel);
        var selected = new List<Point[]>();
        for (int i = 0; i < paths.Length; i++)
        {
            int parent = hierarchy[i].Parent;
            if (extraction == "OuterOnly" && parent >= 0) continue;
            if (parent >= 0 && valid != null && areas[parent] == 0) parent = -1;
            if (parent >= 0 && (hierarchy[parent].Parent >= 0 || areas[parent] < largest * .05)) continue;
            if (areas[i] < Math.Max(4, largest * (parent < 0 ? .05 : .01))) continue;
            var path = paths[i];
            if (Cv2.ArcLength(path, true) < length) continue;
            if (path.Count(q => support.At<byte>(q.Y, q.X) != 0) < path.Length * .5) continue;
            selected.Add(path);
        }
        return selected.ToArray();
    }

    private static Pixel[] Pixels(Mat image, bool shape, int contrast = 5, Rect? area = null, Rect[] tiles = null, Pixel[] buffer = null, float[] planeU=null, float[] planeV=null)
    {
        int height = image.Rows, width = image.Cols;
        var data = planeU!=null ? Array.Empty<Pixel>() : buffer ?? new Pixel[checked(height * width)];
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
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            void Normalize(int y)
            {
                int i = (active.Y + y) * width + active.X;
                var a = dx.AsRows<float>()[y];
                var b = dy.AsRows<float>()[y];
                int x=0;
                if(planeU!=null)
                {
                    var threshold=new FloatVector(contrast);
                    for(;x+FloatVector.Count<=active.Width;x+=FloatVector.Count,i+=FloatVector.Count)
                    {
                        var gx=new FloatVector(a.Slice(x));
                        var gy=new FloatVector(b.Slice(x));
                        var mag=System.Numerics.Vector.SquareRoot(gx*gx+gy*gy);
                        var keep=System.Numerics.Vector.GreaterThanOrEqual(mag,threshold);
                        System.Numerics.Vector.ConditionalSelect(keep,gx/mag,FloatVector.Zero).CopyTo(planeU,i);
                        System.Numerics.Vector.ConditionalSelect(keep,gy/mag,FloatVector.Zero).CopyTo(planeV,i);
                    }
                    for(;x<active.Width;x++,i++)
                    {
                        float mag=MathF.Sqrt(a[x]*a[x]+b[x]*b[x]);
                        planeU[i]=mag>=contrast?a[x]/mag:0;
                        planeV[i]=mag>=contrast?b[x]/mag:0;
                    }
                    return;
                }
                for (; x < active.Width; x++)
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
            // Preserve first occurrence order without hashing Point structs.
            if (data.Length <= 262144)
            {
                var seen = new bool[data.Length];
                foreach (var contour in contours)
                foreach (var p in contour)
                {
                    int index=p.Y*width+p.X;
                    if(seen[index]) continue;
                    seen[index]=true;
                    Add(p.X,p.Y);
                }
            }
            else foreach (var p in contours.SelectMany(c => c).Distinct()) Add(p.X, p.Y);
            if (samples.Count < 4) throw new ArgumentException(NoFeatures);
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
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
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
                int sample=i;
                if(taps.Length!=points.Length)
                {
                    int first = (int)((long)i * points.Length / taps.Length);
                    int next = (int)((long)(i + 1) * points.Length / taps.Length);
                    sample=first + (int)(unchecked((uint)i * 2654435769u) % (next - first));
                }
                var p=points[sample];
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
        internal void ScoreRows(float[] u,float[] v,int center,Span<FloatVector> rows)
        {
            int i=0;
            for(;i+3<=rows.Length;i+=3)
                GradientScore.ThreeRows(taps,polarity,u,v,center+i*imageWidth,imageWidth,rows.Slice(i,3));
            for(;i<rows.Length;i++) rows[i]=ShapeScores(u,v,center+i*imageWidth);
        }

        internal FloatVector ShapeScores(float[] u, float[] v, int center)
        {
            return GradientScore.Batch(taps,polarity,u,v,center);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal List<Hit> Scan(float[] u,float[] v,int x0,int x1,int y0,int y1,
            int cell,int scale,double angle,double cutoff,int keep,CancellationToken token)
        {
            var strip=new GradientScore.Cell[imageWidth/cell+1];
            // Maintain only the best cells. Earlier discovery wins tied scores.
            var peaks=new PriorityQueue<GradientScore.Cell,(float Score,int Order)>(keep);
            int order=0;
            for(int y=y0;y<=y1;y++)
            {
                token.ThrowIfCancellationRequested();
                GradientScore.Row(taps,polarity,u,v,imageWidth,x0,x1,y,cell,cutoff,strip,ref order);
                if(y!=y1 && (y+1)%cell!=0) continue;
                foreach(var winner in strip)
                {
                    if(winner.Score<=0) continue;
                    if(peaks.Count<keep) peaks.Enqueue(winner,(winner.Score,-winner.Order));
                    else if(winner.Score>=peaks.Peek().Score)
                        peaks.EnqueueDequeue(winner,(winner.Score,-winner.Order));
                }
                Array.Clear(strip);
            }
            var hits=new List<Hit>(peaks.Count);
            while(peaks.TryDequeue(out var h,out _))
                hits.Add(new Hit(h.X*scale,h.Y*scale,angle,h.Score));
            hits.Reverse();
            return hits;
        }

        internal double Score(Pixel[] image, int center, double floor=0)
        {
            if (shape)
            {
                if (allowBorder || partial) return VisibleScore(image, center);
                float dot = 0;
                // Normalized directions contribute at most one. Leave a conservative
                // allowance for single precision accumulation, including inverted poses.
                int check=floor>0 && taps.Length>=48 ? (int)(taps.Length*(1-.5*floor)) : taps.Length;
                for(int i=0;i<taps.Length;i++)
                {
                    if(i==check && (polarity==1 ? Math.Abs(dot) : dot) + (taps.Length-i)
                        + taps.Length*(.00001+taps.Length*1.3e-7) < floor*taps.Length) return -1;
                    ref readonly var t=ref taps[i];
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
    internal sealed class SearchStats
    {
        internal readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
        internal double Preparation, Pyramid, Coarse, Fine, Verify, SearchEnd;
        internal int Levels, Seeds, Verified, Scales, Local, Reused, Penalized;
        internal bool Trained;
        internal double Now => Clock.Elapsed.TotalMilliseconds;
        internal double ParallelMs;
        private double parallelWork;
        internal void MergeScale(SearchStats part)
        {
            Levels=Math.Max(Levels,part.Levels);
            Scales+=part.Scales; Seeds+=part.Seeds; Verified+=part.Verified;
            Local+=part.Local; Reused+=part.Reused;
            Pyramid+=part.Pyramid; Coarse+=part.Coarse; Fine+=part.Fine; Verify+=part.Verify;
            parallelWork+=part.Pyramid+part.Coarse+part.Fine+part.Verify;
        }
        public override string ToString() =>
            $"准备 {Preparation:F1} · "+
            (ParallelMs>0 ? $"并行搜索 {ParallelMs:F1} ms\n各尺度累计（含等待） " : "")+
            $"金字塔 {Pyramid:F1} · 粗搜 {Coarse:F1} · 精搜 {Fine:F1} · 验证 {Verify:F1} ms"+
            $"\n其他搜索及去重 {Math.Max(0,SearchEnd-Preparation-ParallelMs+parallelWork-Pyramid-Coarse-Fine-Verify):F1} · 输出 {Now-SearchEnd:F1} ms"+
            $"\n{Levels} 层 · {Scales} 个尺度（局部 {Local}）· 粗选 {Seeds} · 验证 {Verified}"+
            $"\n训练缓存{(Trained?"命中":"未命中")} · 复用 {Reused} 组尺度特征";
    }

    // A new training result owns a new path array. A replaced model or training
    // setting therefore invalidates every derived scale without retaining old images.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Point[][],ScaleFeatures> FeaturesByModel=new();
    private readonly record struct KernelKey(Size Image,Size Template,int Scale,int Count,
        double Angle,int Polarity,string Grain,bool Coarse);
    private sealed class ScaleFeatures
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<KernelKey,Kernel> projections=new();
        private int tapCount;
        internal Kernel Project(KernelKey key,Sample[] features,Precision precision)
        {
            if(projections.TryGetValue(key,out var cached)) return cached;
            var entry=new Kernel(features,key.Count,key.Angle,key.Scale,key.Image.Width,key.Image.Height,true,key.Polarity,precision);
            int weight=Math.Min(features.Length,key.Count)+12;
            if(Interlocked.Add(ref tapCount,weight)>650000 || !projections.TryAdd(key,entry))
                Interlocked.Add(ref tapCount,-weight);
            return entry;
        }

        private readonly Dictionary<Size,Sample[]> entries=new();
        private int total;
        internal bool Contains(Size size)
        {
            lock(entries) return entries.ContainsKey(size);
        }
        internal Sample[] Get(Mat model, Point[][] paths, Mat valid, SearchStats stats, Size? cachedSize)
        {
            lock(entries)
            {
                if(entries.TryGetValue(cachedSize ?? model.Size(),out var samples))
                {
                    stats.Reused++;
                    return samples;
                }
            }
            // Different scales can compute gradients independently.
            var computed=Features(model,paths,true,valid);
            lock(entries)
            {
                if(entries.TryGetValue(model.Size(),out var existing)) return existing;
                var samples=computed;
                if(entries.Count<128 && total+samples.Length<=250000)
                {
                    entries[model.Size()]=samples;
                    total+=samples.Length;
                }
                return samples;
            }
        }
    }

    // Size-specific samples are immutable and owned by the training cache.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Sample[],Sample[]> AutoSparse=new();
    private static Sample[] Thin(Sample[] samples,int pitch)
    {
        var sparse=samples.DistinctBy(s=>((int)Math.Floor(s.X/pitch),(int)Math.Floor(s.Y/pitch),
            (int)Math.Round(Math.Atan2(s.V,s.U)*4/Math.PI))).ToArray();
        return sparse.Length>=Math.Min(24,samples.Length)?sparse:samples;
    }

    internal static bool HasScale(Point[][] key, Size size)
        => FeaturesByModel.TryGetValue(key,out var cache) && cache.Contains(size);

    internal readonly record struct Precision(double AngleStep, int Levels, bool SubPixel, Profile Mode,
        int Contrast = 0, string Grain = "AutoGrain", bool Partial = false, bool Border = false, int Visible = 70, double CoarseScore = 0, double AngleOverlap = 180, SearchStats Stats = null, Point[][] Interior=null, Size? JointBase=null)
    {
        internal bool FastJoint=>JointBase.HasValue;
    }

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
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]
        internal (float[] U, float[] V) Planes(int scale)
        {
            if (planes.TryGetValue(scale, out var cached)) return cached;
            var (data, size) = levels[scale];
            int count = checked(size.Width * size.Height);
            var pool = System.Buffers.ArrayPool<float>.Shared;
            var u = pool.Rent(count + FloatVector.Count);
            var v = pool.Rent(count + FloatVector.Count);
            planes[scale] = (u, v);
            void Split(int part)
            {
                int end=(int)((long)count*(part+1)/8);
                for(int i=(int)((long)count*part/8);i<end;i++)
                {
                    u[i]=data[i].U;
                    v[i]=data[i].V;
                }
            }
            if(count>=262144) Parallel.For(0,8,Split);
            else for(int part=0;part<8;part++) Split(part);
            return (u, v);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]
        internal (Pixel[] Data, Size Size) Get(int scale, List<Hit> seeds = null, bool planesOnly=false)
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
            if(planesOnly && source.Width>=FloatVector.Count)
            {
                int n=checked((int)source.Total()+FloatVector.Count);
                var pool=System.Buffers.ArrayPool<float>.Shared;
                var u=pool.Rent(n);
                var v=pool.Rent(n);
                planes[scale]=(u,v);
                return levels[scale]=(Pixels(source,true,contrast,planeU:u,planeV:v),source.Size());
            }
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

    internal static void TrimWeak(List<Hit> seeds,double gate)
    {
        if(seeds.Count<=4 || gate<=0) return;
        if(seeds.Count(h=>h.Score>=gate)<4)
            gate=seeds.OrderByDescending(h=>h.Score).ElementAt(3).Score;
        seeds.RemoveAll(h=>h.Score<gate);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    internal static List<Hit> Find(ImagePyramid pyramid, Mat model, Mat mask, Point[][] paths, bool shape,
        double start, double end, double minScore, double overlap, int maximum, string polarity, Precision precision, Mat valid, CancellationToken token, Action<Hit> observe,
        Point[][] trainingKey=null, List<Hit> localSeeds=null, List<Hit> coarseOutput=null, Size? cachedSize=null, int workers=0)
    {
        if (!double.IsFinite(start) || !double.IsFinite(end) || start > end || start < -360 || end > 360 || end - start > 360)
            throw new ArgumentException("角度范围无效，起始角度应小于等于结束角度，跨度不超过 360°");
        var stats=precision.Stats;
        var cache=shape && trainingKey!=null && stats!=null ? FeaturesByModel.GetValue(trainingKey,_=>new ScaleFeatures()) : null;
        var samples=cache?.Get(model,paths,valid,stats,cachedSize) ?? Features(model,paths,shape,valid);
        var projections=precision.FastJoint ? cache : null;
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
                coarseSamples=precision.Grain=="AutoGrain" && trainingKey!=null
                    ? AutoSparse.GetValue(samples,s=>Thin(s,pitch)) : Thin(samples,pitch);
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
        int w = cachedSize?.Width ?? model.Width, h = cachedSize?.Height ?? model.Height;
        int imageWidth = pyramid.OriginalSize.Width, imageHeight = pyramid.OriginalSize.Height;
        int scale = 1;
        while (Math.Min(w, h) >= scale * 36 && scale < (1 << (precision.Levels - 1)) &&
            (precision.Border ? Math.Min(imageWidth, imageHeight) >= scale * 36 : imageWidth - w >= scale * 2 && imageHeight - h >= scale * 2)) scale *= 2;
        double step = precision.AngleStep > 0 ? precision.AngleStep : Math.Clamp(110.0 * scale / Math.Max(w, h), 1, 6) * angleFactor;
        int intervals = (int)Math.Ceiling((end - start) / step);
        var angles = Enumerable.Range(0, intervals + 1).Select(i => precision.AngleStep > 0
            ? Math.Min(end, start + i * step) : start + (end - start) * i / Math.Max(1, intervals)).ToList();
        if (start <= 0 && end >= 0 && !angles.Contains(0)) angles.Add(0);
        var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = workers>0 ? workers : Math.Min(Environment.ProcessorCount, precision.FastJoint?14:8) };
        if(stats!=null)
        {
            stats.Scales++;
            stats.Levels=Math.Max(stats.Levels,1+System.Numerics.BitOperations.Log2((uint)scale));
            if(localSeeds!=null) stats.Local++;
        }
        List<Hit> seeds = localSeeds ?? [];
        Pixel[] full = null;
        float[] fullU = null, fullV = null;
        bool first = localSeeds==null;
        for (; scale >= 1; scale /= 2)
        {
            token.ThrowIfCancellationRequested();
            var started=stats?.Now ?? 0;
            // This path needs no scalar pixels (subpixel interpolation still does).
            bool planesOnly=precision.FastJoint && !precision.SubPixel && maximum>=8 &&
                System.Numerics.Vector.IsHardwareAccelerated;
            var (pixels, size) = pyramid.Get(scale, seeds,planesOnly);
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
                (first || maximum>=8 || width * (long)height <= 1048576))
                (u, v) = pyramid.Planes(scale);
            if (scale == 1) (fullU, fullV) = (u, v);
            if(stats!=null) { stats.Pyramid+=stats.Now-started; started=stats.Now; }
            var kernels=first || seeds.Count<12 ? null :
                new System.Collections.Concurrent.ConcurrentDictionary<double,Kernel>(options.MaxDegreeOfParallelism,31);
            int level=scale;
            Kernel Create(double angle)
            {
                var features=first?coarseSamples:samples;
                int count=first?coarse:level>1?coarse*2:fine;
                return projections?.Project(new(size,new Size(w,h),level,count,angle,mode,precision.Grain,first),features,precision)
                    ?? new Kernel(features,count,angle,level,width,height,shape,mode,precision);
            }
            // Split long scans at cell boundaries so narrow angle ranges can use
            // the available workers without merging partial cells.
            int bands=first && u!=null && width*height>=65536 ?
                Math.Clamp((options.MaxDegreeOfParallelism*2+angles.Count-1)/angles.Count,1,8) : 1;
            var groups = new List<Hit>[first ? angles.Count*bands : seeds.Count];
            // Keep the best pose per spatial cell, then refine distinct positions and orientations.
            int cell = Math.Max(3, Math.Min(w, h) / (4 * scale));
            Parallel.For(0, groups.Length, options, index =>
            {
                var best = first && u!=null ? null : new Dictionary<(int, int), Hit>(4);
                Hit seed = first ? new(0, 0, angles[index/bands], 0) : seeds[index];
                Span<FloatVector> window=stackalloc FloatVector[7];
                double previousAngle=double.NaN;
                int extent=first?0:2;
                for(int j=-extent;j<=extent;j++)
                {
                    double angle=first?seed.Angle:Math.Clamp(seed.Angle+j*step,start,end);
                    if(angle==previousAngle) continue;
                    previousAngle=angle;
                    var k = kernels==null ? Create(angle) : kernels.GetOrAdd(angle,Create);
                    int x0 = Math.Max(k.Left, bounds.X), x1 = Math.Min(k.Right, bounds.Right - 1);
                    int y0 = Math.Max(k.Top, bounds.Y), y1 = Math.Min(k.Bottom, bounds.Bottom - 1);
                    if(first && u!=null)
                    {
                        if(bands>1)
                        {
                            int band=index%bands, rows=(height+cell-1)/cell;
                            y0=Math.Max(y0,band*rows/bands*cell);
                            y1=Math.Min(y1,(band+1)*rows/bands*cell-1);
                        }
                        groups[index]=k.Scan(u,v,x0,x1,y0,y1,cell,scale,angle,scale>1?precision.CoarseScore:0,
                            Math.Max(5,maximum*2),token);
                        return;
                    }
                    if (!first)
                    {
                        int x = (int)seed.X / scale, y = (int)seed.Y / scale;
                        x0 = Math.Max(x0, x - 3); x1 = Math.Min(x1, x + 3);
                        y0 = Math.Max(y0, y - 3); y1 = Math.Min(y1, y + 3);
                    }
                    if(u!=null && x0<=x1 && y0<=y1 && x1-x0<FloatVector.Count)
                    {
                        token.ThrowIfCancellationRequested();
                        double floor=scale>1 ? precision.CoarseScore : 0;
                        k.ScoreRows(u,v,y0*width+x0,window.Slice(0,y1-y0+1));
                        for(int y=y0;y<=y1;y++)
                        {
                            var scores=window[y-y0];
                            int cx=x0/cell;
                            for(int x=x0;x<=x1;cx++)
                            {
                                int stop=Math.Min(x1,(cx+1)*cell-1);
                                float top=0;
                                int at=x;
                                for(;x<=stop;x++)
                                {
                                    float score=scores[x-x0];
                                    if(score>top) { top=score; at=x; }
                                }
                                if(top==0 || top<floor) continue;
                                var key=(cx,y/cell);
                                if(!best.TryGetValue(key,out var old) || top>old.Score)
                                    best[key]=new(at*scale,y*scale,angle,top);
                            }
                        }
                        continue;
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
                            else score = k.Score(pixels, y * width + x, scale>1 ? precision.CoarseScore : 0);
                            if (score <= 0 || shape && scale > 1 && score < precision.CoarseScore) continue;
                            var key = (x / cell, y / cell);
                            if (!best.TryGetValue(key, out var old) || score > old.Score)
                                best[key] = new(x * scale, y * scale, angle, score);
                        }
                    }
                }
                // Stable ordering, without a LINQ sorter for each small neighborhood.
                if(!first && best.Count<=5)
                {
                    var list=new List<Hit>(best.Count);
                    foreach(var hit in best.Values)
                    {
                        int at=list.Count;
                        while(at>0 && list[at-1].Score<hit.Score) at--;
                        list.Insert(at,hit);
                    }
                    groups[index]=list;
                }
                else groups[index] = best.Values.OrderByDescending(r => r.Score).Take(Math.Max(5, maximum * 2)).ToList();
            });
            if(bands>1)
            {
                int keep=Math.Max(5,maximum*2);
                groups=groups.Chunk(bands).Select(g=>g.SelectMany(b=>b)
                    .OrderByDescending(h=>h.Score).Take(keep).ToList()).ToArray();
            }
            seeds = [];
            var ranked = groups.SelectMany(g => g).OrderByDescending(v => v.Score).ThenBy(v => Math.Abs(v.Angle)).ToArray();
            // Reserve a portion of the beam for separate locations on repeated parts.
            if (shape && maximum > 1)
            {
                int spacing = cell * scale * 2;
                seeds.AddRange(ranked.DistinctBy(h => ((int)h.X / spacing, (int)h.Y / spacing))
                    .Take(Math.Min(maximum * 2, Math.Max(4, maximum) * candidatesPerTarget / 3)));
            }
            // Exact same suppression and ranking. Only neighboring buckets can overlap.
            int span=cell*scale;
            var buckets=new Dictionary<(int,int),List<Hit>>();
            void Remember(Hit h)
            {
                var key=((int)h.X/span,(int)h.Y/span);
                if(!buckets.TryGetValue(key,out var list)) buckets[key]=list=[];
                list.Add(h);
            }
            bool Overlaps(Hit h)
            {
                int x=(int)h.X/span, y=(int)h.Y/span;
                for(int j=y-1;j<=y+1;j++)
                    for(int i=x-1;i<=x+1;i++)
                        if(buckets.TryGetValue((i,j),out var list))
                            foreach(var v in list)
                                if(Math.Abs(v.X-h.X)<span && Math.Abs(v.Y-h.Y)<span &&
                                    Math.Abs(v.Angle-h.Angle)<step*1.5) return true;
                return false;
            }
            foreach(var seed in seeds) Remember(seed);
            foreach (var hit in ranked)
            {
                if (Overlaps(hit)) continue;
                seeds.Add(hit);
                Remember(hit);
                if (seeds.Count >= Math.Max(4, maximum) * candidatesPerTarget) break;
            }
            if(first) coarseOutput?.AddRange(seeds);
            if(precision.FastJoint && seeds.Count>4 && precision.JointBase!=new Size(w,h))
            {
                // The fast joint search has neighboring scales as a second
                // source of positions. Keep a floor of distinct hypotheses.
                double gate=scale==1 ? minScore-.18 : Math.Min(.27,minScore*.46);
                TrimWeak(seeds,gate);
            }
            if(stats!=null)
            {
                if(first) { stats.Coarse+=stats.Now-started; stats.Seeds+=seeds.Count; }
                else stats.Fine+=stats.Now-started;
            }
            if (seeds.Count == 0) return [];
            first = false;
            step /= 2;
        }
        // Evaluate full-resolution kernels independently, then publish in seed order
        // to preserve tie breaking and keep the observer on the calling thread.
        var verifyStart=stats?.Now ?? 0;
        var verified = new Hit[seeds.Count];
        var verifyKernels=seeds.Count>=12 && samples.Length<=2048 ?
            new System.Collections.Concurrent.ConcurrentDictionary<double,Kernel>(options.MaxDegreeOfParallelism,31) : null;
        Kernel VerifyKernel(double angle)=>projections?.Project(new(new Size(imageWidth,imageHeight),new Size(w,h),1,16384,angle,mode,precision.Grain,false),samples,precision)
            ?? new Kernel(samples,16384,angle,1,imageWidth,imageHeight,shape,mode,precision);
        Parallel.For(0, seeds.Count, options, index =>
        {
            var seed = seeds[index];
            token.ThrowIfCancellationRequested();
            var best = seed with { Score = -1 };
            Span<FloatVector> rows=stackalloc FloatVector[3];
            var nearby = new[] { seed.Angle, seed.Angle - step, seed.Angle + step, Math.Round(seed.Angle) };
            foreach (double angle in nearby.Distinct().OrderBy(a => Math.Abs(a)))
            {
                if (angle < start || angle > end) continue;
                var k = verifyKernels==null ? VerifyKernel(angle) : verifyKernels.GetOrAdd(angle,VerifyKernel);
                int left = Math.Max(k.Left, (int)seed.X - 1), right = Math.Min(k.Right, (int)seed.X + 1);
                if (left > right) continue;
                int top=Math.Max(k.Top,(int)seed.Y-1), bottom=Math.Min(k.Bottom,(int)seed.Y+1);
                if(top>bottom) continue;
                if(fullU!=null) k.ScoreRows(fullU,fullV,top*imageWidth+left,rows.Slice(0,bottom-top+1));
                for (int y=top;y<=bottom;y++)
                {
                    var row = fullU == null ? default : rows[y-top];
                    for (int x = left; x <= right; x++)
                    {
                        if (mask != null && mask.At<byte>(y, x) == 0) continue;
                        double score = fullU == null ? k.Score(full, y * imageWidth + x,best.Score) : row[x - left];
                        if (score > best.Score || (score == best.Score && angle == best.Angle &&
                            Math.Abs(x - seed.X) + Math.Abs(y - seed.Y) < Math.Abs(best.X - seed.X) + Math.Abs(best.Y - seed.Y)))
                            best = new(x, y, angle, score);
                    }
                }
            }
            verified[index] = best;
        });
        if(stats!=null) { stats.Verify+=stats.Now-verifyStart; stats.Verified+=seeds.Count; }
        var final = new List<Hit>();
        foreach (var best in verified)
        {
            if (best.Score >= 0) observe(best);
            if (best.Score >= minScore) final.Add(best);
        }
        var results = new List<Hit>();
        foreach (var hit in final.OrderByDescending(r => r.Score).ThenBy(r => Math.Abs(r.Angle)))
        {
            if (results.Any(v => Math.Abs(Math.IEEERemainder(v.Angle - hit.Angle, 360)) <= precision.AngleOverlap &&
                Math.Max(0, w - Math.Abs(v.X - hit.X)) * Math.Max(0, h - Math.Abs(v.Y - hit.Y)) > overlap * w * h)) continue;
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

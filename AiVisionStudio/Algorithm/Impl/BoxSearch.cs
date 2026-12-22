using System.Globalization;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>框内找线和找圆共用的输入与结果。坐标按像素中心计，方向跟随搜索框旋转。</summary>
internal static partial class BoxSearch
{
    internal const string Line = "Basic Line Find", Circle = "Basic Circle Find";
    internal const string Mode = "Find Mode", BoxMode = "框选查找", Legacy = "卡尺查找", Region = "Search Box";
    internal const string Step = "明暗分界", Ridge = "细线中心", Up = "Dark -> Bright", Down = "Bright -> Dark";
    internal static bool Enabled(ParamBag p) => p.Str(Mode) == BoxMode;
    internal static bool Supports(string driver) => driver is Line or Circle;
    internal static int Sign(string polarity) => polarity switch
    {
        Up or "由暗到亮" => 1,
        Down or "由亮到暗" => -1,
        _ => 0
    };
    internal static string Transition(double signed) => signed > 0 ? "由暗到亮" : "由亮到暗";

    internal readonly record struct Box(Point2d Center, double Width, double Height, double Rotation)
    {
        public Point2d X => Unit(Rotation);
        public Point2d Y => Normal(X);
        internal static Box Read(ParamBag p)
        {
            var group = p.Group(Region);
            var rect = group?.GetValueOrDefault("rect2d") as IReadOnlyDictionary<string, object> ?? group;
            double Value(string section, string field)
            {
                var d = section == null ? rect : rect?.GetValueOrDefault(section) as IReadOnlyDictionary<string, object>;
                return double.TryParse(d?.GetValueOrDefault(field)?.ToString(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out double v) ? v : 0;
            }
            return new(new(Value("Center", "X"), Value("Center", "Y")), Value("Size", "Width"),
                Value("Size", "Height"), Value(null, "Rotation"));
        }
    }

    internal sealed record Settings(bool IsCircle, Box Area, string Direction, int Polarity, string Selection,
        double MinContrast, int Filter, int Samples, double MinCoverage, double MaxError, double Scale,
        double MinRadius, double MaxRadius, double MinLength, double Angle, double Tolerance, bool Thin,
        int Index, int Limit)
    {
        internal static Settings Read(ParamBag p, bool circle, Box? draft = null) =>
            new(circle, draft ?? Box.Read(p), p.Str("Search Direction", circle ? "Forward" : "Auto"),
                Sign(p.Str("Polarity")), p.Str("Selection", "Best"), Math.Max(0, p.Dbl("Min Contrast")),
                Math.Clamp(p.Int("Filter Width", 3), 1, 51), Math.Clamp(p.Int("Search Samples", 120), 12, 720),
                p.Dbl("Min Coverage") > 0 ? Math.Clamp(p.Dbl("Min Coverage"), 1, 100) / 100 :
                    !circle && p.Str("Line Feature") == Ridge ? .50 : .80, Math.Max(0, p.Dbl("Max Fit Error")),
                Math.Clamp(p.Dbl("Edge Scale"), 0, 256), Math.Max(0, p.Dbl("Min Radius", 4)), Math.Max(0, p.Dbl("Max Radius")),
                Math.Max(0, p.Dbl("Min Length")), p.Dbl("Target Angle"), Math.Clamp(p.Dbl("Angle Tolerance", 90), 0, 90),
                !circle && p.Str("Line Feature") == Ridge, Math.Max(0, p.Int("Candidate Index")),
                Math.Clamp(p.Int("Max Candidates", 12), 1, 100));

        public Point2d Axis(Point2d n) => Direction switch
        {
            "Forward" => new(0, 1),
            "Backward" => new(0, -1),
            "LeftToRight" => new(1, 0),
            "RightToLeft" => new(-1, 0),
            _ => Math.Abs(n.X) > Math.Abs(n.Y) ? new(1, 0) : new(0, 1)
        };
        public int RadialSign => Direction == "Backward" ? -1 : 1;
        public bool InAngle(double a) => Math.Abs(Math.IEEERemainder(a - Angle, 180)) <= Tolerance + 1e-7;
        public bool Accept(double change) => Math.Abs(change) >= MinContrast && change != 0 &&
            (Polarity == 0 || Math.Sign(change) == Polarity);
    }

    internal sealed record Match(PairFeature Shape, Point2d[] Points, double Change, double Coverage,
        double Error, double Score, double Order, Point2d Scan, int Half)
    {
        internal SegmentObj Segment => new() { X1 = Shape.A.X, Y1 = Shape.A.Y, X2 = Shape.B.X, Y2 = Shape.B.Y };
        internal CircleObj CircleObject => new() { CenterX = Shape.A.X, CenterY = Shape.A.Y, Radius = Shape.Radius };
        internal string Info => (Shape.IsCircle
            ? $"圆心 ({Shape.A.X:0.00}, {Shape.A.Y:0.00})   R {Shape.Radius:0.00} px   取样半距 {Half} px"
            : $"角度 {Segment.Angle:0.00}°   长度 {Shape.Length:0.00} px   取样半距 {Half} px")
            + $"   {Transition(Change)}   对比度 {Math.Abs(Change):0.0}   覆盖 {Coverage:P0}   RMS {Error:0.00} px";
    }

    internal sealed record Result(Settings Options, Match[] Candidates, string Error)
    {
        public int Number => Math.Max(1, Options.Index);
        public Match Selected => Candidates.Length < Number ? null : Candidates[Number - 1];
        public string Message => Error ?? (Selected == null
            ? Candidates.Length == 0 ? "框内没有符合条件的目标" : $"只有 {Candidates.Length} 个候选，请调整候选序号"
            : $"第 {Number}/{Candidates.Length} 个   {Selected.Info}");
    }

    // Clone only the requested pixels. The preview can then outlive a camera frame safely.
    internal sealed class Crop(Mat gray, Point2d origin, Point2d axis) : IDisposable
    {
        internal Mat Gray { get; } = gray;
        internal Point2d Rotate(Point2d p) => axis * p.X + Normal(axis) * p.Y;
        internal Point2d Map(Point2d p) => origin + Rotate(p);
        public void Dispose() => Gray.Dispose();
    }

    internal static Crop Capture(Mat src, Settings settings)
    {
        var box = settings.Area;
        if (!(box.Width >= 10 && box.Height >= 10))
            throw new ArgumentException("请在图像上框选至少 10 × 10 px 的范围");
        if (settings.IsCircle && settings.MaxRadius > 0 && settings.MaxRadius < settings.MinRadius)
            throw new ArgumentException("最大半径不能小于最小半径");
        if (!double.IsFinite(box.Width + box.Height + box.Rotation + box.Center.X + box.Center.Y))
            throw new ArgumentException("搜索框参数无效");
        var x = box.X;
        var y = box.Y;
        var c = box.Center;
        if (Math.Abs(Math.IEEERemainder(box.Rotation, 360)) < 1e-8)
        {
            int l = (int)Math.Clamp(Math.Ceiling(c.X - box.Width / 2), 0, src.Width);
            int t = (int)Math.Clamp(Math.Ceiling(c.Y - box.Height / 2), 0, src.Height);
            int r = (int)Math.Clamp(Math.Floor(c.X + box.Width / 2) + 1, 0, src.Width);
            int b = (int)Math.Clamp(Math.Floor(c.Y + box.Height / 2) + 1, 0, src.Height);
            if (r - l < 10 || b - t < 10) throw new ArgumentException("搜索框超出图像，请移回图内");
            using var cut = new Mat(src, new Rect(l, t, r - l, b - t));
            return new(Img.ToGray8(cut), new(l, t), new(1, 0));
        }
        var halfW = (Math.Abs(x.X) * box.Width + Math.Abs(y.X) * box.Height) / 2;
        var halfH = (Math.Abs(x.Y) * box.Width + Math.Abs(y.Y) * box.Height) / 2;
        if (c.X < halfW - 0.5 || c.Y < halfH - 0.5 || c.X + halfW > src.Width || c.Y + halfH > src.Height)
            throw new ArgumentException("请将旋转框四个角都移到图像内");
        // Inset by sqrt(2) to keep all four interpolation taps inside the rotated rectangle.
        int w = (int)Math.Floor(box.Width - 2 * Math.Sqrt(2)) + 1, h = (int)Math.Floor(box.Height - 2 * Math.Sqrt(2)) + 1;
        var o = c - x * ((w - 1) * .5) - y * ((h - 1) * .5);
        using var transform = new Mat(2, 3, MatType.CV_64FC1);
        transform.SetArray(new[] { x.X, y.X, o.X, x.Y, y.Y, o.Y });
        using var warped = new Mat();
        Cv2.WarpAffine(src, warped, transform, new Size(w, h), InterpolationFlags.Linear | InterpolationFlags.WarpInverseMap);
        return new(Img.ToGray8(warped), o, x);
    }

    internal static Result Find(Crop crop, Settings s, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var image = new Field(crop.Gray, s.Filter, token);
        string rejection = null;
        var matches = s.IsCircle ? Circles(image, s, token, out rejection) : Lines(image, s, token, out rejection);
        var sorted = s.Selection switch
        {
            "First" => matches.OrderBy(m => m.Order),
            "Last" => matches.OrderByDescending(m => m.Order),
            "Strongest" => matches.OrderByDescending(m => Math.Abs(m.Change)),
            "Nearest" => matches.OrderBy(m => m.Shape.Middle.DistanceTo(image.Center)),
            "Largest" => matches.OrderByDescending(m => s.IsCircle ? m.Shape.Radius : m.Shape.Length),
            _ => matches.OrderByDescending(m => m.Score)
        };
        Match ToImage(Match m)
        {
            var f = m.Shape;
            var a = crop.Map(f.A);
            var b = crop.Map(f.B);
            if (!f.IsCircle && b.X < a.X - 1e-8) (a, b) = (b, a);
            return m with { Shape = new(a, b, f.Radius), Points = m.Points.Select(crop.Map).ToArray(), Scan = crop.Rotate(m.Scan) };
        }
        string error = matches.Count == 0 && rejection != null
            ? (s.IsCircle ? "框内没有符合条件的圆 · " : "框内没有符合条件的线 · ") + rejection : null;
        return new(s, sorted.Take(s.Limit).Select(ToImage).ToArray(), error);
    }

    internal static Point2d Normal(Point2d v) => new(-v.Y, v.X);
    private static Point2d Unit(double degrees)
    {
        var (sin, cos) = Math.SinCos(degrees * Math.PI / 180);
        return new(cos, sin);
    }
    private static double Median(IEnumerable<double> numbers)
    {
        var arr = numbers.ToArray();
        if (arr.Length == 0) return 0;
        Array.Sort(arr);
        return .5 * (arr[arr.Length / 2] + arr[(arr.Length - 1) / 2]);
    }

    /// <summary>All subsequent filtering and interpolation is local to the detached crop.</summary>
    private sealed class Field
    {
        internal readonly int W, H;
        internal readonly float[] Pixels;
        internal readonly double Noise;
        internal readonly Point2d Center;
        internal Field(Mat gray, int filter, CancellationToken token)
        {
            W = gray.Width; H = gray.Height;
            Center = new((W - 1) * .5, (H - 1) * .5);
            var values = new float[checked(W * H)];
            using var raw = Mat.FromPixelData(H, W, MatType.CV_32FC1, values);
            gray.ConvertTo(raw, MatType.CV_32FC1);
            // Median of first differences is insensitive to isolated scratches and edges.
            var bins = new int[256];
            int step = Math.Max(1, values.Length / 20000), count = 0;
            for (int i = 1; i < values.Length; i += step)
                if (i % W != 0) { bins[(int)Math.Abs(values[i] - values[i - 1])]++; count++; }
            int k = 0;
            for (int sum = 0; k < 255 && sum + bins[k] < count / 2; k++) sum += bins[k];
            Noise = k / 0.954;
            token.ThrowIfCancellationRequested();
            if (filter > 1)
            {
                int side = filter | 1;
                Cv2.GaussianBlur(raw, raw, new Size(side, side), 0);
            }
            Pixels = values;
        }
        internal Mat Reduced(int target, out double scale)
        {
            scale = Math.Max(1, Math.Max(W, H) / (double)target);
            using var data = Mat.FromPixelData(H, W, MatType.CV_32FC1, Pixels);
            var small = new Mat();
            Cv2.Resize(data, small, new Size(Math.Max(2, (int)Math.Round(W / scale)), Math.Max(2, (int)Math.Round(H / scale))), 0, 0, InterpolationFlags.Area);
            return small;
        }
        internal bool Inside(Point2d q) => q.X >= 0 && q.Y >= 0 && q.X <= W - 1 && q.Y <= H - 1;
        // Caller ensures the sample falls inside this convex crop.
        internal double At(Point2d q)
        {
            int x = Math.Clamp((int)q.X, 0, W - 2), y = Math.Clamp((int)q.Y, 0, H - 2);
            double rx = q.X - x, ry = q.Y - y;
            int i = y * W + x;
            var v = Pixels;
            return (v[i] + rx * (v[i + 1] - v[i])) * (1 - ry) + (v[i + W] + rx * (v[i + W + 1] - v[i + W])) * ry;
        }
    }
}

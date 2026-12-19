using System.Text.Json;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;
using ZXing;
using ZXing.Common;

// dotnet run --project Tests/CodeReader
internal static class Program
{
    private static readonly CodeReaderOp Reader = new("Basic 2D Code Reader");
    private const string Payload = "CAM-12345";

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void Main()
    {
        CompareRotations();
        CompareBitmaps();
        CheckMiss();
        CheckRotatedCodes();
        Console.WriteLine("QR binarization, full search, small rotated codes and concurrent reads passed.");
    }

    private static void CompareRotations()
    {
        var type = typeof(CodeReaderOp).Assembly.GetType("AiVisionStudio.Algorithm.Impl.QrRotationSource", true);
        var random = new Random(311);
        foreach (var (w, h) in new[] { (5, 2), (127, 101), (1024, 611) })
        {
            // A non-contiguous ROI exercises both the original stride and the white border.
            using var parent = new Mat(h + 4, w + 9, MatType.CV_8UC1, Scalar.Black);
            using var input = new Mat(parent, new Rect(3, 1, w, h));
            for (int y = 0; y < h; y++) random.NextBytes(input.RowSpan<byte>(y));
            using var source = (IDisposable)Activator.CreateInstance(type, input, true);
            var render = type.GetMethod("Render").CreateDelegate<Action<Mat, int, int, byte[]>>(source);
            double cx = (w - 1) / 2d, cy = (h - 1) / 2d;
            var pixels = new byte[(w + h + 1) * (w + h + 1)];
            for (int angle = 1; angle < 360; angle += w > 128 ? 37 : 1)
            {
                using var matrix = Cv2.GetRotationMatrix2D(new Point2f((float)cx, (float)cy), angle, 1);
                double c = matrix.At<double>(0, 0), s = matrix.At<double>(0, 1);
                int width = (int)Math.Ceiling(w * Math.Abs(c) + h * Math.Abs(s));
                int height = (int)Math.Ceiling(w * Math.Abs(s) + h * Math.Abs(c));
                matrix.Set(0, 2, (width - 1) / 2d - c * cx - s * cy);
                matrix.Set(1, 2, (height - 1) / 2d + s * cx - c * cy);
                using var expected = new Mat();
                Cv2.WarpAffine(input, expected, matrix, new Size(width, height),
                    InterpolationFlags.Linear, BorderTypes.Constant, Scalar.White);
                pixels[width * height] = 73;
                render(matrix, width, height, pixels);
                Check(expected.AsSpan<byte>().SequenceEqual(pixels.AsSpan(0, width * height)) && pixels[width * height] == 73,
                    $"Rotation differs for {w}x{h} at {angle} degrees");
            }
        }
    }

    private static void CompareBitmaps()
    {
        // Use the installed ZXing version as the reference, including overlapping border blocks.
        var create = typeof(CodeReaderOp).Assembly.GetType("AiVisionStudio.Algorithm.Impl.QrBlockBinarizer", true)
            .GetMethod("Create").CreateDelegate<Func<LuminanceSource, Binarizer>>();
        var random = new Random(7759);
        foreach (int width in new[] { 39, 40, 41, 47, 63, 64, 65, 71, 104, 233, 1025 })
        foreach (int height in new[] { 40, 43, 47, 48, 53, 131 })
        foreach (int range in new[] { 25, 26, 256 })
        {
            var data = new byte[width * height];
            random.NextBytes(data);
            for (int i = 0; i < data.Length; i++)
                if (i % width > width / 4 && range != 256) data[i] = (byte)(96 + data[i] % range);
            var source = new RGBLuminanceSource(data, width, height, RGBLuminanceSource.BitmapFormat.Gray8);
            var expected = new HybridBinarizer(source).BlackMatrix;
            var actual = create(source).BlackMatrix;
            Check(expected.Equals(actual), $"Binarization differs at {width}x{height}, range {range}");
        }
    }

    private sealed record Scan(bool Ok, string Text, int Count, int Calls, string Graphics);

    private static Scan Read(Mat image, bool rotate, string polarity = "Dark On Light", int maximum = 5,
        bool complete = false, CancellationToken token = default)
    {
        var ctx = new OpContext { CancellationToken = token };
        try
        {
            ctx.SetImage(0, new Mat(image, new Rect(0, 0, image.Width, image.Height)));
            var parameters = ParamBag.FromYaml(new YamlMappingNode
            {
                { "Time Out", "0" }, { "Rotation Search", rotate.ToString() },
                { "Code Polar", polarity }, { "Code Number", maximum.ToString() },
                { "Complete QR Search", complete.ToString() }, { "Result Area", "true" }, { "Text Display", "true" }
            });
            bool ok = Reader.Run(ctx, parameters);
            Check(ctx.Vars.Get("Warning") is not true, "Unexpected incomplete search");
            return new Scan(ok, ctx.Vars.Get("Text")?.ToString(), Convert.ToInt32(ctx.Vars.Get("Code Count")),
                Convert.ToInt32(ctx.Vars.Get("Decode Calls")), JsonSerializer.Serialize(ctx.NativeOverlays));
        }
        finally
        {
            ctx.Images.Dispose();
            ctx.DeviceRuntime.Dispose();
        }
    }

    private static void CheckMiss()
    {
        using var image = new Mat(127, 175, MatType.CV_8UC1, Scalar.White);
        Cv2.Rectangle(image, new Rect(32, 20, 48, 76), Scalar.Black, -1);
        var basic = Read(image, false);
        var full = Read(image, true);
        var both = Read(image, true, "Both");
        Check(!basic.Ok && !full.Ok && !both.Ok && both.Count == 0, "Non-code returned a result");
        Check(full.Calls == basic.Calls + 359 && both.Calls == full.Calls * 2, "Skipped directions or polarity");
        var cancelled = Read(image, true, token: new CancellationToken(true));
        Check(!cancelled.Ok && cancelled.Calls == 0 && cancelled.Graphics == "[]", "Cancelled search published results");
    }

    private static Mat Rotate(Mat qr, int size, int angle)
    {
        int side = (int)Math.Ceiling(Math.Sqrt(2) * size) + 18;
        int start = (side - size) / 2;
        using var tile = new Mat(side, side, MatType.CV_8UC1, Scalar.White);
        using var region = new Mat(tile, new Rect(start, start, size, size));
        Cv2.Resize(qr, region, region.Size(), 0, 0, InterpolationFlags.Area);
        float center = (side - 1) * .5f;
        using var transform = Cv2.GetRotationMatrix2D(new Point2f(center, center), angle, 1);
        var result = new Mat();
        Cv2.WarpAffine(tile, result, transform, tile.Size(), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.White);
        return result;
    }

    private static void CheckRotatedCodes()
    {
        var bits = new MultiFormatWriter().encode(Payload, BarcodeFormat.QR_CODE, 232, 232);
        using var qr = new Mat(bits.Height, bits.Width, MatType.CV_8UC1, Scalar.White);
        for (int y = 0; y < bits.Height; y++)
        for (int x = 0; x < bits.Width; x++)
            if (bits[x, y]) qr.Set<byte>(y, x, 0);

        // Both need angles late in the original 137-degree sequence. Compare overlay coordinates too.
        foreach (var (size, angle) in new[] { (53, 58), (57, 37) })
        {
            using var image = Rotate(qr, size, angle);
            Check(!Read(image, false).Ok, "Test no longer requires rotation");
            var expected = Read(image, true);
            Check(expected.Ok && expected.Count == 1 && expected.Text == Payload && expected.Graphics != "[]",
                $"Lost rotated code at {angle} degrees");
            // ZXing's single and multiple readers can find different points on the same small code.
            var single = Read(image, true, maximum: 1);
            Check(single.Ok && single.Count == 1 && single.Text == Payload && single.Graphics != "[]",
                $"Lost single code at {angle} degrees");
            using var inverted = new Mat();
            Cv2.BitwiseNot(image, inverted);
            Parallel.For(0, 6, i =>
            {
                var actual = (i % 3) switch
                {
                    0 => Read(image, true, maximum: 1),
                    1 => Read(inverted, true, "Both"),
                    _ => Read(image, true, complete: true)
                };
                var reference = i % 3 == 0 ? single : expected;
                Check(actual.Ok && actual.Text == Payload && actual.Count == 1 && actual.Graphics == reference.Graphics,
                    $"Changed result or geometry at {angle} degrees");
            });
        }
    }
}

using System.Globalization;
using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

internal static class DistanceTests
{
    static readonly Size Frame = new(3000, 2500);

    static void Near(double actual, double expected, string reason, double tolerance = 1e-8)
    {
        if (!double.IsFinite(actual) || Math.Abs(actual - expected) > tolerance)
            throw new InvalidOperationException($"{reason}: {actual:R} != {expected:R}");
    }

    static void Reject(Action action, string reason)
    {
        try { action(); }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or InvalidOperationException) { return; }
        throw new InvalidOperationException("Not rejected: " + reason);
    }

    static Point2d[] Grid(int columns, int rows, double pitch, double angle = 0, double dx = 0, double dy = 0)
    {
        var origin = new Point2d((Frame.Width-1)/2d + dx, (Frame.Height-1)/2d + dy);
        var u = new Point2d(Math.Cos(angle), Math.Sin(angle)) * pitch;
        var v = new Point2d(-u.Y, u.X);
        return Enumerable.Range(0, columns*rows).Select(i =>
            origin + u*(i%columns - (columns-1)/2d) + v*(i/columns - (rows-1)/2d)).ToArray();
    }

    public static void Run()
    {
        // 1500 and 1550 px are the spans across six intervals, not the dot diameters.
        var first = Grid(7, 7, 1500d/6);
        var second = Grid(7, 7, 1550d/6);
        var estimate = DistanceEstimate.Calculate(first, second, Frame, 7, 7, 10);
        Near(estimate.FirstPitchPx, 250, "base pitch");
        Near(estimate.SecondPitchPx, 1550d/6, "raised pitch");
        Near(estimate.Ratio, 1550d/1500, "magnification");
        Near(estimate.DistanceMm, 310, "distance to first plane");
        Near(estimate.HorizontalMm, 310, "horizontal estimate");
        Near(estimate.VerticalMm, 310, "vertical estimate");
        Near(estimate.CenterShiftPx, 0, "fixed center");
        CheckProduct(first, estimate.DistanceMm);

        var rotated = DistanceEstimate.Calculate(Grid(8, 5, 120, .21), Grid(8, 5, 125, .24, 3, 4),
            Frame, 8, 5, 12.5);
        Near(rotated.DistanceMm, 312.5, "rotated rectangular grid");
        Near(rotated.CenterShiftPx, 5, "center displacement");

        // The detector can transpose and reverse a square grid. One bad corner
        // should be reported and discarded without biasing the other centers.
        var reordered = Grid(7, 7, 1550d/6, Math.PI/2);
        reordered[0] += new Point2d(25, -20);
        var robust = DistanceEstimate.Calculate(first, reordered, Frame, 7, 7, 10);
        Near(robust.DistanceMm, 310, "outlier-resistant fit");
        if (string.IsNullOrEmpty(robust.Warning))
            throw new InvalidOperationException("Missing warning for discarded center");

        foreach (var lift in new[] { 0, -10, double.NaN, double.PositiveInfinity })
            Reject(() => DistanceEstimate.Calculate(first, second, Frame, 7, 7, lift), "invalid lift");
        Reject(() => DistanceEstimate.Calculate(second, first, Frame, 7, 7, 10), "reversed photos");
        void BadPair(Point2d[] points, string reason) =>
            Reject(() => DistanceEstimate.Calculate(first, points, Frame, 7, 7, 10), reason);
        BadPair(first, "identical photos");
        BadPair(Grid(7, 7, 250 + 1e-9), "unresolvable magnification");
        BadPair(second[..^1], "missing dot");
        BadPair([new Point2d(double.NaN, 0), .. second[1..]], "nonfinite center");
        BadPair([new Point2d(-1, 0), .. second[1..]], "out-of-frame center");
        BadPair(Enumerable.Repeat(second[0], second.Length).ToArray(), "collapsed grid");
        BadPair(second.Select((p, i) => new Point2d(p.X, first[i].Y)).ToArray(), "horizontal growth only");
        BadPair(Grid(7, 7, 1550d/6, dx: 660, dy: 430), "large lateral displacement");
        CheckPhotos();
        Console.WriteLine("PASS: two-plane distance, circle detection, invalid pairs and product compensation");
    }

    static void CheckProduct(Point2d[] first, double distance)
    {
        var calibration = LengthCalibration.Fit(Frame, 7, 7, 6.25, 3.125, first)
            with { LiftMm = .5, ThicknessMm = 1.25 };
        // The product plane is 5 mm above the first plane, halfway to the raised board.
        var parameters = ParamBag.FromYaml(new YamlMappingNode
        {
            { "Height Compensation", "true" }, { "Height Method", "单层有效物距估算" },
            { "Effective Distance", distance.ToString("R", CultureInfo.InvariantCulture) },
            { "Board Height", "-1" }, { "Product Height", "6.25" }, { "Product Lift", "0.5" }
        });
        var ctx = new OpContext();
        using var images = ctx.Images;
        using var devices = ctx.DeviceRuntime;
        using var image = new Mat(Frame.Height, Frame.Width, MatType.CV_8UC1, Scalar.White);
        HeightCompensation.Apply(ctx, parameters, image, null, calibration, (model, _) =>
        {
            const double productPixels = 1500d * 310 / 305;
            ctx.Vars.Set("实际长度mm", productPixels * model.Scale);
            return true;
        });
        Near((double)ctx.Vars.Get("高度补偿系数"), 305d/310, "product scale");
        Near((double)ctx.Vars.Get("实际长度mm"), 37.5, "corrected product length");
    }

    static void CheckPhotos()
    {
        var pattern = new DotPattern(7, 7, 6.25, 3.125, false);
        using var image = new Mat(800, 900, MatType.CV_8UC1, Scalar.White);
        Reject(() => pattern.Detect(image, default), "empty scene");
        Point2d[] Detect(int pitch)
        {
            image.SetTo(Scalar.White);
            for (int y = -3; y <= 3; y++)
            for (int x = -3; x <= 3; x++)
                Cv2.Circle(image, new Point(450+x*pitch, 400+y*pitch), pitch/4,
                    Scalar.Black, -1, LineTypes.AntiAlias);
            return pattern.Detect(image, default);
        }
        var first = Detect(80);
        var second = Detect(84);
        var result = DistanceEstimate.Calculate(first, second, image.Size(), 7, 7, 10);
        Near(result.FirstPitchPx, 80, "detected base pitch", .01);
        Near(result.SecondPitchPx, 84, "detected raised pitch", .01);
        Near(result.DistanceMm, 210, "distance from two detected grids", .2);
    }
}

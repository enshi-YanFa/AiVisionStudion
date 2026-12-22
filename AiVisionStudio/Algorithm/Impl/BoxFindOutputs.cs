using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

internal static partial class BoxSearch
{
    internal static bool Run(OpContext ctx, ParamBag p, Mat src, string driver)
    {
        bool circle = driver == Circle;
        string name = circle ? "查找圆" : "查找线";
        var options = Settings.Read(p, circle);
        Result result;
        try
        {
            using var image = Capture(src, options);
            result = Find(image, options, ctx.CancellationToken);
        }
        catch (ArgumentException ex)
        {
            ctx.Log(name + " · " + ex.Message, true);
            return false;
        }
        ctx.CancellationToken.ThrowIfCancellationRequested();
        var selected = result.Selected;
        ctx.Vars.Set("CandidateCount", result.Candidates.Length);
        if (selected == null)
        {
            ctx.Log(name + " · " + result.Message, true);
            return ctx.NoDetection();
        }
        ctx.Vars.Set("CandidateIndex", result.Number);
        ctx.Vars.Set("EdgeContrast", Math.Abs(selected.Change));
        ctx.Vars.Set("EdgePolarity", Transition(selected.Change));
        ctx.Vars.Set("Coverage", selected.Coverage * 100);
        ctx.Vars.Set("FitError", selected.Error);
        ctx.Vars.Set("SampleHalfWidth", selected.Half);
        ctx.Vars.Set("EdgePointCount", selected.Points.Length);
        var f = selected.Shape;
        if (circle)
        {
            ctx.Vars.Set("Circle", selected.CircleObject);
            ctx.Vars.Set("Circles", result.Candidates.Select(m => m.CircleObject).ToArray());
            ctx.Vars.Set("Center", new PointObj { X = f.A.X, Y = f.A.Y });
            PixelGeometry.CircleResult(ctx, p, f.A, f.Radius, "Radius");
        }
        else
        {
            ctx.Vars.Set("Segment", selected.Segment);
            ctx.Vars.Set("Segments", result.Candidates.Select(m => m.Segment).ToArray());
            ctx.Vars.Set("Length", f.Length);
            ctx.Vars.Set("Angle", selected.Segment.Angle);
            new PixelGeometry.Segment(f.A, f.B).Attach(ctx, p, "Length");
        }
        foreach (var mark in Graphics(result, p.Bool("Display Search Box"), p.Bool("Display Direction"),
            p.Bool("Display Candidates"), p.Bool("Display Points"), p.Bool(circle ? "Display Circle" : "Display Segment", true)))
            DetectionOverlay2D.Add(ctx, p, driver, mark.Type, mark.Values);
        DetectionOverlay2D.ReferencePoints(ctx, p, driver);
        ctx.Log(name + " · " + result.Message, false);
        return true;
    }

    internal static List<NativeOverlay3D> Graphics(Result result, bool showBox, bool direction,
        bool candidates, bool points, bool geometry)
    {
        var marks = new List<NativeOverlay3D>();
        var options = result.Options;
        var box = options.Area;
        static Dictionary<string, object> XY(Point2d q) => DetectionOverlay2D.XY(q.X, q.Y);
        void Add(string type, Dictionary<string, object> data, string color, double thickness)
        {
            data["_color"] = color; data["_thickness"] = thickness;
            marks.Add(new() { Type = type, Values = data });
        }
        void Segment(Point2d a, Point2d b, string color, double width) =>
            Add("segment2d", new() { ["Start"] = XY(a), ["End"] = XY(b) }, color, width);
        void Cross(Point2d p, string color, double size)
        {
            var data = XY(p);
            data["_marker"] = "cross";
            data["_size"] = size;
            Add("point2d", data, color, 1.6);
        }
        if (showBox)
            Add("rect2d", new()
            {
                ["Center"] = XY(box.Center),
                ["Rotation"] = box.Rotation,
                ["Size"] = new Dictionary<string, object> { ["Width"] = box.Width, ["Height"] = box.Height }
            }, "#55DFFF", 1.25);
        void Shape(Match match, bool active, int index)
        {
            string color = active ? "#43FF90" : "#FFC257";
            var f = match.Shape;
            double width = active ? 2.3 : 1.3;
            if (f.IsCircle)
            {
                Add("circle2d", new() { ["Center"] = XY(f.A), ["Radius"] = f.Radius }, color, width);
                if (active) Cross(f.A, color, 8);
            }
            else Segment(f.A, f.B, color, width);
            if (candidates && result.Candidates.Length > 1)
            {
                var pos = f.IsCircle ? f.A - new Point2d(0, f.Radius) : f.A + (f.B - f.A) * .16;
                Add("text2d", new()
                {
                    ["Position"] = XY(pos),
                    ["Text"] = $" {index} ",
                    ["_screen_font"] = true,
                    ["_size"] = 13,
                    ["_distance_label"] = true
                }, color, 1);
            }
        }
        var best = result.Selected;
        if (candidates)
            for (int i = 0; i < result.Candidates.Length; i++)
                if (result.Candidates[i] != best) Shape(result.Candidates[i], false, i + 1);
        if (best != null)
        {
            if (geometry) Shape(best, true, result.Number);
            if (points) foreach (var pt in best.Points) Cross(pt, "#FEC850", 2.4);
        }
        if (direction && (best != null || options.Direction != "Auto"))
        {
            var d = best?.Scan ?? (options.IsCircle ? box.X * options.RadialSign :
                options.Direction switch { "Backward" => box.Y * (-1), "LeftToRight" => box.X, "RightToLeft" => box.X * (-1), _ => box.Y });
            double length = Math.Min(box.Height, box.Width) * .16;
            var center = box.Center;
            if (options.IsCircle && best != null)
            {
                length = Math.Min(best.Shape.Radius * .55, length);
                center = best.Shape.A + box.X * (best.Shape.Radius * .64);
            }
            else if (!options.IsCircle)
            {
                bool vertical = Math.Abs(d.DotProduct(box.Y)) > .5;
                center -= vertical ? box.X * (box.Width * .4) : box.Y * (box.Height * .4);
                center -= d * ((vertical ? box.Height : box.Width) * .36);
            }
            var head = center + d * (length * .5);
            Segment(center - d * (length * .5), head, "#3DE7FF", 2.4);
            foreach (int sign in new[] { 1, -1 })
                Segment(head, head - d * (length * .31) + Normal(d) * (sign * length * .17), "#3DE7FF", 2.4);
        }
        return marks;
    }
}

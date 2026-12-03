using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

internal static class WeldInspectionDisplay
{
    public static void Range(double value, double min, double max, string name)
    { if (!double.IsFinite(value) || value < min || value > max) throw new ArgumentException($"{name} 必须在 {min} ~ {max} 范围内"); }

    public static void ValidateSlots(int input, int output, int? extra)
    {
        Range(input, 0, 31, "输入窗口"); Range(output, 0, 31, "结果窗口");
        if (extra.HasValue) Range(extra.Value, 0, 31, "诊断窗口");
        if (input == output || extra == input || extra == output) throw new ArgumentException("原始数据、标注结果和诊断图需要使用不同的 IM 窗口");
    }

    public static void Reset(OpContext ctx, string prefix, int output, int? extra)
    {
        foreach (int index in extra.HasValue ? new[] { output, extra.Value } : new[] { output })
        { ctx.Images.Remove(index); ctx.Clouds.Remove(index); ctx.Profiles.Remove(index); }
        string owner = ctx.OperationUuid + prefix;
        ctx.NativeOverlays.RemoveAll(o => o.Values.TryGetValue("_weldOwner", out var value) && Equals(value, owner));
        ctx.Texts.RemoveAll(t => t.Owner == owner);
        foreach (var key in ctx.Globals.All.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
            ctx.Globals.Set(key, key.EndsWith("State") ? "ERROR" : key.EndsWith("Ok") || key.EndsWith("HasHeight") ? false : null);
    }

    public static Dictionary<string, object> Arc(double from, double to, double span)
        => new() { ["FromDeg"] = from, ["ToDeg"] = to, ["SpanDeg"] = span };

    public static void Complete(OpContext ctx, string prefix, bool ok, bool review, string message)
    {
        ctx.Vars.Set("InspectionCompleted", true); ctx.Vars.Set("Result", ok);
        ctx.Vars.Set("Warning", review); ctx.Vars.Set("Message", message);
        foreach (var item in ctx.Vars.All.Where(k => k.Key.StartsWith(prefix, StringComparison.Ordinal)))
            if (ctx.Globals.TryGet(item.Key, out _)) ctx.Globals.Set(item.Key, item.Value);
    }

    public static void AddCloudOverlays(OpContext ctx, int slot, WeldRing3DInspect.Result result)
    {
        string owner = ctx.OperationUuid + "Weld3D.";
        string Color(string state) => state switch { "PRESENT" => "#38DC95", "NO_PEAK" => "#FF5252", "STRUCTURE_REVIEW" => "#FFB74D", _ => "#9BA9B8" };
        for (int ring = 0; ring < result.SurfaceRings.Length; ring++)
        {
            var points = result.SurfaceRings[ring];
            var run = new List<object>(); string color = null;
            void Flush()
            {
                if (run.Count >= 2) ctx.NativeOverlays.Add(new NativeOverlay3D { Type = "trace3d", ViewIndex = slot,
                    Values = new() { ["_weldOwner"] = owner, ["_color"] = color, ["Closed"] = false, ["Points"] = run.ToArray() } });
                run.Clear();
            }
            for (int i = 0; i <= points.Length; i++)
            {
                int a = i % points.Length; string next = ring == 1 ? Color(result.RayStates[a]) : "#49C8E8";
                if (!points[a].HasValue) { Flush(); color = null; continue; }
                var point = points[a].Value;
                if (next != color) { Flush(); color = next; }
                run.Add(new Dictionary<string, object> { ["X"] = point.X, ["Y"] = point.Y, ["Z"] = point.Z });
            }
            Flush();
        }
        var anchor = result.SurfaceRings.SelectMany(p => p).FirstOrDefault(p => p.HasValue);
        if (anchor.HasValue) ctx.Texts.Add(new Text3D { Owner = owner, ViewIndex = slot, X = anchor.Value.X, Y = anchor.Value.Y, Z = anchor.Value.Z,
            Size = 13, SizeIsPixels = true, Text = $"{result.State}  可测 {result.ObservedPercent:0.0}% / 覆盖 {result.CoveragePercent:0.0}%",
            Color = result.State == "REVIEW" ? "#FFB74D" : result.Ok ? "#38DC95" : "#FF5252" });
    }

    public static Mat ProfileChart(WeldRing3DInspect.Result result, double threshold)
    {
        var image = new Mat(300, 840, MatType.CV_8UC3, new Scalar(32, 30, 26));
        Cv2.PutText(image, $"{result.State} | radial prominence (mm) | 0 - 360 deg", new Point(20, 25), HersheyFonts.HersheySimplex, .6, Scalar.White, 1);
        var finite = result.RayProminences.Where(double.IsFinite).ToArray();
        double lo = Math.Min(0, finite.DefaultIfEmpty(0).Min()), hi = Math.Max(threshold * 1.3, finite.DefaultIfEmpty(threshold).Max());
        int Y(double value) => (int)Math.Round(230 - (value - lo) / Math.Max(1e-9, hi - lo) * 180);
        Cv2.Line(image, new Point(50, Y(threshold)), new Point(770, Y(threshold)), new Scalar(0, 180, 255), 1);
        Cv2.PutText(image, $"{hi:0.###}", new Point(2, 60), HersheyFonts.HersheySimplex, .4, Scalar.White);
        Cv2.PutText(image, $"{lo:0.###}", new Point(2, 230), HersheyFonts.HersheySimplex, .4, Scalar.White);
        for (int a = 0; a < result.RayStates.Length; a++)
        {
            var color = result.RayStates[a] switch { "PRESENT" => new Scalar(100, 220, 70), "NO_PEAK" => new Scalar(70, 70, 255), "STRUCTURE_REVIEW" => new Scalar(70, 170, 255), _ => new Scalar(130, 130, 130) };
            Cv2.Line(image, new Point(50 + a * 2, 248), new Point(50 + a * 2, 260), color, 2);
            if (a > 0 && double.IsFinite(result.RayProminences[a]) && double.IsFinite(result.RayProminences[a - 1]))
                Cv2.Line(image, new Point(50 + (a - 1) * 2, Y(result.RayProminences[a - 1])), new Point(50 + a * 2, Y(result.RayProminences[a])), color, 1);
        }
        if (finite.Length == 0) Cv2.PutText(image, "No measurable height", new Point(260, 140), HersheyFonts.HersheySimplex, .65, new Scalar(70, 170, 255));
        Cv2.PutText(image, "Green: weld   Red: no peak   Orange: review   Gray: missing", new Point(50, 286), HersheyFonts.HersheySimplex, .5, Scalar.White);
        return image;
    }
}

using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

internal static class PointDistanceChecks
{
    public static void Main()
    {
        DriverCatalog.Load(Path.Combine(AppContext.BaseDirectory, "Assets", "driver_defs.json"));
        Run();
        PairDistanceChecks.Run();
        BoxFindChecks.Run();
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static YamlMappingNode Point(string x, string y) => new()
    {
        { "point2d", new YamlMappingNode { { "X", x }, { "Y", y } } }
    };

    private static YamlMappingNode Bind(Operation source) => new()
    {
        { "_binded", "true" },
        { "_target", new YamlMappingNode {
            { "_uuid", source.Uuid },
            { "_variable", new YamlSequenceNode(new YamlMappingNode { { "_name", "Center" } }) } } }
    };

    private static Operation FindCircle(string x, string y) => new()
    {
        Driver = "Basic Circle Find", Name = "找圆" + x,
        ParametersRaw = new YamlMappingNode { { "value", new YamlMappingNode {
            { "IM In", "0" },
            { "Region", new YamlMappingNode { { "Type", "circle_caliper" },
                { "circle_caliper", new YamlMappingNode {
                    { "Center", new YamlMappingNode { { "X", x }, { "Y", y } } },
                    { "Radius", "16" }, { "Caliper Count", "20" }, { "Caliper Height", "10" } } } } }
        } } }
    };

    public static void Run()
    {
        const string driver = "2D P2P Measure";
        Check(OperatorRegistry.Get(driver) != null, "未注册 2D 点点测量");
        Check(DriverCatalog.Get("Basic Circle Find").Outputs.Any(o => o.Name == "Center" && o.Type == "point2d"),
            "首次运行前应能绑定中心点");
        var def = DriverCatalog.Get(driver);
        foreach (var key in new[] { "Distance", "Angle", "Mid PointX", "Mid PointY" })
            Check(def.Outputs.Any(o => o.Name == key && o.Type == "float"), "缺少输出 " + key);

        var a = FindCircle("40", "40");
        var b = FindCircle("100", "120");
        var values = new YamlMappingNode {
            { "IM In", "0" }, { "IM Out", "1" },
            { "Point1", Point("0", "0") }, { "Point2", Point("0", "0") },
            { "Segment result", "true" }, { "Start Point", "true" }, { "End Point", "true" },
            { "Segment result Display", new YamlMappingNode { { "OK Color", "#00AA11" }, { "NG Color", "#AA1100" } } }
        };
        var measure = new Operation {
            Driver = driver, Version = def.Version, Name = "圆心距",
            ParametersRaw = new YamlMappingNode { { "value", values },
                { "bind", new YamlMappingNode { { "Point1", Bind(a) }, { "Point2", Bind(b) } } } }
        };
        var project = ProjectFile.Create();
        foreach (var op in new[] { a, b, measure }) project.Single().Operations.Add(op);
        var steps = ProjectFile.Parse(ProjectFile.Serialize(project)).Single().Operations;
        var engine = new ExecutionEngine();
        var ctx = engine.Context;
        try
        {
            var frame = new Mat(170, 160, MatType.CV_8UC1, Scalar.White);
            ctx.SetImage(0, frame);
            Cv2.Circle(frame, 40, 40, 16, Scalar.Black, -1, LineTypes.AntiAlias);
            Cv2.Circle(frame, 100, 120, 16, Scalar.Black, -1, LineTypes.AntiAlias);
            engine.Run(steps, (_, _) => { });
            Check(steps.All(o => o.IsOk), string.Join(" ", steps.Select(o => o.ErrorMessage)));
            var result = ctx.OpOutputs[measure.Uuid];
            Check(Math.Abs(result.GetDouble("Distance") - 100) < 0.01, "圆心距错误");
            Check(Math.Abs(result.GetDouble("Angle") - 53.13010235) < 0.001, "连线角度错误");
            var overlays = ctx.NativeOverlays.Where(o => Equals(o.Values.GetValueOrDefault("_owned_operation"), measure.Uuid)).ToArray();
            Check(overlays.Length == 3 && overlays.All(o => o.ViewIndex == 1) &&
                overlays.Single(o => o.Type == "segment2d").Values["_color"].ToString() == "#00AA11", "连线或图层错误");

            // 保持第一个圆，抹掉第二个。整次执行不能复用上一次的圆心或距离。
            Cv2.Circle(frame, 100, 120, 22, Scalar.White, -1);
            engine.Run(steps, (_, _) => { });
            Check(steps[2].IsFail && !ctx.OpOutputs[measure.Uuid].TryGet("Distance", out _) &&
                ctx.OpOutputs[measure.Uuid].Get("Message")?.ToString().Contains("终点") == true, "缺失终点应停止测量并给出提示");
            Check(!ctx.NativeOverlays.Any(o => Equals(o.Values.GetValueOrDefault("_owned_operation"), measure.Uuid)), "残留旧连线");
        }
        finally { engine.Reset(); }

        // 手动点、反向角度、范围边界、超限后保留完整结果。
        var judgement = new YamlMappingNode();
        var manual = new YamlMappingNode {
            { "Point1", Point("8", "2") }, { "Point2", Point("5", "6") },
            { "Output Angle Range", "-90°-90°" }, { "Result Judgement", judgement },
            { "Segment result", "true" }, { "Segment result Display", new YamlMappingNode { { "NG Color", "#BD3344" } } }
        };
        var test = new Operation { Driver = driver, Version = def.Version, Name = "手动两点",
            ParametersRaw = new YamlMappingNode { { "value", manual } } };
        foreach (var (key, min, max) in new[] { ("Distance","5","5"), ("Angle","-54","-53"), ("Mid PointX","6.5","6.5"), ("Mid PointY","4","4") })
        {
            judgement.Add(key, "true");
            judgement.Add(key + " Range", new YamlMappingNode { { "min", min }, { "max", max } });
        }
        try
        {
            engine.Run([test], (_, _) => { });
            Check(test.IsOk && Math.Abs(ctx.OpOutputs[test.Uuid].GetDouble("Angle") + 53.13010235) < 0.001, "半周角度或边界判定");
            judgement.Children["Mid PointY Range"] = new YamlMappingNode { { "min", "0" }, { "max", "3" } };
            engine.Run([test], (_, _) => { });
            var ng = ctx.OpOutputs[test.Uuid];
            Check(test.IsFail && ng.Get("InspectionCompleted") is true && ng.Get("Result") is false &&
                ng.GetDouble("Distance") == 5 && ng.GetDouble("Mid PointY") == 4, "超限判定不应丢失测量值");
            Check(ctx.NativeOverlays.Single().Values["_color"].ToString() == "#BD3344", "超限连线颜色");
            manual.Children["Output Angle Range"] = new YamlScalarNode("-180°-180°");
            manual.Children["Result Judgement"] = new YamlMappingNode();
            engine.Run([test], (_, _) => { });
            Check(test.IsOk && Math.Abs(ctx.OpOutputs[test.Uuid].GetDouble("Angle") - 126.86989765) < 0.001, "全周角度");
            var basic = new Operation { Driver = "Basic P2P Measure", Name = "基础版",
                ParametersRaw = new YamlMappingNode { { "value", new YamlMappingNode {
                    { "Point1 Input", Point("8", "2") }, { "Point2 Input", Point("5", "6") } } } } };
            engine.Run([basic], (_, _) => { });
            var old = ctx.OpOutputs[basic.Uuid];
            Check(basic.IsOk && old.GetDouble("Distance") == 5 && old.GetDouble("P2P.Distance") == 5 &&
                old.GetDouble("Mid Point X") == 6.5, "基础版兼容性");
        }
        finally { engine.Reset(); }
        Console.WriteLine("PASS  圆心绑定、手动点、两种角度范围、四项判定、图层、缺失圆心及基础版兼容性");
    }
}

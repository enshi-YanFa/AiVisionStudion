using System.Globalization;
using System.IO;
using System.Text.Json;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

internal static class DirectMeasurementTests
{
    const string ConvertDriver = "2D Unit Conversion";
    const string Length = "直接换算长度", Area = "直接换算面积";
    const string LengthMm = "实际长度mm", AreaMm = "实际面积mm²";

    static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    static void Equal(double actual, double expected, string reason, double tolerance = 1e-9)
        => Check(Math.Abs(actual - expected) <= tolerance, $"{reason}: {actual:R} != {expected:R}");

    static void Reject(Action run, string reason)
    {
        try { run(); }
        catch (ArgumentException e) when (e.Message.Contains(reason)) { return; }
        throw new InvalidOperationException("预期拦截 " + reason);
    }

    // 已知非线性映射 X=10u+u²+uv²，Y=10v，其中 u=(x-99.5)/100，v=(y-99.5)/100。
    // 对称矩形、圆或椭圆的解析面积直接积分雅可比行列式，不复用被测程序的边界积分。
    static double ExpectedArea(double pixels, double cx, double cy, double varianceY)
        => .01 * pixels * (1 + .002 * (cx - 99.5) + .00001 * (Math.Pow(cy - 99.5, 2) + varianceY));

    static object Calibration(bool field, double factor = 1, bool reverse = false)
    {
        var coefficients = new double[20];
        coefficients[0] = coefficients[11] = 10 * factor;
        coefficients[2] = coefficients[7] = factor;
        return new
        {
            Format = "ES-Vision.DotGrid." + (field ? "PlanarField/2" : "Length/1"),
            Width = 200, Height = 200, Columns = 7, Rows = 7, SpacingMm = 2.5, DiameterMm = 1.25,
            PitchPx = 25 / factor, ColumnPitchPx = 25 / factor, RowPitchPx = 25 / factor,
            RmsMm = 0, MaxLeaveOneOutMm = 0, MaxStepErrorMm = 0,
            Field = field ? new
            {
                Coefficients = coefficients, PhotoCount = 9, RegionMaxMm = 0, BeforeMaxMm = .01,
                Hull = reverse ? new[] { 10,10, 10,189, 189,189, 189,10 } : new[] { 10,10, 189,10, 189,189, 10,189 },
                CoveragePercent = 179 * 179 / 400d, ZoneErrorsMm = new double[9]
            } : null
        };
    }

    static YamlMappingNode PointAt(double x, double y) => new()
    {
        { "X", x.ToString("R", CultureInfo.InvariantCulture) }, { "Y", y.ToString("R", CultureInfo.InvariantCulture) }
    };

    static void CheckBlobThresholds()
    {
        var ctx = new OpContext();
        using var images = ctx.Images;
        using var runtime = ctx.DeviceRuntime;
        var image = new Mat(96, 96, MatType.CV_8UC1, Scalar.Black);
        ctx.SetImage(0, image);
        var blob = OperatorRegistry.Get("Basic Blob Detect");
        VarPool Detect(YamlMappingNode values, int count)
        {
            ctx.Vars = new VarPool();
            bool ok = blob.Run(ctx, ParamBag.FromYaml(values, null, ctx));
            Check(ok == (count > 0) && ctx.Vars.GetDouble("Count", -1) == count, $"Blob 阈值检测数量应为 {count}");
            return ctx.Vars;
        }
        Detect(new(), 0);
        Detect(new() { { "Threshold Range", new YamlMappingNode { { "min", "0" }, { "max", "255" } } },
            { "IM Out Enable", "true" } }, 1);
        Check(images.Has(1), "未指定输出层时应沿用 IM1");
        image.SetTo(Scalar.All(126));
        Cv2.Rectangle(image, new Rect(22, 46, 5, 5), Scalar.All(127), -1);
        Equal(Detect(new(), 1).GetDouble("Blob[0].CenterX"), 24, "缺省下限应为 127");

        image.SetTo(Scalar.All(128));
        Cv2.Rectangle(image, new Rect(22, 46, 5, 5), Scalar.Black, -1);
        Cv2.Rectangle(image, new Rect(70, 46, 5, 5), Scalar.White, -1);
        YamlMappingNode Dynamic(string polarity, string window = "31") => new()
            { { "Threshold Mode", "Dynamic" }, { "Dynamic Polarity", polarity }, { "Dynamic Window", window } };
        Equal(Detect(Dynamic("Dark"), 1).GetDouble("Blob[0].CenterX"), 24, "动态暗目标");
        Equal(Detect(Dynamic("Light"), 1).GetDouble("Blob[0].CenterX"), 72, "动态亮目标");
        Detect(Dynamic("Both"), 2);
        Reject(() => Detect(Dynamic("Both", "30"), 2), "奇数");
        Console.WriteLine("PASS Blob 缺省固定阈值、显式零下限、默认输出层、动态亮暗极性和窗口校验");
    }

    internal static void Run()
    {
        CheckBlobThresholds();
        var def = DriverCatalog.Get(ConvertDriver);
        Check(def.Params.Single(n => n.Name == "Field Action").Items.Contains(Area) &&
              def.Outputs.Any(n => n.Name == AreaMm) && DriverCatalog.Get("Basic Circle Find").Outputs.Any(n => n.Name == "Area")
              && DriverCatalog.Get("Basic Blob Detect").Outputs.Any(n => n.Name == "Blob[0].Area"), "运行前缺少输出端口");
        var engine = new ExecutionEngine();
        var ctx = engine.Context;
        var dir = Directory.CreateTempSubdirectory("direct-2d-");
        string Save(string name, object model)
        {
            string path = Path.Combine(dir.FullName, name + ".escal");
            File.WriteAllText(path, JsonSerializer.Serialize(model));
            return path;
        }
        VarPool RunOp(string driver, ParamBag bag, string id = null)
        {
            ctx.Vars = new VarPool();
            bag.Context = ctx;
            Check(OperatorRegistry.Get(driver).Run(ctx, bag), driver + " 运行失败");
            if (id != null) ctx.OpOutputs[id] = ctx.Vars;
            return ctx.Vars;
        }
        try
        {
            string single = Save("单比例", Calibration(false));
            string field = Save("原图", Calibration(true));
            string reverse = Save("反向凸包", Calibration(true, reverse: true));
            string other = Save("不同标定", Calibration(true, .9));
            string multi = Save("多高度", new
            {
                Format = "ES-Vision.DotGrid.Height/1", Layers = new[]
                {
                    new { LiftMm = 0, ThicknessMm = 0, Calibration = Calibration(true) },
                    new { LiftMm = 5, ThicknessMm = 0, Calibration = Calibration(true, .9) }
                }
            });
            ParamBag Bound(string action, string id, string output, string file = null, int layer = 0, bool extend = false,
                bool estimate = false, bool heights = false)
            {
                var values = new YamlMappingNode
                {
                    { "File", file ?? field }, { "Field Action", action }, { "IM In", layer.ToString() },
                    { "Allow Extrapolation", extend.ToString() }, { "Height Compensation", (estimate || heights).ToString() },
                    { "Height Method", heights ? "多高度实拍" : "单层有效物距估算" },
                    { "Product Height", "5" }, { "Board Height", "0" }, { "Effective Distance", "50" }
                };
                var p = ParamBag.FromYaml(values);
                p.Bindings[action == Area ? "Pixel Area" : "Pixel Length"] = (id, output);
                return p;
            }
            VarPool Convert(ParamBag p) => RunOp(ConvertDriver, p);
            var raw = new Mat(200, 200, MatType.CV_8UC1, Scalar.Black);
            ctx.SetImage(0, raw);
            Cv2.Rectangle(raw, new Point(32, 40), new Point(72, 65), Scalar.White, -1);
            Cv2.Rectangle(raw, new Point(122, 40), new Point(162, 65), Scalar.White, -1);
            var blobs = RunOp("Basic Blob Detect", ParamBag.FromYaml(new YamlMappingNode { { "Detection Area", "false" } }), "blob");
            Check(blobs.GetDouble("Count") == 2, "斑点数");
            for (int i = 0; i < 2; i++)
            {
                string prefix = $"Blob[{i}].";
                Equal(blobs.GetDouble(prefix + "Area"), 1000, "上游面积");
                double cx = blobs.GetDouble(prefix + "CenterX");
                double expected = ExpectedArea(1000, cx, 52.5, 625d / 12);
                var input = Bound(Area, "blob", prefix + "Area");
                Equal(Convert(input).GetDouble(AreaMm), expected, "原图外轮廓积分");
                Equal(Convert(Bound(Area, "blob", prefix + "Area", reverse)).GetDouble(AreaMm), expected, "逆序标定边界");
                Equal(Convert(Bound(Area, "blob", prefix + "Area", single)).GetDouble(AreaMm), 10, "单图面积比例平方");
                var nested = Bound(Area, "blob", "Blobs");
                nested.BindingPaths["Pixel Area"] = [new("Blobs", i), new("Area")];
                Equal(Convert(nested).GetDouble(AreaMm), expected, "嵌套斑点面积");
                foreach (var p in new[] { Bound(Area, "blob", prefix + "Area", estimate:true),
                    Bound(Area, "blob", prefix + "Area", multi, heights:true) })
                {
                    var result = Convert(p);
                    Equal(result.GetDouble(AreaMm), .81 * expected, "高度补偿需要作用于两个方向");
                    Equal(result.GetDouble("面积补偿量mm²"), -.19 * expected, "面积补偿量");
                }
                Console.WriteLine($"PASS 斑点 #{i + 1}，1000 px²，X={cx}，解析解与换算均为 {expected:F9} mm²");
            }
            // 这些测量都能在运行前选择。逐一用同一组已知几何验证取值和别名。
            YamlMappingNode Segment(int y) => new() { { "Start", PointAt(50,y) }, { "End", PointAt(150,y) } };
            YamlMappingNode Circle(int x) => new() { { "Center", PointAt(x,100) }, { "Radius","10" } };
            var shapes = new YamlMappingNode
            {
                { "Point Input", PointAt(140,100) }, { "Point1 Input", PointAt(100,100) }, { "Point2 Input", PointAt(140,100) },
                { "Line Input", Segment(60) }, { "Line 1 Input", Segment(60) }, { "Line 2 Input", Segment(100) },
                { "Circle Input", Circle(100) }, { "Circle 1 Input", Circle(100) }, { "Circle 2 Input", Circle(140) },
                { "Ellipse Input", new YamlMappingNode { { "Center",PointAt(100,100) }, { "Long Axis","40" }, { "Short Axis","20" } } },
                { "Points Array", new YamlSequenceNode(PointAt(100,100),PointAt(120,100),PointAt(140,100)) }
            };
            foreach (var (driver, output, x1, y1, x2, y2) in new[] {
                ("P2P Mid","Distance",100,100,140,100), ("P2L Measure","Distance",140,100,140,60),
                ("P2C Measure","Distance",140,100,110,100), ("P2E Measure","Distance",140,100,120,100),
                ("C2C Measure","Distance",100,100,140,100), ("C2C Measure","Gap",110,100,130,100),
                ("L2L Measure","Distance",100,100,100,60), ("L2L Measure","DistanceStart",50,100,50,60),
                ("L2L Measure","DistanceEnd",150,100,150,60), ("L2E Measure","Distance",100,90,100,60),
                ("L2C Measure","Distance",100,90,100,60), ("L2C Measure","Center Distance",100,100,100,60),
                ("Line Fit","Length",100,100,140,100) })
            {
                var name = "Basic " + driver;
                Check(DriverCatalog.Get(name).Outputs.Any(o => o.Name == output), "未声明 " + name + "." + output);
                RunOp(name, ParamBag.FromYaml(shapes), "measure");
                var actual = Convert(Bound(Length, "measure", output));
                var manual = Convert(ParamBag.FromYaml(new YamlMappingNode
                {
                    { "File",field }, { "Field Action","原图两点补偿" },
                    { "Point1 Input",PointAt(x1,y1) }, { "Point2 Input",PointAt(x2,y2) }
                }));
                Equal(actual.GetDouble(LengthMm), manual.GetDouble(LengthMm), name + "." + output, 1e-7);
            }
            var widths = RunOp("Basic Edge Width", ParamBag.FromYaml(new YamlMappingNode { { "Max Nums","20" } }), "edge");
            Check(widths.GetDouble("Matched Num") >= 2 && Convert(Bound(Length,"edge","Edge.Width")).GetDouble(LengthMm) > 0,
                "平均边缘宽度");
            Console.WriteLine("PASS 点、线、圆、椭圆间距及拟合线长度与双端点一致，平均边缘宽度可直接换算");
            foreach (bool advanced in new[] { false, true })
            {
                var values = new YamlMappingNode
                {
                    { advanced ? "Point1" : "Point1 Input", PointAt(32, 40) },
                    { advanced ? "Point2" : "Point2 Input", PointAt(72, 65) }
                };
                RunOp(advanced ? "2D P2P Measure" : "Basic P2P Measure", ParamBag.FromYaml(values), "distance");
                var manual = Convert(ParamBag.FromYaml(new YamlMappingNode
                {
                    { "File", field }, { "Field Action", "原图两点补偿" },
                    { "Point1 Input", PointAt(32, 40) }, { "Point2 Input", PointAt(72, 65) }
                }));
                var input = Bound(Length, "distance", advanced ? "Distance" : "P2P.Distance");
                Equal(Convert(input).GetDouble(LengthMm), manual.GetDouble(LengthMm), "两点直绑");
                Equal(Convert(Bound(Length, "distance", "Distance", single)).GetDouble(LengthMm),
                    .1 * Math.Sqrt(40 * 40 + 25 * 25), "单图长度比例");
                Reject(() => Convert(Bound(Area, "distance", "Distance")), "不是像素面积");
                Reject(() => Convert(Bound(Length, "distance", "Angle")), "不是像素长度");
            }
            var points = new YamlSequenceNode();
            for (int i = 0; i < 16; i++)
            {
                var (sin, cos) = Math.SinCos(i * Math.Tau / 16);
                points.Add(PointAt(80 + 20 * cos, 70 + 20 * sin));
            }
            RunOp("Basic Circle Fit", ParamBag.FromYaml(new YamlMappingNode { { "Points Array", points } }), "circle");
            var circle = ExpectedArea(Math.PI * 400, 80, 70, 100);
            Equal(Convert(Bound(Area, "circle", "Area")).GetDouble(AreaMm), circle, "拟合圆面积");
            Equal(Convert(Bound(Length, "circle", "Diameter")).GetDouble(LengthMm), 2 * Math.Sqrt(circle / Math.PI), "等面积圆直径");
            var ellipse = new YamlSequenceNode();
            for (int i = 0; i < 32; i++)
            {
                var (sin, cos) = Math.SinCos(i * Math.Tau / 32);
                ellipse.Add(PointAt(100 + 24 * cos, 70 + 12 * sin));
            }
            RunOp("Basic Ellipse Fit", ParamBag.FromYaml(new YamlMappingNode { { "Points Array", ellipse } }), "ellipse");
            Equal(Convert(Bound(Area, "ellipse", "Area")).GetDouble(AreaMm),
                ExpectedArea(Math.PI * 24 * 12, 100, 70, 36), "椭圆面积", 1e-5);
            Console.WriteLine("PASS 原图两种点距、拟合圆、等面积圆直径、椭圆、单图比例、两种高度补偿");
            var scalar = new VarPool();
            scalar.Set("Area", 1000d);
            ctx.OpOutputs["scalar"] = scalar;
            Reject(() => Convert(Bound(Area, "scalar", "Area")), "区域边界");
            Equal(Convert(Bound(Area, "scalar", "Area", single)).GetDouble(AreaMm), 10, "纯数值单图面积");
            Reject(() => Convert(Bound(Area, "missing", "Area")), "尚无结果");
            Reject(() => Convert(Bound(Area, "blob", "Blob[2].Area")), "未输出");
            Reject(() => Convert(Bound(Length, "blob", "Blob[1].Area")), "不是像素长度");
            scalar.Set("Area", -1d);
            Reject(() => Convert(Bound(Area, "scalar", "Area", single)), "非负");
            scalar.Set("Area", double.NaN);
            Reject(() => Convert(Bound(Area, "scalar", "Area", single)), "非负");
            var rectify = ParamBag.FromYaml(new YamlMappingNode
            {
                { "File", field }, { "Field Action", "输出校正图" }, { "IM Out", "1" }
            });
            Convert(rectify);
            var measured = RunOp("Basic Blob Detect", ParamBag.FromYaml(new YamlMappingNode
            {
                { "IM In", "1" }, { "IM Out Enable", "true" }, { "IM Out", "2" }
            }), "corrected");
            var expectedCorrected = .01 * measured.GetDouble("Blob[0].Area");
            foreach (var layer in new[] { 1, 2 })
                Equal(Convert(Bound(Area, "corrected", "Blob[0].Area", field, layer)).GetDouble(AreaMm), expectedCorrected,
                    "校正图及原样转发层只用比例平方");
            Reject(() => Convert(Bound(Area, "corrected", "Blob[0].Area", other, 1)), "同一标定");
            Reject(() => Convert(Bound(Area, "corrected", "Blob[0].Area", field, 0)), "另一图层");
            Reject(() => Convert(Bound(Length, "distance", "Distance", field, 1)), "另一图层");
            blobs.Set("Blob[0].Area", 1000d);
            Reject(() => Convert(Bound(Area, "blob", "Blob[0].Area")), "区域边界");
            var next = new Mat(200, 200, MatType.CV_8UC1, Scalar.Black);
            ctx.SetImage(0, next);
            Reject(() => Convert(Bound(Area, "blob", "Blob[1].Area")), "上一帧");
            Cv2.Rectangle(next, new Point(4, 40), new Point(44, 65), Scalar.White, -1);
            RunOp("Basic Blob Detect", ParamBag.FromYaml(new YamlMappingNode()), "outside");
            Reject(() => Convert(Bound(Area, "outside", "Blob[0].Area")), "超出标定");
            var extended = Convert(Bound(Area, "outside", "Blob[0].Area", extend: true));
            Check(extended.Get("Warning") is true && extended.Get("含外推区域") is true, "外推警告");
            Console.WriteLine("PASS 校正图、转发图层、无几何、错量纲、错层、错标定、换帧、结果缺失、非法值及外推检查");
        }
        finally
        {
            engine.Reset();
            foreach (var file in dir.EnumerateFiles("*.escal")) file.Delete();
            dir.Delete();
        }
    }
}

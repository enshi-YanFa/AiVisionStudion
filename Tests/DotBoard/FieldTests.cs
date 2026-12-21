using System.Globalization;
using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

internal static class FieldTests
{
    const int Width = 1120, Height = 1000;
    const double Pitch = 34, Scale = 2.5 / Pitch;
    static readonly Point2d Origin = new((Width-1)*.5, (Height-1)*.5);
    static Point2d Lens(double x, double y)
    {
        double r = (x*x+y*y)/360000;
        return Origin + new Point2d(x*(1.008+.055*r+.003*r*r) + .003*y + .00002*x*y,
            y*(.992+.055*r+.003*r*r) + .00001*x*x);
    }
    static void Check(bool ok, string why)
    {
        if (!ok) throw new Exception(why);
    }
    static void Reject(Action action, string part)
    {
        try { action(); }
        catch (Exception e) when (e.Message.Contains(part)) { return; }
        throw new Exception("Expected rejection: " + part);
    }
    static string Text(double x) => x.ToString("R", CultureInfo.InvariantCulture);
    static YamlMappingNode Point(Point2d q) => new() { { "X", Text(q.X) }, { "Y", Text(q.Y) } };
    static Mat Board(double cx, double cy, double angle)
    {
        var image = new Mat(Height, Width, MatType.CV_8UC1, Scalar.White);
        var (s,c) = Math.SinCos(angle);
        for (int y = -3; y <= 3; y++)
        for (int x = -3; x <= 3; x++)
        {
            var q = Lens(cx + Pitch*(x*c - y*s), cy + Pitch*(x*s + y*c));
            Cv2.Circle(image, new Point((int)Math.Round(q.X*256), (int)Math.Round(q.Y*256)),
                (int)(Pitch*64), Scalar.Black, -1, LineTypes.AntiAlias, 8);
        }
        return image;
    }

    internal static void Run(string dir)
    {
        Check(!Directory.Exists(dir), "Use a fresh directory for test projects");
        var folder = Directory.CreateDirectory(Path.Combine(dir, "原图")).FullName;
        var file = Path.Combine(dir, "全视野.escal");
        var generator = OperatorRegistry.Get("2D Calib Trans");
        var apply = OperatorRegistry.Get("2D Unit Conversion");
        var engine = new ExecutionEngine();
        var ctx = engine.Context;
        var gen = new YamlMappingNode { { "Full Field", "true" }, { "Field Directory", folder },
            { "Export File", file }, { "Columns", "7" }, { "Rows", "7" }, { "Spacing mm", "2.5" }, { "Diameter mm", "1.25" } };
        bool Fit() => generator.Run(ctx, ParamBag.FromYaml(gen));
        int index = 0;
        for (int j = -1; j <= 1; j++)
        for (int i = -1; i <= 1; i++)
        {
            using var photo = Board(i*360, j*320, ++index*.041-.19);
            Cv2.ImWrite(Path.Combine(folder, index+".png"), photo);
        }
        var last = Path.Combine(folder, "9.png");
        var original = File.ReadAllBytes(last);
        File.Copy(Path.Combine(folder,"5.png"), last, true);
        Reject(() => Fit(), "右下");
        Check(!File.Exists(file), "incomplete coverage exported");
        File.WriteAllBytes(last, original);
        Check(Fit(), "fit");
        Console.WriteLine(ctx.Vars.Get("Message"));
        double after = (double)ctx.Vars.Get("分区验证最大误差mm");
        double before = (double)ctx.Vars.Get("补偿前最大误差mm");
        Check(after < before*.25 && after < .15, "cross-validation");
        var saved = File.ReadAllBytes(file);
        gen.Add("Max Error mm", "0.000001");
        Reject(() => Fit(), "超过上限");
        Check(saved.SequenceEqual(File.ReadAllBytes(file)), "failed calibration overwrote file");
        gen.Children.Remove(new YamlScalarNode("Max Error mm"));
        using var probe = Board(0, 0, 0);
        ctx.SetImage(0, probe.Clone());
        YamlMappingNode Action(string mode) => new() { { "File", file }, { "Field Action", mode } };
        YamlMappingNode Pair(Point2d a, Point2d b)
        {
            var p = Action("原图两点补偿");
            p.Add("Point1 Input", Point(a));
            p.Add("Point2 Input", Point(b));
            return p;
        }
        double Measure(YamlMappingNode map)
        {
            ctx.Vars = new();
            Check(apply.Run(ctx, ParamBag.FromYaml(map)), "apply");
            return Convert.ToDouble(ctx.Vars.Get("实际长度mm"));
        }
        Reject(() => Measure(Action("单图比例换算")), "缺少位置");
        var beyond = Pair(new Point2d(1,1), Origin);
        Reject(() => Measure(beyond), "覆盖范围");
        beyond.Add("Allow Extrapolation", "true");
        Check(Measure(beyond)>0 && ctx.Vars.Get("Warning") is true, "extrapolation");
        double worst = 0;
        foreach (var (ax,ay,bx,by) in new[] { (-395,-340,391,357), (10,24,112,180), (360,-360,381,335), (-380,-337,-180,-317) })
        {
            double reference = Scale * new Point2d(ax,ay).DistanceTo(new Point2d(bx,by));
            double measured = Measure(Pair(Lens(ax,ay), Lens(bx,by)));
            worst = Math.Max(worst, Math.Abs(reference-measured));
            Console.WriteLine($"reference {reference:F6} mm, measured {measured:F6} mm");
        }
        Check(worst < .10, "independent lengths");
        var rect = Action("输出校正图");
        Reject(() => Measure(rect), "独立");
        rect.Add("IM Out", "1");
        Measure(rect);
        var corrected = ctx.Images.Get(1);
        Check(corrected.At<byte>(0,0) == 0 && corrected.At<byte>(500,560) == 0 &&
            corrected.At<byte>(500,575)>220 && Cv2.Norm(probe,ctx.Images.Get(0))==0, "correction or mask");
        var converted = Action("校正图长度换算");
        converted.Add("Pixel Length","34");
        Reject(() => Measure(converted), "校正图层");
        converted.Add("IM In","1");
        Check(Math.Abs(Measure(converted)-2.5)<.02, "corrected scale");
        var twice = Pair(Origin,Lens(25,25));
        twice.Add("IM In","1");
        Reject(() => Measure(twice), "重复补偿");
        engine.Reset();

        var project = ProjectFile.Create();
        var ops = project.Single().Operations;
        Operation Add(string driver, YamlMappingNode values)
        {
            var op = new Operation { Driver = driver, Name = driver, Version = DriverCatalog.Get(driver).Version,
                ParametersRaw = new YamlMappingNode { { "value", values } } };
            ops.Add(op);
            return op;
        }
        Add(generator.Driver, gen);
        Add("LoadImage", new() { { "Type", "File" }, { "File", Path.Combine(folder,"5.png") }, { "IM Out","0" } });
        var measure = Add("Basic P2P Measure", new() { { "Point1 Input", Point(Lens(-300,0)) }, { "Point2 Input", Point(Lens(300,0)) } });
        var length = Add(apply.Driver, Action("原图两点补偿"));
        var bind = new YamlMappingNode();
        foreach(int n in new[] {1,2})
        {
            var path = new YamlSequenceNode(new YamlMappingNode { { "_name", "原图端点"+n } });
            var source = new YamlMappingNode { { "_uuid", measure.Uuid }, { "_variable", path } };
            bind.Add("Point"+n+" Input",new YamlMappingNode { { "_binded","true" }, { "_target",source } });
        }
        ((YamlMappingNode)length.ParametersRaw).Add("bind",bind);
        Add(apply.Driver,rect);
        Add(apply.Driver,converted);
        var pathProject = Path.Combine(dir,"全视野验证.aivs");
        Check(ProjectFile.SaveAll(pathProject,project), "project save");
        var restored = ProjectFile.Load(pathProject).Single().Operations;
        engine.Context.WriteRoot = dir;
        engine.Run(restored,(message,error) => { if(error) Console.WriteLine(message); });
        Check(restored.All(o=>o.State==OpState.Ok), string.Join(" ",restored.Select(o=>o.ErrorMessage)));
        Check(Math.Abs((double)engine.Context.OpOutputs[length.Uuid].Get("实际长度mm")-600*Scale)<.10, "bound measurement");
        engine.Reset();
        Console.WriteLine("PASS: multi-view fit, missing zone, independent lengths, over-limit protection, extrapolation, remap, double correction, bound project");
        LargeSensor(dir);
    }

    private static void LargeSensor(string dir)
    {
        const int side = 5120;
        var photos = Directory.CreateDirectory(Path.Combine(dir, "大图")).FullName;
        var file = Path.Combine(dir, "大图.escal");
        Point2d Lens5k(double x, double y)
        {
            double k = 1 + .016*(x*x+y*y)/(2560*2560);
            return new Point2d(2559.5+x*k, 2559.5+y*k);
        }
        for (int j = -1; j <= 1; j++)
        for (int i = -1; i <= 1; i++)
        {
            using var img = new Mat(side, side, MatType.CV_8UC1, Scalar.White);
            for (int v = -3; v <= 3; v++)
            for (int u = -3; u <= 3; u++)
            {
                var q = Lens5k(1900*i+100*u, 1900*j+100*v);
                Cv2.Circle(img, new Point((int)Math.Round(q.X*256), (int)Math.Round(q.Y*256)),
                    25*256, Scalar.Black, -1, LineTypes.AntiAlias, 8);
            }
            Cv2.ImWrite(Path.Combine(photos, (5+3*j+i)+".png"), img);
        }
        var gen = new YamlMappingNode { { "Full Field", "true" }, { "Field Directory", photos }, { "Export File", file } };
        var pair = new YamlMappingNode { { "Field Action", "原图两点补偿" }, { "File", file },
            { "Point1 Input", Point(Lens5k(-2000,-1500)) }, { "Point2 Input", Point(Lens5k(2000,1500)) } };
        var rect = new YamlMappingNode { { "Field Action","输出校正图" }, { "File",file }, { "IM Out","1" } };
        var engine = new ExecutionEngine();
        try
        {
            var ctx = engine.Context;
            Check(OperatorRegistry.Get("2D Calib Trans").Run(ctx,ParamBag.FromYaml(gen)), "5k fit");
            Console.WriteLine(ctx.Vars.Get("Message"));
            ctx.SetImage(0, Cv2.ImRead(Path.Combine(photos,"9.png"), ImreadModes.Grayscale));
            var apply = OperatorRegistry.Get("2D Unit Conversion");
            Check(apply.Run(ctx, ParamBag.FromYaml(pair)), "5k length");
            Console.WriteLine("5120x5120 nominal 125 mm: " + ctx.Vars.Get("Message"));
            Check(Math.Abs((double)ctx.Vars.Get("实际长度mm") - 125)<.05, "5k diagonal");
            for(int i=0; i<2; i++)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                Check(apply.Run(ctx, ParamBag.FromYaml(rect)), "5k rectification");
                var result = ctx.Images.Get(1);
                Check(result.Width==side && result.Height==side && result.At<byte>(4460,4460)<10 &&
                    result.At<byte>(4460,4510)>240, "5k corner correction");
                Console.WriteLine($"PASS: 5120x5120 remap {i+1} elapsed {timer.Elapsed.TotalMilliseconds:F1} ms");
            }
        }
        finally { engine.Reset(); }
    }
}

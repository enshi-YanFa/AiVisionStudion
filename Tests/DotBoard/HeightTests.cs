using System.Globalization;
using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

internal static class HeightTests
{
    const string Apply = "2D Unit Conversion";
    const double Thickness = 1.75, LowLift = .5, HighLift = 10.5;
    const double Low = LowLift + Thickness, High = HighLift + Thickness, Mid = (Low + High) / 2;
    const int Width = 900, Height = 800;

    static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    static void Near(double actual, double expected, string reason, double tolerance = 1e-8)
        => Check(Math.Abs(actual - expected) < tolerance, $"{reason}: {actual:R} != {expected:R}");

    static void Reject(Action action, string reason)
    {
        try { action(); }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or InvalidOperationException)
        {
            Console.WriteLine($"Rejected {reason}: {e.Message}");
            return;
        }
        throw new Exception("Not rejected: " + reason);
    }

    static string Num(double n) => n.ToString("R", CultureInfo.InvariantCulture);
    static YamlMappingNode PointAt(double x, double y) => new() { { "X", Num(x) }, { "Y", Num(y) } };
    static YamlMappingNode Parameters(string file, string action, double product = 5) => new()
    {
        { "File", file }, { "IM In", "0" }, { "Field Action", action }, { "Height Compensation", "true" },
        { "Product Height", Num(product) }, { "Product Lift", Num(Low) }
    };

    static HeightLayer Generate(OpContext ctx, string dir, int pitch, double lift)
    {
        var image = new Mat(Height, Width, MatType.CV_8UC1, Scalar.White);
        ctx.SetImage(0, image);
        for (int row = -3; row <= 3; row++)
        for (int col = -3; col <= 3; col++)
            Cv2.Circle(image, new Point(Width/2 + col*pitch, Height/2 + row*pitch),
                pitch/4, Scalar.Black, -1, LineTypes.AntiAlias);
        string path = Path.Combine(dir, $"层{pitch}.escal");
        var config = new YamlMappingNode
        {
            { "Export File", path }, { "Record Height", "true" },
            { "Board Thickness", Num(Thickness) }, { "Board Lift", Num(lift) }
        };
        ctx.Vars = new();
        Check(OperatorRegistry.Get("2D Calib Trans").Run(ctx, ParamBag.FromYaml(config)), "generate layer");
        var data = LengthCalibration.Load(path);
        Check(data.ThicknessMm == Thickness && data.LiftMm == lift, "single-layer height metadata");
        Near(data.Scale, 2.5 / pitch, "known dot pitch", 1e-5);
        return new(lift, Thickness, data);
    }

    // Inverse field in millimetres. The layers have different cubic distortion and support.
    static HeightLayer Field(HeightLayer layer, double cubic, int margin)
    {
        var scalar = layer.Calibration;
        var coeff = new double[20];
        coeff[0] = Width * scalar.Scale / 2;
        coeff[11] = Height * scalar.Scale / 2;
        coeff[5] = cubic;
        int x = Width - margin, y = Height - margin;
        double coverage = (x-margin)*(y-margin)*100d/Width/Height;
        var field = new PlanarField(coeff, [margin,margin, x,margin, x,y, margin,y], 9, .01, .1,
            coverage, Enumerable.Repeat(.01, 9).ToArray());
        return new(layer.LiftMm, layer.ThicknessMm,
            scalar with { Format = LengthCalibration.FieldVersion, Field = field });
    }

    public static void Run(string directory)
    {
        string dir = Path.GetFullPath(directory);
        Check(!Directory.Exists(dir) || !Directory.EnumerateFileSystemEntries(dir).Any(), "Use an empty test directory");
        Directory.CreateDirectory(dir);
        var engine = new ExecutionEngine();
        var ctx = engine.Context;
        var apply = OperatorRegistry.Get(Apply);
        VarPool RunStep(YamlMappingNode values)
        {
            ctx.Vars = new();
            Check(apply.Run(ctx, ParamBag.FromYaml(values)), "application returned false");
            return ctx.Vars;
        }
        try
        {
            ctx.WriteRoot = dir;
            var low = Generate(ctx, dir, 60, LowLift);
            var high = Generate(ctx, dir, 64, HighLift);
            var third = Generate(ctx, dir, 72, 20.5);
            string scalar = Path.Combine(dir, "三层.escal");
            string multi = Path.Combine(dir, "多高度全视野.escal");
            string photo = Path.Combine(dir, "离线原图.png");
            Check(Cv2.ImWrite(photo, ctx.Images.Get(0)), "write test image");
            HeightCalibration.Create([third,low,high]).Save(scalar);
            var model = HeightCalibration.Load(scalar);
            Near(model.At(Low, out _, out _).Scale, low.Calibration.Scale, "first");
            Near(model.At(High, out _, out _).Scale, high.Calibration.Scale, "middle");
            Near(model.At(High+10, out _, out _).Scale, third.Calibration.Scale, "last");
            double midScale = (low.Calibration.Scale + high.Calibration.Scale)/2;
            Near(model.At(Mid, out var a, out var b).Scale, midScale, "first interval");
            Check(a.HeightMm == Low && b.HeightMm == High, "wrong interpolation bracket");
            Near(model.At(High+2.5, out _, out _).Scale, .75*high.Calibration.Scale + .25*third.Calibration.Scale,
                "second interval");
            Reject(() => model.At(Low-.01, out _, out _), "below minimum");
            Reject(() => model.At(High+10.01, out _, out _), "above maximum");
            Reject(() => model.At(double.NaN, out _, out _), "non-finite height");
            Reject(() => HeightCalibration.Create([low]), "one layer");
            Reject(() => HeightCalibration.Create([low,low]), "duplicate height");
            Reject(() => HeightCalibration.Create([low,new(HighLift, Thickness,
                high.Calibration with { Width = 901 })]), "mixed image dimensions");
            Reject(() => HeightCalibration.Create([low,new(HighLift, Thickness,
                high.Calibration with { Columns = 8 })]), "mixed board patterns");
            Reject(() => HeightCalibration.Create([low,new(HighLift, Thickness + .2,
                high.Calibration)]), "conflicting thickness");
            Reject(() => HeightCalibration.Create([
                low with { Calibration = low.Calibration with { CameraSource = "OPT|A" } },
                high with { Calibration = high.Calibration with { CameraSource = "OPT|B" } }
            ]), "different cameras");
            Reject(() => HeightCalibration.Create([low,Field(high,.8,120)]), "mixed calibration kinds");
            string single = Path.Combine(dir, "层60.escal");
            byte[] saved = File.ReadAllBytes(single);
            Reject(() => model.Save(single), "overwrite a single-height file");
            Reject(() => high.Calibration.Save(single), "overwrite another height");
            Reject(() => low.Calibration.Save(scalar), "overwrite a multi-height file");
            Reject(() => model.At(Mid, out _, out _).Save(Path.Combine(dir, "插值层.escal")), "export an interpolated layer");
            Check(saved.SequenceEqual(File.ReadAllBytes(single)), "single-layer file changed");
            var plain = new YamlMappingNode { { "File", single }, { "Pixel Length","100" } };
            Near((double)RunStep(plain).Get("实际长度mm"), 100*low.Calibration.Scale, "single layer default");
            plain.Children["File"] = new YamlScalarNode(scalar);
            Reject(() => RunStep(plain), "multi-height without height selection");
            var compensated = Parameters(scalar, "单图比例换算");
            compensated.Add("Pixel Length", "100");
            Near((double)RunStep(compensated).Get("实际长度mm"), 100*midScale, "scalar compensation");
            Near((double)ctx.Vars.Get("被测面高度mm"), Mid, "product plus fixture");
            compensated.Children["Product Height"] = new YamlScalarNode("-1");
            Reject(() => RunStep(compensated), "negative product height");
            Console.WriteLine("PASS: generated metadata, scalar interpolation, sorted ranges, safe saves and invalid inputs");

            var full = HeightCalibration.Create([Field(low,.2,80), Field(high,.8,120)]);
            full.Save(multi);
            var pair = Parameters(multi, "原图两点补偿");
            pair.Add("Point1 Input", PointAt(269.5,399.5));
            pair.Add("Point2 Input", PointAt(629.5,399.5));
            // These endpoints are at normalized x = +/-0.4. Both the slope and cubic term must change.
            Near((double)RunStep(pair).Get("实际长度mm"), 360*midScale + 2*.5*Math.Pow(.4,3), "interpolated field");
            pair.Children["Point1 Input"] = PointAt(100,399.5);
            Reject(() => RunStep(pair), "outside common coverage");
            pair.Add("Allow Extrapolation", "true");
            pair.Children["Product Height"] = new YamlScalarNode("12");
            Reject(() => RunStep(pair), "height extrapolation despite spatial extrapolation switch");

            var rect = Parameters(multi, "输出校正图");
            rect.Add("IM Out", "1");
            var convert = new YamlMappingNode
            {
                { "Field Action", "校正图长度换算" }, { "File", multi }, { "IM In", "1" }, { "Pixel Length","100" }
            };
            Reject(() => RunStep(convert), "missing corrected layer");
            foreach (var (h, expected) in new[] { (Mid, midScale), (Low, low.Calibration.Scale) })
            {
                rect.Children["Product Height"] = new YamlScalarNode(Num(h - Low));
                RunStep(rect);
                Check((ctx.Images.Get(1).At<byte>(400,100) == 0) == (h == Mid), "height-specific coverage cache");
                Near((double)RunStep(convert).Get("实际长度mm"), 100*expected, "inherited corrected scale");
                Near((double)ctx.Vars.Get("被测面高度mm"), h, "inherited height");
            }
            Console.WriteLine("PASS: interpolated full field, support intersection, remap cache and corrected layer height");
            SinglePlaneEstimates(RunStep, dir, low, single, scalar);
            engine.Reset();
            Project(engine, dir, single, multi, photo, low.Calibration.Scale, midScale);
        }
        finally { engine.Reset(); }
    }

    static void SinglePlaneEstimates(Func<YamlMappingNode,VarPool> run, string dir, HeightLayer low,
        string recorded, string multi)
    {
        const string distance = "单层有效物距估算", rate = "单层实测变化率";
        string legacy = Path.Combine(dir, "旧单层.escal");
        string field = Path.Combine(dir, "旧全视野.escal");
        (low.Calibration with { LiftMm = null, ThicknessMm = null }).Save(legacy);
        (Field(low,.2,80).Calibration with { LiftMm = null, ThicknessMm = null }).Save(field);
        double reference = 100 * low.Calibration.Scale;
        VarPool Verify(YamlMappingNode input, double expected, string label, bool changed = true)
        {
            var values = run(input);
            Near((double)values.Get("实际长度mm"), expected, label);
            if (changed) Check(values.Get("Warning") is true, $"missing estimate warning: {label}");
            return values;
        }
        // The helper adds a 2.25 mm fixture. The target is therefore 7.25 mm above the datum.
        var p = Parameters(legacy, "单图比例换算");
        p.Add("Pixel Length", "100");
        p.Add("Height Method", distance);
        p.Add("Board Height", Num(Low));
        p.Add("Effective Distance", "250");
        Verify(p, reference * .98, "legacy scalar, +5 mm at D=250");
        p.Children["Board Height"] = Num(High);
        Verify(p, reference * 1.02, "legacy scalar, -5 mm");
        p.Children["Board Height"] = Num(Mid);
        Verify(p, reference, "equal planes", false);
        p.Children["File"] = recorded;
        Reject(() => run(p), "manual height conflicts with recorded plane");
        p.Children.Remove(new YamlScalarNode("Board Height"));
        Verify(p, reference * .98, "use recorded board thickness and lift once");
        foreach (string invalid in new[] { "0", "-10", "5", "4", "NaN" })
        {
            p.Children["Effective Distance"] = invalid;
            Reject(() => run(p), "invalid effective distance " + invalid);
        }
        var withDistance = Path.Combine(dir, "含物距.escal");
        (LengthCalibration.Load(recorded) with { EffectiveDistanceMm = 500 }).Save(withDistance);
        p.Children["File"] = withDistance;
        p.Children["Effective Distance"] = "0";
        var stored = Verify(p, reference * .99, "distance from file");
        Near((double)stored.Get("补偿有效物距mm"), 500, "stored distance output");
        p.Children["Effective Distance"] = "250";
        var manual = Verify(p, reference * .98, "manual distance override");
        Near((double)manual.Get("补偿有效物距mm"), 250, "manual distance output");
        Near((double)manual.Get("标定文件有效物距mm"), 500, "file distance output");
        p.Children["File"] = recorded;
        p.Children.Remove(new YamlScalarNode("Effective Distance"));
        p.Children["Height Method"] = rate;
        p.Add("Scale Rate", "-0.25");
        Verify(p, reference * .9875, "signed relative rate in percent per mm");
        p.Children["Product Height"] = "0";
        Verify(p, reference, "equal planes with measured rate", false);
        p.Children["Product Height"] = "5";
        p.Children["Scale Rate"] = "0.1";
        Verify(p, reference * 1.005, "positive measured rate");
        foreach (string invalid in new[] { "0", "-20", "-21", "NaN" })
        {
            p.Children["Scale Rate"] = invalid;
            Reject(() => run(p), "invalid scale rate " + invalid);
        }
        p.Children["Scale Rate"] = "-0.25";
        p.Children["File"] = multi;
        Reject(() => run(p), "single-layer estimate on multi-height file");
        p.Children["File"] = recorded;
        p.Children["Height Method"] = "多高度实拍";
        Reject(() => run(p), "multi-height mode on single-layer file");

        var pair = Parameters(field, "原图两点补偿");
        pair.Add("Board Height", Num(Low));
        pair.Add("Height Method", distance);
        pair.Add("Effective Distance", "250");
        pair.Add("Point1 Input", PointAt(269.5,399.5));
        pair.Add("Point2 Input", PointAt(629.5,399.5));
        double baseDistance = 360*low.Calibration.Scale + 2*.2*Math.Pow(.4,3);
        Verify(pair, baseDistance * .98, "single-layer correction scales full nonlinear mapping");
        var rect = Parameters(field, "输出校正图");
        rect.Add("IM Out", "2");
        rect.Add("Board Height", Num(Low));
        rect.Add("Height Method", rate);
        rect.Add("Scale Rate", "-0.25");
        Check(run(rect).Get("Warning") is true, "estimated field must warn");
        var convert = new YamlMappingNode
        {
            { "Field Action", "校正图长度换算" }, { "File", field }, { "IM In", "2" }, { "Pixel Length","100" }
        };
        var converted = Verify(convert, reference * .9875, "corrected scalar inherits estimated rate exactly once");
        Near((double)converted.Get("被测面高度mm"), Mid, "inherited plane for single-layer estimate");
        Console.WriteLine("PASS: old single-layer files, effective distance, signed rate, inherited estimates and input protection");
    }

    static void Project(ExecutionEngine engine, string dir, string single, string multi,
        string photo, double lowScale, double midScale)
    {
        var project = ProjectFile.Create();
        var ops = project.Single().Operations;
        Operation Add(string driver, string name, YamlMappingNode values,
            params (string Key, Operation Source, string Port)[] bindings)
        {
            var parameters = new YamlMappingNode { { "value", values } };
            var bind = new YamlMappingNode();
            foreach (var (key, source, port) in bindings)
            {
                var path = new YamlSequenceNode(new YamlMappingNode { { "_name", port } });
                var target = new YamlMappingNode { { "_uuid", source.Uuid }, { "_variable",path } };
                bind.Add(key, new YamlMappingNode { { "_binded","true" }, { "_target",target } });
            }
            if (bindings.Length > 0) parameters.Add("bind",bind);
            var op = new Operation { Driver = driver, Name = name, Version = DriverCatalog.Get(driver).Version,
                ParametersRaw = parameters };
            ops.Add(op);
            return op;
        }
        Add("LoadImage","离线原图",new() { {"Type","File"}, {"File",photo}, {"IM Out","0"} });
        var height = Add(Apply,"模拟输入产品高度 5 mm",new()
        {
            {"File",single}, {"IM In","0"}, {"Field Action","单图比例换算"}, {"Pixel Length",Num(5/lowScale)}
        });
        var correction = Parameters(multi,"输出校正图",0);
        correction.Add("IM Out","1");
        Add(Apply,"使用绑定高度校正",correction,("Product Height",height,"实际长度mm"));
        var distance = Add("Basic P2P Measure","校正图距离 100 px",new()
        {
            {"IM In","1"}, {"Point1 Input",PointAt(300,300)}, {"Point2 Input",PointAt(360,380)}
        });
        var result = Add(Apply,"继承校正图的测量高度",new()
        {
            {"IM In","1"}, {"File",multi}, {"Field Action","校正图长度换算"}, {"Pixel Length","0"}
        }, ("Pixel Length",distance,"Distance"));
        var saved = Parameters(Path.Combine(dir, "含物距.escal"), "单图比例换算");
        saved.Add("Height Method","单层有效物距估算");
        saved.Add("Effective Distance","0");
        saved.Add("Pixel Length","100");
        var estimate = Add(Apply,"读取单层文件有效物距",saved);
        string path = Path.Combine(dir,"多高度绑定验证.aivs");
        Check(ProjectFile.SaveAll(path,project),"save multi-height project");
        var restored = ProjectFile.Load(path).Single().Operations;
        engine.Context.ProjectDir = engine.Context.WriteRoot = dir;
        engine.Run(restored,(s,err)=>{ if(err) Console.WriteLine(s); });
        Check(restored.All(x => x.State == OpState.Ok), string.Join(", ",restored.Select(x=>x.Name+x.ErrorMessage)));
        var output = engine.Context.OpOutputs[result.Uuid];
        Near((double)output.Get("被测面高度mm"), Mid, "height binding");
        Near((double)output.Get("实际长度mm"), 100*midScale, "project result");
        Near((double)engine.Context.OpOutputs[estimate.Uuid].Get("实际长度mm"), 99*lowScale, "project distance fallback");
        Console.WriteLine($"PASS: {path}, Z={Mid:F3} mm, 100 px = {100*midScale:F6} mm");
    }
}

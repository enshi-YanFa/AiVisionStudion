using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Views;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

if (args is ["--first-frame", var replay])
{
    // Start before any OpenCV call. Use one fresh process per image.
    var watch = System.Diagnostics.Stopwatch.StartNew();
    Task.Run(AiVisionStudio.Services.TemplateMatchWarmup.Run).GetAwaiter().GetResult();
    Console.WriteLine($"Warmup {watch.Elapsed.TotalMilliseconds:F1} ms");
    var engine = new AiVisionStudio.Services.ExecutionEngine();
    using var images = engine.Context.Images;
    using var devices = engine.Context.DeviceRuntime;
    var path = Path.GetFullPath(replay);
    engine.Context.ProjectDir = Path.GetDirectoryName(path);
    var steps = AiVisionStudio.Services.ProjectFile.Load(path).First().Operations.ToList();
    if (steps.Count != 2 || steps[0].Driver != "LoadImage" || steps[1].Driver != "Basic Shape Match")
        throw new ArgumentException("仅支持加载图片和模板匹配两步的测试工程");
    string first = null;
    try
    {
        for (int frame = 1; frame <= 3; frame++)
        {
            engine.Run(steps, (s, error) => { if (error) Console.Error.WriteLine(s); });
            if (steps.Any(step => step.State != AiVisionStudio.Models.OpState.Ok))
                throw new Exception("回放未通过");
            var vars = engine.Context.Vars;
            Console.WriteLine($"Frame {frame} {steps[1].ElapsedMs:F1} ms, hits={vars.Get("MatchCount")}");
            Console.WriteLine(vars.Get("MatchPerformance"));
            var json = System.Text.Json.JsonSerializer.Serialize(vars.Get("Matches"));
            first ??= json;
            if (json != first) throw new Exception("首帧与后续帧的匹配结果不一致");
        }
    }
    finally { engine.Reset(); }
    return;
}

using var model = new Mat(82, 106, MatType.CV_8UC1, Scalar.All(34));
Cv2.Rectangle(model, new Rect(8, 8, 24, 63), Scalar.All(220), -1);
Cv2.Rectangle(model, new Rect(10, 50, 85, 21), Scalar.All(220), -1);
Cv2.Circle(model, new Point(67, 22), 13, Scalar.All(145), -1);
Cv2.Circle(model, new Point(20, 19), 6, Scalar.All(34), -1);
var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".aiv2dmodel");
Cv2.ImEncode(".bmp", model, out var bytes);
File.WriteAllBytes(file, bytes);
try
{
    if (args is ["--layout-synthetic", var syntheticDir])
    {
        var image = Path.ChangeExtension(file, ".png");
        try
        {
            using var frame = new Mat(320, 480, MatType.CV_8UC1, Scalar.All(34));
            using (var crop = new Mat(frame, new Rect(55, 43, model.Width, model.Height))) model.CopyTo(crop);
            File.WriteAllBytes(image, frame.ImEncode(".png"));
            var region = new TemplateRegion("rect2d", 108, 84, model.Width, model.Height, 0, 0, [], 55, 43);
            File.WriteAllBytes(file, region.Attach(bytes, new Point2d(53, 51)));
            VerifyLayout(file, image, syntheticDir);
            Console.WriteLine("Synthetic matching tabs, navigation, editors and CSV passed");
        }
        finally { File.Delete(image); }
        return;
    }
    if (args is ["--layout", var modelPath, var sourcePath, var outputDir])
    {
        VerifyLayout(modelPath, sourcePath, outputDir);
        return;
    }
    if (args is ["--composite", var reference, var sourceDirectory])
    {
        var list = Directory.GetFiles(sourceDirectory,"*.png").Order().ToArray();
        var referenceBytes=File.ReadAllBytes(reference);
        var options=ParamBag.FromYaml(new YamlMappingNode { {"Shape Min Score","0.65"}, {"Outline Mode","AutoOutline"} });
        var training=list.Where((_,n)=>n%2==1).ToArray();
        var holdout=list.Except(training).ToArray();
        var result=ShapeMatchOp.TrainCollection(referenceBytes,training,options,60,false,default);
        if (result.Bytes == null) throw new Exception(string.Join(",",result.Rows.Select(r=>r.Status)));
        Console.WriteLine($"Composite: {result.Included}/{training.Length}, sigma={result.Sigma}");
        var test=ShapeMatchOp.TrainCollection(result.Bytes,holdout,options,60,true,default);
        foreach(var item in test.Rows) Console.WriteLine($"{Path.GetFileName(item.Path)} {item.Status} {item.Score:F4}");
        Console.WriteLine($"Holdout: {test.Included}/{holdout.Length}");
        if (test.Included==0) throw new Exception("No matches on held out images");
        return;
    }
    if (args is ["--ring-series", var ringPath, var ringImages])
    {
        var ctx = new OpContext();
        using var runtime = ctx.DeviceRuntime;
        using var pool = ctx.Images;
        var map = new YamlMappingNode { { "Model File", Path.GetFullPath(ringPath) },
            { "Match Method", "Shape" }, { "Outline Mode", "AutoOutline" },
            { "Shape Filter", "Adaptive" }, { "Shape Min Score", "0.65" } };
        var op = new ShapeMatchOp();
        var files = Directory.GetFiles(ringImages, "*.png").Order().ToArray();
        if (files.Length == 0) throw new Exception("Empty test series");
        using var ring = Cv2.ImRead(ringPath, ImreadModes.Unchanged);
        using var alpha = new Mat();
        Cv2.ExtractChannel(ring, alpha, 3);
        var retrain = new YamlMappingNode { { "Model File", file }, { "Match Method", "Shape" },
            { "Outline Mode", "AutoOutline" }, { "Shape Start Angle", "0" }, { "Shape End Angle", "0" } };
        int accepted = 0, created = 0;
        foreach (string path in files)
        {
            ctx.SetImage(0, Cv2.ImRead(path, ImreadModes.Grayscale));
            ctx.Vars = new VarPool();
            op.Run(ctx, ParamBag.FromYaml(map));
            if (ctx.Vars.Get("MatchStatus") is not true) throw new Exception("Missed " + path);
            accepted++;
            double centerX = ctx.Vars.GetDouble("X"), centerY = ctx.Vars.GetDouble("Y");
            int x = (int)centerX, y = (int)centerY;
            Console.Write($"{Path.GetFileName(path)} sigma={ctx.Vars.Get("TrainingSigma")} points={ctx.Vars.Get("TrainingPoints")} score={ctx.Vars.Get("Score")} x={centerX} y={centerY}");
            // Rebuild a fresh masked template at this frame's location. The temporary
            // file keeps the same name throughout, exercising the cache invalidation.
            using var crop = new Mat(ctx.Images.Get(0), new Rect(x-ring.Width/2, y-ring.Height/2, ring.Width, ring.Height));
            using var packed = new Mat();
            Cv2.Merge([crop, crop, crop, alpha], packed);
            File.WriteAllBytes(file, packed.ImEncode(".png"));
            ctx.Vars = new VarPool();
            op.Run(ctx, ParamBag.FromYaml(retrain));
            int count = (int)ctx.Vars.GetDouble("TrainingPoints");
            Console.WriteLine($" retrained={count}");
            if (count < 4) throw new Exception("No usable features in " + path);
            created++;
        }
        Console.WriteLine($"Accepted {accepted}/{files.Length}, retrained {created}/{files.Length}");
        for (int n = 1; n <= 8; n++)
        {
            var negative = new Mat(600, 800, MatType.CV_8UC1, Scalar.All(40));
            ctx.SetImage(0, negative);
            if (n > 4)
            {
                Cv2.Circle(negative, new Point(400, 300), 150+(n-6)*8, Scalar.All(132), -1);
                Cv2.Circle(negative, new Point(400, 300), 60, Scalar.All(40), -1);
            }
            using var noise = new Mat(negative.Size(), MatType.CV_16SC1);
            Cv2.Randn(noise, 0, 25+15*((n-1)%4));
            Cv2.Add(negative, noise, negative, null, 0);
            ctx.Vars = new VarPool();
            op.Run(ctx, ParamBag.FromYaml(map));
            Console.WriteLine($"negative {n} score={ctx.Vars.Get("CandidateScore")}");
            if (ctx.Vars.Get("MatchStatus") is not false) throw new Exception("False positive");
        }
        return;
    }
    if (args is ["--warm-series", _, _])
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Task.Run(AiVisionStudio.Services.TemplateMatchWarmup.Run).GetAwaiter().GetResult();
        Console.WriteLine($"Warmup {clock.Elapsed.TotalMilliseconds:F1} ms");
        args[0] = "--series";
    }
    if (args is ["--series", var modelFile, var directory])
    {
        var engine = new AiVisionStudio.Services.ExecutionEngine();
        var ctx = engine.Context;
        using var runtime = ctx.DeviceRuntime;
        using var pool = ctx.Images;
        var map = new YamlMappingNode { { "Model File", Path.GetFullPath(modelFile) },
            { "Match Method","Shape" }, { "Scale Search","true" }, { "Scale Minimum","0.7" },
            { "Scale Maximum","1.5" }, { "Shape Start Angle","-180" }, { "Shape End Angle","180" } };
        var op = new AiVisionStudio.Models.Operation { Driver = "Basic Shape Match", Name = "模板匹配",
            ParametersRaw = new YamlMappingNode { { "value", map } } };
        foreach (string path in Directory.GetFiles(directory,"*.png").Order())
        {
            ctx.SetImage(0,Cv2.ImRead(path,ImreadModes.Color));
            engine.Run([op],(s,e)=>{if(e)Console.WriteLine(s);});
            double V(string key) => Convert.ToDouble(ctx.Vars.Get(key));
            Console.WriteLine($"{Path.GetFileName(path)} {op.ElapsedMs:F1} {op.State} {V("X"):F1} {V("Y"):F1} {V("Angle"):F2} {V("Score"):F4} {V("Scale"):F2}");
        }
        return;
    }
    if (args is ["--gear", var gearFile, ..])
    {
        var engine = new AiVisionStudio.Services.ExecutionEngine();
        var ctx = engine.Context;
        using var runtime = ctx.DeviceRuntime;
        using var pool = ctx.Images;
        using var part = Cv2.ImRead(gearFile, ImreadModes.Grayscale);
        var frame = new Mat();
        ctx.SetImage(0, frame);
        foreach (var mode in new[] { "Gray", "Shape", "GrayRotated" })
        {
            var map = new YamlMappingNode { { "Model File", Path.GetFullPath(gearFile) },
                { "Match Method", mode == "Shape" ? "Shape" : "Gray" } };
            if (mode == "GrayRotated") { map.Add("Gray Start Angle", "-180"); map.Add("Gray End Angle", "180"); }
            if (args.Contains("--scale")) map.Add("Scale Search","true");
            if (args.Contains("--accurate")) map.Add("Search Profile","Accurate");
            var operation = new AiVisionStudio.Models.Operation { Driver = "Basic Shape Match", Name = "模板匹配", ParametersRaw = new YamlMappingNode { { "value", map } } };
            var times = new List<double>();
            for (int i = 0; i < 7; i++)
            {
                int x = 420 + i * 7, y = 380 - i * 3;
                using var transform = Cv2.GetRotationMatrix2D(new Point2f(part.Width/2,part.Height/2),mode == "Gray" ? 0 : 10, 1);
                transform.Set(0,2,transform.At<double>(0,2)+x-part.Width/2);
                transform.Set(1,2,transform.At<double>(1,2)+y-part.Height/2);
                Cv2.WarpAffine(part,frame,transform,new Size(1280,960),borderValue:Scalar.All(32));
                frame.ConvertTo(frame,MatType.CV_8U,0.35,8);
                engine.Run([operation],(s,e)=>{if(e) Console.WriteLine(s);});
                var ok = operation.State == AiVisionStudio.Models.OpState.Ok;
                double ms = operation.ElapsedMs;
                if (i == 0) Console.WriteLine($"{mode} first={ms:F1}ms");
                if (i>=2) times.Add(ms);
                if (Math.Abs(Convert.ToDouble(ctx.Vars.Get("Angle")) - (mode == "Gray" ? 0 : -10)) > 0.5)
                    throw new Exception("Gear angle mismatch");
                if (!ok || Math.Abs(Convert.ToDouble(ctx.Vars.Get("X"))-x)>2 || Math.Abs(Convert.ToDouble(ctx.Vars.Get("Y"))-y)>2)
                    throw new Exception($"Missed {mode}: {ctx.Vars.Get("MatchDiagnostic")}");
            }
            Console.WriteLine($"{mode} median={times.Order().ElementAt(2):F1}ms range={times.Min():F1}-{times.Max():F1} score={ctx.Vars.Get("Score")} angle={ctx.Vars.Get("Angle")}");
        }
        return;
    }
    if (args is ["--full", var templatePath])
    {
        var ctx = new OpContext();
        using var runtime = ctx.DeviceRuntime;
        using var pool = ctx.Images;
        using var part = Cv2.ImRead(templatePath, ImreadModes.Grayscale);
        var frame = new Mat(3072, 4096, MatType.CV_8UC1, Scalar.All(255));
        ctx.SetImage(0, frame);
        for (int y = 250; y < 3000; y += 530)
            for (int x = 260; x < 4000; x += 650)
            {
                Cv2.Circle(frame, new Point(x, y), 130, Scalar.All(65), 45);
                Cv2.Rectangle(frame, new Rect(x - 195, y - 30, 115, 60), Scalar.All(90), -1);
            }
        using var target = new Mat(frame, new Rect(0, 0, part.Width, part.Height));
        part.CopyTo(target);
        foreach (var method in new[] { "Gray", "Shape" })
        {
            var map = new YamlMappingNode { { "Model File", Path.GetFullPath(templatePath) }, { "Match Method", method } };
            var op = new ShapeMatchOp();
            var times = new List<double>();
            for (int i = 0; i < 6; i++)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                if (!op.Run(ctx, ParamBag.FromYaml(map))) throw new Exception("Full frame missed target");
                if (i > 0) times.Add(timer.Elapsed.TotalMilliseconds);
                if (Math.Abs(Convert.ToDouble(ctx.Vars.Get("X")) - part.Width/2d) > 1 ||
                    Math.Abs(Convert.ToDouble(ctx.Vars.Get("Y")) - part.Height/2d) > 1) throw new Exception("Wrong location");
            }
            Console.WriteLine($"{method}: median={times.Order().ElementAt(2):F2}ms score={ctx.Vars.Get("Score")} angle={ctx.Vars.Get("Angle")}");
        }
        return;
    }
    if (args.Contains("--benchmark"))
    {
        var ctx = new OpContext();
        using var runtime = ctx.DeviceRuntime;
        using var pool = ctx.Images;
        var frame = new Mat(1536, 2048, MatType.CV_8UC1, Scalar.All(34));
        ctx.SetImage(0, frame);
        using var target = new Mat(frame, new Rect(947, 659, model.Width, model.Height));
        model.CopyTo(target);
        foreach (var method in new[] { "Gray", "Shape" })
        {
            var map = new YamlMappingNode
            {
                { "Model File", file }, { "Match Method", method }, { "Use Region", "true" },
                { "Region", new YamlMappingNode {
                    { "Type", "rect2d" }, { "rect2d", new YamlMappingNode {
                        { "Center", new YamlMappingNode { { "X", "1000" }, { "Y", "700" } } },
                        { "Size", new YamlMappingNode { { "Width", "480" }, { "Height", "320" } } },
                        { "Rotation", "0" }
                    } }
                } }
            };
            var op = new ShapeMatchOp();
            var times = new List<double>();
            for (int i = 0; i < 10; i++)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                if (!op.Run(ctx, ParamBag.FromYaml(map))) throw new Exception("Benchmark missed target");
                if (i >= 3) times.Add(timer.Elapsed.TotalMilliseconds);
                if (Math.Abs(Convert.ToDouble(ctx.Vars.Get("X")) - 1000) > 1 ||
                    Math.Abs(Convert.ToDouble(ctx.Vars.Get("Y")) - 700) > 1) throw new Exception("ROI offset");
            }
            Console.WriteLine($"{method}: median={times.Order().ElementAt(3):F2}ms score={ctx.Vars.Get("Score")} angle={ctx.Vars.Get("Angle")}");
        }
        return;
    }
    // Full-frame regression: a target crosses a strip boundary. Verify the original
    // coordinates and both scoring paths without relying on an external template.
    {
        var ctx = new OpContext();
        using var runtime = ctx.DeviceRuntime;
        using var pool = ctx.Images;
        var large = new Mat(1280, 1536, MatType.CV_8UC1, Scalar.All(34));
        ctx.SetImage(0, large);
        using var target = new Mat(large, new Rect(1227, 581, model.Width, model.Height));
        model.CopyTo(target);
        foreach (var method in new[] { "Gray", "Shape" })
        {
            var parameters = ParamBag.FromYaml(new YamlMappingNode { { "Model File", file }, { "Match Method", method } });
            if (!new ShapeMatchOp().Run(ctx, parameters) || Convert.ToDouble(ctx.Vars.Get("Score")) < .999 ||
                Convert.ToDouble(ctx.Vars.Get("X")) != 1280 || Convert.ToDouble(ctx.Vars.Get("Y")) != 622)
                throw new Exception("Full-frame boundary mismatch: " + method);
        }
    }
    {
        var ctx = new OpContext();
        using var runtime = ctx.DeviceRuntime;
        using var pool = ctx.Images;
        ctx.SetImage(0, model.Clone());
        var op = new ShapeMatchOp();
        var p = ParamBag.FromYaml(new YamlMappingNode { { "Model File", file } });
        if (!op.Run(ctx,p)) throw new Exception("Initial model failed");
        using var inverted = new Mat();
        Cv2.BitwiseNot(model,inverted);
        Cv2.ImEncode(".bmp",inverted,out var replacement);
        File.WriteAllBytes(file,replacement);
        if (op.Run(ctx,p)) throw new Exception("Stale model after replacement");
        File.WriteAllBytes(file,bytes);
        if (!op.Run(ctx,p)) throw new Exception("Restored model failed");
    }
    Verify(null, 0);
    Verify("Gray", 37);
    Verify("Shape", 37);
    Verify("Shape", -62);
    Verify("Shape", 0, invert: true);
    Verify("Shape", 0, blank: true);
    Verify("Shape", 0, duplicate: true);
    Verify("Shape", 0, duplicate: true, restrict: true);
    Verify("Gray", 0, duplicate: true, restrict: true);
    VerifyOptions();
    VerifyShapeOptions();
    VerifyPresence();
    VerifyTrainingOptions();
    VerifyMatchControls();
    VerifyInteriorFeatures();
    VerifyScanRows();
    VerifyRefinement();
    VerifyScaleAndMask();
    var custom = TemplateOrigin.Write(bytes, new Point2d(67.25, 22));
    if (!TemplateOrigin.Write(custom, null).SequenceEqual(bytes)) throw new Exception("Reset failed");
    File.WriteAllBytes(file, custom);
    Verify("Shape", -62, customOrigin:true);
    Verify("Gray", 37, customOrigin:true);
    Verify("Shape", 37, customOrigin:true, scale:1.2);
    Verify("Gray", -62, customOrigin:true, scale:.8);
}
finally { File.Delete(file); }

static void VerifyLayout(string template, string image, string directory)
{
    System.Runtime.ExceptionServices.ExceptionDispatchInfo failure = null;
    var thread = new Thread(() =>
    {
        try { MatchLayout.Verify(template, image, directory); }
        catch (Exception ex) { failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();
    failure?.Throw();
}

void VerifyScanRows()
{
    var random=new Random(541);
    int width=System.Numerics.Vector<float>.Count*8+17;
    float[] Plane()=>Enumerable.Range(0,width*6).Select(_=>random.NextSingle()*2-1).ToArray();
    var u=Plane();
    var v=Plane();
    var taps=Enumerable.Range(0,23).Select(_=>new TemplateMatch.Kernel.Tap(
        random.Next(-width,width),random.NextSingle(),random.NextSingle())).ToArray();
    foreach(int polarity in new[]{0,1,2})
    foreach(int cell in new[]{3,7,19})
    {
        var strip=new TemplateMatch.Kernel.GradientScore.Cell[width/cell+1];
        int order=0;
        TemplateMatch.Kernel.GradientScore.Row(taps,polarity,u,v,width,3,width-5,2,cell,.05,strip,ref order);
        var expected=new float[strip.Length];
        var locations=new int[strip.Length];
        for(int x=3;x<=width-5;x++)
        {
            var score=TemplateMatch.Kernel.GradientScore.Batch(taps,polarity,u,v,width*2+x)[0];
            if(score<.05 || score<=expected[x/cell]) continue;
            expected[x/cell]=score;
            locations[x/cell]=x;
        }
        for(int i=0;i<strip.Length;i++)
            if(strip[i].Score!=expected[i] || strip[i].X!=locations[i])
                throw new Exception("Vector scan changed the winning cell");
    }
    Console.WriteLine("Vector scan tails, polarities and cell boundaries passed");
}

void VerifyInteriorFeatures()
{
    using var image=new Mat(96,96,MatType.CV_8UC1,Scalar.All(30));
    Cv2.Circle(image,new Point(48,48),43,Scalar.All(190),-1);
    foreach(int x in new[]{38,58})
    foreach(int y in new[]{38,58})
        Cv2.Circle(image,new Point(x,y),6,Scalar.All(15),-1);
    using var valid=new Mat(image.Size(),MatType.CV_8UC1,Scalar.White);
    foreach(string method in new[]{"AutoOutline","EnhancedOutline","AllEdges"})
    {
        var result=TemplateSearch.Train(image,valid,0,10,true,0,method,"Adaptive",4);
        if(result.Interior?.Length!=4 || result.Missing!=0)
            throw new Exception($"Lost interior loops: {method} {result.Interior?.Length} missing {result.Missing}");
    }
    Cv2.Rectangle(valid,new Rect(26,26,44,44),Scalar.Black,-1);
    var masked=TemplateSearch.Train(image,valid,0,10,true,0,"AutoOutline","Adaptive",4);
    if(masked.Interior is {Length:>0} || masked.Paths.SelectMany(path=>path).Any(q=>valid.At<byte>(q.Y,q.X)==0))
        throw new Exception("Reintroduced masked features");
    Console.WriteLine("Interior protection and mask checks passed");
}

void VerifyMatchControls()
{
    var ctx = new OpContext();
    using var images = ctx.Images;
    using var runtime = ctx.DeviceRuntime;
    var op = new ShapeMatchOp();
    using var patch = new Mat();
    Cv2.Resize(model,patch,new Size(model.Width,123));
    var frame=new Mat(220,260,MatType.CV_8UC1,Scalar.All(34));
    ctx.SetImage(0,frame);
    using (var roi=new Mat(frame,new Rect(55,43,patch.Width,patch.Height))) patch.CopyTo(roi);
    var region=new TemplateRegion("rect2d",108,84,106,82,0,0,[],55,43,30);
    var tagged=region.Attach(bytes,new Point2d(53,51));
    if (TemplateRegion.Read(tagged)?.Angle!=30 || TemplateOrigin.Read(tagged,106,82)?.Y!=51)
        throw new Exception("Origin metadata not preserved");
    File.WriteAllBytes(file,tagged);
    try
    {
        var map=new YamlMappingNode{
            {"Model File",file},{"Match Method","Shape"},{"Fixed Angle Enabled","true"},{"Fixed Angle","0"},
            {"Shape Start Angle","40"},{"Shape End Angle","60"},{"Shape Min Score","0.4"},
            {"Separate Y Scale","true"},{"Y Scale Minimum","1.5"},{"Y Scale Maximum","1.5"},
            {"Show Match Score","true"},{"Show Match Axes","true"},{"Show Extra Edges","true"},
            {"Show Missing Edges","true"},{"Score Clutter","true"},{"Shape Coarse Score","1"},{"Use Coarse Score","false"}
        };
        if (!op.Run(ctx,ParamBag.FromYaml(map)) || ctx.Vars.GetDouble("ScaleY")!=1.5 ||
            ctx.Vars.GetDouble("Angle")!=30 || Math.Abs(ctx.Vars.GetDouble("Y")-119.5)>1.2 ||
            !ctx.NativeOverlays.Any(o=>o.Type=="text2d"))
            throw new Exception($"Independent scale or origin failed {ctx.Vars.Get("Y")} {ctx.Vars.Get("MatchDiagnostic")}");
        Console.WriteLine("Region metadata, independent Y, overlay and angle checks passed");
        VerifyReference(ctx.Vars, 30);

        // Earlier models stored only the crop offset, optionally followed by a local origin.
        var cropped = TemplateOrigin.WithCropOffset(bytes, new Point2d(55, 43));
        var marked = TemplateOrigin.Write(cropped, new Point2d(53, 51));
        var recovered = TemplateRegion.ReadOrCrop(marked, model.Width, model.Height);
        if (recovered is not { Left: 55, Top: 43 } ||
            TemplateRegion.ReadOrCrop(cropped, model.Width, model.Height) is not { Left: 55, Top: 43 })
            throw new Exception("Missing crop offset from earlier template");
        VarPool Match(byte[] template)
        {
            File.WriteAllBytes(file, template);
            ctx.Vars = new VarPool();
            if (!op.Run(ctx, ParamBag.FromYaml(map))) throw new Exception("Template migration lost the match");
            return ctx.Vars;
        }
        VerifyReference(Match(marked), 0);
        VerifyReference(Match(recovered.Attach(bytes, new Point2d(53, 51))), 0);
        // A local origin or legacy placeholder by itself does not identify the source crop.
        var legacy = new TemplateRegion("legacy", 0, 0, 106, 82, 0, 0, [], 0, 0);
        VerifyMissingReference(Match(TemplateOrigin.Write(bytes, new Point2d(53, 51))));
        VerifyMissingReference(Match(legacy.Attach(bytes, null)));
        Console.WriteLine("Automatic, custom and legacy references, crop migration and missing coordinates passed");
    }
    finally { File.WriteAllBytes(file,bytes); }
}

static ImageRoiTransform FixFromMatch(VarPool match, bool? custom, bool withBase, string field = "FiducialPoint")
{
    var ctx = new OpContext();
    using var images = ctx.Images;
    using var runtime = ctx.DeviceRuntime;
    ctx.OpOutputs["match"] = match;
    var values = new YamlMappingNode();
    if (custom.HasValue) values.Add("Use Custom Reference Point", custom.Value ? "true" : "false");
    if (withBase) values.Add("Base Point", new YamlMappingNode {
        { "Point", new YamlMappingNode { { "X", "10" }, { "Y", "20" } } },
        { "Angle", "0" }, { "ScaleX", "1" }, { "ScaleY", "1" }
    });
    var input = ParamBag.FromYaml(values, null, ctx);
    input.Bindings["Run Point"] = ("match", field);
    if (!new PositionFixOp().Run(ctx, input)) throw new Exception("Position fix failed");
    return ImageRoiTransform.FromPoints(ctx.Vars.Get("Points Information") as IReadOnlyDictionary<string, object>);
}

static void VerifyReference(VarPool match, double displayAngle)
{
    var reference = (IReadOnlyDictionary<string, object>)match.Get("Reference Point");
    var point = (IReadOnlyDictionary<string, object>)reference["Point"];
    if (Convert.ToDouble(point["X"]) != 108 || Convert.ToDouble(point["Y"]) != 94)
        throw new Exception("Template reference must use source crop plus local origin");
    var x = match.GetDouble("X");
    var y = match.GetDouble("Y");
    // The physical rotation is zero. The display angle must not rotate the Y scale axis.
    foreach (var transform in new[] { FixFromMatch(match, false, true), FixFromMatch(match, null, false),
                 FixFromMatch(match, false, false, "FiducialPoint Array") })
    {
        var anchor = transform.ToImage(108, 94);
        var offset = transform.ToImage(118, 104);
        if (Math.Abs(anchor.X - x) > 1e-6 || Math.Abs(anchor.Y - y) > 1e-6 ||
            Math.Abs(offset.X - x - 10) > 1e-6 || Math.Abs(offset.Y - y - 15) > 1e-6)
            throw new Exception("Automatic position fix rotated or rescaled the source axes incorrectly");
    }
    foreach (bool? custom in new bool?[] { true, null })
    {
        var anchor = FixFromMatch(match, custom, true).ToImage(10, 20);
        if (Math.Abs(anchor.X - x) > 1e-6 || Math.Abs(anchor.Y - y) > 1e-6)
            throw new Exception("An explicit or previously saved base point was overridden");
    }
    var pose = (IReadOnlyDictionary<string, object>)match.Get("FiducialPoint");
    if (Convert.ToDouble(pose["Angle"]) != displayAngle || Convert.ToDouble(pose["ScaleY"]) != 1.5)
        throw new Exception("Position fix changed the match pose");
}

static void VerifyMissingReference(VarPool match)
{
    if (match.Get("Reference Point") != null) throw new Exception("Invented source coordinates on a legacy model");
    FixFromMatch(match, true, true);
    try { FixFromMatch(match, false, true); }
    catch (InvalidOperationException) { return; }
    throw new Exception("Automatic correction fell back to a disabled custom reference");
}

void VerifyTrainingOptions()
{
    var ctx = new OpContext();
    using var images = ctx.Images;
    using var runtime = ctx.DeviceRuntime;
    var frame = new Mat(180, 240, MatType.CV_8UC1, Scalar.All(34));
    ctx.SetImage(0, frame);
    using (var crop = new Mat(frame, new Rect(40,50,model.Width,model.Height))) model.CopyTo(crop);
    var op = new ShapeMatchOp();
    foreach (var (mode, sigma, expected) in new[] { ("Adaptive", "4", 0d), ("Gaussian", "1.5", 1.5),
        ("Disabled", "4", 0d), ("Gaussian", "2", 2d) })
    {
        var map = new YamlMappingNode {
            { "Model File", file }, { "Match Method", "Shape" }, { "Outline Mode", "AutoOutline" },
            { "Shape Filter", mode }, { "Shape Sigma", sigma }, { "Shape Retry", "true" },
            { "Shape Coarse Score", "1" }, { "Shape Start Angle", "0" }, { "Shape End Angle", "0" }
        };
        ctx.Vars = new VarPool();
        if (!op.Run(ctx, ParamBag.FromYaml(map)) || ctx.Vars.GetDouble("TrainingSigma") != expected ||
            ctx.Vars.GetDouble("TrainingPoints") < 4 || Math.Abs(ctx.Vars.GetDouble("X") - 93) > 1)
            throw new Exception("Training cache or precision retry failed for " + mode);
    }
    Console.WriteLine("Training modes and precision retry passed");
}

void VerifyPresence()
{
    var ctx = new OpContext();
    using var images = ctx.Images;
    using var runtime = ctx.DeviceRuntime;
    var op = new ShapeMatchOp();
    var settings = new YamlMappingNode {
        {"Model File",file},{"Match Method","Shape"},{"Presence Check","true"},
        {"Shape Start Angle","0"},{"Shape End Angle","0"},{"Presence Frames","3"}
    };
    var stamp = typeof(OpContext).GetProperty("FrameStartedAt",System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    var start = DateTimeOffset.UtcNow;
    using var frame = new Mat(180,240,MatType.CV_8UC1,Scalar.All(34));
    using (var roi = new Mat(frame,new Rect(40,50,model.Width,model.Height))) model.CopyTo(roi);
    void Check(int index,Mat image,string expected)
    {
        stamp.SetValue(ctx,start.AddMilliseconds(index*100));
        ctx.SetImage(0,image.Clone());
        bool found = op.Run(ctx,ParamBag.FromYaml(settings));
        if (found != (expected=="存在") || !Equals(ctx.Vars.Get("PresenceState"),expected) ||
            !found && ctx.Vars.Get("X")!=null || found && ctx.Vars.GetDouble("MatchConfidence")<.6)
            throw new Exception($"Frame {index}: {ctx.Vars.Get("MatchDiagnostic")}");
    }
    Check(0,frame,"等待确认");
    Check(0,frame,"等待确认");
    Check(1,frame,"等待确认");
    Check(2,frame,"存在");
    using var white = new Mat(frame.Size(),frame.Type(),Scalar.All(255));
    Check(3,white,"无法判定");
    Check(4,frame,"等待确认");
    using var other = new Mat(frame.Size(),frame.Type(),Scalar.All(120));
    Cv2.Circle(other,new Point(30,30),15,Scalar.White,-1);
    Check(5,other,"等待确认");
    Check(6,other,"等待确认");
    Check(7,other,"不存在");
    Console.WriteLine("Presence confirmation passed");
}

void VerifyRefinement()
{
    const double x = 154.38, y = 123.72, angle = 13.67, ratio = 1.037;
    using var matrix = Cv2.GetRotationMatrix2D(new Point2f(53,41), -angle, ratio);
    matrix.Set(0,2,matrix.At<double>(0,2)+x-53);
    matrix.Set(1,2,matrix.At<double>(1,2)+y-41);
    foreach (string method in new[]{"Gray","Shape"})
    {
        var ctx = new OpContext();
        using var images = ctx.Images;
        using var devices = ctx.DeviceRuntime;
        var source = new Mat();
        ctx.SetImage(0,source);
        Cv2.WarpAffine(model,source,matrix,new Size(300,240),borderValue:Scalar.All(34));
        var values = new YamlMappingNode
        {
            {"Model File",file},{"Match Method",method},{"Search Profile","Accurate"},
            {"Scale Search","true"},{"Scale Minimum","0.9"},{"Scale Maximum","1.1"},{"Scale Increment","0.1"},
            {method+" Start Angle","0"},{method+" End Angle","25"}
        };
        bool Run() => new ShapeMatchOp().Run(ctx,ParamBag.FromYaml(values));
        double Read(string name) => Convert.ToDouble(ctx.Vars.Get(name));
        if (!Run()) throw new Exception("Refinement missed " + method);
        Console.WriteLine($"{method} refine {Read("X"):F3}, {Read("Y"):F3}, {Read("Angle"):F3}, {Read("Scale"):F4}, {Read("Score"):F4}");
        if (Math.Abs(Read("X")-x)>.8 || Math.Abs(Read("Y")-y)>.8 ||
            Math.Abs(Read("Angle")-angle)>.6 || Math.Abs(Read("Scale")-ratio)>.01)
            throw new Exception("Refined pose inaccurate: "+method);
        values.Add(method=="Shape" ? "Shape Min Score" : "Min Score","1");
        if (Run() || ctx.Vars.Get("X") != null || ctx.Vars.Get("CandidateScore") == null ||
            !ctx.Vars.Get("MatchDiagnostic").ToString().Contains("最高候选")) throw new Exception("Unsafe failure outputs");
        Console.WriteLine(ctx.Vars.Get("MatchDiagnostic"));
    }
}

void VerifyShapeOptions()
{
    bool Match(string mode = "LegacyOutline", string grain = "AutoGrain", bool border = false,
        bool partial = false, int visible = 70, int contrast = 0, int low = 20, int x = 25, bool cover = false, bool blank = false)
    {
        var ctx = new OpContext();
        using var images = ctx.Images;
        using var devices = ctx.DeviceRuntime;
        var source = new Mat(150, 170, MatType.CV_8UC1, Scalar.All(34));
        ctx.SetImage(0, source);
        int width = Math.Min(model.Width, source.Width - x);
        using var dst = new Mat(source, new Rect(x,30,width,model.Height));
        using var src = new Mat(model, new Rect(0,0,width,model.Height));
        if (!blank) src.CopyTo(dst);
        if (cover) Cv2.Rectangle(dst, new Rect(50,0,45,42), Scalar.All(34), -1);
        var values = new YamlMappingNode
        {
            {"Model File",file}, {"Match Method","Shape"}, {"Outline Mode",mode}, {"Feature Grain",grain},
            {"Edge Threshold","80"}, {"Edge Low",low.ToString()}, {"Search Contrast",contrast.ToString()},
            {"Partial Match",partial.ToString()}, {"Allow Border",border.ToString()}, {"Visible Percent",visible.ToString()},
            {"Shape Start Angle","0"}, {"Shape End Angle","0"}, {"Shape Min Score","0.9"}
        };
        bool ok = new ShapeMatchOp().Run(ctx, ParamBag.FromYaml(values));
        if (ok && (Math.Abs(Convert.ToDouble(ctx.Vars.Get("X")) - x - 53) > 1 ||
                   Math.Abs(Convert.ToDouble(ctx.Vars.Get("Y")) - 71) > 1))
            throw new Exception("False shape match");
        return ok;
    }
    foreach (string mode in new[]{"AutoOutline","AllEdges","MainOutline","OuterOnly","EnhancedOutline"})
    foreach (string grain in new[]{"AutoGrain","CoarseGrain","MediumGrain","FineGrain"})
        if (!Match(mode,grain)) throw new Exception(mode + " " + grain);
    try { Match(low:90); throw new Exception("Invalid low threshold accepted"); }
    catch (ArgumentException ex) when (ex.Message.Contains("低阈值")) { }
    if (Match(contrast:1020) || !Match(contrast:5)) throw new Exception("Search gradient gate");
    if (Match(x:96) || !Match(x:96,border:true) || Match(x:96,border:true,visible:100))
        throw new Exception("Border coverage");
    if (!Match(cover:true,partial:true,visible:60) || Match(cover:true,partial:true,visible:100) ||
        Match(blank:true,partial:true,border:true)) throw new Exception("Partial support");
    Console.WriteLine("Shape modes, contrast, grain, border and partial coverage OK");
}

void VerifyScaleAndMask()
{
    using var alpha = new Mat(model.Size(), MatType.CV_8UC1, Scalar.All(255));
    Cv2.Rectangle(alpha, new Rect(44,0,48,44), Scalar.All(0), -1);
    using var packed = new Mat();
    Cv2.Merge(new[] {model, model, model, alpha}, packed);
    Cv2.ImEncode(".png", packed, out var masked);
    File.WriteAllBytes(file, masked);
    using var changed = model.Clone();
    Cv2.Rectangle(changed, new Rect(48,4,40,36), Scalar.All(250), -1);
    var ctx = new OpContext();
    using var images = ctx.Images;
    using var devices = ctx.DeviceRuntime;
    foreach (var ratio in new[] { .8, 1.2 })
    {
        using var scaled = new Mat();
        Cv2.Resize(changed, scaled, new Size(), ratio, ratio, ratio < 1 ? InterpolationFlags.Area : InterpolationFlags.Linear);
        var source = new Mat(200,280,MatType.CV_8UC1,Scalar.All(34));
        ctx.SetImage(0,source);
        using var target = new Mat(source, new Rect(77,48,scaled.Width,scaled.Height));
        scaled.CopyTo(target);
        foreach (var mode in new[] { "Gray", "Shape" })
        foreach (var profile in new[] { "Fast", "Balanced", "Accurate" })
        {
            var values = new YamlMappingNode
            {
                {"Model File", file}, {"Match Method", mode}, {"Search Profile", profile},
                {"Scale Search", "true"}, {"Scale Minimum","0.8"}, {"Scale Maximum","1.2"}, {"Scale Increment","0.1"},
                {"Shape Start Angle","0"}, {"Shape End Angle","0"}, {"Shape Num Matches","2"}, {"Num Matches","2"},
                {"Min Score","0.9"}, {"Shape Min Score","0.85"}
            };
            bool ok = new ShapeMatchOp().Run(ctx, ParamBag.FromYaml(values));
            double Read(string name) => Convert.ToDouble(ctx.Vars.Get(name));
            Console.WriteLine($"{mode} {profile} expected {ratio} got {Read("Scale")} score {Read("Score"):F4}");
            if (!ok || Read("MatchCount") != 1 || Math.Abs(Read("Scale")-ratio)>.001 ||
                Math.Abs(Read("X")-77-scaled.Width*.5)>1 || Math.Abs(Read("Y")-48-scaled.Height*.5)>1 ||
                Read("Width")!=scaled.Width || Read("Height")!=scaled.Height)
                throw new Exception("Masked scale search failed");
            var point = (Dictionary<string,object>)ctx.Vars.Get("FiducialPoint");
            if ((double)point["ScaleX"] != Read("Scale")) throw new Exception("Wrong downstream scale");
        }
    }
}

void VerifyOptions()
{
    var ctx = new OpContext();
    using var images = ctx.Images;
    using var devices = ctx.DeviceRuntime;
    var source = new Mat(220,360,MatType.CV_8UC1,Scalar.All(34));
    ctx.SetImage(0,source);
    foreach (var x in new[] { 20,200 })
    {
        using var roi = new Mat(source, new Rect(x,60,model.Width,model.Height));
        model.CopyTo(roi);
    }
    var values = new YamlMappingNode { { "Model File", file }, { "Check Count", "true" } };
    bool Run() => new ShapeMatchOp().Run(ctx, ParamBag.FromYaml(values));
    double Read(string name) => Convert.ToDouble(ctx.Vars.Get(name));
    foreach (var mode in new[] { "Gray", "Shape" })
    {
        values.Children["Match Method"] = new YamlScalarNode(mode);
        var key = mode == "Gray" ? "Num Matches" : "Shape Num Matches";
        values.Children[key] = new YamlScalarNode("1");
        values.Children["Count Upper"] = new YamlScalarNode("1");
        if (Run() || Read("DetectedCount") != 2 || Read("MatchCount") != 1 || ctx.Vars.Get("CountOK") is not false)
            throw new Exception("Excess target hidden by output cap");
        values.Children[key] = new YamlScalarNode("2");
        values.Children["Count Upper"] = new YamlScalarNode("2");
        values.Children["Match Order"] = new YamlScalarNode("RightFirst");
        if (!Run() || Read("X") != 253 || Read("Matched Num") != 2) throw new Exception("Right first");
        values.Children["Match Order"] = new YamlScalarNode("LeftFirst");
        if (!Run() || Read("X") != 73) throw new Exception("Left first");
    }
    using var affine = Cv2.GetRotationMatrix2D(new Point2f(53,41),0,1);
    affine.Set(0,2,110.3);
    affine.Set(1,2,85.7);
    Cv2.WarpAffine(model,source,affine,source.Size(),borderValue:Scalar.All(34));
    values.Children["Match Method"] = new YamlScalarNode("Gray");
    values.Add("Sub Pixel","true");
    if (!Run() || Math.Abs(Read("X")-163.3)>.15 || Math.Abs(Read("Y")-126.7)>.15)
        throw new Exception("Subpixel refinement");
    Console.WriteLine($"Subpixel {Read("X"):F3}, {Read("Y"):F3}");
    values.Children["Match Method"] = new YamlScalarNode("Shape");
    values.Add("Limit Levels","true");
    values.Add("Num Levels","2");
    values.Add("Shape Angle Step","3");
    if (!Run() || Math.Abs(Read("X")-163.3)>.5 || Math.Abs(Read("Y")-126.7)>.5)
        throw new Exception("Shape refinement");
    Console.WriteLine($"Shape {Read("X"):F3}, {Read("Y"):F3}");
    // A small warmed search can finish within 1 ms. Force a full-size search for the timeout case.
    var large = new Mat(1024, 1536, MatType.CV_8UC1, Scalar.All(34));
    using (var patch = new Mat(large, new Rect(680, 412, model.Width, model.Height))) model.CopyTo(patch);
    ctx.SetImage(0, large);
    values.Add("Match Timeout","1");
    try { Run(); throw new Exception("Expected timeout"); }
    catch (TimeoutException) { Console.WriteLine("Timeout OK"); }
}

void Verify(string mode, int angle, bool invert = false, bool blank = false, bool duplicate = false, bool restrict = false, bool customOrigin = false, double scale = 1)
{
    const int x = 187, y = 109;
    using var affine = Cv2.GetRotationMatrix2D(new Point2f(53,41), -angle, scale);
    affine.Set(0, 2, affine.At<double>(0,2) + x - 53);
    affine.Set(1, 2, affine.At<double>(1,2) + y - 41);
    var ctx = new OpContext();
    using var images = ctx.Images;
    using var devices = ctx.DeviceRuntime;
    var source = new Mat();
    ctx.SetImage(0, source);
    Cv2.WarpAffine(model, source, affine, new Size(320,240), borderValue: Scalar.All(34));
    if (invert) Cv2.BitwiseNot(source, source);
    if (blank) source.SetTo(Scalar.All(34));
    if (duplicate)
    {
        using var left = new Mat(source, new Rect(5, 68, model.Width, model.Height));
        model.CopyTo(left);
    }
    var values = new YamlMappingNode { { "Model File", file }, { "Display Rect Region", "true" }, { "Display Contours", "true" } };
    if (scale != 1)
    {
        var ratio = scale.ToString(System.Globalization.CultureInfo.InvariantCulture);
        values.Add("Scale Search","true");
        values.Add("Scale Minimum",ratio);
        values.Add("Scale Maximum",ratio);
    }
    if (mode != null) values.Add("Match Method", mode);
    if (mode == "Gray" && angle != 0) { values.Add("Gray Start Angle", "-90"); values.Add("Gray End Angle", "90"); }
    if (duplicate) values.Add(mode == "Shape" ? "Shape Num Matches" : "Num Matches", "2");
    if (restrict)
    {
        values.Add("Use Region", "true");
        values.Add("Region", new YamlMappingNode
        {
            { "Type", "rect2d" },
            { "rect2d", new YamlMappingNode
                {
                    { "Center", new YamlMappingNode { { "X", "187" }, { "Y", "109" } } },
                    { "Size", new YamlMappingNode { { "Width", "24" }, { "Height", "24" } } },
                    { "Rotation", "0" }
                }
            }
        });
    }
    if (invert) values.Add("Polarity", "Ignore Global Polarity");
    bool ok = new ShapeMatchOp().Run(ctx, ParamBag.FromYaml(values));
    double Read(string key) => Convert.ToDouble(ctx.Vars.Get(key));
    Console.WriteLine($"{mode ?? "Legacy"} {angle}° -> {Read("X")}, {Read("Y")}, {Read("Angle"):F2}° score={Read("Score"):F3} {Read("MatchTime"):F1} ms");
    if (ok == blank || (bool)ctx.Vars.Get("MatchStatus") != ok) throw new Exception("Incorrect detection status");
    if (blank || scale != 1) VerifyPositionFix(ctx.Vars);
    if (!ok) return;
    var expectedX = duplicate && !restrict && Read("X") < 100 ? 58 : x;
    var expected = customOrigin ? new Point2d(
        x + scale * (14.25 * Math.Cos(angle*Math.PI/180) + 19 * Math.Sin(angle*Math.PI/180)),
        y + scale * (14.25 * Math.Sin(angle*Math.PI/180) - 19 * Math.Cos(angle*Math.PI/180))) : new Point2d(expectedX,y);
    // Resizing to integral dimensions can shift the detected center by another half pixel.
    double tolerance = scale == 1 ? 1 : 1.5;
    if (customOrigin)
    {
        File.WriteAllBytes(file, bytes);
        if (!new ShapeMatchOp().Run(ctx, ParamBag.FromYaml(values))) throw new Exception("Missing center");
        var cx = Read("X"); var cy = Read("Y"); var score = Read("Score");
        File.WriteAllBytes(file, TemplateOrigin.Write(bytes, new Point2d(67.25,22)));
        if (!new ShapeMatchOp().Run(ctx, ParamBag.FromYaml(values))) throw new Exception("Missing origin");
        var (sin,cos) = Math.SinCos(Read("Angle")*Math.PI/180);
        if (Math.Abs(Read("X") - cx - scale*(14.25*cos + 19*sin)) > 1e-6 ||
            Math.Abs(Read("Y") - cy - scale*(14.25*sin - 19*cos)) > 1e-6 ||
            Math.Abs(Read("Score") - score) > 1e-6) throw new Exception("Origin transform or score");
    }
    if (Math.Abs(Read("X") - expected.X) > tolerance || Math.Abs(Read("Y") - expected.Y) > tolerance || Math.Abs(Read("Angle") - angle) > 2)
        throw new Exception("Incorrect pose");
    var pose = (Dictionary<string,object>)ctx.Vars.Get("FiducialPoint");
    if ((double)pose["Angle"] != Read("ShapeMatch.Angle") || Read("MatchCount") != (duplicate && !restrict ? 2 : 1))
        throw new Exception("Inconsistent results");
}

static void VerifyPositionFix(VarPool match)
{
    var ctx = new OpContext();
    using var images = ctx.Images;
    using var runtime = ctx.DeviceRuntime;
    ctx.OpOutputs["match"] = match;
    foreach (string field in new[] { "Center", "FiducialPoint" })
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader($$"""
            value:
              Base Point: {Point: {X: 10, Y: 20}, Angle: 90, ScaleX: 2, ScaleY: 4}
            bind:
              Run Point:
                _binded: true
                _target:
                  _uuid: match
                  _variable:
                    - _name: {{field}}
            """));
        var input = ParamBag.FromYaml(yaml.Documents[0].RootNode, null, ctx);
        ctx.Vars = new VarPool();
        bool accepted;
        try { accepted = new PositionFixOp().Run(ctx, input); }
        catch (InvalidOperationException) when (match.Get("MatchStatus") is false && ctx.Vars.Get("Points Information") == null) { continue; }
        if (!accepted || match.Get("MatchStatus") is not true) throw new Exception($"Unexpected {field} binding result");

        ctx.OpOutputs["fix"] = ctx.Vars;
        var roi = ParamBag.FromYaml(new YamlMappingNode { { "Position Fix", "true" } }, null, ctx);
        roi.Bindings["Points Information"] = ("fix", "Points Information");
        var mapped = ImageRoiTransform.From(roi).ToImage(new ImageGeometrySelection("segment2d", new(10, 20), new(2, 26)));
        var origin = new System.Windows.Point(match.GetDouble("X"), match.GetDouble("Y"));
        // Undoing the base rotation and scales maps (-8, 6) to (3, 2) in template coordinates.
        var (sin, cos) = Math.SinCos(match.GetDouble("Angle") * Math.PI / 180);
        var offset = field == "Center" ? new System.Windows.Vector(-8, 6)
            : new System.Windows.Vector(3 * cos - 2 * sin, 3 * sin + 2 * cos) * match.GetDouble("Scale");
        if ((mapped.Start - origin).Length > 1e-6 || (mapped.End - origin - offset).Length > 1e-6)
            throw new Exception($"Incorrect {field} position correction");
    }
}

using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

internal static class SurfaceTest
{
    static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    public static void Run()
    {
        var vm = new MainViewModel();
        vm.NewProject();
        vm.AddTool(new ToolNode { Label = ImageFrameMeanOp.DriverName });
        string[] flags = ["SuppressHighlights","CorrectLighting","EnhanceDefects"];
        string[] fields = ["Threshold","Sigma","Polarity"];
        bool Visible(string key) => vm.AllParameterNodes.Single(n => n.Name == key).IsVisible;
        Check(flags.All(Visible) && !fields.Any(Visible), "Default visibility");
        for (int i = 0; i < flags.Length; i++)
        {
            vm.Params.Single(p => p.Name == flags[i]).Value = "true";
            Check(Visible(fields[i]), "Hidden parameter " + fields[i]);
        }
        var program = ProjectFile.Parse(ProjectFile.Serialize(vm.Programs)).First();
        vm.Dispose();
        var ops = program.Operations;
        var saved = ParamBag.FromYaml((YamlNode)ops.Single().ParametersRaw);
        Check(flags.All(key => saved.Bool(key)), "Round trip");
        ExecutionEngine.CheckFlow(program, [program], []);
        var engine = new ExecutionEngine();
        var ctx = engine.Context;
        using var runtime = ctx.DeviceRuntime;
        using var pool = ctx.Images;
        try
        {
            var a = new Mat(160,160,MatType.CV_8UC1,Scalar.All(100));
            var b = new Mat(160,160,MatType.CV_8UC1,Scalar.All(156));
            ctx.SetImage(0,a);
            ctx.SetImage(1,b);
            a.Set<byte>(0,0,255);
            b.Set<byte>(0,0,255);
            a.Set<byte>(1,1,240);
            b.Set<byte>(1,1,240);
            a.Set<byte>(42,42,160);
            b.Set<byte>(80,80,96);
            engine.Run(ops, (s, _) => Console.WriteLine(s));
            Check(ops.Single().State == OpState.Ok && pool.Has(2) && pool.All.Count == 3, "Single output");
            var op = new ImageFrameMeanOp();
            void Run(params string[] options)
            {
                var map = new YamlMappingNode();
                foreach (var key in options) map.Add(key,"true");
                op.Run(ctx,ParamBag.FromYaml(map));
            }
            Run();
            Check(pool.Get(2).At<byte>(42,42)==158 && pool.Get(2).At<byte>(1,1)==240, "Plain mean");
            Run(flags[0]);
            Check(pool.Get(2).At<byte>(1,1)==230 && (double)ctx.Vars.Get("SaturatedPercent")>0, "Compression");
            // A field averaging 128 already matches the default target. Request a darker field.
            op.Run(ctx, ParamBag.FromYaml(new YamlMappingNode { {flags[1],"true"}, {"Target","64"} }));
            Check(pool.Get(2).At<byte>(1,1)<240, "Lighting");
            Run(flags[2]);
            Check(pool.Get(2).At<byte>(42,42)>158 && pool.Get(2).At<byte>(80,80)<98, "Polarity");
            Check(a.At<byte>(42,42)==160 && b.At<byte>(80,80)==96,"Source altered");
            foreach (var type in new[] {MatType.CV_16UC1, MatType.CV_8UC1})
            {
                var random = new Mat(633,1123,type);
                Cv2.Randu(random,0,type == MatType.CV_16UC1 ? 65535 : 255);
                ctx.SetImage(0,random);
                ctx.SetImage(1,random.Clone());
                for (int bits=0; bits<8; bits++)
                {
                    Run(flags.Where((_,i) => (bits & (1<<i))!=0).ToArray());
                    Check(pool.Get(2).Type()==type && pool.All.Count==3,"Mode combination");
                }
                var roi = new YamlMappingNode { {flags[2],"true"},{"UseROI","true"},{"X","10"},{"Y","10"} };
                op.Run(ctx,ParamBag.FromYaml(roi));
                using var outside = new Mat(random, new Rect(300,300,500,200));
                using var output = new Mat(pool.Get(2), new Rect(300,300,500,200));
                Check(Cv2.Norm(outside,output,NormTypes.INF)==0,"Outside ROI changed");
            }
            Console.WriteLine("Frame mean: editor, round trip, single output, all eight combinations, ROI and input preservation passed.");
        }
        finally { ctx.DisposeResources(); }
    }
}

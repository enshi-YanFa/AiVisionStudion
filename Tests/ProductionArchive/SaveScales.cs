using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

internal static partial class Program
{
    static void TestSaveScales(string root)
    {
        var vm = new MainViewModel(root);
        vm.NewProject();
        vm.AddTool(new ToolNode { Label = "Production Archive" });
        ParameterNode Field(string key) => vm.AllParameterNodes.Single(n => n.Path.Length == 1 && n.Name == key);
        YamlMappingNode RoundTrip() => (YamlMappingNode)ProjectFile.Parse(ProjectFile.Serialize(vm.Programs))
            .SelectMany(p => p.Operations).Single().ParametersRaw;

        var directory = Path.Combine(root, "缩略图");
        Field("Directory").Value = directory;
        string[] choices = ["原图", "1/2", "1/4", "1/8"];
        foreach (var key in new[] { "Save Scale", "OK Save Scale", "NG Save Scale" })
            Check(Field(key).Value == "原图" && Field(key).Options.Select(o => o.Value).SequenceEqual(choices)
                && Field(key).IsVisible == (key == "Save Scale"), "Initial archive scale " + key);

        var ctx = new OpContext { ProjectDir = root };
        var op = new ProductionArchiveOp();
        using var frame = new Mat(721, 963, MatType.CV_8UC3, Scalar.Black);
        ctx.SetImage(1, frame);
        var cloud = new PointCloud();
        for (int i = 0; i < 64; i++) cloud.Add(i % 8, i / 8, i % 3, 128);
        ctx.Clouds.Set(1, cloud);
        string Save(YamlMappingNode yaml)
        {
            Check(op.Run(ctx, ParamBag.FromYaml(yaml, null, ctx)), "Archive failed");
            return (string)ctx.Vars.Get("Saved File");
        }
        void SizeOf(string file, int width, int height)
        {
            using var saved = Cv2.ImRead(file, ImreadModes.Unchanged);
            Check(saved.Width == width && saved.Height == height, $"Size {saved.Size()} expected {width} x {height}");
        }

        // A previously selected unclassified thumbnail must never shrink a newly classified NG.
        Field("Save Scale").Value = "1/8";
        SizeOf(Save(RoundTrip()), 120, 90);
        var list = Field("_input_list");
        list.AddItemCommand.Execute(null);
        Check(vm.RenameParameterListMember(list, Field("_input_list").Children.Single().Name, "判定值", out var error), error);
        ParameterNode Cell(string key) => Field("_input_list").Children.Single().Children.Single(n => n.Name == key);
        vm.SetParameterBinding(Cell("Value"), new ParameterBindingChoice { IsGlobal = true, Variable = "pass" });
        Cell("2D X").Value = "220";
        Cell("2D Y").Value = "140";
        Field("State Source").Value = "判定值";
        Check(!Field("Save Scale").IsVisible && Field("OK Save Scale").IsVisible && Field("NG Save Scale").IsVisible,
            "Classified scale controls");
        Field("Save Condition").Value = "仅 OK";
        Check(Field("OK Save Scale").IsVisible && !Field("NG Save Scale").IsVisible, "OK-only controls");
        Field("Save Condition").Value = "仅 NG";
        Check(!Field("OK Save Scale").IsVisible && Field("NG Save Scale").IsVisible, "NG-only controls");
        Field("Save Condition").Value = "全部保存";
        ctx.NativeOverlays.Add(new NativeOverlay3D
        {
            ViewIndex = 1, Type = "circlewindow2d",
            Values = new()
            {
                ["Center"] = new Dictionary<string, object> { ["X"] = 730, ["Y"] = 490 },
                ["Radius"] = 64, ["_color"] = "#FF0000"
            }
        });
        ctx.Globals.Set("pass", false);
        var legacy = RoundTrip();
        var values = (YamlMappingNode)legacy["value"];
        foreach (var key in new[] { "Save Scale", "OK Save Scale", "NG Save Scale" }) values.Children.Remove(key);
        using var originalNg = Cv2.ImRead(Save(legacy));
        Check(originalNg.Size() == frame.Size(), "Missing legacy NG image");
        ctx.Globals.Set("pass", true);
        SizeOf(Save(legacy), frame.Width, frame.Height);
        Field("OK Save Scale").Value = "1/2";
        var mixed = RoundTrip();
        foreach (var (pass, ratio) in new (object, int)[] { ("OK", 2), ("NG", 1), (false, 1), (true, 2) })
        {
            ctx.Globals.Set("pass", pass);
            string file = Save(mixed);
            SizeOf(file, frame.Width / ratio, frame.Height / ratio);
            Check(file.Contains(ratio == 1 ? @"\NG\" : @"\OK\") && Equals(ctx.Vars.Get("Result File"), file),
                "Scale changed status or archive path");
            using var saved = Cv2.ImRead(file);
            if (ratio == 1) Check(Cv2.Norm(originalNg, saved) == 0, "NG content changed from legacy");
            using var label = new Mat(saved, new Rect(220 / ratio, 140 / ratio, 100 / ratio, 60 / ratio));
            Check(Cv2.Mean(label).Val2 > 4 && saved.At<Vec3b>(490 / ratio, 730 / ratio).Item2 > 45,
                "Scaled caption or overlay lost");
        }
        Field("OK Save Scale").Value = "原图";
        Field("NG Save Scale").Value = "1/4";
        ctx.Globals.Set("pass", false);
        SizeOf(Save(RoundTrip()), 240, 180);
        ctx.Globals.Set("pass", true);
        SizeOf(Save(RoundTrip()), 963, 721);
        Check(Cv2.Norm(frame) == 0, "Archive changed live pixels");

        var invalid = RoundTrip();
        ((YamlMappingNode)invalid["value"]).Children["OK Save Scale"] = "1/3";
        int before = Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Length;
        try { Save(invalid); throw new InvalidOperationException("Bad scale accepted"); }
        catch (ArgumentException ex) when (ex.Message.Contains("存图比例")) { }
        Check(Equals(ctx.Vars.Get("Saved File"), "") && Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Length == before,
            "Invalid scale left stale output or file");
        Field("Mode").Value = "3D";
        for (int i = 0; i < choices.Length; i++)
        {
            Field("OK Save Scale").Value = choices[i];
            string file = Save(RoundTrip());
            SizeOf(file, 960 >> i, 720 >> i);
            using var saved = Cv2.ImRead(file);
            Check(Cv2.Mean(saved).Val0 > 0 && cloud.Count == 64, "Empty 3D thumbnail or changed cloud");
        }

        Field("Mode").Value = "2D";
        Field("Save Rendered").BoolValue = false;
        Cell("Show").Value = "隐藏";
        using var gray = new Mat(39, 55, MatType.CV_8UC1, Scalar.All(128));
        ctx.SetImage(0, gray);
        var raw = Save(RoundTrip());
        SizeOf(raw, 6, 4);
        Check(Equals(ctx.Vars.Get("Raw File"), raw) && Equals(ctx.Vars.Get("Result File"), ""), "Raw output selection");

        foreach (IOperator writer in new IOperator[] { new SaveImageOp(), new SaveRenderImage2DOp() })
        {
            var other = new MainViewModel(root);
            other.NewProject();
            other.AddTool(new ToolNode { Label = writer.Driver });
            var field = other.AllParameterNodes.Single(n => n.Name == "Save Scale");
            Check(field.Value == "原图" && field.Options.Select(o => o.Value).SequenceEqual(choices), writer.Driver);
            string path = Path.Combine(root, writer.Driver + ".png");
            var args = new YamlMappingNode { { "File", path }, { "IM In", "0" }, { "Save Scale", "1/8" } };
            Check(writer.Run(ctx, ParamBag.FromYaml(args)), "Fixed file save");
            SizeOf(path, 6, 4);
            if (writer is SaveRenderImage2DOp)
            {
                args.Children["IM In"] = "1";
                args.Children["With Overlay"] = "true";
                Check(writer.Run(ctx, ParamBag.FromYaml(args)), "PNG overlay save");
                SizeOf(path, 120, 90);
                using var saved = Cv2.ImRead(path);
                Check(saved.At<Vec3b>(61, 91).Item2 > 45, "PNG overlay projection");
            }
        }
        using var tiny = new Mat(2, 3, MatType.CV_8UC1, Scalar.All(75));
        ctx.SetImage(0, tiny);
        SizeOf(Save(RoundTrip()), 1, 1);
        // Both the grayscale JPEG path and WPF fallback use the original coordinate system.
        Cell("Show").Value = "显示";
        Field("OK Save Scale").Value = "1/4";
        foreach (var type in new[] { MatType.CV_8UC1, MatType.CV_8UC4, MatType.CV_16UC1 })
        {
            using var source = new Mat(721, 963, type, Scalar.Black);
            ctx.SetImage(0, source);
            using var saved = Cv2.ImRead(Save(RoundTrip()));
            using var label = new Mat(saved, new Rect(55, 35, 25, 15));
            Check(saved.Size() == new Size(240, 180) && Cv2.Mean(label).Val1 > 5 && Cv2.Norm(source) == 0,
                $"Missing caption or changed source on {type}");
        }
        Console.WriteLine("Scale selectors, OK/NG, legacy, overlay coordinates, raw, odd sizes and 3D passed");
    }
}

using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

if (args is ["--distance"])
{
    DistanceTests.Run();
    return;
}

DriverCatalog.Load(Path.Combine(AppContext.BaseDirectory, "Assets", "driver_defs.json"));
var generate = OperatorRegistry.Get("2D Calib Trans");
var apply = OperatorRegistry.Get("2D Unit Conversion");
var ctx = new OpContext();
using var images = ctx.Images;
const string output = "Export File";
static ParamBag Bag(params (string, string)[] pairs)
{
    var map = new YamlMappingNode();
    foreach (var (key, value) in pairs) map.Add(key, value);
    return ParamBag.FromYaml(map);
}
static void Check(bool ok, string error)
{
    if (!ok) throw new Exception(error);
}
static void Reject(Action action, string part)
{
    try { action(); }
    catch (Exception ex) when (ex.Message.Contains(part)) { return; }
    throw new Exception("Expected rejection: " + part);
}

void RoundTrip(string photo, string file)
{
    ctx.Vars = new();
    Check(generate.Run(ctx, Bag(("File", photo), (output, file))), "generate");
    Console.WriteLine(ctx.Vars.Get("Message"));
    var scale = (double)ctx.Vars.Get("毫米每像素");
    Check((int)ctx.Vars.Get("圆点数") == 49, "count");
    ctx.Vars = new();
    var distance = new VarPool();
    distance.Set("Distance", 123.45);
    ctx.OpOutputs["measure"] = distance;
    var input = Bag(("File", file));
    input.Bindings["Pixel Length"] = ("measure", "Distance");
    Check(apply.Run(ctx, input), "apply");
    Check(Math.Abs((double)ctx.Vars.Get("实际长度mm") - 123.45 * scale) < 1e-10, "round trip");
    Console.WriteLine(ctx.Vars.Get("Message"));
}

void RunSavedProject(string photo, string calibration)
{
    var project = ProjectFile.Create();
    var steps = project.Single().Operations;
    Operation Add(string driver, YamlMappingNode values)
    {
        var op = new Operation { Driver = driver, Version = DriverCatalog.Get(driver).Version, Name = driver,
            ParametersRaw = new YamlMappingNode { { "value", values } } };
        steps.Add(op);
        return op;
    }
    Add("LoadImage", new() { { "Type", "File" }, { "File", photo }, { "IM Out", "0" } });
    var measure = Add("Basic P2P Measure", new()
    {
        { "Point1 Input", new YamlMappingNode { { "X", "10" }, { "Y", "20" } } },
        { "Point2 Input", new YamlMappingNode { { "X", "70" }, { "Y", "100" } } }
    });
    var op = Add(apply.Driver, new() { { "File", calibration }, { "IM In", "0" }, { "Pixel Length", "0" } });
    var field = new YamlMappingNode { { "_name", "Distance" } };
    var target = new YamlMappingNode { { "_uuid", measure.Uuid }, { "_variable", new YamlSequenceNode(field) } };
    var binding = new YamlMappingNode { { "_binded", "true" }, { "_target", target } };
    ((YamlMappingNode)op.ParametersRaw).Add("bind", new YamlMappingNode { { "Pixel Length", binding } });
    if (args.Length == 3)
    {
        var name = Path.GetFileNameWithoutExtension(photo);
        var directory = Directory.CreateDirectory(args[2]).FullName;
        var targetFile = Path.Combine(directory, name + "-apply.aivs");
        Check(!File.Exists(targetFile) && ProjectFile.SaveAll(targetFile, project), "save application");
        steps.Remove(op);
        steps.Remove(measure);
        Add(generate.Driver, new() { { "IM In", "0" }, { "Export File", name + "-layer.escal" },
            { "Columns", "7" }, { "Rows", "7" }, { "Diameter mm", "1.25" }, { "Spacing mm", "2.5" } });
        var boardFile = Path.Combine(directory, name + "-generate.aivs");
        Check(!File.Exists(boardFile) && ProjectFile.SaveAll(boardFile, project), "save generator");
        project = ProjectFile.Load(targetFile);
    }
    var restored = ProjectFile.Parse(ProjectFile.Serialize(project)).Single().Operations;
    var engine = new ExecutionEngine();
    try
    {
        engine.Run(restored, (msg, error) => { if (error) Console.WriteLine(msg); });
        Check(restored.All(x => x.State == OpState.Ok), string.Join(", ", restored.Select(x => x.Driver + x.ErrorMessage)));
        var result = engine.Context.OpOutputs[op.Uuid];
        Check((double)result.Get("像素长度") == 100 && (double)result.Get("实际长度mm") == (double)ctx.Vars.Get("毫米每像素") * 100, "project");
        Console.WriteLine("PASS: reopened project, image, distance binding, " + result.Get("Message"));
    }
    finally { engine.Reset(); }
}

if (args is ["--height", var heightDir])
{
    HeightTests.Run(heightDir);
    return;
}
if (args is ["--outer", var sourceFolder, var outputFolder])
{
    BoardWorkflow.SimulateEdges();
    BoardWorkflow.CreateAndCheck(sourceFolder, outputFolder);
    return;
}
if (args is ["--guide", var groupDir])
{
    GuideTests.Run(groupDir);
    return;
}
if (args is ["--field", var directoryPath])
{
    FieldTests.Run(directoryPath);
    return;
}
if (args is [var photo, var export, ..])
{
    ctx.SetImage(0, Cv2.ImDecode(File.ReadAllBytes(photo), ImreadModes.Unchanged));
    RoundTrip(photo, export);
    double fileScale = (double)ctx.Vars.Get("毫米每像素");
    ctx.Vars = new();
    Check(generate.Run(ctx, Bag()) && ctx.NativeOverlays.Count == 49, "layer");
    Check(Math.Abs(fileScale - (double)ctx.Vars.Get("毫米每像素")) < 1e-12, "file/layer scale");
    Console.WriteLine("Layer: " + ctx.Vars.Get("Message"));
    RunSavedProject(photo, export);
    return;
}
Check(DriverCatalog.Get(generate.Driver).Params.Any(x => x.Type == "savefile"), "save dialog");
DirectMeasurementTests.Run();
BoardWorkflow.SimulateEdges();
Check(DriverCatalog.Get(apply.Driver).Outputs.Any(x => x.Name == "实际长度mm"), "output");
var temp = Directory.CreateTempSubdirectory("es-dot-");
try
{
    var path = Path.Combine(temp.FullName, "圆点.escal");
    var board = new Mat(800, 900, MatType.CV_8UC1, Scalar.White);
    ctx.SetImage(0, board);
    for (int y = -3; y <= 3; y++)
        for (int x = -3; x <= 3; x++)
            Cv2.Circle(board, 450 + 80*x - 18*y, 400 + 18*x + 80*y, 20, Scalar.Black, -1, LineTypes.AntiAlias);
    RoundTrip("", path);
    Check(Math.Abs((double)ctx.Vars.Get("毫米每像素") - 2.5 / 82) < .00001, "known scale");
    var original = File.ReadAllBytes(path);
    Cv2.Circle(board, 450, 400, 23, Scalar.White, -1);
    Cv2.Circle(board, 453, 400, 20, Scalar.Black, -1);
    Reject(() => generate.Run(ctx, Bag((output,path), ("Max Error mm","0.01"))), "超过上限");
    Check(original.SequenceEqual(File.ReadAllBytes(path)), "overwritten");
    Reject(() => apply.Run(ctx, Bag(("File",path),("Pixel Length","-1"))), "非负");
    Reject(() => generate.Run(ctx, Bag(("Spacing mm","0"))), "圆心距");
    ctx.SetImage(0, new Mat(320, 240, MatType.CV_8UC1, Scalar.Black));
    Reject(() => apply.Run(ctx, Bag(("File",path),("Pixel Length","1"))), "分辨率");
    Reject(() => generate.Run(ctx, Bag((output,path))), "未识别");
    File.WriteAllText(path, "{}");
    Reject(() => apply.Run(ctx, Bag(("File",path))), "不完整");
    Console.WriteLine("PASS: known scale, binding, error limit, preservation, invalid inputs, wrong image size, missing board, malformed file");
}
finally { temp.Delete(true); }

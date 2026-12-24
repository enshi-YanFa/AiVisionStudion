using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using System.IO;
using System.Text.Json;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

internal static class BoardWorkflow
{
    const string Apply = "2D Unit Conversion";
    public static void SimulateEdges()
    {
        var ctx = new OpContext();
        using var images = ctx.Images;
        var line = OperatorRegistry.Get("Basic Line Find");
        SegmentObj Edge(string side, bool savedCaliper = false)
        {
            var values = new YamlMappingNode {{"Board Side",side}};
            if (savedCaliper)
            {
                // A saved caliper must not shift a board edge already located in the current image.
                values.Add("Region", new YamlMappingNode {{"line_caliper", new YamlMappingNode()}});
                values.Add("Position Fix", "true");
                values.Add("Points Information", new YamlMappingNode {
                    {"Base Point", new YamlMappingNode {{"Point", new YamlMappingNode {{"X","0"},{"Y","0"}}}}},
                    {"Run Point", new YamlMappingNode {{"Point", new YamlMappingNode {{"X","50"},{"Y","70"}}}}}
                });
            }
            var p=ParamBag.FromYaml(values);
            ctx.Vars = new();
            if (!line.Run(ctx,p)) throw new Exception("edge");
            return (SegmentObj)ctx.Vars.Get("Segment");
        }
        foreach (int angle in new[] {0, 12, -27})
        {
            var img=new Mat(900,1200,MatType.CV_8UC1,Scalar.All(36));
            ctx.SetImage(0,img);
            void Draw(int w,int h,Scalar color)
            {
                var q=new RotatedRect(new Point2f(600,450),new Size2f(w,h),angle).Points();
                Cv2.FillConvexPoly(img,q.Select(v=>new Point((int)Math.Round(v.X),(int)Math.Round(v.Y))).ToArray(),color);
            }
            Draw(650,420,Scalar.White);
            Draw(540,310,Scalar.Black);
            Draw(500,270,Scalar.White);
            foreach (var (one,two,expected) in new[]{("左边","右边",650),("上边","下边",420)})
            {
                var a=Edge(one); var b=Edge(two);
                if (angle == 0)
                {
                    var same = Edge(one, savedCaliper: true);
                    if (Math.Abs(a.X1 - same.X1) + Math.Abs(a.Y1 - same.Y1) +
                        Math.Abs(a.X2 - same.X2) + Math.Abs(a.Y2 - same.Y2) > 0.01)
                        throw new Exception("Board edge received a second position correction");
                }
                var d=Geo.PointToLine(new((b.X1+b.X2)/2,(b.Y1+b.Y2)/2),new(a.X1,a.Y1),new(a.X2,a.Y2)).dist;
                if (Math.Abs(d-expected)>2.1) throw new Exception($"wrong contour {d}");
            }
        }
        ctx.SetImage(0,new Mat(900,1200,MatType.CV_8UC1,Scalar.White));
        try { Edge("左边"); throw new Exception("clipped edge"); } catch(ArgumentException) {}
        Console.WriteLine("PASS: synthetic outer vs inner rectangle, rotation 0/12/-27, clipped border rejected");
    }
    public static void CreateAndCheck(string folder, string output)
    {
        folder = Path.GetFullPath(folder);
        Directory.CreateDirectory(output);
        string file = Directory.GetFiles(folder, "全视野*.escal").Single();
        string photo = Path.Combine(folder, "P005.png");
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder,"board-capture.json")));
        var source = manifest.RootElement.GetProperty("Source").GetString().Split('|');
        if (source.Length != 4 || source[0] != DeviceProfile.OptProtocol || source[2].Length == 0)
            throw new InvalidDataException("需要带序列号的 OPT 拍摄记录。");
        var profile = new DeviceProfile
        {
            Id = source[1], Protocol = source[0], CameraIndex = int.Parse(source[3]), SerialNumber = source[2],
            Name = "标定相机 OPT", TriggerMode = "软触发", OptPacketSize = -1
        };
        profile.Validate();
        string Relative(string path) => Path.GetRelativePath(output, path);
        foreach (bool camera in new[] { false, true })
        {
            var project = ProjectFile.Create();
            var program = project.Single();
            var ops = program.Operations;
            Operation Add(string driver, string name, YamlMappingNode values,
                params (string key,Operation from,string port)[] links)
            {
                var raw = new YamlMappingNode { { "value",values } };
                if (links.Length > 0)
                {
                    var bind = new YamlMappingNode();
                    foreach (var (key,from,port) in links)
                    {
                        var selection = new YamlSequenceNode(new YamlMappingNode { { "_name",port } });
                        var target = new YamlMappingNode { { "_uuid",from.Uuid },{ "_variable",selection } };
                        bind.Add(key,new YamlMappingNode { { "_binded","true" },{ "_target",target } });
                    }
                    raw.Add("bind",bind);
                }
                var op = new Operation { Driver=driver, Name=name, ParametersRaw=raw, Version=DriverCatalog.Get(driver).Version };
                ops.Add(op);
                return op;
            }
            if (camera)
            {
                ((YamlMappingNode)program.Root["programs"]).Add("es_devices",JsonSerializer.Serialize(new[]{profile}));
                Add("Capture","采集标定板原图",new()
                {
                    { "Channels",new YamlSequenceNode(new YamlScalarNode("Channel 0")) },
                    { "Channel 0",new YamlMappingNode { {"Enable","true"},{"Sensor",profile.Id},{"IM Out","0"},{"Timeout","5000"} } }
                });
            }
            else Add("LoadImage","读取居中原图 P005",new() { {"Type","File"},{"File",Relative(photo)},{"IM Out","0"} });
            Add(Apply,"一键验证圆心距与跨度",new() { {"IM In","0"},{"File",Relative(file)},{"Field Action","一键标定验证"},
                {"Check Limit","0"},{"Light Dots","false"},{"Allow Extrapolation","false"} });
            Add(Apply,"全视野校正到 IM1",new() { {"IM In","0"},{"IM Out","1"},{"File",Relative(file)},
                {"Field Action","输出校正图"},{"Allow Extrapolation","false"} });
            Operation Edge(string side) => Add("Basic Line Find","查找白板外"+side,
                new() { {"IM In","1"},{"Board Side",side},{"Min Contrast","10"},{"Display Segment","true"} });
            var left = Edge("左边"); var right = Edge("右边");
            var top = Edge("上边"); var bottom = Edge("下边");
            Operation Gap(string label, Operation one, Operation two) => Add("Basic L2L Measure","线线测量"+label+" px",
                new() { {"IM In","1"} },("Line 1 Input",one,"Segment"),("Line 2 Input",two,"Segment"));
            var w = Gap("左右",left,right); var h = Gap("上下",top,bottom);
            Operation ConvertSize(string label, Operation measure) => Add(Apply,"标定板"+label+" mm",
                new() { {"IM In","1"},{"File",Relative(file)},{"Field Action","校正图长度换算"},{"Size Label",label} },
                ("Pixel Length",measure,"AbsDistance"));
            var width = ConvertSize("外宽",w); var height = ConvertSize("外高",h);
            var layout=(YamlMappingNode)((YamlSequenceNode)program.Root["layout"])[0];
            layout.Children["IM"]=new YamlScalarNode("1");
            string name=Path.Combine(output,camera?"01_相机采集_标定板外宽外高.aivs":"02_原图回放_标定板外宽外高.aivs");
            if (File.Exists(name) || !ProjectFile.SaveAll(name,project)) throw new IOException(name);
            var read=ProjectFile.Load(name).Single();
            if (camera)
            {
                var ch=ParamBag.FromYaml(((YamlMappingNode)read.Operations[0].ParametersRaw)["value"]);
                var cameraProfile=NativeCaptureOp.CaptureProfiles(NativeDeviceConfiguration.Read(read.Root),ch).Single();
                if (cameraProfile.SerialNumber!=source[2]) throw new Exception("camera");
                Console.WriteLine("PASS: reloaded capture channel and camera identity (no hardware acquisition)");
                continue;
            }
            var engine = new ExecutionEngine();
            try
            {
                engine.Context.ProjectDir=Path.GetFullPath(output);
                engine.Run(read.Operations,(s,err)=>{if(err)Console.WriteLine(s);});
                foreach (var op in read.Operations)
                {
                    var pool=engine.Context.OpOutputs.GetValueOrDefault(op.Uuid);
                    Console.WriteLine($"{op.Name} {op.State} {op.ErrorMessage} {pool?.Get("Message")} {pool?.Get("EdgePointCount")} {pool?.Get("AbsDistance")} {pool?.Get("两端间距差mm")}");
                }
                if (!read.Operations.All(o=>o.State==OpState.Ok)) throw new Exception("offline project");
                foreach (var op in new[] {width,height})
                {
                    double result=(double)engine.Context.OpOutputs[op.Uuid].Get("实际长度mm");
                    if (!double.IsFinite(result) || result <= 0) throw new Exception("length");
                }
                CheckVerification(engine.Context,file);
                foreach (var edge in new[] {left,right,top,bottom})
                {
                    var seg = (SegmentObj)engine.Context.OpOutputs[edge.Uuid].Get("Segment");
                    Console.WriteLine($"{edge.Name} {seg}");
                }
            }
            finally {engine.Reset();}
        }
    }

    static void CheckVerification(OpContext ctx,string file)
    {
        var apply=OperatorRegistry.Get(Apply);
        var tmp=Directory.CreateTempSubdirectory("board-check-");
        try
        {
            string report=Path.Combine(tmp.FullName,"验证.csv");
            var map=new YamlMappingNode { {"Field Action","一键标定验证"},{"File",file},{"Check CSV",report},{"Check Limit","0.000001"} };
            ctx.Vars = new();
            if (apply.Run(ctx,ParamBag.FromYaml(map)) || (int)ctx.Vars.Get("超限数")<1 ||
                File.ReadLines(report).Count()!=(int)ctx.Vars.Get("验证距离数")+1 ||
                !ctx.NativeOverlays.Any(m=>Equals(m.Values.GetValueOrDefault("_color"),"#FF3030")))
                throw new Exception("limit, overlays or CSV");
            map.Add("IM In","1");
            try { apply.Run(ctx,ParamBag.FromYaml(map)); throw new Exception("repeated correction"); }
            catch (ArgumentException e) when(e.Message.Contains("重复校正")) {}
            Console.WriteLine("PASS: threshold NG, red marks, CSV row count, repeated correction blocked");
        }
        finally {tmp.Delete(true);}
    }
}

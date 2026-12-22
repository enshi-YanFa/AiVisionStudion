using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

internal static class PairDistanceChecks
{
    const string C2C="Basic C2C Measure", L2L="Basic L2L Measure";
    const string Shortest="Line Distance Mode: 线段最短距离\n";

    static void Check(bool ok,string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    static YamlMappingNode Values(string yaml)
    {
        var doc=new YamlStream();
        doc.Load(new StringReader(yaml));
        return (YamlMappingNode)doc.Documents.Single().RootNode;
    }

    static string Line(int n,int x,int y,int u,int v) =>
        $"Line{n} Input: {{segment2d: {{Start: {{X: {x}, Y: {y}}}, End: {{X: {u}, Y: {v}}}}}}}\n";
    static string Circle(int n,int x,int y,int r) =>
        $"Circle{n} Input: {{circle2d: {{Center: {{X: {x}, Y: {y}}}, Radius: {r}}}}}\n";

    static Operation Step(string driver,string yaml) => new() {
        Driver=driver, Name=driver, ParametersRaw=new YamlMappingNode { {"value",Values(yaml)} }
    };

    static void Close(VarPool values, string field,double expected,double tolerance=1e-7)
    {
        double val=values.GetDouble(field,double.NaN);
        Check(Math.Abs(val-expected)<=tolerance,$"Unexpected {field}: {val}, expected {expected}");
    }

    public static void Run()
    {
        Check(DriverCatalog.Get("Basic Line Find").Outputs.Any(p=>p.Type=="segment2d"&&p.Name=="Segment"),"线段端口不可用");
        Check(DriverCatalog.Get("Basic Circle Find").Outputs.Any(p=>p.Type=="circle2d"&&p.Name=="Circle"),"圆端口不可用");
        var e=new ExecutionEngine();
        try
        {
            VarPool Measure(Operation op,bool fail=false,bool ng=false)
            {
                e.Run([op],(_,_)=>{});
                var values=e.Context.OpOutputs.GetValueOrDefault(op.Uuid);
                Check(fail||ng ? op.IsFail : op.IsOk,$"{op.Driver} {op.State}, {op.ErrorMessage}");
                Check(fail ? values?.Get("Distance")==null && values?.Get("Result") is false : values?.Get("Distance")!=null, "丢失输出或残留上次结果");
                return values;
            }

            var a=Line(1,0,0,10,0);
            var old=Measure(Step(L2L,a+Line(2,14,3,25,3)));
            Close(old,"Distance",3);Close(old,"AbsDistance",3);Close(old,"L2L.Distance",3);
            var finite=Measure(Step(L2L,Shortest+a+Line(2,14,3,25,3)));
            Close(finite,"Distance",5);Close(finite,"DistanceEnd",3);
            Close(Measure(Step(L2L,Shortest+a+Line(2,14,4,-2,4))),"Distance",4);
            Close(Measure(Step(L2L,Shortest+a+Line(2,6,-3,6,12))),"Distance",0);
            Close(Measure(Step(L2L,Shortest+a+Line(2,8,0,12,0))),"Distance",0);
            Close(Measure(Step(L2L,Shortest+a+Line(2,-4,-4,-4,-3))),"Distance",5);
            Measure(Step(L2L,a+Line(2,1,1,1,1)),fail:true);
            var nested=Measure(Step(C2C,Circle(1,50,50,30)+Circle(2,50,50,10)));
            Close(nested,"Distance",0); Close(nested,"Gap",-40); Close(nested,"RimDistance",20);
            var cross=Measure(Step(C2C,Circle(1,10,20,15)+Circle(2,20,20,10)));
            Close(cross,"RimDistance",0);Close(cross,"Gap",-15);
            var oldCircle=Measure(Step(C2C,(Circle(1,0,0,10)+Circle(2,30,40,7)).Replace("Circle","Circle ")));
            Close(oldCircle,"C2C.Distance",50);
            var bad=Step(C2C,Circle(1,0,0,10)+Circle(2,30,40,7)+"Circle1: true\nResult Judgement: {Distance: true, Distance Range: {min: 0, max: 45}}\n");
            Close(Measure(bad,ng:true),"Distance",50);
            Check(e.Context.NativeOverlays.Any(m=>Equals(m.Values["_color"],"#FF0000")),"NG 显示");
            Console.WriteLine("PASS: 旧距离、线段相交/错开/反向/重合、同心圆、圆相交、判定 NG");

            void Frame(int dx,int dy,bool missing=false)
            {
                var image=new Mat(300,400,MatType.CV_8UC1,Scalar.White);
                Cv2.Circle(image,75+dx,75+dy,25,Scalar.Black,-1,LineTypes.AntiAlias);
                if (!missing) Cv2.Circle(image,195-dx,75+dy,25,Scalar.Black,-1,LineTypes.AntiAlias);
                Cv2.Rectangle(image,new Rect(38,144+dy,295,78-dy),Scalar.Black,-1);
                e.Context.SetImage(0,image);
            }
            Frame(0,0);
            var circles=Step(C2C,Circle(1,75,75,25)+Circle(2,195,75,25)+
                "Find 1: true\nFind 2: true\nCircle1: true\nCircle2: true\nSegment Result: true\nDistance Text: true\nIM Out: 1\n");
            Close(Measure(circles),"Distance",120,.1);
            Check(e.Context.NativeOverlays.Count(x=>x.ViewIndex==1)==4,"查找结果图层");
            Check(Cv2.Norm(e.Context.Images.Get(0),e.Context.Images.Get(1),NormTypes.L1)==0,"查找污染原图");
            var linePair=Step(L2L,Shortest+Line(1,40,144,330,144)+Line(2,40,222,330,222)+
                "Find 1: true\nFind 2: true\n");
            Close(Measure(linePair),"Distance",78,.1);
            Frame(3,2);
            Close(Measure(circles),"Distance",114,.15);
            Close(Measure(linePair),"Distance",76,.1);
            Frame(0,0,true);
            Measure(circles,fail:true);
            Check(!e.Context.Images.Has(1)&&!e.Context.NativeOverlays.Any(x=>x.ViewIndex==1),"丢失目标后残留输出层");
            var duplicate=Step(C2C,Circle(1,75,75,25)+Circle(2,75,75,25)+"Find 1: true\nFind 2: true\n");
            Measure(duplicate,fail:true);
            e.Context.SetImage(0,new Mat(300,400,MatType.CV_8UC3,Scalar.White));
            Measure(circles,fail:true);Measure(linePair,fail:true);
            Console.WriteLine("PASS: 复找跟踪、缺失/同一边/空白图拒绝、图层与旧值清理");

            Frame(0,0);
            foreach(bool circle in new[] {true,false})
            {
                var name=circle?"Circle":"Line";
                var geo=circle?"Circle":"Segment";
                var driver=circle?C2C:L2L;
                var one=Step("Basic "+name+" Find",circle?
                    "Region: {Type: circle_caliper, circle_caliper: {Center: {X: 75, Y: 75}, Radius: 25, Caliper Height: 12}}":
                    "Region: {Type: line_caliper, line_caliper: {Start: {X: 46, Y: 144}, End: {X: 325, Y: 144}, Caliper Height: 12}}");
                var two=Step("Basic "+name+" Find",circle?
                    "Region: {Type: circle_caliper, circle_caliper: {Center: {X: 195, Y: 75}, Radius: 25, Caliper Height: 12}}":
                    "Region: {Type: line_caliper, line_caliper: {Start: {X: 46, Y: 222}, End: {X: 325, Y: 222}, Caliper Height: 12}}");
                var pair=Step(driver,(circle?Circle(2,195,75,25):Line(2,46,222,325,222))+"Find 1: true\nFind 2: true\n");
                var bind=new YamlMappingNode();
                ((YamlMappingNode)pair.ParametersRaw).Add("bind",bind);
                YamlMappingNode Link(Operation op) => Values($"_binded: true\n_target: {{_uuid: {op.Uuid}, _variable: [{{_name: {geo}}}]}}");
                bind.Add(name+"1 Input",Link(one));
                e.Run([one,pair],(_,_)=>{});
                Check(one.IsOk&&pair.IsOk,$"混合输入 {one.ErrorMessage} {pair.ErrorMessage}");
                Close(e.Context.OpOutputs[pair.Uuid],"Distance",circle?120:78,1.1);
                bind.Add(name+" 2 Input",Link(two));
                var project=ProjectFile.Create();
                foreach(var o in new[]{one,two,pair}) project.Single().Operations.Add(o);
                var replay=ProjectFile.Parse(ProjectFile.Serialize(project)).Single().Operations;
                e.Run(replay,(_,_)=>{});
                Check(replay.All(x=>x.IsOk),"双绑定失败 "+string.Join(",",replay.Select(x=>x.ErrorMessage)));
                Close(e.Context.OpOutputs[pair.Uuid],"Distance",circle?120:78,1.1);
                replay[0].Enabled=false;
                e.Run(replay,(_,_)=>{});
                Check(replay[2].IsFail && e.Context.OpOutputs[pair.Uuid].Get("Distance")==null,"绑定丢失不能回退到上次选取");
            }
            Console.WriteLine("PASS: 查找圆/线、绑定+查找、双绑定、旧键回读、缺失绑定拒绝");
        }
        finally { e.Reset(); }
    }
}

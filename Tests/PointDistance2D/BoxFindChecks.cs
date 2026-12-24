using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

/// <summary>Use known geometry and an in-memory project. No production camera or user files.</summary>
internal static class BoxFindChecks
{
    private const string Line = "Basic Line Find", Circle = "Basic Circle Find";
    private const string Rising = "Polarity: Dark -> Bright\n", Falling = "Polarity: Bright -> Dark\n";
    private const string Inward = "Search Direction: Backward\n";
    private const string First = "Selection: First\n", Last = "Selection: Last\n";

    private static void Require(bool condition,string what)
    {
        if (!condition) throw new InvalidOperationException(what);
    }

    private static void Within(double actual,double expected,double tolerance=0.25)
    {
        Require(Math.Abs(actual-expected)<=tolerance,$"实际 {actual}，期望 {expected} ± {tolerance}");
    }

    private static YamlMappingNode Map(string yaml)
    {
        var y=new YamlStream();
        y.Load(new StringReader(yaml));
        return (YamlMappingNode)y.Documents.Single().RootNode;
    }

    private static string Area(int x,int y,int width,int height,double angle=0) =>
        FormattableString.Invariant($"Find Mode: 框选查找\nSearch Box: {{rect2d: {{Center: {{X: {x}, Y: {y}}}, Size: {{Width: {width}, Height: {height}}}, Rotation: {angle}}}}}\n");

    private static VarPool Detect(Mat image,string driver,string settings,bool expected=true)
    {
        string log="";
        var ctx=new OpContext { Log=(message,_)=>log=message };
        using var pool=ctx.Images;
        ctx.SetImage(0,image.Clone());
        bool ok=OperatorRegistry.Get(driver).Run(ctx,ParamBag.FromYaml(Map(settings)));
        Require(ok==expected,$"{driver} {log} {settings}");
        Require(Cv2.Norm(ctx.Images.Get(0),image,NormTypes.L1)==0,"修改了输入像素");
        if(!expected) Require(ctx.Vars.Get("Segment")==null && ctx.Vars.Get("Circle")==null,"失败仍输出几何");
        return ctx.Vars;
    }

    public static void Run()
    {
        using var image=new Mat(280,360,MatType.CV_8UC1,Scalar.All(45));
        var area=Area(180,140,310,246);
        Detect(image,Line,area,false);
        Detect(image,Circle,area,false);
        Detect(image,Line,"Find Mode: 框选查找",false);
        Detect(image,Circle,Area(180,140,6,80),false);
        Detect(image,Line,Area(0,0,160,100,45),false);

        Cv2.Rectangle(image,new Rect(0,65,360,110),Scalar.All(185),-1);
        var band=area+"Target Angle: 0\nAngle Tolerance: 2\n";
        SegmentObj Segment(string p) => (SegmentObj)Detect(image,Line,p).Get("Segment");
        var top=Detect(image,Line,band+First);
        var segments=(SegmentObj[])top.Get("Segments");
        Require(segments.Length==2 && top.GetDouble("CandidateCount")==2,"未区分亮带两侧");
        Within(segments[0].Y1,64.5); Within(segments[1].Y1,174.5);
        Within(Segment(band+Last).Y1,174.5);
        Within(Segment(band+First+Inward).Y1,174.5);
        Within(Segment(band+Rising).Y1,64.5);
        Within(Segment(band+Falling).Y1,174.5);
        Within(Segment(band+Inward+Rising).Y1,174.5);
        Within(Segment(band+Inward+Falling).Y1,64.5);
        Within(Segment(band+First+"Candidate Index: 2\n").Y1,174.5);
        Detect(image,Line,band+"Candidate Index: 3\n",false);
        Detect(image,Line,band+"Min Length: 320\n",false);
        Detect(image,Line,band+"Min Contrast: 185\n",false);
        Detect(image,Line,area+"Target Angle: 90\nAngle Tolerance: 3\n",false);
        string narrow=Area(160,65,210,54);
        var before=Segment(narrow);
        Cv2.Rectangle(image,new Rect(0,0,360,38),Scalar.All(255),-1);
        Cv2.Line(image,new Point(0,93),new Point(359,93),Scalar.All(0));
        var after=Segment(narrow);
        Within(before.Y1,after.Y1,1e-9); Within(before.Y2,after.Y2,1e-9);
        Detect(image,Line,narrow+Falling,false);
        string cal="Region: {line_caliper: {Start: {X: 40, Y: 65}, End: {X: 280, Y: 65}, Caliper Height: 18}}\n";
        Within(Segment(cal+Rising).Y1,64.5);
        Within(Segment(cal+Inward+Falling).Y1,64.5);
        Detect(image,Line,cal+Falling,false);

        image.SetTo(Scalar.All(45));
        Cv2.Rectangle(image,new Rect(85,0,137,280),Scalar.All(190),-1);
        Within(Segment(area+"Search Direction: LeftToRight\n"+Rising).X1,84.5);
        Within(Segment(area+"Search Direction: RightToLeft\n"+Rising).X1,221.5);
        Within(Segment(Area(85,140,190,74,90)+Falling+"Search Direction: Forward\n").X1,84.5);
        Detect(image,Line,area+"Search Direction: Forward\n",false);
        Console.WriteLine("PASS 方向、极性、先后顺序、角度/长度/对比度限制、候选指定、框外干扰、旋转及旧卡尺");

        image.SetTo(Scalar.All(180));
        Cv2.Circle(image,new Point(142,131),77,Scalar.All(28),-1);
        Cv2.Circle(image,new Point(142,131),39,Scalar.All(180),-1);
        CircleObj Round(string p) => (CircleObj)Detect(image,Circle,p).Get("Circle");
        var rings=(CircleObj[])Detect(image,Circle,area+First).Get("Circles");
        Require(rings.Length==2,"应只有内外两个圆");
        Within(rings[0].Radius,39); Within(rings[1].Radius,77);
        Within(Round(area+Inward+First).Radius,77);
        Within(Round(area+First+Rising).Radius,77);
        Within(Round(area+Inward+Rising).Radius,39);
        Within(Round(area+Inward+Falling).Radius,77);
        Within(Round(area+Falling).Radius,39);
        Within(Round(area+"Max Radius: 45\n").CenterX,142);
        Within(Round(Area(142,131,198,198,15)+"Min Radius: 50\n").CenterY,131);
        Detect(image,Circle,area+"Max Radius: 30\n",false);
        Detect(image,Circle,area+"Min Radius: 60\nMax Radius: 45\n",false);
        const string radial="Region: {circle_caliper: {Center: {X: 142, Y: 131}, Radius: 77, Caliper Height: 20}}\n";
        Within(Round(radial+Inward+Falling).Radius,77,.5);
        Detect(image,Circle,radial+Inward+Rising,false);
        Console.WriteLine("PASS 同心圆、内外方向、明暗反转、半径范围和旧环形卡尺");
        PositionFixedCalipers();
        LongRotatedEdge();
        StrongestBacklitEdge();
        ConnectedEdgeEnds();
        TightAndUnevenRims();
        LowContrastAndIsolation();
        BindAndReload();
    }

    private static void PositionFixedCalipers()
    {
        const string pose="Position Fix: true\nPoints Information:\n"+
            "  Base Point: {Point: {X: 60, Y: 60}}\n"+
            "  Run Point: {Point: {X: 199.5, Y: 120}, Angle: 90, ScaleX: 2, ScaleY: 2}\n";
        using var image=new Mat(260,320,MatType.CV_8UC1,Scalar.All(30));
        Cv2.Rectangle(image,new Rect(180,0,32,260),Scalar.All(190),-1);
        // 基准图向下扫描，旋转后从右向左穿过亮带。端点沿线投影到实际边缘。
        const string line=pose+"Region: {line_caliper: {Start: {X: 20, Y: 60}, End: {X: 100, Y: 60}, Caliper Height: 32}}\n";
        const string auto=line+"Search Direction: Auto\n";
        SegmentObj Segment(string p) => (SegmentObj)Detect(image,Line,p).Get("Segment");
        var edge=Segment(auto+Rising);
        Within(edge.X1,211.5); Within(edge.Y1,40);
        Within(edge.X2,211.5); Within(edge.Y2,200);
        Within(Segment(auto+Falling).X1,179.5);
        Within(Segment(auto+First).X1,211.5);
        Within(Segment(auto+Last).X1,179.5);
        Within(Segment(line+Inward+Rising).X1,179.5);

        image.SetTo(Scalar.All(190));
        Cv2.Circle(image,new Point(170,150),56,Scalar.All(30),-1);
        const string radial=pose+"Region: {circle_caliper: {Center: {X: 75, Y: 74.75}, Radius: 26, Caliper Height: 16, Caliper Count: 48}}\n";
        var circle=(CircleObj)Detect(image,Circle,radial+Rising).Get("Circle");
        Within(circle.CenterX,170); Within(circle.CenterY,150); Within(circle.Radius,56,.5);
        Within(Detect(image,Circle,radial+Inward+Falling).GetDouble("Radius"),56,.5);
        Detect(image,Circle,radial+Inward+Rising,false);
        Console.WriteLine("PASS 位置修正后直线和圆卡尺的坐标、尺寸、方向、极性和选边顺序");
    }

    // A complete circle may have little room for a caliper at the four sides.
    // The second profile has a known, non-zero radial RMS independent of the fit.
    private static void TightAndUnevenRims()
    {
        const int c=180,side=2*c,r=100;
        using var image=new Mat(side,side,MatType.CV_8UC1);
        var pixels=new byte[side*side];
        void Disk(double amplitude,double width)
        {
            for(int y=0;y<side;y++)
                for(int x=0;x<side;x++)
                {
                    double dx=x-c,dy=y-c;
                    double d=Math.Sqrt(dx*dx+dy*dy)-r-amplitude*Math.Cos(3*Math.Atan2(dy,dx)+.27);
                    pixels[y*side+x]=(byte)Math.Round(128+90*Math.Tanh(d/width));
                }
            image.SetArray(pixels);
        }
        Disk(0,4);
        string tight=Area(c,c,204,204);
        var v=Detect(image,Circle,tight+Rising);
        var rim=(CircleObj)v.Get("Circle");
        Within(rim.CenterX,c); Within(rim.CenterY,c); Within(rim.Radius,r);
        Require(v.GetDouble("Coverage")>=80,"贴框圆周覆盖率不足");
        Detect(image,Circle,tight+Rising+"Edge Scale: 12\n",false);
        Detect(image,Circle,tight+Falling,false);
        Detect(image,Circle,Area(c+9,c,204,204)+Rising,false);
        Disk(2,1);
        string rotated=Area(c,c,230,230,13);
        v=Detect(image,Circle,rotated+Rising);
        rim=(CircleObj)v.Get("Circle");
        Within(rim.CenterX,c); Within(rim.CenterY,c); Within(rim.Radius,r);
        Within(v.GetDouble("FitError"),Math.Sqrt(2),.15);
        Within(((CircleObj)Detect(image,Circle,rotated+Inward+Falling).Get("Circle")).Radius,rim.Radius,1e-6);
        Detect(image,Circle,rotated+Rising+"Max Fit Error: 0.90\n",false);

        image.SetTo(Scalar.All(160));
        Cv2.Circle(image,new Point(c,c),r,Scalar.All(42),-1);
        Cv2.Circle(image,new Point(c,c),r-4,Scalar.All(215),-1);
        string area=Area(c,c,250,250);
        var rings=(CircleObj[])Detect(image,Circle,area+First).Get("Circles");
        Require(rings.Length==2,"窄环内外边必须各保留一个");
        Within(rings[0].Radius,r-4); Within(rings[1].Radius,r);
        Within(((CircleObj)Detect(image,Circle,area+Inward+First).Get("Circle")).Radius,r);
        Console.WriteLine("PASS 贴框圆、旋转起伏圆、实际拟合误差、手动上限、越界拒绝和窄环内外边");
    }

    // Backlight on the dark side increases the contrast of a wide caliper even
    // when it only straddles the edge. Shift the window between successive reads.
    private static void StrongestBacklitEdge()
    {
        const int w=1024,h=3400;
        double slope=Math.Tan(4.93*Math.PI/180);
        var data=new byte[w*h];
        for(int y=0;y<h;y++)
        {
            double v=y-h*.5;
            double x0=w*.5-v*slope-3*Math.Cos(v*Math.PI/1390);
            double dark=49+10*Math.Cos(v*Math.PI/1700);
            for(int x=0;x<w;x++)
            {
                double u=x-x0;
                double step=Math.Abs(v-.08*u)>1390?0:.5+.5*Math.Tanh(u/3);
                double background=dark+18*Math.Exp(-Math.Max(0,-u)/57);
                data[y*w+x]=(byte)Math.Round(background+step*(255-background));
            }
        }
        using var plate=new Mat(h,w,MatType.CV_8UC1);
        plate.SetArray(data);
        foreach(int x in new[]{512,499,528,499})
        {
            var roi=Area(x,h/2,397,3004,8.057)+"Selection: Strongest\nSearch Direction: LeftToRight\n"+Rising;
            var found=Detect(plate,Line,roi);
            var line=(SegmentObj)found.Get("Segment");
            Require(found.GetDouble("Length")>2700,"最强对比度选到了截短的外边");
            Require(found.GetDouble("CandidateCount")==1,"同一条外边出现偏斜的重复候选");
            Within(line.Angle,-85.07,.04);
            foreach(double y in new[]{380.0,3020.0})
            {
                double onLine=line.X1+(line.X2-line.X1)*(y-line.Y1)/(line.Y2-line.Y1);
                Within(onLine,w*.5-(y-h*.5)*slope,1);
            }
        }
        Console.WriteLine("PASS 逆光长边连续移框、最强对比度、线段两端位置和重复候选");
    }

    private static void ConnectedEdgeEnds()
    {
        const int w=840,h=3100;
        using var image=new Mat(h,w,MatType.CV_8UC1);
        var pixels=new byte[w*h];
        string area=Area(420,1550,316,2800,1.5)+"Search Direction: RightToLeft\nSelection: Strongest\n"+Rising;
        // With a small continuous drift the upper tip still belongs to the edge.
        // With a gap, a short collinear reflection must not set the upper endpoint.
        foreach(bool gap in new[]{false,true})
        {
            for(int y=0;y<h;y++)
            {
                double axis=420+.0135*(y-1550);
                double edge=axis+.35*Math.Sin(y/90.0)+(gap?0:3*Math.Clamp((425-y)/120.0,0,1));
                double dark=56+23*Math.Cos(y/730.0);
                for(int x=0;x<w;x++)
                {
                    double step=y>2910||y<150?0:.5-.5*Math.Tanh((x-edge)/1.5);
                    if(gap && y<485)
                        step = y>162 && y<202 ? .5-.5*Math.Tanh((x-axis)/1.5) : 0;
                    pixels[y*w+x]=(byte)Math.Round(dark+step*(247-dark));
                }
            }
            image.SetArray(pixels);
            var result=Detect(image,Line,area);
            var segment=(SegmentObj)result.Get("Segment");
            Within(Math.Min(segment.Y1,segment.Y2),gap?485:150,35);
            Within(Math.Max(segment.Y1,segment.Y2),2910,35);
            if(gap)Detect(image,Line,area+"Min Length: 2600\n",false);
        }
        Console.WriteLine("PASS 连续起伏端点、断开反光短段和实际最短线长");
    }

    private static void LongRotatedEdge()
    {
        // A long plate in a rotated ROI. A smooth 3.5-pixel departure on either
        // side of the mean line models a sharp but slightly uneven physical edge.
        const int w=1100,h=3200;
        var (sn,cs)=Math.SinCos(9.8*Math.PI/180);
        var data=new byte[w*h];
        for(int y=0;y<h;y++) for(int x=0;x<w;x++)
        {
            double u=(x-w/2)*cs+(y-h/2)*sn, v=(y-h/2)*cs-(x-w/2)*sn;
            double step=Math.Abs(v)>1390 ? 0 : Math.Clamp(.5+(u+64-3.5*Math.Cos(Math.PI*v/1390))/3,0,1);
            data[y*w+x]=(byte)Math.Round(46+190*step);
        }
        using var plate=new Mat(h,w,MatType.CV_8UC1);
        plate.SetArray(data);
        string roi=Area(w/2,h/2,396,3004,10);
        string forward=roi+"Search Direction: LeftToRight\n"+Rising;
        var found=Detect(plate,Line,forward);
        var line=(SegmentObj)found.Get("Segment");
        Within(line.Angle,-80.2,.025);
        Within(((line.X1+line.X2)/2-w/2)*cs+((line.Y1+line.Y2)/2-h/2)*sn,-64,.18);
        Require(found.GetDouble("Coverage")>=90 && found.GetDouble("Length")>2700,"未能覆盖整条外边");
        Require(found.GetDouble("FitError") is >2.2 and <2.7,"应报告实际起伏，不能只保留靠近直线的点");
        var reverse=Detect(plate,Line,roi+"Search Direction: RightToLeft\n"+Falling);
        Within(((SegmentObj)reverse.Get("Segment")).X1,line.X1,.01);
        var narrow=Detect(plate,Line,Area(w/2,h/2,190,3004,10)+"Search Direction: LeftToRight\n"+Rising);
        Within(((SegmentObj)narrow.Get("Segment")).Angle,line.Angle,.025);
        Require(narrow.GetDouble("Coverage")>=90,"长边靠近框侧时取样越界");
        Detect(plate,Line,forward+"Edge Scale: 2\n",false);
        var manual=Detect(plate,Line,forward+"Edge Scale: 8\n");
        Within(manual.GetDouble("SampleHalfWidth"),8,0);
        Detect(plate,Line,forward+"Max Fit Error: 0.7\n",false);
        Detect(plate,Line,forward+"Min Coverage: 98\n",false);
        Detect(plate,Line,roi+"Search Direction: LeftToRight\n"+Falling,false);
        Console.WriteLine($"PASS 旋转长框 {line.Angle:F3}°，覆盖 {found.GetDouble("Coverage"):F1}%，RMS {found.GetDouble("FitError"):F2} px，反向与手动限制");
    }

    private static void LowContrastAndIsolation()
    {
        // Analytic edges, deterministic white noise. No dependency on the operator's
        // projection or circle fitting implementation to define the expected shape.
        const int w=640,h=480;
        var data=new byte[w*h];
        var rng=new Random(193);
        using var src=new Mat(h,w,MatType.CV_8UC1);
        void Fill(Func<double,double,double> level)
        {
            for(int y=0;y<h;y++) for(int x=0;x<w;x++)
                data[y*w+x]=(byte)Math.Clamp(Math.Round(level(x,y)+rng.Next(-8,9)),0,255);
            src.SetArray(data);
        }
        Fill((x,y)=>118+4*Math.Tanh((y-225.4-(x-310)*.25)/7));
        string box=Area(315,225,540,275)+"Target Angle: 14\nAngle Tolerance: 4\nMin Contrast: 3\n";
        var s=(SegmentObj)Detect(src,Line,box+Rising).Get("Segment");
        Within(s.Angle,Math.Atan(.25)*180/Math.PI,.6);
        Within(s.Y1+(310-s.X1)*(s.Y2-s.Y1)/(s.X2-s.X1),225.4,1.7);
        Detect(src,Line,box+Falling,false);

        Fill((x,y)=>110+3*Math.Tanh((Math.Sqrt((x-280.5)*(x-280.5)+(y-191.25)*(y-191.25))-114)/4));
        box=Area(288,195,290,285,21)+"Min Radius: 90\nMax Radius: 130\n";
        var c=(CircleObj)Detect(src,Circle,box+Rising).Get("Circle");
        Within(c.CenterX,280.5,1.5); Within(c.CenterY,191.25,1.5); Within(c.Radius,114,1.5);
        Detect(src,Circle,box+Falling,false);
        double a=21*Math.PI/180;
        for(int y=0;y<h;y++) for(int x=0;x<w;x++)
        {
            double dx=x-288,dy=y-195;
            if(Math.Abs(dx*Math.Cos(a)+dy*Math.Sin(a))>145 || Math.Abs(dy*Math.Cos(a)-dx*Math.Sin(a))>142.5)
                data[y*w+x]=(byte)((x+y)%2==0?0:255);
        }
        src.SetArray(data);
        var again=(CircleObj)Detect(src,Circle,box+Rising).Get("Circle");
        Within(again.CenterX,c.CenterX,1e-8); Within(again.CenterY,c.CenterY,1e-8); Within(again.Radius,c.Radius,1e-8);
        Console.WriteLine($"PASS 弱对比斜边 {s.Angle:F3}°、旋转框弱对比圆 {c}、框外像素隔离");
    }

    private static void BindAndReload()
    {
        var engine=new ExecutionEngine();
        try
        {
            foreach(bool round in new[]{false,true})
            {
                var image=new Mat(300,420,MatType.CV_8UC1,Scalar.All(190));
                engine.Context.SetImage(0,image);
                if(round)
                {
                    Cv2.Circle(image,new Point(120,120),40,Scalar.All(20),-1);
                    Cv2.Circle(image,new Point(300,120),40,Scalar.All(20),-1);
                }
                else Cv2.Rectangle(image,new Rect(0,85,420,120),Scalar.All(20),-1);
                Operation Find(int n) => new()
                {
                    Driver=round?Circle:Line, Name="查找"+n,
                    ParametersRaw=new YamlMappingNode {{"value",Map((round
                        ? Area(n==1?120:300,120,152,142)+Inward+Falling
                        : Area(210,n==1?85:205,340,68)+(n==1?Falling:Rising))
                        +"Display Direction: true\nDisplay Search Box: true\n")}}
                };
                var first=Find(1);
                var second=Find(2);
                string input=round?"Circle":"Line",variable=round?"Circle":"Segment";
                YamlMappingNode Link(Operation source) =>
                    Map($"_binded: true\n_target: {{_uuid: {source.Uuid}, _variable: [{{_name: {variable}}}]}}");
                var measure=new Operation {
                    Driver=round?"Basic C2C Measure":"Basic L2L Measure",Name="测量",
                    ParametersRaw=new YamlMappingNode { {"value",new YamlMappingNode()},
                        {"bind",new YamlMappingNode { {input+"1 Input",Link(first)}, {input+"2 Input",Link(second)} }} }
                };
                var project=ProjectFile.Create();
                foreach(var op in new[]{first,second,measure}) project.Single().Operations.Add(op);
                var replay=ProjectFile.Parse(ProjectFile.Serialize(project)).Single().Operations;
                engine.Run(replay,(_,_)=>{});
                Require(replay.All(op=>op.IsOk),"工程重读 "+string.Join(" / ",replay.Select(op=>op.ErrorMessage)));
                Within(engine.Context.OpOutputs[measure.Uuid].GetDouble("Distance"),round?180:120);
                Require(engine.Context.NativeOverlays.Count>0,"正式输出缺少标记");
                engine.Context.SetImage(0,new Mat(image.Size(),image.Type(),Scalar.All(190)));
                engine.Run(replay,(_,_)=>{});
                Require(replay[0].IsFail && engine.Context.OpOutputs[first.Uuid].Get(variable)==null,"目标消失后残留几何");
                Require(engine.Context.OpOutputs.GetValueOrDefault(measure.Uuid)?.Get("Distance")==null,"目标消失后残留距离");
            }
            Console.WriteLine("PASS 工程往返、圆圆和线线绑定测距、换帧失效与旧值清理");
        }
        finally { engine.Reset(); }
    }
}

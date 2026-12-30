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
        Check(!Visible("Weights") && !Visible("WhiteSlot") && Visible("Sigma"),"Advanced defaults");
        vm.Params.Single(p=>p.Name=="Fusion").Value="加权平均";
        vm.Params.Single(p=>p.Name=="LightingMode").Value="标准平场";
        Check(Visible("Weights") && Visible("WhiteSlot") && !Visible("Sigma"),"Advanced editor");
        vm.Params.Single(p=>p.Name=="Fusion").Value="普通平均";
        vm.Params.Single(p=>p.Name=="LightingMode").Value="动态背景";
        Check(!Visible("AlignmentMode") && !Visible("AlignScale"),"Registration defaults");
        vm.Params.Single(p=>p.Name=="Align").Value="true";
        Check(Visible("AlignmentMode") && !Visible("AlignScale"),"Full registration default");
        vm.Params.Single(p=>p.Name=="AlignmentMode").Value="金字塔快速配准";
        Check(Visible("AlignScale"),"Pyramid editor");
        vm.Params.Single(p=>p.Name=="AlignScale").Value="2";
        vm.Params.Single(p=>p.Name=="Align").Value="false";
        Check(!Visible("FrameUse") && !Visible("AlignFailure"),"ROI defaults");
        vm.Images.Set(0,new Mat(160,160,MatType.CV_8UC1,Scalar.All(80)));
        var window = new AiVisionStudio.Views.ParamsWindow(vm);
        try
        {
            var preview = (AiVisionStudio.Views.ImageView)window.FindName("Preview");
            Check(window.BeginNewRoiDrawing("rect2d"),"Frame ROI toolbar");
            preview.CommitGeometryDraw(new(100,100),new(10,20));
            Check(preview.GeometryControlPoints.Count==4 && Visible("FrameUse"),"Axis aligned frame ROI");
            Check(preview.BeginGeometryAdjustment(new(100,100)),"Grab ROI corner");
            preview.UpdateGeometryAdjustment(new(115,125));
            Check(preview.CompleteGeometryAdjustment(),"Resize ROI");
            var roundTrip=ProjectFile.Parse(ProjectFile.Serialize(vm.Programs)).First();
            var roi=ParamBag.FromYaml((YamlNode)roundTrip.Operations.Single().ParametersRaw);
            Check(roi.Bool("FrameROI") && roi.Int("FrameX")==10 && roi.Int("FrameY")==20 &&
                roi.Int("FrameWidth")==105 && roi.Int("FrameHeight")==105,"Frame ROI round trip");
            vm.SetFrameRegion(null);
            Check(!Visible("FrameUse"),"Restore full frame");
        }
        finally { window.Close(); }
        var program = ProjectFile.Parse(ProjectFile.Serialize(vm.Programs)).First();
        vm.Dispose();
        var ops = program.Operations;
        var saved = ParamBag.FromYaml((YamlNode)ops.Single().ParametersRaw);
        Check(saved.Str("AlignmentMode")=="金字塔快速配准" && saved.Int("AlignScale")==2,"Pyramid round trip");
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
            Mat Apply(int count, string mode, params (string key,string value)[] options)
            {
                var map = new YamlMappingNode { {"FrameCount",count.ToString()}, {"Fusion",mode}, {"IM Out",count.ToString()} };
                foreach (var (key,value) in options) map.Add(key,value);
                op.Run(ctx,ParamBag.FromYaml(map));
                return pool.Get(count);
            }
            void Fail(Action action,int slot)
            {
                try { action(); throw new InvalidOperationException("Expected validation failure"); }
                catch (ArgumentException) { Check(!pool.Has(slot),"Stale result"); }
            }
            int[] pixels = [120,122,255,121,119];
            for (int i=0;i<5;i++) ctx.SetImage(i,new Mat(32,32,MatType.CV_8UC1,Scalar.All(pixels[i])));
            Check(Apply(5,"去极值平均").At<byte>(0,0)==121,"trim");
            Check(Apply(5,"中值融合").At<byte>(0,0)==121,"median");
            Check(Apply(5,"普通平均",("Reject","true")).At<byte>(0,0)==120 &&
                (int)ctx.Vars.Get("RejectedCount")==1,"reject");
            Fail(()=>Apply(5,"普通平均",("Reject","true"),("MinValid","5")),5);
            Fail(()=>Apply(2,"去极值平均"),2);
            Fail(()=>Apply(2,"加权平均",("Weights","0,1")),2);
            ctx.SetImage(1,new Mat(32,32,MatType.CV_8UC1,Scalar.All(200)));
            Check(Apply(2,"加权平均",("Weights","3,1")).At<byte>(0,0)==140,"weights");
            var local=Apply(2,"普通平均",("FrameROI","true"),("FrameX","5"),("FrameY","7"),
                ("FrameWidth","12"),("FrameHeight","14"),("FrameUse","仅帧平均"));
            Check(local.Size()==new Size(32,32) && local.At<byte>(7,5)==160 && local.At<byte>(20,16)==160 &&
                  local.At<byte>(7,4)==120 && local.At<byte>(21,16)==120,"ROI only, preserve first");
            Fail(()=>Apply(2,"普通平均",("FrameROI","true")),2);
            Fail(()=>Apply(2,"普通平均",("FrameROI","true"),("FrameUse","仅图像配准"),("FrameWidth","20"),("FrameHeight","20")),2);
            ctx.SetImage(1,new Mat(32,32,MatType.CV_8UC1,Scalar.All(255)));
            Check(Apply(2,"多曝光融合",("Reject","true")).At<byte>(0,0)==120,"exposure");
            ctx.SetImage(1,pool.Get(0).Clone());
            ctx.SetImage(30,new Mat(32,32,MatType.CV_8UC1,Scalar.All(220)));
            ctx.SetImage(31,new Mat(32,32,MatType.CV_8UC1,Scalar.All(20)));
            Check(Apply(2,"普通平均",("CorrectLighting","true"),("LightingMode","标准平场"),
                ("Strength","100")).At<byte>(0,0)==64,"flat");
            pool.Get(30).Set<byte>(0,0,20);
            Fail(()=>Apply(2,"普通平均",("CorrectLighting","true"),("LightingMode","标准平场")),2);
            var pattern=new Mat(256,256,MatType.CV_16UC1);
            Cv2.Randu(pattern,1000,65000);
            ctx.SetImage(0,pattern);
            using var shift=Mat.Eye(2,3,MatType.CV_64F).ToMat();
            shift.Set(0,2,2.0);
            var translated=new Mat();
            Cv2.WarpAffine(pattern,translated,shift,pattern.Size());
            ctx.SetImage(1,translated);
            var aligned=Apply(2,"普通平均",("Align","true"),("SubPixel","false"));
            using (var expected=new Mat(pattern,new Rect(8,8,240,240)))
            using (var actual=new Mat(aligned,new Rect(8,8,240,240)))
                Check(Cv2.Norm(expected,actual,NormTypes.INF)==0,"alignment");
            Check(Cv2.Norm(aligned,pattern,NormTypes.INF)==0,"No reflected pixels");
            foreach(var fusion in new[]{"普通平均","加权平均","中值融合","多曝光融合"})
            {
                var reg=Apply(2,fusion,("FrameROI","true"),("FrameUse","仅图像配准"),("FrameX","40"),
                    ("FrameY","20"),("FrameWidth","160"),("FrameHeight","160"),("Align","true"),("SubPixel","false"));
                Check(Cv2.Norm(reg,pattern,NormTypes.INF)==0 && (double)ctx.Vars.Get("OffsetX")==2 &&
                    (double)ctx.Vars.Get("OffsetY")==0 && (double)ctx.Vars.Get("AlignResponse")>0,"ROI alignment "+fusion);
            }
            ctx.SetImage(2,new Mat(pattern.Size(),pattern.Type(),Scalar.All(5000)));
            var dropped=Apply(3,"普通平均",("Align","true"),("SubPixel","false"),("AlignFailure","剔除失败帧"));
            Check((int)ctx.Vars.Get("RejectedCount")==1 && Cv2.Norm(dropped,pattern,NormTypes.INF)==0,"Independent rejection");
            var quick=Apply(2,"普通平均",("Align","true"),("AlignmentMode","金字塔快速配准"),
                ("AlignScale","2"),("SubPixel","false"));
            using (var expected=new Mat(pattern,new Rect(8,8,240,240)))
            using (var actual=new Mat(quick,new Rect(8,8,240,240)))
                Check(Cv2.Norm(expected,actual,NormTypes.INF)==0 && (int)ctx.Vars.Get("AlignFallbacks")==0,"Fast alignment");
            Check((double)ctx.Vars.Get("AlignMs")>0 && (double)ctx.Vars.Get("FusionMs")>0 &&
                (double)ctx.Vars.Get("DefectsMs")==0,"Stage times");
            Apply(2,"普通平均",("Align","true"),("AlignmentMode","金字塔快速配准"),("AlignScale","8"));
            Check((int)ctx.Vars.Get("AlignFallbacks")==1,"Small-image fallback");
            Fail(()=>Apply(2,"普通平均",("Align","true"),("MaxShift","1")),2);
            Fail(()=>Apply(2,"普通平均",("Align","true"),("AlignmentMode","金字塔快速配准"),("MaxShift","1")),2);
            Check(Apply(2,"中值融合",("Align","true"),("Quality","true"),("LocalContrast","true"),
                ("Denoise","true")).Type()==MatType.CV_16UC1 && (double)ctx.Vars.Get("NoiseEstimate")>0 &&
                (double)ctx.Vars.Get("Sharpness")>0,"quality");
            // Static background dominates the image, only the part inside the ROI moves.
            var reverse=new Mat();
            shift.Set(0,2,-2.0);
            shift.Set(1,2,-1.0);
            Cv2.WarpAffine(pattern,reverse,shift,pattern.Size());
            ctx.SetImage(2,reverse);
            var trimmed=Apply(3,"去极值平均",("Align","true"),("SubPixel","false"));
            Check(Cv2.Norm(trimmed,pattern,NormTypes.INF)==0,"Trimmed edges with one or two valid samples");
            var background=pattern.Clone();
            var box=new Rect(75,60,75,81);
            using (var src=new Mat(translated,box))
            using (var dest=new Mat(background,box)) src.CopyTo(dest);
            ctx.SetImage(1,background);
            var guided=Apply(2,"普通平均",("FrameROI","true"),("FrameX","75"),("FrameY","60"),
                ("FrameWidth","75"),("FrameHeight","81"),("Align","true"),("SubPixel","false"));
            Check((double)ctx.Vars.Get("OffsetX")==2 && guided.At<ushort>(0,0)==pattern.At<ushort>(0,0),
                "Moving part in fixed background");
            using(var source=new Mat(pattern,new Rect(81,66,60,60)))
            using(var result=new Mat(guided,new Rect(81,66,60,60)))
                Check(Cv2.Norm(source,result,NormTypes.INF)==0,"Moving part alignment");
            var fractional=new Mat();
            shift.Set(0,2,-0.5);
            shift.Set(1,2,1.0);
            Cv2.WarpAffine(pattern,fractional,shift,pattern.Size());
            ctx.SetImage(1,fractional);
            var sub=Apply(2,"普通平均",("FrameROI","true"),("FrameUse","仅图像配准"),
                ("FrameWidth","160"),("FrameHeight","160"),("Align","true"));
            Check(Math.Abs((double)ctx.Vars.Get("OffsetX")+0.5)<0.12 &&
                Math.Abs((double)ctx.Vars.Get("OffsetY")-1)<0.12 &&
                sub.At<ushort>(100,0)==pattern.At<ushort>(100,0),"Subpixel and invalid left edge");
            ctx.SetImage(1,pattern.Clone());
            var identical=Apply(2,"普通平均",("FrameROI","true"),("FrameWidth","75"),
                ("FrameHeight","81"),("Align","true"));
            Check(Cv2.Norm(pattern,identical,NormTypes.INF)==0 && (double)ctx.Vars.Get("OffsetX")==0,
                "Zero shift on odd-sized ROI");
            Console.WriteLine("ROI drawing, motion against a static background, subpixel and edge tests passed.");
            foreach (var type in new[]{MatType.CV_8UC1,MatType.CV_16UC1})
            {
                using var total=new Mat(64,64,MatType.CV_64F,Scalar.All(0));
                using var expected=new Mat();
                for (int i=0;i<31;i++)
                {
                    var image=new Mat(64,64,type);
                    Cv2.Randu(image,0,type==MatType.CV_8UC1 ? 256 : 65536);
                    ctx.SetImage(i,image);
                    Cv2.Add(total,image,total,dtype:MatType.CV_64F);
                    if (i<1) continue;
                    total.ConvertTo(expected,type,1.0/(i+1));
                    var error=Cv2.Norm(expected,Apply(i+1,"普通平均"),NormTypes.INF);
                    Check(error==0,$"Rounding mismatch {type} {i+1} frames: {error}");
                }
            }
            // Two-frame inspection, non-aligned width, multiple tile seams and partial last rows.
            var one=new Mat(1153,2049,MatType.CV_8UC1);
            var other=new Mat(one.Size(),one.Type());
            Cv2.Randu(one,0,256);
            Cv2.Randu(other,0,256);
            ctx.SetImage(0,one);
            ctx.SetImage(1,other);
            using var plain=new Mat();
            Cv2.AddWeighted(one,0.5,other,0.5,0,plain);
            Check(Cv2.Norm(plain,Apply(2,"普通平均",("Quality","true")),NormTypes.INF)==0,"Two-frame rounding");
            using var lap=new Mat();
            Cv2.Laplacian(plain,lap,MatType.CV_32F);
            Cv2.MeanStdDev(lap,out _,out Scalar deviation);
            Check(Math.Abs((double)ctx.Vars.Get("Sharpness")-deviation.Val0*deviation.Val0)<1e-6,"Laplacian variance");
            using var reference=new Mat(plain.Size(),MatType.CV_32F,Scalar.All(0));
            foreach(bool bright in new[]{true,false})
            {
                using var sum=new Mat(plain.Size(),MatType.CV_32F,Scalar.All(0));
                foreach(int size in new[]{11,25,47})
                {
                    using var kernel=Cv2.GetStructuringElement(MorphShapes.Rect,new Size(size,size));
                    using var band=new Mat();
                    Cv2.MorphologyEx(plain,band,bright?MorphTypes.TopHat:MorphTypes.BlackHat,kernel);
                    Cv2.Subtract(band,Scalar.All(10),band);
                    Cv2.Add(sum,band,sum,dtype:MatType.CV_32F);
                }
                Cv2.AddWeighted(reference,1,sum,(bright?0.2:-0.2)/3,0,reference);
            }
            using var expectedEnhanced=new Mat();
            Cv2.Add(plain,reference,expectedEnhanced,dtype:MatType.CV_8U);
            var actualEnhanced=Apply(2,"普通平均",("EnhanceDefects","true"),("Small","11"),("Medium","25"),
                ("Large","47"),("Gain","0.2"),("Noise","10"));
            Check(Cv2.Norm(expectedEnhanced,actualEnhanced,NormTypes.INF)==0,"Full-image morphology reference");
            Console.WriteLine("Two-frame rounding, quality and morphology across tile seams passed.");
            Console.WriteLine("Fusion, rejection, registration, lighting, quality and 2..31 frame reference tests passed.");
            Console.WriteLine("Frame mean: editor, round trip, single output, all eight combinations, ROI and input preservation passed.");
        }
        finally { ctx.DisposeResources(); }
    }
}

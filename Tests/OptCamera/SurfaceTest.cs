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

    private static void TestFramePresets()
    {
        var vm = new MainViewModel();
        vm.NewProject();
        vm.AddTool(new ToolNode { Label=ImageFrameMeanOp.DriverName });
        string Read(string key) => vm.Params.Single(n=>n.Name==key).Value;
        Check(Read("Fusion")=="普通平均" && Read("AlignmentMode")=="原始全图配准" &&
            !vm.AllParameterNodes.Single(n=>n.Name=="Align").BoolValue, "Frame mean defaults before preset");
        vm.ApplyFramePreset("5.5");
        Check(Read("Fusion")==ImageFrameMeanOp.DefectMode && Read("AlignmentMode")=="自动" &&
            Read("AlignFailure")=="直接报错" && vm.AllParameterNodes.Single(n=>n.Name=="Align").BoolValue,
            "Metal preset enables automatic registration with strict failure handling");
        if (Environment.GetEnvironmentVariable("FRAME_INPUT") is { } source)
        {
            var files=System.IO.Directory.GetFiles(source,"*.bmp").Order().Take(2).ToArray();
            for(int i=0;i<2;i++)
            {
                using var full=Cv2.ImRead(files[i],ImreadModes.Grayscale);
                using var crop=new Mat(full,new Rect(2110,1030,320,380));
                vm.Images.Set(i,crop.Clone());
            }
            vm.RunAll();
            Check(vm.SelectedOperation.State==OpState.Ok,"Frame preset preview: "+vm.Status);
        }
        var window=new AiVisionStudio.Views.ParamsWindow(vm);
        var body=(System.Windows.FrameworkElement)window.Content;
        body.Measure(new System.Windows.Size(1080,700));
        body.Arrange(new System.Windows.Rect(0,0,1080,700));
        body.UpdateLayout();
        window.RefreshPreview();
        body.UpdateLayout();
        IEnumerable<System.Windows.Controls.Button> Buttons(System.Windows.DependencyObject parent)
        {
            for(int i=0;i<System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);i++)
            {
                var child=System.Windows.Media.VisualTreeHelper.GetChild(parent,i);
                if(child is System.Windows.Controls.Button button) yield return button;
                foreach(var nested in Buttons(child)) yield return nested;
            }
        }
        var presets=Buttons(body).Where(b=>b.Name is "Fine" or "Metal").ToArray();
        Check(presets.Length==2 && presets.All(b=>b.ActualWidth>100),"Preset buttons visible");
        if(Environment.GetEnvironmentVariable("FRAME_PREVIEW") is { } path)
        {
            var bitmap=new System.Windows.Media.Imaging.RenderTargetBitmap(1080,700,96,96,System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(body);
            var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var file=System.IO.File.Create(System.IO.Path.Combine(path,"frame-page.png"));
            encoder.Save(file);
        }
        vm.Params.Single(n=>n.Name=="Fusion").Value="普通平均";
        vm.Params.Single(n=>n.Name=="FrameCount").Value="3";
        vm.SetFrameRegion(new Rect(5,7,100,110));
        presets.Single(b=>b.Name=="Fine").RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Check(Read("PairNoise")=="1.5" && Read("FrameCount")=="2" && Read("IM Out")=="3" && Read("FrameX")=="5" && Read("FrameHeight")=="110" &&
            Read("Fusion")==ImageFrameMeanOp.DefectMode && Read("AlignmentMode")=="自动" &&
            vm.AllParameterNodes.Single(n=>n.Name=="Align").BoolValue,"Preset replaces ordinary mean and keeps output");
        vm.ApplyFramePreset("5.5");
        var op=ProjectFile.Parse(ProjectFile.Serialize(vm.Programs)).First().Operations.Single();
        var settings=ParamBag.FromYaml((YamlNode)op.ParametersRaw);
        Check(settings.Dbl("PairNoise")==5.5 && settings.Bool("Align") && settings.Str("AlignmentMode")=="自动" &&
            settings.Str("AlignFailure")=="直接报错" && !settings.Bool("Quality"),"Preset round trip");
        window.Close();
        vm.Dispose();
    }

    private static void TestExposureFlow()
    {
        var fusion = new Operation { Driver = ImageFrameMeanOp.ExposureDriver,
            ParametersRaw = new YamlMappingNode { { "IM Out", "1" } } };
        var downstream = new Operation { Driver = ImageFrameMeanOp.DriverName, Index = 1 };
        var program = new ProgramModel { Name = "Exposure", Operations = { fusion, downstream } };
        try
        {
            ExecutionEngine.CheckFlow(program, [program], []);
            throw new InvalidOperationException("Accepted overlapping exposure slots");
        }
        catch (FlowConfigurationError error) when (error.Operation == fusion) { }
        fusion.ParametersRaw = new YamlMappingNode { { "IM Out", "2" } };
        ExecutionEngine.CheckFlow(program, [program], []);
        var engine = new ExecutionEngine();
        using var runtime = engine.Context.DeviceRuntime;
        using var images = engine.Context.Images;
        try
        {
            // IM1 is missing while IM2 still holds the last product's result.
            engine.Context.SetImage(0, new Mat(32, 32, MatType.CV_8UC1, Scalar.All(100)));
            engine.Context.SetImage(2, new Mat(32, 32, MatType.CV_8UC1, Scalar.All(200)));
            engine.Run(program.Operations, (_, _) => { });
            Check(fusion.State == OpState.Fail && !images.Has(2) && downstream.State == OpState.None,
                "Missing exposure must clear stale output and skip downstream");
        }
        finally { engine.Context.DisposeResources(); }
        Console.WriteLine("Multi-exposure preflight, stale output cleanup and downstream stop passed.");
    }

    public static void Run()
    {
        TestFramePresets();
        TestExposureFlow();
        var vm = new MainViewModel();
        vm.NewProject();
        vm.AddTool(new ToolNode { Label = ImageFrameMeanOp.DriverName });
        var basic = vm.ParameterGroups.Single(group => group.Field == "basic");
        var initial = new AiVisionStudio.Views.ParamsWindow(vm);
        var tabs = (System.Windows.Controls.TabControl)initial.FindName("CompactGroups");
        var sections = tabs.Items.Cast<ParameterGroup>().ToArray();
        Check(tabs.SelectedIndex==0 && sections.Select(g=>g.Field).SequenceEqual(["frameSetup","registration","output"]) &&
            sections[0].DisplayItems.Select(n=>n.Name).SequenceEqual(["Fusion","FrameCount","IM In","IM In2","IM Out"]) &&
            sections[1].DisplayItems.Select(n=>n.Name).SequenceEqual(["Align","FrameROI","Reject"]) &&
            sections[2].Items.Any(n=>n.Name=="OutputSharpen"), $"Frame parameter tabs (index {tabs.SelectedIndex}): " +
            string.Join(" / ",sections.Select(g=>g.Field+"="+string.Join(",",g.DisplayItems.Select(n=>n.Name)))));
        var fusionEditor = sections[0].Items.First();
        Check(fusionEditor.Value=="普通平均" && !basic.Items.Single(n=>n.Name=="Align").BoolValue &&
            vm.Params.Single(n=>n.Name=="AlignmentMode").Value=="原始全图配准", "Ordinary mean before mode selection");
        vm.Params.Single(p=>p.Name=="Fusion").Value=ImageFrameMeanOp.DefectMode;
        Check(fusionEditor.Value==ImageFrameMeanOp.DefectMode && vm.Params.Single(n=>n.Name=="PairNoise").Value=="5.5",
            "Manual defect enhancement selection");
        Check(fusionEditor.Options.Any(o=>o.Value==ImageFrameMeanOp.HighlightMode),"Repair mode selectable");
        vm.Params.Single(p=>p.Name=="Fusion").Value=ImageFrameMeanOp.HighlightMode;
        Check(fusionEditor.DisplayChildren.Where(n=>n.IsVisible).Select(n=>n.Name).SequenceEqual(
            ["AutoCompensate","HighlightStart","HighlightEnd","RepairStrength","WeightRadius","DarkDenoise","ShowWeights"]),
            "Repair controls immediately below mode");
        vm.Params.Single(p=>p.Name=="Fusion").Value=ImageFrameMeanOp.DefectMode;
        Check(fusionEditor.DisplayChildren.Where(n=>n.IsVisible).Select(n=>n.Name).SequenceEqual(
            ["PairOutput","PairRadius","PairGain","PairNoise"]), "Dual frame controls");
        initial.Close();
        vm.Params.Single(p=>p.Name=="Fusion").Value=ImageFrameMeanOp.ReconstructionMode;
        Check(!basic.Items.Single(n=>n.Name=="FrameROI").IsVisible &&
              !basic.Items.Single(n=>n.Name=="Align").IsVisible &&
              basic.Items.Single(n=>n.Name=="RebuildIterations").IsVisible &&
              basic.Items.Single(n=>n.Name=="TrackScore").IsVisible,"Reconstruction uses toolbar ROI and tracking");
        vm.Params.Single(p=>p.Name=="Fusion").Value="普通平均";
        ParameterNode Root(string name) => basic.DisplayItems.Single(node => node.Name == name);
        ParameterNode Child(ParameterNode parent, string name) => parent.DisplayChildren.Single(node => node.Name == name);
        Check(Child(Root("Fusion"), "Weights").Path is ["Weights"], "Flat weight path");
        var alignmentNode=Child(Root("Align"),"AlignmentMode");
        Check(Child(alignmentNode, "AlignScale").Path is ["AlignScale"], "Registration tree");
        Check(Child(Child(Root("CorrectLighting"), "LightingMode"), "Sigma").Path is ["Sigma"], "Lighting tree");
        Check(Child(Child(Root("EnhanceDefects"), "UseROI"), "Width").Path is ["Width"], "Defect ROI tree");
        IEnumerable<ParameterNode> Walk(ParameterNode node) =>
            new[] { node }.Concat((node.DisplayChildren ?? []).SelectMany(Walk));
        var displayed = basic.DisplayItems.SelectMany(Walk).ToArray();
        Check(displayed.Length == basic.Items.Count && displayed.ToHashSet().SetEquals(basic.Items), "Each field shown once");
        string[] flags = ["SuppressHighlights","CorrectLighting","EnhanceDefects"];
        string[] fields = ["Threshold","Sigma","Polarity"];
        bool Visible(string key) => vm.AllParameterNodes.Single(n => n.Name == key).IsVisible;
        Check(Child(Child(Root("OutputSharpen"),"OutputContrast"),"OutputGrid").Path is ["OutputGrid"] &&
            !Visible("OutputContrast") && !Visible("OutputGrid"),"Nested output enhancement");
        Check(flags.All(Visible) && !fields.Any(Visible), "Default visibility");
        var editor = new AiVisionStudio.Views.ParameterEditor { DataContext = Root("SuppressHighlights") };
        var available = new System.Windows.Size(340, double.PositiveInfinity);
        editor.Measure(available);
        editor.Arrange(new System.Windows.Rect(editor.DesiredSize));
        var collapsedHeight = editor.DesiredSize.Height;
        for (int i = 0; i < flags.Length; i++)
        {
            vm.Params.Single(p => p.Name == flags[i]).Value = "true";
            Check(Visible(fields[i]), "Hidden parameter " + fields[i]);
        }
        Check(!Visible("Weights") && !Visible("WhiteSlot") && Visible("Sigma"),"Advanced defaults");
        editor.UpdateLayout();
        Check(editor.DesiredSize.Height > collapsedHeight, $"Switch expands its parameter rows {collapsedHeight} -> {editor.DesiredSize.Height}");
        vm.Params.Single(p=>p.Name=="Fusion").Value="加权平均";
        vm.Params.Single(p=>p.Name=="LightingMode").Value="标准平场";
        Check(Visible("Weights") && Visible("WhiteSlot") && !Visible("Sigma"),"Advanced editor");
        vm.Params.Single(p=>p.Name=="Fusion").Value="普通平均";
        vm.Params.Single(p=>p.Name=="LightingMode").Value="动态背景";
        Check(!Visible("AlignmentMode") && !Visible("AlignScale"), "Registration initially disabled");
        vm.Params.Single(p=>p.Name=="Align").Value="true";
        Check(Visible("AlignmentMode") && !Visible("AlignScale") && alignmentNode.Value=="原始全图配准",
            "Full registration default");
        vm.Params.Single(p=>p.Name=="AlignmentMode").Value="自动";
        Check(Visible("AlignmentMode") && !Visible("AlignScale") && alignmentNode.Value=="自动" &&
            !Root("Quality").BoolValue, "Automatic registration without optional statistics");
        vm.Params.Single(p=>p.Name=="Align").Value="false";
        Check(!Visible("AlignmentMode") && !Visible("AlignScale"),"Registration disabled");
        vm.Params.Single(p=>p.Name=="Align").Value="true";
        Check(Visible("AlignmentMode") && !Visible("AlignScale") && alignmentNode.Value=="自动","Restore registration choice");
        vm.Params.Single(p=>p.Name=="AlignmentMode").Value="自动适应";
        Check(Visible("MaxRotation") && Visible("MaxScaleChange") && !Visible("SubPixel"),"Geometric controls");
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
            var views=(System.Windows.Controls.Grid)window.FindName("FrameViews");
            void ArrangePair()
            {
                views.Measure(new System.Windows.Size(1200,480));
                views.Arrange(new System.Windows.Rect(0,0,1200,480));
                Check(views.ColumnDefinitions.All(c=>Math.Abs(c.ActualWidth-600)<1),"Equal preview widths");
            }
            ArrangePair();
            var side=views.Children.OfType<AiVisionStudio.Views.ImageView>().Single(view=>view!=preview);
            Check(side.HasImage && System.Windows.Controls.Grid.GetColumn(side)==1 &&
                ((System.Windows.Controls.TextBlock)window.FindName("FrameRightTitle")).Text.Contains("105 × 105"),"Inline resized ROI");
            var roundTrip=ProjectFile.Parse(ProjectFile.Serialize(vm.Programs)).First();
            var roi=ParamBag.FromYaml((YamlNode)roundTrip.Operations.Single().ParametersRaw);
            Check(roi.Bool("FrameROI") && roi.Int("FrameX")==10 && roi.Int("FrameY")==20 &&
                roi.Int("FrameWidth")==105 && roi.Int("FrameHeight")==105,"Frame ROI round trip");
            vm.SetFrameRegion(null);
            window.RefreshPreview();
            Check(!side.HasImage && side.Visibility==System.Windows.Visibility.Collapsed,"Restore single image");
            Check(!Visible("FrameUse"),"Restore full frame");
        }
        finally { window.Close(); }
        vm.Images.Set(1,new Mat(160,160,MatType.CV_8UC1,Scalar.All(82)));
        vm.RunAll();
        var resultWindow=new AiVisionStudio.Views.ParamsWindow(vm);
        try
        {
            resultWindow.RefreshPreview();
            var views=(System.Windows.Controls.Grid)resultWindow.FindName("FrameViews");
            Check(views.Children.OfType<AiVisionStudio.Views.ImageView>().Count(v=>v.HasImage)==2 &&
                ((System.Windows.Controls.TextBlock)resultWindow.FindName("FrameRightTitle")).Text.Contains("合成图"),
                "First frame and output displayed together: "+vm.Status);
        }
        finally { resultWindow.Close(); }
        var program = ProjectFile.Parse(ProjectFile.Serialize(vm.Programs)).First();
        vm.Params.Single(p=>p.Name=="Fusion").Value=ImageFrameMeanOp.ReconstructionMode;
        Check(vm.SelectedOperation.State==OpState.None && vm.SelectedOutputs.Count==0 &&
            vm.GetSelectedPreviewIndex()==0,"Editing fusion invalidates previous result");
        vm.Params.Single(p=>p.Name=="OutputSharpen").Value="true";
        Check(Visible("OutputContrast") && !Visible("OutputGrid"),"Contrast switch");
        vm.Params.Single(p=>p.Name=="OutputContrast").Value="true";
        Check(Visible("OutputClipLimit") && Visible("OutputGrid"),"Motion output contrast");
        vm.Params.Single(p=>p.Name=="RebuildIterations").Value="7";
        Check(Visible("SharpenRadius") && Visible("SharpenAmount") && Visible("SharpenThreshold"),
            "Sharpen settings in motion mode");
        var modified = ParamBag.FromYaml((YamlNode)ProjectFile.Parse(ProjectFile.Serialize(vm.Programs)).First().Operations.Single().ParametersRaw);
        Check(modified.Bool("OutputSharpen") && modified.Int("RebuildIterations")==7 &&
            modified.Bool("OutputContrast") && modified.Int("OutputGrid")==16 && modified.Dbl("OutputClipLimit")==1.8 &&
            modified.Int("SharpenAmount")==135 && modified.Dbl("SharpenRadius")==2.2,"Motion setting round trip");
        vm.AddTool(new ToolNode { Label = ImageFrameMeanOp.ExposureDriver });
        Check(vm.Params.Single(p=>p.Name=="ExposureMode").Value=="自适应高光修复","Adaptive exposure default");
        bool RepairVisible() => vm.ParameterGroups.SelectMany(g=>g.Items).Single(n=>n.Name=="RepairStrength").IsVisible;
        Check(RepairVisible(),"Adaptive settings visible");
        vm.Params.Single(p=>p.Name=="ExposureMode").Value="传统加权";
        Check(!RepairVisible(),"Legacy hides repair settings");
        vm.Params.Single(p=>p.Name=="ExposureMode").Value="自适应高光修复";
        Check(RepairVisible(),"Restore repair settings");
        vm.Params.Single(p=>p.Name=="FrameCount").Value="3";
        Check(vm.Params.Single(p=>p.Name=="IM Out").Value=="3" &&
            vm.Params.Single(p=>p.Name=="IM In3").Value=="2","Independent exposure inputs");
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
            foreach (string driver in ImageFrameMeanOp.Filter.Drivers)
            {
                Check(DriverCatalog.Get(driver) != null, "Missing schema " + driver);
                var options = new YamlMappingNode { {"IM Out","2"} };
                Check(OperatorRegistry.Get(driver).Run(ctx,ParamBag.FromYaml(options)) &&
                    pool.Get(2).Type()==pool.Get(0).Type() && pool.Get(2).Size()==pool.Get(0).Size(),driver);
            }
            var duplicate = Apply(2,"普通平均",("Quality","true"),("Align","true"),("AlignmentMode","自动"));
            Check(ctx.Vars.Get("Warning") is true && ctx.Vars.Get("Message") is string message && message.Contains("重复帧"),"Duplicate warning");
            Check((int)ctx.Vars.Get("DuplicateCount")==1 && Cv2.Norm(duplicate,pool.Get(0),NormTypes.INF)==0 &&
                ctx.Vars.GetDouble("InputSharpness")>0 && ctx.Vars.GetDouble("InputMean")==ctx.Vars.GetDouble("OutputMean"),"Duplicate quality");
            var comparison = new AiVisionStudio.Views.FrameComparisonWindow(pool.Get(0),duplicate,ctx.Vars);
            var before = (AiVisionStudio.Views.ImageView)comparison.FindName("Before");
            var after = (AiVisionStudio.Views.ImageView)comparison.FindName("After");
            before.Measure(new System.Windows.Size(400,300));
            before.Arrange(new System.Windows.Rect(0,0,400,300));
            before.Fit();
            Check(before.Mat.Matrix == after.Mat.Matrix && before.Mat.Matrix.M11 != 1,"Linked comparison");
            after.ActualPixels();
            Check(before.Mat.Matrix == after.Mat.Matrix,"Reverse zoom");
            comparison.Close();
            foreach (int scale in new[]{1,257})
            {
                var type = scale==1 ? MatType.CV_8UC1 : MatType.CV_16UC1;
                var bright = new Mat(450,160,type,Scalar.All(180*scale));
                var dark = new Mat(450,160,type,Scalar.All(30*scale));
                bright.Rectangle(new Rect(80,0,80,450),Scalar.All(255*scale),-1);
                dark.Rectangle(new Rect(80,0,80,450),Scalar.All(50*scale),-1);
                dark.Rectangle(new Rect(108,0,8,450),Scalar.All(20*scale),-1);
                ctx.SetImage(0,bright);
                ctx.SetImage(1,dark);
                Mat Repair(string amount,string preview="false")
                {
                    var options = new YamlMappingNode { {"ExposureMode","自适应高光修复"},
                        {"RepairStrength",amount},{"ShowWeights",preview} };
                    OperatorRegistry.Get(ImageFrameMeanOp.ExposureDriver).Run(ctx,ParamBag.FromYaml(options));
                    return pool.Get(2);
                }
                int Sample(Mat m,int x,int y=384) => scale==1 ? m.At<byte>(y,x) : m.At<ushort>(y,x);
                var restored = Repair("100");
                Check(Sample(restored,79)==180*scale && Sample(restored,111)==120*scale &&
                    Sample(restored,130)>240*scale && Sample(restored,111,383)==Sample(restored,111),
                    "Preserve normal gray and recover clipped barcode across strip boundary");
                var mask = Repair("100","true");
                Check(Sample(mask,30)==0 && Sample(mask,130)>250*scale,"Highlight mask");
                var adaptive = Apply(2,ImageFrameMeanOp.HighlightMode,("Reject","true"));
                Check(Sample(adaptive,111)==120*scale && Sample(adaptive,30)==180*scale,"Frame mean exposure repair");
                var roiMask = Apply(2,ImageFrameMeanOp.HighlightMode,("ShowWeights","true"),("OutputSharpen","true"),
                    ("FrameROI","true"),("FrameX","10"),("FrameY","10"),("FrameWidth","140"),("FrameHeight","400"));
                Check(roiMask.Size()==bright.Size() && Sample(roiMask,130)>250*scale && Sample(roiMask,130,2)==0 &&
                    ctx.Vars.Get("SharpenApplied") is false,"ROI mask excludes outside and skips enhancement");
                Fail(()=>Apply(2,ImageFrameMeanOp.HighlightMode,("HighlightEnd","190")),2);
                Check(Cv2.Norm(Repair("0"),bright,NormTypes.INF)==0,"Zero strength");
                ctx.SetImage(2,new Mat(bright.Size(),type,Scalar.All(0)));
                var reordered = new YamlMappingNode { {"ExposureMode","自适应高光修复"},
                    {"FrameCount","3"},{"IM In","2"},{"IM In2","0"},{"IM In3","1"},{"ReferenceFrame","2"} };
                OperatorRegistry.Get(ImageFrameMeanOp.ExposureDriver).Run(ctx,ParamBag.FromYaml(reordered));
                Check(Sample(pool.Get(3),111)==120*scale && Sample(pool.Get(3),30)==180*scale,
                    "Reference follows input order and ignores unusable frame");
                dark.SetTo(Scalar.All(0));
                Check(Cv2.Norm(Repair("100"),bright,NormTypes.INF)==0,"No usable dark samples");
            }
            int[] pixels = [120,122,255,121,119];
            for (int i=0;i<5;i++) ctx.SetImage(i,new Mat(32,32,MatType.CV_8UC1,Scalar.All(pixels[i])));
            var exposure = ParamBag.FromYaml(new YamlMappingNode { {"FrameCount","5"} });
            OperatorRegistry.Get(ImageFrameMeanOp.ExposureDriver).Run(ctx,exposure);
            using var fused = pool.Get(5).Clone();
            Check(Cv2.Norm(fused,Apply(5,"多曝光融合"),NormTypes.INF)==0,"Standalone exposure matches legacy");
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
            var zoomTexture=new Mat(480,640,MatType.CV_8UC1);
            Cv2.Randu(zoomTexture,0,255);
            Cv2.GaussianBlur(zoomTexture,zoomTexture,new Size(7,7),1.5);
            ctx.SetImage(0,zoomTexture);
            Mat Geometry(string method,string limit="5",string failure="直接报错") =>
                Apply(2,"普通平均",("Align","true"),("AlignmentMode",method),("MaxShift","500"),
                    ("MaxScaleChange",limit),("AlignFailure",failure));
            void Transform(Mat source,double zoom)
            {
                using var matrix=Cv2.GetRotationMatrix2D(new Point2f(source.Width/2,source.Height/2),2,zoom);
                matrix.Set(0,2,matrix.At<double>(0,2)+32);
                var moved=new Mat();
                Cv2.WarpAffine(source,moved,matrix,source.Size());
                ctx.SetImage(1,moved);
            }
            Transform(zoomTexture,1.02);
            foreach(string method in new[]{"自动适应","平移＋旋转＋缩放","透视变换"})
            {
                var corrected=Geometry(method);
                Check(Cv2.Norm(corrected,zoomTexture,NormTypes.L1)/zoomTexture.Total()<2 &&
                    Math.Abs(ctx.Vars.GetDouble("RotationDeg")-2)<.1 && Math.Abs(ctx.Vars.GetDouble("ScaleRatio")-1.02)<.005 &&
                    Math.Abs(ctx.Vars.GetDouble("OffsetX")-32)<.5,method);
            }
            Fail(()=>Geometry("自动适应","1"),2);
            Geometry("自动适应","1","输出较清晰帧");
            Check(ctx.Vars.Get("ValidCount") is 1 && ctx.Vars.Get("Warning") is true &&
                ctx.Vars.Get("FallbackFrame") is 1 or 2,"Geometric fallback");
            Transform(zoomTexture,1);
            Geometry("平移＋旋转");
            if (Environment.GetEnvironmentVariable("FRAME_PAIR_DIR") is string folder)
            {
                var files=System.IO.Directory.GetFiles(folder,"*.bmp").Order().ToArray();
                for(int i=0;i+1<files.Length;i+=2)
                {
                    ctx.SetImage(0,Cv2.ImRead(files[i],ImreadModes.Grayscale));
                    ctx.SetImage(1,Cv2.ImRead(files[i+1],ImreadModes.Grayscale));
                    Geometry("自动适应");
                    Console.WriteLine($"Pair {i/2+1}: scale {ctx.Vars.GetDouble("ScaleRatio"):F5}, residual {ctx.Vars.GetDouble("RegistrationError"):F3}");
                }
                Transform(pool.Get(0),1.02);
                Geometry("自动适应");
                Console.WriteLine($"Simulated zoom: {ctx.Vars.GetDouble("ScaleRatio"):F5}, angle {ctx.Vars.GetDouble("RotationDeg"):F3}, dx {ctx.Vars.GetDouble("OffsetX"):F2}");
            }
            var pattern=new Mat(256,256,MatType.CV_16UC1);
            Cv2.Randu(pattern,1000,65000);
            ctx.SetImage(0,pattern);
            using var shift=Mat.Eye(2,3,MatType.CV_64F).ToMat();
            shift.Set(0,2,2.0);
            var translated=new Mat();
            Cv2.WarpAffine(pattern,translated,shift,pattern.Size());
            ctx.SetImage(1,translated);
            Check(Cv2.Norm(Apply(2,"普通平均",("Align","true"),("AlignmentMode","自动")),pattern,NormTypes.INF)==0,
                "Automatic registration preserves non-overlap and edges");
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
            // Match the camera resolution. Both exposures carry independent noise on a static scene.
            using var texture = new Mat(456,684,MatType.CV_8UC1);
            Cv2.Randu(texture,40,210);
            using var truth = new Mat();
            Cv2.Resize(texture,truth,new Size(5472,3648),0,0,InterpolationFlags.Nearest);
            for (int slot=0;slot<2;slot++)
            {
                var sample = new Mat(truth.Size(),truth.Type());
                Cv2.Randu(sample,0,25);
                Cv2.AddWeighted(truth,1,sample,1,-12,sample);
                ctx.SetImage(slot,sample);
            }
            var full = Apply(2,"普通平均",("Align","true"),("AlignmentMode","自动"),("Quality","true"));
            double ratio = Cv2.Norm(full,truth,NormTypes.L2)/Cv2.Norm(pool.Get(0),truth,NormTypes.L2);
            Check(ratio is > 0.69 and < 0.73 && ctx.Vars.GetDouble("OffsetX")==0 && ctx.Vars.GetDouble("OffsetY")==0,
                $"Static full-resolution noise ratio {ratio}");
            Console.WriteLine($"5472 x 3648 synthetic noise RMS reduction {1-ratio:P1}, {ctx.Vars.GetDouble("ElapsedMs"):F1} ms");
            Console.WriteLine($"Align {ctx.Vars.GetDouble("AlignMs"):F1} ms, fallbacks {ctx.Vars.Get("AlignFallbacks")}, quality {ctx.Vars.GetDouble("QualityMs"):F1} ms");
            var moved = new Mat();
            shift.Set(0,2,2d);
            shift.Set(1,2,-1d);
            Cv2.WarpAffine(pool.Get(1),moved,shift,truth.Size());
            ctx.SetImage(1,moved);
            var registered = Apply(2,"普通平均",("Align","true"),("AlignmentMode","自动"),("Quality","true"));
            double movedRatio = Cv2.Norm(registered,truth,NormTypes.L2)/Cv2.Norm(pool.Get(0),truth,NormTypes.L2);
            Console.WriteLine($"Shift {ctx.Vars.Get("OffsetX")},{ctx.Vars.Get("OffsetY")}, RMS reduction {1-movedRatio:P1}, {ctx.Vars.GetDouble("ElapsedMs"):F1} ms, fallbacks {ctx.Vars.Get("AlignFallbacks")}");
            Check(movedRatio is > 0.69 and < 0.73 && ctx.Vars.GetDouble("OffsetX")==2 && ctx.Vars.GetDouble("OffsetY")==-1,
                "Automatic full-resolution registration");
            // A nearly uniform part on a dark background gives a broad intensity correlation peak.
            var part = new Mat(truth.Size(),truth.Type(),Scalar.All(12));
            Cv2.Rectangle(part,new Rect(790,610,3970,1660),Scalar.All(155),-1);
            foreach (int x in new[] {1500,3290,4130})
                Cv2.Circle(part,new Point(x,1460),x==3290 ? 85 : 240,Scalar.All(30),-1);
            Cv2.GaussianBlur(part,part,new Size(7,7),1.4);
            var next = new Mat();
            part.ConvertTo(next,part.Type(),1,2);
            ctx.SetImage(0,part);
            ctx.SetImage(1,next);
            Mat PartMean() => Apply(2,"普通平均",("Align","true"),("AlignmentMode","自动"),
                ("FrameROI","true"),("FrameUse","仅图像配准"),("FrameX","556"),("FrameY","347"),
                ("FrameWidth","4500"),("FrameHeight","2300"),("MinResponse","0.2"),("MaxShift","3"));
            var still = PartMean();
            Check(still.At<byte>(1500,2500)==156 && ctx.Vars.GetDouble("OffsetX")==0 &&
                ctx.Vars.GetDouble("OffsetY")==0, $"Stationary low-texture part {ctx.Vars.Get("OffsetX")}, {ctx.Vars.Get("OffsetY")}");
            using var sensorNoise = new Mat(part.Size(),part.Type());
            Cv2.Randu(sensorNoise,0,5);
            Cv2.AddWeighted(part,1,sensorNoise,1,-2,next);
            PartMean();
            Check(ctx.Vars.GetDouble("AlignResponse")>=0.2,"Noisy low-texture part");
            Cv2.WarpAffine(part,next,shift,part.Size());
            Check(Cv2.Norm(PartMean(),part,NormTypes.INF)==0 && ctx.Vars.GetDouble("OffsetX")==2 &&
                ctx.Vars.GetDouble("OffsetY")==-1, "Translated low-texture part");
            shift.Set(0,2,8d);
            Cv2.WarpAffine(part,next,shift,part.Size());
            Fail(()=>PartMean(),2);
            next.SetTo(Scalar.All(30));
            Fail(()=>PartMean(),2);
            Console.WriteLine("4500 x 2300 ROI: stationary, shifted, excessive motion and blank frame checks passed.");
            shift.Set(0,2,84.5);
            shift.Set(1,2,0.0);
            Cv2.WarpAffine(part,next,shift,part.Size());
            Fail(()=>Apply(2,ImageFrameMeanOp.ReconstructionMode),2);
            var conveyor = Apply(2,ImageFrameMeanOp.ReconstructionMode,("FrameROI","true"),
                ("FrameX","672"),("FrameY","545"),("FrameWidth","4217"),("FrameHeight","1861"));
            Console.WriteLine($"Conveyor: {conveyor.Size()}, dx={ctx.Vars.Get("OffsetX")}, dy={ctx.Vars.Get("OffsetY")}, {ctx.Vars.GetDouble("ElapsedMs"):F1} ms");
            Check(conveyor.Width==8434 && conveyor.Height==3722 && Math.Abs(ctx.Vars.GetDouble("OffsetX")-84.5)<0.12 &&
                Math.Abs(ctx.Vars.GetDouble("OffsetY"))<0.1, "Large conveyor displacement");
            foreach (var type in new[]{MatType.CV_8UC1,MatType.CV_16UC1})
            {
                using var high = new Mat(480,640,type);
                Cv2.Randu(high,0,type==MatType.CV_8UC1 ? 255 : 65535);
                Cv2.GaussianBlur(high,high,new Size(7,7),1.25);
                var reconstructionBox=new Rect(64,52,160,128);
                using var target = new Mat(high,new Rect(128,104,320,256));
                int index=0;
                foreach (var (x,y) in new[]{(0,0),(37,0),(70,1),(107,1)})
                {
                    using var shifted=new Mat();
                    shift.Set(0,2,(double)x);
                    shift.Set(1,2,(double)y);
                    Cv2.WarpAffine(high,shifted,shift,high.Size());
                    var exposureFrame=new Mat();
                    Cv2.Resize(shifted,exposureFrame,new Size(320,240),0,0,InterpolationFlags.Area);
                    ctx.SetImage(index++,exposureFrame);
                }
                Mat Rebuild(int n) => Apply(n,ImageFrameMeanOp.ReconstructionMode,("FrameROI","true"),
                    ("FrameX","64"),("FrameY","52"),("FrameWidth","160"),("FrameHeight","128"));
                using var source = new Mat(pool.Get(0),reconstructionBox);
                using var enlarged = new Mat();
                Cv2.Resize(source,enlarged,target.Size(),0,0,InterpolationFlags.Cubic);
                var output = Rebuild(4);
                Check(output.Size()==target.Size() && output.Type()==type,"2x cropped reconstruction");
                var difference=Cv2.Norm(target,output,NormTypes.L2)/Cv2.Norm(target,enlarged,NormTypes.L2);
                Console.WriteLine($"4-frame reconstruction error relative to bicubic {type}: {difference:F3}");
                Check(difference<1,"Reconstruction must improve on single-frame interpolation");
                var compare = new AiVisionStudio.Views.FrameComparisonWindow(pool.Get(0),output,ctx.Vars);
                compare.Close();
                var pair=Rebuild(2);
                double pairError=Cv2.Norm(target,pair,NormTypes.L2)/Cv2.Norm(target,enlarged,NormTypes.L2);
                Console.WriteLine($"2-frame reconstruction error relative to bicubic {type}: {pairError:F3}");
                Check(pairError<1 && ctx.Vars.Get("SamplingAxes") is "仅 X","Two moving frames");
                using var standard=pair.Clone();
                var tuned=Apply(2,ImageFrameMeanOp.ReconstructionMode,("FrameROI","true"),
                    ("FrameX","64"),("FrameY","52"),("FrameWidth","160"),("FrameHeight","128"),
                    ("TrackScore","0.70"),("RebuildIterations","2"));
                Check(Cv2.Norm(standard,tuned,NormTypes.INF)>0,"Reconstruction iteration control");
                ctx.SetImage(1,pool.Get(0).Clone());
                Fail(()=>Rebuild(2),2);
                Check(Cv2.Norm(Apply(2,"普通平均",("OutputSharpen","true"),("SharpenAmount","0")),pool.Get(0),NormTypes.INF)==0,
                    "Zero strength preserves original");
                var sharpened=Apply(2,"普通平均",("OutputSharpen","true"));
                Check(sharpened.Type()==type && Cv2.Norm(sharpened,pool.Get(0),NormTypes.INF)>0,"Sharpen output");
                using var expected=new Mat();
                using var clahe=Cv2.CreateCLAHE(1.8,new Size(16,16));
                clahe.Apply(sharpened,expected);
                var enhanced=Apply(2,"普通平均",("OutputSharpen","true"),("OutputContrast","true"));
                Check(Cv2.Norm(expected,enhanced,NormTypes.INF)==0,"CLAHE after sharpening");
                Check(Cv2.Norm(Apply(2,"普通平均",("OutputContrast","true")),pool.Get(0),NormTypes.INF)==0,
                    "Disabled enhancement ignores nested contrast");
                Check(Cv2.Norm(pool.Get(0),pool.Get(1),NormTypes.INF)==0,"Sharpen preserves input slots");
            }
            Console.WriteLine("Two-frame rounding, quality and morphology across tile seams passed.");
            Console.WriteLine("Fusion, rejection, registration, lighting, quality and 2..31 frame reference tests passed.");
            Console.WriteLine("Frame mean: editor, round trip, single output, all eight combinations, ROI and input preservation passed.");
        }
        finally { ctx.DisposeResources(); }
    }
}

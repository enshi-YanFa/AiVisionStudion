using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Services;
using AiVisionStudio.Views;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

internal static class GuideTests
{
    static void Require(bool ok,string why)
    {
        if(!ok) throw new InvalidOperationException(why);
    }
    static Mat Image(BoardCapturePlan plan, int index, int pitch)
    {
        var mat = new Mat(plan.Height,plan.Width,MatType.CV_8UC3,Scalar.All(224));
        var center=plan.Target(index);
        var pattern=plan.Pattern;
        for(int r=0;r<pattern.Rows;r++)
        for(int c=0;c<pattern.Columns;c++)
        {
            double x=center.X+(c-(pattern.Columns-1)*.5)*pitch;
            double y=center.Y+(r-(pattern.Rows-1)*.5)*pitch;
            Cv2.Circle(mat,new OpenCvSharp.Point((int)Math.Round(x*16),(int)Math.Round(y*16)),pitch*4,
                Scalar.All(30),-1,LineTypes.AntiAlias,4);
        }
        return mat;
    }

    static void Group(string path,BoardCapturePlan plan,int pitch)
    {
        for(int i=0;i<plan.Count;i++)
        {
            using var mat=Image(plan,i,pitch);
            var points=plan.Pattern.Detect(mat,default);
            if(i==0 && !plan.Single)
            {
                plan.Guidance(points,1,out bool ready);
                Require(!ready,"wrong location accepted");
            }
            plan.Save(path,i,mat,points,false);
            using var saved=Cv2.ImRead(Path.Combine(path,plan.Name(i)),ImreadModes.Unchanged);
            Require(Cv2.Norm(mat,saved)==0,"image pixels changed");
            var restored=BoardCapturePlan.Read(path);
            Require(restored==plan && restored.Saved(path).Count(x=>x)==i+1,"resume");
            if(i==0)
            {
                plan.Save(path,i,mat,points,true);
                Require(Directory.GetFiles(Path.Combine(path,"重拍前")).Length==1,"retake");
            }
        }
        var file=Path.Combine(path,"test.escal");
        Console.WriteLine(BoardGuideWindow.Generate(plan,path,file,0,default));
        var data=LengthCalibration.Load(file);
        Require(data.LiftMm==plan.Elevation?.LiftMm && data.ThicknessMm==plan.Elevation?.ThicknessMm,
            "capture and exported elevation mismatch");
        Require(data.Field.PhotoCount==plan.Count && data.Field.RegionMaxMm<.05,"fit");
        Require(Math.Abs(data.Scale*pitch-plan.Pattern.Spacing)<.003,"scale");
        Console.WriteLine($"PASS {plan.Across}x{plan.Down}, {plan.Count} lossless frames, archive, manifest, fit");
    }
    internal static void Run(string directory)
    {
        Require(!Directory.Exists(directory),"Use a new directory");
        var plan=new BoardCapturePlan(new DotPattern(7,7,2.5,1.25,false),5,5,.12,"离线原图",1000,900,(int)MatType.CV_8UC3);
        Group(Path.Combine(directory,"25"),plan,24);
        var raised=plan with { Across=3, Down=3, Elevation=new BoardElevation(10.5,1.25) };
        Group(Path.Combine(directory,"raised"),raised,26);
        var big=plan with { Across=1, Down=1, Pattern=new DotPattern(11,9,5,2.5,false) };
        Group(Path.Combine(directory,"single"),big,86);
        using(var small=Image(plan,12,24))
        {
            var points=plan.Pattern.Detect(small,default);
            (plan with {Across=1,Down=1}).Guidance(points,0,out var ok);
            Require(!ok,"small grid treated as full field");
        }
        var custom=plan with { Across=6,Down=4 };
        Require(custom.Count==24 && custom.Target(23).X>850 && custom.Target(23).Y>750,"custom");
        Exception problem=null;
        var thread=new Thread(() =>
        {
            try { LayoutAndPreview(directory); }
            catch(Exception e) { problem=e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();thread.Join();
        if(problem!=null) throw new Exception("WPF",problem);
    }
    private static void HeightProfile(MainViewModel vm,string dir)
    {
        var oldPath=Path.Combine(dir,"25","test.escal");
        var raisedPath=Path.Combine(dir,"raised","test.escal");
        var original=File.ReadAllBytes(oldPath);
        var window=new HeightCalibrationWindow(vm,ParamBag.FromYaml(new YamlMappingNode()));
        try
        {
            var panel=(FrameworkElement)window.Content;
            var size=new System.Windows.Size(1040,710);
            void Layout()
            {
                panel.Measure(size);
                panel.Arrange(new System.Windows.Rect(size));
                panel.UpdateLayout();
            }
            Layout();
            Require(window.Layers.ActualWidth>0 && window.Thickness.ActualHeight>0 && window.Lift.ActualHeight>0,
                "height controls not laid out");
            window.AddFiles(new[]{oldPath});
            window.Layers.SelectedIndex=0;
            Require(!window.ExportButton.IsEnabled,"one layer must not enable export");
            window.Thickness.Text="1.25";
            window.Lift.Text="0.5";
            window.ApplySelected();
            window.AddFiles(new[]{raisedPath});
            window.Probe.Text="6.75";
            Layout();
            Require(window.Layers.Items.Count==2 && window.ExportButton.IsEnabled,
                "height layers not ready: "+window.Summary.Text);
            Require(window.ProbeResult.Text.Contains("插值"),"height preview");
            var preview=new RenderTargetBitmap(1040,710,96,96,PixelFormats.Pbgra32);
            var backdrop=new DrawingVisual();
            using (var dc=backdrop.RenderOpen()) dc.DrawRectangle(window.Background,null,new System.Windows.Rect(size));
            preview.Render(backdrop);
            preview.Render(panel);
            var png=new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(preview));
            using (var view=File.Create(Path.Combine(dir,"heights.png"))) png.Save(view);
            var path=Path.Combine(dir,"多高度.escal");
            window.SaveProfile(path);
            var profile=HeightCalibration.Load(path);
            Require(profile.Layers.Length==2 && profile.MinHeightMm==1.75 && profile.MaxHeightMm==11.75,
                "height range after reopening");
            var middle=profile.At(6.75,out var low,out var high);
            Require(low.LiftMm==.5 && low.ThicknessMm==1.25 && high.LiftMm==10.5 && high.ThicknessMm==1.25 &&
                middle.Field!=null && middle.Scale<low.Calibration.Scale && middle.Scale>high.Calibration.Scale,
                "height inputs or field interpolation");
            Require(original.SequenceEqual(File.ReadAllBytes(oldPath)),"legacy layer overwritten");
            Console.WriteLine("PASS: WPF height editor, legacy + recorded field layers, export and interpolation");
        }
        // A dirty list prompts on Close. If setup failed, let the test STA exit instead.
        finally { if(window.ExportedFile!=null) window.Close(); }
    }
    private static void LayoutAndPreview(string dir)
    {
        var app=new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
        foreach(string item in new[]{"Themes/Navy.xaml","Views/ToolEditorResources.xaml"})
            app.Resources.MergedDictionaries.Add(new ResourceDictionary {
                Source=new Uri("/AiVisionStudio;component/"+item,UriKind.Relative) });
        var vm=new MainViewModel(dir);
        vm.NewProject();
        vm.AddTool(new AiVisionStudio.Models.ToolNode { Label="2D Calib Trans" });
        var parameters=new ParamsWindow(vm);
        Require(parameters.BoardGuideButton.Visibility==Visibility.Visible,"guide entry");
        Require(parameters.HeightGuideButton.Visibility==Visibility.Visible,"height guide entry");
        Require(parameters.DistanceGuideButton.Visibility==Visibility.Visible,"generator distance entry");
        foreach(bool single in new[]{true,false})
        {
            var input=single?Path.Combine(dir,"single","P001.png"):Path.Combine(dir,"25");
            var output=Path.Combine(dir,single?"single":"25","test.escal");
            ParamsWindow.ApplyGuideResult(vm,single,input,output);
            var bag=ParamBag.FromYaml((YamlNode)vm.SelectedOperation.ParametersRaw);
            Require(bag.Bool("Full Field") && bag.Bool("Single Board")==single &&
                bag.Str("Export File")==output && bag.Str(single?"File":"Field Directory")==input,"guide settings");
        }
        void Set(string key,string value) => vm.AllParameterNodes.First(n=>n.Name==key).Value=value;
        Set("Record Height","true");
        Set("Board Thickness","1.25");
        Set("Board Lift","0.5");
        Require(vm.ApplyParameters(),"height parameter editing");
        var config=ParamBag.FromYaml((YamlNode)vm.SelectedOperation.ParametersRaw);
        Require(BoardElevation.Read(config)==new BoardElevation(.5,1.25),"guide height configuration");
        parameters.Close();
        HeightProfile(vm,dir);
        var window=new BoardGuideWindow(vm,config);
        var panel=(FrameworkElement)window.Content;
        var size=new System.Windows.Size(1080,730);
        panel.Measure(size);
        panel.Arrange(new System.Windows.Rect(size));
        panel.UpdateLayout();
        Require(window.Positions.Children.Count==25 && !window.CalibrateButton.IsEnabled,"initial");
        window.Mode.SelectedIndex=2;
        Require(window.Positions.Children.Count==1,"single mode");
        window.Mode.SelectedIndex=3;
        window.Rows.SelectedItem=4;window.Cols.SelectedItem=6;
        Require(window.Positions.Children.Count==24,"custom grid");
        window.Mode.SelectedIndex=0;
        window.NewGroup(dir);
        var file=Path.Combine(dir,"25","P001.png");
        var cts=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int frames=0;
        async Task Preview()
        {
            await vm.PreviewBoardAsync(new DeviceProfile { Name="Test",Protocol="图像文件",File=file,Enabled=true },
                async (mat,token) =>
                {
                    await window.ShowFrame(mat,token,true);
                    if(++frames==2) cts.Cancel();
                },cts.Token);
        }
        var sync=new DispatcherSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(sync);
        void Pump(Task task)
        {
            var loop=new DispatcherFrame();
            task.ContinueWith(_=>window.Dispatcher.InvokeAsync(()=>loop.Continue=false));
            Dispatcher.PushFrame(loop);
            task.GetAwaiter().GetResult();
        }
        var original=Path.Combine(dir,"25","P013.png");
        var lifted=Path.Combine(dir,"raised","P005.png");
        var distanceFile=Path.Combine(dir,"反算物距.escal");
        void TestDistance(bool applyMode)
        {
            var editor=new DistanceWindow(vm);
            try
            {
                Require(!editor.FirstButton.IsEnabled && !editor.UseButton.IsEnabled,"initial distance controls");
                editor.Lift.Text="10";
                Require(editor.FirstButton.IsEnabled && !editor.SecondButton.IsEnabled,"distance first shot");
                var empty=Path.Combine(dir,"blank.png");
                using(var blank=new Mat(900,1000,MatType.CV_8UC3,Scalar.White)) Cv2.ImWrite(empty,blank);
                Pump(editor.AcquireAsync(true,empty,null));
                Require(editor.FirstImage.Source!=null && !editor.SecondButton.IsEnabled,"unrecognized frame preview");
                Pump(editor.AcquireAsync(true,null,new DeviceProfile { Name="Test",Protocol="图像文件",File=original,Enabled=true }));
                Require(vm.CanEdit,"manual camera release");
                Require(editor.SecondButton.IsEnabled && editor.FirstImage.Source!=null,"distance detection: "+editor.Status.Text);
                Pump(editor.AcquireAsync(false,original,null));
                Require(!editor.UseButton.IsEnabled && editor.Result==null,"identical images");
                Pump(editor.AcquireAsync(false,lifted,null));
                Require(editor.UseButton.IsEnabled && Math.Abs(editor.Result.DistanceMm-130)<1,"distance: "+editor.Status.Text);
                editor.Lift.Text="0";
                Require(editor.Result==null && !editor.UseButton.IsEnabled,"stale distance");
                editor.Lift.Text="10";
                Require(editor.UseButton.IsEnabled,"lift edit");
                Pump(editor.AcquireAsync(false,empty,null));
                Require(editor.SecondImage.Source!=null && !editor.UseButton.IsEnabled && editor.Result==null,
                    "failed retake must invalidate previous result");
                Pump(editor.AcquireAsync(false,lifted,null));
                Require(editor.UseButton.IsEnabled,"recovered retake");
                var view=(FrameworkElement)editor.Content;
                var available=new System.Windows.Size(940,650);
                view.Measure(available);
                view.Arrange(new System.Windows.Rect(available));
                view.UpdateLayout();
                Require(editor.FirstImage.ActualHeight>120 && editor.SecondImage.ActualHeight>120,"preview size");
                var bitmap=new RenderTargetBitmap(940,650,96,96,PixelFormats.Pbgra32);
                bitmap.Render(view);
                var encoder=new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using(var output=File.Create(Path.Combine(dir,$"distance-{applyMode}.png"))) encoder.Save(output);
                editor.ApplyResult();
                var settings=ParamBag.FromYaml((YamlNode)vm.SelectedOperation.ParametersRaw);
                var distance=LengthCalibration.Number(settings,"Effective Distance",0);
                Require(Math.Abs(distance-editor.Result.DistanceMm)<.001,"distance parameter precision");
                if (applyMode)
                    Require(settings.Bool("Height Compensation") && settings.Str("Height Method")=="单层有效物距估算",
                        "select single-plane estimate");
                else
                {
                    var folder=Path.Combine(dir,"25");
                    BoardGuideWindow.Generate(BoardCapturePlan.Read(folder),folder,distanceFile,0,default,distance);
                    Require(LengthCalibration.Load(distanceFile).EffectiveDistanceMm==distance,"distance export");
                }
                Pump(editor.AcquireAsync(true,original,null));
                Require(editor.Result==null && editor.SecondImage.Source==null,"retake invalidation");
                Console.WriteLine($"PASS WPF distance (apply={applyMode}), export / writeback {distance:F4} mm");
            }
            finally { editor.Close(); }
        }
        TestDistance(false);
        Pump(Preview());
        Require(frames==2 && vm.CanEdit && window.Advice.Text.Contains("已定位"),"preview and stop");
        for(int i=1;i<=25;i++)
        {
            if(i>1)
            {
                using var mat=Cv2.ImRead(Path.Combine(dir,"25",$"P{i:D3}.png"),ImreadModes.Unchanged);
                Pump(window.ShowFrame(mat,default,false));
            }
            Require(window.ShootButton.IsEnabled && window.TargetText.Text.Contains($"{i:D2}"),"next position "+i);
            if(i==13) Render();
            Pump(window.SaveFrameAsync());
            Require(window.Progress.Text.Contains($" {i} /") && window.CalibrateButton.IsEnabled==(i==25),"capture state "+i);
        }
        Require(BoardCapturePlan.Read(window.InputPath).Elevation==new BoardElevation(.5,1.25),
            "WPF guide did not persist configured lift and thickness");
        Console.WriteLine("PASS: WPF all 25 frames saved and advanced, calibration enabled only at 25/25");
        void Render()
        {
        panel.Measure(size);panel.Arrange(new System.Windows.Rect(size));panel.UpdateLayout();
        var bitmap=new RenderTargetBitmap(1080,730,96,96,PixelFormats.Pbgra32);
        bitmap.Render(panel);
        var encoder=new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using(var output=File.Create(Path.Combine(dir,"guide.png"))) encoder.Save(output);
        }
        window.Close();
        vm.AddTool(new AiVisionStudio.Models.ToolNode { Label="2D Unit Conversion" });
        var apply=new ParamsWindow(vm);
        Require(apply.DistanceGuideButton.Visibility==Visibility.Visible,"application distance entry");
        bool Shown(string key)=>vm.AllParameterNodes.Single(n=>n.Name==key).IsVisible;
        Require(!Shown("Board Height") && !Shown("Product Height"),"inactive height inputs");
        Set("Field Action","输出校正图");
        Set("File",distanceFile);
        TestDistance(true);
        Set("Height Method","多高度实拍");
        Set("Height Compensation","true");
        Require(Shown("Product Height") && !Shown("Board Height") &&
            vm.AllParameterNodes.Single(n=>n.Name=="Product Height").CanBind,"dynamic product height");
        Set("Height Method","单层有效物距估算");
        Require(Shown("Effective Distance") && Shown("Board Height") && !Shown("Scale Rate"),"distance inputs");
        Set("Board Height","1.25");
        Set("Product Height","4.13");
        Set("Effective Distance","300");
        Require(vm.ApplyParameters(),"estimated conversion editing");
        Set("Height Method","单层实测变化率");
        Set("Scale Rate","-0.251");
        Require(vm.ApplyParameters() && Shown("Scale Rate") && !Shown("Effective Distance"),"signed rate editing");
        Set("Field Action","校正图长度换算");
        Require(!Shown("Height Compensation") && !Shown("Board Height") && !Shown("Product Height"),"inherit applied height");
        apply.Close();
        Console.WriteLine("PASS WPF height mode switching, active fields and product binding");
        vm.Dispose();
        cts.Dispose();
        Console.WriteLine("PASS WPF layout, switching, simulated preview, detection and stop");
    }
}

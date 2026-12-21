using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AiVisionStudio.Algorithm;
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
        var data=AiVisionStudio.Algorithm.Impl.LengthCalibration.Load(file);
        Require(data.Field.PhotoCount==plan.Count && data.Field.RegionMaxMm<.05,"fit");
        Require(Math.Abs(data.Scale*pitch-plan.Pattern.Spacing)<.003,"scale");
        Console.WriteLine($"PASS {plan.Across}x{plan.Down}, {plan.Count} lossless frames, archive, manifest, fit");
    }
    internal static void Run(string directory)
    {
        Require(!Directory.Exists(directory),"Use a new directory");
        var plan=new BoardCapturePlan(new DotPattern(7,7,2.5,1.25,false),5,5,.12,"离线原图",1000,900,(int)MatType.CV_8UC3);
        Group(Path.Combine(directory,"25"),plan,24);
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
        foreach(bool single in new[]{true,false})
        {
            var input=single?Path.Combine(dir,"single","P001.png"):Path.Combine(dir,"25");
            var output=Path.Combine(dir,single?"single":"25","test.escal");
            ParamsWindow.ApplyGuideResult(vm,single,input,output);
            var bag=ParamBag.FromYaml((YamlNode)vm.SelectedOperation.ParametersRaw);
            Require(bag.Bool("Full Field") && bag.Bool("Single Board")==single &&
                bag.Str("Export File")==output && bag.Str(single?"File":"Field Directory")==input,"guide settings");
        }
        parameters.Close();
        var window=new BoardGuideWindow(vm,ParamBag.FromYaml(new YamlMappingNode()));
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
        vm.Dispose();
        cts.Dispose();
        Console.WriteLine("PASS WPF layout, switching, simulated preview, detection and stop");
    }
}

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;
using Window = System.Windows.Window;
using Path = System.IO.Path;
using Button = System.Windows.Controls.Button;

namespace AiVisionStudio.Views;

public partial class ParamsWindow
{
    private ParamBag GuideConfig()
    {
        Keyboard.ClearFocus();
        if (!_vm.CanEdit || _vm.IsMultiShotProject || _vm.IsExecutionPaused || !_vm.ApplyParameters())
            throw new InvalidOperationException("请在流程空闲时检查标定参数后再拍摄。");
        var config = ParamBag.FromYaml((YamlNode)_vm.SelectedOperation.ParametersRaw);
        if (config.Bindings.Count != 0 || config.Globals.Count != 0)
            throw new InvalidOperationException("引导拍摄使用固定的标定板规格，请先解除动态参数绑定。");
        return config;
    }

    private void OnHeightGuide(object sender, RoutedEventArgs e)
    {
        try
        {
            var window = new HeightCalibrationWindow(_vm,GuideConfig()) { Owner=this };
            window.ShowDialog();
            if (window.ExportedFile == null) return;
            TestStatus.Text = "多高度标定已导出，请在应用控件加载";
            TestStatus.ToolTip = window.ExportedFile;
        }
        catch (Exception ex) { MessageBox.Show(this,ex.Message,"多高度标定",MessageBoxButton.OK,MessageBoxImage.Warning); }
    }

    private void OnBoardGuide(object sender, RoutedEventArgs e)
    {
        try
        {
            var config = GuideConfig();
            var guide = new BoardGuideWindow(_vm, config) { Owner = this };
            guide.ShowDialog();
            if (guide.ExportedFile == null) return;
            ApplyGuideResult(_vm,guide.Single,guide.InputPath,guide.ExportedFile);
            TestStatus.Text = "标定已导出，请保存工程";
            TestStatus.ToolTip = guide.ExportedFile;
        }
        catch(Exception ex) { MessageBox.Show(this,ex.Message,"引导拍摄",MessageBoxButton.OK,MessageBoxImage.Warning); }
    }

    internal static void ApplyGuideResult(MainViewModel vm,bool single,string path,string file)
    {
        void Set(string key, string value) => vm.AllParameterNodes.First(n => n.Name==key).Value = value;
        Set("Full Field","true");
        Set("Single Board",single ? "true" : "false");
        Set(single ? "File" : "Field Directory", path);
        Set("Export File",file);
        if (!vm.ApplyParameters()) throw new InvalidOperationException("文件已导出，工程参数未应用，请检查输入。");
    }
}

public partial class BoardGuideWindow : Window
{
    private readonly MainViewModel vm;
    private readonly DotPattern pattern;
    private readonly double limit;
    private readonly double distance;
    private readonly BoardElevation elevation;
    private string folder;
    private BoardCapturePlan locked;
    private int active;
    private bool[] saved = [];
    private bool initialized, busy, closing, ready;
    private CancellationTokenSource stream, calibration;
    private Task previewTask;
    private Mat raw;
    private Point2d[] detected = [];
    private string frameError;
    private const string Offline = "离线原图";
    internal string ExportedFile { get; private set; }
    internal bool Single => locked?.Single == true;
    internal string InputPath => Single ? Path.Combine(folder,locked.Name(0)) : folder;

    internal BoardGuideWindow(MainViewModel owner, ParamBag config, BoardElevation layer = null)
    {
        vm = owner;
        pattern = DotPattern.Read(config);
        limit = LengthCalibration.Number(config,"Max Error mm",0);
        distance = layer == null ? LengthCalibration.Number(config,"Effective Distance",0) : 0;
        elevation = layer?.Check() ?? BoardElevation.Read(config);
        InitializeComponent();
        WindowScreenBehavior.Attach(this);
        if (elevation != null)
            Title = $"引导拍摄 · 图案面 {elevation.HeightMm:G} mm（垫高 {elevation.LiftMm:G} + 板厚 {elevation.ThicknessMm:G}）";
        Spec.Text = $"对称圆点板  {pattern.Columns} × {pattern.Rows} 点\n圆心距 {pattern.Spacing:G} mm   直径 {pattern.Diameter:G} mm";
        Rows.ItemsSource = Cols.ItemsSource = Enumerable.Range(3,13).ToArray();
        Rows.SelectedIndex = Cols.SelectedIndex = 2;
        Mode.SelectedIndex = config.Bool("Full Field") && config.Bool("Single Board") ? 2 : 0;
        foreach(var d in vm.ReadDevices().Where(d => d.Enabled && (d.IsAreaCamera ||
            d.Protocol is "USB / DirectShow" or "SDK 适配器" && d.Category=="相机")))
            Sources.Items.Add(new ComboBoxItem { Content=d.Name+" · "+d.Protocol, Tag=d });
        Sources.Items.Add(new ComboBoxItem { Content=Offline, Tag=new DeviceProfile { Name=Offline, Id=Offline } });
        Sources.SelectedIndex=0;
        initialized=true;
        ResetPlan();
        Status.Text = "新建拍摄组后开启预览。可按空格保存当前原图。";
        PreviewKeyDown += (_,e) =>
        {
            if (e.Key == Key.Space && !e.IsRepeat && ShootButton.IsEnabled && Keyboard.FocusedElement is not ComboBox)
            { e.Handled=true; Shoot(this,e); }
            if (e.Key == Key.Escape) { e.Handled=true; Close(); }
        };
        Closing += (_,e) =>
        {
            if (stream!=null || busy)
            {
                e.Cancel=true;
                closing=true;
                stream?.Cancel();
                calibration?.Cancel();
                Status.Text="正在安全结束当前操作…";
            }
        };
        Closed += (_,_) => { raw?.Dispose(); raw=null; };
    }

    private DeviceProfile Camera => (DeviceProfile)((ComboBoxItem)Sources.SelectedItem).Tag;
    internal static string SourceId(DeviceProfile d) => d.Id==Offline ? Offline :
        $"{d.Protocol}|{d.Id}|{d.SerialNumber}|{d.CameraIndex}";
    private BoardCapturePlan Plan
    {
        get
        {
            if (locked!=null) return locked;
            int n = Mode.SelectedIndex switch { 0=>5, 1=>3, 2=>1, _=>0 };
            return new(pattern,n==0?(int)Cols.SelectedItem:n,n==0?(int)Rows.SelectedItem:n,Inset.Value/100,
                SourceId(Camera),raw?.Width??1000,raw?.Height??1000,raw==null?0:(int)raw.Type()) { Elevation = elevation };
        }
    }

    private void PlanChanged(object sender,RoutedEventArgs e)
    {
        if (initialized && locked==null) ResetPlan();
    }
    private void SourceChanged(object sender,SelectionChangedEventArgs e)
    {
        if (!initialized) return;
        ClearFrame();
        ResetPlan();
    }
    private void ClearFrame()
    {
        raw?.Dispose(); raw=null;
        detected=[]; frameError=null; FrameView.Source=null;
        FrameInfo.Text="等待原图";
    }

    private void ResetPlan()
    {
        var plan = Plan;
        saved = locked==null ? new bool[plan.Count] : plan.Saved(folder);
        active=Array.IndexOf(saved,false);
        Custom.Visibility=Mode.SelectedIndex==3?Visibility.Visible:Visibility.Collapsed;
        InsetControls.Visibility=plan.Single?Visibility.Collapsed:Visibility.Visible;
        MarginLabel.Text=$"{Inset.Value:0.#}%";
        Positions.Children.Clear();
        Positions.Columns=plan.Across; Positions.Rows=plan.Down;
        for(int i=0;i<plan.Count;i++)
        {
            var b = new Button { Content=(i+1).ToString("D2"), Tag=i, Margin=new Thickness(2),
                Height=34,MinWidth=32,Foreground=Brushes.White, Style=(Style)FindResource("Action") };
            b.Click += (_,_) => { active=(int)b.Tag; Refresh(); };
            Positions.Children.Add(b);
        }
        FolderText.Text=folder??"尚未选择保存位置";
        FolderText.ToolTip=folder;
        Refresh();
    }

    private void Refresh()
    {
        var plan=Plan;
        bool live=stream!=null;
        bool offline=Camera.Id==Offline;
        Settings.IsEnabled=!busy && locked==null;
        Sources.IsEnabled=!busy && !live && locked==null;
        FolderButton.IsEnabled=ContinueButton.IsEnabled=!live && !busy;
        StreamButton.IsEnabled=!busy && !offline && (live || active>=0);
        StreamButton.Content=live?"停止预览":"启动预览";
        ImportButton.IsEnabled=!live && !busy && offline && active>=0;
        Progress.Text=$"已保存  {saved.Count(x=>x)} / {plan.Count}";
        Positions.IsEnabled=!busy;
        for(int i=0;i<plan.Count;i++)
        {
            var button=(Button)Positions.Children[i];
            button.Background=i==active?Brushes.DodgerBlue:saved[i]?Brushes.SeaGreen:(Brush)FindResource("AccentSoft");
            button.ToolTip=saved[i]?"点击重拍 "+plan.Name(i):"拍摄 "+plan.Name(i);
        }
        ready=false;
        if (active<0)
        {
            TargetText.Text=ExportedFile==null?"拍摄完成 · 可以一键标定":"标定文件已生成";
            Advice.Text=ExportedFile==null?"如需重拍，请点击对应位置。":"关闭引导后请保存工程。请另用标准件复核精度。";
        }
        else
        {
            var target=plan.Target(active);
            TargetText.Text=plan.Single?"大板单张 · 圆点覆盖九区":
                $"第 {active+1:D2} 位   第 {active/plan.Across+1} 行，第 {active%plan.Across+1} 列"+
                (raw==null?"":$"    目标 ({target.X:F0}, {target.Y:F0})");
            if (raw==null) Advice.Text=offline?"打开一张未经缩放的标定板原图。":"启动预览后，将圆点阵列的中心移向蓝色十字。";
            else if (locked!=null && (raw.Width!=plan.Width || raw.Height!=plan.Height || (int)raw.Type()!=plan.Type))
                Advice.Text="分辨率或图像格式已改变，请恢复后再拍。";
            else Advice.Text=frameError ?? plan.Guidance(detected,active,out ready);
        }
        Advice.Foreground=ready?Brushes.LightGreen:(Brush)FindResource("TextDim");
        ShootButton.IsEnabled=ready && !busy && folder!=null && (offline || live);
        ShootButton.Content=active>=0 && saved[active]?"重拍并保存  空格":"拍摄并保存  空格";
        CalibrateButton.IsEnabled=!busy && saved.All(x=>x);
        DrawGuide(plan);
    }

    private void DrawGuide(BoardCapturePlan plan)
    {
        Marks.Children.Clear();
        double s = 1000d/Math.Max(plan.Width,plan.Height);
        Viewport.Width=plan.Width*s; Viewport.Height=plan.Height*s;
        void Line(double x1,double y1,double x2,double y2,Brush color,double thickness=2)
        {
            Marks.Children.Add(new System.Windows.Shapes.Line { X1=x1,Y1=y1,X2=x2,Y2=y2,
                Stroke=color,StrokeThickness=thickness });
        }
        if(active<0) return;
        var accent=ready?Brushes.SpringGreen:Brushes.DeepSkyBlue;
        var q=plan.Target(active)*s;
        var t=plan.Tolerance*s;
        if(plan.Single)
        {
            for(int i=1;i<=2;i++)
            {
                double x=Viewport.Width*i/3,y=Viewport.Height*i/3;
                Line(x,0,x,Viewport.Height,accent);
                Line(0,y,Viewport.Width,y,accent);
            }
        }
        else
        {
            var box=new Rectangle { Width=2*t.X,Height=2*t.Y,Stroke=accent,StrokeThickness=4,
                Fill=new SolidColorBrush(Color.FromArgb(38,0,165,255)) };
            Canvas.SetLeft(box,q.X-t.X); Canvas.SetTop(box,q.Y-t.Y); Marks.Children.Add(box);
        }
        Line(q.X-22,q.Y,q.X+22,q.Y,accent,4);
        Line(q.X,q.Y-22,q.X,q.Y+22,accent,4);
        if(detected.Length==0) return;
        double cx=detected.Average(p=>p.X)*s,cy=detected.Average(p=>p.Y)*s;
        Line(cx-13,cy,cx+13,cy,Brushes.Gold,4);
        Line(cx,cy-13,cx,cy+13,Brushes.Gold,4);
        if(!ready && !plan.Single) Line(cx,cy,q.X,q.Y,Brushes.Gold);
        var dots = new StreamGeometry();
        using(var dc=dots.Open())
            foreach(var p in detected)
            {
                dc.BeginFigure(new System.Windows.Point(p.X*s-2,p.Y*s), false,false);
                dc.LineTo(new System.Windows.Point(p.X*s+2,p.Y*s),true,false);
            }
        Marks.Children.Add(new System.Windows.Shapes.Path { Data=dots,Stroke=accent,StrokeThickness=3 });
    }
}

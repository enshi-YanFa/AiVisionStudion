using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Services;
using Microsoft.Win32;

namespace AiVisionStudio.Views;

public partial class HeightCalibrationWindow : Window
{
    private sealed record Row(string PathText, LengthCalibration Data, BoardElevation Height)
    {
        public string FileName => Path.GetFileName(PathText);
        public string Level => Height?.HeightMm.ToString("G10") ?? "待填写";
        public string Scale => Data.Scale.ToString("G9");
        public string Metric => Data.Field is {} f ?
            $"分区最大 {f.RegionMaxMm:F6} mm · 覆盖 {f.CoveragePercent:F1}%" :
            $"留点最大 {Data.MaxLeaveOneOutMm:F6} mm";
        public HeightLayer Materialize()
        {
            if (Height == null) throw new InvalidDataException($"请选中 {FileName}，填写板厚和垫高后应用到该层。");
            return new(Height.LiftMm,Height.ThicknessMm,
                Data with { LiftMm=Height.LiftMm, ThicknessMm=Height.ThicknessMm });
        }
    }

    private readonly MainViewModel vm;
    private readonly ParamBag config;
    private readonly ObservableCollection<Row> rows = [];
    private HeightCalibration profile;
    private bool dirty;
    internal string ExportedFile { get; private set; }
    private const string Filter = "ES-Vision 标定文件|*.escal";
    internal HeightCalibrationWindow(MainViewModel vm, ParamBag config)
    {
        this.vm = vm;
        this.config = config;
        InitializeComponent();
        WindowScreenBehavior.Attach(this);
        Layers.ItemsSource=rows;
        var board=DotPattern.Read(config);
        Pattern.Text=$"新拍摄使用 {board.Columns} × {board.Rows} 圆点，间距 {board.Spacing:G} mm。请为每层新建独立拍摄组。";
        var height=BoardElevation.Read(config);
        Thickness.Text=height?.ThicknessMm.ToString("R") ?? "";
        Lift.Text=height?.LiftMm.ToString("R") ?? "0";
        Status.Text="可导入旧文件补填高度，或在每次垫高后拍摄新层。";
        Refresh();
        Closing += (_,e) =>
        {
            if (dirty && MessageBox.Show(this,"本次列表尚未导出，关闭将丢失列表修改。仍要关闭吗？",
                    "多高度标定",MessageBoxButton.YesNo,MessageBoxImage.Question) != MessageBoxResult.Yes)
                e.Cancel=true;
        };
    }

    private static bool Number(string text, out double x) =>
        double.TryParse(text,NumberStyles.Float,CultureInfo.InvariantCulture,out x) && double.IsFinite(x) && x>=0;
    private BoardElevation Input()
    {
        if (!Number(Thickness.Text,out var t) || !Number(Lift.Text,out var h))
            throw new ArgumentException("请填写非负的板厚和垫高，单位 mm。");
        return new BoardElevation(h,t).Check();
    }

    private void UpdateElevation(object sender, TextChangedEventArgs e)
    {
        if (Total == null) return;
        try
        {
            var height=Input();
            Total.Text=$"图案面  {height.HeightMm:G10} mm";
            CaptureButton.IsEnabled=true;
            UpdateButton.IsEnabled=Layers.SelectedItem is Row r && r.Height!=height;
        }
        catch(ArgumentException)
        {
            Total.Text="请填写板厚和垫高";
            CaptureButton.IsEnabled=UpdateButton.IsEnabled=false;
        }
        catch(InvalidDataException)
        {
            Total.Text="高度超出有效范围";
            CaptureButton.IsEnabled=UpdateButton.IsEnabled=false;
        }
    }

    private void Refresh()
    {
        EmptyHint.Visibility=rows.Count==0?Visibility.Visible:Visibility.Collapsed;
        RemoveButton.IsEnabled=Layers.SelectedItem!=null;
        UpdateElevation(null,null);
        profile=null;
        ExportButton.IsEnabled=false;
        Overview.Text=rows.Count==0?"实拍标定层":$"已添加 {rows.Count} 层    ·    {rows[0].Data.Width} × {rows[0].Data.Height}    ·    " +
            (rows[0].Data.Field==null?"单图比例":"全视野补偿");
        try
        {
            var candidate=HeightCalibration.Create(rows.Select(x=>x.Materialize()));
            var limit=LengthCalibration.Number(config,"Max Error mm",0);
            if (limit>0 && candidate.Layers.Any(l=>Math.Max(l.Calibration.MaxStepErrorMm,
                    l.Calibration.Field?.RegionMaxMm ?? l.Calibration.MaxLeaveOneOutMm)>limit))
                throw new InvalidDataException($"存在单层验证或间距误差超过设定上限 {limit:G} mm，请复核。");
            foreach (var (a,b) in candidate.Layers.Zip(candidate.Layers.Skip(1)))
                candidate.At(a.HeightMm+(b.HeightMm-a.HeightMm)*.5,out _,out _);
            profile=candidate;
            Summary.Text=$"有效高度  {profile.MinHeightMm:G10} 至 {profile.MaxHeightMm:G10} mm · 相邻层内插，禁止跨高度外推。" +
                (rows.Any(r=>string.IsNullOrEmpty(r.Data.CameraSource))?" 部分文件无相机标识，请核对来源。":"");
            ExportButton.IsEnabled=true;
        }
        catch(Exception ex) { Summary.Text=ex.Message; }
        PreviewHeight(null,null);
    }

    private void PreviewHeight(object sender, TextChangedEventArgs e)
    {
        if (ProbeResult==null) return;
        if (profile==null || !Number(Probe.Text,out var z))
        {
            ProbeResult.Text="输入产品底面垫高与被测面高度之和，预览选层及比例。";
            return;
        }
        try
        {
            var cal=profile.At(z,out var a,out var b);
            ProbeResult.Text=(a==b?"命中实拍层":$"在 {a.HeightMm:G} 与 {b.HeightMm:G} mm 之间插值")+
                $"   ·   {cal.Scale:G10} mm/px"+(cal.Field is {} f?$"   ·   覆盖 {f.CoveragePercent:F1}%":"");
        }
        catch(Exception ex) { ProbeResult.Text=ex.Message; }
    }

    private void SelectLayer(object sender, SelectionChangedEventArgs e)
    {
        if (Layers.SelectedItem is Row row)
        {
            Thickness.Text=row.Height?.ThicknessMm.ToString("R") ?? "";
            Lift.Text=row.Height?.LiftMm.ToString("R") ?? "0";
        }
        RemoveButton.IsEnabled=Layers.SelectedItem!=null;
        UpdateElevation(null,null);
    }

    private void Import(object sender, RoutedEventArgs e)
    {
        var dialog=new OpenFileDialog { Filter=Filter,Multiselect=true,Title="导入单层或多高度标定文件" };
        if (dialog.ShowDialog(this)==true) Attempt(()=>AddFiles(dialog.FileNames));
    }

    internal void AddFiles(IEnumerable<string> paths)
    {
        var additions=new List<Row>();
        foreach(var path in paths)
        {
            var set=HeightCalibration.LoadAny(path,out var single);
            if (set!=null)
                additions.AddRange(set.Layers.Select(l=>new Row(path,l.Calibration,new BoardElevation(l.LiftMm,l.ThicknessMm))));
            else
                additions.Add(new Row(path,single,single.LiftMm.HasValue?
                    new BoardElevation(single.LiftMm.Value,single.ThicknessMm.Value):null));
        }
        if (additions.Count==0) return;
        var batch=rows.Concat(additions).ToList();
        for (int i=rows.Count;i<batch.Count;i++)
        {
            var current=batch[i].Data;
            if (batch.Take(i).Any(r=>SameObservation(r.Data,current)))
                throw new InvalidDataException($"重复导入同一标定结果（{batch[i].FileName}）。每个高度需要独立拍摄。");
        }
        foreach(var row in additions) rows.Add(row);
        dirty=true;
        Layers.SelectedItem=additions.FirstOrDefault(r=>r.Height==null) ?? additions.Last();
        Layers.ScrollIntoView(Layers.SelectedItem);
        Refresh();
        Status.Text=rows.Any(r=>r.Height==null)?"旧文件缺少高度。逐层填写板厚、垫高并点击“应用到选中层”。":"已添加标定层。请核对高度、相机及测量基准。";
    }

    private static bool SameObservation(LengthCalibration a,LengthCalibration b) =>
        a.Width==b.Width && a.Height==b.Height && a.PitchPx==b.PitchPx && a.RmsMm==b.RmsMm &&
        a.ColumnPitchPx==b.ColumnPitchPx && a.RowPitchPx==b.RowPitchPx &&
        (a.Field==null ? b.Field==null : b.Field!=null && a.Field.Coefficients.SequenceEqual(b.Field.Coefficients));

    internal void ApplySelected()
    {
        if (Layers.SelectedItem is not Row row) return;
        var height=Input();
        var updated=row with { Height=height };
        rows[Layers.SelectedIndex]=updated;
        Layers.SelectedItem=updated;
        dirty=true;
        Refresh();
        Status.Text=$"已设置图案面高度 {height.HeightMm:G} mm。原文件未改动。";
    }

    private void UpdateLayer(object sender,RoutedEventArgs e) => Attempt(ApplySelected);
    private void Remove(object sender,RoutedEventArgs e)
    {
        if (Layers.SelectedItem is not Row row) return;
        rows.Remove(row);
        dirty=true;
        Refresh();
        Status.Text="已从列表移除该层，源文件保留。";
    }

    private void Capture(object sender,RoutedEventArgs e) => Attempt(() =>
    {
        var height=Input();
        if (rows.Any(r=>r.Height?.HeightMm==height.HeightMm))
            throw new InvalidDataException("该图案面高度已存在。请改变垫高，重拍时先移除原层。");
        var guide=new BoardGuideWindow(vm,config,height) { Owner=this };
        guide.ShowDialog();
        if (guide.ExportedFile!=null) AddFiles([guide.ExportedFile]);
    });

    private void Export(object sender,RoutedEventArgs e) => Attempt(() =>
    {
        if (profile==null) return;
        var dialog=new SaveFileDialog
        {
            AddExtension=true,DefaultExt=".escal",Filter=Filter,OverwritePrompt=true,Title="导出多高度标定文件",
            InitialDirectory=Path.GetDirectoryName(rows[0].PathText),
            FileName=$"多高度_{profile.MinHeightMm:G}至{profile.MaxHeightMm:G}mm.escal"
        };
        if (dialog.ShowDialog(this)==true) SaveProfile(dialog.FileName);
    });

    internal void SaveProfile(string path)
    {
        if (profile==null) throw new InvalidOperationException(Summary.Text);
        if (Layers.SelectedItem is Row selected && selected.Height!=Input())
            throw new InvalidOperationException("高度输入尚未应用，请先应用到选中层，或重新选择标定层。");
        profile.Save(path);
        dirty=false;
        ExportedFile=path;
        Status.Text="已导出，请在“2D应用标定文件”中加载，开启高度补偿并选“多高度实拍”。";
        Status.ToolTip=path;
    }

    private void Attempt(Action action)
    {
        try { action(); }
        catch(Exception ex) { Status.Text=ex.Message; Status.ToolTip=ex.Message; }
    }

    private void Exit(object sender,RoutedEventArgs e) => Close();
}

using System.IO;
using YamlDotNet.RepresentationModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;

namespace AiVisionStudio.Views;

public partial class ParamsWindow
{
    private CancellationTokenSource _draftTest;
    private bool _showingDraftResults;

    private void RestoreTrainingHandles(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource!=MatchTabs || _modelFrame==null || !_validDraft || _trainingRegion==null ||
            RegionOverview.Visibility!=Visibility.Visible) return;
        if (MatchTabs.SelectedItem==SearchRegionPage || MatchTabs.SelectedItem==MatchResults)
            CancelRoiEditing();
        else if (MatchTabs.SelectedIndex is 0 or 1)
        {
            CancelRoiEditing();
            Preview.BeginGeometryEdit(_trainingRegion,PreviewModel);
        }
    }

    internal async Task TestTrainingDraft()
    {
        System.Windows.Input.Keyboard.ClearFocus();
        if (_draftTest!=null || _modelFrame==null || !ConfirmModel.IsEnabled || _previewBytes==null ||
            Preview.IsCreatingGeometry || !_vm.ApplyParameters())
        {
            TestStatus.Text="请完成选区并检查参数后再测试";
            return;
        }
        using var stop=new CancellationTokenSource();
        var ctx=new OpContext { ProjectDir=_vm.ProjectDirectory, CancellationToken=stop.Token };
        using var images=ctx.Images;
        using var runtime=ctx.DeviceRuntime;
        _draftTest=stop;
        MatchTabs.IsEnabled=PreviewPane.IsEnabled=false;
        TestButton.Content=MatchRun.Content="停止";
        TestStatus.Text="正在测试草稿";
        try
        {
            var options=ParamBag.FromYaml(_vm.SelectedOperation.ParametersRaw as YamlNode,null,_vm.HmiContext);
            ctx.SetImage(options.Int("IM In",0),_modelFrame.Clone());
            var draft=_previewBytes;
            var timer=System.Diagnostics.Stopwatch.StartNew();
            await Task.Run(()=>new ShapeMatchOp().RunCore(ctx,options,draft),stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            if (_closed || _previewBytes!=draft) return;
            ShowMatches(ctx.Vars,timer.Elapsed.TotalMilliseconds);
            MatchTabs.SelectedItem=MatchResults;
            Preview.SetNativeOverlays(ctx.NativeOverlays.ToList());
            MatchState.Text="草稿 · "+MatchStatistics.Text;
            TestStatus.Text="草稿未保存 · 返回训练区域可继续调整";
        }
        catch(OperationCanceledException) { TestStatus.Text="草稿测试已停止"; }
        catch(Exception ex) { TestStatus.Text=ex.Message; TestStatus.ToolTip=ex.Message; }
        finally
        {
            _draftTest=null;
            ctx.DisposeResources();
            MatchTabs.IsEnabled=PreviewPane.IsEnabled=true;
            RefreshTestCaption();
        }
    }

    private sealed record ResultRow(int Index, double Score, double X, double Y, double Angle,
        double Scale, double ScaleY, double? Coverage, double? Confidence, double? Error,
        double Cx, double Cy, double Width, double Height, double Rotation);

    private void ResetMatchSearch(object sender, RoutedEventArgs e)
    {
        var use = _matchFields.FirstOrDefault(n=>n.Name=="Use Region");
        if (use?.CanEditValue != true) return;
        CancelRoiEditing();
        use.BoolValue=false;
        Preview.ShowGeometrySelection(null);
        TestStatus.Text="已恢复全图搜索";
    }

    private void ToggleMatchGraphics(object sender, RoutedEventArgs e)
    {
        bool enabled=Equals(((Button)sender).Tag,"True");
        foreach (ParameterNode n in DisplayFields.Items)
            if (n.IsBoolean && n.CanEditValue) n.BoolValue=enabled;
        _showOverlays=true;
        TestStatus.Text="请运行以刷新图形";
    }

    private void ResetDraftResults()
    {
        if(!_showingDraftResults) return;
        _showingDraftResults=false;
        MatchTable.ItemsSource=null;
        MatchEmpty.Visibility=Visibility.Visible;
        MatchEmptyTitle.Text="还没有测试结果";
        MatchEmptyHint.Text="选好模板后，点击右下角的测试按钮。";
        MatchStatistics.Text=MatchPerformance.Text="";
        PerformanceDetails.Visibility=Visibility.Collapsed;
        Preview.SetNativeOverlays(null);
    }

    internal void ShowMatches(VarPool output, double elapsed)
    {
        var rows=new List<ResultRow>();
        if (output?.Get("Matches") is IEnumerable<object> matches)
            foreach (var d in matches.OfType<IReadOnlyDictionary<string,object>>())
            {
                if (d.GetValueOrDefault("Center") is not IReadOnlyDictionary<string,object> p) continue;
                var c=d.GetValueOrDefault("ImageCenter") as IReadOnlyDictionary<string,object> ?? p;
                double Get(string k, double fallback=0)=>DetectionOverlay2D.Number(d,k,fallback);
                rows.Add(new(rows.Count+1, Get("Score"), DetectionOverlay2D.Number(p,"X"), DetectionOverlay2D.Number(p,"Y"),
                    Get("Angle"),Get("Scale",1),Get("ScaleY",Get("Scale",1)),d.GetValueOrDefault("Coverage") as double?,
                    d.GetValueOrDefault("Confidence") as double?,d.GetValueOrDefault("Error") as double?,
                    DetectionOverlay2D.Number(c,"X"),DetectionOverlay2D.Number(c,"Y"),Get("Width"),Get("Height"),Get("Rotation")));
            }
        MatchEmpty.Visibility=rows.Count==0 ? Visibility.Visible : Visibility.Collapsed;
        MatchEmptyTitle.Text="没有找到匹配目标";
        MatchEmptyHint.Text="请检查模板、接受阈值和搜索范围。";
        MatchOutputRow.Height=_modelFrame==null && output!=null && _vm.SelectedOutputs.Count>0 ? new GridLength(1,GridUnitType.Star) : new GridLength(0);
        MatchPerformance.Text=output?.Get("MatchPerformance") as string ?? "";
        PerformanceDetails.Visibility=string.IsNullOrEmpty(MatchPerformance.Text)?Visibility.Collapsed:Visibility.Visible;
        _showingDraftResults=_modelFrame!=null;
        MatchTable.ItemsSource=rows;
        MatchStatistics.Text=rows.Count==0 ? $"无匹配结果 · {elapsed:F1} ms" :
            $"{rows.Count} 个 · 最高 {rows.Max(r=>r.Score):F3} · 最低 {rows.Min(r=>r.Score):F3} · {elapsed:F1} ms";
    }

    private void SelectMatch(object sender, SelectionChangedEventArgs e)
    {
        if (_vm!=null && !_closed && _modelFrame==null) RefreshPreview();
    }

    private void HighlightSelection()
    {
        if (MatchTable.SelectedItem is not ResultRow r || _modelFrame!=null || !Preview.HasImage ||
            PreviewIndex()!=InputIndex() || !_showOverlays) return;
        var highlights=new List<NativeOverlay3D>(_vm.NativeOverlays.Where(o=>o.ViewIndex<0 || o.ViewIndex==InputIndex()));
        var box=DetectionOverlay2D.Rect(new OpenCvSharp.RotatedRect(new((float)r.Cx,(float)r.Cy),
            new((float)r.Width,(float)r.Height),(float)r.Rotation));
        box["_color"]="#FFCB4D";
        box["_thickness"]=3;
        highlights.Add(new() { Type="rect2d",Values=box,ViewIndex=InputIndex() });
        Preview.SetNativeOverlays(highlights);
    }

    internal string ResultText(string sep)
    {
        if (MatchTable.Items.Count==0) throw new InvalidOperationException("暂无可导出的匹配结果");
        var lines=new List<string> { string.Join(sep,"序号","分数","X","Y","角度","比例X","比例Y","覆盖率","置信度","边缘偏差") };
        foreach (ResultRow r in MatchTable.Items)
            lines.Add(string.Join(sep,new object[]{r.Index,r.Score,r.X,r.Y,r.Angle,r.Scale,r.ScaleY,r.Coverage,r.Confidence,r.Error}
                .Select(v=>Convert.ToString(v,System.Globalization.CultureInfo.InvariantCulture))));
        return string.Join(Environment.NewLine,lines);
    }

    private void CopyMatches(object sender,RoutedEventArgs e)
    {
        try { Clipboard.SetText(ResultText("\t")); TestStatus.Text="匹配表已复制"; }
        catch(Exception ex) { TestStatus.Text=ex.Message; }
    }

    private void ExportMatches(object sender,RoutedEventArgs e)
    {
        try
        {
            string csv=ResultText(",");
            var dialog=new Microsoft.Win32.SaveFileDialog { FileName="模板匹配结果.csv",Filter="CSV 表格|*.csv" };
            if (dialog.ShowDialog(this)==true)
            {
                File.WriteAllText(dialog.FileName,csv,new UTF8Encoding(true));
                TestStatus.Text="匹配表已导出";
            }
        }
        catch(Exception ex) { TestStatus.Text=ex.Message; }
    }
}

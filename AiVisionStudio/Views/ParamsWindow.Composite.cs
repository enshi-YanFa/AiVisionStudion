using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Views;

public partial class ParamsWindow
{
    private sealed class TuneRow(string file)
    {
        public string File { get; } = file;
        public string Name => Path.GetFileName(File);
        public bool Enabled { get; set; } = true;
        public double? Score { get; set; }
        public string Status { get; set; } = "待对齐";
    }
    private readonly ObservableCollection<TuneRow> _samples = [];
    private byte[] _composite;
    private CancellationTokenSource _tuning;
    private string _compositeKey;

    private string TuneKey() => string.Join("\n", _samples.Where(s=>s.Enabled).Select(s=>s.File)) +
        "|" + StablePercent.Text + "|" + string.Join("|",_matchFields.Select(n=>n.Name+"="+n.Value));

    private void DiscardComposite()
    {
        _composite=null;
        SaveComposite.IsEnabled=false;
        TunedImage.Source=null;
    }

    private void AddTuneSamples(object sender,RoutedEventArgs e)
    {
        var dialog=new Microsoft.Win32.OpenFileDialog { Multiselect=true, Filter="图像|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff" };
        if (dialog.ShowDialog(this)!=true) return;
        foreach(var path in dialog.FileNames)
            if (!_samples.Any(s=>StringComparer.OrdinalIgnoreCase.Equals(path,s.File))) _samples.Add(new(path));
        DiscardComposite();
        TuneInfo.Text=$"共 {_samples.Count} 张，勾选参与对齐的图片";
    }

    private void ClearSamples(object sender,RoutedEventArgs e)
    {
        _samples.Clear();
        DiscardComposite();
        TuneInfo.Text="请添加同一工件的多张图像";
    }

    private void StopTune(object sender,RoutedEventArgs e) => _tuning?.Cancel();

    private async void RunTune(object sender,RoutedEventArgs e)
    {
        if (_tuning!=null) return;
        if (!ShapeSelected || _previewBytes==null || _modelFrame!=null)
        { TuneInfo.Text="请先训练或载入一个形状模板"; return; }
        SampleList.CommitEdit();
        SampleList.CommitEdit();
        bool verify=sender==ValidateSamples;
        var files=_samples.Where(s=>s.Enabled).Select(s=>s.File).ToArray();
        if (files.Length<(verify?1:2)) { TuneInfo.Text=verify?"至少启用一张图片":"至少启用两张图片"; return; }
        if (!int.TryParse(StablePercent.Text,out int percent) || percent is <1 or >100)
        { TuneInfo.Text="最小出现比例为 1～100%"; return; }
        if (!_vm.ApplyParameters()) { TuneInfo.Text="请先修正无效参数"; return; }
        var key=TuneKey();
        if (verify && _composite!=null && _compositeKey!=key)
        { TuneInfo.Text="样本或参数已更改，请重新复合训练"; return; }
        if (!verify) DiscardComposite();
        var source=_composite ?? _previewBytes;
        var options=ParamBag.FromYaml(_vm.SelectedOperation.ParametersRaw as YamlNode);
        using var cancel=new CancellationTokenSource();
        _tuning=cancel;
        bool wasEnabled=TestButton.IsEnabled;
        SampleList.IsEnabled=TuneActions.IsEnabled=TestButton.IsEnabled=false;
        StopTuning.Visibility=Visibility.Visible;
        var progress=new Progress<int>(count=>{if (_tuning==cancel) TuneInfo.Text=$"正在对齐 {count}/{files.Length}";});
        try
        {
            var batch=await Task.Run(()=>ShapeMatchOp.TrainCollection(source,files,options,percent,verify,cancel.Token,progress));
            if (_closed || cancel.IsCancellationRequested) return;
            if (key!=TuneKey()) { TuneInfo.Text="参数已变化，请重新训练"; return; }
            var results=batch.Rows.ToDictionary(s=>s.Path);
            foreach (var row in _samples)
            {
                results.TryGetValue(row.File,out var result);
                row.Status=result?.Status ?? "未启用";
                row.Score=result?.Score;
            }
            SampleList.Items.Refresh();
            if (verify)
            {
                TuneInfo.Text=$"{(_composite==null?"当前":"复合")}模板验证通过 {batch.Included}/{files.Length} · 全图单目标";
                return;
            }
            if (batch.Bytes==null) { TuneInfo.Text="对齐成功的样本或稳定特征不足，请检查样本和阈值"; return; }
            using var gray=Cv2.ImDecode(batch.Bytes,ImreadModes.Grayscale);
            using var mask=TemplateSearch.ReadMask(batch.Bytes);
            var trained=TrainPreview(gray,mask,batch.Bytes);
            if (trained.Count<4) { TuneInfo.Text=TemplateSearch.NoFeatures; return; }
            using var canvas=Cv2.ImDecode(batch.Bytes,ImreadModes.Color);
            if (mask!=null) TintExcluded(canvas,mask);
            Cv2.Polylines(canvas,trained.Paths,false,new Scalar(96,255,64),2);
            using var stream=new MemoryStream(canvas.ImEncode(".png"));
            TunedImage.Source=BitmapFrame.Create(stream,BitmapCreateOptions.None,BitmapCacheOption.OnLoad);
            _composite=batch.Bytes;
            _compositeKey=key;
            SaveComposite.IsEnabled=_modelFile.CanEditValue;
            TuneInfo.Text=$"参与训练 {batch.Included}/{files.Length} · 稳定特征 {trained.Count} 点 · 尚未保存";
        }
        catch(OperationCanceledException) { TuneInfo.Text="已取消"; }
        catch(Exception ex) { TuneInfo.Text=ex.Message; }
        finally
        {
            _tuning=null;
            if (!_closed)
            {
                SampleList.IsEnabled=TuneActions.IsEnabled=true;
                TestButton.IsEnabled=wasEnabled;
                StopTuning.Visibility=Visibility.Collapsed;
            }
        }
    }

    private void SaveTunedModel(object sender,RoutedEventArgs e)
    {
        if (_composite==null || !_modelFile.CanEditValue) return;
        if (_compositeKey!=TuneKey()) { TuneInfo.Text="样本或参数已变化，请重新训练"; return; }
        try
        {
            StoreTemplate(_composite);
            UpdateModel();
            TuneInfo.Text="已切换到新复合模板，原模板文件保留。请保存工程。";
        }
        catch(Exception ex) { TuneInfo.Text=ex.Message; }
    }
}

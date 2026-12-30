using System.Windows;
using System.Windows.Controls;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;

namespace AiVisionStudio.Views;

internal sealed class FrameHomeGroup : ParameterGroup
{
    public ParameterNode Mode { get; init; }
    public ParameterNode Noise { get; init; }
    public ParameterNode Output { get; init; }
    public ParameterNode Alignment { get; init; }
}

public partial class ParamsWindow
{
    private bool IsReconstruction => IsFrameMean &&
        _vm.Params.FirstOrDefault(n=>n.Name=="Fusion")?.Value == ImageFrameMeanOp.ReconstructionMode;
    private ImageView _frameSide;
    private bool _syncFrames;

    private void HideFrameSplit()
    {
        if (_frameSide == null || FrameHeadings.Visibility == Visibility.Collapsed) return;
        _syncFrames=false;
        _frameSide.Clear();
        _frameSide.Visibility=FrameHeadings.Visibility=Visibility.Collapsed;
        Grid.SetColumn(Preview,0);
        FrameRightColumn.Width=new GridLength(0);
    }

    // Preview owns drawing, saving and the active IM slot. Keep it on the left while
    // editing the first frame and on the right when a completed result is selected.
    private void SplitFrames(bool result, int slot, string left, string right)
    {
        if (_frameSide == null)
        {
            _frameSide=new ImageView();
            Grid.SetRow(_frameSide,1);
            FrameViews.Children.Add(_frameSide);
            Preview.LinkViewport(_frameSide,()=>_syncFrames);
            _frameSide.LinkViewport(Preview,()=>_syncFrames);
        }
        _syncFrames=false;
        Grid.SetColumn(Preview,result ? 1 : 0);
        Grid.SetColumn(_frameSide,result ? 0 : 1);
        FrameRightColumn.Width=new GridLength(1,GridUnitType.Star);
        _frameSide.Visibility=FrameHeadings.Visibility=Visibility.Visible;
        _frameSide.ViewIndex=slot;
        FrameLeftTitle.Text=left;
        FrameRightTitle.Text=right;
        FrameRightTitle.ToolTip=right;
    }

    private void PreviewFrameCrop()
    {
        if (!IsFrameMean || FrameSelection() is not { } selection ||
            _vm.Images.Get(InputIndex()) is not { IsDisposed: false } source)
        { HideFrameSplit(); return; }
        var rect = new OpenCvSharp.Rect((int)selection.Start.X,(int)selection.Start.Y,
            (int)selection.Width,(int)selection.Height);
        if (rect.X<0 || rect.Y<0 || rect.Width<1 || rect.Height<1 ||
            rect.Right>source.Width || rect.Bottom>source.Height)
        { HideFrameSplit(); return; }
        SplitFrames(false,InputIndex(),$"原图  IM{InputIndex()}",
            $"首帧 ROI  ·  {rect.Width} × {rect.Height}  ·  选区预览");
        using var crop = new OpenCvSharp.Mat(source,rect);
        _frameSide.ShowMat(crop);
        _frameSide.ShowGeometrySelection(null);
    }

    private bool ShowFrameResult(int index, OpenCvSharp.Mat output)
    {
        if (_vm.SelectedOperation is not { State: OpState.Ok } op ||
            !_vm.LastOpOutputs.TryGetValue(op.Uuid,out var report) ||
            report.Get("Image") is not OpenCvSharp.Mat { IsDisposed:false } result ||
            result.Data != output.Data || report.Get("InputSlot") is not int slot ||
            ImageFrameMeanOp.ComparisonSource(report) is not { } input ||
            !ReferenceEquals(_vm.Images.Get(slot),input)) return false;
        bool rebuilt=report.Get("ReconstructionScale") is 2;
        string label=rebuilt ? "ROI 重建 2×" : "合成图";
        if (report.Get("PairOutput") is string pairOutput) label=pairOutput;
        if (report.Get("FallbackFrame") is int selected && selected>0) label=$"未融合 · 第 {selected} 帧";
        if (report.Get("DuplicateCount") is int count && count>0) label="重复帧 · "+label;
        if (report.Get("SharpenApplied") is true) label+=" · 已锐化";
        if (report.Get("OutputContrastApplied") is true) label+=" · 局部增强";
        string change=report.Get("QualityMeasured") is true
            ? $"  ·  噪声估计 {report.GetDouble("InputNoise"):F2} → {report.GetDouble("OutputNoise"):F2}" : "";
        SplitFrames(true,slot,$"原图  IM{slot}",$"{label}  IM{index}{change}");
        _frameSide.ShowMat(input);
        _frameSide.ShowGeometrySelection(_showOverlays ? FrameSelection() : null);
        _syncFrames=!rebuilt && input.Size()==output.Size();
        if (_syncFrames) _frameSide.Mat.Matrix=Preview.Mat.Matrix;
        return true;
    }

    private static void AddFrameGroups(ParameterGroup original, ICollection<ParameterGroup> groups)
    {
        var all = original.Items.ToDictionary(n=>n.Name);
        var basic = new FrameHomeGroup
        {
            Title="双帧融合", Field="frameSetup", Mode=all["Fusion"], Noise=all["PairNoise"],
            Output=all["PairOutput"], Alignment=all["Align"]
        };
        var registration = new ParameterGroup { Title = "对齐与区域", Field = "registration" };
        var output = new ParameterGroup { Title = "后处理与统计", Field = "output" };
        var slots = groups.Single(g => g.Field == "input");
        groups.Remove(slots);
        var nodes = original.DisplayItems.ToDictionary(n => n.Name);
        if (nodes.Remove("Fusion", out var fusion)) basic.Items.Add(fusion);
        foreach (var key in new[] { "Align", "FrameROI", "Reject" })
            if (nodes.Remove(key, out var node)) registration.Items.Add(node);
        if (nodes.Remove("IM Out", out var slot))
        {
            slots.Items.First().SectionTitle = "图像槽位";
            foreach (var input in slots.Items) basic.Items.Add(input);
            basic.Items.Add(slot);
        }
        foreach (var key in new[] { "OutputSharpen", "Quality" })
            if (nodes.Remove(key, out var node)) output.Items.Add(node);
        foreach (var node in nodes.Values) output.AdvancedItems.Add(node);
        foreach (var node in original.AdvancedItems) output.AdvancedItems.Add(node);
        groups.Add(basic);
        groups.Add(registration);
        groups.Add(output);
    }

    private void OnFramePreset(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string noise }) return;
        try
        {
            _vm.ApplyFramePreset(noise);
            TestStatus.Text="已应用 "+noise+" σ，请重新测试";
        }
        catch (InvalidOperationException ex) { TestStatus.Text=ex.Message; }
        TestStatus.ToolTip=TestStatus.Text;
    }

    private void OnCompareFrames(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedOperation is not { State: OpState.Ok } op ||
            !_vm.LastOpOutputs.TryGetValue(op.Uuid, out var report) ||
            report.Get("Image") is not OpenCvSharp.Mat { IsDisposed: false } result ||
            ImageFrameMeanOp.ComparisonSource(report) is not { } input ||
            report.Get("InputSlot") is not int slot || !ReferenceEquals(_vm.Images.Get(slot),input))
        {
            TestStatus.Text = "请先重新测试帧平均";
            TestStatus.ToolTip = "对比需要同一次测试的首帧与合成结果。";
            return;
        }
        new FrameComparisonWindow(input,result,report) { Owner = this }.ShowDialog();
    }
}

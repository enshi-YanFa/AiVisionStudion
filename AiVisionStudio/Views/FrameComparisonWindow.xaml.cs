using System.Windows;
using System.Windows.Controls;
using AiVisionStudio.Algorithm;
using OpenCvSharp;

namespace AiVisionStudio.Views;

public partial class FrameComparisonWindow : System.Windows.Window
{
    internal FrameComparisonWindow(Mat input, Mat output, VarPool report)
    {
        InitializeComponent();
        WindowScreenBehavior.Attach(this);
        BeforeTitle.Text = $"首帧   IM{report.Get("InputSlot")}     {input.Width} × {input.Height}";
        AfterTitle.Text = $"合成   IM{report.Get("IM Out")}     {output.Width} × {output.Height}";
        bool reconstruction = report.Get("ReconstructionScale") is 2;
        if (reconstruction)
        {
            var rect = new OpenCvSharp.Rect((int)report.Get("ReconstructionX"),(int)report.Get("ReconstructionY"),output.Width/2,output.Height/2);
            using var roi = new Mat(input,rect);
            using var baseline = new Mat();
            Cv2.Resize(roi,baseline,output.Size(),0,0,InterpolationFlags.Cubic);
            BeforeTitle.Text = $"首帧 ROI   {roi.Width} × {roi.Height}   ·   双三次插值 2×";
            AfterTitle.Text = $"多帧重建   IM{report.Get("IM Out")}     {output.Width} × {output.Height}";
            Before.ShowMat(baseline);
        }
        else Before.ShowMat(input);
        if (report.Get("SharpenApplied") is true) AfterTitle.Text+="   ·   已锐化";
        if (report.Get("OutputContrastApplied") is true) AfterTitle.Text+="   ·   局部增强";
        After.ShowMat(output);
        Before.LinkViewport(After);
        After.LinkViewport(Before);
        Loaded += (_, _) => Before.Fit();
        Closed += (_, _) => { Before.Clear(); After.Clear(); };
        double Value(string key) => report.GetDouble(key);
        Summary.Text = $"有效帧 {report.Get("ValidCount")} / {report.Get("RequestedCount")}     耗时 {Value("ElapsedMs"):F1} ms";
        if (Value("AlignResponse") >= 0)
            Summary.Text += $"     末帧位移 ({Value("OffsetX"):F2}, {Value("OffsetY"):F2}) px     响应 {Value("AlignResponse"):F3}";
        if (Value("DuplicateCount") > 0) Summary.Text += $"     与首帧重复 {Value("DuplicateCount")} 张";
        if (reconstruction)
        {
            Note.Text = $"互补采样方向为 {report.Get("SamplingAxes")}。两侧按同一倍率显示，输出倍率不代表实际分辨能力。";
            return;
        }
        if (report.Get("QualityMeasured") is not true)
        {
            Note.Text = "灰度图可在高级参数中开启质量统计后重新测试。";
            return;
        }
        void Row(string label, string before, string after, string change)
        {
            foreach (var text in new[] {label,before,after,change})
                Metrics.Children.Add(new TextBlock { Text = text, Margin = new Thickness(12,4,4,4) });
        }
        void Metric(string label, string key)
        {
            double a = Value("Input" + key), b = Value("Output" + key);
            Row(label,a.ToString("F2"),b.ToString("F2"),(b-a).ToString("+0.00;-0.00;0.00"));
        }
        Row("处理区域","首帧","合成","变化量");
        Metric("清晰度","Sharpness");
        Metric("噪声估计","Noise");
        Metric("平均灰度","Mean");
        Note.Text = "清晰度采用拉普拉斯方差，噪声也可能使其升高。噪声按 8 位等效值显示，平均灰度使用原始位深。";
    }

    private void Fit(object sender, RoutedEventArgs e) => Before.Fit();
    private void Actual(object sender, RoutedEventArgs e) => Before.ActualPixels();
}

using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using OpenCvSharp;

namespace AiVisionStudio.Views;

public partial class ParamsWindow
{
    private bool IsMatchTool => _vm?.SelectedOperation?.Driver == "Basic Shape Match";
    private ParameterNode _modelFile;
    private ParameterNode _method;
    private ParameterNode[] _matchFields = [];
    private ParameterNode[] _featureFields = [];
    private bool ShapeSelected => _method?.Value == "Shape";
    private byte[] _previewBytes;
    private bool _validDraft;
    private Mat _modelFrame;
    private OpenCvSharp.Rect _draftRect;
    // Keep edits in frozen image coordinates, even when the crop temporarily shrinks.
    private Mat _draftMask, _selectionMask;
    private Point2d? _draftOrigin;
    private (ParameterNode Field, string Value)[] _originalFeatures = [];
    private string ModelPath => Path.GetFullPath(_modelFile.Value, _vm.ProjectDirectory);

    private void OnTemplateViewportChanged(object sender, SizeChangedEventArgs e)
    {
        var height = TemplateViewport.ActualHeight;
        TemplatePreviewArea.Height = Math.Max(TemplatePreviewArea.MinHeight,
            Math.Min(height * .55, height - TemplateOptions.ActualHeight - 1));
    }

    private void ConfigureMatchPanel(IEnumerable<ParameterGroup> groups)
    {
        MatchPanel.Visibility = IsMatchTool ? Visibility.Visible : Visibility.Collapsed;
        if (!IsMatchTool) return;
        var fields = groups.SelectMany(g => g.Items.Concat(g.AdvancedItems)).ToArray();
        MatchInput.ItemsSource = fields.Where(n => n.Name == "IM In");
        ModelFileEditor.ItemsSource = fields.Where(n => n.Name == "Model File");
        SearchFields.ItemsSource = fields.Where(n => n.Name is "Use Region" or "Region");
        ResultFields.ItemsSource = fields.Where(n => n.Name is "Match Order" or "Check Count" or "Count Lower" or "Count Upper");
        ScaleFields.ItemsSource = fields.Where(n => n.Name is "Scale Search" or "Scale Minimum" or "Scale Maximum" or "Scale Increment");
        DisplayFields.ItemsSource = groups.Where(g => g.Field == "render").SelectMany(g => g.Items.Concat(g.AdvancedItems));
        var file = fields.FirstOrDefault(n => n.Name == "Model File");
        if (file == _modelFile) return;
        ReleaseTemplate();
        _modelFile = file;
        if (file == null) return;
        _matchFields = fields;
        _method = fields.FirstOrDefault(n => n.Name == "Match Method");
        _featureFields = fields.Where(n => n.Name is "Silhouette Only" or "Outline Mode" or "Edge Low" or "Edge Threshold" or "Min Contour Length").ToArray();
        RefreshFeatureFields();
        foreach (var node in _featureFields) node.PropertyChanged += OnFeatureChanged;
        RefreshMethod();
        file.PropertyChanged += ModelChanged;
        UpdateModel();
        MatchTabs.SelectedIndex = file.IsBound || !string.IsNullOrWhiteSpace(file.Value) ? 1 : 0;
    }

    private void ReleaseTemplate()
    {
        ReleaseMask();
        ClearDraft();
        foreach (var node in _featureFields) node.PropertyChanged -= OnFeatureChanged;
        if (_modelFile != null) _modelFile.PropertyChanged -= ModelChanged;
        _modelFrame?.Dispose();
        _modelFrame = null;
    }

    private void ChangeMethod(object sender, RoutedEventArgs e)
    {
        if (_method == null || sender is not System.Windows.Controls.RadioButton { Tag: string value } || value == _method.Value) return;
        _method.Value = value;
        RefreshMethod();
        RefreshThumbnail();
        TestStatus.Text = "匹配方式已切换，请重新测试";
        if (_vm.SelectedOutputs.Count > 0) OutputTitle.Text = "上次测试结果 · 匹配方式已切换，请重新测试";
    }

    private void RefreshMethod()
    {
        ShapeMode.IsChecked = ShapeSelected;
        GrayMode.IsChecked = !ShapeSelected;
        EdgeView.Content = ShapeSelected ? "特征轮廓" : "灰度特征";
        FeatureSection.Visibility = ShapeSelected ? Visibility.Visible : Visibility.Collapsed;
        string[] names = ShapeSelected
            ? ["Shape Min Score", "Shape Num Matches", "Shape Max Overlap", "Shape Start Angle", "Shape End Angle", "Shape Angle Step", "Polarity"]
            : ["Min Score", "Num Matches", "Max Overlap", "Gray Start Angle", "Gray End Angle", "Gray Angle Step"];
        ScoreFields.ItemsSource = names.Prepend("Search Profile").Join(_matchFields, k => k, n => n.Name, (_, n) => n).ToArray();
        string[] advanced = ["Limit Levels", "Num Levels", "Sub Pixel",
            "Match Timeout", "Position Fix", "Points Information"];
        if (ShapeSelected) advanced = ["Search Contrast", "Feature Grain", "Partial Match", "Allow Border", "Visible Percent", .. advanced];
        OtherFields.ItemsSource = advanced.Join(_matchFields, k => k, n => n.Name, (_, n) => n).ToArray();
    }

    private string OutlineMode => _featureFields.FirstOrDefault(f => f.Name == "Outline Mode")?.Value ?? "AutoOutline";

    private void RefreshFeatureFields()
    {
        string[] names = ["Edge Threshold", "Edge Low", "Min Contour Length"];
        FeatureFields.ItemsSource = names
            .Join(_featureFields, n => n, f => f.Name, (_, f) => f).ToArray();
    }

    private void OnFeatureChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ParameterNode.Value)) return;
        RefreshThumbnail();
    }

    private void ChangePreview(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton view) view.IsChecked = true;
        RefreshThumbnail();
    }

    private void RefreshThumbnail()
    {
        if (_previewBytes == null) return;
        try { ModelHint.ToolTip = null; ShowModel(_previewBytes); }
        catch (Exception ex) { ModelThumbnail.Source = null; ModelHint.Text = ex.Message; ConfirmModel.IsEnabled = false; }
    }

    private void ModelChanged(object sender, PropertyChangedEventArgs e)
    {
        if (_modelFrame == null && e.PropertyName is (nameof(ParameterNode.Value) or nameof(ParameterNode.IsBound))) UpdateModel();
    }

    // Visualize the centered template values used in normalized correlation.
    // Only the preview receives the color map. The stored template stays grayscale.
    private static byte[] GrayPreview(Mat gray, double mean, bool overlay)
    {
        Cv2.MinMaxLoc(gray, out double min, out double max);
        double range = Math.Max(1, Math.Max(max - mean, mean - min));
        using var palette = new Mat(256, 1, MatType.CV_8UC3);
        for (int i = 0; i < 256; i++)
        {
            double strength = Math.Abs(i - mean) / range;
            double alpha = strength * (overlay ? .48 : 1);
            byte Blend(int neutral, int tint) => (byte)Math.Round((overlay ? i : neutral) * (1 - alpha) + tint * alpha);
            bool dark = i < mean;
            palette.Set(i, 0, new Vec3b(Blend(48, dark ? 255 : 77), Blend(33, dark ? 200 : 181), Blend(23, dark ? 73 : 255)));
        }
        using var preview = new Mat();
        Cv2.ApplyColorMap(gray, preview, palette);
        Cv2.ImEncode(".bmp", preview, out var encoded);
        return encoded;
    }

    // Guidance only. Quality is estimated from the template, not a detection probability.
    private static (string Summary, string Detail) AssessTemplate(Mat gray, Mat valid, OpenCvSharp.Point[][] paths)
    {
        Cv2.MeanStdDev(gray, out _, out var deviation, valid);
        using var edges = new Mat();
        if (paths == null)
        {
            Cv2.Canny(gray, edges, 20, 50);
            if (valid != null) Cv2.BitwiseAnd(edges, valid, edges);
            Cv2.FindContours(edges, out paths, out _, RetrievalModes.List, ContourApproximationModes.ApproxNone);
        }
        var points = paths.SelectMany(c => c).Distinct();
        int w = gray.Width, h = gray.Height;
        var quadrants = new int[4];
        var tiles = new HashSet<int>();
        double xx = 0, xy = 0, yy = 0;
        foreach (var p in points)
        {
            int x = p.X, y = p.Y;
            if (x < 1 || y < 1 || x >= w-1 || y >= h-1) continue;
            double dx = gray.At<byte>(y,x+1) - gray.At<byte>(y,x-1);
            double dy = gray.At<byte>(y+1,x) - gray.At<byte>(y-1,x);
            double norm = dx*dx + dy*dy;
            if (norm < 9) continue;
            xx += dx*dx/norm;
            xy += dx*dy/norm;
            yy += dy*dy/norm;
            quadrants[(x*2/w) + 2*(y*2/h)]++;
            tiles.Add(4*(y*4/h) + x*4/w);
        }
        int count = quadrants.Sum();
        double diversity = 1 - Math.Sqrt((xx-yy)*(xx-yy)+4*xy*xy)/Math.Max(1,count);
        bool concentrated = tiles.Count < 6 || quadrants.Max() > .65*count;
        string tip = count < 12 ? "特征过少，扩大选框或调整阈值" :
            deviation.Val0 < 8 ? "对比度低，检查照明" :
            diversity < .15 ? "边缘方向单一，建议包含拐角" :
            concentrated ? "特征集中，建议增加其他区域的特征" : "分布较均匀";
        string grade = count < 12 || deviation.Val0 < 4 || diversity < .08 ? "较弱" :
            concentrated || diversity < .25 || count < 50 || deviation.Val0 < 12 ? "一般" : "良好";
        string detail = $"有效边缘点 {count}，4×4 网格覆盖 {tiles.Count}/16，方向多样性 {diversity:P0}，灰度标准差 {deviation.Val0:0.0}。仅供选框参考。";
        return ($"模板质量 {grade}    {tip}", detail);
    }

    private void ShowModel(byte[] bytes)
    {
        _previewBytes = bytes;
        string info = "";
        bool hasEdges = true;
        OpenCvSharp.Point[][] qualityPaths = null;
        using var gray = Cv2.ImDecode(bytes, ImreadModes.Grayscale);
        using var valid = TemplateSearch.ReadMask(bytes);
        if (gray.Empty()) throw new InvalidDataException("无法读取模板图像");
        if (ShapeSelected)
        {
            int Read(string name, int fallback) => int.TryParse(_featureFields.FirstOrDefault(n => n.Name == name)?.Value, out int v) ? v : fallback;
            var outline = _featureFields.FirstOrDefault(n => n.Name == "Silhouette Only")?.BoolValue ?? true;
            var paths = TemplateSearch.ExtractContours(gray, Read("Edge Threshold", 0), Read("Min Contour Length", 10),
                outline, Read("Edge Low", 0), OutlineMode, out var selectedMode);
            paths = TemplateSearch.ClipPaths(paths, valid);
            qualityPaths = paths;
            int count = paths.SelectMany(c => c).Distinct().Count();
            hasEdges = count >= 4;
            info = hasEdges ? $"    边缘点 {count}" : "    特征不足，请调整阈值";
            if (hasEdges && OutlineMode == "AutoOutline")
                info += selectedMode switch
                {
                    "EnhancedOutline" => "    自动选用增强轮廓",
                    "AllEdges" => "    自动选用全部边缘",
                    _ => "    自动选用整体轮廓"
                };
            if (OriginalView.IsChecked != true)
            {
                using var canvas = new Mat(gray.Size(), MatType.CV_8UC3, Scalar.All(20));
                if (EdgeView.IsChecked != true) Cv2.CvtColor(gray, canvas, ColorConversionCodes.GRAY2BGR);
                if (paths.Length > 0) Cv2.Polylines(canvas, paths, false, new Scalar(96, 255, 64), Math.Max(1, gray.Width / 190));
                Cv2.ImEncode(".bmp", canvas, out bytes);
            }
        }
        else
        {
            Cv2.MeanStdDev(gray, out var average, out var deviation, valid);
            double mean = average.Val0;
            info = $"    平均灰度 {mean:0.0}    标准差 {deviation.Val0:0.0}";
            if (OriginalView.IsChecked != true) bytes = GrayPreview(gray, mean, OverlayView.IsChecked == true);
        }
        FeatureViews.Visibility = Visibility.Visible;
        var origin = TemplateOrigin.Read(_previewBytes, gray.Width, gray.Height);
        if (valid != null || origin != null)
        {
            using var canvas = Cv2.ImDecode(bytes, ImreadModes.Color);
            if (valid != null) TintExcluded(canvas, valid);
            if (origin is {} mark)
            {
                var pt = new OpenCvSharp.Point((int)mark.X, (int)mark.Y);
                int size = Math.Max(12, gray.Width / 16);
                Cv2.DrawMarker(canvas, pt, Scalar.All(255), markerSize: size, thickness: Math.Max(3, size/9));
                Cv2.DrawMarker(canvas, pt, new Scalar(0,0,255), markerSize: size, thickness: Math.Max(1, size/15));
            }
            Cv2.ImEncode(".bmp", canvas, out bytes);
        }
        GrayLegend.Visibility = !ShapeSelected && OriginalView.IsChecked != true ? Visibility.Visible : Visibility.Collapsed;
        using var stream = new MemoryStream(bytes);
        var image = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        ModelThumbnail.Source = image;
        ModelHint.Text = "";
        var quality = AssessTemplate(gray, valid, qualityPaths);
        ModelSummary.ToolTip = quality.Detail;
        ModelSummary.Text = $"模板尺寸   {image.PixelWidth} × {image.PixelHeight} px" + info;
        if (_modelFrame != null)
        {
            ConfirmModel.IsEnabled = _validDraft && hasEdges;
            TestStatus.Text = ConfirmModel.IsEnabled ? "确认创建后即可测试匹配" : "请调整选框或特征参数";
            if (!_validDraft) ModelSummary.Text += "    请保留有灰度变化的区域";
            else if (_draftOrigin != null && origin == null) ModelSummary.Text += "    原点在框外，将使用中心";
            else ModelSummary.Text += $"    中心 ({_draftRect.X + gray.Width / 2d:0.#}, {_draftRect.Y + gray.Height / 2d:0.#})";
        }
        ModelSummary.Text += "\n" + quality.Summary;
    }

    private void UpdateModel()
    {
        ResetModelView();
        var bound = _modelFile.IsBound;
        var empty = string.IsNullOrWhiteSpace(_modelFile.Value);
        _previewBytes = null;
        GrayLegend.Visibility = FeatureViews.Visibility = Visibility.Collapsed;
        ModelThumbnail.Source = null;
        ModelHint.Text = bound ? "由上游提供模板" : "点击“创建模板”后在右侧选择形状，或导入已有模板";
        ModelSummary.ToolTip = null;
        ModelSummary.Text = bound ? "已绑定模板文件" : "暂未创建模板";
        if (!bound && !empty)
        {
            try { ShowModel(File.ReadAllBytes(ModelPath)); }
            catch (Exception ex) { ModelHint.Text = "请检查模板文件或重新导入"; ModelSummary.Text = "无法预览模板"; ModelHint.ToolTip = ex.Message; }
        }
        ExportModel.IsEnabled = ModelThumbnail.Source != null;
        MaskButton.IsEnabled = ExportModel.IsEnabled && _modelFile.CanEditValue;
        CreateModel.Content = empty ? "＋  创建模板" : "重新创建模板";
        TemplateShapes.IsEnabled = CreateModel.IsEnabled = ImportButton.IsEnabled = _modelFile.CanEditValue;
        TestButton.IsEnabled = bound || !empty;
    }

    private void SetDraftMode(bool active)
    {
        ResetModelView();
        MatchInput.IsEnabled = MethodSelector.IsEnabled = SearchSettings.IsEnabled = DisplaySettings.IsEnabled = !active;
        FileSection.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        MaskButton.IsEnabled = false;
        if (active) _originalFeatures = _featureFields.Select(n => (n, n.Value)).ToArray();
        _previewBytes = null;
        GrayLegend.Visibility = FeatureViews.Visibility = Visibility.Collapsed;
        ModelActions.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        DraftActions.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        ShapeTools.Visibility = DraftActions.Visibility;
        Preview.Host.Margin = active ? new Thickness(46, 0, 0, 0) : default;
        ClearDraft();
        ConfirmModel.IsEnabled = false;
    }

    private void ClearDraft()
    {
        _selectionMask?.Dispose();
        _selectionMask = null;
        _draftMask?.Dispose();
        _draftMask = null;
        _draftOrigin = null;
        _draftRect = default;
        _validDraft = false;
    }

    private void FinishTemplateEdit()
    {
        TemplateForm.Visibility = Visibility.Visible;
        PreviewPane.IsEnabled = true;
        if (_modelFrame != null)
        {
            RenderDraft();
            return;
        }
        MatchInput.IsEnabled = MethodSelector.IsEnabled = SearchSettings.IsEnabled = DisplaySettings.IsEnabled = true;
        UpdateModel();
    }

    private void BeginModel(object sender, RoutedEventArgs e)
    {
        try
        {
            var src = _vm.Images.Get(InputIndex());
            if (src == null || src.Empty()) { TestStatus.Text = "请先加载输入图像"; return; }
            CancelRoiEditing();
            _modelFrame = src.Clone();
            Preview.ShowMat(_modelFrame);
            Preview.SetNativeOverlays(null);
            EmptyPreview.Visibility = Visibility.Collapsed;
            PreviewSlot.Text = "模板绘制 · 已冻结输入图像";
            SetDraftMode(true);
            TestStatus.Text = "框选后可编辑掩膜和原点";
            TestButton.IsEnabled = false;
            var selected = TemplateShapes.Children.OfType<System.Windows.Controls.RadioButton>()
                .First(button => button.IsChecked == true);
            StartTemplateSelection((string)selected.Tag);
        }
        catch (Exception ex) { CancelModel(sender, e); TestStatus.Text = ex.Message; }
    }

    private void ChooseTemplateShape(object sender, RoutedEventArgs e)
    {
        if (_modelFrame != null && sender is System.Windows.Controls.RadioButton { Tag: string kind })
            StartTemplateSelection(kind);
    }

    private void StartTemplateSelection(string kind)
    {
        ResetModelView();
        _validDraft = false;
        _previewBytes = null;
        ModelThumbnail.Source = null;
        ModelSummary.ToolTip = null;
        MaskButton.IsEnabled = ConfirmModel.IsEnabled = false;
        FeatureViews.Visibility = GrayLegend.Visibility = Visibility.Collapsed;
        ModelHint.Text = kind switch
        {
            "polygon2d" => "在右侧逐点单击，双击或按 Enter 闭合",
            "circle2d" => "从圆心向外拖动，松开确定半径",
            "ring2d" => "先拖出外圆，再单击确定内圆",
            "ellipse2d" => "在右侧拖动矩形框确定椭圆范围",
            _ => "在右侧拖动鼠标框选目标"
        };
        ModelSummary.Text = "绘制后可拖动控制点调整范围";
        Preview.BeginGeometryDraw(kind, PreviewModel);
    }

    private void PreviewModel(ImageGeometrySelection region)
    {
        ConfirmModel.IsEnabled = false;
        _validDraft = false;
        MaskButton.IsEnabled = false;
        _previewBytes = null;
        ModelThumbnail.Source = null;
        ModelHint.Text = "请框选有效区域";
        ModelSummary.Text = "";
        _selectionMask?.Dispose();
        _selectionMask = null;
        OpenCvSharp.Rect rect;
        if (region.Kind == "rect2d" && Math.Abs(region.Rotation) < .001)
        {
            if (!CropImageOp.TryClipRect(region.Center.X, region.Center.Y, region.Width, region.Height,
                _modelFrame.Width, _modelFrame.Height, out rect)) return;
        }
        else
        {
            // Rasterize in source coordinates so partially off-frame selections are clipped.
            using var area = new Mat(_modelFrame.Size(), MatType.CV_8UC1, Scalar.All(0));
            OpenCvSharp.Point Pixel(System.Windows.Point p) => new((int)Math.Round(p.X), (int)Math.Round(p.Y));
            switch (region.Kind)
            {
                case "circle2d":
                case "ring2d":
                    Cv2.Circle(area, Pixel(region.Start), (int)Math.Round(region.Radius), Scalar.White, -1);
                    if (region.InnerRadius > 0)
                        Cv2.Circle(area, Pixel(region.Start), (int)Math.Round(region.InnerRadius), Scalar.Black, -1);
                    break;
                case "polygon2d":
                    Cv2.FillPoly(area, new[] { region.Points.Select(Pixel).ToArray() }, Scalar.White);
                    break;
                case "ellipse2d":
                    Cv2.Ellipse(area, Pixel(region.Center), new OpenCvSharp.Size((int)Math.Round(region.Width / 2),
                        (int)Math.Round(region.Height / 2)), region.Rotation, 0, 360, Scalar.White, -1);
                    break;
                case "rect2d":
                    var box = new RotatedRect(new((float)region.Center.X, (float)region.Center.Y),
                        new((float)region.Width, (float)region.Height), (float)region.Rotation);
                    Cv2.FillConvexPoly(area, box.Points().Select(p => new OpenCvSharp.Point((int)Math.Round(p.X),
                        (int)Math.Round(p.Y))).ToArray(), Scalar.White);
                    break;
                default: throw new ArgumentException("不支持的模板选区");
            }
            rect = Cv2.BoundingRect(area);
            if (rect.Width < 2 || rect.Height < 2) return;
            using var crop = new Mat(area, rect);
            _selectionMask = crop.Clone();
        }
        if (_draftRect != rect) ResetModelView();
        _draftRect = rect;
        RenderDraft();
    }

    private void RenderDraft()
    {
        var rect = _draftRect;
        using var roi = new Mat(_modelFrame, rect);
        using var gray = Img.ToGray8(roi);
        using var edits = _draftMask == null ? null : new Mat(_draftMask, rect);
        using var combined = new Mat();
        Mat mask = _selectionMask ?? edits;
        if (_selectionMask != null && edits != null)
        {
            Cv2.BitwiseAnd(_selectionMask, edits, combined);
            mask = combined;
        }
        Cv2.MeanStdDev(gray, out _, out var deviation, mask);
        _validDraft = deviation.Val0 >= 1e-6;
        Point2d? origin = null;
        if (_draftOrigin is {} p && p.X >= rect.X && p.X < rect.Right && p.Y >= rect.Y && p.Y < rect.Bottom)
            origin = new Point2d(p.X - rect.X, p.Y - rect.Y);
        MaskButton.IsEnabled = _modelFile.CanEditValue;
        _previewBytes = EncodeTemplate(gray, mask, origin);
        RefreshThumbnail();
    }

    private void CancelModel(object sender, RoutedEventArgs e)
    {
        Preview.CancelGeometryDraw();
        _modelFrame?.Dispose();
        SetDraftMode(false);
        TestStatus.Text = "已取消创建";
        foreach (var (field, value) in _originalFeatures)
            if (field.Value != value) field.Value = value;
        _originalFeatures = [];
        _modelFrame = null;
        UpdateModel();
        RefreshPreview();
    }

    private void StoreTemplate(byte[] bytes)
    {
        var name = Path.Combine("Models", $"{Guid.NewGuid():N}.aiv2dmodel");
        var path = Path.Combine(_vm.ProjectDirectory, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        _modelFile.Value = string.IsNullOrEmpty(_vm.ProjectPath) ? path : name;
    }

    private void SaveModel(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!ConfirmModel.IsEnabled || _previewBytes == null || TemplateForm.Visibility != Visibility.Visible) return;
            StoreTemplate(_previewBytes);
            _originalFeatures = [];
            CancelModel(sender, e);
            MatchTabs.SelectedIndex = 1;
            TestStatus.Text = "模板已创建，请测试匹配";
        }
        catch (Exception ex) { TestStatus.Text = ex.Message; }
    }

    private const string ModelFilter = "模板文件 (*.aiv2dmodel)|*.aiv2dmodel";
    private void ImportModel(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = ModelFilter };
        if (dialog.ShowDialog(this) != true) return;
        _modelFile.Value = dialog.FileName;
        UpdateModel();
        if (ModelThumbnail.Source != null) MatchTabs.SelectedIndex = 1;
    }

    private void ExportTemplate(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = ModelFilter, FileName = "模板.aiv2dmodel" };
        if (dialog.ShowDialog(this) != true) return;
        try { File.Copy(ModelPath, dialog.FileName, true); }
        catch (Exception ex) { TestStatus.Text = ex.Message; }
    }
}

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

    private TemplateSearch.Training TrainPreview(Mat gray, Mat valid, byte[] template = null)
    {
        string Value(string name) => _featureFields.FirstOrDefault(n => n.Name == name)?.Value;
        int Read(string name, int fallback = 0) => int.TryParse(Value(name), out int n) ? n : fallback;
        double sigma = double.TryParse(Value("Shape Sigma"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double n) ? n : 4;
        string filter=Value("Shape Filter") ?? "Adaptive";
        double? saved=filter=="Adaptive" ? TemplateRegion.Read(template ?? _previewBytes)?.CompositeSigma : null;
        return TemplateSearch.Train(gray, valid, Read("Edge Threshold"), Read("Min Contour Length", 10),
            _featureFields.FirstOrDefault(n => n.Name == "Silhouette Only")?.BoolValue ?? true,
            Read("Edge Low"), OutlineMode, saved.HasValue ? "Gaussian" : filter, saved ?? sigma);
    }

    private void ConfigureMatchPanel(IEnumerable<ParameterGroup> groups)
    {
        MatchPanel.Visibility = IsMatchTool ? Visibility.Visible : Visibility.Collapsed;
        if (!IsMatchTool) return;
        var fields = groups.SelectMany(g => g.Items.Concat(g.AdvancedItems)).ToArray();
        TrainPolarity.ItemsSource = fields.Where(n => n.Name == "Polarity");
        MatchInput.ItemsSource = fields.Where(n => n.Name == "IM In");
        ModelFileEditor.ItemsSource = fields.Where(n => n.Name == "Model File");
        SearchFields.ItemsSource = fields.Where(n => n.Name is "Use Region" or "Region" or "Position Fix" or "Points Information");
        ResultFields.ItemsSource = fields.Where(n => n.Name is "Match Order" or "Check Count" or "Count Lower" or "Count Upper");
        ScaleFields.ItemsSource = fields.Where(n => n.Name is "Scale Search" or "Fixed Scale" or "Scale Minimum" or "Scale Maximum" or "Scale Increment" or "Joint Scale Search" or "Separate Y Scale" or "Y Scale Minimum" or "Y Scale Maximum");
        DisplayFields.ItemsSource = groups.Where(g => g.Field == "render").SelectMany(g => g.Items.Concat(g.AdvancedItems));
        var file = fields.FirstOrDefault(n => n.Name == "Model File");
        if (file == _modelFile) return;
        ReleaseTemplate();
        _modelFile = file;
        if (file == null) return;
        _matchFields = fields;
        _method = fields.FirstOrDefault(n => n.Name == "Match Method");
        _featureFields = fields.Where(n => n.Name is "Silhouette Only" or "Outline Mode" or "Shape Filter" or "Shape Sigma" or "Edge Low" or "Edge Threshold" or "Min Contour Length").ToArray();
        RefreshFeatureFields();
        foreach (var node in _featureFields) node.PropertyChanged += OnFeatureChanged;
        foreach (var node in fields.Where(n=>n.Name=="Fixed Angle Enabled")) node.PropertyChanged += AngleModeChanged;
        RefreshMethod();
        file.PropertyChanged += ModelChanged;
        UpdateModel();
        MatchTabs.SelectedItem = TrainingSettings;
    }

    private void ReleaseTemplate()
    {
        foreach (var node in _matchFields.Where(n=>n.Name=="Fixed Angle Enabled")) node.PropertyChanged -= AngleModeChanged;
        _draftTest?.Cancel();
        _tuning?.Cancel();
        ReleaseMask();
        ClearDraft();
        foreach (var node in _featureFields) node.PropertyChanged -= OnFeatureChanged;
        if (_modelFile != null) _modelFile.PropertyChanged -= ModelChanged;
        _modelFrame?.Dispose();
        _modelFrame = null;
    }

    private void ChangeMethod(object sender, RoutedEventArgs e)
    {
        if (_method == null || MethodSelector.SelectedValue is not string value || value == _method.Value) return;
        _method.Value = value;
        RefreshMethod();
        RefreshThumbnail();
        TestStatus.Text = "匹配方式已切换，请重新测试";
        if (_vm.SelectedOutputs.Count > 0) OutputTitle.Text = "上次测试结果 · 匹配方式已切换，请重新测试";
    }

    private void AngleModeChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ParameterNode.Value)) RefreshMethod();
    }

    private void RefreshMethod()
    {
        MethodSelector.SelectedValue = _method?.Value;
        EdgeView.Content = ShapeSelected ? "特征轮廓" : "灰度特征";
        TrainPolarity.Visibility = PresenceSection.Visibility = FeatureSection.Visibility = ShapeSelected ? Visibility.Visible : Visibility.Collapsed;
        ParameterNode[] Fields(params string[] keys) => keys.Join(_matchFields,k=>k,n=>n.Name,(_,n)=>n).ToArray();
        string key = ShapeSelected ? "Shape " : "";
        string angle = ShapeSelected ? "Shape " : "Gray ";
        ProfileFields.ItemsSource = Fields("Search Profile");
        ScoreFields.ItemsSource = ShapeSelected
            ? Fields("Shape Num Matches","Shape Min Score")
            : Fields("Num Matches","Min Score");
        LimitFields.ItemsSource = ShapeSelected
            ? Fields("Use Coarse Score","Shape Coarse Score","Score Clutter","Match Timeout")
            : Fields("Match Timeout");
        AngleFields.ItemsSource = _matchFields.Any(n=>n.Name=="Fixed Angle Enabled" && n.BoolValue)
            ? Fields("Fixed Angle Enabled","Fixed Angle")
            : Fields("Fixed Angle Enabled",angle+"Start Angle",angle+"End Angle",angle+"Angle Step");
        OverlapFields.ItemsSource = Fields(key+"Max Overlap","Angle Overlap");
        string[] advanced = ["Limit Levels", "Num Levels", "Sub Pixel"];
        if (ShapeSelected) advanced = ["Verify Inner Features", "Shape Retry", "Search Contrast", "Feature Grain", "Partial Match", "Allow Border", "Visible Percent", .. advanced];
        PresenceFields.ItemsSource = _matchFields.Where(n => n.Name.StartsWith("Presence ", StringComparison.Ordinal));
        OtherFields.ItemsSource = advanced.Join(_matchFields, k => k, n => n.Name, (_, n) => n).ToArray();
    }

    private string OutlineMode => _featureFields.FirstOrDefault(f => f.Name == "Outline Mode")?.Value ?? "AutoOutline";

    private void RefreshFeatureFields()
    {
        string[] names = ["Outline Mode", "Shape Filter", "Shape Sigma", "Edge Threshold", "Edge Low", "Min Contour Length"];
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
        catch (Exception ex)
        {
            ModelThumbnail.Source = null;
            ModelHint.Text = ex.Message;
            MatchState.Text = "训练参数无效";
            ConfirmModel.IsEnabled = TestButton.IsEnabled = false;
        }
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
        double selectedSigma = 0;
        string innerTip=null;
        bool hasEdges = true;
        OpenCvSharp.Point[][] qualityPaths = null;
        using var gray = Cv2.ImDecode(bytes, ImreadModes.Grayscale);
        using var valid = TemplateSearch.ReadMask(bytes);
        if (gray.Empty()) throw new InvalidDataException("无法读取模板图像");
        if (ShapeSelected)
        {
            var trained = TrainPreview(gray, valid);
            selectedSigma = trained.Sigma;
            if (trained.Interior is { Length: >0 } loops)
            {
                innerTip=trained.Missing>0 ? $"内部轮廓缺失 {trained.Missing}/{loops.Length}，建议选全部边缘" :
                    (trained.Recovered ? "已补全" : "已保留")+$" {loops.Length} 处内部轮廓";
            }
            var paths = qualityPaths = trained.Paths;
            hasEdges = trained.Count >= 4;
            string mode = trained.Mode switch
            {
                "AllEdges" => "全部边缘", "EnhancedOutline" => "增强轮廓",
                "OuterOnly" => "外轮廓", _ => "整体轮廓"
            };
            info = hasEdges ? $"    {mode} · {trained.Count} 点 · σ {trained.Sigma:0.##}"
                : "    " + TemplateSearch.NoFeatures;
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
        ShowRegionData(gray, valid, origin);
        ModelHint.Text = "";
        using var assessment = new Mat();
        TemplateSearch.Smooth(gray, assessment, selectedSigma);
        var quality = AssessTemplate(selectedSigma > 0 ? assessment : gray, valid, qualityPaths);
        if (innerTip!=null)
        {
            quality.Summary=innerTip.Contains("缺失") ? innerTip : quality.Summary.Split("    ")[0]+" · "+innerTip;
            quality.Detail=innerTip+"。"+quality.Detail;
        }
        ModelSummary.ToolTip = quality.Detail;
        ModelSummary.Text = $"{image.PixelWidth} × {image.PixelHeight} px" + (string.IsNullOrWhiteSpace(info) ? "" : "\n"+info.Trim());
        MatchState.Text = !hasEdges ? "特征不足" : _modelFrame == null ? "已训练" : "待确认训练";
        if (_modelFrame == null && !_vm.IsMultiShotProject) TestButton.IsEnabled = hasEdges;
        if (_modelFrame != null)
        {
            ConfirmModel.IsEnabled = _validDraft && hasEdges;
            TestButton.IsEnabled = ConfirmModel.IsEnabled && !_vm.IsMultiShotProject;
            TestStatus.Text = ConfirmModel.IsEnabled ? "可直接测试草稿，确认训练后保存" : "请调整选框或特征参数";
            if (!_validDraft) ModelSummary.Text += "    请保留有灰度变化的区域";
            else if (_draftOrigin != null && origin == null) ModelSummary.Text += "    原点在框外，将使用中心";
            else ModelSummary.Text += $"    中心 ({_draftRect.X + gray.Width / 2d:0.#}, {_draftRect.Y + gray.Height / 2d:0.#})";
        }
        if (hasEdges) ModelSummary.Text += "\n" + quality.Summary;
    }

    private void UpdateModel()
    {
        ResetModelView();
        var bound = _modelFile.IsBound;
        var empty = string.IsNullOrWhiteSpace(_modelFile.Value);
        _previewBytes = null;
        OriginActions.IsEnabled = false;
        DiscardComposite();
        GrayLegend.Visibility = FeatureViews.Visibility = Visibility.Collapsed;
        ModelThumbnail.Source = null;
        ModelHint.Text = bound ? "由上游提供模板" : "等待框选";
        ModelSummary.ToolTip = null;
        MatchState.Text = bound ? "已绑定模板" : "待训练";
        RegionActions.IsEnabled = _modelFile.CanEditValue;
        RegionInfo.Text = "请框选模板，或输入选区参数后应用到当前图像";
        ModelSummary.Text = bound ? "已绑定模板文件" : "暂未创建模板";
        TestButton.IsEnabled = !_vm.IsMultiShotProject && (bound || !empty);
        if (!bound && !empty)
        {
            try { ShowModel(File.ReadAllBytes(ModelPath)); }
            catch (Exception ex) { ModelHint.Text = "请检查模板文件或重新导入"; ModelSummary.Text = "无法预览模板"; ModelHint.ToolTip = ex.Message; }
        }
        ExportModel.IsEnabled = ModelThumbnail.Source != null;
        MaskButton.IsEnabled = ExportModel.IsEnabled && _modelFile.CanEditValue;
        TrainModel.IsEnabled = _previewBytes != null;
        TemplateShapes.IsEnabled = CreateModel.IsEnabled = ImportButton.IsEnabled = _modelFile.CanEditValue;
    }

    private void SetDraftMode(bool active)
    {
        ResetModelView();
        TuneSettings.IsEnabled = MatchInput.IsEnabled = !active;
        MatchImageSelector.IsEnabled = !active;
        FileSection.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        TrainingTip.Text=active ? "在右图拖动选框，松开后可直接测试草稿。" : "在右图框选一个完整目标，或直接导入已有模板。";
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
        _trainingRegion = null;
        _originAngle = 0;
        _sectorStart = 0;
        _sectorSweep = 360;
        _draftRect = default;
        _validDraft = false;
    }

    private void FinishTemplateEdit()
    {
        TrainingSettings.IsEnabled = true;
        TuneSettings.IsEnabled = _modelFrame == null;
        RegionOverview.Visibility = Visibility.Visible;
        PreviewPane.IsEnabled = true;
        MethodSelector.IsEnabled = SearchSettings.IsEnabled = DisplaySettings.IsEnabled = true;
        if (_modelFrame != null)
        {
            MatchTabs.SelectedItem = TrainingSettings;
            RenderDraft();
            return;
        }
        MatchInput.IsEnabled = MethodSelector.IsEnabled = SearchSettings.IsEnabled = DisplaySettings.IsEnabled = true;
        UpdateModel();
    }

    private void TrainCurrentTemplate(object sender, RoutedEventArgs e)
    {
        if (_modelFrame != null || _previewBytes == null) return;
        RefreshThumbnail();
        TestStatus.Text = ModelThumbnail.Source != null && TestButton.IsEnabled
            ? "已按当前参数重新训练，点击测试验证" : "请检查高级训练参数";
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
            TemplateForm.ScrollToTop();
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
        ResetDraftResults();
        ResetModelView();
        _validDraft = false;
        _previewBytes = null;
        ModelThumbnail.Source = null;
        ModelSummary.ToolTip = null;
        MaskButton.IsEnabled = ConfirmModel.IsEnabled = TestButton.IsEnabled = false;
        FeatureViews.Visibility = GrayLegend.Visibility = Visibility.Collapsed;
        ModelHint.Text = kind switch
        {
            "polygon2d" => "在右侧逐点单击，双击或按 Enter 闭合",
            "circle2d" => "从圆心向外拖动，松开确定半径",
            "ring2d" => "先拖出外圆，再单击确定内圆",
            "ellipse2d" => "在右侧拖动矩形框确定椭圆范围",
            _ => "在右侧拖动鼠标框选目标"
        };
        MatchState.Text = "在右侧绘制训练区域";
        ModelSummary.Text = "绘制后可在训练区域与原点页编辑掩膜和原点";
        SelectRegionKind(kind);
        Preview.BeginGeometryDraw(kind, PreviewModel);
    }

    private void PreviewModel(ImageGeometrySelection region)
    {
        ConfirmModel.IsEnabled = TestButton.IsEnabled = false;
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
                        Cv2.Circle(area, Pixel(region.InnerCenter), (int)Math.Round(region.InnerRadius), Scalar.Black, -1);
                    if (region.Kind == "ring2d" && _sectorSweep < 360)
                    {
                        using var sector = new Mat(area.Size(), MatType.CV_8UC1, Scalar.Black);
                        int r = (int)Math.Ceiling(region.Radius);
                        Cv2.Ellipse(sector, Pixel(region.Start), new OpenCvSharp.Size(r,r), 0,
                            _sectorStart, _sectorStart + _sectorSweep, Scalar.White, -1);
                        Cv2.BitwiseAnd(area, sector, area);
                    }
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
        _trainingRegion = region;
        if (_draftRect != rect) ResetModelView();
        _draftRect = rect;
        RenderDraft();
    }

    private void RenderDraft()
    {
        ResetDraftResults();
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
        _previewBytes = CurrentRegion().Attach(EncodeTemplate(gray, mask, null), origin);
        RefreshThumbnail();
    }

    private void CancelModel(object sender, RoutedEventArgs e)
    {
        ResetDraftResults();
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
            if (!ConfirmModel.IsEnabled || _previewBytes == null || RegionOverview.Visibility != Visibility.Visible) return;
            StoreTemplate(_previewBytes);
            _originalFeatures = [];
            CancelModel(sender, e);
            MatchTabs.SelectedItem = SearchSettings;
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
        if (ModelThumbnail.Source != null) MatchTabs.SelectedItem = SearchSettings;
    }

    private void ExportTemplate(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = ModelFilter, FileName = "模板.aiv2dmodel" };
        if (dialog.ShowDialog(this) != true) return;
        try { File.Copy(ModelPath, dialog.FileName, true); }
        catch (Exception ex) { TestStatus.Text = ex.Message; }
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AiVisionStudio.Algorithm.Impl;
using P = System.Windows.Point;

namespace AiVisionStudio.Views;

public partial class ParamsWindow
{
    private ImageGeometrySelection _trainingRegion;
    private TemplateRegion _loadedRegion;
    private double _originAngle, _sectorStart, _sectorSweep = 360;
    private bool _readingRegion;

    private TemplateRegion CurrentRegion()
    {
        var g = _trainingRegion;
        bool circular = g.Kind is "ring2d" or "circle2d";
        var center = circular ? g.Start : g.Center;
        return new(g.Kind, center.X, center.Y, circular ? 2*g.Radius : g.Width,
            circular ? 2*g.Radius : g.Height, g.Rotation, g.InnerRadius,
            g.Points.SelectMany(p => new[] { p.X, p.Y }).ToArray(), _draftRect.X, _draftRect.Y,
            _originAngle, _sectorStart, _sectorSweep, InnerX:g.InnerOffset.X, InnerY:g.InnerOffset.Y);
    }

    private void SelectRegionKind(string kind)
    {
        _readingRegion = true;
        TrainKind.SelectedValue = kind;
        _readingRegion = false;
        UpdateRegionFields();
    }

    private void UpdateRegionFields()
    {
        string kind = TrainKind.SelectedValue as string;
        bool ring = kind == "ring2d", radial = ring || kind == "circle2d";
        RoiBounds.Visibility = kind == "polygon2d" ? Visibility.Collapsed : Visibility.Visible;
        RoiVertices.Visibility = kind == "polygon2d" ? Visibility.Visible : Visibility.Collapsed;
        RoiWidthLabel.Text = radial ? "外半径 (px)" : "宽度 (px)";
        RoiHeightLabel.Text = ring ? "内半径 (px)" : "高度 (px)";
        RoiH.IsEnabled = kind != "circle2d";
        RoiRotation.IsEnabled = !radial;
        SectorFields.Visibility = ring ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RegionKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_readingRegion || !IsLoaded) return;
        UpdateRegionFields();
        if (_modelFrame != null && TrainKind.SelectedValue is string kind)
            StartTemplateSelection(kind);
    }

    // Older ring models stored only the crop and its alpha channel. Recover the
    // source offset only when both the mask and a unique pixel-exact crop agree.
    private TemplateRegion RecoverRing(OpenCvSharp.Mat crop, OpenCvSharp.Mat mask)
    {
        if (mask==null || crop.Width!=crop.Height || crop.Width%2==0 || crop.Width<5) return null;
        int radius=crop.Width/2;
        using var expected=new OpenCvSharp.Mat(mask.Size(),mask.Type(),OpenCvSharp.Scalar.Black);
        OpenCvSharp.Cv2.Circle(expected,new(radius,radius),radius,OpenCvSharp.Scalar.White,-1);
        using var difference=new OpenCvSharp.Mat();
        OpenCvSharp.Cv2.Absdiff(expected,mask,difference);
        var hole=OpenCvSharp.Cv2.BoundingRect(difference);
        if (hole.Width!=hole.Height || hole.Width%2==0) return null;
        int inner=hole.Width/2, cx=hole.X+inner, cy=hole.Y+inner;
        OpenCvSharp.Cv2.Circle(expected,new(cx,cy),inner,OpenCvSharp.Scalar.Black,-1);
        if (OpenCvSharp.Cv2.Norm(mask,expected,OpenCvSharp.NormTypes.L1)!=0) return null;
        var input=_vm.Images.Get(InputIndex());
        if (input==null || input.Empty() || input.Width<crop.Width || input.Height<crop.Height) return null;
        using var gray=Img.ToGray8(input);
        using var scores=new OpenCvSharp.Mat();
        OpenCvSharp.Cv2.MatchTemplate(gray,crop,scores,OpenCvSharp.TemplateMatchModes.SqDiff);
        OpenCvSharp.Cv2.MinMaxLoc(scores,out _,out _,out var pos,out _);
        using var sample=new OpenCvSharp.Mat(gray,new OpenCvSharp.Rect(pos,crop.Size()));
        if (OpenCvSharp.Cv2.Norm(sample,crop,OpenCvSharp.NormTypes.L1)!=0) return null;
        scores.Set(pos.Y,pos.X,float.MaxValue);
        OpenCvSharp.Cv2.MinMaxLoc(scores,out double next,out _);
        if (next<crop.Total()) return null;
        return new("ring2d",pos.X+radius,pos.Y+radius,2*radius,2*radius,0,inner,[],pos.X,pos.Y,InnerX:cx-radius,InnerY:cy-radius);
    }

    private void RegionKeyDown(object sender,KeyEventArgs e)
    {
        if (e.Key!=Key.Enter || e.OriginalSource is not TextBox field || field==RoiVertices) return;
        e.Handled=true;
        ApplyTrainingRegion(sender,e);
    }

    private void ShowRegionData(OpenCvSharp.Mat crop, OpenCvSharp.Mat mask, OpenCvSharp.Point2d? origin)
    {
        int w=crop.Width,h=crop.Height;
        var r = TemplateRegion.ReadOrCrop(_previewBytes,w,h);
        if (r==null && _modelFrame==null) r=RecoverRing(crop,mask);
        _loadedRegion=r;
        _originAngle = r?.Angle ?? 0;
        _sectorStart = r?.Start ?? 0;
        _sectorSweep = r?.Sweep ?? 360;
        RegionInfo.Text = r == null || r.Kind == "legacy"
            ? "旧模板缺少原图坐标。以下为裁剪图尺寸，应用时按当前输入图重新取样。"
            : $"原图坐标 · 裁剪左上角 ({r.Left}, {r.Top}) · {w} × {h} px";
        bool legacy = r == null || r.Kind == "legacy";
        SelectRegionKind(legacy ? "rect2d" : r.Kind);
        _readingRegion = true;
        void Set(TextBox box, double value) => box.Text = value.ToString("0.###");
        Set(RoiX, legacy ? w/2d : r.X);
        Set(RoiY, legacy ? h/2d : r.Y);
        Set(RoiW, legacy ? w : r.Kind is "ring2d" or "circle2d" ? r.Width/2 : r.Width);
        Set(RoiH, legacy ? h : r.Kind == "ring2d" ? r.Inner : r.Height);
        Set(RoiRotation, r?.Rotation ?? 0);
        Set(HoleX,r?.InnerX ?? 0);
        Set(HoleY,r?.InnerY ?? 0);
        Set(SectorStart, _sectorStart);
        Set(SectorEnd, _sectorStart + _sectorSweep);
        RoiVertices.Text = r == null ? "" : string.Join(Environment.NewLine,
            r.Vertices.Chunk(2).Select(pair => $"{pair[0]:0.###} {pair[1]:0.###}"));
        Set(BaseX, origin?.X ?? w/2d);
        Set(BaseY, origin?.Y ?? h/2d);
        Set(BaseAngle, _originAngle);
        OriginActions.IsEnabled = _modelFile.CanEditValue;
        _readingRegion = false;
    }

    private static double Coordinate(TextBox box)
    {
        if (!double.TryParse(box.Text, out double n) || !double.IsFinite(n) || Math.Abs(n) > 1000000)
            throw new ArgumentException("请输入有效坐标或尺寸");
        return n;
    }

    private void ApplyTrainingRegion(object sender, RoutedEventArgs e)
    {
        if (_readingRegion || !_modelFile.CanEditValue) return;
        try
        {
            var kind = (string)TrainKind.SelectedValue;
            ImageGeometrySelection g;
            if (kind == "polygon2d")
            {
                var points = RoiVertices.Text.Split(['\r','\n'], StringSplitOptions.RemoveEmptyEntries).Select(line =>
                {
                    var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length != 2 || !double.TryParse(parts[0],out double x) || !double.TryParse(parts[1],out double y)
                        || !(Math.Abs(x)<=1000000 && Math.Abs(y)<=1000000)) throw new ArgumentException("每行输入一对 X Y 坐标，用空格隔开");
                    return new P(x,y);
                }).ToArray();
                if (points.Length is < 3 or > 2048) throw new ArgumentException("多边形需要 3 到 2048 个顶点");
                g = new(kind, points[0], points[^1]) { Points = points };
            }
            else
            {
                double x=Coordinate(RoiX), y=Coordinate(RoiY), w=Coordinate(RoiW), h=kind=="circle2d"?0:Coordinate(RoiH);
                if (w < 1 || h < 0 || (kind=="ring2d" && h>=w)) throw new ArgumentException("尺寸或半径无效");
                g = kind is "circle2d" or "ring2d" ? new(kind,new(x,y),new(x+w,y)) { InnerRadius=h, InnerOffset=kind=="ring2d"?new(Coordinate(HoleX),Coordinate(HoleY)):default }
                    : new(kind,new(x-w/2,y-h/2),new(x+w/2,y+h/2)) { Rotation=Coordinate(RoiRotation) };
            }
            double start=kind=="ring2d"?Coordinate(SectorStart):0;
            double sweep=kind=="ring2d"?Coordinate(SectorEnd)-start:360;
            if (sweep<=0 || sweep>360) throw new ArgumentException("终止角度应大于起始角度，跨度最多 360°");
            if (_modelFrame == null)
            {
                double baseAngle=_originAngle;
                var previous=_previewBytes;
                var stored=_loadedRegion;
                BeginModel(sender, e);
                _originAngle=baseAngle;
                if (previous!=null)
                {
                    using var old=OpenCvSharp.Cv2.ImDecode(previous,OpenCvSharp.ImreadModes.Grayscale);
                    var mark=TemplateOrigin.Read(previous,old.Width,old.Height);
                    if (mark.HasValue && stored!=null && stored.Kind!="legacy")
                        _draftOrigin=new(stored.Left+mark.Value.X,stored.Top+mark.Value.Y);
                }
                if (_modelFrame == null) return;
            }
            Preview.BeginGeometryEdit(g, PreviewModel);
            _sectorStart=start;
            _sectorSweep=sweep;
            PreviewModel(g);
            if (_previewBytes == null) throw new ArgumentException("区域与训练图像没有足够的交集");
        }
        catch(Exception ex) { RegionInfo.Text = ex.Message; }
    }

    private void SaveBase(object sender, RoutedEventArgs e)
    {
        if (_previewBytes == null || !_modelFile.CanEditValue || ModelThumbnail.Source == null) return;
        try
        {
            int w=((System.Windows.Media.Imaging.BitmapSource)ModelThumbnail.Source).PixelWidth;
            int h=((System.Windows.Media.Imaging.BitmapSource)ModelThumbnail.Source).PixelHeight;
            double x=Coordinate(BaseX), y=Coordinate(BaseY), angle=Coordinate(BaseAngle);
            if (x<0 || x>=w || y<0 || y>=h || Math.Abs(angle)>360)
                throw new ArgumentException($"原点范围 0 ≤ X < {w}，0 ≤ Y < {h}，角度 ±360°");
            OpenCvSharp.Point2d? origin=x==w/2d && y==h/2d ? null : new(x,y);
            _originAngle=angle;
            if (_modelFrame != null)
            {
                _draftOrigin=origin.HasValue ? new(x+_draftRect.X,y+_draftRect.Y) : null;
                RenderDraft();
            }
            else
            {
                var r=_loadedRegion ?? TemplateRegion.ReadOrCrop(_previewBytes,w,h)
                    ?? new TemplateRegion("legacy",0,0,w,h,0,0,[],0,0);
                StoreTemplate((r with { Angle=angle }).Attach(_previewBytes, origin));
            }
            TestStatus.Text=_modelFrame == null ? "原点已保存，请重新运行" : "原点已应用到训练草稿";
        }
        catch(Exception ex) { RegionInfo.Text=ex.Message; }
    }

    private void CenterBase(object sender, RoutedEventArgs e)
    {
        if (ModelThumbnail.Source is not System.Windows.Media.Imaging.BitmapSource image) return;
        BaseX.Text=(image.PixelWidth/2d).ToString();
        BaseY.Text=(image.PixelHeight/2d).ToString();
        BaseAngle.Text="0";
        SaveBase(sender,e);
    }
}

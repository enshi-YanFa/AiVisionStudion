using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Media3D;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Views;

public partial class ParamsWindow
{
    private string _roiOperation;
    private string[] _roiPath;
    private bool _committingRoi;
    private bool _roiRefreshQueued;
    private int InputIndex()=>_vm.SelectedPreviewInput().Slot;
    private int PreviewIndex()
    {
        // A binding may resolve to a slot only after acquisition. -1 means follow the bound image.
        if (_previewIndex == -1 || (!_previewIndex.HasValue && _previewEditedInput))
            return InputIndex();
        return _previewIndex ?? _vm.GetSelectedPreviewIndex();
    }
    private static readonly (string Kind,string Label)[] ImageRoiKinds=[("rect2d","矩形"),("circle2d","圆形"),("ellipse2d","椭圆"),("ring2d","圆环"),("polygon2d","多边形")];
    private static readonly (string Kind,string Label)[] CloudRoiKinds=[("box","长方体"),("orientedbox","旋转长方体"),("cylinderbox","圆柱"),("window2d","矩形截面"),("circlewindow2d","圆形截面"),("polygon2d","多边形截面")];

    private CloudRoiReference RoiReference()
    {
        var p=ParamBag.FromYaml(_vm.SelectedOperation.ParametersRaw as YamlNode,null,_vm.HmiContext);
        var group=p.Group("Reference");
        double V(string key)=>group?.TryGetValue(key,out var v)==true?Convert.ToDouble(v,CultureInfo.InvariantCulture):0;
        return new(new Point3D(V("X"),V("Y"),V("Z")),new Vector3D(V("X Angle"),V("Y Angle"),V("Z Angle")));
    }
    private ImageRoiTransform RoiImageTransform()=>ImageRoiTransform.From(_roiPath?.FirstOrDefault()==Algorithm.Impl.BoxSearch.Region
        ? new ParamBag() : ParamBag.FromYaml(_vm.SelectedOperation.ParametersRaw as YamlNode,null,_vm.HmiContext));
    private void CommitImageRoi(ImageGeometrySelection selection)=>CommitRoi(selection.Kind,GeometryParameterDrawing.Patch(RoiImageTransform().ToLocal(selection)));
    private void CancelRoiEditing()
    {
        ClearPairPreview();
        Preview.CancelGeometryDraw();Preview.CancelCloudGeometryDraw();_roiOperation=null;_roiPath=null;
    }
    private bool FinishRoiBeforeTest()
    {
        if (_pairSession!=null) { SetPairNote("请先完成选取，或按 Esc 取消"); return false; }
        if (OriginEditor.Visibility == System.Windows.Visibility.Visible) { TestStatus.Text = "请先保存或取消原点编辑"; return false; }
        if (_maskPixels != null) { TestStatus.Text = "请先保存或取消掩膜编辑"; return false; }
        if (_modelFrame != null) { TestStatus.Text = "请先确认或取消创建模板"; return false; }
        if(Preview.IsCreatingGeometry||Preview.IsCreatingCloudGeometry)
        {TestStatus.Text="请先完成 ROI 绘制，或按 Esc 取消后再保存/测试";return false;}
        CancelRoiEditing();return true;
    }
    private void CommitRoi(string kind,YamlMappingNode patch)
    {
        if(_vm.SelectedOperation?.Uuid!=_roiOperation)throw new InvalidOperationException("当前工具已切换，请重新开始绘制");
        _committingRoi=true;
        try
        {
            if(_roiPath==null)_roiPath=_vm.AppendRoiGeometry(kind,patch).Path.ToArray();
            else
            {
                var target=_vm.FindParameterNode(_roiOperation,_roiPath)??throw new InvalidOperationException("ROI 已被删除，请重新选择");
                target.CommitObject(target,patch);
            }
            TestStatus.Text="ROI 已更新 · 拖动调整 · 点击测试应用";
            if (_roiPath?.FirstOrDefault()==Algorithm.Impl.BoxSearch.Region) OnBoxParametersChanged();
        }
        catch(Exception ex){TestStatus.Text=ex.Message;throw;}
        finally{_committingRoi=false;}
    }
    public bool BeginNewRoiDrawing(string kind)
    {
        try
        {
            if(!_vm.CanEdit)throw new InvalidOperationException("请先停止运行");
            if (IsFrameMean && kind=="rect2d")
            {
                CancelRoiEditing();
                StartFrameDrawing(false);
                return true;
            }
            var cloud=_vm.SelectedOperation?.Driver=="CreateROI";
            if(!cloud&&_vm.SelectedOperation?.Driver!="Basic Create ROI")throw new InvalidOperationException("请先添加创建 ROI 工具");
            if(!(cloud?CloudRoiKinds:ImageRoiKinds).Any(k=>k.Kind==kind))throw new ArgumentException("不支持的 ROI 类型");
            // ROI drawing must target IM In, even if an earlier tool result is being previewed.
            _previewIndex=InputIndex();_previewIsCloud=cloud;RefreshPreview();
            if(cloud&&!Preview.HasCloud||!cloud&&!Preview.HasImage)throw new InvalidOperationException(cloud?"请先加载 3D 点云":"请先加载 2D 图像");
            CancelRoiEditing();_roiOperation=_vm.SelectedOperation.Uuid;
            if(cloud)Preview.BeginCloudGeometryDraw(kind,s=>CommitRoi(s.Kind,GeometryParameterDrawing.Patch(s)),RoiReference());
            else Preview.BeginGeometryDraw(kind,CommitImageRoi);
            TestStatus.Text=kind=="polygon2d"?"逐点单击，双击/Enter 完成 · Esc 取消":kind=="ring2d"?"先拖外圆，再单击确定内圆 · Esc 取消":"拖动绘制 ROI · Esc 取消";
            return true;
        }
        catch(Exception ex){TestStatus.Text=ex.Message;return false;}
    }
    public bool BeginParameterDrawing(ParameterNode requested)
    {
        try
        {
            if(!_vm.CanEdit)throw new InvalidOperationException("请先停止运行");
            var node=GeometryParameterDrawing.Target(_vm.FindParameterNode(requested.OperationId,requested.Path));
            var kind=GeometryParameterDrawing.Kind(node)??throw new InvalidOperationException("此参数暂不能手绘或已绑定");
            var cloud=GeometryParameterDrawing.IsCloudKind(kind)||_vm.Is3DTool&&kind=="polygon2d";
            if (_vm.SelectedOperation.Driver == "3D ModelTraining")
            {
                _previewIndex = InputIndex(); _previewIsCloud = true; RefreshPreview();
            }
            else if (MainViewModel.IsDeepLearningInspection(_vm.SelectedOperation.Driver) || node.Path.FirstOrDefault()==Algorithm.Impl.BoxSearch.Region)
            {
                _previewIndex = InputIndex(); _previewIsCloud = false; RefreshPreview();
            }
            if(cloud&&!Preview.HasCloud||!cloud&&!Preview.HasImage)throw new InvalidOperationException(cloud?"请先加载 3D 点云":"请先加载 2D 图像");
            CancelRoiEditing();_roiOperation=node.OperationId;_roiPath=node.Path.ToArray();
            if(cloud)
            {
                var initial=GeometryParameterDrawing.ReadCloud(node);var reference=RoiReference();
                if(initial==null)Preview.BeginCloudGeometryDraw(kind,s=>CommitRoi(s.Kind,GeometryParameterDrawing.Patch(s)),reference);
                else Preview.BeginCloudGeometryEdit(initial,s=>CommitRoi(s.Kind,GeometryParameterDrawing.Patch(s)),reference);
            }
            else
            {
                var initial=GeometryParameterDrawing.ReadImage(node);
                if(initial==null)Preview.BeginGeometryDraw(kind,CommitImageRoi);
                else Preview.BeginGeometryEdit(RoiImageTransform().ToImage(initial),CommitImageRoi);
            }
            TestStatus.Text="左键拖动 ROI 或控制点 · Esc 退出编辑";return true;
        }
        catch(Exception ex){TestStatus.Text=ex.Message;return false;}
    }
    private void RefreshEditedRoi()
    {
        if(_closed||_committingRoi||_roiPath==null||_vm.HasParameterErrors||!Dispatcher.CheckAccess()||Preview.IsCreatingGeometry||Preview.IsCreatingCloudGeometry)return;
        if(!Preview.IsDrawingGeometry&&!Preview.IsDrawingCloudGeometry)return;
        var node=_vm.FindParameterNode(_roiOperation,_roiPath);
        if(GeometryParameterDrawing.Target(node)==null){CancelRoiEditing();return;}
        var focus=Keyboard.FocusedElement;
        BeginParameterDrawing(node);
        if(focus is UIElement element&&element.IsVisible)Keyboard.Focus(focus);
    }
    private void QueueEditedRoiRefresh()
    {
        if(_roiRefreshQueued||_closed)return;
        _roiRefreshQueued=true;
        Dispatcher.InvokeAsync(()=>
        {
            _roiRefreshQueued=false;
            if(_closed)return;
            var input=InputIndex();
            if(_renderedInputIndex.HasValue&&_renderedInputIndex!=input)
            {
                _renderedInputIndex=input;_previewEditedInput=!_vm.IsRunning;CancelRoiEditing();
            }
            if(_renderedPreviewIndex.HasValue&&_renderedPreviewIndex!=PreviewIndex())
            {CancelRoiEditing();RefreshPreview();return;}
            if (IsFrameMean && !_vm.HasParameterErrors && !Preview.IsCreatingGeometry)
            {
                if (Preview.IsDrawingGeometry) CancelRoiEditing();
                Preview.ShowGeometrySelection(_showOverlays && (!IsReconstruction || PreviewIndex()==input) ? FrameSelection() : null);
                if (PreviewIndex()==input) PreviewFrameCrop();
            }
            RefreshEditedRoi();
        },System.Windows.Threading.DispatcherPriority.Background);
    }
    private bool IsFrameMean => _vm.SelectedOperation?.Driver == Algorithm.Impl.ImageFrameMeanOp.DriverName;

    private ImageGeometrySelection FrameSelection()
    {
        var p=ParamBag.FromYaml(_vm.SelectedOperation.ParametersRaw as YamlNode,null,_vm.HmiContext);
        if (!p.Bool("FrameROI")) return null;
        double x=p.Int("FrameX"), y=p.Int("FrameY");
        return new ImageGeometrySelection("rect2d",new Point(x,y),
            new Point(x+p.Int("FrameWidth",256),y+p.Int("FrameHeight",256)));
    }

    private void StartFrameDrawing(bool edit)
    {
        _previewIndex=-1; // Follow IM In if the input slot changes after drawing.
        _previewIsCloud=false;
        RefreshPreview();
        if (!Preview.HasImage) throw new InvalidOperationException("请先加载首帧图像");
        _roiOperation=_vm.SelectedOperation.Uuid;
        void Commit(ImageGeometrySelection rect)
        {
            if (_vm.SelectedOperation?.Uuid!=_roiOperation) throw new InvalidOperationException("请重新选择工具");
            _committingRoi=true;
            try
            {
                _vm.SetFrameRegion(new OpenCvSharp.Rect((int)Math.Min(rect.Start.X,rect.End.X),
                    (int)Math.Min(rect.Start.Y,rect.End.Y),(int)rect.Width,(int)rect.Height));
                TestStatus.Text=IsReconstruction ? "已更新重建区域" : "已更新选框，可在左侧选择 ROI 用途";
                PreviewFrameCrop();
            }
            finally { _committingRoi=false; }
        }
        if (edit) Preview.BeginGeometryEdit(FrameSelection(),Commit,true);
        else Preview.BeginGeometryDraw("rect2d",Commit,true);
        TestStatus.Text="拖动绘制或调整矩形，Esc 退出编辑";
    }

    private void FrameMenu(ContextMenu menu)
    {
        void Add(string label, Action action)
        {
            var item=new MenuItem{ Header=label, IsEnabled=_vm.CanEdit };
            item.Click+=(_,_)=>{
                try { CancelRoiEditing(); action(); }
                catch(Exception ex) { TestStatus.Text=ex.Message; }
            };
            menu.Items.Add(item);
        }
        Add(IsReconstruction ? "绘制工件重建区域" : "绘制帧平均 ROI",()=>BeginNewRoiDrawing("rect2d"));
        if (FrameSelection()!=null)
        {
            Add("调整帧平均 ROI",()=>StartFrameDrawing(true));
            Add("查看首帧 ROI",()=>{ CancelRoiEditing(); _previewIndex=-1; _previewIsCloud=false; RefreshPreview(); });
            Add(IsReconstruction ? "清除重建区域" : "清除 ROI，恢复全图",()=>{ _vm.SetFrameRegion(null); RefreshPreview(); });
        }
    }

    private void OnDrawGeometryMenu(object sender,RoutedEventArgs e)
    {
        var menu=new ContextMenu{PlacementTarget=sender as FrameworkElement};
        if (IsFrameMean) FrameMenu(menu);
        if(_vm.SelectedOperation?.Driver is "Basic Create ROI" or "CreateROI")
        {
            foreach(var shape in _vm.SelectedOperation.Driver=="CreateROI"?CloudRoiKinds:ImageRoiKinds)
            {
                var item=new MenuItem{Header="新建 "+shape.Label+" ROI",IsEnabled=_vm.CanEdit};
                item.Click+=(_,_)=>BeginNewRoiDrawing(shape.Kind);menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());
        }
        void Add(ParameterNode node)
        {
            if(!node.IsVisible)return;
            if(GeometryParameterDrawing.Kind(node)!=null)
            {
                var item=new MenuItem{Header="编辑 "+node.PathLabel,IsEnabled=_vm.CanEdit};
                item.Click+=(_,_)=>BeginParameterDrawing(node);menu.Items.Add(item);
            }
            else foreach(var child in node.Children)Add(child);
        }
        foreach(var node in _vm.ParameterGroups.SelectMany(g=>g.Items.Concat(g.AdvancedItems)))Add(node);
        if(menu.Items.Count==0)menu.Items.Add(new MenuItem{Header="请先启用区域参数，或添加创建 ROI 工具",IsEnabled=false});
        if(Preview.IsDrawingGeometry||Preview.IsDrawingCloudGeometry)
        {
            var done=new MenuItem{Header="结束 ROI 编辑"};done.Click+=(_,_)=>{CancelRoiEditing(); if(IsFrameMean) RefreshPreview();};menu.Items.Add(done);
        }
        menu.IsOpen=true;
    }
}

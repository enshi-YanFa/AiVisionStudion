using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;
using Point = System.Windows.Point;
using Window = System.Windows.Window;

namespace AiVisionStudio.Views;

public partial class ParamsWindow
{
    private sealed class PairSession(string id, bool circles, int[] targets, string mode, double? scale)
    {
        internal readonly string Id=id;
        internal readonly bool Circles=circles;
        internal readonly int[] Targets=targets;
        internal readonly string Mode=mode;
        internal readonly double? Scale=scale;
        internal readonly CancellationTokenSource Cancel=new();
        internal readonly PairFeature[] Selected=new PairFeature[2];
        internal int Count;
        internal int Next => Targets[Count];
        internal PairFeature Hover;
        internal PairEdgeFinder.Picker Picker;
        internal Mat Gray;
        internal Point? RightStart;
        internal bool RightDragged;
        internal ModifierKeys RightModifiers;
        internal System.Windows.Media.Matrix PanOrigin;
    }

    private PairSession _pairSession;
    private NativeOverlay2D _pairMarks;
    private bool _writingPair, _pairShowing;
    private static bool IsPairTool(string driver) => driver is DistancePair.Circles or DistancePair.Lines;
    private bool PairCircles => _vm.SelectedOperation?.Driver==DistancePair.Circles;

    private void InitializePairPicking()
    {
        _vm.PairParametersChanged+=OnPairParametersChanged;
        Preview.PreviewMouseDown+=PairDown;
        Preview.PreviewMouseUp+=PairUp;
        Preview.PreviewMouseMove+=PairMove;
        Preview.Host.MouseLeave+=(_,_)=>HoverPair(null);
        Preview.LostMouseCapture+=(_,_)=> { if (_pairSession!=null) _pairSession.RightStart=null; };
        Preview.Mat.Changed+=(_,_)=>HoverPair(null);
    }

    private void DisposePairPicking()
    {
        _vm.PairParametersChanged-=OnPairParametersChanged;
        ClearPairPreview();
    }

    private void ConfigurePairBar()
    {
        bool active=IsPairTool(_vm.SelectedOperation?.Driver);
        PairBar.Visibility=active ? Visibility.Visible : Visibility.Collapsed;
        if (!active) return;
        if (_pairMarks==null)
        {
            _pairMarks=new NativeOverlay2D {ImageTransform=Preview.Mat};
            Preview.Host.Children.Add(_pairMarks);
        }
        if (!_pairShowing && _pairSession==null) PairSourceNote();
    }

    private void SetPairNote(string text)
    {
        PairNote.Text=text;
        PairNote.ToolTip=text;
    }

    private void PairSourceNote()
    {
        if (_closed || !IsPairTool(_vm.SelectedOperation?.Driver)) return;
        var bag=_vm.TryPairParameters(out var error);
        if (bag==null) { SetPairNote(error); return; }
        string State(int n)
        {
            string name=DistancePair.Name(PairCircles,n);
            if (DistancePair.HasBinding(bag,DistancePair.Key(bag,PairCircles,n))) return name+" 已绑定";
            if (DistancePair.HasBinding(bag,DistancePair.Find(n))) return name+" 查找开关已绑定";
            return name+(bag.Bool(DistancePair.Find(n)) ? " 逐帧查找" : " 参数输入");
        }
        SetPairNote(State(1)+"    "+State(2));
    }

    private void OnPairParametersChanged()
    {
        if (_writingPair || _closed || _pairMarks==null) return;
        ClearPairPreview();
        PairSourceNote();
        if (!_vm.IsMultiShotProject && _vm.CanEdit && _vm.SelectedOperation?.State==OpState.None)
        {
            TestStatus.Text="";
            TestStatus.ToolTip=null;
        }
    }

    private void OnPairBindMenu(object sender, RoutedEventArgs e) => PairMenu(sender,true);
    private void OnPairPickMenu(object sender, RoutedEventArgs e) => PairMenu(sender,false);
    private void PairMenu(object sender, bool bind)
    {
        if (!_vm.CanEdit) return;
        var menu=new ContextMenu();
        var bag=_vm.TryPairParameters(out _);
        foreach (int n in new[] {1,2})
        {
            string name=DistancePair.Name(PairCircles,n);
            string key=DistancePair.Input(PairCircles,n);
            var node=_vm.FindParameterNode(_vm.SelectedOperation.Uuid,[key]);
            if (node==null) continue;
            bool bound=bag==null || DistancePair.HasBinding(bag,DistancePair.Key(bag,PairCircles,n));
            var item=new MenuItem {
                Header=bind ? name+"   ·   "+(node.IsBound ? node.BindingLabel : bound ? "部分坐标已绑定" : "绑定参数…")
                    : "只查找"+name+(bound ? "（已绑定）" : ""),
                IsEnabled=bind || !bound
            };
            if (bind) item.Click+=(_,_)=>OpenParameterBinding(node);
            else item.Click+=async (_,_)=>await BeginPairPick(n);
            menu.Items.Add(item);
        }
        OpenMenu(menu,sender);
    }

    private async void OnPairFind(object sender, RoutedEventArgs e)
    {
        if (_pairSession!=null) ClearPairPreview();
        else await BeginPairPick(0);
    }

    private async Task BeginPairPick(int only)
    {
        PairSession session=null;
        Mat gray=null;
        try
        {
            Keyboard.ClearFocus();
            if (!_vm.CanEdit || !_vm.ApplyParameters()) throw new InvalidOperationException("请先停止运行并修正输入参数");
            CancelRoiEditing();
            var bag=_vm.GeometryParameters();
            bool circles=PairCircles;
            var targets=new[] {1,2}.Where(n=>(only==0 || n==only) &&
                !DistancePair.HasBinding(bag,DistancePair.Key(bag,circles,n))).ToArray();
            if (targets.Length==0) throw new InvalidOperationException("目标已绑定，请先解除需要查找的绑定");
            var input=_vm.SelectedPreviewInput();
            var source=input.Slot<0 ? input.Image : _vm.Images.Get(input.Slot);
            if (source==null || source.IsDisposed || source.Empty()) throw new InvalidOperationException("输入图层没有图像，请先采集或加载图片");
            _previewIndex=null; _previewEditedInput=true; _previewIsCloud=false;
            if (_renderedPreviewIndex!=input.Slot || !Preview.HasImage || _previewRefresh!=null) RefreshPreview();
            if (!Preview.HasImage || Preview.HasProfile) throw new InvalidOperationException("请切换到有效的二维输入图像");
            Preview.MeasurementEnabled=false;
            int contrast=bag.Int(DistancePair.Contrast,12), range=bag.Int(DistancePair.Range);
            PairEdgeFinder.Validate(range,contrast);
            string mode=circles ? null : bag.Str(DistancePair.Mode,DistancePair.Baseline);
            if (!circles && mode is not (DistancePair.Shortest or DistancePair.Baseline))
                throw new ArgumentException("线距方式无效，请重新选择。");
            session=new(_vm.SelectedOperation.Uuid,circles,targets,mode,FieldMeasurement.ScaleFor(source));
            _pairSession=session;
            _pairShowing=true;
            HidePreviousPair();
            PairFind.Content="取消选取";
            Preview.Host.Cursor=Cursors.Cross;
            SetPairNote(circles ? "正在识别圆边…" : "正在识别直边…");
            TestStatus.Text="右键撤回 · Ctrl + 右拖平移";
            TestStatus.ToolTip="右键单击撤回上一个目标，按住 Ctrl 并拖动右键平移，滚轮缩放，Esc 取消本次选取。";
            // Own the snapshot independently: a preview refresh can release the original image.
            gray=Img.ToGray8(source);
            var token=session.Cancel.Token;
            var candidates=await Task.Run(()=>PairEdgeFinder.Candidates(gray,circles,contrast,token),token);
            if (_pairSession!=session || token.IsCancellationRequested) return;
            session.Gray=gray; gray=null;
            session.Picker=new(session.Gray,candidates,contrast,range);
            if (targets.Length==1)
            {
                int other=3-targets[0];
                try
                {
                    var fixedFeature=DistancePair.Read(bag,circles,other);
                    session.Selected[other-1]=DistancePair.Search(bag,circles,other)
                        ? PairEdgeFinder.Refine(session.Gray,fixedFeature,range,contrast,token)
                        : fixedFeature;
                }
                catch (ArgumentException) { } // This side may still be unconfigured or waiting for upstream results.
            }
            ShowPair(session);
            if (candidates.Targets.Count==0) SetPairNote("未识别到清晰边缘，请放大目标或调整最小对比度");
            else if (Preview.Host.IsMouseOver) PickPairAt(Mouse.GetPosition(Preview.Host),false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (session!=null && _pairSession!=session) return;
            ClearPairPreview();
            SetPairNote(ex.GetBaseException().Message);
        }
        finally { gray?.Dispose(); }
    }

    private void HidePreviousPair()
    {
        int index=Preview.ViewIndex;
        Preview.SetNativeOverlays(_showOverlays ? _vm.NativeOverlays.Where(o=>(o.ViewIndex<0 || o.ViewIndex==index) &&
            !Equals(o.Values.GetValueOrDefault("_owned_operation"),_vm.SelectedOperation?.Uuid)) : null);
    }

    private void EndPairPick()
    {
        var s=_pairSession;
        if (s==null) return;
        _pairSession=null;
        s.Cancel.Cancel(); s.Cancel.Dispose();
        s.Gray?.Dispose();
        if (s.RightStart.HasValue && Preview.IsMouseCaptured) Preview.ReleaseMouseCapture();
        Preview.Host.Cursor=null;
        PairFind.Content="直接查找";
        TestStatus.Text=_vm.IsMultiShotProject ? "联机测试已禁用" : "";
        TestStatus.ToolTip=_vm.IsMultiShotProject ? MainViewModel.MultiShotTestNotice : null;
    }

    private void ClearPairPreview()
    {
        if (!_pairShowing && _pairSession==null) return;
        EndPairPick();
        _pairMarks?.SetOverlays(null,0,0);
        _pairShowing=false;
        if (_closed) return;
        int index=Preview.ViewIndex;
        Preview.SetNativeOverlays(_showOverlays ? _vm.NativeOverlays.Where(o=>o.ViewIndex<0 || o.ViewIndex==index) : null);
        PairSourceNote();
    }

    private bool HandlePairKey(Key key)
    {
        if (_pairSession==null) return false;
        if (key==Key.Escape) { ClearPairPreview(); return true; }
        if (key==Key.Back && Preview.IsKeyboardFocusWithin) { UndoPairPick();return true; }
        return false;
    }

    private void PairDown(object sender,MouseButtonEventArgs e)
    {
        if (_pairSession==null) return;
        if (!Preview.Host.IsMouseOver)
        {
            if (Preview.ViewTools.IsMouseOver) ClearPairPreview();
            return;
        }
        var point=e.GetPosition(Preview.Host);
        if (e.ChangedButton==MouseButton.Right)
        {
            StartPairRight(point,Keyboard.Modifiers);
            if (!Preview.CaptureMouse()) _pairSession.RightStart=null;
            e.Handled=true;
        }
        else if (e.ChangedButton==MouseButton.Left)
        {
            e.Handled=true;
            if (e.RightButton==MouseButtonState.Released && Keyboard.Modifiers==ModifierKeys.None)
                PickPairAt(point,true);
        }
    }

    private void PairMove(object sender, MouseEventArgs e)
    {
        if (_pairSession==null) return;
        var point=e.GetPosition(Preview.Host);
        if (_pairSession.RightStart!=null) { TrackPairRight(point);return; }
        if (e.RightButton!=MouseButtonState.Pressed && Preview.Host.IsMouseOver)
            PickPairAt(point,false);
    }

    private void PairUp(object sender,MouseButtonEventArgs e)
    {
        if (_pairSession?.RightStart==null || e.ChangedButton!=MouseButton.Right) return;
        EndPairRight(e.GetPosition(Preview.Host),Keyboard.Modifiers);
        if (Preview.IsMouseCaptured) Preview.ReleaseMouseCapture();
        e.Handled=true;
    }

    private void StartPairRight(Point point,ModifierKeys mods)
    {
        // Latch the gesture on press. Releasing Ctrl before the button must never undo a pick.
        var s=_pairSession;
        s.RightStart=point;
        s.RightDragged=false;
        s.RightModifiers=mods;
        s.PanOrigin=Preview.Mat.Matrix;
    }

    private void TrackPairRight(Point point)
    {
        var s=_pairSession;
        if (s?.RightStart is not Point start) return;
        s.RightDragged |= Math.Abs(point.X-start.X)>=SystemParameters.MinimumHorizontalDragDistance ||
                          Math.Abs(point.Y-start.Y)>=SystemParameters.MinimumVerticalDragDistance;
        if (s.RightDragged && s.RightModifiers==ModifierKeys.Control)
            Preview.PanImage(s.PanOrigin,point-start);
    }

    private void EndPairRight(Point point,ModifierKeys mods)
    {
        var s=_pairSession;
        if (s?.RightStart==null) return;
        TrackPairRight(point);
        s.RightStart=null;
        if (!s.RightDragged && s.RightModifiers==ModifierKeys.None && mods==ModifierKeys.None)
            UndoPairPick();
    }

    private void UndoPairPick()
    {
        var s=_pairSession;
        if (s==null || s.Count==0) return;
        s.Count--;
        s.Selected[s.Next-1]=null;
        s.Hover=null;
        ShowPair(s);
        SetPairNote($"已撤回，请重新选择{DistancePair.Name(s.Circles,s.Next)}");
    }

    private void PickPairAt(Point location,bool confirm)
    {
        var s=_pairSession;
        if (s?.Picker==null || s.RightStart.HasValue) return;
        if (!Preview.TryImagePoint(location,out var p)) { HoverPair(null);return; }
        var hit=s.Picker.Nearest(new(p.X,p.Y),Math.Abs(Preview.Mat.Matrix.M11));
        if (hit!=null && hit.SameEdge(s.Selected[2-s.Next]))
        {
            HoverPair(null);
            SetPairNote(s.Circles ? "请选另一个圆" : "请选另一条直边");
            return;
        }
        HoverPair(hit);
        if (!confirm || hit==null) return;
        s.Selected[s.Next-1]=hit;
        s.Hover=null;
        if (++s.Count<s.Targets.Length) { ShowPair(s); return; }
        try
        {
            var patches=new Dictionary<int,YamlMappingNode>();
            foreach (int n in s.Targets)
            {
                var f=s.Picker.SeedFor(s.Selected[n-1]);
                var end=f.IsCircle ? new Point(f.A.X+f.Radius,f.A.Y) : new Point(f.B.X,f.B.Y);
                var selection=new ImageGeometrySelection(f.IsCircle ? "circle2d" : "segment2d",new(f.A.X,f.A.Y),end);
                patches[n]=GeometryParameterDrawing.Patch(selection);
            }
            if (s.Selected[0]?.SameEdge(s.Selected[1])==true) throw new ArgumentException("复找结果重合，请缩小查找范围");
            _writingPair=true;
            _vm.CommitFoundPair(s.Id,patches);
            ShowPair(s);
            EndPairPick();
            TestStatus.Text=_vm.IsMultiShotProject ? "已选取 · 联机测试已禁用" : "已选取 · 测试时重新查找";
        }
        catch (Exception ex)
        {
            ClearPairPreview();
            SetPairNote(ex.Message);
        }
        finally { _writingPair=false; }
    }

    private void HoverPair(PairFeature hit)
    {
        var s=_pairSession;
        if (s?.Picker==null || s.Hover==hit) return;
        s.Hover=hit;
        ShowPair(s);
    }

    private void ShowPair(PairSession s)
    {
        var marks=new List<NativeOverlay3D>();
        const string cyan="#30E6FF", amber="#FFB332", ink="#132735";
        void Add(string type, Dictionary<string,object> data, string color, double width=2)
        {
            data["_color"]=color;
            data["_thickness"]=width;
            marks.Add(new() {Type=type,Values=data});
        }
        static Dictionary<string,object> XY(Point2d p) => DetectionOverlay2D.XY(p.X,p.Y);
        void Stroke(PairFeature shape,string color,double width)
        {
            if (shape.IsCircle)
            {
                Add("circle2d",new() { ["Center"]=XY(shape.A), ["Radius"]=shape.Radius },color,width);
                var c=XY(shape.A);
                c["_marker"]="cross"; c["_size"]=6;
                Add("point2d",c,color,width);
            }
            else Add("segment2d",new() { ["Start"]=XY(shape.A), ["End"]=XY(shape.B) },color,width);
        }
        bool done=s.Count==s.Targets.Length;
        var features=(PairFeature[])s.Selected.Clone();
        if (!done) features[s.Next-1]=s.Hover;
        foreach (var f in features)
        {
            if (f==null) continue;
            Stroke(f,ink,3.5);
            Stroke(f,f==s.Hover ? amber : cyan,1.8);
        }
        if (features[0]!=null && features[1]!=null)
        {
            var link=DistancePair.Connector(features[0],features[1],s.Mode);
            Stroke(link,ink,3);
            Stroke(link,amber,1.5);
            string value=DistancePair.Readout(link,s.Scale);
            string label=s.Circles ? "圆心距" : s.Mode;
            string angle=s.Circles ? "" : $"  ·  {Geo.LineAngle(features[0].A,features[0].B,features[1].A,features[1].B):0.###}°";
            SetPairNote($"预览  {label}  {value}{angle}");
            Add("text2d",new() { ["Position"]=XY(link.Middle), ["Text"]=value,
                ["_screen_font"]=true, ["_distance_label"]=true, ["_size"]=13 }, "#FFF4C9",1);
        }
        else if (done) SetPairNote("已选取，请配置另一项或运行上游后测试");
        else
        {
            var name=DistancePair.Name(s.Circles,s.Next);
            SetPairNote(s.Hover==null ? $"请选择{name} · 单击边缘确认" :
                $"{name}   {(s.Circles ? $"Ø {2*s.Hover.Radius:0.###}" : $"长 {s.Hover.Length:0.###}")} px  ·  单击确认");
        }
        _pairMarks.SetOverlays(marks,s.Gray.Width,s.Gray.Height);
    }
}

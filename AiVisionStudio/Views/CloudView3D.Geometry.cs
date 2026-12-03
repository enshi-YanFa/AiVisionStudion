using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using AiVisionStudio.Algorithm;

namespace AiVisionStudio.Views;

/// <summary>Coordinates are in the algorithm's Reference frame, never screen pixels.</summary>
public sealed record CloudGeometrySelection(string Kind, Point3D Start, Point3D End)
{
    public double Radius { get; init; }
    public Vector3D Rotation { get; init; }
    public IReadOnlyList<Point3D> Points { get; init; }=Array.Empty<Point3D>();
    public Point3D Center=>new((Start.X+End.X)/2,(Start.Y+End.Y)/2,(Start.Z+End.Z)/2);
    public Vector3D Size=>new(Math.Abs(End.X-Start.X),Math.Abs(End.Y-Start.Y),Math.Abs(End.Z-Start.Z));
    public double Height=>End.Z-Start.Z;
}

/// <summary>Forward XYZ Euler transform matching CloudRegionSelector's inverse ZYX transform.</summary>
public sealed record CloudRoiReference(Point3D Origin,Vector3D Rotation)
{
    public static CloudRoiReference Identity { get; }=new(new(),new());
    private readonly double cx=Math.Cos(Rotation.X*Math.PI/180),sx=Math.Sin(Rotation.X*Math.PI/180);
    private readonly double cy=Math.Cos(Rotation.Y*Math.PI/180),sy=Math.Sin(Rotation.Y*Math.PI/180);
    private readonly double cz=Math.Cos(Rotation.Z*Math.PI/180),sz=Math.Sin(Rotation.Z*Math.PI/180);
    public Point3D ToWorld(Point3D local)
    {
        double y=cx*local.Y-sx*local.Z,z=sx*local.Y+cx*local.Z;
        double x=cy*local.X+sy*z;z=-sy*local.X+cy*z;
        return new(cz*x-sz*y+Origin.X,sz*x+cz*y+Origin.Y,z+Origin.Z);
    }
    public Point3D ToLocal(Point3D world)
    {
        double x=world.X-Origin.X,y=world.Y-Origin.Y,z=world.Z-Origin.Z;
        double x1=cz*x+sz*y,y1=-sz*x+cz*y,x2=cy*x1-sy*z,z2=sy*x1+cy*z;
        return new(x2,cx*y1+sx*z2,-sx*y1+cx*z2);
    }
    public Vector3D VectorToWorld(Vector3D local)=>ToWorld(new(local.X,local.Y,local.Z))-Origin;
    public Vector3D VectorToLocal(Vector3D world)=>ToLocal(Origin+world)-new Point3D();
}

public sealed partial class CloudView3D
{
    private static readonly HashSet<string> CloudRoiKinds=new(StringComparer.Ordinal)
        {"box","orientedbox","window2d","circlewindow2d","cylinderbox","polygon2d"};
    private CloudRoiReference _roiReference=CloudRoiReference.Identity;
    private CloudGeometrySelection _roiSelection,_roiCommitted,_roiDragSelection;
    private Action<CloudGeometrySelection> _roiCommit;
    private string _roiKind,_roiStatus="";
    private bool _roiCreating,_roiDragging;
    private string _roiPlane="XY";
    private double _roiPlaneDepth;
    private Point3D _roiPointerStart;
    private int _roiHandle=-1;
    private readonly List<Point3D> _roiPolygon=new();
    private Point3D? _roiPolygonHover;
    private (Point3D Min,Point3D Max) _roiBounds;
    private int _roiBoundsVersion=-1;
    private int _roiDefaultThicknessAxes;
    private CloudRoiReference _roiBoundsReference;
    public int GeometryBoundsScanCount { get; private set; }
    public bool IsDrawingCloudGeometry=>_roiKind!=null;
    public bool IsCreatingCloudGeometry=>IsDrawingCloudGeometry&&_roiCreating;
    public CloudGeometrySelection CloudGeometry=>_roiSelection;
    public string CloudGeometryInstruction=>_roiStatus;

    public void BeginCloudGeometryDraw(string kind,Action<CloudGeometrySelection> commit,CloudRoiReference reference=null,CloudGeometrySelection initial=null)
    {
        if(!HasCloud)throw new InvalidOperationException("请先加载有效3D点云，再绘制ROI。");
        if(!CloudRoiKinds.Contains(kind))throw new ArgumentException("不支持的3D ROI类型："+kind);
        ArgumentNullException.ThrowIfNull(commit);
        PrepareRoiReference(reference??CloudRoiReference.Identity);
        CancelCloudGeometryDraw();_roiKind=kind;_roiCommit=commit;_roiCreating=true;
        if(initial!=null&&initial.Kind==kind)
        {
            ValidateRoi(initial);
            // XY-only schemas do not store Z. Their preview stays inside the cloud,
            // while the algorithm continues to accept all Z values.
            if(kind is "window2d" or "circlewindow2d" or "polygon2d")
            {
                double z=(_roiBounds.Min.Z+_roiBounds.Max.Z)/2;
                initial=initial with{Start=WithAxis(initial.Start,2,z),End=WithAxis(initial.End,2,z),Points=initial.Points.Select(p=>WithAxis(p,2,z)).ToArray()};
            }
            _roiSelection=_roiCommitted=CopyRoi(initial);
        }
        DistanceMode=false;_rotating=_panning=false;Cursor=Cursors.Cross;Focus();
        _roiPlane=kind is "box" or "orientedbox"?ChooseRoiPlane():"XY";
        _roiPlaneDepth=AxisValue(Midpoint(_roiBounds.Min,_roiBounds.Max),PlaneAxis(_roiPlane));
        if(initial==null&&_roiPlane=="XY"&&kind is not("box" or "orientedbox"))EnsureRoiXYView();
        SetRoiInstruction();InvalidateVisual();
    }

    public void BeginCloudGeometryEdit(CloudGeometrySelection selection,Action<CloudGeometrySelection> commit,CloudRoiReference reference=null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        BeginCloudGeometryDraw(selection.Kind,commit,reference,selection);_roiCreating=false;SetRoiInstruction();
    }

    public void CancelCloudGeometryDraw(bool clearPreview=true)
    {
        _roiKind=null;_roiCommit=null;_roiCreating=_roiDragging=false;_roiDragSelection=null;
        _roiPolygon.Clear();_roiPolygonHover=null;_roiHandle=-1;_roiStatus="";
        if(clearPreview)_roiSelection=_roiCommitted=null;
        if(IsMouseCaptured&&!_rotating&&!_panning)ReleaseMouseCapture();Cursor=Cursors.Hand;InvalidateVisual();
    }

    private void PrepareRoiReference(CloudRoiReference reference)
    {
        if(!Finite(reference.Origin)||!Finite(new Point3D(reference.Rotation.X,reference.Rotation.Y,reference.Rotation.Z)))throw new ArgumentException("ROI参考坐标必须为有限数值");
        _roiReference=reference;
        if(_roiBoundsVersion==_cloudVersion&&Equals(_roiBoundsReference,reference))return;
        var min=new Point3D(double.PositiveInfinity,double.PositiveInfinity,double.PositiveInfinity);
        var max=new Point3D(double.NegativeInfinity,double.NegativeInfinity,double.NegativeInfinity);
        var visible=_cloud.DisplayIndices;
        for(int j=0;j<(visible?.Length??_cloud.Count);j++)
        {
            int i=visible==null?j:visible[j];if(i<0||i>=_cloud.Count)continue;
            var p=reference.ToLocal(new(_cloud.X[i],_cloud.Y[i],_cloud.Z[i]));if(!Finite(p))continue;
            min=new(Math.Min(min.X,p.X),Math.Min(min.Y,p.Y),Math.Min(min.Z,p.Z));max=new(Math.Max(max.X,p.X),Math.Max(max.Y,p.Y),Math.Max(max.Z,p.Z));
        }
        if(!Finite(min)||!Finite(max))throw new InvalidOperationException("点云中没有可绘制ROI的有效点");
        double span=Math.Max(1e-12,Math.Max(max.X-min.X,Math.Max(max.Y-min.Y,max.Z-min.Z)));
        _roiDefaultThicknessAxes=0;
        for(int axis=0;axis<3;axis++)if(AxisValue(max,axis)-AxisValue(min,axis)<=span*1e-12)
        {
            double middle=(AxisValue(min,axis)+AxisValue(max,axis))/2,thickness=Math.Max(.001,span*.001);
            min=WithAxis(min,axis,middle-thickness/2);max=WithAxis(max,axis,middle+thickness/2);_roiDefaultThicknessAxes|=1<<axis;
        }
        _roiBounds=(min,max);_roiBoundsVersion=_cloudVersion;_roiBoundsReference=reference;GeometryBoundsScanCount++;
    }

    public Point ProjectCloudPoint(Point3D world)
    {PrepareProjection(Math.Max(1,ActualWidth),Math.Max(1,ActualHeight));return Screen(Project(world.X,world.Y,world.Z));}

    public bool TryCloudPointOnPlane(Point screen,string plane,double depth,CloudRoiReference reference,out Point3D local)
    {
        local=default;if(!HasCloud||!double.IsFinite(depth)||plane is not("XY" or "XZ" or "YZ"))return false;
        reference??=CloudRoiReference.Identity;PrepareProjection(Math.Max(1,ActualWidth),Math.Max(1,ActualHeight));
        if(!double.IsFinite(_scale)||_scale<=0)return false;
        double x=(screen.X-_ox)/_scale,y=(_oy-screen.Y)/_scale;
        var center=new Point3D(_cx,_cy,_cz);
        var origin=center+InverseRoiRotate(new Vector3D(x,y,0));var direction=InverseRoiRotate(new(0,0,1));
        if(Perspective)
        {
            var distance=ProjectionDistance;
            origin=center+InverseRoiRotate(new(0,0,distance));direction=InverseRoiRotate(new(x,y,-distance));
        }
        var a=reference.ToLocal(origin);var d=reference.VectorToLocal(direction);int axis=PlaneAxis(plane);
        double denominator=AxisValue(d,axis);if(Math.Abs(denominator)<1e-10)return false;
        double t=(depth-AxisValue(a,axis))/denominator;if(Perspective&&t<0)return false;
        local=a+d*t;return Finite(local);
    }

    private Vector3D InverseRoiRotate(Vector3D camera)
    {
        double y=camera.Y*_cosP-camera.Z*_sinP,z=camera.Y*_sinP+camera.Z*_cosP;
        return new(camera.X*_cosY+y*_sinY,-camera.X*_sinY+y*_cosY,z/ZDisplayScale);
    }
    private string ChooseRoiPlane()
    {
        PrepareProjection(Math.Max(1,ActualWidth),Math.Max(1,ActualHeight));
        var direction=_roiReference.VectorToLocal(InverseRoiRotate(new(0,0,1)));
        var axis=Enumerable.Range(0,3).MaxBy(i=>Math.Abs(AxisValue(direction,i)));
        return axis==0?"YZ":axis==1?"XZ":"XY";
    }
    private void EnsureRoiXYView()
    {
        if (IsFixedTopView) return;
        PrepareProjection(Math.Max(1,ActualWidth),Math.Max(1,ActualHeight));
        var direction=_roiReference.VectorToLocal(InverseRoiRotate(new(0,0,1)));
        direction.Normalize();
        if(Math.Abs(direction.Z)>.2)return;
        var normal=_roiReference.VectorToWorld(new(0,0,1));
        normal.Z /= ZDisplayScale;
        normal.Normalize();
        _pitch=Math.Acos(Math.Clamp(normal.Z,-1,1));_yaw=Math.Atan2(-normal.X,-normal.Y);
        _fitYaw=_yaw;_fitPitch=_pitch;_zoom=1;_panX=_panY=0;InvalidateVisual();
    }

    public bool CommitCloudGeometryDraw(Point startScreen,Point endScreen)
    {
        if(!IsDrawingCloudGeometry||!_roiCreating||_roiKind=="polygon2d")return false;
        if(!TryCloudPointOnPlane(startScreen,_roiPlane,_roiPlaneDepth,_roiReference,out var a)||!TryCloudPointOnPlane(endScreen,_roiPlane,_roiPlaneDepth,_roiReference,out var b))return false;
        return CommitRoi(BuildRoi(a,b));
    }
    private CloudGeometrySelection BuildRoi(Point3D a,Point3D b)
    {
        if(_roiKind is "box" or "orientedbox")
        {
            int axis=PlaneAxis(_roiPlane);var min=new Point3D(Math.Min(a.X,b.X),Math.Min(a.Y,b.Y),Math.Min(a.Z,b.Z));var max=new Point3D(Math.Max(a.X,b.X),Math.Max(a.Y,b.Y),Math.Max(a.Z,b.Z));
            return new(_roiKind,WithAxis(min,axis,AxisValue(_roiBounds.Min,axis)),WithAxis(max,axis,AxisValue(_roiBounds.Max,axis)));
        }
        if(_roiKind=="window2d")return new(_roiKind,new(Math.Min(a.X,b.X),Math.Min(a.Y,b.Y),_roiPlaneDepth),new(Math.Max(a.X,b.X),Math.Max(a.Y,b.Y),_roiPlaneDepth));
        double radius=Math.Sqrt((b.X-a.X)*(b.X-a.X)+(b.Y-a.Y)*(b.Y-a.Y));
        if(_roiKind=="cylinderbox")return new(_roiKind,new(a.X,a.Y,_roiBounds.Min.Z),new(a.X,a.Y,_roiBounds.Max.Z)){Radius=radius};
        return new(_roiKind,a,a){Radius=radius};
    }
    public bool AddCloudGeometryVertex(Point screen)
    {
        if(_roiKind!="polygon2d"||!_roiCreating||!TryCloudPointOnPlane(screen,"XY",_roiPlaneDepth,_roiReference,out var p))return false;
        if(_roiPolygon.Count==0||(_roiPolygon[^1]-p).Length>1e-8)_roiPolygon.Add(p);
        _roiPolygonHover=p;_roiSelection=new("polygon2d",p,p){Points=_roiPolygon.ToArray()};SetRoiInstruction();InvalidateVisual();return true;
    }
    public bool FinishCloudGeometry()
    {
        if(_roiKind=="polygon2d"&&_roiCreating)
        {
            if(_roiPolygon.Count<3){_roiStatus="多边形至少需要3个顶点；单击继续，Enter完成，Esc取消";InvalidateVisual();return false;}
            return CommitRoi(new("polygon2d",_roiPolygon[0],_roiPolygon[^1]){Points=_roiPolygon.ToArray()});
        }
        return _roiSelection!=null&&!_roiCreating;
    }
    private bool CommitRoi(CloudGeometrySelection selection)
    {
        try{ValidateRoi(selection);}catch(ArgumentException error){if(!_roiCreating)_roiSelection=_roiCommitted;_roiStatus=error.Message;InvalidateVisual();return false;}
        var old=_roiCommitted;var callback=_roiCommit;
        _roiSelection=_roiCommitted=CopyRoi(selection);_roiCreating=false;_roiDragging=false;_roiPolygon.Clear();_roiPolygonHover=null;
        try{callback?.Invoke(_roiSelection);}
        catch(Exception error){_roiSelection=_roiCommitted=old;_roiCreating=old==null;_roiStatus="ROI未应用："+error.Message;InvalidateVisual();return false;}
        SetRoiInstruction();InvalidateVisual();return true;
    }

    public bool HandleCloudGeometryKey(Key key)
    {
        if(!IsDrawingCloudGeometry)return false;
        if(key==Key.Escape)
        {
            if(_roiDragging||_roiCreating){_roiSelection=_roiCommitted;_roiDragging=false;_roiPolygon.Clear();_roiPolygonHover=null;ReleaseMouseCapture();if(_roiCommitted!=null){_roiCreating=false;SetRoiInstruction();InvalidateVisual();return true;}}
            CancelCloudGeometryDraw(false);return true;
        }
        if(key==Key.Enter){FinishCloudGeometry();return true;}
        if(key==Key.Back&&_roiKind=="polygon2d"&&_roiCreating)
        {if(_roiPolygon.Count>0)_roiPolygon.RemoveAt(_roiPolygon.Count-1);_roiSelection=_roiPolygon.Count>0?new("polygon2d",_roiPolygon[0],_roiPolygon[^1]){Points=_roiPolygon.ToArray()}:null;SetRoiInstruction();InvalidateVisual();return true;}
        if((key is Key.PageUp or Key.PageDown)&&!_roiCreating&&_roiSelection!=null)
        {
            var g=_roiSelection;int sign=key==Key.PageUp?1:-1;
            int axis=g.Kind=="cylinderbox"?2:PlaneAxis(ChooseRoiPlane());
            double step=Math.Max(1e-12,Math.Abs(AxisValue(_roiBounds.Max,axis)-AxisValue(_roiBounds.Min,axis))*.05)*(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)?.1:1);
            double minimum=Math.Max(1e-12,step*.001);
            if(g.Kind=="cylinderbox")return CommitRoi(g with{End=new(g.End.X,g.End.Y,g.Start.Z+Math.Max(minimum,g.Height+sign*step))});
            if(g.Kind is "box" or "orientedbox")
            {double size=Math.Max(minimum,Math.Abs(AxisValue(g.End,axis)-AxisValue(g.Start,axis))+sign*step),middle=AxisValue(g.Center,axis);return CommitRoi(g with{Start=WithAxis(g.Start,axis,middle-size/2),End=WithAxis(g.End,axis,middle+size/2)});}
        }
        return false;
    }

    private bool OnCloudGeometryDown(MouseButtonEventArgs e)
    {
        if(!IsDrawingCloudGeometry||Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))return false;
        var screen=e.GetPosition(this);Focus();
        if(_roiCreating)
        {
            _roiPlane=_roiKind is "box" or "orientedbox"?ChooseRoiPlane():"XY";
            _roiPlaneDepth=AxisValue(Midpoint(_roiBounds.Min,_roiBounds.Max),PlaneAxis(_roiPlane));
            if(_roiPlane=="XY"&&_roiKind is not("box" or "orientedbox"))EnsureRoiXYView();
            if(_roiKind=="polygon2d"){AddCloudGeometryVertex(screen);if(e.ClickCount==2)FinishCloudGeometry();e.Handled=true;return true;}
            if(!TryCloudPointOnPlane(screen,_roiPlane,_roiPlaneDepth,_roiReference,out _roiPointerStart))return true;
            _roiDragging=true;_roiSelection=BuildRoi(_roiPointerStart,_roiPointerStart);CaptureMouse();e.Handled=true;return true;
        }
        var handles=RoiHandles(_roiSelection).ToArray();
        var candidates=handles.Select((p,i)=>(Point:p,Index:i,Distance:(ProjectCloudPoint(_roiReference.ToWorld(p))-screen).Length)).Where(h=>h.Distance<=12).OrderBy(h=>h.Distance).ToArray();
        if(candidates.Length==0){_roiStatus="拖动中心或方形手柄调整ROI；Alt+左键旋转；Esc结束编辑";InvalidateVisual();e.Handled=true;return true;}
        var hit=candidates[0];_roiHandle=hit.Index;_roiDragSelection=CopyRoi(_roiSelection);
        _roiPlane=_roiKind is "window2d" or "circlewindow2d" or "polygon2d"?"XY":ChooseRoiPlane();
        _roiPlaneDepth=AxisValue(hit.Point,PlaneAxis(_roiPlane));
        if(!TryCloudPointOnPlane(screen,_roiPlane,_roiPlaneDepth,_roiReference,out _roiPointerStart)){_roiStatus="当前视角与ROI工作平面平行，请切换俯视后拖动；圆柱高度也可用PageUp/Down调整";InvalidateVisual();e.Handled=true;return true;}
        _roiDragging=true;CaptureMouse();e.Handled=true;return true;
    }
    private bool OnCloudGeometryMove(MouseEventArgs e)
    {
        if(!IsDrawingCloudGeometry)return false;
        if(_roiCreating&&_roiKind=="polygon2d")
        {if(TryCloudPointOnPlane(e.GetPosition(this),"XY",_roiPlaneDepth,_roiReference,out var p)){_roiPolygonHover=p;InvalidateVisual();}return true;}
        if(!_roiDragging)return false;
        if(TryCloudPointOnPlane(e.GetPosition(this),_roiPlane,_roiPlaneDepth,_roiReference,out var point))
        {_roiSelection=_roiCreating?BuildRoi(_roiPointerStart,point):EditRoi(_roiDragSelection,_roiHandle,point-_roiPointerStart,point);InvalidateVisual();}
        e.Handled=true;return true;
    }
    private bool OnCloudGeometryUp(MouseButtonEventArgs e)
    {
        if(!IsDrawingCloudGeometry||!_roiDragging||e.ChangedButton!=MouseButton.Left)return false;
        OnCloudGeometryMove(e);_roiDragging=false;ReleaseMouseCapture();if(_roiSelection!=null)CommitRoi(_roiSelection);e.Handled=true;return true;
    }

    private static CloudGeometrySelection EditRoi(CloudGeometrySelection g,int handle,Vector3D delta,Point3D point)
    {
        if(handle==0)return g with{Start=g.Start+delta,End=g.End+delta,Points=g.Points.Select(p=>p+delta).ToArray()};
        if(g.Kind=="polygon2d"){var points=g.Points.ToArray();points[handle-1]=point;return g with{Points=points};}
        if(g.Kind is "circlewindow2d" or "cylinderbox")
        {
            if(g.Kind=="cylinderbox"&&handle==2)return g with{End=new(g.End.X,g.End.Y,point.Z)};
            return g with{Radius=Math.Sqrt((point.X-g.Start.X)*(point.X-g.Start.X)+(point.Y-g.Start.Y)*(point.Y-g.Start.Y))};
        }
        if(g.Kind=="orientedbox")
        {
            var orientation=new CloudRoiReference(g.Center,g.Rotation);var p=orientation.ToLocal(point);var size=new Vector3D(Math.Abs(p.X),Math.Abs(p.Y),Math.Abs(p.Z));
            return g with{Start=g.Center-size,End=g.Center+size};
        }
        var vertices=BoxRoiCorners(g);int opposite=(handle-1)^6; // corner order used by BoxRoiCorners: xor 6 is opposite.
        if(g.Kind=="window2d")opposite=(handle-1+2)%4;
        var anchor=vertices[opposite];return g with{Start=new(Math.Min(point.X,anchor.X),Math.Min(point.Y,anchor.Y),Math.Min(point.Z,anchor.Z)),End=new(Math.Max(point.X,anchor.X),Math.Max(point.Y,anchor.Y),Math.Max(point.Z,anchor.Z))};
    }
    private static IEnumerable<Point3D> RoiHandles(CloudGeometrySelection g)
    {
        if(g==null)yield break;
        if(g.Kind=="polygon2d")
        {if(g.Points.Count==0)yield break;yield return new(g.Points.Average(p=>p.X),g.Points.Average(p=>p.Y),g.Points.Average(p=>p.Z));foreach(var p in g.Points)yield return p;yield break;}
        if(g.Kind is "circlewindow2d" or "cylinderbox")
        {yield return g.Start;yield return new(g.Start.X+g.Radius,g.Start.Y,g.Start.Z);if(g.Kind=="cylinderbox")yield return new(g.Start.X,g.Start.Y,g.End.Z);yield break;}
        yield return g.Center;
        foreach(var p in BoxRoiCorners(g).Take(g.Kind=="window2d"?4:8))yield return p;
    }
    private static Point3D[] BoxRoiCorners(CloudGeometrySelection g)
    {
        var a=g.Start;var b=g.End;var points=new[]{new Point3D(a.X,a.Y,a.Z),new(b.X,a.Y,a.Z),new(b.X,b.Y,a.Z),new(a.X,b.Y,a.Z),new(a.X,a.Y,b.Z),new(b.X,a.Y,b.Z),new(b.X,b.Y,b.Z),new(a.X,b.Y,b.Z)};
        if(g.Kind=="orientedbox")
        {var transform=new CloudRoiReference(g.Center,g.Rotation);points=points.Select(p=>{var local=p-g.Center;return transform.ToWorld(new(local.X,local.Y,local.Z));}).ToArray();}
        return points;
    }
    private void DrawCloudGeometry(DrawingContext dc)
    {
        var g=_roiSelection;var color=Color.FromRgb(0,210,230);var pen=new Pen(new SolidColorBrush(color),1.6);
        Point ScreenLocal(Point3D p){var world=_roiReference.ToWorld(p);return Screen(Project(world.X,world.Y,world.Z));}
        void Polyline(IEnumerable<Point3D> vertices,bool close=false)
        {var pts=vertices.Select(ScreenLocal).ToArray();if(pts.Length<2)return;for(int i=1;i<pts.Length;i++)dc.DrawLine(pen,pts[i-1],pts[i]);if(close)dc.DrawLine(pen,pts[^1],pts[0]);}
        if(g!=null)
        {
            if(g.Kind is "box" or "orientedbox")
            {var vertices=BoxRoiCorners(g);foreach(var(a,b) in Edges)dc.DrawLine(pen,ScreenLocal(vertices[a]),ScreenLocal(vertices[b]));}
            else if(g.Kind=="window2d")Polyline(BoxRoiCorners(g).Take(4),true);
            else if(g.Kind=="polygon2d")
            {Polyline(g.Points,!_roiCreating);if(_roiCreating&&_roiPolygonHover is {} hover&&g.Points.Count>0)dc.DrawLine(pen,ScreenLocal(g.Points[^1]),ScreenLocal(hover));}
            else
            {
                Point3D Ring(double angle,double z)=>new(g.Start.X+Math.Cos(angle)*g.Radius,g.Start.Y+Math.Sin(angle)*g.Radius,z);
                Polyline(Enumerable.Range(0,64).Select(i=>Ring(i*Math.PI/32,g.Start.Z)),true);
                if(g.Kind=="cylinderbox")
                {Polyline(Enumerable.Range(0,64).Select(i=>Ring(i*Math.PI/32,g.End.Z)),true);for(int i=0;i<4;i++)dc.DrawLine(pen,ScreenLocal(Ring(i*Math.PI/2,g.Start.Z)),ScreenLocal(Ring(i*Math.PI/2,g.End.Z)));}
            }
            if(IsDrawingCloudGeometry&&!_roiCreating)foreach(var p in RoiHandles(g)){var q=ScreenLocal(p);dc.DrawRectangle(Brushes.White,pen,new Rect(q.X-3.5,q.Y-3.5,7,7));}
        }
        if(IsDrawingCloudGeometry&&_roiStatus.Length>0)
        {
            var label=Text(_roiStatus,11,Colors.White,FontWeights.Normal);label.MaxTextWidth=Math.Max(40,ActualWidth-28);label.MaxTextHeight=55;
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(185,12,27,34)),null,new Rect(7,7,Math.Max(1,Math.Min(ActualWidth-14,label.Width+14)),label.Height+10));dc.DrawText(label,new Point(14,12));
        }
    }
    private void SetRoiInstruction()
    {
        if(!IsDrawingCloudGeometry){_roiStatus="";return;}
        var depth=_roiKind is "window2d" or "circlewindow2d" or "polygon2d"?"参考 XY 区域，Z 不限":"第三轴取点云范围；PageUp/Down调深度";
        if(_roiKind is "box" or "orientedbox" or "cylinderbox")
        {
            int axis=_roiKind=="cylinderbox"?2:PlaneAxis(ChooseRoiPlane());
            if((_roiDefaultThicknessAxes&(1<<axis))!=0)
                depth=$"平面点云，默认厚度 {AxisValue(_roiBounds.Max,axis)-AxisValue(_roiBounds.Min,axis):G4}（点云单位）；PageUp/Down可调";
        }
        _roiStatus=_roiCreating?(_roiKind=="polygon2d"?$"3D 多边形：已选 {_roiPolygon.Count} 点；单击加点、双击/Enter完成、Backspace撤点、Esc取消 · {depth}":$"左键拖绘3D ROI · {depth} · 右键平移/滚轮缩放 · Esc取消"):$"拖动中心平移、方形手柄调边界；{depth}；Alt+左键旋转、Esc结束编辑";
    }
    private static void ValidateRoi(CloudGeometrySelection g)
    {
        if(!CloudRoiKinds.Contains(g.Kind)||!Finite(g.Start)||!Finite(g.End))throw new ArgumentException("3D ROI坐标无效");
        if((g.Kind is "box" or "orientedbox")&&(g.Size.X<=0||g.Size.Y<=0||g.Size.Z<=0))throw new ArgumentException("请绘制具有宽、高和深度的3D ROI");
        if(g.Kind=="window2d"&&(g.Size.X<=0||g.Size.Y<=0))throw new ArgumentException("矩形区域宽高不能为零");
        if((g.Kind is "circlewindow2d" or "cylinderbox")&&(!double.IsFinite(g.Radius)||g.Radius<=0))throw new ArgumentException("圆形ROI半径必须大于零");
        if(g.Kind=="cylinderbox"&&g.Height<=0)throw new ArgumentException("圆柱ROI高度必须大于零");
        if(g.Kind=="orientedbox"&&!Finite(new(g.Rotation.X,g.Rotation.Y,g.Rotation.Z)))throw new ArgumentException("旋转角无效");
        if(g.Kind=="polygon2d")
        {
            if(g.Points.Count<3||g.Points.Any(p=>!Finite(p)))throw new ArgumentException("多边形至少需要3个有效顶点");
            RoiPolygonValidation.Validate(g.Points.Select(p=>(p.X,p.Y)).ToArray());
        }
    }
    private static CloudGeometrySelection CopyRoi(CloudGeometrySelection g)=>g with{Points=g.Points.ToArray()};
    private static bool Finite(Point3D p)=>double.IsFinite(p.X)&&double.IsFinite(p.Y)&&double.IsFinite(p.Z);
    private static Point3D Midpoint(Point3D a,Point3D b)=>a+(b-a)*.5;
    private static int PlaneAxis(string plane)=>plane=="XY"?2:plane=="XZ"?1:0;
    private static double AxisValue(Point3D p,int axis)=>axis==0?p.X:axis==1?p.Y:p.Z;
    private static double AxisValue(Vector3D p,int axis)=>axis==0?p.X:axis==1?p.Y:p.Z;
    private static Point3D WithAxis(Point3D p,int axis,double value)=>axis==0?new(value,p.Y,p.Z):axis==1?new(p.X,value,p.Z):new(p.X,p.Y,value);
}

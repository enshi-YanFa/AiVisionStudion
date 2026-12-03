using System.Globalization;
using System.Windows;
using System.Windows.Media.Media3D;
using AiVisionStudio.Models;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Views;

/// <summary>Typed, transactional editing in image pixels or Reference-local 3D units.</summary>
public static class GeometryParameterDrawing
{
    private static readonly HashSet<string> Shapes = new(StringComparer.Ordinal)
        {"point2d","segment2d","rect2d","circle2d","ellipse2d","ring2d","polygon2d","circle_caliper","line_caliper",
         "box","orientedbox","window2d","circlewindow2d","cylinderbox"};
    private static string ShapeName(ParameterNode node) => node.Parent?.IsArray==true ? node.Parent.Name.Replace(" array","") : node.Name;
    private static bool HasBoundGeometry(ParameterNode node)
    {
        string[] names=ShapeName(node) switch
        {
            "rect2d"=>["Center","Size","Rotation"],"ellipse2d"=>["Center","Long Axis","Short Axis","Rotation"],
            "circle2d" or "circle_caliper" or "circlewindow2d"=>["Center","Radius"],"ring2d"=>["Center","Inner Radius","Outer Radius"],
            "segment2d" or "line_caliper" or "box" or "window2d"=>["Start","End"],"orientedbox"=>["Center","Size","Rotation"],
            "cylinderbox"=>["Bottom","Radius","Height"],"polygon2d"=>["Points"],_=>["X","Y"]
        };
        bool Bound(ParameterNode n)=>n.IsBound||n.Children.Any(Bound);
        return node.Children.Where(c=>names.Contains(c.Name)).Any(Bound);
    }
    public static ParameterNode Target(ParameterNode node)
    {
        if(node==null||!node.IsGroup||node.IsArray||!node.IsVisible)return null;
        for(var p=node;p!=null;p=p.Parent)if(!p.IsVisible||!p.CanEditValue)return null;
        if(Shapes.Contains(ShapeName(node)))return HasBoundGeometry(node)?null:node;
        var type=node.Children.FirstOrDefault(c=>c.Name=="Type")?.Value;
        var selected=node.Children.FirstOrDefault(c=>!c.IsArray&&c.IsVisible&&Shapes.Contains(c.Name)&&(type==null||c.Name==type));
        if(selected!=null)return Target(selected);
        if(node.Children.Any(c=>c.Name=="X")&&node.Children.Any(c=>c.Name=="Y")&&!node.Children.Any(c=>c.Name=="Z"))return HasBoundGeometry(node)?null:node;
        return null;
    }
    public static string Kind(ParameterNode node)
    {
        var target=Target(node);if(target==null)return null;
        return ShapeName(target) switch{"circle_caliper"=>"circle2d","line_caliper"=>"segment2d",var s when Shapes.Contains(s)=>s,_=>"point2d"};
    }
    public static bool IsCloudKind(string kind)=>kind is "box" or "orientedbox" or "window2d" or "circlewindow2d" or "cylinderbox";
    private static YamlScalarNode N(double n)=>new(n.ToString("G17",CultureInfo.InvariantCulture));
    private static YamlMappingNode XY(Point p)=>new(){ {"X",N(p.X)},{"Y",N(p.Y)} };
    private static YamlMappingNode XYZ(Point3D p)=>new(){ {"X",N(p.X)},{"Y",N(p.Y)},{"Z",N(p.Z)} };
    private static double Angle(double degrees)=>(degrees+540)%360-180;
    public static YamlMappingNode Patch(ImageGeometrySelection s)
    {
        var m=new YamlMappingNode();
        switch(s.Kind)
        {
            case "point2d":return XY(s.Start);
            case "segment2d":m.Add("Start",XY(s.Start));m.Add("End",XY(s.End));break;
            case "circle2d":m.Add("Center",XY(s.Start));m.Add("Radius",N(s.Radius));break;
            case "ring2d":m.Add("Center",XY(s.Start));m.Add("Inner Radius",N(s.InnerRadius));m.Add("Outer Radius",N(s.Radius));break;
            case "polygon2d":m.Add("Points",new YamlSequenceNode(s.Points.Select(p=>(YamlNode)XY(p))));break;
            case "rect2d":m.Add("Center",XY(s.Center));m.Add("Size",new YamlMappingNode{{"Width",N(s.Width)},{"Height",N(s.Height)}});m.Add("Rotation",N(Angle(s.Rotation)));break;
            case "ellipse2d":m.Add("Center",XY(s.Center));m.Add("Long Axis",N(Math.Max(s.Width,s.Height)));m.Add("Short Axis",N(Math.Min(s.Width,s.Height)));m.Add("Rotation",N(Angle(s.Rotation+(s.Height>s.Width?90:0))));break;
            default:throw new ArgumentException("不支持的 2D ROI："+s.Kind);
        }
        return m;
    }
    public static YamlMappingNode Patch(CloudGeometrySelection s)
    {
        var m=new YamlMappingNode();
        switch(s.Kind)
        {
            case "box":m.Add("Start",XYZ(s.Start));m.Add("End",XYZ(s.End));break;
            case "window2d":m.Add("Start",XY(new(s.Start.X,s.Start.Y)));m.Add("End",XY(new(s.End.X,s.End.Y)));break;
            case "orientedbox":m.Add("Center",XYZ(s.Center));m.Add("Size",XYZ(new(s.Size.X,s.Size.Y,s.Size.Z)));m.Add("Rotation",XYZ(new(Angle(s.Rotation.X),Angle(s.Rotation.Y),Angle(s.Rotation.Z))));break;
            case "circlewindow2d":m.Add("Center",XY(new(s.Start.X,s.Start.Y)));m.Add("Radius",N(s.Radius));break;
            case "cylinderbox":m.Add("Bottom",XYZ(s.Start));m.Add("Radius",N(s.Radius));m.Add("Height",N(s.Height));break;
            case "polygon2d":m.Add("Points",new YamlSequenceNode(s.Points.Select(p=>(YamlNode)XY(new(p.X,p.Y)))));break;
            default:throw new ArgumentException("不支持的 3D ROI："+s.Kind);
        }
        return m;
    }
    public static void Apply(ParameterNode node,ImageGeometrySelection selection)=>ApplyPatch(node,selection.Kind,Patch(selection));
    public static void Apply(ParameterNode node,CloudGeometrySelection selection)=>ApplyPatch(node,selection.Kind,Patch(selection));
    private static void ApplyPatch(ParameterNode node,string kind,YamlMappingNode patch)
    {
        var target=Target(node)??throw new InvalidOperationException("ROI 参数已禁用或绑定，不能通过绘制覆盖。");
        if(Kind(target)!=kind)throw new ArgumentException("绘制形状与参数类型不一致。");
        if(target.CommitObject==null)throw new InvalidOperationException("ROI 参数不支持完整对象提交。");
        target.CommitObject(target,patch);
    }
    private static ParameterNode Child(ParameterNode node,params string[] path)
    {foreach(var key in path)node=node?.Children.FirstOrDefault(c=>c.Name==key);return node;}
    private static double V(ParameterNode node,params string[] path)=>double.TryParse(Child(node,path)?.Value,NumberStyles.Float,CultureInfo.InvariantCulture,out var n)?n:0;
    private static Point P(ParameterNode node,string name)=>new(V(node,name,"X"),V(node,name,"Y"));
    private static Point3D P3(ParameterNode node,string name)=>new(V(node,name,"X"),V(node,name,"Y"),V(node,name,"Z"));
    public static ImageGeometrySelection ReadImage(ParameterNode requested)
    {
        var n=Target(requested);var kind=Kind(n);if(n==null)return null;
        var c=P(n,"Center");double w,h,r;
        switch(kind)
        {
            case "point2d":var p=new Point(V(n,"X"),V(n,"Y"));return new(kind,p,p);
            case "segment2d":var a=P(n,"Start");var b=P(n,"End");return (a-b).Length>0?new(kind,a,b):null;
            case "circle2d":r=V(n,"Radius");return r>0?new(kind,c,new(c.X+r,c.Y)):null;
            case "ring2d":r=V(n,"Outer Radius");var inner=V(n,"Inner Radius");return r>inner&&inner>=0?new(kind,c,new(c.X+r,c.Y)){InnerRadius=inner}:null;
            case "rect2d":w=V(n,"Size","Width");h=V(n,"Size","Height");break;
            case "ellipse2d":w=V(n,"Long Axis");h=V(n,"Short Axis");break;
            case "polygon2d":var pts=Child(n,"Points")?.Children.Select(x=>new Point(V(x,"X"),V(x,"Y"))).ToArray()??[];return pts.Length>=3?new(kind,pts[0],pts[^1]){Points=pts}:null;
            default:return null;
        }
        return w>0&&h>0?new(kind,new(c.X-w/2,c.Y-h/2),new(c.X+w/2,c.Y+h/2)){Rotation=V(n,"Rotation")}:null;
    }
    public static CloudGeometrySelection ReadCloud(ParameterNode requested)
    {
        var n=Target(requested);var kind=Kind(n);if(n==null)return null;
        var a=P3(n,"Start");var b=P3(n,"End");var c=P3(n,"Center");var r=V(n,"Radius");
        switch(kind)
        {
            case "box":return Math.Abs(a.X-b.X)>1e-8&&Math.Abs(a.Y-b.Y)>1e-8&&Math.Abs(a.Z-b.Z)>1e-8?new(kind,a,b):null;
            case "window2d":return Math.Abs(a.X-b.X)>0&&Math.Abs(a.Y-b.Y)>0?new(kind,a,b):null;
            case "circlewindow2d":return r>0?new(kind,c,c){Radius=r}:null;
            case "cylinderbox":a=P3(n,"Bottom");var h=V(n,"Height");return r>0&&h>0?new(kind,a,new(a.X,a.Y,a.Z+h)){Radius=r}:null;
            case "orientedbox":var sz=P3(n,"Size");var rot=P3(n,"Rotation");return sz.X>0&&sz.Y>0&&sz.Z>0?new(kind,new(c.X-sz.X/2,c.Y-sz.Y/2,c.Z-sz.Z/2),new(c.X+sz.X/2,c.Y+sz.Y/2,c.Z+sz.Z/2)){Rotation=new(rot.X,rot.Y,rot.Z)}:null;
            case "polygon2d":var pts=Child(n,"Points")?.Children.Select(x=>new Point3D(V(x,"X"),V(x,"Y"),0)).ToArray()??[];return pts.Length>=3?new(kind,pts[0],pts[^1]){Points=pts}:null;
            default:return null;
        }
    }
}

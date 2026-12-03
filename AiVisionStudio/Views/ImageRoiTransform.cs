using System.Windows;
using System.Windows.Media;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;

namespace AiVisionStudio.Views;

/// <summary>
/// The same Base Point -> Run Point mapping as BlobDetectOp.RegionMask.
/// Stored ROI coordinates are in the base image; the editor operates on the current image.
/// A shape is never silently approximated when a nonuniform mapping changes its family.
/// </summary>
public sealed class ImageRoiTransform
{
    private readonly Matrix _toImage, _toLocal;
    public bool IsIdentity => _toImage.IsIdentity;
    private ImageRoiTransform(Matrix matrix)
    {
        _toImage=matrix;
        if(!matrix.HasInverse)throw new InvalidOperationException("定位缩放不可逆，无法手动编辑 ROI。");
        matrix.Invert();_toLocal=matrix;
    }
    public static ImageRoiTransform From(ParamBag parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if(!parameters.Bool("Position Fix"))return new(Matrix.Identity);
        var info=parameters.Group("Points Information");
        if(info?.GetValueOrDefault("Base Point") is not IReadOnlyDictionary<string,object> basis
           ||info.GetValueOrDefault("Run Point") is not IReadOnlyDictionary<string,object> running)
            throw new InvalidOperationException("缺少定位点参数");
        var bp=basis.GetValueOrDefault("Point") as IReadOnlyDictionary<string,object>;
        var rp=running.GetValueOrDefault("Point") as IReadOnlyDictionary<string,object>;
        double N(IReadOnlyDictionary<string,object> values,string key,double fallback=0)
        {
            var number=DetectionOverlay2D.Number(values,key,fallback);
            if(!double.IsFinite(number))throw new InvalidOperationException("定位坐标、角度和缩放必须是有限值。");
            return number;
        }
        var baseAngle=-N(basis,"Angle")*Math.PI/180;var runAngle=N(running,"Angle")*Math.PI/180;
        var baseX=N(basis,"ScaleX",1);var baseY=N(basis,"ScaleY",1);
        if(Math.Abs(baseX)<1e-12||Math.Abs(baseY)<1e-12)throw new InvalidOperationException("定位基准缩放不能为零");
        var kx=N(running,"ScaleX",1)/baseX;var ky=N(running,"ScaleY",1)/baseY;
        var cb=Math.Cos(baseAngle);var sb=Math.Sin(baseAngle);var cr=Math.Cos(runAngle);var sr=Math.Sin(runAngle);
        var a=cr*kx*cb-sr*ky*sb;var b=-cr*kx*sb-sr*ky*cb;
        var c=sr*kx*cb+cr*ky*sb;var d=-sr*kx*sb+cr*ky*cb;
        var x=N(bp,"X");var y=N(bp,"Y");
        var matrix=new Matrix(a,c,b,d,N(rp,"X")-a*x-b*y,N(rp,"Y")-c*x-d*y);
        if(new[]{a,b,c,d,matrix.OffsetX,matrix.OffsetY}.Any(v=>!double.IsFinite(v)))throw new InvalidOperationException("定位变换超出有效范围。");
        return new(matrix);
    }
    public ImageGeometrySelection ToImage(ImageGeometrySelection geometry)=>Map(geometry,_toImage);
    public ImageGeometrySelection ToLocal(ImageGeometrySelection geometry)=>Map(geometry,_toLocal);

    private static ImageGeometrySelection Map(ImageGeometrySelection g,Matrix matrix)
    {
        if(g==null||matrix.IsIdentity)return g;
        Point P(Point p)=>matrix.Transform(p);
        Vector V(Vector v)=>matrix.Transform(v);
        switch(g.Kind)
        {
            case "point2d":case "segment2d":return g with{Start=P(g.Start),End=P(g.End)};
            case "polygon2d":
                var points=g.Points.Select(P).ToArray();
                return g with{Points=points,Start=points.Length>0?points[0]:P(g.Start),End=points.Length>0?points[^1]:P(g.End)};
            case "circle2d":case "ring2d":
            {
                var x=V(new(1,0));var y=V(new(0,1));
                if(!Orthogonal(x,y)||Math.Abs(x.Length-y.Length)>1e-9*Math.Max(x.Length,y.Length))
                    throw new InvalidOperationException("非等比定位会将圆/圆环变为椭圆，当前参数不能准确表达；请使用多边形区域或关闭定位后编辑。");
                return g with{Start=P(g.Start),End=P(g.End),InnerRadius=g.InnerRadius*x.Length};
            }
            case "rect2d":case "ellipse2d":
            {
                var angle=g.Rotation*Math.PI/180;
                var x=V(new(Math.Cos(angle)*g.Width/2,Math.Sin(angle)*g.Width/2));
                var y=V(new(-Math.Sin(angle)*g.Height/2,Math.Cos(angle)*g.Height/2));
                var center=P(g.Center);double width,height,rotation;
                if(g.Kind=="rect2d")
                {
                    if(!Orthogonal(x,y))throw new InvalidOperationException("非等比定位会将此旋转矩形变为平行四边形，当前参数不能准确表达；请使用多边形区域或关闭定位后编辑。");
                    width=2*x.Length;height=2*y.Length;rotation=Math.Atan2(x.Y,x.X)*180/Math.PI;
                }
                else
                {
                    // Principal axes of B*Bᵀ, where B maps a unit circle to this ellipse.
                    var xx=x.X*x.X+y.X*y.X;var xy=x.X*x.Y+y.X*y.Y;var yy=x.Y*x.Y+y.Y*y.Y;
                    var gap=Math.Sqrt((xx-yy)*(xx-yy)+4*xy*xy);var major=(xx+yy+gap)/2;
                    var determinant=x.X*y.Y-x.Y*y.X;
                    var minor=major>0?determinant*determinant/major:0;
                    width=2*Math.Sqrt(Math.Max(0,major));height=2*Math.Sqrt(Math.Max(0,minor));
                    rotation=gap<1e-12*Math.Max(1,xx+yy)?Math.Atan2(x.Y,x.X)*180/Math.PI:Math.Atan2(2*xy,xx-yy)*90/Math.PI;
                }
                return g with{Start=new(center.X-width/2,center.Y-height/2),End=new(center.X+width/2,center.Y+height/2),Rotation=rotation};
            }
            default:throw new ArgumentException("不支持定位变换的 ROI 类型："+g.Kind);
        }
    }
    private static bool Orthogonal(Vector x,Vector y)
        =>x.Length>0&&y.Length>0&&Math.Abs(Vector.Multiply(x,y))<=1e-9*x.Length*y.Length;
}

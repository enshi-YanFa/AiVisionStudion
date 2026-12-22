using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>几何参数解析与计算。</summary>
internal static class Geo
{
    private static double Num(IReadOnlyDictionary<string, object> d, string key, double def = 0)
    {
        if (d == null || !d.TryGetValue(key, out var v) || v == null) return def;
        return double.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var r) ? r : def;
    }

    private static IReadOnlyDictionary<string, object> Sub(IReadOnlyDictionary<string, object> d, string key)
        => d != null && d.TryGetValue(key, out var v) && v is IReadOnlyDictionary<string, object> sub ? sub : null;

    private static double Required(IReadOnlyDictionary<string,object> d,string name)
    {
        if(d==null||!d.TryGetValue(name,out var raw)||!double.TryParse(Convert.ToString(raw,CultureInfo.InvariantCulture),NumberStyles.Float,CultureInfo.InvariantCulture,out var value)||!double.IsFinite(value))
            throw new ArgumentException("几何输入缺少有效坐标："+name+"，请绘制几何或绑定上一步输出");
        return value;
    }
    private static Point2d ReadPoint(object raw,string name)
    {
        Point2d point;
        if(raw is PointObj o)point=new(o.X,o.Y);
        else if(raw is Point2d q)point=q;
        else if(raw is IReadOnlyDictionary<string,object> g)
        {var inner=Sub(g,"point2d")??Sub(g,"Point")??g;point=new(Required(inner,"X"),Required(inner,"Y"));}
        else throw new ArgumentException(name+"：未配置点，请绘制点或绑定点输出");
        if(!double.IsFinite(point.X)||!double.IsFinite(point.Y))throw new ArgumentException(name+"：坐标不是有限值");return point;
    }

    public static Point2d Point(ParamBag p, string key)
    {
        return ReadPoint(p.Raw(key),key);
    }

    public static (Point2d a, Point2d b) Segment(ParamBag p, string key)
    {
        var raw=p.Raw(key);Point2d a,b;
        if(raw is SegmentObj so){a=new(so.X1,so.Y1);b=new(so.X2,so.Y2);}
        else if(raw is IReadOnlyDictionary<string,object> g)
        {
            var inner=Sub(g,"segment2d")??Sub(g,"line2d")??g;
            if(inner.TryGetValue("Position",out var position)&&inner.TryGetValue("Direction",out var direction))
            {a=ReadPoint(position,key+".Position");var v=ReadPoint(direction,key+".Direction");b=new(a.X+v.X,a.Y+v.Y);}
            else{a=ReadPoint(inner.GetValueOrDefault("Start"),key+".Start");b=ReadPoint(inner.GetValueOrDefault("End"),key+".End");}
        }
        else throw new ArgumentException(key+"：未配置直线，请绘制线段或绑定线输出");
        if(!double.IsFinite(a.X)||!double.IsFinite(a.Y)||!double.IsFinite(b.X)||!double.IsFinite(b.Y)||Dist(a,b)<1e-12)throw new ArgumentException(key+"：直线端点无效或重合");return(a,b);
    }

    public static (Point2d c, double r) Circle(ParamBag p, string key)
    {
        var raw=p.Raw(key);Point2d center;double radius;
        if(raw is CircleObj co){center=new(co.CenterX,co.CenterY);radius=co.Radius;}
        else if(raw is IReadOnlyDictionary<string,object> g){var inner=Sub(g,"circle2d")??g;center=ReadPoint(inner.GetValueOrDefault("Center")??inner,key+".Center");radius=Required(inner,"Radius");}
        else throw new ArgumentException(key+"：未配置圆，请绘制圆或绑定圆输出");
        if(!double.IsFinite(center.X)||!double.IsFinite(center.Y)||!double.IsFinite(radius)||radius<=0)throw new ArgumentException(key+"：圆心或半径无效");return(center,radius);
    }

    public static (Point2d c, double rx, double ry, double angle) Ellipse(ParamBag p, string key)
    {
        var g = p.Group(key);
        if (g == null) throw new ArgumentException(key+"：未配置椭圆，请绘制椭圆或绑定椭圆输出");
        var inner = Sub(g, "ellipse2d") ?? g;
        var c = Sub(inner, "Center") ?? inner;
        var size = Sub(inner, "Size");
        var center=ReadPoint(c,key+".Center");var rx=Num(inner,"Long Axis",Num(size,"Width"))/2;var ry=Num(inner,"Short Axis",Num(size,"Height"))/2;var angle=Num(inner,"Rotation",Num(inner,"Angle"));
        if(!double.IsFinite(rx)||!double.IsFinite(ry)||!double.IsFinite(angle)||rx<=0||ry<=0)throw new ArgumentException(key+"：椭圆轴长或角度无效");return(center,rx,ry,angle);
    }

    public static List<Point2d> PointArray(ParamBag p, string key)
    {
        var list = new List<Point2d>();
        var raw=p.Raw(key);
        if(raw is IReadOnlyDictionary<string,object> group)raw=group.GetValueOrDefault("point2d array")??group.GetValueOrDefault("Points");
        if(raw is not IEnumerable<object> arr)return list;
        foreach (var item in arr)list.Add(ReadPoint(item,key));
        return list;
    }

    public static double Dist(Point2d a, Point2d b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    public static double AngleDeg(Point2d a, Point2d b) => Math.Atan2(b.Y - a.Y, b.X - a.X) * 180 / Math.PI;

    /// <summary>点到直线（无限延长）的距离与垂足。</summary>
    public static (double dist, Point2d foot) PointToLine(Point2d p, Point2d a, Point2d b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var len2 = dx * dx + dy * dy;
        if (len2 == 0) return (Dist(p, a), a);
        var t = ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2;
        var foot = new Point2d(a.X + t * dx, a.Y + t * dy);
        return (Dist(p, foot), foot);
    }

    /// <summary>两直线夹角（0~180）。</summary>
    public static double LineAngle(Point2d a1, Point2d b1, Point2d a2, Point2d b2)
    {
        var a = AngleDeg(a1, b1);
        var b = AngleDeg(a2, b2);
        var d = Math.Abs(a - b) % 180;
        return d > 90 ? 180 - d : d;
    }
}

/// <summary>测量类算子基类。</summary>
public abstract class MeasureOp : IInspectionOperator
{
    public abstract string Driver { get; }
    protected abstract bool Measure(OpContext ctx, ParamBag p, out string summary);

    public bool Run(OpContext ctx, ParamBag p)
    {
        DetectionOverlay2D.Begin(ctx,Driver);
        try
        {
            var ok = Measure(ctx, p, out var summary);
            if(ok)
            {
                var misses=new List<string>();
                if(p.Group("Result Judgement") is {} rules)
                    foreach(var rule in rules.Where(x=>x.Value is true))
                    {
                        if(!ctx.Vars.TryGet(rule.Key,out var actual)||actual==null)throw new InvalidOperationException("结果判定缺少测量值："+rule.Key);
                        if(rules.GetValueOrDefault(rule.Key+" Range") is not IReadOnlyDictionary<string,object> range)throw new InvalidOperationException("结果判定缺少范围："+rule.Key);
                        var min=DetectionOverlay2D.Number(range,"min",double.NaN);var max=DetectionOverlay2D.Number(range,"max",double.NaN);
                        if(!double.IsFinite(min)||!double.IsFinite(max)||min>max)throw new ArgumentException("结果判定范围无效："+rule.Key);
                        var value=Convert.ToDouble(actual,CultureInfo.InvariantCulture);
                        if(value<min||value>max)misses.Add($"{rule.Key}={value:0.###} 不在 [{min:0.###}, {max:0.###}]");
                    }
                ok=misses.Count==0;if(!ok)summary+="；"+string.Join("；",misses);
                ctx.Vars.Set("InspectionCompleted",true);ctx.Vars.Set("Result",ok);ctx.Vars.Set("Message",summary);
                if(!ok)
                {
                    string owner=string.IsNullOrEmpty(ctx.OperationUuid)?Driver:ctx.OperationUuid;
                    foreach(var overlay in ctx.NativeOverlays.Where(x=>Equals(x.Values.GetValueOrDefault("_owned_operation"),owner)))
                        overlay.Values["_color"]=overlay.Values.GetValueOrDefault("_ng_color")??"#FF0000";
                }
            }
            else DetectionOverlay2D.Begin(ctx,Driver);
            ctx.Log($"{Driver}：{summary}", !ok);
            return ok;
        }
        catch (OperationCanceledException){DetectionOverlay2D.Begin(ctx,Driver);throw;}
        catch (Exception ex)
        {
            DetectionOverlay2D.Begin(ctx,Driver);
            ctx.Log($"{Driver} 失败：{ex.Message}", true);
            return false;
        }
    }

    protected static void Report(OpContext ctx,string key,double value)
    {
        if(!double.IsFinite(value))throw new ArgumentException("测量结果不是有限值："+key);
        ctx.Vars.Set(key,value);
        var suffix=key[(key.LastIndexOf('.')+1)..];
        var alias=suffix switch{"MidX"=>"Mid Point X","MidY"=>"Mid Point Y","FootX"=>"Foot Point X","FootY"=>"Foot Point Y","CenterDistance"=>"Center Distance",_=>suffix};
        ctx.Vars.Set(alias,value);
    }
}

// ---------------- 12 个测量算子 ----------------

public class P2PMeasureOp : MeasureOp
{
    public override string Driver => "Basic P2P Measure";
    protected override bool Measure(OpContext ctx, ParamBag p, out string summary)
    {
        var a = Geo.Point(p, "Point1 Input");
        var b = Geo.Point(p, "Point2 Input");
        var d = Geo.Dist(a, b);
        var ang = Geo.AngleDeg(a, b);
        Report(ctx, "P2P.Distance", d);
        new PixelGeometry.Segment(a, b).Attach(ctx, p, "Distance", "P2P.Distance");
        ctx.Vars.Set("原图端点1", DetectionOverlay2D.XY(a.X, a.Y));
        ctx.Vars.Set("原图端点2", DetectionOverlay2D.XY(b.X, b.Y));
        Report(ctx, "P2P.Angle", ang);
        Report(ctx, "P2P.MidX", (a.X + b.X) / 2);
        Report(ctx, "P2P.MidY", (a.Y + b.Y) / 2);
        DetectionOverlay2D.Segment(ctx,p,Driver,"Segment Result",a,b);
        if(p.Bool("Start Point"))DetectionOverlay2D.Point(ctx,p,Driver,a.X,a.Y,"Start Point Attribute");
        if(p.Bool("End Point"))DetectionOverlay2D.Point(ctx,p,Driver,b.X,b.Y,"End Point Attribute");
        summary = $"距离 {d:0.000}，角度 {ang:0.000}°";
        return true;
    }
}

/// <summary>2D 高级工具的点点测量。沿用该控件的点输入、判定字段和显示设置。</summary>
internal sealed class PointDistance2DOp : MeasureOp
{
    public override string Driver => "2D P2P Measure";

    protected override bool Measure(OpContext ctx, ParamBag p, out string summary)
    {
        var start = ReadPoint("Point1", "起点");
        var end = ReadPoint("Point2", "终点");
        double distance = Geo.Dist(start, end);
        if (!double.IsFinite(distance)) throw new ArgumentException("两点距离超出有效范围。");
        double angle = Geo.AngleDeg(start, end);
        // 半周范围按直线方向折算，反向连线的角度相差 180°。
        if (p.Str("Output Angle Range") == "-90°-90°")
        {
            if (angle > 90) angle -= 180;
            else if (angle < -90) angle += 180;
        }

        // 高级版的中点判定键在 X、Y 前没有空格，需与工程中的 Result Judgement 一致。
        ctx.Vars.Set("Distance", distance);
        new PixelGeometry.Segment(start, end).Attach(ctx, p, "Distance");
        ctx.Vars.Set("Angle", angle);
        ctx.Vars.Set("Mid PointX", (start.X + end.X) / 2);
        ctx.Vars.Set("Mid PointY", (start.Y + end.Y) / 2);
        ctx.Vars.Set("原图端点1", DetectionOverlay2D.XY(start.X, start.Y));
        ctx.Vars.Set("原图端点2", DetectionOverlay2D.XY(end.X, end.Y));

        DetectionOverlay2D.Segment(ctx, p, Driver, "Segment result", start, end);
        DetectionOverlay2D.Marker(ctx, p, Driver, "Start Point", start);
        DetectionOverlay2D.Marker(ctx, p, Driver, "End Point", end);
        summary = $"两点距离 {distance:0.###} 像素，角度 {angle:0.###}°";
        return true;

        Point2d ReadPoint(string key, string label)
        {
            try { return Geo.Point(p, key); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                throw new ArgumentException($"{label}没有有效的二维点。请检查上游是否找到了圆，并绑定中心点，或直接设置坐标。{ex.Message}", ex);
            }
        }
    }
}

public class P2LMeasureOp : MeasureOp
{
    public override string Driver => "Basic P2L Measure";
    protected override bool Measure(OpContext ctx, ParamBag p, out string summary)
    {
        var pt = Geo.Point(p, "Point Input");
        var (a, b) = Geo.Segment(p, "Line Input");
        var (d, foot) = Geo.PointToLine(pt, a, b);
        Report(ctx, "P2L.Distance", d);
        Report(ctx, "P2L.FootX", foot.X);
        Report(ctx, "P2L.FootY", foot.Y);
        Report(ctx,"Farthest Distance",Math.Max(Geo.Dist(pt,a),Geo.Dist(pt,b)));
        new PixelGeometry.Segment(pt, foot).Attach(ctx, p, "Distance", "P2L.Distance");
        new PixelGeometry.Segment(pt, Geo.Dist(pt, a) >= Geo.Dist(pt, b) ? a : b).Attach(ctx, p, "Farthest Distance");
        ctx.Vars.Set("Foot Point",new PointObj{X=foot.X,Y=foot.Y});
        DetectionOverlay2D.Segment(ctx,p,Driver,"Line Segment",a,b);
        DetectionOverlay2D.Distance(ctx,p,Driver,pt,foot,d);
        if(p.Bool("Start Point"))DetectionOverlay2D.Point(ctx,p,Driver,pt.X,pt.Y,"Start Point Attribute");
        if(p.Bool("Foot Point"))DetectionOverlay2D.Point(ctx,p,Driver,foot.X,foot.Y,"Foot Point Attribute");
        var length=Geo.Dist(a,b);
        if(p.Bool("Through Line")&&length>0)DetectionOverlay2D.Add(ctx,p,Driver,"line2d",new(){{"Position",DetectionOverlay2D.XY(a.X,a.Y)},{"Direction",DetectionOverlay2D.XY((b.X-a.X)/length,(b.Y-a.Y)/length)}},"Through Line Attribute");
        summary = $"距离 {d:0.000}，垂足 ({foot.X:0.000},{foot.Y:0.000})";
        return true;
    }
}

public class P2CMeasureOp : MeasureOp
{
    public override string Driver => "Basic P2C Measure";
    protected override bool Measure(OpContext ctx, ParamBag p, out string summary)
    {
        var pt = Geo.Point(p, "Point Input");
        var (c, r) = Geo.Circle(p, "Circle Input");
        var d = Geo.Dist(pt, c) - r;
        Report(ctx, "P2C.Distance", d);
        Report(ctx,"Center Distance",Geo.Dist(pt,c));Report(ctx,"Closest Distance",Math.Abs(d));Report(ctx,"Farthest Distance",Geo.Dist(pt,c)+r);Report(ctx,"Angle",Geo.AngleDeg(c,pt));
        if(r<=0)throw new ArgumentException("圆半径无效");
        var length=Geo.Dist(pt,c);var nearest=length>1e-12?new Point2d(c.X+(pt.X-c.X)*r/length,c.Y+(pt.Y-c.Y)*r/length):new Point2d(c.X+r,c.Y);
        new PixelGeometry.Segment(pt, c).Attach(ctx, p, "Center Distance");
        new PixelGeometry.Segment(pt, nearest).Attach(ctx, p, "Distance", "P2C.Distance", "Closest Distance");
        new PixelGeometry.Segment(pt, new(2 * c.X - nearest.X, 2 * c.Y - nearest.Y)).Attach(ctx, p, "Farthest Distance");
        DetectionOverlay2D.Distance(ctx,p,Driver,pt,nearest,d);DetectionOverlay2D.Marker(ctx,p,Driver,"Start Point",pt);DetectionOverlay2D.Marker(ctx,p,Driver,"Circle Center",c);DetectionOverlay2D.Circle(ctx,p,Driver,"Circle",c,r);
        summary = $"点圆心距 {Geo.Dist(pt, c):0.000}，距圆周 {d:0.000}";
        return true;
    }
}

public class P2EMeasureOp : MeasureOp
{
    public override string Driver => "Basic P2E Measure";
    protected override bool Measure(OpContext ctx, ParamBag p, out string summary)
    {
        var pt = Geo.Point(p, "Point Input");
        var (c, rx, ry, rotation) = Geo.Ellipse(p, "Ellipse Input");
        if (rx <= 0 || ry <= 0) { summary = "椭圆半径无效"; return false; }
        var nearest=Geometry2DMath.ClosestEllipse(pt,c,rx,ry,rotation);var d=Geo.Dist(pt,nearest);
        Report(ctx, "P2E.Distance", d);
        new PixelGeometry.Segment(pt, nearest).Attach(ctx, p, "Distance", "P2E.Distance");
        DetectionOverlay2D.Distance(ctx,p,Driver,pt,nearest,d);DetectionOverlay2D.Marker(ctx,p,Driver,"Start Point",pt);DetectionOverlay2D.Marker(ctx,p,Driver,"Ellipse Center",c);DetectionOverlay2D.Ellipse(ctx,p,Driver,"Ellipse",c,rx,ry,rotation);
        summary = $"点到椭圆距离 {d:0.000}";
        return true;
    }
}

public class C2CMeasureOp : MeasureOp
{
    public override string Driver => "Basic C2C Measure";
    protected override bool Measure(OpContext ctx, ParamBag p, out string summary)
    {
        var (first,second) = DistancePair.Resolve(ctx,p,true);
        var (c1,r1) = (first.A,first.Radius);
        var (c2,r2) = (second.A,second.Radius);
        var link = DistancePair.Connector(first,second,null);
        var d = link.Length;
        Report(ctx, "C2C.Distance", d);
        Report(ctx, "C2C.Gap", d - r1 - r2);
        new PixelGeometry.Segment(c1, c2).Attach(ctx, p, "Distance", "C2C.Distance");
        if (d > 0)
        {
            double dx = (c2.X - c1.X) / d, dy = (c2.Y - c1.Y) / d;
            new PixelGeometry.Segment(new(c1.X + dx * r1, c1.Y + dy * r1), new(c2.X - dx * r2, c2.Y - dy * r2))
                .Attach(ctx, p, "Gap", "C2C.Gap");
        }
        double angle = Geo.AngleDeg(c1,c2);
        if (p.Str("Output Angle Range") == "-90°-90°")
            angle = angle > 90 ? angle - 180 : angle < -90 ? angle + 180 : angle;
        Report(ctx,"Angle",angle);
        Report(ctx,"RimDistance",Math.Max(0,Math.Max(d-r1-r2,Math.Abs(r1-r2)-d)));
        DistancePair.Display(ctx,p,Driver,link);
        foreach(var (n,c,r) in new[]{(1,c1,r1),(2,c2,r2)})
        {
            ctx.Vars.Set("Circle"+n,new CircleObj { CenterX=c.X, CenterY=c.Y, Radius=r });
            ctx.Vars.Set("Center"+n,new PointObj { X=c.X, Y=c.Y });
            ctx.Vars.Set("Diameter"+n,2*r);
            new PixelGeometry.Ellipse(c,new(r,0),new(0,r)).Attach(ctx,p,"Diameter"+n);
            if(p.Bool("Circle"+n))DetectionOverlay2D.Add(ctx,p,Driver,"circle2d",new(){{"Center",DetectionOverlay2D.XY(c.X,c.Y)},{"Radius",r}},"Circle"+n+" Attribute");
            if(p.Bool("Circle Center"+n))DetectionOverlay2D.Point(ctx,p,Driver,c.X,c.Y,"Circle Center"+n+" Attribute");
        }
        if(d>0&&d<=r1+r2&&d>=Math.Abs(r1-r2))
        {
            var along=(r1*r1-r2*r2+d*d)/(2*d);var height=Math.Sqrt(Math.Max(0,r1*r1-along*along));
            var x=c1.X+along*(c2.X-c1.X)/d;var y=c1.Y+along*(c2.Y-c1.Y)/d;
            Report(ctx,"Intersection Point 1 X",x-height*(c2.Y-c1.Y)/d);Report(ctx,"Intersection Point 1 Y",y+height*(c2.X-c1.X)/d);
            Report(ctx,"Intersection Point 2 X",x+height*(c2.Y-c1.Y)/d);Report(ctx,"Intersection Point 2 Y",y-height*(c2.X-c1.X)/d);
            if(p.Bool("Intersection Point1"))DetectionOverlay2D.Point(ctx,p,Driver,x-height*(c2.Y-c1.Y)/d,y+height*(c2.X-c1.X)/d,"Intersection Point1 Attribute");
            if(p.Bool("Intersection Point2"))DetectionOverlay2D.Point(ctx,p,Driver,x+height*(c2.Y-c1.Y)/d,y-height*(c2.X-c1.X)/d,"Intersection Point2 Attribute");
        }
        summary = $"圆心距 {d:0.000}，间隙 {d - r1 - r2:0.000}";
        return true;
    }
}

public class L2LMeasureOp : MeasureOp
{
    public override string Driver => "Basic L2L Measure";
    protected override bool Measure(OpContext ctx, ParamBag p, out string summary)
    {
        var (first,second) = DistancePair.Resolve(ctx,p,false);
        var (a1,b1) = (first.A,first.B);
        var (a2,b2) = (second.A,second.B);
        var (d1, foot1) = Geo.PointToLine(a2, a1, b1);
        var (d2, foot2) = Geo.PointToLine(b2, a1, b1);
        var mode = p.Str(DistancePair.Mode,DistancePair.Baseline);
        var link = DistancePair.Connector(first,second,mode);
        var d = link.Length;
        Report(ctx, "L2L.Distance", d);
        Report(ctx, "L2L.DistanceStart", d1);
        Report(ctx, "L2L.DistanceEnd", d2);
        if (FieldMeasurement.ScaleFor(ctx.Images.Get(p.Int("IM In"))) is double scale)
        {
            ctx.Vars.Set("起点间距mm", d1 * scale);
            ctx.Vars.Set("终点间距mm", d2 * scale);
            ctx.Vars.Set("两端间距差mm", Math.Abs(d1 - d2) * scale);
        }
        Report(ctx,"AbsDistance",Math.Abs(d));Report(ctx,"Angle",Geo.LineAngle(a1,b1,a2,b2));
        new PixelGeometry.Segment(link.A,link.B).Attach(ctx, p, "Distance", "L2L.Distance", "AbsDistance");
        foreach (var (n,line) in new[] { (1,first), (2,second) })
        {
            ctx.Vars.Set("Segment"+n,new SegmentObj { X1=line.A.X,Y1=line.A.Y,X2=line.B.X,Y2=line.B.Y });
            ctx.Vars.Set("Length"+n,line.Length);
            new PixelGeometry.Segment(line.A,line.B).Attach(ctx,p,"Length"+n);
        }
        DistancePair.Display(ctx,p,Driver,link);
        new PixelGeometry.Segment(a2, foot1).Attach(ctx, p, "DistanceStart", "L2L.DistanceStart");
        new PixelGeometry.Segment(b2, foot2).Attach(ctx, p, "DistanceEnd", "L2L.DistanceEnd");
        DetectionOverlay2D.Segment(ctx,p,Driver,"Line1",a1,b1);DetectionOverlay2D.Segment(ctx,p,Driver,"Line2",a2,b2);
        if(Geometry2DMath.Intersection(a1,b1,a2,b2,out var intersection)){Report(ctx,"Intersection Point X",intersection.X);Report(ctx,"Intersection Point Y",intersection.Y);DetectionOverlay2D.Marker(ctx,p,Driver,"Intersection",intersection);}
        summary = $"{mode} {d:0.000} px（端点到线 {d1:0.000} / {d2:0.000}）";
        return true;
    }
}

public class L2LAngleOp : MeasureOp
{
    public override string Driver => "Basic L2L Angle";
    protected override bool Measure(OpContext ctx, ParamBag p, out string summary)
    {
        var (a1, b1) = Geo.Segment(p, "Line 1 Input");
        var (a2, b2) = Geo.Segment(p, "Line 2 Input");
        var ang = Geo.LineAngle(a1, b1, a2, b2);
        Report(ctx, "L2L.Angle", ang);
        Report(ctx, "L2L.Angle1", Geo.AngleDeg(a1, b1));
        Report(ctx, "L2L.Angle2", Geo.AngleDeg(a2, b2));
        DetectionOverlay2D.Segment(ctx,p,Driver,"Line 1",a1,b1);DetectionOverlay2D.Segment(ctx,p,Driver,"Line 2",a2,b2);
        summary = $"夹角 {ang:0.000}°";
        return true;
    }
}

public class L2EMeasureOp : MeasureOp
{
    public override string Driver => "Basic L2E Measure";
    protected override bool Measure(OpContext ctx, ParamBag p, out string summary)
    {
        var (a, b) = Geo.Segment(p, "Line Input");
        var (c, rx, ry, rotation) = Geo.Ellipse(p, "Ellipse Input");if(rx<=0||ry<=0)throw new ArgumentException("椭圆半轴无效");
        var nearest=Geometry2DMath.EllipseToLine(a,b,c,rx,ry,rotation);var d=nearest.distance;
        Report(ctx, "L2E.Distance", d);
        new PixelGeometry.Segment(nearest.point, nearest.foot).Attach(ctx, p, "Distance", "L2E.Distance");
        DetectionOverlay2D.Segment(ctx,p,Driver,"Line Segment",a,b);DetectionOverlay2D.Ellipse(ctx,p,Driver,"Ellipse",c,rx,ry,rotation);DetectionOverlay2D.Marker(ctx,p,Driver,"Ellipse Center",c);
        foreach(var point in Geometry2DMath.LineEllipse(a,b,c,rx,ry,rotation))DetectionOverlay2D.Marker(ctx,p,Driver,"Intersection Points",point);
        DetectionOverlay2D.Text(ctx,p,Driver,"Distance Text",new((nearest.point.X+nearest.foot.X)/2,(nearest.point.Y+nearest.foot.Y)/2),d.ToString("0.###",CultureInfo.InvariantCulture));
        summary = $"线到椭圆距离 {d:0.000}";
        return true;
    }
}

public sealed class L2CMeasureOp:MeasureOp
{
    public override string Driver=>"Basic L2C Measure";
    protected override bool Measure(OpContext ctx,ParamBag p,out string summary)
    {
        var (a,b)=Geo.Segment(p,"Line Input");var (center,radius)=Geo.Circle(p,"Circle Input");
        if(Geo.Dist(a,b)<1e-12||radius<=0)throw new ArgumentException("直线或圆无效");
        var projected=Geo.PointToLine(center,a,b);var distance=Math.Max(0,projected.dist-radius);
        var nearest=projected.dist>1e-12?new Point2d(center.X+(projected.foot.X-center.X)*radius/projected.dist,center.Y+(projected.foot.Y-center.Y)*radius/projected.dist):new Point2d(center.X+radius,center.Y);
        Report(ctx,"L2C.Distance",distance);Report(ctx,"L2C.CenterDistance",projected.dist);
        Report(ctx,"Foot Point X",projected.foot.X);Report(ctx,"Foot Point Y",projected.foot.Y);
        DetectionOverlay2D.Segment(ctx,p,Driver,"Line Segment",a,b);DetectionOverlay2D.Line(ctx,p,Driver,"Through Line",a,new(b.X-a.X,b.Y-a.Y));DetectionOverlay2D.Circle(ctx,p,Driver,"Circle",center,radius);DetectionOverlay2D.Marker(ctx,p,Driver,"Circle Center",center);DetectionOverlay2D.Marker(ctx,p,Driver,"Foot Point",projected.foot);
        var crossings=Geometry2DMath.LineEllipse(a,b,center,radius,radius,0);
        new PixelGeometry.Segment(center, projected.foot).Attach(ctx, p, "Center Distance", "L2C.CenterDistance");
        var onLine = distance > 0 ? projected.foot : crossings.Length > 0 ? crossings[0] : nearest;
        new PixelGeometry.Segment(distance > 0 ? nearest : onLine, onLine).Attach(ctx, p, "Distance", "L2C.Distance");
        DetectionOverlay2D.Distance(ctx,p,Driver,crossings.Length>0?crossings[0]:nearest,crossings.Length>0?crossings[0]:projected.foot,distance);
        for(var i=0;i<crossings.Length;i++){Report(ctx,"Intersection Point "+(i+1)+" X",crossings[i].X);Report(ctx,"Intersection Point "+(i+1)+" Y",crossings[i].Y);DetectionOverlay2D.Marker(ctx,p,Driver,"Intersection Point"+(i+1),crossings[i]);}
        summary=$"线圆距离 {distance:0.###}";return true;
    }
}

public class P2PMidOp : MeasureOp
{
    public override string Driver => "Basic P2P Mid";
    protected override bool Measure(OpContext ctx, ParamBag p, out string summary)
    {
        var a = Geo.Point(p, "Point1 Input");
        var b = Geo.Point(p, "Point2 Input");
        var mx = (a.X + b.X) / 2;
        var my = (a.Y + b.Y) / 2;
        Report(ctx, "P2PMid.X", mx);
        Report(ctx, "P2PMid.Y", my);
        Report(ctx, "P2PMid.Distance", Geo.Dist(a, b));
        new PixelGeometry.Segment(a, b).Attach(ctx, p, "Distance", "P2PMid.Distance");
        ctx.Vars.Set("Mid Point",new PointObj{X=mx,Y=my});
        DetectionOverlay2D.Marker(ctx,p,Driver,"Point 1",a);DetectionOverlay2D.Marker(ctx,p,Driver,"Point 2",b);DetectionOverlay2D.Marker(ctx,p,Driver,"Mid Point",new(mx,my));
        summary = $"中点 ({mx:0.000},{my:0.000})，距离 {Geo.Dist(a, b):0.000}";
        return true;
    }
}

public class PixelStatisticsOp : MeasureOp
{
    public override string Driver => "Basic Pixel Statistics";
    protected override bool Measure(OpContext ctx, ParamBag p, out string summary)
    {
        var src = ctx.Images.Get(p.Int("IM In", 0));
        if (src == null) { summary = "输入图像为空"; return false; }
        using var gray = Img.ToGray8(src);using var mask=ImageRegions2D.Mask(ctx,p,gray.Size());
        if(Cv2.CountNonZero(mask)==0)throw new ArgumentException("检测区域没有有效像素");
        Cv2.MinMaxLoc(gray, out var min, out var max, out var minLoc, out var maxLoc,mask);
        Cv2.MeanStdDev(gray, out var mean, out var std,mask);
        DetectionOverlay2D.MaskOutline(ctx,p,Driver,mask,"Detection Area");DetectionOverlay2D.ReferencePoints(ctx,p,Driver);
        Report(ctx, "Pixel.Min", min);
        Report(ctx, "Pixel.Max", max);
        Report(ctx, "Pixel.Mean", mean.Val0);
        Report(ctx, "Pixel.Std", std.Val0);
        summary = $"Min {min} Max {max} Mean {mean.Val0:0.00} Std {std.Val0:0.00}";
        return true;
    }
}

public class ClarityOp : MeasureOp
{
    public override string Driver => "Basic Clarity";
    protected override bool Measure(OpContext ctx, ParamBag p, out string summary)
    {
        var src = ctx.Images.Get(p.Int("IM In", 0));
        if (src == null) { summary = "输入图像为空"; return false; }
        using var gray = Img.ToGray8(src);
        using var mask=ImageRegions2D.Mask(ctx,p,gray.Size());if(Cv2.CountNonZero(mask)==0)throw new ArgumentException("检测区域没有有效像素");
        using var lap = new Mat();
        Cv2.Laplacian(gray, lap, MatType.CV_64F);
        Cv2.MeanStdDev(lap, out _, out var std,mask);
        var clarity = std.Val0 * std.Val0;
        Report(ctx, "Clarity.Value", clarity);
        DetectionOverlay2D.MaskOutline(ctx,p,Driver,mask,"Detection Area");DetectionOverlay2D.ReferencePoints(ctx,p,Driver);
        summary = $"清晰度 {clarity:0.00}";
        return true;
    }
}

public class EdgeWidthOp : MeasureOp
{
    public override string Driver => "Basic Edge Width";
    protected override bool Measure(OpContext ctx, ParamBag p, out string summary)
        =>EdgePairResults2D.Measure(ctx,p,Driver,out summary);
}

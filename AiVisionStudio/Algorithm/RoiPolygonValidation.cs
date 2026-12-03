namespace AiVisionStudio.Algorithm;

/// <summary>Simple polygon validation shared by image masks and cloud regions.</summary>
public static class RoiPolygonValidation
{
    public static void Validate(IReadOnlyList<(double X,double Y)> points)
    {
        if(points==null||points.Count<3||points.Count>10000||points.Any(p=>!double.IsFinite(p.X)||!double.IsFinite(p.Y)))
            throw new ArgumentException("多边形需要 3–10,000 个有限坐标顶点");
        var span=Math.Max(points.Max(p=>p.X)-points.Min(p=>p.X),points.Max(p=>p.Y)-points.Min(p=>p.Y));
        if(!double.IsFinite(span)||span<=0)throw new ArgumentException("多边形顶点不能全部重合");
        // The tolerance follows the geometry's units, not a fixed image-pixel or mm scale.
        var epsilon=span*1e-12;var crossEpsilon=span*span*1e-14;
        bool Equal((double X,double Y) a,(double X,double Y) b)=>Math.Abs(a.X-b.X)<=epsilon&&Math.Abs(a.Y-b.Y)<=epsilon;
        int count=points.Count;if(Equal(points[0],points[^1]))count--;
        if(count<3)throw new ArgumentException("多边形至少需要三个不同的顶点");
        double Cross((double X,double Y) a,(double X,double Y) b,(double X,double Y) c)
            =>(b.X-a.X)*(c.Y-a.Y)-(b.Y-a.Y)*(c.X-a.X);
        bool On((double X,double Y) a,(double X,double Y) b,(double X,double Y) p)
            =>p.X>=Math.Min(a.X,b.X)-epsilon&&p.X<=Math.Max(a.X,b.X)+epsilon&&p.Y>=Math.Min(a.Y,b.Y)-epsilon&&p.Y<=Math.Max(a.Y,b.Y)+epsilon;
        bool Intersect((double X,double Y) a,(double X,double Y) b,(double X,double Y) c,(double X,double Y) d)
        {
            if(Math.Max(a.X,b.X)+epsilon<Math.Min(c.X,d.X)||Math.Max(c.X,d.X)+epsilon<Math.Min(a.X,b.X)
                ||Math.Max(a.Y,b.Y)+epsilon<Math.Min(c.Y,d.Y)||Math.Max(c.Y,d.Y)+epsilon<Math.Min(a.Y,b.Y))return false;
            var x=Cross(a,b,c);var y=Cross(a,b,d);var z=Cross(c,d,a);var w=Cross(c,d,b);
            return ((x>crossEpsilon&&y< -crossEpsilon)||(x< -crossEpsilon&&y>crossEpsilon))
                &&((z>crossEpsilon&&w< -crossEpsilon)||(z< -crossEpsilon&&w>crossEpsilon))
                ||Math.Abs(x)<=crossEpsilon&&On(a,b,c)||Math.Abs(y)<=crossEpsilon&&On(a,b,d)
                ||Math.Abs(z)<=crossEpsilon&&On(c,d,a)||Math.Abs(w)<=crossEpsilon&&On(c,d,b);
        }
        double area=0;
        for(int i=0;i<count;i++)
        {
            var a=points[i];var b=points[(i+1)%count];
            if(Equal(a,b))throw new ArgumentException("多边形相邻顶点不能重合");
            area+=Cross(points[0],a,b);
            for(int j=i+2;j<count;j++)
            {
                if(i==0&&j==count-1)continue;
                if(Intersect(a,b,points[j],points[(j+1)%count]))throw new ArgumentException("多边形边不能相交，请调整顶点");
            }
        }
        if(!double.IsFinite(area)||Math.Abs(area)<=crossEpsilon)throw new ArgumentException("多边形面积为零或顶点共线");
    }
}

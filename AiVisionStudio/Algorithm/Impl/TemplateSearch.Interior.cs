using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

internal static partial class TemplateSearch
{
    // Only closed, compact contours wholly inside the enabled mask count.
    // A Canny edge can produce two almost identical loops, one on each side.
    private static Point[][] InteriorContours(Point[][] all,Size size,Mat valid)
    {
        int side=Math.Min(size.Width,size.Height);
        var loops=new List<Point[]>();
        var centers=new List<Point>();
        foreach(var path in all)
        {
            if(path.Length<12 || path.Length>side*2 || path[0].DistanceTo(path[^1])>1.5) continue;
            var box=Cv2.BoundingRect(path);
            int major=Math.Max(box.Width,box.Height), minor=Math.Min(box.Width,box.Height);
            if(minor<Math.Max(4,side/22) || major>side*.32 || major>minor*2 ||
               box.X<size.Width*.12 || box.Y<size.Height*.12 ||
               box.Right>size.Width*.88 || box.Bottom>size.Height*.88 ||
               Cv2.ContourArea(path)<.4*box.Width*box.Height) continue;
            if(valid!=null)
            {
                using var area=new Mat(valid,box);
                if(Cv2.CountNonZero(area)!=area.Total()) continue;
            }
            var center=new Point(box.X+box.Width/2,box.Y+box.Height/2);
            if(centers.Any(c=>c.DistanceTo(center)<major*.35)) continue;
            centers.Add(center);
            loops.Add(path);
            if(loops.Count>=16) break;
        }
        return loops.ToArray();
    }

    private static int MissingContours(Point[] points,Point[][] loops)
    {
        var supported=new HashSet<Point>(points);
        bool Near(Point q)
        {
            for(int i=-1;i<=1;i++)
                for(int j=-1;j<=1;j++)
                    if(supported.Contains(new Point(q.X+i,q.Y+j))) return true;
            return false;
        }
        return loops.Count(c=>c.Count(Near)<.45*c.Length);
    }

    // Compare actual gradient agreement at the trained pose and off-angle
    // poses. Repeated concentric rims also score well at incorrect angles.
    private static double Distinctiveness(Point[][] paths,Size size,Pixel[] pixels)
    {
        var points=paths.SelectMany(c=>c).Distinct().ToArray();
        int cx=size.Width/2,cy=size.Height/2;
        double Response(double angle)
        {
            var (s,c)=Math.SinCos(angle);
            double sum=0;
            int n=0;
            for(int j=0;j<points.Length;j+=Math.Max(1,points.Length/1024))
            {
                var p=points[j];
                int x=(int)Math.Round((p.X-cx)*c-(p.Y-cy)*s)+cx;
                int y=(int)Math.Round((p.Y-cy)*c+(p.X-cx)*s)+cy;
                if((uint)x>=size.Width || (uint)y>=size.Height) continue;
                var a=pixels[p.Y*size.Width+p.X];
                var b=pixels[y*size.Width+x];
                sum+=(a.U*c-a.V*s)*b.U+(a.U*s+a.V*c)*b.V;
                n++;
            }
            return sum/Math.Max(1,n);
        }
        return Response(0)-(Response(.47)+Response(-.47)+Response(1.13)+Response(-1.13))/4;
    }
}

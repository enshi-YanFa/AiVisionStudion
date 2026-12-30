using OpenCvSharp;
using OpenCvSharp.Features2D;

namespace AiVisionStudio.Algorithm.Impl;

public sealed partial class ImageFrameMeanOp
{
    internal static bool IsGeometric(string mode) =>
        mode is "自动适应" or "平移＋旋转" or "平移＋旋转＋缩放" or "透视变换";

    // Fit a first-to-second mapping in original pixel units. The reference ROI selects
    // features, not a hard boundary on where they may move in the second exposure.
    private static string RegisterPair(OpContext ctx, ParamBag p, Mat first, Mat second, Rect search,
        Rect area, double limit, double confidence, out Mat aligned, out double dx, out double dy, out double score)
    {
        aligned=null;
        dx=dy=score=0;
        var mode=p.Str("AlignmentMode");
        bool perspective=mode=="透视变换";
        double rotation=Number(p,"MaxRotation",5,0,45);
        double change=mode=="平移＋旋转" ? 0 : Number(p,"MaxScaleChange",5,0,30)/100;
        double ratio=Math.Min(1,1800d/Math.Max(first.Width,first.Height));
        using var sift=SIFT.Create(2500);
        Point2f[] Features(Mat image,Rect region,Mat descriptors)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            using var crop=new Mat(image,region);
            using var reduced=new Mat();
            using var gray=new Mat();
            Cv2.Resize(crop,reduced,new Size(Math.Max(1,(int)Math.Round(region.Width*ratio)),
                Math.Max(1,(int)Math.Round(region.Height*ratio))),0,0,InterpolationFlags.Area);
            if (Math.Min(reduced.Width,reduced.Height)<16) return [];
            Cv2.MinMaxLoc(reduced,out double low,out double high);
            if (high<=low) return [];
            reduced.ConvertTo(gray,MatType.CV_8U,255/(high-low),-low*255/(high-low));
            sift.DetectAndCompute(gray,null,out var points,descriptors);
            return points.Select(k=>new Point2f(
                (float)(region.X+(k.Pt.X+.5)*region.Width/gray.Width-.5),
                (float)(region.Y+(k.Pt.Y+.5)*region.Height/gray.Height-.5))).ToArray();
        }
        using var a=new Mat();
        using var b=new Mat();
        var src=Features(first,search,a);
        var dst=Features(second,new Rect(0,0,second.Width,second.Height),b);
        int minimum=perspective ? 16 : 8;
        if (src.Length<minimum || dst.Length<minimum) return "配准特征不足，请框选纹理清晰的工件区域";
        using var matcher=new BFMatcher(NormTypes.L2);
        var matches=matcher.KnnMatch(a,b,2).Where(m=>m.Length==2 && m[0].Distance<.75*m[1].Distance)
            .Select(m=>m[0]).OrderBy(m=>m.Distance).DistinctBy(m=>m.TrainIdx).ToArray();
        if (matches.Length<minimum) return "可靠匹配点不足";
        var from=matches.Select(m=>src[m.QueryIdx]).ToArray();
        var to=matches.Select(m=>dst[m.TrainIdx]).ToArray();
        using var input=InputArray.Create(from);
        using var target=InputArray.Create(to);
        using var mask=new Mat();
        using var h=perspective ? Cv2.FindHomography(input,target,HomographyMethods.Ransac,2.5,mask)
            : Cv2.EstimateAffinePartial2D(input,target,mask,RobustEstimationAlgorithms.RANSAC,2.5);
        if (h.Empty()) return "无法估计工件几何变化";
        var ids=Enumerable.Range(0,from.Length).Where(i=>mask.At<byte>(i)!=0).ToArray();
        score=(double)ids.Length/from.Length;
        if (ids.Length<minimum || score<Math.Max(.45,confidence)) return $"配准内点比例不足 {score:P0}";
        if (ids.Max(i=>from[i].X)-ids.Min(i=>from[i].X)<search.Width*.15 ||
            ids.Max(i=>from[i].Y)-ids.Min(i=>from[i].Y)<search.Height*.15)
            return "匹配点过于集中，请缩小工件 ROI";

        Point2d Map(double x,double y)
        {
            double w=perspective ? h.At<double>(2,0)*x+h.At<double>(2,1)*y+h.At<double>(2,2) : 1;
            return new((h.At<double>(0,0)*x+h.At<double>(0,1)*y+h.At<double>(0,2))/w,
                (h.At<double>(1,0)*x+h.At<double>(1,1)*y+h.At<double>(1,2))/w);
        }
        double cx=search.X+(search.Width-1)*.5, cy=search.Y+(search.Height-1)*.5;
        var center=Map(cx,cy);
        dx=center.X-cx; dy=center.Y-cy;
        var axis=Map(cx+1,cy)-center;
        double scale=Math.Sqrt(axis.X*axis.X+axis.Y*axis.Y);
        double angle=-Math.Atan2(axis.Y,axis.X)*180/Math.PI;
        ctx.Vars.Set("RotationDeg",angle);
        ctx.Vars.Set("ScaleRatio",scale);
        if (!double.IsFinite(scale+angle+dx+dy) || scale<.5 || Math.Sqrt(dx*dx+dy*dy)>limit)
            return $"中心位移异常或超过 {limit:F1} px";
        if (!perspective)
        {
            // Avoid resampling when the fitted rotation/zoom is negligible at the ROI edges.
            double radius=.5*Math.Sqrt((double)search.Width*search.Width+(double)search.Height*search.Height);
            bool translate=mode=="自动适应" && radius*Math.Sqrt(Math.Pow(axis.X-1,2)+axis.Y*axis.Y)<.15;
            double u=translate ? 1 : change==0 ? axis.X/scale : axis.X;
            double v=translate ? 0 : change==0 ? axis.Y/scale : axis.Y;
            h.Set(0,0,u); h.Set(0,1,-v); h.Set(1,0,v); h.Set(1,1,u);
            h.Set(0,2,center.X-u*cx+v*cy); h.Set(1,2,center.Y-v*cx-u*cy);
        }
        double error=Math.Sqrt(ids.Average(i=>{
            var q=Map(from[i].X,from[i].Y);
            return Math.Pow(q.X-to[i].X,2)+Math.Pow(q.Y-to[i].Y,2);
        }));
        ctx.Vars.Set("RegistrationError",error);
        if (!double.IsFinite(error) || error>1.5) return $"配准误差过大 {error:F2} px";
        foreach(double x in new double[]{area.X,area.Right-1})
        foreach(double y in new double[]{area.Y,area.Bottom-1})
        {
            var origin=Map(x,y);
            var u=Map(x+1,y)-origin;
            var v=Map(x,y+1)-origin;
            double det=u.X*v.Y-u.Y*v.X;
            double norm=u.X*u.X+u.Y*u.Y+v.X*v.X+v.Y*v.Y;
            double largest=Math.Sqrt((norm+Math.Sqrt(Math.Max(0,norm*norm-4*det*det)))/2);
            if (!double.IsFinite(largest) || det<=0 || largest>1+change+1e-6 || det/largest<1-change-1e-6 ||
                Math.Abs(Math.Atan2(u.Y,u.X)*180/Math.PI)>rotation+1e-6)
                return $"旋转或缩放超限，角度 {angle:F2}°，倍率 {scale:F4}";
        }
        ctx.CancellationToken.ThrowIfCancellationRequested();
        // Offset the inverse map for a cropped destination. Transparent borders retain the first exposure.
        for(int row=0, rows=h.Rows;row<rows;row++)
            h.Set(row,2,h.At<double>(row,2)+area.X*h.At<double>(row,0)+area.Y*h.At<double>(row,1));
        using var original=new Mat(first,area);
        aligned=original.Clone();
        const InterpolationFlags flags=InterpolationFlags.Linear|InterpolationFlags.WarpInverseMap;
        try
        {
            if (perspective) Cv2.WarpPerspective(second,aligned,h,area.Size,flags,BorderTypes.Transparent);
            else Cv2.WarpAffine(second,aligned,h,area.Size,flags,BorderTypes.Transparent);
        }
        catch { aligned.Dispose(); throw; }
        return null;
    }
}

using OpenCvSharp;
using static AiVisionStudio.Algorithm.Impl.DetectionOverlay2D;

namespace AiVisionStudio.Algorithm.Impl;

public partial class ShapeMatchOp
{
    internal static Mat AlignedPatch(Mat image, Size size, TemplateSearch.Hit hit)
    {
        var (s,c) = Math.SinCos(hit.Angle * Math.PI / 180);
        using var transform = Mat.FromArray(new double[,] {
            { c*hit.Scale, -s*hit.ScaleY, hit.X - size.Width*c*hit.Scale/2 + size.Height*s*hit.ScaleY/2 },
            { s*hit.Scale,  c*hit.ScaleY, hit.Y - size.Width*s*hit.Scale/2 - size.Height*c*hit.ScaleY/2 }
        });
        var patch = new Mat();
        Cv2.WarpAffine(image, patch, transform, size, InterpolationFlags.Linear | InterpolationFlags.WarpInverseMap, BorderTypes.Replicate);
        return patch;
    }

    internal static Mat EdgeMap(Mat image)
    {
        using var smooth = new Mat();
        Cv2.GaussianBlur(image,smooth,new Size(3,3),.8);
        Cv2.MeanStdDev(smooth,out _,out var dev);
        double high = Math.Clamp(dev.Val0 * 1.2, 10, 100);
        var edges = new Mat();
        Cv2.Canny(smooth,edges,.4*high,high,3,true);
        return edges;
    }

    private static Mat Difference(Mat source, Mat expected, Mat valid)
    {
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(5,5));
        var diff = new Mat();
        Cv2.Dilate(expected,diff,kernel);
        Cv2.Subtract(source,diff,diff);
        if (valid != null) Cv2.BitwiseAnd(valid,diff,diff);
        return diff;
    }

    private void DrawMatchDetails(OpContext ctx, ParamBag p, TemplateSearch.Hit hit, Point2d center,
        int index, double angle, Mat model, Mat image, Mat valid)
    {
        var labels = new List<string>();
        if (p.Bool("Show Match Index")) labels.Add($"#{index}");
        if (p.Bool("Show Match Score")) labels.Add($"{hit.Score:F3}");
        if (p.Bool("Show Match Angle")) labels.Add($"{angle:F2}°");
        if (labels.Count > 0)
            Add(ctx,p,Driver,"text2d",new() { ["Position"]=XY(center.X+8,center.Y+8),
                ["Text"]=string.Join("  ",labels), ["_size"]=p.Int("Match Font Size",14) }, "Display Center Point Attribute");
        if (p.Bool("Show Match Axes"))
        {
            var (s,c) = Math.SinCos(angle * Math.PI/180);
            double span=Math.Clamp(Math.Min(model.Width*hit.Scale,model.Height*hit.ScaleY)*.25,12,70);
            void Axis(double x,double y,string color,string name)
            {
                var end=XY(center.X+x*span,center.Y+y*span);
                Add(ctx,p,Driver,"segment2d",new() { ["Start"]=XY(center.X,center.Y),["End"]=end,["_color"]=color,["_thickness"]=2 });
                Add(ctx,p,Driver,"text2d",new() { ["Position"]=end,["Text"]=name,["_color"]=color });
            }
            Axis(c,s,"#FF785F","X");
            Axis(-s,c,"#56E3A0","Y");
        }
        if (!p.Bool("Show Missing Edges") && !p.Bool("Show Extra Edges")) return;
        using var aligned=AlignedPatch(image,model.Size(),hit);
        using var reference=EdgeMap(model);
        using var observed=EdgeMap(aligned);
        void Show(Mat a,Mat b,string color)
        {
            using var diff=Difference(a,b,valid);
            Cv2.FindContours(diff,out Point[][] runs,out _,RetrievalModes.List,ContourApproximationModes.ApproxSimple);
            var (s,c)=Math.SinCos(hit.Angle*Math.PI/180);
            foreach (var run in runs.OrderByDescending(r=>r.Length).Take(128))
            {
                object Transform(Point q)
                {
                    double x=(q.X-model.Width/2d)*hit.Scale, y=(q.Y-model.Height/2d)*hit.ScaleY;
                    return XY(hit.X+c*x-s*y,hit.Y+s*x+c*y);
                }
                if (run.Length>=2) Add(ctx,p,Driver,"trace2d",new() { ["Points"]=run.Select(Transform).ToArray(),["_color"]=color,["_thickness"]=2 });
            }
        }
        if (p.Bool("Show Missing Edges")) Show(reference,observed,"#FF625D");
        if (p.Bool("Show Extra Edges")) Show(observed,reference,"#FFCB4D");
    }
}

using OpenCvSharp;
using System.IO;

namespace AiVisionStudio.Algorithm.Impl;

public partial class ShapeMatchOp
{
    internal record SampleResult(string Path, double? Score, string Status, TemplateSearch.Hit? Pose);
    internal record Composite(byte[] Bytes, List<SampleResult> Rows, int Included, double Sigma);

    // Offline samples are independent, full images. Alignment always uses the geometric
    // center and physical angle, without the user's output-origin correction.
    internal static Composite TrainCollection(byte[] bytes, string[] files, ParamBag p, int percent,
        bool validateOnly, CancellationToken token, IProgress<int> progress = null)
    {
        if (percent is < 1 or > 100) throw new ArgumentException("最小出现比例应为 1～100%");
        using var raw = Cv2.ImDecode(bytes,ImreadModes.Grayscale);
        using var valid = TemplateSearch.ReadMask(bytes);
        if (raw.Empty()) throw new ArgumentException("训练图像无效");
        var region=TemplateRegion.ReadOrCrop(bytes,raw.Width,raw.Height);
        string filter=p.Str("Shape Filter","Adaptive");
        double manual=p.Dbl("Shape Sigma",4);
        if (filter=="Adaptive" && region?.CompositeSigma is double fixedSigma)
        {
            filter="Gaussian";
            manual=fixedSigma;
        }
        var trained=TemplateSearch.Train(raw,valid,p.Int("Edge Threshold"),p.Int("Min Contour Length",10),
            p.Bool("Silhouette Only",true),p.Int("Edge Low"),p.Str("Outline Mode","AutoOutline"),filter,manual);
        if (trained.Count < 4) throw new ArgumentException(TemplateSearch.NoFeatures);
        using var smooth = new Mat();
        TemplateSearch.Smooth(raw,smooth,trained.Sigma);
        var model=trained.Sigma>0?smooth:raw;
        double threshold=p.Dbl("Shape Min Score",.7);
        double start=p.Dbl("Shape Start Angle",-180), end=p.Dbl("Shape End Angle",180);
        if (p.Bool("Fixed Angle Enabled")) start=end=p.Dbl("Fixed Angle");
        var profile=Enum.Parse<TemplateSearch.Profile>(p.Str("Search Profile","Balanced"));
        var precision=new TemplateSearch.Precision(p.Dbl("Shape Angle Step"), p.Bool("Limit Levels")?p.Int("Num Levels",4):6,
            true,profile,p.Int("Search Contrast"),p.Str("Feature Grain","AutoGrain"));
        if(trained.Missing==0 && trained.Interior is {Length:>=2} && p.Bool("Verify Inner Features",true))
            precision=precision with {Interior=trained.Interior};
        var rows = new List<SampleResult>();
        using var sum = new Mat(raw.Size(),MatType.CV_32FC1,Scalar.Black);
        using var votes = new Mat(raw.Size(),MatType.CV_32FC1,Scalar.Black);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse,new Size(9,9));
        int used=0;
        foreach (string file in files)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var src=Cv2.ImRead(file,ImreadModes.Grayscale);
                if (src.Empty()) throw new IOException("无法读取图片");
                using var filtered=new Mat();
                TemplateSearch.Smooth(src,filtered,trained.Sigma);
                var image=trained.Sigma>0?filtered:src;
                double peak=0;
                var hits=SearchScales(image,model,null,valid,trained.Paths,true,start,end,threshold,.5,1,precision,p,
                    token,h=>peak=Math.Max(peak,h.Score),null);
                if (hits.Count==0) rows.Add(new(file,peak,"低于阈值",null));
                else
                {
                    var h=hits[0];
                    if (!validateOnly)
                    {
                        using var patch=AlignedPatch(src,model.Size(),h);
                        using var edgePatch=AlignedPatch(image,model.Size(),h);
                        using var edges=EdgeMap(edgePatch);
                        Cv2.Dilate(edges,edges,kernel);
                        Cv2.Add(patch,sum,sum,null,MatType.CV_32FC1.Value);
                        Cv2.Add(edges,votes,votes,null,MatType.CV_32FC1.Value);
                    }
                    used++;
                    rows.Add(new(file,h.Score,validateOnly?"通过":"参与训练",h));
                }
            }
            catch(Exception ex) when (ex is IOException or OpenCVException or ArgumentException)
            {
                rows.Add(new(file,null,ex.Message,null));
            }
            progress?.Report(rows.Count);
        }
        if (validateOnly || used<2) return new(null,rows,used,trained.Sigma);
        using var mean=new Mat();
        sum.ConvertTo(mean,MatType.CV_8UC1,1d/used);
        using var stable=new Mat();
        Cv2.Threshold(votes,stable,255*Math.Ceiling(used*percent/100d)-1,255,ThresholdTypes.Binary);
        stable.ConvertTo(stable,MatType.CV_8UC1);
        if (valid!=null) Cv2.BitwiseAnd(stable,valid,stable);
        if (Cv2.CountNonZero(stable)<4) return new(null,rows,used,trained.Sigma);
        using var packed=new Mat();
        Cv2.Merge([mean,mean,mean,stable],packed);
        var metadata=region ?? new TemplateRegion("legacy",0,0,raw.Width,raw.Height,0,0,[],0,0);
        var result=(metadata with { CompositeSigma=trained.Sigma }).Attach(packed.ImEncode(".png"),
            TemplateOrigin.Read(bytes,raw.Width,raw.Height));
        return new(result,rows,used,trained.Sigma);
    }
}

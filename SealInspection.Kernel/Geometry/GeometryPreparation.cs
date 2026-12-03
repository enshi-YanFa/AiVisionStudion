using SealInspection.Contracts;
namespace SealInspection.Geometry;

// Extracted from GeometricDetector.Detect without changing numerical operations.
// Kept separate so the imported reference sources remain available as a parity oracle.
public static class GeometryPreparation
{
    public sealed record Prepared(ScanGrid Surface, double[] Plane);
    static double[] Fit(ScanGrid s,Func<int,bool> select,CancellationToken token)
    {
        var indices=Enumerable.Range(0,s.Z.Length).Where(i=>s.Valid[i]&&select(i)).ToArray();
        if(indices.Length<200)throw new InvalidDataException("有效基板参考点不足200个");
        indices=indices.Where((_,j)=>j%Math.Max(1,indices.Length/20000)==0).ToArray();
        var coef=new double[3];var weights=Enumerable.Repeat(1d,indices.Length).ToArray();
        for(int iter=0;iter<12;iter++){token.ThrowIfCancellationRequested();var a=new double[3,3];var b=new double[3];
            for(int n=0;n<indices.Length;n++){int i=indices[n];double[] p=[i%s.Width*s.Dx,i/s.Width*s.Dy,1];for(int r=0;r<3;r++){b[r]+=weights[n]*p[r]*s.Z[i];for(int c=0;c<3;c++)a[r,c]+=weights[n]*p[r]*p[c];}}
            coef=Numerics.Solve3(a,b);double[] residual=indices.Select(i=>s.Z[i]-coef[0]*(i%s.Width*s.Dx)-coef[1]*(i/s.Width*s.Dy)-coef[2]).ToArray();
            double median=Numerics.Median(residual),sigma=Math.Max(.006,1.4826*Numerics.Median(residual.Select(v=>Math.Abs(v-median))));
            for(int n=0;n<weights.Length;n++){double u=(residual[n]-median)/(4.685*sigma);weights[n]=Math.Abs(u)>=1?0:Math.Pow(1-u*u,2);}
        }return coef;
    }
    public static Prepared Prepare(ScanGrid source, Annulus roi, GeometryOptions o,
        CancellationToken token=default, IProgress<string>? progress=null)
    {
        o.Validate();roi.Validate();progress?.Report("3D：重采样与 Tukey 基板拟合");var s=EcdReader.Resample(source,o.GridMm,token);
        bool Outside(int i)=>Math.Sqrt(Math.Pow(i%s.Width*s.Dx-roi.Cx,2)+Math.Pow(i/s.Width*s.Dy-roi.Cy,2))>roi.OuterRadius+o.BaseRingGapMm&&s.Gray[i]>35;
        // Exclude the cap/weld before the first fit, so a large cap cannot tilt the base reference.
        var plane=Fit(s,Outside,token);double norm=Math.Sqrt(1+plane[0]*plane[0]+plane[1]*plane[1]);
        double Height(int i)=>o.SurfaceDirection*(s.Z[i]-plane[0]*(i%s.Width*s.Dx)-plane[1]*(i/s.Width*s.Dy)-plane[2])/norm;
        plane=Fit(s,i=>Outside(i)&&Math.Abs(Height(i))<o.BaseGateMm,token);norm=Math.Sqrt(1+plane[0]*plane[0]+plane[1]*plane[1]);
        var height=new float[s.Z.Length];for(int i=0;i<height.Length;i++)height[i]=s.Valid[i]?(float)Height(i):float.NaN;
        var corrected=new ScanGrid(s.Width,s.Height,s.Dx,s.Dy,height,s.Gray,s.Valid);
        return new Prepared(corrected, plane);
    }
}

using SealInspection.Contracts;
namespace SealInspection.Geometry;

// This assembly has no neural-network/runtime dependencies. All Z measurements
// originate in valid scanner samples; missing data are never filled for measurement.
public sealed class GeometricDetector:IGeometryDetector
{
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
    public GeometryResult Detect(ScanGrid source,Annulus roi,Circle? opening,Circle? stepCenter,GeometryOptions o,CancellationToken token,IProgress<string>? progress=null)
    {
        o.Validate();roi.Validate();progress?.Report("3D：重采样与 Tukey 基板拟合");var s=EcdReader.Resample(source,o.GridMm,token);
        bool Outside(int i)=>Math.Sqrt(Math.Pow(i%s.Width*s.Dx-roi.Cx,2)+Math.Pow(i/s.Width*s.Dy-roi.Cy,2))>roi.OuterRadius+o.BaseRingGapMm&&s.Gray[i]>35;
        // Exclude the cap/weld before the first fit, so a large cap cannot tilt the base reference.
        var plane=Fit(s,Outside,token);double norm=Math.Sqrt(1+plane[0]*plane[0]+plane[1]*plane[1]);
        double Height(int i)=>o.SurfaceDirection*(s.Z[i]-plane[0]*(i%s.Width*s.Dx)-plane[1]*(i/s.Width*s.Dy)-plane[2])/norm;
        plane=Fit(s,i=>Outside(i)&&Math.Abs(Height(i))<o.BaseGateMm,token);norm=Math.Sqrt(1+plane[0]*plane[0]+plane[1]*plane[1]);
        var height=new float[s.Z.Length];for(int i=0;i<height.Length;i++)height[i]=s.Valid[i]?(float)Height(i):float.NaN;
        var corrected=new ScanGrid(s.Width,s.Height,s.Dx,s.Dy,height,s.Gray,s.Valid);
        return DetectCorrected(corrected,roi,opening,stepCenter,o,plane,token,progress);
    }
    public GeometryResult DetectCorrected(ScanGrid s,Annulus roi,Circle? opening,Circle? stepCenter,GeometryOptions o,double[]? plane=null,CancellationToken token=default,IProgress<string>? progress=null)
    {
        o.Validate();roi.Validate();if(Math.Abs(s.Dx-s.Dy)>1e-9)throw new ArgumentException("截面分析要求等距网格");
        int w=s.Width,h=s.Height,n=s.Z.Length;double step=s.Dx;var mask=new bool[n];var eligible=new bool[n];
        var dist=new float[n];for(int i=0;i<n;i++){mask[i]=roi.Contains(i%w*step,i/w*step);dist[i]=!s.Valid[i]?0:Math.Min(Math.Min(i%w+1,w-i%w),Math.Min(i/w+1,h-i/w));}
        for(int y=0;y<h;y++)for(int x=0;x<w;x++){int i=y*w+x;if(x>0)dist[i]=Math.Min(dist[i],dist[i-1]+1);if(y>0)dist[i]=Math.Min(dist[i],dist[i-w]+1);if(x>0&&y>0)dist[i]=Math.Min(dist[i],dist[i-w-1]+1.414214f);if(x+1<w&&y>0)dist[i]=Math.Min(dist[i],dist[i-w+1]+1.414214f);}
        for(int y=h-1;y>=0;y--)for(int x=w-1;x>=0;x--){int i=y*w+x;if(x+1<w)dist[i]=Math.Min(dist[i],dist[i+1]+1);if(y+1<h)dist[i]=Math.Min(dist[i],dist[i+w]+1);if(x+1<w&&y+1<h)dist[i]=Math.Min(dist[i],dist[i+w+1]+1.414214f);if(x>0&&y+1<h)dist[i]=Math.Min(dist[i],dist[i+w-1]+1.414214f);}
        var center=stepCenter??new Circle(roi.Cx,roi.Cy,roi.OuterRadius);int maxBin=(int)Math.Ceiling((roi.OuterRadius+2)/step);var bins=Enumerable.Range(0,maxBin+1).Select(_=>new List<double>()).ToArray();var radii=new int[n];
        for(int i=0;i<n;i++){int b=Math.Min(maxBin,(int)Math.Round(Math.Sqrt(Math.Pow(i%w*step-center.Cx,2)+Math.Pow(i/w*step-center.Cy,2))/step));radii[i]=b;if(s.Valid[i])bins[b].Add(s.Z[i]);}
        var med=new double[maxBin+1];var known=Enumerable.Range(0,med.Length).Where(i=>bins[i].Count>=20).ToArray();if(known.Length<10)throw new InvalidDataException("结构径向参考不足");
        var knownMedian=known.ToDictionary(b=>b,b=>Numerics.Median(bins[b]));
        for(int b=0;b<med.Length;b++)med[b]=knownMedian[known.MinBy(k=>Math.Abs(k-b))];
        med=Numerics.Smooth(med,1.5);var stepBins=new bool[med.Length];int margin=(int)Math.Ceiling(.06/step);
        for(int b=1;b<med.Length-1;b++)if(Math.Abs((med[b+1]-med[b-1])/(2*step))>o.StepSlope)for(int j=Math.Max(0,b-margin);j<=Math.Min(med.Length-1,b+margin);j++)stepBins[j]=true;
        for(int i=0;i<n;i++){bool hole=opening is not null&&Math.Sqrt(Math.Pow(i%w*step-opening.Cx,2)+Math.Pow(i/w*step-opening.Cy,2))<=opening.Radius+.12;eligible[i]=s.Valid[i]&&dist[i]*step>=o.MissingGuardMm&&!stepBins[radii[i]]&&!hole;}
        progress?.Report("3D：焊道形貌候选与双向截面验证");token.ThrowIfCancellationRequested();
        float[] Weighted(double sigma){var values=new float[n];var weights=new float[n];for(int i=0;i<n;i++)if(s.Valid[i]){values[i]=s.Z[i];weights[i]=1;}var a=Numerics.Blur(values,w,h,sigma/step);var b=Numerics.Blur(weights,w,h,sigma/step);for(int i=0;i<n;i++)a[i]/=Math.Max(1e-9f,b[i]);return a;}
        var fine=Weighted(.025);var broad=Weighted(.14);for(int i=0;i<n;i++)fine[i]-=broad[i];
        var noise=Enumerable.Range(0,n).Where(i=>eligible[i]&&!mask[i]&&radii[i]*step>roi.OuterRadius+.3).Select(i=>(double)fine[i]).ToArray();double nm=Numerics.Median(noise);double seed=Math.Max(o.SeedMm,noise.Length>50?4*1.4826*Numerics.Median(noise.Select(v=>Math.Abs(v-nm))):.008);
        var labels=new int[n];var candidates=new List<GeometryCandidate>();int boundary=0;
        foreach(int sign in new[]{-1,1}){var visited=new bool[n];for(int start=0;start<n;start++){if(start%w==0)token.ThrowIfCancellationRequested();if(visited[start]||!eligible[start]||sign*fine[start]<=seed*.55)continue;
            var component=new List<int>{start};visited[start]=true;int peak=start,minx=w,maxx=0,miny=h,maxy=0;bool inside=false,outside=false;
            for(int at=0;at<component.Count;at++){int p=component[at],x=p%w,y=p/w;inside|=mask[p];outside|=!mask[p];if(sign*fine[p]>sign*fine[peak])peak=p;minx=Math.Min(minx,x);maxx=Math.Max(maxx,x);miny=Math.Min(miny,y);maxy=Math.Max(maxy,y);
                for(int dy=-1;dy<=1;dy++)for(int dx=-1;dx<=1;dx++){int xx=x+dx,yy=y+dy;if(xx<0||yy<0||xx>=w||yy>=h)continue;int q=yy*w+xx;if(!visited[q]&&eligible[q]&&sign*fine[q]>seed*.55){visited[q]=true;component.Add(q);}}}
            if(!inside||component.Count*step*step<o.MinAreaMm2||sign*fine[peak]<seed)continue;if(outside){boundary++;continue;}
            if(Math.Sqrt(Math.Pow(maxx-minx+1,2)+Math.Pow(maxy-miny+1,2))*step>o.MaxSpanMm)continue;
            double px=peak%w*step,py=peak/w*step;Profile[]? profiles=null;
            foreach(double radius in new[]{.16,.25,.4,.65,.95}){var ps=new Profile?[4];for(int a=0;a<4;a++)ps[a]=Measure(s,roi,px,py,Math.Cos(a*Math.PI/4),Math.Sin(a*Math.PI/4),radius,sign,o);
                foreach(int a in new[]{0,1})if(ps[a] is {} p&&ps[a+2] is {} q&&Math.Abs(p.DepthOrHeightMm-q.DepthOrHeightMm)<=Math.Max(.025,.35*Math.Max(p.DepthOrHeightMm,q.DepthOrHeightMm))){profiles=[p,q];break;}if(profiles is not null)break;}
            if(profiles is null)continue;double depth=profiles.Min(p=>p.DepthOrHeightMm),width=profiles.Max(p=>p.ShoulderWidthMm);
            string kind=sign>0?"BLAST_CANDIDATE":width<=o.PinholeWidthMm&&depth>=o.PinholeDepthMm?"PINHOLE_CANDIDATE":"PIT_CANDIDATE";
            if(candidates.Any(c=>(c.Kind=="BLAST_CANDIDATE")== (sign>0)&&Math.Sqrt(Math.Pow(c.Xmm-px,2)+Math.Pow(c.Ymm-py,2))<.15))continue;
            var candidate=new GeometryCandidate(candidates.Count+1,kind,px,py,s.Z[peak],depth,width,component.Count*step*step,profiles);candidates.Add(candidate);foreach(int p in component)labels[p]=candidate.Id;
        }}
        progress?.Report("3D：360° 焊道展开与多径向连续性分析");
        var continuity=WeldContinuity.Analyze(s,roi,opening is null,o,token);
        var eval=new bool[n];for(int i=0;i<n;i++)eval[i]=eligible[i]&&mask[i];
        return new GeometryResult{Roi=roi,Plane=plane??[0,0,0],Surface=s,RoiMask=mask,Evaluable=eval,Labels=labels,Candidates=candidates,Sectors=continuity.Sectors,
            EvaluablePercent=100d*eval.Count(v=>v)/Math.Max(1,mask.Count(v=>v)),MissingInRoi=Enumerable.Range(0,n).Count(i=>mask[i]&&!s.Valid[i]),BoundaryRejected=boundary,
            WeldRecipeApplicable=opening is null,BrokenWeldArcs=continuity.Arcs.Select(a=>new[]{a.StartDeg,a.SpanDeg}).ToList(),GapArcs=continuity.Arcs,
            PolarMap=continuity.Map,ContinuityObservedPercent=continuity.ObservedPercent,WeldCoveragePercent=continuity.CoveragePercent,LeakWeldCandidate=continuity.LeakCandidate};
    }
    public static bool TrySample(ScanGrid s,double x,double y,out double value){double gx=x/s.Dx,gy=y/s.Dy;int ix=(int)Math.Floor(gx),iy=(int)Math.Floor(gy);value=0;if(ix<0||iy<0||ix+1>=s.Width||iy+1>=s.Height)return false;int a=iy*s.Width+ix;double fx=gx-ix,fy=gy-iy;int[] ids=[a,a+1,a+s.Width,a+s.Width+1];double[] ws=[(1-fx)*(1-fy),fx*(1-fy),(1-fx)*fy,fx*fy];for(int j=0;j<4;j++)if(ws[j]>1e-9){if(!s.Valid[ids[j]])return false;value+=ws[j]*s.Z[ids[j]];}return true;}
    public static Profile? Measure(ScanGrid s,Annulus roi,double x,double y,double dx,double dy,double radius,int sign,GeometryOptions o)
    {
        int n=(int)Math.Round(radius*4/s.Dx)+1;var d=new double[n];var z=new double[n];for(int i=0;i<n;i++){d[i]=-radius+i*s.Dx/2;if(!TrySample(s,x+d[i]*dx,y+d[i]*dy,out z[i]))return null;}z=Numerics.Smooth(z,.8);
        var left=Enumerable.Range(0,n).Where(i=>d[i]<-.65*radius).ToArray();var right=Enumerable.Range(0,n).Where(i=>d[i]>.65*radius).ToArray();if(left.Length==0||right.Length==0)return null;
        double zl=Numerics.Median(left.Select(i=>z[i])),zr=Numerics.Median(right.Select(i=>z[i]));if(Math.Abs(zl-zr)>o.ShoulderLevelMm||left.Max(i=>z[i])-left.Min(i=>z[i])>o.ShoulderRoughnessMm||right.Max(i=>z[i])-right.Min(i=>z[i])>o.ShoulderRoughnessMm)return null;
        double dl=left.Average(i=>d[i]),dr=right.Average(i=>d[i]);var reference=d.Select(t=>zl+(zr-zl)*(t-dl)/(dr-dl)).ToArray();int peak=Enumerable.Range(0,n).Where(i=>Math.Abs(d[i])<radius*.28).MaxBy(i=>sign*(z[i]-reference[i]));double height=sign*(z[peak]-reference[peak]),threshold=sign>0?o.HeightMm:o.DepthMm;
        if(height<threshold||Math.Min(sign*(z[peak]-zl),sign*(z[peak]-zr))<threshold*.7||!roi.Contains(x+d[peak]*dx,y+d[peak]*dy))return null;
        // Short profiles can end on the defect flank and underestimate its depth.
        // Demand shoulders flat relative to the measured amplitude as well.
        double shoulderRange=Math.Min(o.ShoulderRoughnessMm,height*.20);
        if(left.Max(i=>z[i])-left.Min(i=>z[i])>shoulderRange||right.Max(i=>z[i])-right.Min(i=>z[i])>shoulderRange)return null;
        int lo=peak,hi=peak;while(lo>0&&sign*(z[lo-1]-reference[lo-1])>=height*.5)lo--;while(hi<n-1&&sign*(z[hi+1]-reference[hi+1])>=height*.5)hi++;if(lo==0||hi==n-1)return null;
        // Recovered shoulder span; explicitly not a calibrated contour diameter.
        double Crossing(int a,int b){double va=sign*(z[a]-reference[a]),vb=sign*(z[b]-reference[b]);return d[a]+(height*.5-va)/(vb-va)*(d[b]-d[a]);}
        return new Profile(d,z,reference,height,d[right[0]]-d[left[^1]],dx,dy){HalfHeightWidthMm=Crossing(hi,hi+1)-Crossing(lo-1,lo)};
    }
}

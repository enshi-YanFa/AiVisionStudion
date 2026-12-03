using SealInspection.Contracts;

namespace SealInspection.Geometry;

public sealed record ContinuityResult(PolarWeldMap Map,List<WeldSector> Sectors,List<WeldArc> Arcs,double ObservedPercent,double? CoveragePercent,bool LeakCandidate);

public static class WeldContinuity
{
    // 1 degree/ray, 5 independent rays/sector. No interpolation through invalid Z.
    public static ContinuityResult Analyze(ScanGrid scan,Annulus roi,bool applicable,GeometryOptions options,CancellationToken token=default)
    {
        options.Validate();roi.Validate();
        const int angles=360,raysPerSector=5;
        int radial=Math.Clamp((int)Math.Ceiling((roi.OuterRadius-roi.InnerRadius)/scan.Dx)+1,9,4096);
        var map=new PolarWeldMap(angles,radial,roi.InnerRadius,roi.OuterRadius){Heights=new float[angles*radial],Valid=new bool[angles*radial]};
        var states=new string[angles];var peaks=new double?[angles];var fractions=new double[angles];
        int shoulder=Math.Clamp(radial/8,3,10);
        for(int a=0;a<angles;a++)
        {
            token.ThrowIfCancellationRequested();double t=(a+.5)*Math.PI/180;int valid=0;
            var z=new double[radial];
            for(int r=0;r<radial;r++)
            {
                double radius=roi.InnerRadius+(roi.OuterRadius-roi.InnerRadius)*r/(radial-1);
                int i=a*radial+r;bool ok=GeometricDetector.TrySample(scan,roi.Cx+radius*Math.Cos(t),roi.Cy+radius*Math.Sin(t),out z[r]);
                map.Valid[i]=ok;map.Heights[i]=ok?(float)z[r]:float.NaN;if(ok)valid++;
            }
            fractions[a]=(double)valid/radial;states[a]="UNKNOWN";
            if(valid!=radial)continue;
            if(!applicable){states[a]="STRUCTURE_REVIEW";continue;}
            z=Numerics.Smooth(z,1);
            double zl=Numerics.Median(z.Take(shoulder)),zr=Numerics.Median(z.TakeLast(shoulder));
            // A step/ramp or a shoulder that has not recovered is not a missing weld.
            if(Math.Abs(zr-zl)>options.ShoulderLevelMm||z.Take(shoulder).Max()-z.Take(shoulder).Min()>options.ShoulderRoughnessMm||
                z.TakeLast(shoulder).Max()-z.TakeLast(shoulder).Min()>options.ShoulderRoughnessMm)
            {states[a]="STRUCTURE_REVIEW";continue;}
            double left=(shoulder-1)/2d,right=radial-1-left;
            double peak=Enumerable.Range(shoulder,radial-2*shoulder).Max(r=>z[r]-(zl+(zr-zl)*(r-left)/(right-left)));
            peaks[a]=peak;states[a]=peak>=options.WeldProminenceMm?"PRESENT":"NO_PEAK";
        }
        var sectors=new List<WeldSector>();
        for(int a=0;a<angles;a+=raysPerSector)
        {
            var range=Enumerable.Range(a,raysPerSector).ToArray();int present=range.Count(i=>states[i]=="PRESENT"),absent=range.Count(i=>states[i]=="NO_PEAK");
            string state=absent==raysPerSector?"NO_PEAK":present>=3?"PRESENT":range.All(i=>states[i]=="STRUCTURE_REVIEW")?"STRUCTURE_REVIEW":"UNKNOWN";
            var p=range.Where(i=>peaks[i].HasValue).Select(i=>peaks[i]!.Value).ToArray();
            sectors.Add(new WeldSector(a,state,range.Average(i=>fractions[i]),p.Length>0?Numerics.Median(p):null){SupportedRays=present+absent,TotalRays=raysPerSector});
        }
        var arcs=FindArcs(sectors,(roi.InnerRadius+roi.OuterRadius)/2,options.MinGapArcDeg);
        int observed=sectors.Count(s=>s.State is "PRESENT" or "NO_PEAK"),coverage=sectors.Count(s=>s.State=="PRESENT");
        return new ContinuityResult(map,sectors,arcs,100d*observed/sectors.Count,observed>0?100d*coverage/observed:null,
            applicable&&observed>=65&&(double)coverage/observed<options.MinWeldCoverage);
    }

    public static List<WeldArc> FindArcs(IReadOnlyList<WeldSector> sectors,double centerlineRadius,double minSpanDeg)
    {
        var arcs=new List<WeldArc>();if(sectors.Count==0)return arcs;double step=360d/sectors.Count;
        void Add(int start,int count){double span=count*step;if(span>=minSpanDeg)arcs.Add(new WeldArc(start*step,span,span*Math.PI/180*centerlineRadius));}
        if(sectors.All(s=>s.State=="NO_PEAK")){Add(0,sectors.Count);return arcs;}
        for(int i=0;i<sectors.Count;i++)
            if(sectors[i].State=="NO_PEAK"&&sectors[(i+sectors.Count-1)%sectors.Count].State!="NO_PEAK")
            {int count=1;while(count<sectors.Count&&sectors[(i+count)%sectors.Count].State=="NO_PEAK")count++;Add(i,count);}
        return arcs;
    }
}

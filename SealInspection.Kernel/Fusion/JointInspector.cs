using SealInspection.Contracts;
using SealInspection.Geometry;

namespace SealInspection.Fusion;
public sealed class JointInspector
{
    public JointInspectionResult Inspect(AppearanceResult appearance,int photoWidth,int photoHeight,Annulus cameraRoi,
        GeometryResult geometry,GeometryOptions options,ImageRegistration? registration,string registrationMessage,CancellationToken token=default)
    {
        var records=new List<JointCandidate>();var s=geometry.Surface;
        var projected=new int[s.Z.Length];
        double[]? inverse=registration is null?null:Projection.Inverse(registration.ScanMmToPhotoPixels);
        if(registration is not null&&appearance.ComponentLabels is {} components){
            if(components.Length!=photoWidth*photoHeight)throw new ArgumentException("2D 组件标签尺寸无效");
            for(int i=0;i<projected.Length;i++){if(i%s.Width==0)token.ThrowIfCancellationRequested();if(!geometry.RoiMask[i])continue;
                var p=Projection.Map(registration.ScanMmToPhotoPixels,i%s.Width*s.Dx,i/s.Width*s.Dy);int x=(int)Math.Round(p.X),y=(int)Math.Round(p.Y);
                if(x>=0&&x<photoWidth&&y>=0&&y<photoHeight&&cameraRoi.Contains(x,y))projected[i]=components[y*photoWidth+x];
            }
        }
        var heights=Enumerable.Range(0,s.Z.Length).Where(i=>geometry.RoiMask[i]&&s.Valid[i]).Select(i=>(double)s.Z[i]).Order().ToArray();
        double displayHeight=heights.Length>0?heights[(int)((heights.Length-1)*.8)]+.06:0;
        foreach(var a in appearance.Candidates){token.ThrowIfCancellationRequested();var center=a.Center??new ImagePoint(a.X+a.Width/2d,a.Y+a.Height/2d);
            var points=a.RegionSamples.Length>0?a.RegionSamples:[center];bool boundary=points.Any(p=>{double r=Math.Sqrt(Math.Pow(p.X-cameraRoi.Cx,2)+Math.Pow(p.Y-cameraRoi.Cy,2));return Math.Min(Math.Abs(r-cameraRoi.InnerRadius),Math.Abs(r-cameraRoi.OuterRadius))<5;});
            if(inverse is null){records.Add(new JointCandidate{Id="J"+a.Id,AppearanceId=a.Id,PhotoPoint=center,Evidence="2D_ONLY_REGISTRATION_REQUIRED",Description="2D 外观候选；缺少有效配准，未关联 3D。",TouchesCameraRoiBoundary=boundary});continue;}
            var mapped=points.Select(p=>Projection.Map(inverse,p.X,p.Y)).ToArray();int outside=0,missing=0,evaluable=0;var supported=new List<(ImagePoint Point,int Index)>();
            foreach(var p in mapped){int x=(int)Math.Round(p.X/s.Dx),y=(int)Math.Round(p.Y/s.Dy);if(x<0||y<0||x>=s.Width||y>=s.Height||!geometry.Roi.Contains(p.X,p.Y)){outside++;continue;}int i=y*s.Width+x;
                if(!s.Valid[i])missing++;if(geometry.Evaluable[i]){evaluable++;supported.Add((p,i));}}
            int inside=mapped.Length-outside;double mf=inside>0?(double)missing/inside:0,ef=(double)evaluable/mapped.Length,of=(double)outside/mapped.Length;
            var scanCenter=Projection.Map(inverse,center.X,center.Y);
            // Keep display anchors in both source and target weld scopes.
            var inRoi=mapped.Where(p=>geometry.Roi.Contains(p.X,p.Y)&&p.X>=0&&p.Y>=0&&p.X<(s.Width-1)*s.Dx&&p.Y<(s.Height-1)*s.Dy).ToArray();
            if(!geometry.Roi.Contains(scanCenter.X,scanCenter.Y)&&inRoi.Length>0)scanCenter=inRoi.MinBy(p=>Math.Pow(p.X-scanCenter.X,2)+Math.Pow(p.Y-scanCenter.Y,2))!;
            var nearby=geometry.Candidates.Where(c=>{var p=Projection.Map(registration!.ScanMmToPhotoPixels,c.Xmm,c.Ymm);return points.Min(q=>Math.Sqrt(Math.Pow(q.X-p.X,2)+Math.Pow(q.Y-p.Y,2)))<=registration.SearchRadiusPixels;}).Select(c=>c.Id).ToArray();
            GeometryCandidate? guided=null;
            if(mf<=.02&&of<=.02&&ef>=.8&&nearby.Length==0)guided=MeasureGuided(supported,geometry,options,token);
            string evidence,description;
            if(inside==0||of>.25){evidence="ROI_ALIGNMENT_REVIEW";description="2D 区域部分落在 3D 焊道范围外，先核对 ROI 与配准。";}
            else if(mf>=.1){evidence="2D_GAP_3D_MISSING";description=$"2D 疑似缺口；近似对应区域缺测 {mf:P0}，深度不可测。";}
            else if(guided is not null){evidence="2D_GUIDED_LOCAL_GEOMETRY";description="2D 引导找到局部凹形截面；数值对应扫描坐标，跨设备对应待复核。";}
            else if(nearby.Length>0){evidence="2D_WITH_NEARBY_3D_GEOMETRY";description="2D 外观与附近 3D 候选同时存在，不能把邻点尺寸直接归给整个缺口。";}
            else if(ef<.5){evidence="2D_GAP_3D_STRUCTURE_BOUNDARY";description="2D 疑似缺口位于 3D 结构/测量保护区，保留复核，未取得深度。";}
            else{evidence="2D_GAP_3D_NOT_CONFIRMED";description="2D 疑似缺口已保留，当前 3D 截面未提供一致形貌证据。";}
            bool measured=GeometricDetector.TrySample(s,scanCenter.X,scanCenter.Y,out double anchor);
            records.Add(new JointCandidate{Id="J"+a.Id,AppearanceId=a.Id,PhotoPoint=center,ScanXmm=inRoi.Length>0?scanCenter.X:null,ScanYmm=inRoi.Length>0?scanCenter.Y:null,
                Evidence=evidence,Description=description,MissingFraction=mf,EvaluableFraction=ef,OutsideScanRoiFraction=of,TouchesCameraRoiBoundary=boundary,
                NearbyGeometryIds=nearby,GuidedMeasurement=guided,DisplayAnchorHeightMm=measured?anchor+.04:displayHeight,MarkerOnMeasuredSurface=measured});
        }
        return new JointInspectionResult{Registration=registration,RegistrationMessage=registrationMessage,Candidates=records,ScanProjectionLabels=projected,Status=registration is null?"REGISTRATION_REQUIRED":"APPROXIMATE_JOINT_REVIEW"};
    }
    static GeometryCandidate? MeasureGuided(List<(ImagePoint Point,int Index)> supported,GeometryResult geometry,GeometryOptions options,CancellationToken token)
    {
        // Classical 3D search only; never fill missing samples or relax reference shoulders.
        var probes=supported.OrderBy(p=>geometry.Surface.Z[p.Index]).Where((_,i)=>i%Math.Max(1,supported.Count/12)==0).Take(12);
        foreach(var probe in probes){token.ThrowIfCancellationRequested();double x=probe.Point.X,y=probe.Point.Y;
            foreach(double radius in new[]{.25,.4,.65,.95}){var profiles=new Profile?[4];for(int a=0;a<4;a++)profiles[a]=GeometricDetector.Measure(geometry.Surface,geometry.Roi,x,y,Math.Cos(a*Math.PI/4),Math.Sin(a*Math.PI/4),radius,-1,options);
                foreach(int a in new[]{0,1})if(profiles[a] is {} p&&profiles[a+2] is {} q&&Math.Abs(p.DepthOrHeightMm-q.DepthOrHeightMm)<=Math.Max(.025,.35*Math.Max(p.DepthOrHeightMm,q.DepthOrHeightMm)))
                    return new GeometryCandidate(0,"2D_GUIDED_DEPRESSION_CANDIDATE",x,y,geometry.Surface.Z[probe.Index],Math.Min(p.DepthOrHeightMm,q.DepthOrHeightMm),Math.Max(p.ShoulderWidthMm,q.ShoulderWidthMm),0,[p,q]);
            }
        }return null;
    }
}

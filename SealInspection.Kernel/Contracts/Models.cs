using System.Text.Json.Serialization;
namespace SealInspection.Contracts;

public record Annulus(double Cx,double Cy,double InnerRadius,double OuterRadius)
{
    public bool Contains(double x,double y) { double r=Math.Sqrt((x-Cx)*(x-Cx)+(y-Cy)*(y-Cy));return r>=InnerRadius && r<=OuterRadius; }
    public void Validate() { if(!double.IsFinite(Cx+Cy+InnerRadius+OuterRadius)||InnerRadius<=0||OuterRadius<=InnerRadius)throw new ArgumentException("焊道内外半径无效"); }
}
public record Circle(double Cx,double Cy,double Radius);
public record ImageRgb(int Width,int Height,byte[] Pixels);

public sealed class ScanGrid(int width,int height,double dx,double dy,float[] z,byte[] gray,bool[] valid)
{
    public int Width{get;}=width;public int Height{get;}=height;public double Dx{get;}=dx;public double Dy{get;}=dy;
    public float[] Z{get;}=z;public byte[] Gray{get;}=gray;public bool[] Valid{get;}=valid;
}
public sealed record GeometryOptions
{
    public double GridMm{get;init;}=.02; public int SurfaceDirection{get;init;}=-1;
    public double MissingGuardMm{get;init;}=.12;public double StepSlope{get;init;}=.85;
    public double DepthMm{get;init;}=.06;public double HeightMm{get;init;}=.06;public double SeedMm{get;init;}=.018;
    public double MinAreaMm2{get;init;}=.005;public double MaxSpanMm{get;init;}=1.4;
    public double ShoulderLevelMm{get;init;}=.08;public double ShoulderRoughnessMm{get;init;}=.04;
    public double PinholeWidthMm{get;init;}=.45;public double PinholeDepthMm{get;init;}=.08;
    public double BaseGateMm{get;init;}=.18;public double BaseRingGapMm{get;init;}=.6;
    public double WeldProminenceMm{get;init;}=.08;public double MinGapArcDeg{get;init;}=15;
    public double MinWeldCoverage{get;init;}=.85;
    public void Validate(){double[] values=[GridMm,MissingGuardMm,StepSlope,DepthMm,HeightMm,SeedMm,MinAreaMm2,MaxSpanMm,ShoulderLevelMm,ShoulderRoughnessMm,PinholeWidthMm,PinholeDepthMm,BaseGateMm,BaseRingGapMm,WeldProminenceMm,MinGapArcDeg,MinWeldCoverage];if(values.Any(v=>!double.IsFinite(v))||GridMm<.005||GridMm>.1||DepthMm<=0||HeightMm<=0||MissingGuardMm<0||Math.Abs(SurfaceDirection)!=1||StepSlope<=0||SeedMm<=0||MinAreaMm2<=0||MaxSpanMm<=0||ShoulderLevelMm<=0||ShoulderRoughnessMm<=0||PinholeWidthMm<=0||PinholeDepthMm<=0||BaseGateMm<=0||BaseRingGapMm<0||WeldProminenceMm<=0||MinGapArcDeg<5||MinGapArcDeg>360||MinWeldCoverage<=0||MinWeldCoverage>1)throw new ArgumentException("3D 配方参数无效");}
}
public record Profile(double[] Distance,double[] Height,double[] Reference,double DepthOrHeightMm,double ShoulderWidthMm,double DirectionX,double DirectionY)
{
    public double? HalfHeightWidthMm{get;init;}
}
public record GeometryCandidate(int Id,string Kind,double Xmm,double Ymm,double Zmm,double DepthOrHeightMm,double ShoulderWidthMm,double AreaMm2,Profile[] Profiles)
{
    public double? HalfHeightWidthMm=>Profiles.Length>0&&Profiles.All(p=>p.HalfHeightWidthMm.HasValue)?Profiles.Max(p=>p.HalfHeightWidthMm):null;
}
public record WeldSector(double AngleDeg,string State,double ValidFraction,double? ProminenceMm)
{
    public int SupportedRays{get;init;}public int TotalRays{get;init;}
}
public record WeldArc(double StartDeg,double SpanDeg,double CenterlineLengthMm);
public sealed record PolarWeldMap(int Angles,int RadialSamples,double InnerRadius,double OuterRadius)
{
    // Angle major; invalid measurements are NaN in memory and never serialized as numbers.
    [JsonIgnore]public float[] Heights{get;init;}=[];
    [JsonIgnore]public bool[] Valid{get;init;}=[];
}
public sealed class GeometryResult
{
    public string Status{get;init;}="REVIEW";public string Algorithm{get;init;}="CSharp_TukeyPlane_TwoProfiles_PolarMultiRay_v2";
    public required Annulus Roi{get;init;} public required double[] Plane{get;init;}
    public required List<GeometryCandidate> Candidates{get;init;} public required List<WeldSector> Sectors{get;init;}
    public required double EvaluablePercent{get;init;} public required int MissingInRoi{get;init;} public int BoundaryRejected{get;init;}
    public bool WeldRecipeApplicable{get;init;}public bool LeakWeldCandidate{get;init;}public List<double[]> BrokenWeldArcs{get;init;}=[];
    public List<WeldArc> GapArcs{get;init;}=[];
    public double ContinuityObservedPercent{get;init;}
    public double? WeldCoveragePercent{get;init;}
    public PolarWeldMap? PolarMap{get;init;}
    [JsonIgnore]public ScanGrid Surface{get;init;}=null!;[JsonIgnore]public bool[] RoiMask{get;init;}=[];
    [JsonIgnore]public bool[] Evaluable{get;init;}=[];[JsonIgnore]public int[] Labels{get;init;}=[];
}
public record ImagePoint(double X,double Y);
public record AppearanceCandidate(int Id,string ClassName,double Confidence,int X,int Y,int Width,int Height,int AreaPixels)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ClassId { get; init; }
    public ImagePoint? Center{get;init;}
    public ImagePoint[] RegionSamples{get;init;}=[];
}
/// <summary>
/// 
/// </summary>
public sealed class AppearanceResult
{
    public string Status{get;init;}="MODEL_NOT_LOADED";public string Message{get;init;}="未加载训练模型，未执行2D缺陷判定";
    public string? ModelSha256{get;init;}public List<AppearanceCandidate> Candidates{get;init;}=[];
    [JsonIgnore]public byte[]? Labels{get;init;}
    [JsonIgnore]public int[]? ComponentLabels{get;init;}
    public string? Experiment{get;init;}
}
public interface IGeometryDetector { GeometryResult Detect(ScanGrid source,Annulus roi,Circle? opening,Circle? stepCenter,GeometryOptions options,CancellationToken token,IProgress<string>? progress=null); }
public interface IAppearanceDetector:IDisposable { AppearanceResult Detect(ImageRgb image,Annulus roi,CancellationToken token); }
public sealed record SampleRecipe
{
    public required string Id{get;init;} public required string EcdPath{get;init;}public required string PhotoPath{get;init;}
    public required Annulus ScanRoi{get;init;}public required Annulus CameraRoi{get;init;}
    public Circle? Opening{get;init;}public Circle? StepCenter{get;init;}
    public string PairingStatus{get;init;}="APPROXIMATE_REVIEW_ONLY";
}
public sealed class InspectionReport
{
    public string Status{get;init;}="REVIEW";public DateTimeOffset CreatedAt{get;init;}=DateTimeOffset.Now;
    public required SampleRecipe Sample{get;init;}public required GeometryOptions GeometryOptions{get;init;}
    public required AppearanceResult TwoD{get;init;}public required GeometryResult ThreeD{get;init;}
    public string FusionState{get;init;}="SIDE_BY_SIDE_ONLY_REGISTRATION_NOT_CALIBRATED";
    public JointInspectionResult? Joint{get;init;}
    public bool AccuracyValidated{get;init;}=false;
    public Dictionary<string,double> TimingsMs{get;init;}=[];
}
public sealed record ImageRegistration
{
    public required double[] ScanMmToPhotoPixels{get;init;}
    public string Status{get;init;}="APPROXIMATE_REVIEW_ONLY";
    public double SearchRadiusPixels{get;init;}=60;
    public bool MetricValidated{get;init;}=false;
    public string Method{get;init;}="SIMILARITY_MUTUAL_INFORMATION";
}
public sealed record JointCandidate
{
    public required string Id{get;init;}public required int AppearanceId{get;init;}
    public required ImagePoint PhotoPoint{get;init;}
    public double? ScanXmm{get;init;}public double? ScanYmm{get;init;}
    public required string Evidence{get;init;}public required string Description{get;init;}
    public double MissingFraction{get;init;}public double EvaluableFraction{get;init;}
    public double OutsideScanRoiFraction{get;init;}public bool TouchesCameraRoiBoundary{get;init;}
    public int[] NearbyGeometryIds{get;init;}=[];
    public GeometryCandidate? GuidedMeasurement{get;init;}
    // Renderer placement only. This value is NEVER a depth measurement.
    public double? DisplayAnchorHeightMm{get;init;}public bool MarkerOnMeasuredSurface{get;init;}
    public string Status{get;init;}="REVIEW";public bool ConfirmedDefect{get;init;}=false;
}
public sealed class JointInspectionResult
{
    public string Status{get;init;}="APPROXIMATE_JOINT_REVIEW";
    public required string RegistrationMessage{get;init;}
    public ImageRegistration? Registration{get;init;}
    public List<JointCandidate> Candidates{get;init;}=[];
    [JsonIgnore]public int[] ScanProjectionLabels{get;init;}=[];
    public string ProjectionMeaning{get;init;}="Approximate image guidance; missing Z stays missing; projected outlines are not surface measurements.";
}

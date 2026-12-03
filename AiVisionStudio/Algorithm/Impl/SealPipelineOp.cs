using System.IO;
using System.Text.Json;
using OpenCvSharp;
using SealInspection.Contracts;
using SealInspection.Geometry;
using SealInspection.Fusion;
using Circle = SealInspection.Contracts.Circle;

namespace AiVisionStudio.Algorithm.Impl;

// Large tensors/masks stay private to the stage handle. The variable tree displays
// the separate, small measurement outputs rather than millions of array entries.
public sealed class SealStage
{
    public string Description { get; init; }
    internal Annulus Roi;
    internal Circle Opening, Step;
    internal bool LocalizationValidated=true;
    internal ImageRgb Image;
    internal GeometryPreparation.Prepared Prepared;
    internal AppearanceResult Appearance;
    internal GeometryResult Geometry;
    internal GeometryOptions Options;
    public override string ToString()=>Description;
}

/// <summary>Native, bindable pipeline stages; none of these calls the monolithic inspection operator.</summary>
public sealed class SealPipelineOp(string stage) : IInspectionOperator
{
    public static readonly string[] Stages=["Sample Parameters","2D ROI","2D RGB","2D Inference","2D Filter","2D Display","3D ROI","3D Prepare","3D Measure","3D Display","Joint Evidence"];
    public string Driver=>"Seal "+stage;
    static T Need<T>(ParamBag p,string name) where T:class => p.Input(name) as T ?? throw new ArgumentException("请绑定有效的上一步输出："+name);
    static SealStage NeedStage(ParamBag p)=>Need<SealStage>(p,"Input");
    static void Emit(OpContext c,SealStage s)=>c.Vars.Set("Stage",s);
    static void SetCloud(OpContext c,int slot,ScanGrid grid)
    { c.Images.Remove(slot);c.Profiles.Remove(slot);c.Clouds.Set(slot,SealInspectionData.ToCloud(grid)); }
    static void ResetView(OpContext c,int slot)
    {
        WeldInspectionDisplay.Reset(c,"Seal.",slot,null);
        c.NativeOverlays.RemoveAll(o=>o.ViewIndex==slot&&o.Values.TryGetValue("_weldOwner",out var owner)&&Convert.ToString(owner).EndsWith("Seal.",StringComparison.Ordinal));
        c.Texts.RemoveAll(t=>t.ViewIndex==slot&&t.Owner.EndsWith("Seal.",StringComparison.Ordinal));
    }
    public bool Run(OpContext c,ParamBag p)
    {
        c.CancellationToken.ThrowIfCancellationRequested();
        switch(stage)
        {
            case "Sample Parameters":return SampleParameters(c,p);
            case "2D ROI":
            {
                var photo=c.Images.Get(p.Int("IM In"))??throw new ArgumentException("输入图片为空");
                // A bound filename also prevents a failed loader from reusing the previous frame.
                RequireSource(p);
                var roi=new Annulus(p.Dbl("Camera X",2568),p.Dbl("Camera Y",1560),p.Dbl("Camera Inner",425),p.Dbl("Camera Outer",520));
                bool auto=p.Bool("Auto Camera ROI");
                if(auto)
                {
                    using var gray=Img.ToGray8(photo);
                    if(!WeldRingInspect.FindBossCircle(gray,out double x,out double y,out double radius))throw new InvalidOperationException("焊环定位失败，请设置圆心和半径");
                    roi=new(x,y,radius*p.Dbl("Camera Band Inner",1),radius*p.Dbl("Camera Band Outer",1.62));
                }
                roi.Validate();
                Emit(c,new(){Description="2D 环带 ROI",Roi=roi,LocalizationValidated=!auto||p.Bool("Auto ROI Validated")});
                c.Vars.Set("ROI",SealInspectionData.Output(roi));return true;
            }
            case "2D RGB":
            {
                var input=NeedStage(p);
                var rgb=SealInspectionData.ToRgb(c.Images.Get(p.Int("IM In")));
                Emit(c,new(){Description=$"RGB {rgb.Width} × {rgb.Height}",Image=rgb,Roi=input.Roi,LocalizationValidated=input.LocalizationValidated});
                c.Vars.Set("Width",rgb.Width);c.Vars.Set("Height",rgb.Height);return true;
            }
            case "2D Inference":
            {
                var input=NeedStage(p);if(input.Image==null)throw new ArgumentException("需要 RGB 准备输出");
                var device=SealInferenceSession.ParseDevice(p.Str("Device","Cpu"));
                c.SealInference??=new SealInferenceSession();
                var result=c.SealInference.Detect(c.ResolvePath(p.Str("Model File")),input.Image,input.Roi,c.CancellationToken,device);
                Emit(c,new(){Description=$"ONNX 候选 {result.Candidates.Count}",Image=input.Image,Roi=input.Roi,Appearance=result,LocalizationValidated=input.LocalizationValidated});
                c.Vars.Set("Candidates",SealInspectionData.Output(result.Candidates));c.Vars.Set("Count",result.Candidates.Count);
                c.Vars.Set("ModelSha256",result.ModelSha256);c.Vars.Set("ModelLoads",c.SealInference.ModelLoads);c.Vars.Set("Device",c.SealInference.LoadedDevice?.ToString());return true;
            }
            case "2D Filter":
            {
                var input=NeedStage(p);var source=input.Appearance??throw new ArgumentException("需要推理结果");
                double confidence=p.Dbl("Min Confidence",0);int area=p.Int("Min Area Pixels",0);
                if(!double.IsFinite(confidence)||confidence<0||confidence>1||area<0)throw new ArgumentException("置信度需为 0~1，面积不能为负数");
                var kept=source.Candidates.Where(x=>x.Confidence>=confidence&&x.AreaPixels>=area).ToList();
                var ids=kept.Select(x=>x.Id).ToHashSet();
                bool changed=kept.Count!=source.Candidates.Count;
                var components=!changed||source.ComponentLabels==null?source.ComponentLabels:(int[])source.ComponentLabels.Clone();
                var labels=!changed||source.Labels==null?source.Labels:(byte[])source.Labels.Clone();
                if(changed&&components!=null)for(int i=0;i<components.Length;i++){if(i%65536==0)c.CancellationToken.ThrowIfCancellationRequested();if(!ids.Contains(components[i])){components[i]=0;if(labels!=null)labels[i]=0;}}
                var result=new AppearanceResult{Status=source.Status,Message=source.Message,ModelSha256=source.ModelSha256,Experiment=source.Experiment,Candidates=kept,Labels=labels,ComponentLabels=components};
                Emit(c,new(){Description=$"筛选保留 {kept.Count}",Roi=input.Roi,Image=input.Image,Appearance=result,LocalizationValidated=input.LocalizationValidated});
                c.Vars.Set("Candidates",SealInspectionData.Output(kept));c.Vars.Set("Count",kept.Count);c.Vars.Set("Rejected",source.Candidates.Count-kept.Count);return true;
            }
            case "3D ROI":
            {
                RequireSource(p);
                var cloud=c.Clouds.Get(p.Int("IM In",2))??throw new ArgumentException("输入点云为空");
                var roi=new Annulus(p.Dbl("Center X",6.7),p.Dbl("Center Y",6.6),p.Dbl("Inner Radius",3.05),p.Dbl("Outer Radius",4.2));roi.Validate();
                var step=p.Bool("Use Step Center")?new Circle(p.Dbl("Step X"),p.Dbl("Step Y"),p.Dbl("Step Radius",3.2)):null;
                var hole=p.Bool("Use Opening")?new Circle(p.Dbl("Opening X"),p.Dbl("Opening Y"),p.Dbl("Opening Radius",.3)):null;
                int count=0;for(int i=0;i<cloud.Count;i++)if(roi.Contains(cloud.X[i],cloud.Y[i]))count++;
                if(count==0)throw new ArgumentException("环带 ROI 内没有点，请核对 mm 单位及位置");
                Emit(c,new(){Description=$"3D 环带 ROI：{count} 点",Roi=roi,Step=step,Opening=hole});
                c.Vars.Set("ROI",SealInspectionData.Output(roi));c.Vars.Set("PointCount",count);return true;
            }
            case "3D Prepare":
            {
                int src=p.Int("IM In",2),dst=p.Int("IM Out",6);
                WeldInspectionDisplay.ValidateSlots(src,dst,null);ResetView(c,dst);
                var input=NeedStage(p);
                var scan=SealInspectionData.FromCloud(c.Clouds.Get(src)??throw new ArgumentException("输入点云为空"));
                var roi=input.Roi;if(roi.Cx-roi.OuterRadius<0||roi.Cy-roi.OuterRadius<0||roi.Cx+roi.OuterRadius>(scan.Width-1)*scan.Dx||roi.Cy+roi.OuterRadius>(scan.Height-1)*scan.Dy)throw new ArgumentException("环带 ROI 超出扫描范围");
                var options=SealInspectionOp.Options(p);
                var prepared=GeometryPreparation.Prepare(scan,roi,options,c.CancellationToken);
                SetCloud(c,dst,prepared.Surface);
                Emit(c,new(){Description="重采样及 Tukey 基板校正",Prepared=prepared,Roi=roi,Opening=input.Opening,Step=input.Step,Options=options});
                c.Vars.Set("Plane",prepared.Plane);c.Vars.Set("GridMm",prepared.Surface.Dx);return true;
            }
            case "3D Measure":
            {
                var input=NeedStage(p);var prepared=input.Prepared??throw new ArgumentException("需要基板校正输出");
                var options=SealInspectionOp.Options(p) with {GridMm=input.Options.GridMm,SurfaceDirection=input.Options.SurfaceDirection,BaseGateMm=input.Options.BaseGateMm,BaseRingGapMm=input.Options.BaseRingGapMm};
                var result=new GeometricDetector().DetectCorrected(prepared.Surface,input.Roi,input.Opening,input.Step,options,prepared.Plane,c.CancellationToken);
                Emit(c,new(){Description=$"3D 测量：{result.Candidates.Count} 个缺陷，{result.GapArcs.Count} 段缺口",Geometry=result,Roi=input.Roi,Options=options});
                c.Vars.Set("Geometry",SealInspectionData.Output(result));c.Vars.Set("Count",result.Candidates.Count);return true;
            }
            case "2D Display":
            case "3D Display":return Display(c,p,stage=="2D Display");
            case "Joint Evidence":return Joint(c,p);
            default:throw new NotSupportedException(stage);
        }
    }
    static void RequireSource(ParamBag p)
    { if(p.Bindings.ContainsKey("Source File")||p.Globals.ContainsKey("Source File"))_ = p.Str("Source File"); }
    static bool SampleParameters(OpContext c,ParamBag p)
    {
        string source=p.Str("Source File");if(string.IsNullOrWhiteSpace(source))throw new ArgumentException("请绑定加载工具的 Fullpath 输出");
        string file=c.ResolvePath(p.Str("Recipe File"));
        var samples=JsonSerializer.Deserialize<SampleRecipe[]>(File.ReadAllText(file))??[];
        bool scan=p.Str("Match","Cloud")=="Cloud";
        var found=samples.Where(s=>Path.GetFileName(scan?s.EcdPath:s.PhotoPath).Equals(Path.GetFileName(source),StringComparison.OrdinalIgnoreCase)).ToArray();
        if(found.Length==0)
        {
            if(p.Bool("Require Match",true)||scan)throw new ArgumentException("样本参数表未登记："+Path.GetFileName(source)+"；请添加该文件的 ROI，或解绑 ROI 参数后设置固定值");
            c.Vars.Set("Auto Camera ROI",true);c.Vars.Set("Camera X",0d);c.Vars.Set("Camera Y",0d);c.Vars.Set("Camera Inner",1d);c.Vars.Set("Camera Outer",2d);c.Vars.Set("Matched",false);return true;
        }
        if(!scan&&found.Any(s=>s.CameraRoi!=found[0].CameraRoi))throw new ArgumentException("同一照片登记了不同 ROI，请按点云配对运行联合配方");
        var sample=found[0];c.Vars.Set("Sample",sample);c.Vars.Set("Matched",true);c.Vars.Set("SampleId",sample.Id);
        c.Vars.Set("PhotoFile",scan?Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file),sample.PhotoPath)):Path.GetFullPath(source));
        c.Vars.Set("CloudFile",scan?Path.GetFullPath(source):Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file),sample.EcdPath)));
        c.Vars.Set("Auto Camera ROI",false);
        foreach(var (key,value) in new (string,object)[]{("Camera X",sample.CameraRoi.Cx),("Camera Y",sample.CameraRoi.Cy),("Camera Inner",sample.CameraRoi.InnerRadius),("Camera Outer",sample.CameraRoi.OuterRadius),("Center X",sample.ScanRoi.Cx),("Center Y",sample.ScanRoi.Cy),("Inner Radius",sample.ScanRoi.InnerRadius),("Outer Radius",sample.ScanRoi.OuterRadius),("Use Step Center",sample.StepCenter!=null),("Step X",sample.StepCenter?.Cx??0),("Step Y",sample.StepCenter?.Cy??0),("Step Radius",sample.StepCenter?.Radius??3.2),("Use Opening",sample.Opening!=null),("Opening X",sample.Opening?.Cx??0),("Opening Y",sample.Opening?.Cy??0),("Opening Radius",sample.Opening?.Radius??.3)})c.Vars.Set(key,value);
        return true;
    }
    static bool Display(OpContext c,ParamBag p,bool image)
    {
        int dst=p.Int("IM Out",image?1:3),src=p.Int("IM In",image?0:2);
        WeldInspectionDisplay.ValidateSlots(src,dst,null);
        ResetView(c,dst);
        if(!image)
        {
            int polar=p.Int("IM Polar",4),profile=p.Int("IM Profile",5);
            if(new[]{src,dst,polar,profile}.Distinct().Count()!=4||polar<0||polar>31||profile<0||profile>31)throw new ArgumentException("原始、结果、展开图和截面图需要不同的 IM 窗口（0~31）");
            WeldInspectionDisplay.Reset(c,"Seal.",polar,profile);
        }
        var input=NeedStage(p);
        bool candidates=image?(input.Appearance??throw new ArgumentException("需要 2D 筛选结果")).Candidates.Count>0:(input.Geometry??throw new ArgumentException("需要 3D 测量结果")).Candidates.Count>0||input.Geometry.GapArcs.Count>0||input.Geometry.LeakWeldCandidate;
        bool ng=candidates&&input.LocalizationValidated;string state=ng?"NG":"REVIEW";
        if(image)
        {
            c.SetImage(dst,SealInspectionDisplay.Photo(c.Images.Get(src),input.Roi,input.Appearance,state));
            c.Vars.Set("Seal.Appearance",SealInspectionData.Output(input.Appearance));c.Vars.Set("Seal.AppearanceCount",input.Appearance.Candidates.Count);
        }
        else
        {
            var g=input.Geometry;SealInspectionDisplay.Surface(c,dst,g,null,state);c.SetImage(p.Int("IM Polar",4),SealInspectionDisplay.Polar(g));
            int selected=p.Int("Profile Index",0);c.SetImage(p.Int("IM Profile",5),SealInspectionDisplay.Profiles(selected>=0&&selected<g.Candidates.Count?g.Candidates[selected]:null));
            c.Vars.Set("Seal.Geometry",SealInspectionData.Output(g));c.Vars.Set("Seal.GeometryCount",g.Candidates.Count);c.Vars.Set("Seal.Coverage",g.WeldCoveragePercent);c.Vars.Set("Seal.Observed",g.ContinuityObservedPercent);
        }
        c.Vars.Set("Seal.State",state);c.Vars.Set("Seal.DetectedNg",ng);c.Vars.Set("Seal.AccuracyValidated",false);
        string message=ng?"检出缺陷候选；详见测量与标注":"证据不足，尚不能判 OK";
        if(!input.LocalizationValidated)message="自动定位尚未确认，请检查 ROI";
        c.Vars.Set("Seal.Message",message);WeldInspectionDisplay.Complete(c,"Seal.",false,true,message);
        return !(ng?p.Bool("Fail On NG"):p.Bool("Fail On Review"));
    }
    static bool Joint(OpContext c,ParamBag p)
    {
        int slot=p.Int("IM Out",3);ResetView(c,slot);
        var appearance=Need<SealStage>(p,"Appearance");var geometry=Need<SealStage>(p,"Geometry");var sample=Need<SampleRecipe>(p,"Sample") with {PhotoPath=p.Str("Photo File"),EcdPath=p.Str("Cloud File")};
        var mapping=RegistrationLoader.Load(c.ResolvePath(p.Str("Registration Root",".")),sample);
        var result=new JointInspector().Inspect(appearance.Appearance,appearance.Image.Width,appearance.Image.Height,appearance.Roi,geometry.Geometry,geometry.Options,mapping.Registration,mapping.Message,c.CancellationToken);
        bool ng=appearance.Appearance.Candidates.Count>0||geometry.Geometry.Candidates.Count>0||geometry.Geometry.GapArcs.Count>0||geometry.Geometry.LeakWeldCandidate;
        SealInspectionDisplay.Surface(c,slot,geometry.Geometry,result,ng?"NG":"REVIEW");
        c.Vars.Set("Seal.Joint",SealInspectionData.Output(result));c.Vars.Set("Seal.FusionState",result.Status);c.Vars.Set("Seal.State",ng?"NG":"REVIEW");c.Vars.Set("Seal.DetectedNg",ng);
        c.Vars.Set("Seal.AppearanceCount",appearance.Appearance.Candidates.Count);c.Vars.Set("Seal.GeometryCount",geometry.Geometry.Candidates.Count);c.Vars.Set("Seal.Coverage",geometry.Geometry.WeldCoveragePercent);c.Vars.Set("Seal.Observed",geometry.Geometry.ContinuityObservedPercent);
        c.Vars.Set("Seal.Message",mapping.Message);WeldInspectionDisplay.Complete(c,"Seal.",false,true,mapping.Message);return true;
    }
}

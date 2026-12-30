using System.Globalization;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public partial class MainViewModel
{
    // Changing geometry or its source invalidates the previous inspection.
    private void InvalidateGeometryOutput()
    {
        var op=SelectedOperation;
        if (!CanEdit || (!BoxSearch.Supports(op?.Driver) && op?.Driver is not (DistancePair.Circles or DistancePair.Lines))) return;
        bool hadResult=_engine.Context.OpOutputs.Remove(op.Uuid);
        bool hadMarks=_engine.Context.NativeOverlays.RemoveAll(mark =>
            Equals(mark.Values.GetValueOrDefault("_owned_operation"),op.Uuid))>0;
        op.State=op.Enabled ? OpState.None : OpState.Disabled;
        op.ErrorMessage=null;
        if (hadResult || SelectedOutputs.Count!=0)
        {
            if (_pinnedOperation==op) PinnedOutputs.Clear();
            RefreshSelectedOutputs();
        }
        if (hadMarks) ImageChanged?.Invoke(this,EventArgs.Empty);
    }

    internal ParamBag GeometryParameters() => ParamBag.FromYaml(SelectedOperation?.ParametersRaw as YamlNode,null,_engine.Context);

    public ParameterNode FindParameterNode(string operationId,IReadOnlyList<string> path)
        =>SelectedOperation?.Uuid==operationId?AllParameterNodes.FirstOrDefault(n=>n.Path.SequenceEqual(path)):null;

    private static void MergeGeometry(YamlMappingNode destination,YamlMappingNode patch)
    {
        foreach(var pair in patch.Children)
        {
            if(pair.Value is YamlMappingNode nested)
            {
                if(!destination.Children.TryGetValue(pair.Key,out var existing)||existing is not YamlMappingNode)
                    destination.Children[pair.Key]=existing=new YamlMappingNode();
                MergeGeometry((YamlMappingNode)existing,nested);
            }
            else destination.Children[pair.Key]=ProjectFile.Clone(pair.Value);
        }
    }
    private static void ValidateGeometryValue(ParamSpec spec,YamlNode value,string path)
    {
        if(value is YamlMappingNode map)
        {
            foreach(var pair in map.Children)ValidateGeometryValue(spec?.Children.FirstOrDefault(c=>c.Name==pair.Key.ToString()),pair.Value,path+"/"+pair.Key);
        }
        else if(value is YamlSequenceNode list)
        {
            if(list.Children.Count>10000)throw new ArgumentException("ROI 顶点数量超过 10,000");
            foreach(var item in list.Children)ValidateGeometryValue(new ParamSpec{Type=spec?.ArrayType??"group",Children=spec?.Children??[]},item,path);
        }
        else if(value is YamlScalarNode scalar)
        {
            if(!double.TryParse(scalar.Value,NumberStyles.Float,CultureInfo.InvariantCulture,out var number)||!double.IsFinite(number))throw new ArgumentException("无效绘制坐标："+path);
            if(spec?.Minimum is {} min&&number<min||spec?.Maximum is {} max&&number>max)throw new ArgumentException("绘制坐标超出参数范围："+path);
        }
    }
    private static void ValidateEditableGeometry(ParameterNode node,YamlNode patch)
    {
        if(node==null)throw new InvalidOperationException("ROI 参数已不存在，请重新选择绘制目标");
        for(var parent=node;parent!=null;parent=parent.Parent)
            if(!parent.CanEditValue||!parent.IsVisible)throw new InvalidOperationException("ROI 参数已禁用、隐藏或绑定上游，不能通过绘制覆盖");
        if(patch is YamlMappingNode map)
            foreach(var pair in map.Children)ValidateEditableGeometry(node.Children.FirstOrDefault(c=>c.Name==pair.Key.ToString()),pair.Value);
        else if(patch is YamlSequenceNode)
        {
            if(Walk(node.Children).Any(n=>n.IsBound))throw new InvalidOperationException("ROI 顶点包含绑定参数，不能通过绘制覆盖");
        }
    }

    private void CommitParameterObject(ParameterNode requested,YamlMappingNode patch)
    {
        if(!CanEdit||HasParameterErrors)throw new InvalidOperationException("请先停止运行并修正无效参数");
        var node=FindParameterNode(requested.OperationId,requested.Path);
        ValidateEditableGeometry(node,patch);ValidateGeometryValue(node.Specification,patch,node.PathLabel);
        var root=ProjectFile.Clone(SelectedOperation.ParametersRaw as YamlNode) as YamlMappingNode??new();
        var values=GetChild(root,"value") as YamlMappingNode??new();
        // Materialize schema defaults, including older recipes that omitted fields.
        if(GetChild(values,node.Path[0])==null)values.Add(node.Path[0],ProjectFile.Clone(ReadItem(Params.First(p=>p.Name==node.Path[0]))));
        var geometry=AtPath(values,node.Path) as YamlMappingNode??new();
        MergeGeometry(geometry,patch);SetAtPath(values,node.Path,geometry);root.Children[new YamlScalarNode("value")]=values;
        BeforeEdit();SelectedOperation.ParametersRaw=root;AfterEdit();InvalidateGeometryOutput();LoadParamsForGeometry();
        Status="ROI 已更新，可拖动控制点继续调整；点击测试应用";
    }

    private void LoadParamsForGeometry()
    {
        // LoadParams refreshes legacy editors and preserves their change callbacks.
        // Suppress tool-change notifications: an ROI edit must not recopy/reset the image.
        _geometryParameterReload=true;
        try{LoadParams();}finally{_geometryParameterReload=false;}
    }
    private bool _geometryParameterReload;

    // Store one gesture as a single undo step, without replacing unrelated bindings.
    public void SetFrameRegion(OpenCvSharp.Rect? rectangle)
    {
        if (!CanEdit || HasParameterErrors || SelectedOperation?.Driver != Algorithm.Impl.ImageFrameMeanOp.DriverName)
            throw new InvalidOperationException("请先停止运行并修正无效参数");
        var patch = new Dictionary<string,string> { ["FrameROI"]=rectangle.HasValue ? "true" : "false" };
        if (rectangle is { } r)
        {
            if (r.X<0 || r.Y<0 || r.Width<=0 || r.Height<=0) throw new ArgumentException("帧平均 ROI 无效");
            patch["FrameX"]=r.X.ToString(CultureInfo.InvariantCulture);
            patch["FrameY"]=r.Y.ToString(CultureInfo.InvariantCulture);
            patch["FrameWidth"]=r.Width.ToString(CultureInfo.InvariantCulture);
            patch["FrameHeight"]=r.Height.ToString(CultureInfo.InvariantCulture);
        }
        if (AllParameterNodes.Any(n=>n.IsBound && patch.ContainsKey(n.Name)))
            throw new InvalidOperationException("ROI 参数已绑定，不能通过绘制覆盖");
        ApplyFramePatch(patch);
        Status=rectangle.HasValue ? "帧平均 ROI 已更新" : "已恢复全图";
    }

    internal void ApplyFramePreset(string noise)
    {
        if (!CanEdit || HasParameterErrors || SelectedOperation?.Driver != Algorithm.Impl.ImageFrameMeanOp.DriverName)
            throw new InvalidOperationException("请先停止运行并修正无效参数");
        if (noise is not ("1.5" or "5.5")) throw new ArgumentException("未知双帧预设");
        var patch = new Dictionary<string,string>
        {
            ["Fusion"]=Algorithm.Impl.ImageFrameMeanOp.DefectMode, ["FrameCount"]="2",
            ["PairOutput"]="增强图像", ["PairRadius"]="9", ["PairGain"]="135", ["PairNoise"]=noise,
            ["Align"]="true", ["AlignmentMode"]="自动", ["SubPixel"]="true", ["MaxShift"]="3",
            ["AlignFailure"]="直接报错", ["MinResponse"]="0.2", ["Reject"]="false",
            ["OutputSharpen"]="false", ["OutputContrast"]="false", ["Quality"]="false",
            ["Denoise"]="false", ["LocalContrast"]="false", ["SuppressHighlights"]="false",
            ["CorrectLighting"]="false", ["EnhanceDefects"]="false"
        };
        if (AllParameterNodes.Any(n=>n.IsBound && patch.ContainsKey(n.Name)))
            throw new InvalidOperationException("预设涉及已绑定参数，请先解除相应绑定");
        ApplyFramePatch(patch);
        Status="已应用双帧缺陷增强 · "+noise+" σ";
    }

    private void ApplyFramePatch(Dictionary<string,string> patch)
    {
        var root=ProjectFile.Clone(SelectedOperation.ParametersRaw as YamlNode) as YamlMappingNode ?? new();
        var values=GetChild(root,"value") as YamlMappingNode ?? new();
        foreach(var (key,value) in patch) values.Children[key]=new YamlScalarNode(value);
        root.Children["value"]=values;
        BeforeEdit();
        SelectedOperation.ParametersRaw=root;
        SelectedOperation.RuntimeSummary="";
        ResetFrameResult();
        AfterEdit();
        LoadParamsForGeometry();
    }

    /// <summary>Adds one completed drawing. No parameters change while a gesture is pending.</summary>
    public ParameterNode AppendRoiGeometry(string kind,YamlMappingNode patch)
    {
        if(!CanEdit||HasParameterErrors)throw new InvalidOperationException("请先停止运行并修正无效参数");
        var cloud=SelectedOperation?.Driver=="CreateROI";
        if(!cloud&&SelectedOperation?.Driver!="Basic Create ROI")throw new InvalidOperationException("请在创建 ROI 工具中新增区域");
        string groupName,enable=null;
        if(cloud)
        {
            if(kind is not("box" or "orientedbox" or "window2d" or "circlewindow2d" or "cylinderbox" or "polygon2d"))throw new ArgumentException("不支持的 3D ROI");
            groupName="Region";
        }
        else
        {
            groupName=kind switch{"rect2d"=>"Rect Region","circle2d"=>"Circle Region","ellipse2d"=>"Ellipse Region","ring2d"=>"Ring Region","polygon2d"=>"Polygon Region",_=>throw new ArgumentException("不支持的 2D ROI")};
            enable="Enable "+groupName;
        }
        var type=cloud&&kind=="polygon2d"?kind:kind+" array";
        var topNode=AllParameterNodes.FirstOrDefault(n=>n.Path.Length==1&&n.Name==groupName)??throw new InvalidOperationException("未找到 ROI 参数定义");
        var touched=cloud?new[]{groupName,"Region Type","Mode","Display ROI"}:new[]{groupName,enable,"Display ROI"};
        if(AllParameterNodes.Any(n=>touched.Contains(n.Path[0])&&n.IsBound))throw new InvalidOperationException("ROI 参数包含上游绑定，不能通过绘制覆盖");
        var shapeSpec=topNode.Specification.Children.FirstOrDefault(s=>s.Name==type)??throw new InvalidOperationException("未找到 ROI 形状定义");
        var isArray=shapeSpec.Type=="array";
        var elementSpec=isArray?new ParamSpec{Type="group",Children=shapeSpec.Children}:shapeSpec;
        ValidateGeometryValue(elementSpec,patch,groupName+"/"+type);
        // Load defaults for old .aivs files, but retain all original binding metadata.
        var root=ProjectFile.Clone(SelectedOperation.ParametersRaw as YamlNode) as YamlMappingNode??new();
        var values=new YamlMappingNode(Params.Select(p=>new KeyValuePair<YamlNode,YamlNode>(new YamlScalarNode(p.Name),ProjectFile.Clone(ReadItem(p)))));
        var group=GetChild(values,groupName) as YamlMappingNode??new();
        var wasActive=cloud?GetChild(group,"Type")?.ToString()==type:bool.TryParse(GetChild(values,enable)?.ToString(),out var enabled)&&enabled;
        group.Children[new YamlScalarNode("Type")]=new YamlScalarNode(type);
        var geometry=DefaultNode(elementSpec) as YamlMappingNode??new();MergeGeometry(geometry,patch);
        string[] path;
        if(isArray)
        {
            var array=GetChild(group,type) as YamlSequenceNode??new();
            var defaults=GetChild(DefaultNode(topNode.Specification) as YamlMappingNode,type) as YamlSequenceNode;
            // Active valid shapes remain user data, even at the exact default dimensions.
            if(array.Children.Count==1&&defaults?.Children.Count==1&&array.Children[0].Equals(defaults.Children[0])
                &&(!wasActive||DegenerateRoi(kind,array.Children[0])))array.Children.Clear();
            var index=array.Children.Count;array.Add(geometry);group.Children[new YamlScalarNode(type)]=array;
            path=[groupName,type,index.ToString(CultureInfo.InvariantCulture)];
        }
        else {group.Children[new YamlScalarNode(type)]=geometry;path=[groupName,type];}
        values.Children[new YamlScalarNode(groupName)]=group;
        if(cloud){values.Children[new YamlScalarNode("Region Type")]=new YamlScalarNode(type);
            values.Children[new YamlScalarNode("Mode")]=new YamlScalarNode("region");}
        else values.Children[new YamlScalarNode(enable)]=new YamlScalarNode("true");
        values.Children[new YamlScalarNode("Display ROI")]=new YamlScalarNode("true");
        root.Children[new YamlScalarNode("value")]=values;
        BeforeEdit();SelectedOperation.ParametersRaw=root;AfterEdit();LoadParamsForGeometry();
        Status="ROI 已创建，可拖动控制点调整；点击测试应用";
        return FindParameterNode(SelectedOperation.Uuid,path)??throw new InvalidOperationException("ROI 参数未刷新");
    }
    private static bool DegenerateRoi(string kind,YamlNode shape)
    {
        double N(params string[] path)=>double.TryParse(AtPath(shape,path)?.ToString(),NumberStyles.Float,CultureInfo.InvariantCulture,out var n)?n:0;
        return kind switch
        {
            "rect2d"=>N("Size","Width")<=0||N("Size","Height")<=0,
            "ellipse2d"=>N("Long Axis")<=0||N("Short Axis")<=0,
            "circle2d" or "circlewindow2d"=>N("Radius")<=0,
            "ring2d"=>N("Outer Radius")<=N("Inner Radius"),
            "box"=>new[]{"X","Y","Z"}.Any(axis=>N("Start",axis)==N("End",axis)),
            "window2d"=>new[]{"X","Y"}.Any(axis=>N("Start",axis)==N("End",axis)),
            "orientedbox"=>new[]{"X","Y","Z"}.Any(axis=>N("Size",axis)<=0),
            "cylinderbox"=>N("Radius")<=0||N("Height")<=0,
            "polygon2d"=>AtPath(shape,["Points"]) is not YamlSequenceNode points||points.Children.Count<3,
            _=>false
        };
    }
}

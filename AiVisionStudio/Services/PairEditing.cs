using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public static partial class ProjectFile
{
    // Keep existing targets (including member paths and array indices) when opening
    // a recipe saved with spaces before the input numbers.
    private static void NormalizePairKeys(Operation op)
    {
        if (op.Driver is not (DistancePair.Circles or DistancePair.Lines) ||
            op.ParametersRaw is not YamlMappingNode root) return;
        bool circle = op.Driver == DistancePair.Circles;
        for (int n=1;n<=2;n++)
        {
            string old = DistancePair.Legacy(circle,n), key = DistancePair.Input(circle,n);
            foreach (string section in new[] { "value","bind" })
            {
                if (Get(root,section) is not YamlMappingNode map || Get(map,old) is not {} source) continue;
                if (Get(map,key) is {} current)
                {
                    if (section != "bind" || IsLive(current) || !IsLive(source)) continue;
                    // Both spellings may exist when the standard template was added to a legacy binding.
                    map.Children[old] = current;
                }
                else map.Children.Remove(old);
                map.Children[key] = source;
            }
        }

        static bool IsLive(YamlNode item) => item is YamlMappingNode tree &&
            (ScalarBool(tree,"_binded",false) || ScalarBool(tree,"_global",false) || tree.Children.Values.Any(IsLive));
    }
}

public partial class MainViewModel
{
    internal event Action PairParametersChanged;

    // A broken binding must still be editable in the parameter dialog.
    internal ParamBag TryPairParameters(out string error)
    {
        error=null;
        try { return GeometryParameters(); }
        catch (InvalidOperationException ex) { error=ex.Message; return null; }
    }

    private static bool IsPairAlias(string key, VarPool pool) => key switch
    {
        "C2C.Distance" or "L2L.Distance" or "AbsDistance" => pool.TryGet("Distance",out _),
        "C2C.Gap" => pool.TryGet("Gap",out _),
        "L2L.DistanceStart" => pool.TryGet("DistanceStart",out _),
        "L2L.DistanceEnd" => pool.TryGet("DistanceEnd",out _),
        _ => false
    };

    private string PairTarget(ParameterNode node) => (SelectedOperation?.Driver,node?.Path) switch
    {
        (DistancePair.Circles, ["Circle1 Input" or "Circle2 Input"]) => "circle2d",
        (DistancePair.Lines, ["Line1 Input" or "Line2 Input"]) => "segment2d",
        _ => null
    };

    private static bool MatchesPair(string kind, string type, object value)
    {
        if (type==kind || (kind=="segment2d" && type=="line2d")) return true;
        if (value is IReadOnlyDictionary<string,object> dict)
            return dict.ContainsKey(kind) || (kind=="circle2d" ? dict.ContainsKey("Radius") :
                dict.ContainsKey("line2d") || dict.ContainsKey("Start") && dict.ContainsKey("End") ||
                dict.ContainsKey("Position") && dict.ContainsKey("Direction"));
        return kind=="circle2d" ? value is CircleObj : value is SegmentObj;
    }

    // A complete two-click selection is a single undoable edit. Escape, invalid
    // coordinates and binding changes cannot leave only half the pair written.
    internal void CommitFoundPair(string operationId, IReadOnlyDictionary<int,YamlMappingNode> patches)
    {
        if (!CanEdit || HasParameterErrors || SelectedOperation?.Uuid!=operationId ||
            SelectedOperation.Driver is not (DistancePair.Circles or DistancePair.Lines))
            throw new InvalidOperationException("当前工具已变化或有无效参数，请重新选取。");
        bool circle = SelectedOperation.Driver==DistancePair.Circles;
        string kind = circle ? "circle2d" : "segment2d";
        var root = ProjectFile.Clone(SelectedOperation.ParametersRaw as YamlNode) as YamlMappingNode ?? new();
        var values = GetChild(root,"value") as YamlMappingNode ?? new();
        var bag = GeometryParameters();
        foreach (var (n,patch) in patches)
        {
            var key=DistancePair.Input(circle,n);
            if (n is not (1 or 2) || DistancePair.HasBinding(bag,DistancePair.Key(bag,circle,n)))
                throw new InvalidOperationException("已绑定的输入不能被查找结果覆盖。");
            var node=FindParameterNode(operationId,[key,kind]);
            ValidateEditableGeometry(node,patch);
            ValidateGeometryValue(node.Specification,patch,node.PathLabel);
            var target=GetChild(values,key) as YamlMappingNode ?? new();
            var shape=GetChild(target,kind) as YamlMappingNode ?? new();
            MergeGeometry(shape,patch);
            target.Children[kind]=shape;
            values.Children[key]=target;
            values.Children[DistancePair.Find(n)]=new YamlScalarNode("true");
        }
        root.Children["value"]=values;
        BeforeEdit();
        SelectedOperation.ParametersRaw=root;
        SelectedOperation.RuntimeSummary="";
        AfterEdit();
        InvalidateGeometryOutput();
        LoadParamsForGeometry();
        Status="已选取边缘，测试或运行时在当前帧重新查找。";
    }
}

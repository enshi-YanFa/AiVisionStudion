using AiVisionStudio.Models;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public partial class MainViewModel
{
    private static string EndDriver(string driver) => driver switch
    {
        "Loop" => "End Loop", "Group" => "End Group", _ => null
    };

    private void LayoutBlocks()
    {
        var stack = new Stack<Operation>();
        foreach (var op in Operations)
        {
            op.BlockEnd = -1;
            if (EndDriver(op.Driver) != null)
                stack.Push(op);
            else if (stack.TryPeek(out var start) && EndDriver(start.Driver) == op.Driver)
                stack.Pop().BlockEnd = op.Index;
        }
        stack.Clear();
        foreach (var op in Operations)
        {
            bool hidden = stack.Any(x => x.Folded);
            if (stack.TryPeek(out var start) && start.BlockEnd == op.Index) stack.Pop();
            op.SetLayout(stack.Count, hidden, op.Index + 1);
            if (op.IsBlockStart) stack.Push(op);
        }
    }

    public void ToggleBlock(Operation op)
    {
        if (op?.IsBlockStart != true) return;
        op.Folded = !op.Folded;
        if (op.Folded && SelectedOperation?.Index > op.Index && SelectedOperation.Index <= op.BlockEnd)
            SelectedOperation = op;
        LayoutBlocks();
    }

    private static YamlMappingNode ValuesOf(Operation op) =>
        GetChild(op.ParametersRaw as YamlMappingNode, "value") as YamlMappingNode ?? op.ParametersRaw as YamlMappingNode;

    private Operation[] CopyFlowNodes(Operation[] originals)
    {
        var names = Operations.Select(op => op.Name).ToHashSet(StringComparer.Ordinal);
        var marks = Operations.Where(op => op.Driver == "Mark" && !FlowLabels.IsBound(op))
            .Select(FlowLabels.Name).ToHashSet(StringComparer.Ordinal);
        var copiedMarks = new Dictionary<string, string>();
        string CopyName(string name, HashSet<string> used)
        {
            var candidate = name + " 副本";
            for (int suffix = 2; !used.Add(candidate); suffix++) candidate = name + " 副本" + suffix;
            return candidate;
        }
        var copies = originals.Select(op => new Operation
        {
            Driver = op.Driver, Version = op.Version, Name = CopyName(op.Name, names),
            Enabled = op.Enabled, Comment = op.Comment, Breakpoint = op.Breakpoint,
            ParametersRaw = ProjectFile.Clone(op.ParametersRaw as YamlNode),
            OriginalRaw = ProjectFile.Clone(op.OriginalRaw) as YamlMappingNode
        }).ToArray();
        var ids = originals.Zip(copies).ToDictionary(p => p.First.Uuid, p => p.Second.Uuid, StringComparer.OrdinalIgnoreCase);
        foreach (var (original, copy) in originals.Zip(copies))
        {
            if (original.Driver != "Mark" || FlowLabels.IsBound(original)) continue;
            string previous = FlowLabels.Name(original);
            string next = CopyName(previous, marks);
            copy.ParametersRaw ??= DefaultParameters("Mark");
            ValuesOf(copy).Children["Mark"] = new YamlScalarNode(next);
            if (original.Enabled) copiedMarks[previous] = next;
        }
        foreach (var item in copies)
        {
            if (item.Driver == "Jump" && !UsesBoundTarget(item) && GetChild(ValuesOf(item), "Target") is YamlScalarNode target &&
                copiedMarks.TryGetValue(target.Value ?? "", out var name)) target.Value = name;
            RewriteBindings(GetChild(item.ParametersRaw as YamlMappingNode, "bind"));
        }
        return copies;

        void RewriteBindings(YamlNode node)
        {
            if (node is not YamlMappingNode map) return;
            if (GetChild(map, "_uuid") is YamlScalarNode uuid && ids.TryGetValue(uuid.Value ?? "", out var id)) uuid.Value = id;
            foreach (var child in map.Children.Values) RewriteBindings(child);
        }
    }

    private bool HasOtherMark(Operation mark, string name) => Operations.Any(op =>
        op != mark && op.Enabled && op.Driver == "Mark" && !FlowLabels.IsBound(op) && FlowLabels.Name(op) == name);

    private static bool UsesBoundTarget(Operation jump)
    {
        var binding = AtPath(jump.ParametersRaw as YamlMappingNode, ["bind", "Target"]) as YamlMappingNode;
        return ReadBoolean(binding, "_binded") || ReadBoolean(binding, "_global");
    }

    /// <summary>本流程内直接引用这个标记的跳转随名称更新，绑定目标继续在运行时求值。</summary>
    private void RetargetLiteralJumps(Operation mark, string previous)
    {
        string next = FlowLabels.Name(mark);
        if (!mark.Enabled || previous == next || HasOtherMark(mark, previous)) return;
        foreach (var jump in Operations.Where(op => op.Driver == "Jump" && !UsesBoundTarget(op)))
            if (GetChild(ValuesOf(jump), "Target") is YamlScalarNode target && target.Value == previous)
                target.Value = next;
    }

    private IEnumerable<string> TargetChoices(string driver) => driver switch
    {
        "Call" or "Parallel Call" => Programs.Where(p => p != SelectedProgram).Select(p => p.Name),
        "Jump" => FlowLabels.Available(Operations).Where(op => !FlowLabels.IsBound(op)).Select(FlowLabels.Name)
            .Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.Ordinal),
        "SwitchRecipe" => ReadRecipes().Select(r => r.Name),
        _ => []
    };

    private void RefreshFlowSummaries()
    {
        var choices = new Dictionary<string, HashSet<string>>();
        bool dynamicMarks = FlowLabels.Available(Operations).Any(FlowLabels.IsBound);
        foreach (var op in Operations)
        {
            var tool = DriverCatalog.Get(op.Driver);
            if (tool?.InputLayer != null || tool?.OutputLayer != null)
                op.Layers = ImageLayerRoute.Read(tool, Algorithm.ParamBag.FromYaml(op.ParametersRaw as YamlNode));
            if (op.Driver is not ("Call" or "Parallel Call" or "Jump" or "SwitchRecipe" or "Mark" or "Delay" or "Loop" or "Value Check")) continue;
            var values = ValuesOf(op);
            string Field(string key, string fallback = "") => GetChild(values, key)?.ToString() ?? fallback;
            var binds = GetChild(op.ParametersRaw as YamlMappingNode, "bind");
            bool Bound(params string[] path) => AtPath(binds, path) is YamlMappingNode b && (ReadBoolean(b, "_binded") || ReadBoolean(b, "_global"));
            string warning = "";
            string Target(params string[] path)
            {
                if (Bound(path)) return "绑定目标";
                var target = AtPath(values, path)?.ToString() ?? "";
                if (!choices.TryGetValue(op.Driver, out var available))
                    choices[op.Driver] = available = TargetChoices(op.Driver).ToHashSet(StringComparer.Ordinal);
                bool inactiveJump = op.Driver == "Jump" && !Bound("Active") && !Bound("Reverse Active")
                    && bool.TryParse(Field("Active", "true"), out bool active)
                    && bool.TryParse(Field("Reverse Active", "false"), out bool reverse) && active == reverse;
                if (warning == "" && !available.Contains(target) && !inactiveJump && !(op.Driver == "Jump" && dynamicMarks && target.Length > 0))
                {
                    var prefix = path.Length > 1 ? path[0] + " · " : "";
                    warning = prefix + (target == "" ? "请选择目标" : "目标不存在：" + target);
                }
                return target;
            }
            var conditions = GetChild(values, "_input_list") as YamlSequenceNode;
            var count = conditions?.Children.Count ?? 0;
            string ConditionSummary()
            {
                if (count != 1) return $"{count} 项条件";
                var name = conditions.Children[0].ToString();
                string Input(string key) => Bound(name, key) ? DescribeBinding((YamlMappingNode)AtPath(binds, [name, key])) : AtPath(values, [name, key])?.ToString() ?? "—";
                return $"下限 {Input("Lower Limit")}，上限 {Input("Upper Limit")}";
            }
            string ParallelSummary()
            {
                if (Bound("Target Count")) return "目标数量取绑定值";
                var count = int.TryParse(Field("Target Count"), out var n) ? Math.Clamp(n, 0, ParallelCallSettings.MaxTargets) : 2;
                // Validate every selection even when the row preview is truncated.
                var targets = Enumerable.Range(1, count).Select(i => Target("Target" + i, "Program")).ToArray();
                var names = string.Join("、", targets.Take(4));
                return $"{count} 路 · {names}{(count > 4 ? "…" : "")}";
            }
            var summary = op.Driver switch
            {
                "Call" or "Jump" => Target("Target"),
                "SwitchRecipe" => Target("Recipe"),
                "Parallel Call" => ParallelSummary(),
                "Mark" => FlowLabels.IsBound(op) ? "绑定标记名" : FlowLabels.Name(op),
                "Delay" => Bound("Time") ? "延时取绑定值" : $"延时 {Field("Time", "1000")} ms",
                "Value Check" => ConditionSummary(),
                "Loop" => Field("Method", "Start To End") switch
                {
                    "Infinite" => "无限循环", "Iterate Array" => "遍历数组",
                    var mode when Bound("Start Value") || Bound("End Value") => mode == "End To Start" ? "倒序 · 绑定范围" : "正序 · 绑定范围",
                    "End To Start" => $"{Field("End Value", "3")} → {Field("Start Value", "0")}",
                    _ => $"{Field("Start Value", "0")} → {Field("End Value", "3")}"
                },
                _ => ""
            };
            op.SetConfiguration(summary, warning);
        }
    }
}

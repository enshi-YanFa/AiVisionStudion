using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;
using System.Globalization;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

/// <summary>标记名是程序内的文本标识，保留前导零、大小写及完整的原始文本。</summary>
internal static class FlowLabels
{
    private static YamlNode Field(YamlNode node, string key) =>
        node is YamlMappingNode map && map.Children.TryGetValue(key, out var value) ? value : null;

    private static string Literal(Operation op, string key)
    {
        var root = op.ParametersRaw as YamlMappingNode;
        return (Field(Field(root, "value") ?? root, key) as YamlScalarNode)?.Value ?? "";
    }

    internal static string Name(Operation op)
    {
        var literal = Literal(op, "Mark");
        return string.IsNullOrWhiteSpace(literal) ? op.Name ?? "" : literal;
    }

    internal static bool IsBound(Operation op)
    {
        var binding = Field(Field(op.ParametersRaw as YamlNode, "bind"), "Mark");
        return Flag("_binded") || Flag("_global");
        bool Flag(string key) => bool.TryParse((Field(binding, key) as YamlScalarNode)?.Value, out var enabled) && enabled;
    }

    /// <summary>编辑器和运行时共用可达标记；编辑未结束的块时也可以查看其已有标记。</summary>
    internal static IEnumerable<Operation> Available(IEnumerable<Operation> operations) =>
        Positions(operations).Select(item => item.Mark);

    internal static IEnumerable<(int Index, Operation Mark)> Positions(IEnumerable<Operation> operations)
    {
        var scopes = new Stack<(string Driver, bool ParentEnabled)>();
        bool enabled = true;
        int index = -1;
        foreach (var op in operations)
        {
            index++;
            switch (op.Driver)
            {
                case "If" or "Loop" or "Group":
                    scopes.Push((op.Driver, enabled));
                    enabled &= op.Enabled;
                    break;
                case "Else" when scopes.TryPeek(out var branch) && branch.Driver == "If":
                    enabled &= op.Enabled;
                    break;
                case "End If" or "End Loop" or "End Group":
                    if (scopes.TryPeek(out var scope) && op.Driver[4..] == scope.Driver)
                        enabled = scopes.Pop().ParentEnabled;
                    break;
                case "Mark" when enabled && op.Enabled:
                    yield return (index, op);
                    break;
            }
        }
    }

    internal static string Target(Operation op, ParamBag parameters) =>
        parameters.Bindings.ContainsKey("Target") || parameters.Globals.ContainsKey("Target")
            ? Convert.ToString(parameters.Bound("Target"), CultureInfo.InvariantCulture)
            : Literal(op, "Target");
}

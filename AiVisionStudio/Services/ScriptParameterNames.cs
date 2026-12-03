using AiVisionStudio.Models;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public partial class MainViewModel
{
    private static bool IsScriptTool(string driver) => driver is "Lua" or "CSharp";

    private bool IsScriptInputName(ParameterNode node) =>
        IsScriptTool(SelectedOperation?.Driver) && node.Path.Length == 2 && node.Path[0] == "_input_names";

    private string[] BindingPath(ParameterNode node) => IsScriptInputName(node) ? [node.Value] : node.Path;

    private static string[] ValidateScriptNames(YamlNode edited, bool csharp, bool output)
    {
        string label = output ? "输出名称" : "输入名称";
        if (edited is not YamlSequenceNode sequence) throw new FormatException($"脚本{label}必须是列表");
        var names = sequence.Children.OfType<YamlScalarNode>().Select(x => x.Value ?? "").ToArray();
        if (names.Length != sequence.Children.Count || names.Any(string.IsNullOrWhiteSpace))
            throw new FormatException($"{label}不能为空");
        if (names.Distinct(csharp ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).Count() != names.Length)
            throw new FormatException($"{label}不能重复");
        if (csharp)
        {
            string[] reserved = output ? ["Time", "__JumpTarget"] : ["Script", "_input_names", "_output_names"];
            if (names.Any(name => name.Any(char.IsControl) || reserved.Contains(name, StringComparer.OrdinalIgnoreCase)))
                throw new FormatException($"{label}不能包含控制字符或使用框架保留名（{string.Join("、", reserved)}）");
        }
        else
        {
            var reserved = "and break do else elseif end false for function goto if in local nil not or repeat return then true until while".Split(' ');
            if (names.Any(name => name.Length > 32 || !System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-zA-Z_][a-zA-Z0-9_]*$") || reserved.Contains(name)))
                throw new FormatException("Lua 输入变量名须以字母或下划线开头，最多32字符，且不能使用保留字");
        }
        return names;
    }

    /// <summary>Keep the upstream link attached to its input when an editor row is renamed.</summary>
    private static YamlMappingNode PrepareScriptInputBindings(YamlMappingNode root, YamlNode edited, bool csharp)
    {
        var names = ValidateScriptNames(edited, csharp, output: false);
        var previous = GetChild(GetChild(root, "value") as YamlMappingNode, "_input_names") as YamlSequenceNode;
        var oldNames = previous?.Children.OfType<YamlScalarNode>().Select(x => x.Value ?? "").ToArray() ?? [];
        var originalBindings = GetChild(root, "bind") as YamlMappingNode;
        var bindings = ProjectFile.Clone(originalBindings) as YamlMappingNode ?? new YamlMappingNode();
        foreach (var old in oldNames.Except(names, StringComparer.Ordinal)) bindings.Children.Remove(new YamlScalarNode(old));
        for (var i = 0; i < names.Length; i++)
        {
            if (GetChild(bindings, names[i]) != null) continue;
            var oldBinding = names.Length == oldNames.Length ? GetChild(originalBindings, oldNames[i]) : null;
            bindings.Children[new YamlScalarNode(names[i])] = ProjectFile.Clone(oldBinding) ?? new YamlMappingNode { { "_binded", "false" } };
        }
        return bindings;
    }
}

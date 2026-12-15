using System.IO;
using AiVisionStudio.Models;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public static partial class ProjectFile
{
    internal static bool SaveWithInputPaths(string path, IEnumerable<ProgramModel> programs, string oldDirectory)
    {
        var changes = InputPathChanges(programs, oldDirectory, Path.GetDirectoryName(Path.GetFullPath(path)));
        bool saved = false;
        try
        {
            foreach (var change in changes) change.Node.Value = change.After;
            saved = SaveAll(path, programs, StudioSettings.Current.AutoBackupProject);
            return saved;
        }
        finally
        {
            if (!saved)
                foreach (var change in changes) change.Node.Value = change.Before;
        }
    }

    /// <summary>工程另存到其他目录时，使静态输入资源继续指向原先的文件或目录。</summary>
    internal static List<(YamlScalarNode Node, string Before, string After)> InputPathChanges(
        IEnumerable<ProgramModel> programs, string oldDirectory, string newDirectory)
    {
        var changes = new List<(YamlScalarNode, string, string)>();
        if (string.IsNullOrEmpty(oldDirectory) || Path.GetRelativePath(oldDirectory, newDirectory) == ".")
            return changes;

        foreach (var op in programs.SelectMany(program => program.Operations))
        {
            if (op.ParametersRaw is not YamlMappingNode parameters || DriverCatalog.Get(op.Driver) is not {} driver)
                continue;
            var values = Get(parameters, "value") as YamlMappingNode ?? parameters;
            var bindings = Get(parameters, "bind") as YamlMappingNode;
            Collect(driver.Params, values, bindings, op.Driver);
        }
        return changes;

        void Collect(IEnumerable<ParamSpec> specs, YamlMappingNode values, YamlMappingNode bindings, string driver)
        {
            foreach (var spec in specs)
            {
                var binding = Get(bindings, spec.Name) as YamlMappingNode;
                if (ScalarBool(binding, "_global", false) || ScalarBool(binding, "_binded", false)) continue;
                var value = Get(values, spec.Name);
                if (value is YamlMappingNode nested)
                    Collect(spec.Children, nested, binding, driver);
                if (value is not YamlScalarNode scalar || !IsInputResource(driver, spec)) continue;

                string path = scalar.Value;
                if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) ||
                    Uri.TryCreate(path, UriKind.Absolute, out _)) continue;
                string newPath = Path.GetRelativePath(newDirectory, Path.GetFullPath(path, oldDirectory));
                changes.Add((scalar, path, newPath));
            }
        }
    }

    private static bool IsInputResource(string driver, ParamSpec spec)
    {
        if (spec.Type == "openfile") return true;
        if (spec.Type != "opendirectory") return false;
        // 输入、输出目录均使用同一个选择器；已定义的写文件和推理输出目录随新工程保存。
        return spec.Name is not ("Output Dir" or "Output Directory")
            && !(spec.Name == "Directory" &&
                 (driver.StartsWith("Save", StringComparison.Ordinal) || driver == "Write CSV"));
    }
}

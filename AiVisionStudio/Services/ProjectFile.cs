using System.IO;
using AiVisionStudio.Models;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public class ProgramModel : System.ComponentModel.INotifyPropertyChanged
{
    private string _name=""; private bool _default;
    public string Name { get=>_name; set{_name=value;PropertyChanged?.Invoke(this,new(nameof(Name)));} }
    public bool IsDefault { get=>_default; set{_default=value;PropertyChanged?.Invoke(this,new(nameof(IsDefault)));} }
    public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
    public YamlMappingNode Definition { get; set; }
    /// <summary>程序声明了图窗布局时使用该程序的显示设置，其余程序使用工程布局。</summary>
    internal YamlMappingNode LayoutOwner =>
        Definition != null && Definition.Children.TryGetValue("layout", out var layout) && layout is YamlSequenceNode
            ? Definition : Root;
    public int? ResultViewIndex { get; internal set; }
    internal List<PageResultField> PageResultFields { get; } = new();
    public System.Collections.ObjectModel.ObservableCollection<Operation> Operations { get; } = new();
    /// <summary>工程级全局变量（programs.variables）。</summary>
    public List<GlobalVarDef> Variables { get; } = new();
    /// <summary>当前选中的 recipe 文件（programs.recipe）。</summary>
    public string RecipePath { get; set; } = "";
    /// <summary>operations 节点（保留原始 YAML，保存时原地更新）。</summary>
    public YamlMappingNode Raw { get; set; }
    /// <summary>整个文档根节点。</summary>
    public YamlMappingNode Root { get; set; }
}

/// <summary>全局变量定义。</summary>
public class GlobalVarDef
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string Default { get; set; } = "";
    public string Description { get; set; } = "";
}

/// <summary>读写 .aivs（纯 YAML：layout + programs.define.*.operations）。</summary>
public static partial class ProjectFile
{
    public static List<ProgramModel> Load(string path)
    {
        return Parse(File.ReadAllText(path));
    }

    public static List<ProgramModel> Create()
    {
        var timestamp = DateTimeOffset.Now.ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);
        return Parse($"created: {timestamp}\ncreated_version: v4.5.1\nmodified: {timestamp}\nmodified_version: v4.5.1\nlayout:\n  - {{IM: 0, zIndex: 9, width: 100, height: 100, left: 0, top: 0}}\nprograms:\n  default: main\n  define:\n    main:\n      operations:\n        order: []\n        define: {{}}\n  variables: []\n  recipe: []\nproject_version: 2\n");
    }

    public static List<ProgramModel> Parse(string text)
    {
        var stream = CompatibleProjectYaml.Load(text);
        if (stream.Documents.Count == 0) return new List<ProgramModel>();

        var root = stream.Documents[0].RootNode as YamlMappingNode;
        var result = new List<ProgramModel>();
        if (root == null) return result;

        var programs = Get(root, "programs") as YamlMappingNode;
        var define = programs == null ? null : Get(programs, "define") as YamlMappingNode;
        if (define == null) return result;

        foreach (var kv in define.Children)
        {
            var pm = new ProgramModel { Name = kv.Key.ToString(), Root = root, IsDefault = Scalar(programs, "default") == kv.Key.ToString() };

            // 全局变量（programs.variables）
            if (Get(programs, "variables") is YamlSequenceNode vars)
            {
                foreach (var vn in vars.Children)
                {
                    if (vn is not YamlMappingNode vm) continue;
                    pm.Variables.Add(new GlobalVarDef
                    {
                        Name = Scalar(vm, "name"),
                        Type = GlobalValue.DefinitionType(vm),
                        Default = GlobalValue.DefinitionDefault(vm),
                        Description = Scalar(vm, "description")
                    });
                }
            }

            // recipe：取 selected=true 的第一个
            if (Get(programs, "recipe") is YamlSequenceNode recipes)
            {
                foreach (var rn in recipes.Children)
                    if (rn is YamlMappingNode rm)
                    {
                        var sel = Get(rm, "selected") as YamlScalarNode;
                        if (sel != null && sel.Value == "true")
                        {
                            pm.RecipePath = Scalar(rm, "path");
                            break;
                        }
                    }
            }

            var ops = kv.Value is YamlMappingNode m ? Get(m, "operations") as YamlMappingNode : null;
            pm.Definition=kv.Value as YamlMappingNode;
            pm.Raw = ops;
            if (int.TryParse(Scalar(pm.Definition, "resultView"), out var resultView) && resultView is >= 0 and <= 255)
                pm.ResultViewIndex = resultView;
            if (Get(pm.Definition, "resultFields") is YamlSequenceNode fields)
                foreach (var field in fields.Children.OfType<YamlMappingNode>())
                {
                    var operation = Scalar(field, "operation");
                    var output = Scalar(field, "output");
                    if (string.IsNullOrWhiteSpace(operation) || string.IsNullOrWhiteSpace(output)) continue;
                    var label = Scalar(field, "label");
                    var digits = int.TryParse(Scalar(field, "digits"), out var precision) && precision is >= 0 and <= 15
                        ? precision : StudioSettings.Current.DecimalPlaces;
                    pm.PageResultFields.Add(new PageResultField(operation, output,
                        string.IsNullOrWhiteSpace(label) ? output : label, Scalar(field, "unit"), digits,
                        ScalarBool(field, "signed", false), Scalar(field, "trueText"), Scalar(field, "falseText")));
                }
            if (ops != null)
            {
                var defineOps = Get(ops, "define") as YamlMappingNode;
                var order = Get(ops, "order") as YamlSequenceNode;
                var seen = new HashSet<string>();

                if (order != null)
                {
                    foreach (var idNode in order.Children)
                    {
                        var id = idNode.ToString();
                        seen.Add(id);
                        if (defineOps != null && Get(defineOps, id) is YamlMappingNode opNode)
                            pm.Operations.Add(ReadOp(opNode, id));
                    }
                }
                if (defineOps != null)
                {
                    foreach (var okv in defineOps.Children)
                    {
                        var id = okv.Key.ToString();
                        if (seen.Contains(id)) continue;
                        if (okv.Value is YamlMappingNode opNode)
                            pm.Operations.Add(ReadOp(opNode, id));
                    }
                }
            }
            for (int i = 0; i < pm.Operations.Count; i++) pm.Operations[i].Index = i;
            result.Add(pm);
        }
        return result;
    }

    private static Operation ReadOp(YamlMappingNode node, string uuid)
    {
        var op = new Operation
        {
            Uuid = uuid,
            Driver = Scalar(node, "driver"),
            Version = int.TryParse(Scalar(node, "version"), out var version) ? version : 1,
            Name = Scalar(node, "name"),
            Comment = Scalar(node, "comment"),
            Enabled = ScalarBool(node, "enabled", true),
            Breakpoint = ScalarBool(node, "breakpoint", false),
            ParametersRaw = Get(node, "parameters")
            ,OriginalRaw = node
        };
        if (string.IsNullOrWhiteSpace(op.Name)) op.Name = op.Driver;
        NormalizePairKeys(op);
        if (op.Driver == "Capture" && op.ParametersRaw is YamlMappingNode parameters)
            UpgradeCaptureChannels(parameters);
        if (op.Driver == "ES Device Acquire" && op.ParametersRaw is YamlMappingNode acquire)
        {
            var values = Get(acquire, "value") as YamlMappingNode ?? acquire;
            var bindings = Get(acquire, "bind") as YamlMappingNode;
            // 旧版继承模式下保存的相机值未生效，迁移时避免重新启用它们。
            if (Scalar(values, "CameraSettings") == "继承设备")
                foreach (var field in new[] { "TriggerMode", "TriggerSource", "TriggerSelector", "TriggerActivation", "ExposureUs" })
                {
                    values.Children.Remove(field);
                    bindings?.Children.Remove(field);
                }
            values.Children.Remove("CameraSettings");
            bindings?.Children.Remove("CameraSettings");
        }
        if (op.Driver == "Parallel Call" && op.ParametersRaw is YamlMappingNode parallel)
        {
            // Retire manual limits together with any bindings to old project variables.
            (Get(parallel, "value") as YamlMappingNode ?? parallel).Children.Remove(ParallelCallSettings.LegacyConcurrency);
            (Get(parallel, "bind") as YamlMappingNode)?.Children.Remove(ParallelCallSettings.LegacyConcurrency);
        }
        if (op.Driver == "Production Archive" && op.ParametersRaw is YamlMappingNode archive)
        {
            // Remove the retired setting on load so the generic editor cannot reintroduce it as an extra field.
            (Get(archive, "value") as YamlMappingNode ?? archive).Children.Remove("Save Clouds");
            (Get(archive, "bind") as YamlMappingNode)?.Children.Remove("Save Clouds");
            UpgradeArchiveFields(archive);
        }
        return op;
    }

    private static void UpgradeArchiveFields(YamlMappingNode archive)
    {
        var values = Get(archive, "value") as YamlMappingNode ?? archive;
        var schedule = Scalar(values, "Shift Schedule");
        if (schedule.StartsWith("仅白班 ", StringComparison.Ordinal))
            Set(values, "Shift Schedule", schedule[1..]);
        else if (Get(values, "Shift Schedule") == null)
        {
            int Hour(string key, int fallback) => int.TryParse(Scalar(values, key), out int h) ? h : fallback;
            Set(values, "Shift Schedule", Get(values, "Day Start Hour") != null || Get(values, "Night Start Hour") != null
                ? ArchiveSchedule.Legacy(Hour("Day Start Hour", 8), Hour("Night Start Hour", 20)) : ArchiveSchedule.Default);
            values.Children.Remove("Day Start Hour");
            values.Children.Remove("Night Start Hour");
        }
        var bindings = Get(archive, "bind") as YamlMappingNode;
        bool is3D = Scalar(values, "Mode") == "3D";
        if (Get(values, "_input_list") is YamlSequenceNode existing)
        {
            // Drop only the retired visibility binding. Keep the value binding and manual setting.
            foreach (var name in existing.Children.OfType<YamlScalarNode>())
            {
                (Get(bindings, name.Value) as YamlMappingNode)?.Children.Remove("Show");
                if (Get(values, name.Value) is not YamlMappingNode row) continue;
                bool hidden = Scalar(row, "Show") switch
                {
                    "隐藏" => true,
                    "仅 2D NG" => is3D,
                    "仅 3D" => !is3D,
                    _ => false
                };
                Set(row, "Show", hidden ? "隐藏" : "显示");
            }
            return;
        }
        if (Get(values, "_input_list") != null) return;
        var rows = new YamlSequenceNode();
        values.Add("_input_list", rows);
        if (Move("Barcode", "条码"))
            Set(values, "File Template", "{时间戳}_{条码}_{判定}_{图像类型}");
        if (Move("State", "检测结果")) Set(values, "State Source", "检测结果");
        Move("Defects", "缺陷类型", is3D ? "隐藏" : "显示");
        Move("Height Difference", "3D 高度差", is3D ? "显示" : "隐藏", "3", "mm");
        if (Move("Station Time", "过站时间", "隐藏")) Set(values, "Time Source", "过站时间");

        bool Move(string key, string name, string show = "显示", string digits = "原值", string unit = "")
        {
            var value = Get(values, key) as YamlScalarNode;
            var link = Get(bindings, key) as YamlMappingNode;
            values.Children.Remove(key);
            bindings?.Children.Remove(key);
            bool bound = ScalarBool(link, "_binded", false) || ScalarBool(link, "_global", false);
            // Legacy recipes only trusted a live barcode binding, never the saved literal.
            bool barcode = key == "Barcode";
            if (!barcode && !bound && string.IsNullOrWhiteSpace(value?.Value)) return false;
            rows.Add(name);
            var row = new YamlMappingNode
            {
                { "Value", barcode ? new YamlScalarNode("无条码") : value ?? new YamlScalarNode("") },
                { "Show", show }, { "Digits", digits }, { "Unit", unit }
            };
            if (barcode) row.Add("_legacyBarcode", "true");
            values.Add(name, row);
            if (bound) bindings.Add(name, new YamlMappingNode { { "Value", link } });
            return true;
        }
    }

    private static void UpgradeCaptureChannels(YamlMappingNode parameters)
    {
        if (Get(parameters, "value") is not YamlMappingNode values)
            return;
        var bindings = Get(parameters, "bind") as YamlMappingNode;
        var list = Get(values, "Channels") as YamlSequenceNode ?? new YamlSequenceNode();
        var names = list.Children.Select(n => n.ToString()).ToHashSet(StringComparer.Ordinal);
        var defaultBinding = new YamlMappingNode { { "Timeout", new YamlMappingNode { { "_binded", "false" } } } };
        for (var index = 0; index < 8; index++)
        {
            var name = $"Channel {index}";
            if (names.Contains(name) || Get(values, name) is not YamlMappingNode channel)
                continue;

            // Older files contain eight fixed groups, including unused placeholders.
            var binding = Get(bindings, name);
            var placeholder = index != 0 && channel.Children.Count == 4
                && string.Equals(Scalar(channel, "Enable"), "false", StringComparison.OrdinalIgnoreCase)
                && Get(channel, "Sensor") is YamlScalarNode && Scalar(channel, "Sensor") == ""
                && Scalar(channel, "Timeout") == "1000" && Scalar(channel, "IM Out") == index.ToString()
                && (binding == null || binding.Equals(defaultBinding));
            if (placeholder)
            {
                values.Children.Remove(name);
                bindings?.Children.Remove(name);
            }
            else
                list.Add(name);
        }
        values.Children["Channels"] = list;
    }

    private static YamlNode Get(YamlMappingNode node, string key)
    {
        if (node == null) return null;
        foreach (var kv in node.Children)
            if (kv.Key.ToString() == key) return kv.Value;
        return null;
    }

    private static string Scalar(YamlMappingNode node, string key)
    {
        var v = Get(node, key);
        return v is YamlScalarNode s ? s.Value ?? "" : v?.ToString() ?? "";
    }

    private static bool ScalarBool(YamlMappingNode node, string key, bool def)
    {
        var s = Scalar(node, key).Trim().ToLowerInvariant();
        return s switch { "true" => true, "false" => false, _ => def };
    }

    // ---------------- 保存 ----------------

    /// <summary>把当前编辑结果写回 .aivs（保留未知字段，仅更新 order / name / enabled / breakpoint / parameters）。</summary>
    public static bool SaveAll(string path, IEnumerable<ProgramModel> programs)
        => SaveAll(path, programs, false);

    internal static string BackupDirectory(string path) => Path.Combine(
        Path.GetDirectoryName(Path.GetFullPath(path))!, "工程备份", Path.GetFileNameWithoutExtension(path));

    private static bool SaveAll(string path, IEnumerable<ProgramModel> programs, bool backup)
    {
        var content = Serialize(programs);
        if (content == null) return false;
        var full = Path.GetFullPath(path);
        var temporary = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(content);
            if (backup && File.Exists(full))
            {
                if (File.ReadAllBytes(full).AsSpan().SequenceEqual(bytes)) return true;
                var folder = BackupDirectory(full);
                Directory.CreateDirectory(folder);
                var previous = Path.Combine(folder, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss-fffffff}_{Guid.NewGuid().ToString("N")[..8]}.aivs.bak");
                File.WriteAllBytes(temporary, bytes);
                // 同一次替换保留上一个磁盘版本；不能建立备份时不退回无备份覆盖。
                File.Replace(temporary, full, previous);
            }
            else
            {
                File.WriteAllBytes(temporary, bytes);
                File.Move(temporary, full, true);
            }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return true;
    }

    public static string Serialize(IEnumerable<ProgramModel> programs)
    {
        var list=programs.ToList();
        ProgramModel first = null;
        foreach (var p in list)
        {
            if (p?.Raw == null || p.Root == null) continue;
            first = p;
            Apply(p);
        }
        if (first == null) return null;
        var group=Get(first.Root,"programs") as YamlMappingNode;
        var definitions=new YamlMappingNode();
        foreach(var program in list)
        {
            program.Definition??=new YamlMappingNode();
            program.Definition.Children[new YamlScalarNode("operations")]=program.Raw;
            definitions.Add(program.Name,program.Definition);
        }
        group.Children[new YamlScalarNode("define")]=definitions;
        Set(group,"default",list.FirstOrDefault(p=>p.IsDefault)?.Name??first.Name);

        var sw = new StringWriter();
        CompatibleProjectYaml.Save(first.Root, sw);
        return sw.ToString();
    }

    public static YamlNode Clone(YamlNode node)
    {
        if (node == null) return null;
        using var writer = new StringWriter();
        CompatibleProjectYaml.Save(node, writer);
        var stream = new YamlStream();
        stream.Load(new StringReader(writer.ToString()));
        return stream.Documents[0].RootNode;
    }

    private static void Apply(ProgramModel pm)
    {
        var ops = pm.Raw;
        var order = Get(ops, "order") as YamlSequenceNode;
        if (order == null)
        {
            order = new YamlSequenceNode();
            ops.Children[new YamlScalarNode("order")] = order;
        }
        var define = Get(ops, "define") as YamlMappingNode;
        if (define == null)
        {
            define = new YamlMappingNode();
            ops.Children[new YamlScalarNode("define")] = define;
        }

        var alive = new HashSet<string>(pm.Operations.Select(o => o.Uuid));
        var dead = define.Children.Keys.Where(k => !alive.Contains(k.ToString())).ToList();
        foreach (var k in dead) define.Children.Remove(k);

        foreach (var op in pm.Operations)
        {
            var key = new YamlScalarNode(op.Uuid);
            if (!define.Children.TryGetValue(key, out var node) || node is not YamlMappingNode mn)
            {
                mn = Clone(op.OriginalRaw) as YamlMappingNode ?? new YamlMappingNode
                {
                    { "driver", op.Driver },
                    { "version", op.Version.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                    { "enabled", op.Enabled ? "true" : "false" },
                    { "breakpoint", op.Breakpoint ? "true" : "false" },
                    { "name", op.Name },
                    { "comment", op.Comment ?? "" }
                };
                var pars = (YamlNode)(op.ParametersRaw as YamlNode)
                           ?? new YamlMappingNode { { "value", new YamlMappingNode() } };
                mn.Children[new YamlScalarNode("parameters")] = pars;
                define.Children[key] = mn;
            }
            else
            {
                Set(mn, "name", op.Name);
                Set(mn, "enabled", op.Enabled ? "true" : "false");
                Set(mn, "breakpoint", op.Breakpoint ? "true" : "false");
                if (op.ParametersRaw is YamlNode pn) mn.Children[new YamlScalarNode("parameters")] = pn;
            }
            Set(mn, "driver", op.Driver);
            Set(mn, "name", op.Name);
            Set(mn, "comment", op.Comment ?? "");
            Set(mn, "enabled", op.Enabled ? "true" : "false");
            Set(mn, "breakpoint", op.Breakpoint ? "true" : "false");
            op.OriginalRaw = mn;
        }

        order.Children.Clear();
        foreach (var op in pm.Operations) order.Add(new YamlScalarNode(op.Uuid));
    }

    private static void Set(YamlMappingNode node, string key, string value)
    {
        node.Children[new YamlScalarNode(key)] = new YamlScalarNode(value);
    }
}

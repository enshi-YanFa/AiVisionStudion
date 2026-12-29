using System.Collections.Generic;
using System.IO;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Algorithm;

/// <summary>图像池：对应原版的 IM0 / IM1 / IM2 …</summary>
public class ImagePool : IDisposable
{
    internal Action<int> CheckWrite { get; set; }
    internal (string Id, bool IsSource) ActiveWriter { get; set; }
    private readonly Dictionary<int, (string Id, bool IsSource)> _writers = new();
    private readonly Dictionary<int, (string Id, Mat Image)> _covered = new();
    private readonly Dictionary<int, Mat> _images = new();
    private readonly Dictionary<int, DepthImageGeometry> _depthGeometry = new();
    public DepthImageGeometry GetDepthGeometry(int index)
        => _depthGeometry.TryGetValue(index, out var geometry) ? geometry : null;
    public void SetDepthGeometry(int index, DepthImageGeometry geometry)
    {
        if (!Has(index) || Get(index).Cols != geometry.Raster.Width || Get(index).Rows != geometry.Raster.Height)
            throw new ArgumentException("深度图尺寸与点云映射不一致");
        _depthGeometry[index] = geometry;
    }

    public Mat Get(int index) => _images.TryGetValue(index, out var m) ? m : null;

    public void Set(int index, Mat mat)
    {
        CheckWrite?.Invoke(index);
        _depthGeometry.Remove(index);
        var old = Get(index);
        if (ActiveWriter.IsSource || ActiveWriter.Id == null)
            ForgetSource(index);
        else if (_writers.TryGetValue(index, out var previous) && previous.IsSource &&
                 old != null && !old.IsDisposed && !old.Empty())
        {
            // 工具写回相机所在的 IM 时只保留这一张原图的像素引用，不复制整帧，也不保留中间图历史。
            _covered[index] = (previous.Id, new Mat(old, new Rect(0, 0, old.Width, old.Height)));
        }
        if (!ReferenceEquals(old, mat)) old?.Dispose();
        _images[index] = mat;
        if (ActiveWriter != default) _writers[index] = ActiveWriter;
        else _writers.Remove(index);
    }

    internal void MarkManualCapture(int index) => _writers[index] = (null, true);
    internal bool WrittenBy(int index, string id) => id != null &&
        _writers.TryGetValue(index, out var writer) && writer.Id == id;

    private void ForgetSource(int index)
    {
        if (_covered.Remove(index, out var source)) source.Image.Dispose();
    }

    internal void RemoveOutput(int index)
    {
        if (!_covered.TryGetValue(index, out var source))
        {
            Remove(index);
            return;
        }
        CheckWrite?.Invoke(index);
        _covered.Remove(index);
        _depthGeometry.Remove(index);
        Get(index)?.Dispose();
        _images[index] = source.Image;
        _writers[index] = (source.Id, true);
    }

    internal void RemoveOutputs(IReadOnlySet<string> removed, Dictionary<int, string> labels)
    {
        foreach (var (index, source) in _covered.ToArray())
            if (source.Id != null && removed.Contains(source.Id)) ForgetSource(index);
        foreach (var (index, writer) in _writers.ToArray())
        {
            if (writer.Id == null || !removed.Contains(writer.Id)) continue;
            labels.Remove(index);
            RemoveOutput(index);
        }
    }

    public bool Has(int index) => _images.ContainsKey(index) && _images[index] != null;
    public void Remove(int index)
        => Detach(index)?.Dispose();

    /// <summary>Transfer ownership to another pool without an extra full-frame copy.</summary>
    internal Mat Detach(int index)
    {
        if(_images.ContainsKey(index))CheckWrite?.Invoke(index);
        _depthGeometry.Remove(index);
        _writers.Remove(index);
        ForgetSource(index);
        return _images.Remove(index,out var image)?image:null;
    }

    public IReadOnlyDictionary<int, Mat> All => _images;

    public void Dispose()
    {
        foreach (var m in _images.Values) m?.Dispose();
        _images.Clear();
        _writers.Clear();
        foreach (var source in _covered.Values) source.Image.Dispose();
        _covered.Clear();
        _depthGeometry.Clear();
    }
}

/// <summary>变量池：算子输出（结果、测量值）供后续算子引用。</summary>
public class VarPool
{
    private readonly Dictionary<string, object> _vars;
    private Dictionary<string, PixelGeometry> _geometry;

    public VarPool(bool caseSensitive = false)
        => _vars = new Dictionary<string, object>(caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

    public void Set(string key, object value)
    {
        _geometry?.Remove(key);
        _vars[key] = value;
    }

    // 几何只随本次测量结果存活，不进入输出列表、脚本或工程文件。
    internal void AttachGeometry(string key, PixelGeometry geometry)
    {
        if (!_vars.ContainsKey(key)) throw new InvalidOperationException($"找不到测量输出 {key}");
        (_geometry ??= new(_vars.Comparer))[key] = geometry;
    }

    internal PixelGeometry GeometryFor(string key) => _geometry?.GetValueOrDefault(key);

    public void Clear()
    {
        _geometry = null;
        _vars.Clear();
    }

    public object Get(string key) => _vars.TryGetValue(key, out var v) ? v : null;

    public bool TryGet(string key, out object value) => _vars.TryGetValue(key, out value);

    public double GetDouble(string key, double def = 0)
        => _vars.TryGetValue(key, out var v) && v != null && double.TryParse(v.ToString(), out var d) ? d : def;

    public IReadOnlyDictionary<string, object> All => _vars;
}

/// <summary>参数包：把 .aivs 里的 parameters.value 转成字典访问。</summary>
public class ParamBag
{
    private readonly Dictionary<string, object> _values = new(System.StringComparer.OrdinalIgnoreCase);
    private YamlMappingNode _configuredValues;
    internal IReadOnlyDictionary<string,object> LiteralValues => _values;

    /// <summary>参数绑定：参数名 -> (源算子 uuid, 变量名)。对应原版 parameters.bind。</summary>
    public Dictionary<string, (string Uuid, string Var)> Bindings { get; } =
        new(System.StringComparer.Ordinal);

    public Dictionary<string, IReadOnlyList<OutputPathPart>> BindingPaths { get; } =
        new(System.StringComparer.Ordinal);

    public OpContext Context { get; set; }

    public static ParamBag FromYaml(YamlNode parameters)
        => FromYaml(parameters, null, null);

    public static ParamBag FromYaml(YamlNode parameters, YamlNode bindNode, OpContext ctx)
    {
        var bag = new ParamBag { Context = ctx };
        if (parameters is YamlMappingNode root)
        {
            var value = Child(root, "value") as YamlMappingNode ?? root;
            bag._configuredValues = value;
            foreach (var kv in value.Children)
                bag._values[kv.Key.ToString()] = Convert(kv.Value);

            // parameters.bind：参数 -> 源算子输出（支持嵌套，如 data0.Content）
            var bind = bindNode as YamlMappingNode ?? Child(root, "bind") as YamlMappingNode;
            if (bind != null) WalkBind(bind, bag, "");
        }
        return bag;
    }

    /// <summary>bind 里声明为全局变量的参数名。</summary>
    public Dictionary<string, string> Globals { get; } = new(System.StringComparer.Ordinal);
    public Dictionary<string, int> GlobalIndices { get; } = new(System.StringComparer.Ordinal);

    private static void WalkBind(YamlMappingNode node, ParamBag bag, string prefix)
    {
        foreach (var kv in node.Children)
        {
            var name = prefix + kv.Key.ToString();
            if (kv.Value is not YamlMappingNode m) continue;

            if (ScalarBool(m, "_global"))
            {
                bag.Globals[name] = ScalarString(m, "_variable");
                if (int.TryParse(ScalarString(m, "_index"), out var globalIndex) && globalIndex >= 0)
                    bag.GlobalIndices[name] = globalIndex;
            }
            else if (ScalarBool(m, "_binded"))
            {
                var target = Child(m, "_target") as YamlMappingNode;
                var uuid = ScalarString(target, "_uuid");
                var vars = Child(target, "_variable") as YamlSequenceNode;
                var path = new List<OutputPathPart>();
                if (vars != null)
                    foreach (var child in vars.Children)
                    {
                        if (child is not YamlMappingNode part || string.IsNullOrEmpty(ScalarString(part, "_name")))
                            throw new InvalidOperationException($"绑定路径无效：{name}");
                        int? index = null;
                        if (ScalarBool(part, "_array"))
                        {
                            if (!int.TryParse(ScalarString(part, "_index"), out var parsed) || parsed < 0)
                                throw new InvalidOperationException($"绑定数组索引无效：{name}");
                            index = parsed;
                        }
                        path.Add(new OutputPathPart(ScalarString(part, "_name"), index));
                    }
                if (string.IsNullOrEmpty(uuid) || path.Count == 0)
                    throw new InvalidOperationException($"绑定目标无效：{name}");
                bag.Bindings[name] = (uuid, path[0].Name);
                bag.BindingPaths[name] = path;
            }
            else
            {
                WalkBind(m, bag, name + ".");
            }
        }
    }

    private static bool ScalarBool(YamlMappingNode node, string key)
    {
        var v = Child(node, key) as YamlScalarNode;
        return v != null && bool.TryParse(v.Value, out var b) && b;
    }

    private static string ScalarString(YamlMappingNode node, string key)
        => (Child(node, key) as YamlScalarNode)?.Value;

    /// <summary>若该参数绑定了某个算子的输出（或全局变量），取出该对象。</summary>
    public object Bound(string key)
    {
        if (Context == null) return null;
        if (Bindings.TryGetValue(key, out var b))
        {
            if (!Context.OpOutputs.ContainsKey(b.Uuid))
            {
                var hint = b.Var == "Saved File" ? "未取得本次文件路径，请检查归档或写文件步骤是否启用并执行成功。" : "";
                throw new InvalidOperationException($"{hint}绑定源算子未产生输出：{key} <- {b.Uuid}.{b.Var}");
            }
            var value = BindingPaths.TryGetValue(key, out var path)
                ? Context.GetBoundOutput(b.Uuid, path) : Context.GetBoundOutput(b.Uuid, b.Var);
            return value;
        }
        if (Globals.TryGetValue(key, out var gname))
        {
            if (!Context.TryGetVariable(gname, out var value)) throw new InvalidOperationException($"全局绑定输入不存在：{key} <- {gname}");
            if (!GlobalIndices.TryGetValue(key, out var index)) return value;
            if (value is not System.Collections.IList array || index >= array.Count)
                throw new InvalidOperationException($"全局绑定数组索引越界：{key} <- {gname}[{index}]");
            return array[index];
        }
        return null;
    }

    /// <summary>取输入值：依次尝试 参数名 / name.Value / name.Content / 全局变量。</summary>
    public object Input(string name)
    {
        if (Bindings.Count != 0 || Globals.Count != 0)
            foreach (var key in new[] { name, name + ".Value", name + ".Content" })
            {
                if (Bindings.ContainsKey(key) || Globals.ContainsKey(key)) return Bound(key);
            }
        if (Context != null && Context.Globals.TryGet(name, out var global)) return global;
        var raw = Raw(name);
        if (raw is IReadOnlyDictionary<string, object> group)
        {
            if (group.TryGetValue("Value", out var value)) return value;
            if (group.TryGetValue("Content", out var content)) return content;
        }
        return raw;
    }

    /// <summary>将行名按 YAML 原文读取，避免数字或布尔形式的名称被转换。</summary>
    internal List<string> LiteralNames(string key) =>
        Child(_configuredValues, key) is YamlSequenceNode names
            ? names.Children.OfType<YamlScalarNode>().Select(n => n.Value ?? "").ToList()
            : StringList(key);

    /// <summary>读取字符串数组参数（如 _input_list）。</summary>
    public List<string> StringList(string key)
    {
        var r = new List<string>();
        if (Raw(key) is List<object> list)
            foreach (var o in list)
                if (o != null) r.Add(o.ToString());
        return r;
    }

    private static object Convert(YamlNode node)
    {
        switch (node)
        {
            case YamlScalarNode s:
                var v = s.Value ?? "";
                if (bool.TryParse(v, out var b)) return b;
                if (long.TryParse(v, out var l)) return l;
                if (double.TryParse(v, System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out var d)) return d;
                return v;
            case YamlMappingNode m:
                var dict = new Dictionary<string, object>(System.StringComparer.OrdinalIgnoreCase);
                foreach (var kv in m.Children) dict[kv.Key.ToString()] = Convert(kv.Value);
                return dict;
            case YamlSequenceNode seq:
                var list = new List<object>();
                foreach (var c in seq.Children) list.Add(Convert(c));
                return list;
            default:
                return null;
        }
    }

    private static YamlNode Child(YamlMappingNode node, string key)
    {
        if (node == null) return null;
        foreach (var kv in node.Children)
            if (kv.Key.ToString() == key) return kv.Value;
        return null;
    }

    public bool Has(string key) => _values.ContainsKey(key) || Bindings.ContainsKey(key) || Globals.ContainsKey(key);

    // Read row configuration without resolving a value binding that may have failed this cycle.
    internal IReadOnlyDictionary<string, object> ConfiguredGroup(string key) =>
        _values.GetValueOrDefault(key) as IReadOnlyDictionary<string, object>;

    /// <summary>只读取当前表单列。文本列保留 YAML 原文（例如 00123），绑定值保留上游类型。</summary>
    internal object GroupMember(string group, string member, bool preserveText = false)
    {
        if (Bindings.ContainsKey(group) || Globals.ContainsKey(group))
            return (Bound(group) as IReadOnlyDictionary<string, object>)?.GetValueOrDefault(member);

        string key = group + "." + member;
        if (Bindings.ContainsKey(key) || Globals.ContainsKey(key)) return Bound(key);
        if (preserveText && _configuredValues != null && Child(_configuredValues, group) is YamlMappingNode row)
        {
            var cell = Child(row, member);
            if (cell is YamlScalarNode scalar) return scalar.Value ?? "";
            if (cell is YamlSequenceNode sequence)
                return sequence.Children.Select(item => item is YamlScalarNode text ? text.Value ?? ""
                    : throw new ArgumentException($"文本列表 {key} 的每一项都必须是标量")).ToArray();
        }
        return ResolveValue(key, ConfiguredGroup(group)?.GetValueOrDefault(member));
    }

    public object Raw(string key) => ResolveValue(key, _values.TryGetValue(key, out var value) ? value : null);

    private object ResolveValue(string path, object fallback)
    {
        // Literal parameters are read many times per operator; skip the binding scan entirely.
        if (Bindings.Count == 0 && Globals.Count == 0) return fallback;
        if (Bindings.ContainsKey(path) || Globals.ContainsKey(path)) return Bound(path);
        if (!HasBindingBelow(Bindings.Keys, path) && !HasBindingBelow(Globals.Keys, path)) return fallback;
        if (fallback is IReadOnlyDictionary<string, object> group)
            return group.ToDictionary(kv => kv.Key, kv => ResolveValue(path + "." + kv.Key, kv.Value), StringComparer.OrdinalIgnoreCase);
        if (fallback is List<object> list)
            return list.Select((value, index) => ResolveValue(path + "." + index, value)).ToList();
        return fallback;
    }

    /// <summary>Whether any key is nested below <paramref name="path"/> (starts with "path."),
    /// compared without case and without building the prefix string.</summary>
    private static bool HasBindingBelow(Dictionary<string, string>.KeyCollection keys, string path)
    {
        foreach (var key in keys)
            if (IsBelow(key, path)) return true;
        return false;
    }

    private static bool HasBindingBelow(Dictionary<string, (string Uuid, string Var)>.KeyCollection keys, string path)
    {
        foreach (var key in keys)
            if (IsBelow(key, path)) return true;
        return false;
    }

    private static bool IsBelow(string key, string path) =>
        key.Length > path.Length && key[path.Length] == '.' && key.AsSpan(0, path.Length).Equals(path, StringComparison.OrdinalIgnoreCase);

    /// <summary>保留文本参数 YAML 标量的原始内容，例如带前导零的条码。</summary>
    internal string TextValue(string key)
    {
        if (!Bindings.ContainsKey(key) && !Globals.ContainsKey(key) && Child(_configuredValues, key) is YamlScalarNode scalar)
            return scalar.Value ?? "";
        return Raw(key)?.ToString() ?? "";
    }

    public string Str(string key, string def = "")
        => Raw(key)?.ToString() ?? def;

    public int Int(string key, int def = 0)
        => Raw(key) is {} v && int.TryParse(v.ToString(), out var i) ? i : def;

    public double Dbl(string key, double def = 0)
        => Raw(key) is {} v &&
           double.TryParse(v.ToString(), System.Globalization.NumberStyles.Any,
               System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : def;

    public bool Bool(string key, bool def = false)
        => Raw(key) is {} v && bool.TryParse(v.ToString(), out var b) ? b : def;

    public IReadOnlyDictionary<string, object> Group(string key)
        => Raw(key) as IReadOnlyDictionary<string, object>;

    public double GroupDbl(string group, string key, double def = 0)
    {
        var g = Group(group);
        if (g == null || !g.TryGetValue(key, out var v) || v == null) return def;
        return double.TryParse(v.ToString(), System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : def;
    }
}

/// <summary>运行上下文。</summary>
public class OpContext
{
    internal string OperationSummary { get; set; }
    internal bool DetectionMiss { get; set; }
    internal bool NoDetection()
    {
        DetectionMiss = true;
        return false;
    }
    internal IReadOnlyList<string> CheckFailures { get; set; } = [];
    public IReadOnlyList<AiVisionStudio.Services.DeviceProfile> Devices { get; set; } = Array.Empty<AiVisionStudio.Services.DeviceProfile>();
    // 并行子程序在启动前会接收父级设备会话，无需为每一件再分配一套空的设备表。
    private AiVisionStudio.Services.DeviceRuntime _deviceRuntime;
    public AiVisionStudio.Services.DeviceRuntime DeviceRuntime
    {
        get => LazyInitializer.EnsureInitialized(ref _deviceRuntime);
        internal set => _deviceRuntime = value;
    }
    internal AiVisionStudio.Services.InspectionCycle Inspection { get; set; }
    internal AiVisionStudio.Services.ReplayInspection Replay { get; set; }
    internal AiVisionStudio.Services.ShotTiming Shot { get; set; }
    internal DateTimeOffset FrameStartedAt { get; set; } = DateTimeOffset.Now;
    public ImagePool Images { get; } = new();
    /// <summary>点云池（3D 算子用，编号与图像独立）。</summary>
    public CloudPool Clouds { get; } = new();
    public void SetImage(int index,OpenCvSharp.Mat image)
    {Images.Set(index,image);Clouds.Remove(index);Profiles.Remove(index);}
    internal AiVisionStudio.Services.ExecutionOutputImages OutputImageOwner =>
        GetOrCreateResource("execution-output-images", () => new AiVisionStudio.Services.ExecutionOutputImages());

    /// <summary>保留当前帧的 OpenCV 像素引用，使下游绑定在显示窗口被替换后仍能读取生产者的图像。</summary>
    internal void PublishImageOutput(Mat image)
    {
        var view = new Mat(image, new Rect(0, 0, image.Width, image.Height));
        OutputImageOwner.Replace("operator-image:" + OperationUuid, [view], Images.All.Values);
        Vars.Set("Image", view);
    }

    internal void ClearCaptureSlot(int index)
    {
        Images.Remove(index);
        Clouds.Remove(index);
        Profiles.Remove(index);
        InputSourceLabels.Remove(index);
    }
    public Dictionary<int, ProfileData> Profiles { get; } = new();
    public VarPool Vars { get; set; } = new();
    /// <summary>工程级全局变量（programs.variables）。</summary>
    public VarPool Globals { get; set; } = new(caseSensitive: true);

    /// <summary>Lua DrawText3D 写入的叠加文本（跨算子保留）。</summary>
    public List<string> DrawTexts { get; } = new();

    /// <summary>DrawText3D 的完整标注（位置/字号/颜色），供 3D 视图渲染。</summary>
    public List<Text3D> Texts { get; } = new();

    /// <summary>3D 区域包围盒，供 3D 视图画线框。</summary>
    public List<Box3> Boxes { get; } = new();
    /// <summary>Lossless native typed overlay records, including shapes without a local renderer yet.</summary>
    public List<NativeOverlay3D> NativeOverlays { get; } = new();
    public Dictionary<string, VarPool> OpOutputs { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Lazy<Dictionary<string,string>> NamedOutputSources { get; set; }
    internal string FindOutputSource(string name) => NamedOutputSources?.Value.GetValueOrDefault(name);
    public Dictionary<int,string> InputSourceLabels { get; } = new();
    public bool TryGetVariable(string name,out object value)
    {
        if(Globals.TryGet(name,out value))return true;
        // Tool names can contain dots. Try the longest name with a published output first.
        for (int dot = name.LastIndexOf('.'); dot >= 0; dot = name.AsSpan(0, dot).LastIndexOf('.'))
        {
            var uuid = FindOutputSource(name[..dot]);
            if (uuid == null || !OpOutputs.TryGetValue(uuid, out var output)) continue;
            var path = name[(dot + 1)..];
            if(output.TryGet(path,out value))return true;
            value=OutputBindingResolver.Resolve(output,path.Split('.').Select(s=>new OutputPathPart(s)).ToArray());return true;
        }
        value=null;return false;
    }
    public string ProjectDir { get; set; } = "";
    internal string OperationUuid { get; set; } = "";
    internal int OperationVersion { get; set; } = 0;
    internal Dictionary<string,string> InputFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Impl.SealInferenceSession SealInference { get; set; }
    internal void DisposeInference() { SealInference?.Dispose(); SealInference=null; }
    private readonly object _resourceGate=new();
    private readonly Dictionary<string,IDisposable> _resources=new(StringComparer.Ordinal);
    private OpContext _modelResourceOwner;
    internal OpContext ParallelRoot => _modelResourceOwner;
    private string _modelResourceScope;

    internal void UseParallelModelScope(OpContext parent, string callId, int targetIndex)
    {
        _modelResourceOwner = parent._modelResourceOwner ?? parent;
        _modelResourceScope = $"{parent._modelResourceScope}{callId}/Target{targetIndex}/";
    }

    // Keep reusable resources with the root engine, isolated by the full parallel call path.
    internal T GetOrCreateModelResource<T>(string key, Func<T> factory) where T : class, IDisposable
        => GetOrCreateScopedResource(key, factory);

    internal T GetOrCreateScopedResource<T>(string key, Func<T> factory) where T : class, IDisposable
        => _modelResourceOwner == null ? GetOrCreateResource(key, factory)
            : _modelResourceOwner.GetOrCreateResource("parallel-model/" + _modelResourceScope + key, factory);

    internal T GetOrCreateResource<T>(string key,Func<T> factory) where T:class,IDisposable
    {
        lock(_resourceGate)
        {
            if(_resources.TryGetValue(key,out var resource))return resource as T??throw new InvalidOperationException("运行资源类型冲突："+key);
            var created=factory()??throw new InvalidOperationException("无法创建运行资源："+key);
            _resources.Add(key,created);return created;
        }
    }
    internal void DisposeResources()
    {
        lock(_resourceGate)
        {
            foreach(var resource in _resources.Values)
                try{resource.Dispose();}catch(Exception error){Log("释放运行资源失败："+error.Message,true);}
            _resources.Clear();DisposeInference();
        }
    }
    /// <summary>Optional write boundary for verification against copied projects.</summary>
    public string WriteRoot { get; set; }
    /// <summary>当前工程的 recipe 文件（json，供 Lua GetRecipeSet 使用）。</summary>
    public string RecipePath { get; set; } = "";
    public Dictionary<string, string> Recipes { get; } = new(StringComparer.Ordinal);
    public Action<string, bool> Log { get; set; } = (_, _) => { };
    public System.Threading.CancellationToken CancellationToken { get; set; }

    /// <summary>取某个算子的输出变量。</summary>
    public object GetBoundOutput(string uuid, string varName)
    {
        if (string.IsNullOrEmpty(uuid) || !OpOutputs.TryGetValue(uuid, out var pool)) return null;
        return pool.TryGet(varName, out var value) ? value : throw new InvalidOperationException($"绑定输出不存在：{varName}");
    }

    public object GetBoundOutput(string uuid, IReadOnlyList<OutputPathPart> path)
    {
        if (string.IsNullOrEmpty(uuid) || !OpOutputs.TryGetValue(uuid, out var pool)) return null;
        return OutputBindingResolver.Resolve(pool, path);
    }

    /// <summary>所有算子的输出合并（全局变量面板用）。</summary>
    public IEnumerable<KeyValuePair<string, object>> AllVars()
    {
        foreach (var pool in OpOutputs.Values)
            foreach (var kv in pool.All)
                yield return kv;
    }

    public string ResolvePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(ProjectDir, path));
    }
    /// <summary>
    /// 目录校验
    /// </summary>
    /// <param name="path"></param>
    /// <returns></returns>
    /// <exception cref="IOException"></exception>
    public string ResolveOutputPath(string path)
    {
        var resolved = ResolvePath(path);
        if (resolved == null || string.IsNullOrEmpty(WriteRoot)) return resolved;
        var full = Path.GetFullPath(resolved);
        var boundary = Path.GetFullPath(WriteRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!full.StartsWith(boundary, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"输出路径超出验证目录：{full}");
        return full;
    }
}

/// <summary>算子输出接口。</summary>
public interface IOperator
{
    string Driver { get; }
    bool Run(OpContext ctx, ParamBag p);
}

/// <summary>A completed inspection may judge a part NG and still publish its complete measurement report.</summary>
public interface IInspectionOperator : IOperator { }

// ---------------- 几何对象（算子间传递用） ----------------

/// <summary>线段输出（对应原版变量 Segment）。</summary>
public class SegmentObj
{
    public double X1 { get; set; }
    public double Y1 { get; set; }
    public double X2 { get; set; }
    public double Y2 { get; set; }
    public double Angle => Math.Atan2(Y2 - Y1, X2 - X1) * 180 / Math.PI;
    public double Length => Math.Sqrt((X2 - X1) * (X2 - X1) + (Y2 - Y1) * (Y2 - Y1));
    public override string ToString() => $"({X1:0.00},{Y1:0.00})-({X2:0.00},{Y2:0.00})";
}

/// <summary>圆输出（对应原版变量 Circle）。</summary>
public class CircleObj
{
    public double CenterX { get; set; }
    public double CenterY { get; set; }
    public double Radius { get; set; }
    public override string ToString() => $"C({CenterX:0.00},{CenterY:0.00}) R={Radius:0.00}";
}

/// <summary>点输出（对应原版变量 Point）。</summary>
public class PointObj
{
    public double X { get; set; }
    public double Y { get; set; }
    public override string ToString() => $"({X:0.00},{Y:0.00})";
}

/// <summary>3D 场景里的文字标注。</summary>
public sealed class Text3D
{
    public string Owner = "";
    public double X, Y, Z, Size;
    public bool SizeIsPixels;
    public string Text = "";
    public string Color = "green";
    /// <summary>Target IM slot; -1 preserves legacy annotations shared by all slots.</summary>
    public int ViewIndex = -1;
}

/// <summary>3D 包围盒（区域 / 斑点）。</summary>
public sealed class Box3
{
    public double X1, Y1, Z1, X2, Y2, Z2;
    public string Color = "yellow";
    public int ViewIndex = -1;
    public string Label = "";
    /// <summary>Face opacity, 0 for a wireframe. Detection results may request translucent faces.</summary>
    public double FillOpacity;
}

/// <summary>The original renderer's decoded fields, retained alongside rendered boxes/text.</summary>
public sealed class NativeOverlay3D
{
    public string Type { get; set; } = "";
    public int ViewIndex { get; set; } = -1;
    public Dictionary<string, object> Values { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public PointCloud Cloud { get; set; }
}


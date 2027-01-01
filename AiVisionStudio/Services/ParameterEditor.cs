using System.Collections;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using SealInspection.DeepLearning;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public partial class MainViewModel
{
    public ObservableCollection<ParameterGroup> ParameterGroups { get; } = new();
    public ObservableCollection<VarRow> SelectedOutputs { get; } = new();
    private bool _selectedOutputsPending;
    public bool HasParameterErrors => _invalidParameters.Count > 0 || _nodeDrafts.Count > 0;
    private readonly Dictionary<(string Operation, string Path), (string Value, string Error)> _nodeDrafts = new();
    internal static bool IsDeepLearningInspection(string driver) => driver is "ONNX Segmentation" or "HALCON DL Inference";

    public string ToolTitle
    {
        get
        {
            if (SelectedOperation is not { } op) return "工具参数";
            var label = DriverCatalog.Translate(op.Driver);
            var name = string.IsNullOrWhiteSpace(op.Name) || op.Name == label || op.Name == op.Driver
                ? label : $"{op.Name}  ·  {label}";
            return $"第 {op.Index + 1} 步  ·  {name}";
        }
    }

    // TestThrough starts at step one. Even an intermediate test can release the camera
    // handshake before the final summary. Block this path, including direct VM callers.
    internal bool IsMultiShotProject => Operations.Any(op => op.Driver == MultiShotSession.Trigger) ||
        Programs.Any(p => p.Operations.Any(op => op.Driver == MultiShotSession.Trigger));
    internal const string MultiShotTestNotice = "多拍联机流程已禁用参数测试，避免触发采集和 PLC 应答。请使用离线工程调试。";
    /// <summary>Switch between the legacy editors and the parameter layout of the selected operation mode.</summary>
    public string ToolWindowKind => SelectedOperation?.Driver switch
    {
        "Value Setting" when Params.FirstOrDefault(p => p.Name == "Mode")?.Value == "Publish bindings" => "list_horizontal",
        "3D Display Data" when Params.FirstOrDefault(p => p.Name == "Display Mode")?.Value == "Dimension" => "image",
        _ => DriverCatalog.Get(SelectedOperation?.Driver)?.Window ?? "image"
    };
    private string _lastParameterWindowKind;
    public bool Is3DTool => DriverCatalog.Get(SelectedOperation?.Driver)?.Is3D == true
        || (SelectedOperation?.Driver?.Contains("PointCloud", StringComparison.OrdinalIgnoreCase) ?? false);
    public string SelectedResult => _selectedOutputsPending ? "等待输出" : ResultFor(SelectedOperation, SelectedOutputs.Count > 0);

    private string ResultFor(Operation op, bool hasOutputs) => op?.Enabled == false ? "已禁用"
        : InspectionState(op) ?? (op?.State switch
    {
        OpState.Ok => "OK",
        OpState.Fail when op.Driver == "HALCON DL Inference" => "推理失败",
        OpState.Fail => "NG",
        OpState.Running => "运行中",
        OpState.Disabled => "已禁用",
        OpState.None when hasOutputs => "上次输出",
        _ => "未测试"
    });
    private string InspectionState(Operation op)
    {
        if (op?.State is not (OpState.Ok or OpState.Fail) || !LastOpOutputs.TryGetValue(op.Uuid, out var report) || report.Get("InspectionCompleted") is not true)
            return null;
        var state = (IsDeepLearningInspection(op.Driver) ? report.Get("State") : null) ?? report.Get("Seal.State") ?? report.Get("Weld3D.State") ?? report.Get("Weld.State");
        return state?.ToString() == "REVIEW" ? "REVIEW · 待复核" : state?.ToString();
    }

    /// <summary>根据算子定义和已保存 YAML 构建编辑树，保留绑定、数组路径及分组依赖。</summary>
    private void RebuildParameterTree(bool notifyTool = true)
    {
        ParameterGroups.Clear();
        if (notifyTool && !_geometryParameterReload)
        {
            OnPropertyChanged(nameof(ToolTitle));
            OnPropertyChanged(nameof(ToolWindowKind));
            OnPropertyChanged(nameof(Is3DTool));
        }
        OnPropertyChanged(nameof(SelectedResult));
        if (SelectedOperation == null)
            return;
        var schema = DriverCatalog.Get(SelectedOperation.Driver);
        var listMembers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var list in schema?.Params.Where(p => p.Type == "list") ?? [])
            if (Params.FirstOrDefault(p => p.Name == list.Name) is { } item && ReadItem(item) is YamlSequenceNode sequence)
                foreach (var member in sequence.Children.OfType<YamlScalarNode>())
                    listMembers.Add(member.Value);
        foreach (var (field, title) in new[] { ("input", "输入参数"), ("basic", "计算参数"), ("render", "结果显示") })
        {
            var group = new ParameterGroup { Title = title, Field = field };
            foreach (var item in Params)
            {
                if (listMembers.Contains(item.Name))
                    continue;
                var spec = schema?.Params.FirstOrDefault(p => p.Name == item.Name);
                if (ImageFrameMeanOp.HasFrameInputs(schema?.Driver) && spec == null && item.Name.StartsWith("IM In", StringComparison.Ordinal))
                    spec = new ParamSpec { Name = item.Name, DisplayName = "输入图像 " + item.Name[5..], Field = "input", Type = "im" };
                if (schema?.Driver == "Parallel Call" && ParallelCallSettings.IsTarget(item.Name))
                {
                    // The original visibility rules enumerate only counts up to eight.
                    var template = schema.Params.First(p => p.Name == "Target1");
                    spec = new ParamSpec { Name = item.Name, DisplayName = "目标程序 " + item.Name[6..],
                        Type = "group", Children = template.Children };
                }
                var actualField = spec?.Field ?? (item.Name.StartsWith("IM ", StringComparison.Ordinal) ? "input" : "basic");
                if (actualField is not ("input" or "basic" or "advance" or "render"))
                    actualField = "basic";
                if (actualField != field && !(field == "basic" && actualField == "advance"))
                    continue;
                var destination = actualField == "advance" ? group.AdvancedItems : group.Items;
                destination.Add(BuildParameterNode(item.Name, [item.Name], ReadItem(item), spec, null));
            }
            if (schema?.Driver == ImageFrameMeanOp.DriverName && field == "basic")
                GroupFrameMeanParameters(group);
            if (group.Items.Count > 0 || group.AdvancedItems.Count > 0)
                ParameterGroups.Add(group);
        }
        SynchronizeParameterTree();
        RefreshScriptEditor();
    }

    private void ResetFrameResult()
    {
        var op=SelectedOperation;
        op.State=op.Enabled ? OpState.None : OpState.Disabled;
        op.ErrorMessage=null;
        op.ElapsedMs=0;
        _engine.Context.OpOutputs.Remove(op.Uuid);
        _nativeRawOutputs.Remove(op.Uuid);
        RefreshSelectedOutputs();
    }

    private static void GroupFrameMeanParameters(ParameterGroup group)
    {
        var nodes = group.Items.ToDictionary(node => node.Name);
        foreach (var node in group.Items)
        {
            if (node.Specification?.Depends is not { ValueKind: JsonValueKind.Object } rules) continue;
            // A mode or nested switch also depends on its outer switch. Pick the most specific control.
            var parent = rules.EnumerateObject()
                .Select(rule => nodes.GetValueOrDefault(rule.Name))
                .Where(control => control != null)
                .MaxBy(control => control.Specification?.Depends is { ValueKind: JsonValueKind.Object } outer
                    ? outer.EnumerateObject().Count() : 0);
            if (parent == null) continue;
            (parent.DisplayChildren ??= []).Add(node);
            node.IsDisplayChild = true;
        }
    }

    // Device discovery can initialize the GPU driver. Share a background query between rebuilt editors.
    private Task<OptionItem[]> _halconDeviceOptions;

    private Task<OptionItem[]> QueryHalconDevices()
    {
        if (_halconDeviceOptions == null || _halconDeviceOptions.IsFaulted)
            _halconDeviceOptions = Task.Run(() =>
            {
                var devices = HalconDlRuntime.GetDevices();
                var options = new List<OptionItem>();
                var firstRt = devices.FirstOrDefault(d => d.Interface.Equals("tensorrt", StringComparison.OrdinalIgnoreCase));
                options.Add(new OptionItem
                {
                    Value = "tensorrt",
                    Label = firstRt == null ? "TensorRT（本机无可用设备）" : firstRt.Label + "（自动）"
                });
                options.AddRange(devices.Select(device => new OptionItem { Value = device.Key, Label = device.Label }));
                return options.ToArray();
            });
        return _halconDeviceOptions;
    }

    private static YamlNode ReadItem(ParamItem item)
    {
        if (!item.IsComplex)
            return new YamlScalarNode(item.Value);
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(item.Value));
            return stream.Documents[0].RootNode;
        }
        catch { return new YamlMappingNode(); }
    }

    /// <summary>递归创建一个带提交回调的参数节点；路径用于精确写回原配方位置。</summary>
    private ParameterNode BuildParameterNode(string name, string[] path, YamlNode value, ParamSpec spec, ParameterNode parent)
    {
        var deviceSelector = parent == null &&
            (name == "Device" && SelectedOperation.Driver is "ES Device Acquire" or "ES Device Exchange" or "ES Sszn Parameter" or MultiShotSession.Trigger
             || SelectedOperation.Driver == SerialLightOp.DriverName && name is "Device" or "Camera");
        var ssznEditor = parent == null && SelectedOperation.Driver == "ES Sszn Parameter";
        if (ssznEditor && name == "Value")
            spec = SsznValueSpec(spec);
        var kind = spec?.Type ?? (value is YamlMappingNode ? "group" : value is YamlSequenceNode ? "array" : GuessKind(name, (value as YamlScalarNode)?.Value ?? ""));
        if (deviceSelector || ssznEditor && name == "Parameter")
            kind = "enum";
        if (kind == "select")
            kind = "string";
        var driver = SelectedOperation.Driver;
        bool targetSelector = (driver, name) is ("Call" or "Jump", "Target") or ("Parallel Call", "Program") or ("SwitchRecipe", "Recipe");
        if (targetSelector) kind = "enum";
        var node = new ParameterNode
        {
            OperationId = SelectedOperation.Uuid,
            DiscoverOptions = driver == "HALCON DL Inference" && name == "Inference Device" ? QueryHalconDevices : null,
            AvailableTargets = targetSelector ? () => TargetChoices(driver) : null,
            AllowTypedTarget = driver == "Jump" && name == "Target",
            IsParallelCount = driver == "Parallel Call" && name == "Target Count",
            Name = name,
            Path = path,
            Parent = parent,
            Kind = kind,
            DisplayName = string.IsNullOrEmpty(spec?.DisplayName) ? DriverCatalog.Translate(name, SelectedOperation.Driver) : spec.DisplayName,
            Specification = spec,
            ResetCaptureField = driver == "ES Device Acquire" && spec?.Field is "basic" or "advance" ? ResetCaptureParameter : null,
            ToolTip = name == "IM Out" && DriverCatalog.Get(driver)?.HasOverlayOutput == true
                ? "跟随输入时在原图上显示标注。另选 IM 会替换该层底图，标注不改变图像像素。"
                : name == "BurstIntervalMs" && driver == "Capture"
                    ? "软触发 FrameBurstStart 一次触发整组，帧间等待请设为 0。FrameStart 每帧触发一次，可设置等待时间。"
                : driver == "ES Device Acquire" && name == "AcquisitionMode" ? "跟随设备使用相机的队列开关。指定队列取图需要硬触发 FrameStart。单次、单步仍直接取图。"
                : driver == "ES Device Acquire" ? CaptureHelp(name)
                : driver == "ES Device Exchange" && name == "Poll Delay Ms" ? "回零复位模式下，连续运行每轮结束到下次读取前的等待时间。实际间隔还包括检测、存图和通信耗时。调小前请确认 PLC 的轮询负载。"
                : driver == "ES Device Exchange" && name == "Verify Trigger Before Reply" ? "仅适用于 PLC 持续保持触发值且通过 ModbusWriteRegister 回传的流程。写前复读触发地址，值不同则拒绝本次写入。无法识别两次读取间的回零再触发，不保护原始报文、写单寄存器或线圈。"
                : driver == "ES Device Exchange" && name == "Pause On Fault" ? "连续检测中工具执行失败时报警并等待人工确认。恢复后仍须读到触发回零，不重发本件。正常 NG 不暂停。"
                : driver == "ES Device Exchange" && name == "Inspection Timeout Ms" ? "从接收有效触发到发出结果写请求，包含复核。超过时限会请求停止本件，禁止迟发。已发出的写请求仍按设备超时等待回执。0 表示关闭。"
                : driver == "ES Device Exchange" && name == "Product Trace" ? "有效触发后从同一设备和站号读取编码。并行支路共用本件编码，生产存图按编码、模式和判定命名。每件生成一份追溯日志。"
                : driver == "ES Device Exchange" && name == "Product Code Address" ? "请按运控约定填写 0–65535 的零起始地址。-1 表示未配置。"
                : driver == "ES Device Exchange" && name == "Product Code Bytes" ? "每个寄存器容纳两个字节。去掉末尾空格、回车、换行和零填充后核对字节数，0 表示接受任意非空长度。"
                : driver == "ES Device Exchange" && name == "Verify Product Code" ? "通过 Modbus 写寄存器回传前，再读一次本件编码。读数变化或无效时禁止本次写入。需运控在本件结束前保持编码不变。"
                : driver == "ES Device Exchange" && name == "Product Trace Directory" ? "相对路径以工程所在目录为基准。每件一份文件，按日期分目录，结果含图片路径和寄存器写入确认状态。日志保留时间由现场安排。"
                : driver == "Production Archive" && name == "Direct Directory" ? "本控件直接写入所选目录，跳过日期、班次、模式和判定子目录。文件名模板仍生效。保留策略仅处理此目录中带直接归档标记的图片。"
                : driver == "Production Archive" && name == "Use Shared Capacity" ? "在“设置 → 系统参数 → 生产存图”统一调整上限。相同目录和布局的存图工具应使用同一种保留方式和同一个上限。"
                : driver == "Production Archive" && name == "Max Size GB" ? "同一归档目录、同一布局的 2D 和 3D 图片合计容量。超过上限会按拍摄时间优先清理最早的归档图。"
                : driver == "Production Archive" && name == "State Source" ? "选择本控件的判定参数后，可分别设置 OK 和 NG 的存图比例。无判定时使用统一的存图比例。"
                : driver == "Production Archive" && name is ("Save Scale" or "OK Save Scale" or "NG Save Scale") ? "原图表示保留所选图像的原尺寸，渲染图仍带标注。1/2、1/4、1/8 同时缩小宽和高。选择缩略图时只保存缩小后的文件，不影响检测。"
                : driver is ("SaveImage" or "Save Render Image") && name == "Save Scale" ? "原图保留原尺寸。1/2、1/4、1/8 同时缩小宽和高，像素量分别为原来的 1/4、1/16、1/64。仅影响保存的文件。"
                : driver == "Parallel Call" && name == "Independent Queues" ? "连续运行时各分支分别取图、检测，不等待其他相机。主程序只放本调用，每个子程序以独立的硬触发队列取图开始。各分支输出只供分站查看，不做整件合并。"
                : driver == "Basic Line Find" && name == "Board Side" ? "深色背景上只放一块完整白色矩形板。按画面方位选择一边，自动定位并拟合外轮廓，关闭后恢复手动画卡尺。"
                : driver == "ONNX Segmentation" && name == "Min Confidence" ? "范围 0.00 到 1.00。默认 0.50，每次加减 0.01。留空恢复默认值。"
                : driver == "ONNX Segmentation" && name == "Config File" ? "选择含 Labels 的 JSON 配置。留空时读取 ONNX 模型同目录下的同名 JSON。"
                : driver == "ONNX Segmentation" && name == "Defect Class IDs" ? "按下方模型类别填写，例如 1,3。中英文逗号均可，0 为背景。仅命中所选类别才判 NG，留空仅推理。"
                : BoxSearch.Supports(driver) ? FindHint(name)
                : driver is DistancePair.Circles or DistancePair.Lines ? name switch
                {
                    "Circle1 Input" or "Circle2 Input" => "点击链条绑定上游的圆，或点击右侧“直接查找”后在圆边单击。也可展开手动设置。",
                    "Line1 Input" or "Line2 Input" => "点击链条绑定上游的线段，或点击右侧“直接查找”后在直边单击。也可展开手动设置。",
                    "Find 1" or "Find 2" => "开启后，运行时在所选位置重新找边，未找到则不输出距离。关闭后使用设定坐标。绑定输入优先。",
                    DistancePair.Mode => "线段最短距离考虑端点，相交时为零。中点到基准线为线 2 中点到线 1 延长线的垂距。",
                    DistancePair.Range => "以原图像素为单位，沿所选边缘法线向两侧查找。0 自动选择。相邻边较近时可适当缩小。",
                    DistancePair.Contrast => "边缘两侧所需最小灰度差。减小可查找较弱的边，增大可抑制背景噪声。",
                    _ => null
                }
                : driver == "2D Calib Trans" ? name switch
                {
                    "Record Height" => "一个高度采一组原图，导出一份单层文件。点击顶部“多高度标定”可直接拍摄或合并已有单层文件。",
                    "Board Thickness" => "从板底面到圆点图案面的有效厚度。图案在底面时填 0，背胶、基板等按实际高度计一次。",
                    "Board Lift" => "相对固定基准面的垫块总高度。图案面高度 = 底面垫高 + 有效厚度。",
                    "Effective Distance" => "点顶部“反算有效物距”，用原位和垫高两张原图估算。只用于原位图案面，改变高度、相机或焦距后需清零或重算。正值随单层文件导出。",
                    "Full Field" => "固定相机和测量高度。小板可用顶部引导拍摄，大板可选择单张分区拟合。",
                    "Single Board" => "适用于等间距对称圆点阵列，至少 5 行 5 列，圆心需覆盖画面九区。适合固定平面的尺寸补偿，另拍独立样本复核。",
                    "Field Directory" => "每个相机单独建文件夹。只放同一标定板的原图，不混放其他图片。按阵列中心检查九个位置，逐区留出验证。",
                    "File" => "使用对称圆点板原图。留空用输入图层，另选照片时可指定其他输出图层查看圆心。标定板与工件测量面应等高、平行于成像面。",
                    "Export File" => "选择 .escal 保存位置后点一键标定。留空仅预览。每次运行都会重新标定，生成后生产流程只需保留应用控件。",
                    "Columns" or "Rows" => "按圆心数量填写。C25-1.25 每行、每列均为 7 个点，共 49 点。",
                    "Spacing mm" => "相邻圆心的实际距离。C25-1.25 为 2.5 mm，首尾 6 个间隔合计 15 mm。",
                    "Diameter mm" => "单个圆点的直径，用于在原图定位亚像素边缘。C25-1.25 填 1.25 mm。",
                    "Light Dots" => "白底黑点保持关闭。黑底白点打开。",
                    "Max Error mm" => "0 仅报告误差。正值限制单图留点或多图分区验证最大误差，以及相邻圆心距最大误差。超出时不写文件。请另用标准件复核。",
                    _ => null
                } : driver == "2D Unit Conversion" ? name switch
                {
                    "Height Compensation" => "原图可选择多高度实拍或单层估算。校正图换算长度或面积时自动沿用生成该图时的高度。",
                    "Height Method" => "多高度实拍优先。单层方法假设被测面与标定面平行，只估算倍率，无法测出畸变随高度的变化。",
                    "Board Height" => "从基准面到圆点图案的总高度，含板厚与垫高，填 -1 使用文件记录。旧文件请填写实际数值。",
                    "Effective Distance" => "填 0 读取单层文件中保存的物距，正值优先。可点顶部“反算有效物距”。请勿使用镜头前端到台面的距离或焦距。远心镜头请用实拍层。",
                    "Scale Rate" => "被测面每升高 1 mm，毫米每像素的相对变化百分数。用两高度实测值计算 (上层比例/下层比例 - 1) × 100 / 高度差。比例减小填负数。",
                    "Product Height" => "产品底面至实际被测面的距离。验证圆点板时填图案面相对板底的高度。可绑定上游毫米值。",
                    "Product Lift" => "从标定同一基准面量到产品底面。已输入绝对高度时这里填 0。超出实拍高度范围会停止换算。",
                    "Field Action" => "选“直接换算长度”或“直接换算面积”，点链条绑定上游测量结果。原图按测量位置补偿，校正图自动沿用比例和高度。验证时输入圆点板的高度。",
                    "Check Limit" => "0 只显示误差。大于 0 时，任何相邻间距或整行整列跨度超过上限都标红并判为 NG。",
                    "Check CSV" => "可选。每次验证完成更新同名报告。复用标定照片只能自检，实际精度请用独立标准件验证。",
                    "Point1 Input" or "Point2 Input" => "使用原图像素坐标，可绑定上游点到点距离的原图端点。不要输入已校正的坐标。",
                    "Allow Extrapolation" => "默认关闭。超出已识别圆心凸包时拒绝测距，校正图该区域置黑。开启后会警告，外推区域须另外验证。",
                    "File" => "加载同一相机、镜头、工作距离及分辨率生成的 .escal 标定文件。换镜头、变焦或测量面改变后需重新标定。",
                    "Pixel Length" => "点链条选上游控件的距离、宽度、直径等结果，换算为 mm。全视野原图会使用该结果的测量位置，圆的直径和半径按等面积圆换算。",
                    "Pixel Area" => "点链条选择圆面积、椭圆面积或某个斑点的面积，换算为 mm²。全视野原图按区域边界补偿，单图比例或校正图也可输入像素面积。",
                    _ => null
                } : ssznEditor && name == "Value" ? CurrentSsznParameter()?.Description :
                driver == MultiShotSession.Trigger ? name switch
                {
                    "Device" => "仅用于首行。以设备寄存器地址为起点，连续读指令、工件号、拍位。下一步放置采集工具。",
                    "Reply Address" => "零起始地址，连续写入就绪、工件号、拍位、采集完成、单拍结果、完成数、总数、整件结果、异常码。",
                    "Allow Repeat" => "重拍会撤销同一拍位的旧判定，成功后再更新，不重复计数。",
                    _ => null
                } : driver == MultiShotSession.Policy ? "紧接查找圆、Blob 分析或形状匹配。仅未检出可记 NG，输入错误仍报警。复检使用同一张图。" :
                driver == MultiShotSession.Check ? "绑定本拍上游判定工具的布尔结果。不能直接用未绑定的常量代替检测。" :
                driver == SerialLightOp.DriverName ? name switch
                {
                    "Light Mode" => "定时亮灯会等到关灯后继续。联动取图在亮灯期间采集并发布图像，取图后关灯。",
                    "Device" => "串口亮度控制，控制器须允许调光，亮度 0 表示灭灯。锐视请使用 BRT、H=1，先设待机亮度为 0。",
                    "Camera" => "海康请选软触发并停用硬件频闪。联动取图已包含采集步骤。",
                    "Channel" => "按串口光源模板中的通道代码顺序选择，1 表示第一个通道。",
                    "DurationMs" or "SettleMs" => "从收到开灯应答开始计时。串口和系统调度存在延迟，单位为毫秒。",
                    _ => null
                } : null,
            IsGroup = value is YamlMappingNode or YamlSequenceNode,
            IsArray = value is YamlSequenceNode,
            IsExpanded = driver != "Parallel Call" && path.Length == 1
                && !(driver == "Basic Blob Detect" && spec?.IsAdvanced == true)
                && name is not ("Region" or BoxSearch.Region or "Shielding Area" or "Output settings" or "Sort Settings")
                && !(driver is DistancePair.Circles or DistancePair.Lines && (name.EndsWith(" Input") || name=="Result Judgement")),
            Commit = CommitParameterNode,
            CommitObject = CommitParameterObject
        };
        node.SetValueWithoutCommit(value is YamlScalarNode scalar ? scalar.Value ?? "" : "");
        var translateOptions = !(spec?.Raw is { } optionMetadata && optionMetadata.TryGetProperty("translate", out var translate) && translate.ValueKind == JsonValueKind.False);
        if (driver == ImageFrameMeanOp.DriverName && name == "Fusion")
        {
            foreach (var option in spec.Items)
            {
                if (option == "多曝光融合" && node.Value != option) continue;
                node.Options.Add(new OptionItem { Value = option, Label = option switch
                {
                    "加权平均" or "中值融合" => "高级 · " + option,
                    "多曝光融合" => "旧配方 · " + option,
                    _ => option
                } });
            }
        }
        else if (driver == "ES Device Acquire" && name == "TriggerSelector")
        {
            foreach (var option in spec?.Items ?? [])
                node.Options.Add(new OptionItem { Value = option, Label = DeviceProfile.TriggerSelectorLabels.GetValueOrDefault(option, option) });
        }
        else if (driver == "ES Device Acquire" && name == "TriggerMode")
        {
            foreach (var option in spec.Items)
                node.Options.Add(new OptionItem { Value = option, Label = option switch
                    { "连续" => "连续采集", "软触发" => "软件触发", "硬触发" => "硬件触发", _ => option } });
        }
        else if (driver == "ES Device Acquire" && name == "TriggerActivation")
        {
            foreach (var option in spec.Items)
                node.Options.Add(new OptionItem { Value = option, Label = option switch
                    { "RisingEdge" => "上升沿", "FallingEdge" => "下降沿", _ => option } });
        }
        else if (deviceSelector)
            AddStudioDeviceChoices(node);
        else if (!(ssznEditor && AddSsznChoices(node)))
            foreach (var option in spec?.Items ?? [])
                node.Options.Add(new OptionItem { Value = option, Label = BoxSearch.Supports(driver) ? FindOption(driver,name,option) : translateOptions ? DriverCatalog.Translate(option, SelectedOperation.Driver) : option });
        if (driver == "Production Archive" && parent == null && name is "State Source" or "Time Source" or "File Template")
        {
            if (name == "File Template")
                foreach (var token in ArchiveFields.Tokens)
                    node.Options.Add(new OptionItem { Value = token, Label = token });
            if (Params.FirstOrDefault(p => p.Name == "_input_list") is { } inputs && ReadItem(inputs) is YamlSequenceNode rows)
                foreach (var row in rows.Children.OfType<YamlScalarNode>())
                    node.Options.Add(new OptionItem { Value = row.Value, Label = row.Value });
        }
        if (targetSelector)
            foreach (var target in TargetChoices(driver))
                node.Options.Add(new OptionItem { Value = target, Label = target });
        if (kind == "enum" && name == "Device" && !deviceSelector)
            foreach (var device in ReadDevices().Where(d => d.Enabled))
                node.Options.Add(new OptionItem { Value = SelectedOperation.Driver == "ES Device Acquire" && node.Value != device.Name ? device.Id : device.Name, Label = device.Name + " · " + device.Protocol });
        if (kind == "enum" && name == "Target" && SelectedOperation.Driver is "Read I/O" or "Write I/O" or "Wait I/O")
            foreach (var device in ReadDevices().Where(d => d.Enabled && DigitalIo.Supports(d) && DigitalIo.Count(d, SelectedOperation.Driver == "Write I/O") > 0))
                node.Options.Add(new OptionItem { Value = node.Value == device.Name ? device.Name : device.Id, Label = device.Name + " · " + device.Protocol });
        if (kind == "enum" && name == "Sensor" && SelectedOperation.Driver == "Capture")
            foreach (var device in ReadDevices().Where(d => d.Enabled && d.Category == "相机"))
                node.Options.Add(new OptionItem { Value = device.Name, Label = device.Name + " · " + device.Protocol });
        node.IsFreeformEnum = kind == "enum" && node.Options.Count == 0 && !deviceSelector;
        if (kind == "im")
        {
            var tool = DriverCatalog.Get(driver);
            if (name == "IM Out" && tool?.HasOverlayOutput == true)
                node.Options.Add(new OptionItem { Value = "-1", Label = "跟随输入" });
            bool showLayer = tool?.InputLayer != null || tool?.OutputLayer != null;
            for (var i = 0; i < 32; i++)
                node.Options.Add(new OptionItem { Value = i.ToString(), Label = showLayer ? $"IM{i}" : i.ToString() });
        }
        if (node.IsEnum && node.Options.All(o => o.Value != node.Value) && !string.IsNullOrEmpty(node.Value))
            node.Options.Add(new OptionItem { Value = node.Value, Label = translateOptions ? DriverCatalog.Translate(node.Value, SelectedOperation.Driver) : node.Value });
        if (value is YamlMappingNode mapping)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var child in spec?.Children ?? [])
            {
                var childValue = GetChild(mapping, child.Name) ?? DefaultNode(child);
                node.Children.Add(BuildParameterNode(child.Name, [.. path, child.Name], childValue, child, node));
                seen.Add(child.Name);
            }
            if (driver == "Parallel Call" && path.Length == 1 && ParallelCallSettings.IsTarget(name))
                node.ParallelProgram = node.Children.FirstOrDefault(c => c.Name == "Program");
            foreach (var pair in mapping.Children)
                if (seen.Add(pair.Key.ToString()))
                    node.Children.Add(BuildParameterNode(pair.Key.ToString(), [.. path, pair.Key.ToString()], pair.Value,
                    kind == "range" ? new ParamSpec { Name = pair.Key.ToString(), Type = "float" } : null, node));
        }
        else if (value is YamlSequenceNode sequence)
        {
            for (var i = 0; i < sequence.Children.Count; i++)
            {
                if (kind == "list" && sequence.Children[i] is YamlScalarNode member)
                {
                    var memberName = member.Value;
                    var memberItem = Params.FirstOrDefault(p => p.Name == memberName);
                    var memberDefault = spec?.Raw is { } raw && raw.TryGetProperty("value", out var template) ? template.Clone() : (JsonElement?)null;
                    var memberSpec = new ParamSpec { Name = memberName, Type = "group", Children = spec?.Children ?? [], Default = memberDefault };
                    var memberNode = BuildParameterNode(memberName, [memberName], memberItem == null ? DefaultNode(memberSpec) : ReadItem(memberItem), memberSpec, node);
                    if (SelectedOperation.Driver == "Capture" && name == "Channels")
                        memberNode.IsExpanded = false;
                    memberNode.RemoveItemCommand = new RelayCommand(_ => EditNamedList(node, memberName), _ => node.CanEditValue);
                    node.Children.Add(memberNode);
                    continue;
                }
                var elementSpec = spec == null ? null : new ParamSpec { Name = $"[{i}]", Type = kind == "matrix" ? "float" : string.IsNullOrEmpty(spec.ArrayType) ? "group" : spec.ArrayType, Children = spec.Children };
                var child = BuildParameterNode($"[{i}]", [.. path, i.ToString(CultureInfo.InvariantCulture)], sequence.Children[i], elementSpec, node);
                var index = i;
                if (kind != "matrix")
                    child.RemoveItemCommand = new RelayCommand(_ => EditArray(node, index), _ => node.CanEditValue);
                node.Children.Add(child);
            }
            if (kind != "matrix")
                node.AddItemCommand = new RelayCommand(_ => { if (kind == "list") EditNamedList(node, null); else EditArray(node, null); },
                    _ => node.CanEditValue && !(SelectedOperation?.Driver == "Capture" && name == "Channels" && node.Children.Count >= 8));
        }
        return node;
    }

    private static YamlNode DefaultNode(ParamSpec spec)
    {
        if (spec.Default is { } json && json.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            return JsonToYaml(json);
        if (spec.Type is "array" or "list")
            return new YamlSequenceNode();
        if (spec.Children.Count > 0)
            return new YamlMappingNode(spec.Children.Select(child => new KeyValuePair<YamlNode, YamlNode>(new YamlScalarNode(child.Name), DefaultNode(child))));
        return new YamlScalarNode(spec.Type switch
        {
            "bool" => "false",
            "int" or "float" or "double" or "im" => "0",
            "enum" => spec.Items.FirstOrDefault() ?? "",
            _ => ""
        });
    }

    private static string NodePathKey(ParameterNode node) => JsonSerializer.Serialize(node.Path);

    /// <summary>验证单个输入后写回所属参数；无效文本留作草稿，不覆盖可运行的值。</summary>
    private void CommitParameterNode(ParameterNode node, string value)
    {
        if ((!node.CanEditValue && !IsScriptInputName(node)) || !node.IsEnabled || SelectedOperation?.Uuid != node.OperationId)
            return;
        var draftKey = (node.OperationId, NodePathKey(node));
        try
        {
            if (SelectedOperation.Driver == "ES Device Acquire" && node.Name is "Gain" or "BlackLevel" or "FrameRate" or "TriggerDelay")
                CameraAdjustments.Number(node.Name, value);
            if (SelectedOperation.Driver == "ONNX Segmentation" && node.Path is ["Defect Class IDs"])
            {
                var rule = new SegmentationOptions(null, value);
                if (_onnxLabels.ClassCount > 0) rule.ValidateClassIds(_onnxLabels.ClassCount);
            }
            bool useDefaultThreshold = SelectedOperation.Driver == "ONNX Segmentation" && node.Path is ["Min Confidence"]
                && string.IsNullOrWhiteSpace(value);
            if ((node.IsNumeric && !useDefaultThreshold) || node.Kind == "im" || (node.Kind == "archive_coordinate" && !string.IsNullOrWhiteSpace(value)))
            {
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
                    throw new FormatException("请输入有效数字");
                if (SelectedOperation.Driver == "Capture" && node.Path is [_, "Exposure", "Value"] && number <= 0)
                    throw new FormatException("曝光时间必须大于 0 μs");
                if (node.Kind is "int" or "integer" or "im" && (number != Math.Truncate(number) || number > int.MaxValue || number < int.MinValue))
                    throw new FormatException("请输入有效整数");
                if (node.Specification?.Minimum is { } min && number < min)
                    throw new FormatException($"最小值为 {min}");
                if (node.Specification?.Maximum is { } max && number > max)
                    throw new FormatException($"最大值为 {max}");
            }
            if (node.IsBoolean && !bool.TryParse(value, out _))
                throw new FormatException("请输入 true 或 false");
            if (node.Kind == "color" && !System.Text.RegularExpressions.Regex.IsMatch(value, "^#(?:[0-9a-fA-F]{3,4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$"))
                throw new FormatException("请输入十六进制颜色，例如 #00FF00 或 #00FF0080");
            if (node.Parent?.Kind == "range" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var endpoint))
            {
                var other = node.Parent.Children.FirstOrDefault(x => x != node);
                if (other != null && double.TryParse(other.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var limit)
                    && (node.Name == "min" && endpoint > limit || node.Name == "max" && endpoint < limit))
                    throw new FormatException("最小值不能大于最大值");
            }
            var item = Params.First(p => p.Name == node.Path[0]);
            _nodeDrafts.Remove(draftKey);
            node.Error = "";
            if (node.Path.Length == 1)
                item.Value = value;
            else
            {
                var top = ProjectFile.Clone(ReadItem(item));
                SetAtPath(top, node.Path.Skip(1).ToArray(), new YamlScalarNode(value));
                item.Value = ToYaml(top);
            }
            if (item.HasError)
                throw new FormatException(item.Error);
            // OnParameterChanged has already refreshed this independent target.
            if (SelectedOperation.Driver != "Parallel Call") SynchronizeParameterTree();
        }
        catch (Exception ex) when (ex is FormatException or YamlDotNet.Core.YamlException or InvalidOperationException)
        {
            node.Error = ex.Message;
            _nodeDrafts[draftKey] = (value, ex.Message);
            if (SelectedOperation.Driver == "ES Device Acquire") SynchronizeParameterTree();
            IsDirty = true;
            Status = $"{node.DisplayName}：{ex.Message}";
            if (BoxSearch.Supports(SelectedOperation.Driver))
            {
                InvalidateGeometryOutput();
                BoxParametersChanged?.Invoke();
            }
        }
    }

    private static YamlNode AtPath(YamlNode root, IEnumerable<string> path)
    {
        var current = root;
        foreach (var key in path)
        {
            if (current is YamlMappingNode mapping)
                current = GetChild(mapping, key);
            else if (current is YamlSequenceNode sequence && int.TryParse(key, out var index) && index >= 0 && index < sequence.Children.Count)
                current = sequence.Children[index];
            else
                return null;
        }
        return current;
    }

    private static void SetAtPath(YamlNode root, IReadOnlyList<string> path, YamlNode value)
    {
        var current = root;
        for (var i = 0; i < path.Count - 1; i++)
        {
            if (current is YamlMappingNode map)
            {
                var child = GetChild(map, path[i]);
                if (child == null)
                {
                    child = new YamlMappingNode();
                    map.Add(path[i], child);
                }
                current = child;
            }
            else if (current is YamlSequenceNode sequence && int.TryParse(path[i], out var index) && index >= 0 && index < sequence.Children.Count)
                current = sequence.Children[index];
            else
                throw new InvalidOperationException("参数路径不存在");
        }
        var last = path[^1];
        if (current is YamlMappingNode mapping)
            mapping.Children[new YamlScalarNode(last)] = value;
        else if (current is YamlSequenceNode array && int.TryParse(last, out var index) && index >= 0 && index < array.Children.Count)
            array.Children[index] = value;
        else
            throw new InvalidOperationException("参数路径不存在");
    }

    private void EditArray(ParameterNode node, int? removeIndex)
    {
        if (!node.CanEditValue || SelectedOperation?.Uuid != node.OperationId || HasParameterErrors)
            return;
        var item = Params.First(p => p.Name == node.Path[0]);
        var top = ProjectFile.Clone(ReadItem(item));
        if (AtPath(top, node.Path.Skip(1)) is not YamlSequenceNode array)
            return;
        if (removeIndex is { } i)
            array.Children.RemoveAt(i);
        else if ((IsScriptTool(SelectedOperation.Driver) && node.Name == "_input_names") ||
                 (IsCSharpScript && node.Name == "_output_names"))
        {
            string prefix = node.Name == "_input_names" ? "input" : "output";
            var names = array.Children.Select(x => x.ToString()).ToHashSet(IsCSharpScript ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var index = 0;
            while (names.Contains(prefix + index))
                index++;
            array.Add(prefix + index);
        }
        else if (array.Children.Count > 0)
            array.Add(ProjectFile.Clone(array.Children[^1]));
        else
            array.Add(DefaultNode(new ParamSpec { Type = node.Specification?.ArrayType ?? "group", Children = node.Specification?.Children ?? [] }));
        item.Value = ToYaml(top);
        RebuildParameterTree();
    }

    private void EditNamedList(ParameterNode node, string removeName)
    {
        if (!node.CanEditValue || SelectedOperation?.Uuid != node.OperationId || HasParameterErrors)
            return;
        var root = ProjectFile.Clone(SelectedOperation.ParametersRaw as YamlNode) as YamlMappingNode ?? new YamlMappingNode();
        var values = GetChild(root, "value") as YamlMappingNode ?? new YamlMappingNode();
        var bindings = GetChild(root, "bind") as YamlMappingNode ?? new YamlMappingNode();
        var list = GetChild(values, node.Name) as YamlSequenceNode ?? new YamlSequenceNode();
        if (removeName != null)
        {
            foreach (var member in list.Children.Where(x => x.ToString() == removeName).ToArray())
                list.Children.Remove(member);
            values.Children.Remove(new YamlScalarNode(removeName));
            bindings.Children.Remove(new YamlScalarNode(removeName));
            if (SelectedOperation.Driver == "Production Archive")
                UpdateArchiveReferences(values, removeName, null);
        }
        else
        {
            var raw = node.Specification?.Raw;
            var prefix = raw is { } metadata && metadata.TryGetProperty("prefix", out var prefixNode) ? prefixNode.GetString() : "item";
            var existingNames = list.Children.OfType<YamlScalarNode>().Select(member => member.Value).ToHashSet(StringComparer.Ordinal);
            var index = 0;
            while (existingNames.Contains(prefix + index) || GetChild(values, prefix + index) != null || GetChild(bindings, prefix + index) != null)
                index++;
            var name = prefix + index;
            var value = raw is { } schema && schema.TryGetProperty("value", out var template) ? JsonToYaml(template) : DefaultNode(new ParamSpec { Type = "group", Children = node.Specification?.Children ?? [] });
            if (SelectedOperation.Driver == "Capture" && node.Name == "Channels" && value is YamlMappingNode channel)
            {
                if (index >= 8)
                {
                    Status = "最多支持 8 个采集通道";
                    return;
                }
                int count = int.TryParse(GetChild(values, "BurstCount")?.ToString(), out var burst)
                    ? Math.Clamp(burst, 1, 32) : 1;
                var used = list.Children.Select(member => int.TryParse(AtPath(values, [member.ToString(), "IM Out"])?.ToString(),
                    out var slot) ? slot : -1).Where(slot => slot is >= 0 and < 32)
                    .SelectMany(slot => Enumerable.Range(slot, count)).ToHashSet();
                var freeSlot = Enumerable.Range(0, 33 - count)
                    .FirstOrDefault(start => !Enumerable.Range(start, count).Any(used.Contains), -1);
                if (freeSlot < 0)
                {
                    Status = $"没有连续的 {count} 个空闲图像槽位";
                    return;
                }
                channel.Children["IM Out"] = freeSlot.ToString(CultureInfo.InvariantCulture);
            }
            if (value is YamlScalarNode { Value: null or "" } && node.Specification?.Children.Count > 0)
                value = DefaultNode(new ParamSpec { Type = "group", Children = node.Specification.Children });
            values.Add(name, value);
            list.Add(name);
            if (raw is { } data && data.TryGetProperty("bind", out var bindList) && bindList.ValueKind == JsonValueKind.Array)
            {
                var memberBindings = new YamlMappingNode();
                foreach (var bindName in bindList.EnumerateArray())
                    memberBindings.Add(bindName.GetString(), new YamlMappingNode { { "_binded", "false" } });
                bindings.Add(name, memberBindings);
            }
        }
        values.Children[new YamlScalarNode(node.Name)] = list;
        root.Children[new YamlScalarNode("value")] = values;
        root.Children[new YamlScalarNode("bind")] = bindings;
        BeforeEdit();
        SelectedOperation.ParametersRaw = root;
        AfterEdit();
        LoadParams();
    }

    public IEnumerable<ParameterNode> AllParameterNodes => ParameterGroups.SelectMany(g => Walk(g.Items.Concat(g.AdvancedItems)));
    private static IEnumerable<ParameterNode> Walk(IEnumerable<ParameterNode> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            foreach (var child in Walk(node.Children))
                yield return child;
        }
    }

    /// <summary>重新计算条件可见性和绑定只读状态，避免切换类型后仍编辑隐藏字段。</summary>
    private void SynchronizeParameterTree(ParamItem parallelItem = null)
    {
        if (SelectedOperation == null)
            return;
        IEnumerable<ParamItem> items = parallelItem == null ? Params : [parallelItem];
        var values = new YamlMappingNode(items.Select(p => new KeyValuePair<YamlNode, YamlNode>(new YamlScalarNode(p.Name), ReadItem(p))));
        var defaults = DriverCatalog.Get(SelectedOperation.Driver)?.ParameterBind is { } template ? JsonToYaml(template) : null;
        var acquisitionMode = SelectedOperation.Driver == "ES Device Acquire"
            ? GetChild(values, "TriggerMode")?.ToString() : null;
        var areaSensors = SelectedOperation.Driver == "Capture"
            ? ReadDevices().Where(d => d.IsAreaCamera).SelectMany(d => new[] { d.Name, d.Id }).ToHashSet()
            : null;
        var nodes = parallelItem == null ? AllParameterNodes :
            Walk(ParameterGroups.SelectMany(g => g.Items).Where(n => n.Name == parallelItem.Name));
        bool reconstruction = SelectedOperation.Driver == ImageFrameMeanOp.DriverName &&
            GetChild(values,"Fusion")?.ToString() == ImageFrameMeanOp.ReconstructionMode;
        bool pair = SelectedOperation.Driver == ImageFrameMeanOp.DriverName &&
            GetChild(values,"Fusion")?.ToString()==ImageFrameMeanOp.DefectMode;
        string pairOutput = pair ? GetChild(values,"PairOutput")?.ToString() ?? "增强图像" : null;
        bool highlights = SelectedOperation.Driver == ImageFrameMeanOp.DriverName &&
            GetChild(values,"Fusion")?.ToString() == ImageFrameMeanOp.HighlightMode;
        foreach (var node in nodes)
        {
            var data = AtPath(values, node.Path);
            if (_nodeDrafts.TryGetValue((node.OperationId, NodePathKey(node)), out var draft))
            {
                node.SetValueWithoutCommit(draft.Value);
                node.Error = draft.Error;
            }
            else if (!node.IsGroup && data is YamlScalarNode scalar)
            {
                node.SetValueWithoutCommit(scalar.Value);
                node.Error = node.Path.Length == 1 ? Params.FirstOrDefault(p => p.Name == node.Name)?.Error ?? "" : "";
            }
            node.IsVisible = (node.Parent?.IsVisible ?? true) && MatchDependencies(values, node.Specification?.Depends, node);
            if (SelectedOperation.Driver == "Production Archive" && node.Path is ["Max Size GB"] &&
                ReadBoolean(values, "Use Shared Capacity")) node.IsVisible = false;
            if (SelectedOperation.Driver == "Production Archive" && node.Path is ["OK Save Scale" or "NG Save Scale"] &&
                GetChild(values, "State Source")?.ToString() == "无判定") node.IsVisible = false;
            if (SelectedOperation.Driver == "2D Unit Conversion" && node.Name is "Height Compensation" or "Height Method"
                or "Board Height" or "Effective Distance" or "Scale Rate" or "Product Height" or "Product Lift" or "Allow Extrapolation")
            {
                var action = GetChild(values as YamlMappingNode, "Field Action")?.ToString();
                if (action == "校正图长度换算" || DirectMeasurement.IsDirect(action) &&
                    int.TryParse(GetChild(values as YamlMappingNode, "IM In")?.ToString(), out var inputLayer) &&
                    _engine.Context.Images.Get(inputLayer) is { } image && FieldMeasurement.IsRectified(image))
                    node.IsVisible = false;
            }
            if (BoxSearch.Supports(SelectedOperation.Driver) && node.Path.Length == 1)
                node.IsVisible &= ShowFindParameter(node.Name,GetChild(values,BoxSearch.Mode)?.ToString()==BoxSearch.BoxMode);
            if (SelectedOperation.Driver == "Basic Line Find" && node.Path is ["Region"] &&
                GetChild(values as YamlMappingNode, "Board Side")?.ToString() is "左边" or "右边" or "上边" or "下边")
                node.IsVisible = false;
            if (SelectedOperation.Driver == "2D Calib Trans" && node.Name is "IM In" or "IM Out"
                && ReadBoolean(values, "Full Field") && !ReadBoolean(values,"Single Board")) node.IsVisible = false;
            if (SelectedOperation.Driver == ImageFrameMeanOp.DriverName)
            {
                if (node.Name == "Fusion")
                    node.SectionTitle = reconstruction ? "顶部 ROI 框选工件 · 输出选区 2× 重建图" :
                        highlights ? "输入 1 放亮图，其余输入放暗图" : "融合与输出";
                if (pair && pairOutput!="增强图像")
                {
                    if (node.Name is "PairGain" or "OutputSharpen" or "SharpenAmount" or "SharpenRadius" or "SharpenThreshold"
                        or "OutputContrast" or "OutputClipLimit" or "OutputGrid") node.IsVisible=false;
                    if (pairOutput=="融合原图" && node.Name is ("PairRadius" or "PairNoise")) node.IsVisible=false;
                    if (pairOutput=="缺陷响应图" && node.Name=="Quality") node.IsVisible=false;
                }
                if (node.Name == "HighlightStart") node.SectionTitle = highlights ? "修复范围（灰度 0～255）" : null;
                if (node.Name == "RepairStrength") node.SectionTitle = highlights ? "修复效果" : null;
                if (node.Name == "ShowWeights") node.SectionTitle = highlights ? "调试 · 白色表示暗图贡献大" : null;
                if (node.Name == "MaxDelta" && highlights) node.IsVisible = false;
                var alignment=GetChild(values,"AlignmentMode")?.ToString();
                bool geometric=ImageFrameMeanOp.IsGeometric(alignment);
                if (node.Name=="MaxRotation") node.IsVisible &= geometric;
                if (node.Name=="MaxScaleChange") node.IsVisible &= geometric && alignment!="平移＋旋转";
                if (node.Name=="SubPixel") node.IsVisible &= !geometric;
                if (reconstruction && node.Name is not ("Fusion" or "FrameCount" or "IM Out" or "Workers"
                    or "TrackScore" or "RebuildIterations" or "OutputSharpen" or "SharpenAmount" or "SharpenRadius" or "SharpenThreshold"
                    or "OutputContrast" or "OutputClipLimit" or "OutputGrid")
                    && !node.Name.StartsWith("IM In",StringComparison.Ordinal)) node.IsVisible = false;
            }
            if (areaSensors != null && node.Path is [var channelName, "Exposure" or "Gain"])
                node.IsVisible &= areaSensors.Contains(AtPath(values, [channelName, "Sensor"])?.ToString());
            var bindPath = BindingPath(node);
            var binding = AtPath(GetChild(SelectedOperation.ParametersRaw as YamlMappingNode, "bind"), bindPath) as YamlMappingNode;
            var declared = AtPath(defaults, bindPath) as YamlMappingNode;
            node.CanBind = IsScriptInputName(node) || node.Kind == "bind" || GetChild(binding, "_binded") != null || GetChild(binding, "_global") != null || GetChild(declared, "_binded") != null;
            if (SelectedOperation.Driver == "Write I/O" && node.Path is ["Value", var outputLine] &&
                outputLine.StartsWith("DO ", StringComparison.Ordinal))
                node.CanBind = true;
            for (var ancestor = node.Parent; !node.CanBind && ancestor != null; ancestor = ancestor.Parent)
                if (ancestor.Kind == "list" && ancestor.Specification?.Raw is { } listMetadata && listMetadata.TryGetProperty("bind", out var bindNames)
                    && bindNames.ValueKind == JsonValueKind.Array && node.Path.Length == 2)
                    node.CanBind = bindNames.EnumerateArray().Any(x => x.GetString() == node.Path[1]);
            node.IsBound = ReadBoolean(binding, "_binded") || ReadBoolean(binding, "_global");
            node.IsEnabled = CanEdit && !(node.Parent?.IsBound ?? false) && (node.Parent?.IsEnabled ?? true);
            if (pair && node.Name=="FrameCount" && node.Value=="2") node.IsEnabled=false;
            node.BindingLabel = node.IsBound ? DescribeBinding(binding) : "绑定参数";
        }
        if (SelectedOperation.Driver == "ES Device Acquire")
            RefreshCaptureFields(acquisitionMode, GetChild(SelectedOperation.ParametersRaw as YamlMappingNode, "value") as YamlMappingNode);
        if (SelectedOperation.Driver == "HALCON DL Inference")
            RefreshModelClassHint();
        if (SelectedOperation.Driver == "ONNX Segmentation")
            RefreshOnnxHints();
        if (SelectedOperation.Driver == "Production Archive")
            RefreshArchiveFileName();
        if (BoxSearch.Supports(SelectedOperation.Driver))
            BoxParametersChanged?.Invoke();
        if (SelectedOperation.Driver is DistancePair.Circles or DistancePair.Lines)
        {
            var bag = TryPairParameters(out _);
            for (int i=1; i<=2; i++)
            {
                var find = FindParameterNode(SelectedOperation.Uuid,[DistancePair.Find(i)]);
                if (find != null) find.IsVisible &= bag != null && !DistancePair.HasBinding(bag,
                    DistancePair.Key(bag,SelectedOperation.Driver==DistancePair.Circles,i));
            }
            PairParametersChanged?.Invoke();
        }
        var currentKind = ToolWindowKind;
        if (_lastParameterWindowKind != currentKind)
        {
            _lastParameterWindowKind = currentKind;
            OnPropertyChanged(nameof(ToolWindowKind));
        }
    }

    private void RefreshArchiveFileName()
    {
        var target = AllParameterNodes.FirstOrDefault(n => n.Path is ["File Template"]);
        if (target == null) return;
        var bag = Algorithm.ParamBag.FromYaml(SelectedOperation.ParametersRaw as YamlNode);
        var now = DateTimeOffset.Now;
        var source = bag.Has("State Source") ? bag.TextValue("State Source") : "无判定";
        try
        {
            var shift = ArchiveSchedule.Read(bag).At(now);
            var fields = new Dictionary<string, string>();
            foreach (var row in AllParameterNodes.Where(n => n.Path is [_, "Value"]))
            {
                string name = row.Path[0];
                fields[name] = row.IsBound ? "【" + name + "】" : ArchiveFields.FormatField(bag, name, row.Value);
            }
            string state = source == "无判定" ? "未判定" : fields.GetValueOrDefault(source, "【判定】");
            if (source != "无判定")
                fields[source] = state = state.ToUpperInvariant() switch { "TRUE" or "OK" => "OK", "FALSE" or "NG" => "NG", _ => state };
            target.FileNamePreview = "示例  " + ArchiveFields.FileStem(target.Value, now, bag.Str("Mode", "2D"),
                bag.Bool("Save Rendered", true) ? "结果图" : "原图", shift, state, fields) + ".jpg";
        }
        catch (ArgumentException ex) { target.FileNamePreview = ex.Message; }
    }

    private static bool ReadBoolean(YamlMappingNode node, string key) => bool.TryParse((GetChild(node, key) as YamlScalarNode)?.Value, out var flag) && flag;

    private (string Path, long Bytes, DateTime Modified) _classHintFile;
    private Task<string> _classHintRead;
    private ParameterNode _classHintTarget;

    /// <summary>文件或节点更新时异步读取模型信息，防止旧文件的读取结果覆盖新选项。</summary>
    private void RefreshModelClassHint()
    {
        var target = AllParameterNodes.FirstOrDefault(n => n.Name == "Defect Class IDs");
        var model = AllParameterNodes.FirstOrDefault(n => n.Name == "Model File");
        if (target == null || model == null) return;
        try
        {
            string path = model.IsBound
                ? Algorithm.ParamBag.FromYaml(SelectedOperation.ParametersRaw as YamlNode, null, _engine.Context).Str("Model File")
                : model.Value;
            var file = string.IsNullOrWhiteSpace(path) ? null : new FileInfo(Path.GetFullPath(path.Trim(), ProjectDirectory));
            if (file?.Exists != true)
            {
                _classHintTarget = null;
                target.FieldHint = file == null ? "" : "模型文件不存在";
                return;
            }
            var key = (file.FullName, file.Length, file.LastWriteTimeUtc);
            if (_classHintFile == key && _classHintTarget == target) return;
            if (_classHintFile != key)
            {
                _classHintFile = key;
                _classHintRead = Task.Run(() => ReadClassHint(file.FullName));
            }
            _classHintTarget = target;
            target.FieldHint = "正在读取模型信息…";
            _ = PublishClassHintAsync(target, _classHintRead);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or InvalidOperationException or UnauthorizedAccessException)
        {
            _classHintTarget = null;
            target.FieldHint = "无法读取模型信息　" + ex.Message;
        }
    }

    private static string ReadClassHint(string file)
    {
        try
        {
            var model = HalconDlRuntime.ReadModelInfo(file);
            string precision = model.Precision switch
            {
                "float32" => "FP32",
                "float16" => "FP16",
                _ => model.Precision.ToUpperInvariant()
            };
            string classes = model.Classes.Count == 0 ? "模型未声明类别" : "模型类别　" + string.Join("　·　",
                model.Classes.OrderBy(c => c.Key).Select(c => $"{c.Key} {c.Value}"));
            return $"模型输入　{model.Width} × {model.Height} · {precision}\n{classes}";
        }
        catch (Exception ex) { return "无法读取模型信息　" + ex.Message; }
    }

    private async Task PublishClassHintAsync(ParameterNode target, Task<string> read)
    {
        var hint = await read.ConfigureAwait(false);
        await OnUiAsync(() =>
        {
            if (target == _classHintTarget && read == _classHintRead)
                target.FieldHint = hint;
        });
    }

    private static bool MatchDependencies(YamlNode root, JsonElement? rules, ParameterNode node)
    {
        if (rules is not { } element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return true;
        if (element.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            return true;
        return Matches(root, element);
        bool Matches(YamlNode actual, JsonElement expected)
        {
            if (expected.ValueKind == JsonValueKind.Object)
                return expected.EnumerateObject().All(p =>
                {
                    var child = GetChild(actual as YamlMappingNode, p.Name);
                    if (ReferenceEquals(root, actual) && child is YamlSequenceNode list && p.Value.ValueKind == JsonValueKind.Object
                        && list.Children.OfType<YamlScalarNode>().Any(x => x.Value == node.Path[0]))
                        child = GetChild(actual as YamlMappingNode, node.Path[0]);
                    return Matches(child, p.Value);
                });
            if (expected.ValueKind == JsonValueKind.Array)
                return expected.EnumerateArray().Any(x => Matches(actual, x));
            var text = expected.ValueKind == JsonValueKind.String ? expected.GetString() : expected.GetRawText();
            return string.Equals((actual as YamlScalarNode)?.Value, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    private string DescribeBinding(YamlMappingNode binding)
    {
        if (ReadBoolean(binding, "_global"))
            return "全局变量 · " + GetChild(binding, "_variable");
        var target = GetChild(binding, "_target") as YamlMappingNode;
        var path = GetChild(target, "_variable") as YamlSequenceNode;
        var uuid = GetChild(target, "_uuid")?.ToString();
        var source = Operations.FirstOrDefault(op => string.Equals(op.Uuid, uuid, StringComparison.OrdinalIgnoreCase));
        return (source?.Name ?? "算子输出") + " · " + BindingOutputPathLabel(path, source?.Driver);
    }

    public IReadOnlyList<ParameterBindingChoice> GetBindingChoices(ParameterNode node)
    {
        var choices = new List<ParameterBindingChoice> { new() { Label = "不绑定（使用参数值）", IsNone = true } };
        var bindings = GetChild(SelectedOperation?.ParametersRaw as YamlMappingNode, "bind");
        var entry = node == null ? null : AtPath(bindings, BindingPath(node)) as YamlMappingNode;
        var global = ReadBoolean(entry, "_global");
        var activeOutput = !global && ReadBoolean(entry, "_binded");
        var target = GetChild(entry, "_target") as YamlMappingNode;
        var sourceId = GetChild(target, "_uuid")?.ToString();
        var savedPath = GetChild(target, "_variable") as YamlSequenceNode;
        var savedName = BindingOutputPathLabel(savedPath);
        var singleField = savedPath?.Children.Count == 1 && !ReadBoolean(savedPath.Children[0] as YamlMappingNode, "_array");

        var pairKind = PairTarget(node);
        bool imageInput = IsDeepLearningInspection(SelectedOperation?.Driver) && node?.Path is ["IM In"];
        bool regionInput = IsDeepLearningInspection(SelectedOperation?.Driver) && node?.Path is ["Region"];
        bool textInput = SelectedOperation?.Driver == "ModbusWriteRegister" && node?.Path is [_, "String Value"];
        bool direct = SelectedOperation?.Driver == "2D Unit Conversion" && node?.Name is "Pixel Length" or "Pixel Area"
            && DirectMeasurement.IsDirect(AllParameterNodes.FirstOrDefault(n => n.Name == "Field Action")?.Value);
        bool area = node?.Name == "Pixel Area";
        foreach (var variable in Programs.SelectMany(p => p.Variables).DistinctBy(v => v.Name)
            .Where(v => pairKind==null || MatchesPair(pairKind,v.Type,null) || global && v.Name == GetChild(entry, "_variable")?.ToString())
            .Where(v => !direct || v.Type is "float" or "int" || global && v.Name == GetChild(entry, "_variable")?.ToString())
            .Where(v => !imageInput && !regionInput && (!textInput || GlobalValue.Types.Contains(v.Type)) || imageInput && v.Type is "im" or "int" or "image" ||
                regionInput && v.Type.StartsWith("region2d", StringComparison.OrdinalIgnoreCase) ||
                global && v.Name == GetChild(entry, "_variable")?.ToString()))
            choices.Add(new()
            {
                Label = "全局变量 / " + variable.Name,
                Variable = variable.Name,
                IsGlobal = true,
                IsCurrent = global && variable.Name == GetChild(entry, "_variable")?.ToString()
            });
        var previous = Operations.TakeWhile(o => o != SelectedOperation);
        foreach (var operation in direct ? previous.Reverse() : previous)
        {
            var ports = DriverCatalog.Get(operation.Driver)?.Outputs;
            var names = new HashSet<string>(ports?.Select(p => p.Name) ?? [],
                operation.Driver == "CSharp" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (operation.Driver == "CSharp" && operation.ParametersRaw is YamlMappingNode parameters &&
                GetChild(GetChild(parameters, "value") as YamlMappingNode, "_output_names") is YamlSequenceNode declared)
                names.UnionWith(declared.Children.OfType<YamlScalarNode>().Select(n => n.Value).Where(n => !string.IsNullOrWhiteSpace(n)));
            if (_engine.Context.OpOutputs.TryGetValue(operation.Uuid, out var values))
                names.UnionWith(values.All.Keys);
            // PublishStatus supplies these fields even when the operator fails.
            names.UnionWith(["Result", "Warning", "Message", "Time"]);

            var savedSource = savedName != null && string.Equals(sourceId, operation.Uuid, StringComparison.OrdinalIgnoreCase);
            if (direct && !operation.Enabled && !(activeOutput && savedSource)) continue;
            if (savedSource && singleField)
                names.Add(savedName);
            foreach (var name in names)
            {
                var matches = savedSource && singleField && name == savedName;
                if (pairKind != null && !matches)
                {
                    if (!operation.Enabled) continue;
                    var current = values?.Get(name);
                    var port = ports?.FirstOrDefault(p => p.Name==name);
                    bool dynamic = operation.Driver is "CSharp" or "Lua" && current==null &&
                        name is not ("Result" or "Time" or "Message" or "Warning");
                    if (current is System.Collections.IList array && current is not byte[])
                    {
                        for (int i=0; i<array.Count && i<1000; i++)
                        {
                            if (!MatchesPair(pairKind,null,array[i])) continue;
                            var path = new YamlSequenceNode(new YamlMappingNode { {"_name",name}, {"_array","true"},
                                {"_index",i.ToString(CultureInfo.InvariantCulture)} });
                            if (savedSource && !singleField && BindingOutputPathLabel(path)==savedName) continue;
                            choices.Add(new() { Label=$"{operation.Name} / {DriverCatalog.OutputLabel(operation.Driver,name)} #{i+1}",
                                OperationId=operation.Uuid, Variable=name, SavedPath=path });
                        }
                    }
                    if (!dynamic && !MatchesPair(pairKind,port?.Type,current)) continue;
                }
                if (direct && !(matches && activeOutput))
                {
                    if (!operation.Enabled) continue;
                    if (operation.Driver is "CSharp" or "Lua")
                    {
                        if (!DirectMeasurement.Accepts(name, area) ||
                            values?.Get(name) is not (null or int or long or float or double or decimal)) continue;
                    }
                    else
                    {
                        if (DriverCatalog.Get(operation.Driver)?.Is2D != true || operation.Driver == "2D Unit Conversion" ||
                            !(area ? DirectMeasurement.IsArea(name) : DirectMeasurement.IsLength(name))) continue;
                        // 普通测量工具同时输出 Distance 和 P2P.Distance 等别名。已保存的绑定保留原键。
                        if (name.EndsWith(".Distance", StringComparison.Ordinal) && names.Contains("Distance") ||
                            name == "Distance" && activeOutput && savedSource && savedName.EndsWith(".Distance", StringComparison.Ordinal))
                            continue;
                    }
                }
                if (textInput && !matches && !IsRegisterTextSource(operation.Driver, name,
                    ports?.FirstOrDefault(p => p.Name == name), values?.Get(name)))
                    continue;
                if (!matches && (imageInput || regionInput))
                {
                    var type = ports?.FirstOrDefault(p => p.Name == name)?.Type;
                    bool compatible = imageInput
                        ? type is "im" or "image" || name == "IM Out" || values?.Get(name) is OpenCvSharp.Mat
                        : type?.StartsWith("region2d", StringComparison.OrdinalIgnoreCase) == true;
                    // User scripts can publish image/geometry values without a static port type.
                    bool dynamic = operation.Driver is "CSharp" or "Lua" && name is not ("Result" or "Time" or "Message" or "Warning");
                    if (!compatible && !dynamic) continue;
                }
                choices.Add(new()
                {
                    Label = operation.Name + " / " + DriverCatalog.OutputLabel(operation.Driver, name),
                    MeasurementPreview = direct ? MeasurementPreview(operation, values?.Get(name), area) : null,
                    OperationId = operation.Uuid,
                    Variable = name,
                    IsCurrent = activeOutput && matches,
                    SavedPath = matches ? savedPath : null
                });
            }
            if (imageInput && operation.Driver == "Capture")
            {
                var capture = Algorithm.ParamBag.FromYaml(operation.ParametersRaw as YamlNode);
                for (int i = 0; i < 8; i++)
                {
                    var channel = "Channel " + i;
                    if (capture.Group(channel)?.GetValueOrDefault("Enable") is not true) continue;
                    var member = channel + " / IM Out";
                    if (savedSource && member == savedName) continue;
                    var channelPath = new YamlSequenceNode(new YamlMappingNode { { "_name", channel } }, new YamlMappingNode { { "_name", "IM Out" } });
                    choices.Add(new ParameterBindingChoice
                    {
                        Label = operation.Name + " / " + BindingOutputPathLabel(channelPath, operation.Driver),
                        OperationId = operation.Uuid, Variable = member, SavedPath = channelPath
                    });
                }
            }
            // Unbinding leaves the previous target in the project. Keep its exact member/index path selectable.
            if (savedSource && !singleField)
                choices.Add(new()
                {
                    Label = operation.Name + " / " + BindingOutputPathLabel(savedPath, operation.Driver),
                    OperationId = operation.Uuid,
                    Variable = savedName,
                    IsCurrent = activeOutput,
                    SavedPath = savedPath
                });
        }
        if (direct || pairKind != null)
            return choices.OrderBy(c => c.IsNone ? 0 : c.IsCurrent ? 1 : c.IsGlobal ? 3 : 2).ToArray();
        if (textInput)
            return choices.OrderBy(c => c.IsNone ? 0 : c.IsCurrent ? 1 :
                c.Variable is "Text" or "Texts" or "Decoded Text" ? 2 : 3).ToArray();
        if (imageInput || regionInput)
            return choices.OrderBy(c => c.IsNone ? 0 : c.IsCurrent ? 1 :
                (imageInput ? c.Variable == "Image" || c.Variable?.EndsWith("IM Out", StringComparison.Ordinal) == true : c.Variable == "ROI") ? 2 : 3).ToArray();
        return choices;
    }

    private static string MeasurementPreview(Operation operation, object value, bool area)
    {
        if (!operation.Enabled) return "已停用";
        if (value is not (int or long or float or double or decimal))
            return operation.State is OpState.Ok or OpState.Fail ? "暂无结果" : "待运行";
        var layer = operation.Layers.Input is int slot ? $"IM{slot}  ·  " : "";
        return $"{layer}{value:0.####} {(area ? "px²" : "px")}";
    }

    /// <summary>字符串寄存器接受可格式化标量和一维标量数组，脚本可在首次运行前绑定。</summary>
    private static bool IsRegisterTextSource(string driver, string name, ParamSpec port, object value)
    {
        if (name is "Time" or "Message" or "Result" or "Warning" || GlobalValue.Types.Contains(port?.Type))
            return true;
        if (port?.Type is not (null or "object" or "array"))
            return false;
        if (value is IList items && items.Count > 0)
            return value is not Array { Rank: > 1 } && items.Cast<object>().All(IsScalar);
        if (value != null && value is not IList) return IsScalar(value);
        if (driver is "CSharp" or "Lua") return true;
        // These catalog entries use an untyped array even when its elements are always scalar.
        return port?.Type == "array" && (GlobalValue.Types.Contains(port.ArrayType) ||
            name is "Texts" or "Decoded Text" or "Registers" || driver is "ModbusReadBit" or "ModbusReadRegister");

        static bool IsScalar(object item) => item is string or char or bool or byte or sbyte or short or ushort or
            int or uint or long or ulong or float or double or decimal;
    }

    private static string BindingOutputPathLabel(YamlSequenceNode path, string displayDriver = null)
    {
        if (path == null || path.Children.Count == 0) return null;
        var names = new List<string>(path.Children.Count);
        foreach (var child in path.Children)
        {
            var part = child as YamlMappingNode;
            var name = GetChild(part, "_name")?.ToString();
            if (string.IsNullOrEmpty(name)) return null;
            if (displayDriver != null)
                name = DriverCatalog.OutputLabel(displayDriver, name, member: names.Count > 0);
            if (ReadBoolean(part, "_array"))
            {
                if (!int.TryParse(GetChild(part, "_index")?.ToString(), out var index) || index < 0)
                    return null;
                name += $"[{index}]";
            }
            names.Add(name);
        }
        return string.Join(" / ", names);
    }

    public void SetParameterBinding(ParameterNode node, ParameterBindingChoice choice)
    {
        if (!CanEdit || node == null || choice == null || SelectedOperation?.Uuid != node.OperationId)
            return;
        BeforeEdit();
        var root = SelectedOperation.ParametersRaw as YamlMappingNode ?? new YamlMappingNode();
        var bindings = GetChild(root, "bind") as YamlMappingNode ?? new YamlMappingNode();
        var bindPath = BindingPath(node);
        var entry = ProjectFile.Clone(AtPath(bindings, bindPath)) as YamlMappingNode ?? new YamlMappingNode();
        entry.Children[new YamlScalarNode("_binded")] = new YamlScalarNode(!choice.IsNone && !choice.IsGlobal ? "true" : "false");
        entry.Children[new YamlScalarNode("_global")] = new YamlScalarNode(choice.IsGlobal ? "true" : "false");
        if (choice.IsGlobal)
            entry.Children[new YamlScalarNode("_variable")] = new YamlScalarNode(choice.Variable);
        else if (!choice.IsNone)
            entry.Children[new YamlScalarNode("_target")] = new YamlMappingNode
        {
            { "_uuid", choice.OperationId },
            { "_variable", choice.SavedPath == null ? new YamlSequenceNode(new YamlMappingNode { { "_name", choice.Variable } }) : ProjectFile.Clone(choice.SavedPath) }
        };
        SetAtPath(bindings, bindPath, entry);
        root.Children[new YamlScalarNode("bind")] = bindings;
        SelectedOperation.ParametersRaw = root;
        SelectedOperation.RuntimeSummary = "";
        AfterEdit();
        InvalidateGeometryOutput();
        SynchronizeParameterTree();
    }

    // A bound image can outlive the slot that produced it. The parameter preview and the ROI editor
    // must read that producer's pixels, even after a later operation overwrites its IM window.
    internal (int Slot, OpenCvSharp.Mat Image) SelectedPreviewInput()
    {
        var bag = Algorithm.ParamBag.FromYaml(SelectedOperation?.ParametersRaw as YamlNode);
        if (!bag.Bindings.ContainsKey("IM In") && !bag.Globals.ContainsKey("IM In"))
            return (bag.Int("IM In"), null);
        bag.Context = _engine.Context;
        try
        {
            var binding = bag.Bound("IM In");
            if (binding is OpenCvSharp.Mat image) return (-1, image);
            if (int.TryParse(Convert.ToString(binding, CultureInfo.InvariantCulture), out var slot) && slot is >= 0 and < 32)
                return (slot, null);
        }
        catch (InvalidOperationException) { } // The producer may not have run yet.
        return (-1, null);
    }

    public int GetSelectedPreviewIndex()
    {
        var bag = Algorithm.ParamBag.FromYaml(SelectedOperation?.ParametersRaw as YamlNode);
        var input = SelectedPreviewInput().Slot;
        if (SelectedOperation?.Driver == "CreateROI" && !bag.Bool("Output Selected Cloud"))
            return input;
        if (IsDeepLearningInspection(SelectedOperation?.Driver) && SelectedOperation.State is (OpState.Ok or OpState.Fail)
            && LastOpOutputs.TryGetValue(SelectedOperation.Uuid, out var report) && report.Get("InspectionCompleted") is true
            && report.Get("Image") is OpenCvSharp.Mat { IsDisposed: false })
            return bag.Int("IM Out", 1);
        var layers = SelectedOperation?.Layers ?? default;
        var output = layers.Output ?? bag.Int("IM Out", input);
        // 修改输出选择并不会马上执行。目标层可能仍是另一工具的图，不能把它当成当前检测结果。
        if (!UseNativeKernel && output != input && DriverCatalog.Get(SelectedOperation?.Driver)?.Is2D == true &&
            layers.Second == null && !Images.WrittenBy(output, SelectedOperation.Uuid))
            return input;
        var completed = SelectedOperation?.State == OpState.Ok || InspectionState(SelectedOperation) != null ||
            SelectedOperation?.State == OpState.Fail && Images.WrittenBy(output, SelectedOperation.Uuid);
        return completed && output >= 0 && (Images.Has(output) || Clouds.Get(output) != null) ? output : input;
    }

    public void DiscardInvalidParameterEdits()
    {
        if (!CanEdit || SelectedOperation == null)
            return;
        foreach (var key in _nodeDrafts.Keys.Where(k => k.Operation == SelectedOperation.Uuid).ToArray())
            _nodeDrafts.Remove(key);
        foreach (var key in _invalidParameters.Keys.Where(k => k.Uuid == SelectedOperation.Uuid).ToArray())
            _invalidParameters.Remove(key);
        LoadParams();
        IsDirty = HasParameterErrors || ProjectFile.Serialize(Programs) != _savedDocument;
    }

    /// <summary>运行到选中算子并刷新预览，复用主运行入口的取消、日志和生命周期约束。</summary>
    public async Task TestSelectedAsync()
    {
        if (IsMultiShotProject)
        {
            Status = MultiShotTestNotice;
            Log(Status, true);
            return;
        }
        if (!CanEdit || SelectedOperation == null || !ApplyParameters())
            return;
        var target = SelectedOperation;
        var operations = Operations.ToArray();
        if (!operations.Contains(target))
            return;
        if (!CheckBeforeRun(target)) return;
        using var cancellation = new CancellationTokenSource();
        _interactiveCancellation = cancellation;
        IsRunning = true;
        if (IsScriptTool(target.Driver)) ScriptOutputText = "";
        var scriptPrint = new Queue<string>();
        var scriptGate = new object();
        int scriptCharacters = 0, omitted = 0;
        void DispatchLog(string message, bool error)
        {
            if (IsScriptTool(target.Driver) && target.State == OpState.Running && message != null &&
                (target.Driver != "Lua" || !message.StartsWith("Lua：执行完成", StringComparison.Ordinal)))
                lock (scriptGate)
                {
                    var text = message.Length > 4096 ? message[..4096] + "…" : message;
                    scriptPrint.Enqueue(text);
                    scriptCharacters += text.Length;
                    while (scriptPrint.Count > 1024 || scriptCharacters > 262144)
                    {
                        scriptCharacters -= scriptPrint.Dequeue().Length;
                        omitted++;
                    }
                }
            Log(message, error);
        }
        var timer = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            _engine.InvalidateExecution();
            PrepareRun();
            Status = $"正在测试：{target.Name}";
            if (UseNativeKernel)
                await TestNativeAsync(target, DispatchLog, cancellation.Token);
            else
                await Task.Run(() => _engine.TestThrough(operations, target, DispatchLog, cancellation.Token));
            await OnUiAsync(() =>
            {
                RefreshGlobalVars();
                RefreshSelectedOutputs();
                if (target.Driver == "ES Device Acquire" && SelectedOperation == target)
                    SynchronizeParameterTree();
                if (IsScriptTool(target.Driver))
                    lock (scriptGate)
                    {
                        if (target.Driver == "CSharp" && target.IsFail && !string.IsNullOrWhiteSpace(target.ErrorMessage) &&
                            !scriptPrint.Any(line => line.Contains(target.ErrorMessage, StringComparison.Ordinal)))
                            scriptPrint.Enqueue(target.ErrorMessage);
                        ScriptOutputText = (omitted > 0 ? $"已省略 {omitted} 条较早输出\n" : "") + string.Join(Environment.NewLine, scriptPrint);
                    }
                RunTimeText = $"测试时间:{timer.Elapsed.TotalMilliseconds:0.000}ms";
                Status = cancellation.IsCancellationRequested ? "测试已停止" : DeepLearningInspectionSummary(target) ?? target.State switch
                {
                    OpState.Ok => $"{target.Name}：OK",
                    OpState.Fail => $"{target.Name}：{target.ErrorMessage}",
                    _ => $"{target.Name}未执行（检查前置步骤、分支与启用状态）"
                };
                ImageChanged?.Invoke(this, EventArgs.Empty);
            });
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { await OnUiAsync(() => { Status = "测试已停止"; Log(Status); }); }
        catch (Exception ex)
        {
            await OnUiAsync(() =>
            {
                Status = "测试失败：" + ex.Message;
                if (IsScriptTool(target.Driver)) ScriptOutputText = Status;
                Log(Status, true);
            });
        }
        finally { await EndInteractiveRunAsync(); }
    }

    private void RefreshSelectedOutputs(bool refreshPanel = true)
    {
        _selectedOutputsPending = false;
        SelectedOutputs.Clear();
        foreach (var row in ReadOutputRows(SelectedOperation)) SelectedOutputs.Add(row);
        OnPropertyChanged(nameof(SelectedResult));
        if (refreshPanel && _pinnedOperation != null)
            RefreshPinnedOutputs(SelectedOperation == _pinnedOperation ? SelectedOutputs : null);
    }

    private IEnumerable<VarRow> ReadOutputRows(Operation op)
    {
        if (op is not { Enabled: true, State: not OpState.Disabled }) yield break;
        if (UseNativeKernel && _nativeRawOutputs.TryGetValue(op.Uuid, out var raw)
            && raw.TryGetProperty("outputs", out var fields))
        {
            foreach (var field in fields.EnumerateArray())
                yield return VarRow.FromNative(field).ForOutput(op.Driver);
        }
        else if (_engine.Context.OpOutputs.TryGetValue(op.Uuid, out var output))
        {
            IEnumerable<KeyValuePair<string,object>> rows=output.All;
            if (op.Driver is DistancePair.Circles or DistancePair.Lines)
            {
                // Alias keys remain in VarPool for saved bindings, scripts and HMI.
                rows=rows.Where(row=>!IsPairAlias(row.Key,output))
                    .OrderBy(row=>row.Key switch {
                        "实际距离mm"=>0,"Distance"=>1,"Angle"=>2,"Gap" or "DistanceStart"=>3,"RimDistance" or "DistanceEnd"=>4,_=>5
                    });
            }
            foreach (var pair in rows)
                yield return VarRow.FromOwned(pair.Key, pair.Value,
                    signedHeight: op.Driver == "Seal Face Height" && pair.Key == "height_mm").ForOutput(op.Driver);
        }
    }

    private static string FormatOutput(object value)
    {
        if (value is ICollection collection)
            return $"{collection.Count} 项";
        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        return text.Length > 300 ? text[..300] + "…" : text;
    }
}

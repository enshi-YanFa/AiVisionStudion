using AiVisionStudio.Models;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public partial class MainViewModel
{
    private DeviceProfile _captureDevice;

    private static string CaptureHelp(string key) => key switch
    {
        "Device" => "选择工程中已配置的采集设备。",
        "IM Out" => "从此位置开始连续存放图像，最后一个可用位置为 IM31。",
        "TriggerMode" => "连续采集从相机图像流取图。软件触发由程序发送指令，硬件触发等待外部信号。",
        "TriggerSource" => "选择外部触发信号接入的线路，仅硬件触发时有效。",
        "TriggerActivation" => "上升沿为低电平变高，下降沿为高电平变低。",
        "TriggerSelector" => "单帧触发每次触发采集 1 张。行触发按行曝光。\n多帧触发只需 1 次信号，由相机完成整组连拍，需相机支持。",
        "ExposureUs" => "曝光时间越长，图像通常越亮。1000 μs 等于 1 ms。\n设置为 0 时保持相机当前曝光。自动曝光开启时手动值不生效。",
        "BurstCount" => "每次执行默认取 1 张，多张图像依次存入连续的输出位置。\n例如从 IM0 开始采集 5 张，输出为 IM0～IM4。",
        "BurstIntervalMs" => "上一张取图完成后，程序等待指定毫秒数再取下一张。相机内部连拍时由相机控制间隔。",
        "TimeoutMs" => "软件触发或连续采集时的取图超时，范围 100～60000 ms。硬件触发等待外部信号时可手动停止。",
        "Gain" => "提高增益可提高亮度，也可能放大噪声。范围和单位取决于相机。",
        "ExposureAuto" or "GainAuto" => "连续模式由相机自动调节。保持模式不主动开启自动调节，指定手动值时会关闭对应自动功能。",
        "TriggerDelay" => "触发信号与曝光开始之间的延迟，单位为微秒。",
        "FrameRate" => "设置相机采集帧率上限。实际帧率还受曝光时间、触发频率及传输速度影响。",
        "BlackLevel" => "设置相机黑电平偏移，范围由相机决定。",
        _ => null
    };

    private void ResetCaptureParameter(ParameterNode node)
    {
        if (!CanEdit || !node.CanEditValue || node.OperationId != SelectedOperation?.Uuid ||
            SelectedOperation?.Driver != "ES Device Acquire" || !AllParameterNodes.Contains(node) ||
            GetChild(SelectedOperation.ParametersRaw as YamlMappingNode, "value") is not YamlMappingNode values) return;
        // 删除覆盖项，后续修改设备配置时仍能同步。保留其他参数及其绑定。
        if (GetChild(values, node.Name) != null)
        {
            BeforeEdit();
            values.Children.Remove(node.Name);
        }
        _nodeDrafts.Remove((node.OperationId, NodePathKey(node)));
        _invalidParameters.Remove((node.OperationId, node.Name));
        SelectedOperation.RuntimeSummary = "";
        AfterEdit();
        LoadParams();
        Status = $"已恢复{node.DisplayName}";
    }

    private void RefreshCaptureFields(string trigger, YamlMappingNode saved)
    {
        var fields = AllParameterNodes.Where(n => n.Parent == null).ToDictionary(n => n.Name);
        if (_captureDevice?.IsAreaCamera != true || !fields.TryGetValue("BurstCount", out var count)) return;
        foreach (var field in fields.Values.Where(n => n.ResetCaptureField != null))
            field.CaptureOverride = GetChild(saved, field.Name) != null;
        count.FieldHint = "";
        var delay = fields["BurstIntervalMs"];
        var output = fields["IM Out"];
        bool valid = int.TryParse(count.Value, out int frames) && !count.HasError && !count.IsBound;
        if (valid && frames is < 1 or > 32)
        {
            count.Error = "采集数量应为 1～32 张。";
            valid = false;
        }
        bool multi = valid && frames > 1;
        bool continuous = trigger == "连续";
        bool burst = !continuous && fields.GetValueOrDefault("TriggerSelector")?.Value == "FrameBurstStart";
        delay.IsVisible = delay.HasError || (multi && !burst && trigger != null);
        output.FieldHint = "";
        if (valid && !output.IsBound && int.TryParse(output.Value, out int start))
        {
            if (frames > 32 - start)
                count.Error = $"从 IM{start} 起最多可输出 {32-start} 张，请减少数量或调低起始位置。";
            else
                output.FieldHint = multi ? $"输出范围  IM{start} ～ IM{start + frames - 1}" : $"输出图像  IM{start}";
        }
        if (trigger == null)
        {
            if (multi) count.Error = "线扫每次输出一幅完整图像，请将采集数量设为 1。";
            return;
        }
        fields["TriggerSource"].IsEnabled &= trigger == "硬触发";
        var edge = fields["TriggerActivation"];
        edge.IsVisible = trigger == "硬触发";
        edge.IsEnabled &= trigger == "硬触发";
        var selector = fields["TriggerSelector"];
        selector.IsVisible = !continuous;
        selector.IsEnabled &= !continuous;
        selector.FieldHint = burst && multi ? "帧间隔由相机控制" : "";
        if (valid && !count.HasError && !continuous && !selector.IsBound && !fields["TriggerMode"].IsBound)
        {
            string source = trigger == "硬触发" ? "外部信号" : "软件触发";
            count.FieldHint = selector.Value switch
            {
                "FrameBurstStart" when multi => $"{source} 1 次，相机连拍 {frames} 张",
                "FrameStart" when trigger == "软触发" && multi => $"软件触发 {frames} 次，每次采集 1 张",
                "FrameStart" when !multi => $"{source} 1 次，采集 1 张",
                _ => ""
            };
        }
        if (multi && !continuous && !burst && !selector.IsBound)
        {
            if (selector.Value == "LineStart")
                selector.Error = "行触发不支持整组连拍，请更改触发方式或改为单帧采集。";
            else if (trigger == "硬触发")
                selector.Error = "硬件触发采集多张时，请选择多帧触发，或将采集数量设为 1。";
        }
        var available = CameraAdjustments.Available(_captureDevice);
        foreach (var option in fields.Values.Where(n => n.Specification?.Field == "advance"))
        {
            if (option.Name == "TimeoutMs")
            {
                option.FieldHint = trigger == "硬触发" ? "等待外部触发信号时，可点击停止退出" :
                    available == null ? "连接或测试相机后显示支持的高级选项" : "";
                continue;
            }
            bool configured = !string.IsNullOrWhiteSpace(option.Value) && option.Value != "保持";
            option.IsVisible = configured || option.HasError || available?.Contains(option.Name) == true;
            if (!option.IsEnum)
                option.FieldHint = option.Name == "FrameRate" ? "留空保持，0 关闭限制" : "留空保持原设置";
        }
        var exposure = fields["ExposureUs"];
        bool automatic = fields.GetValueOrDefault("ExposureAuto")?.Value == "连续";
        exposure.IsEnabled &= !automatic || exposure.HasError;
        exposure.FieldHint = automatic ? "自动曝光已开启" :
            double.TryParse(exposure.Value, out var us) && us == 0 ? "保持相机当前曝光" : "";
        if (fields.TryGetValue("Gain", out var gain))
            gain.IsEnabled &= fields.GetValueOrDefault("GainAuto")?.Value != "连续" || gain.HasError;
        if (fields.TryGetValue("TriggerDelay", out var triggerDelay))
            triggerDelay.IsVisible &= !continuous || triggerDelay.HasError;
        var sections = new HashSet<string>();
        foreach (var option in fields.Values.Where(n => n.Specification?.Field == "advance"))
        {
            string title = option.Name switch
            {
                "TimeoutMs" => "采集等待",
                "TriggerDelay" or "FrameRate" => "触发与帧率",
                _ => "曝光与图像"
            };
            option.SectionTitle = option.IsVisible && sections.Add(title) ? title : null;
        }
    }

    private static string CaptureOutputLabel(string key) => key switch
    {
        "Width" => "图像宽度", "Height" => "图像高度", "BurstCount" => "采集帧数",
        "IM Out" => "起始输出图像", "Device" => "设备", "PointCount" => "点数",
        "CaptureElapsedMs" => "采集总耗时 (ms)", "CameraPrepareMs" => "相机准备耗时 (ms)",
        "FrameWaitMs" => "等待图像耗时 (ms)", "FrameCopyMs" => "图像复制耗时 (ms)",
        "FrameHandoffMs" => "图像交接耗时 (ms)", "MaxCaptureElapsedMs" => "最大采集耗时 (ms)",
        "TimedCaptureCount" => "计时采集次数", _ => key
    };
}

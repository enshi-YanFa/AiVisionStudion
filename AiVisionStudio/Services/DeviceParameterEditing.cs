using System.Globalization;
using AiVisionStudio.Models;
using AiVisionStudio.Algorithm.Impl;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public partial class MainViewModel
{
    // 早期版本创建采集和通信节点时共用字段集合。原始 YAML 保留，表单只列出该节点接受的字段。
    private static bool IsUnusedDeviceField(string driver, string name) =>
        driver == "ES Device Acquire" && name is "Action" or "Request" or "Value"
        || driver == "ES Device Exchange" && name == "IM Out";

    /// <summary>用名称显示设备，新选择写回稳定 ID，同时能打开使用设备名绑定的旧配方。</summary>
    private void AddStudioDeviceChoices(ParameterNode node)
    {
        foreach (var device in ReadDevices().Where(d => d.Enabled))
        {
            if (SelectedOperation.Driver == MultiShotSession.Trigger && device.Protocol != "Modbus TCP") continue;
            if (SelectedOperation.Driver == SerialLightOp.DriverName &&
                (node.Name == "Camera" ? device.Protocol is not ("海康 MVS" or "USB / DirectShow")
                    : device.Protocol != "串口" || device.Light == null))
                continue;
            if (SelectedOperation.Driver == "ES Sszn Parameter" && device.Protocol != "深视3D")
                continue;
            if (SelectedOperation.Driver == "ES Device Acquire" && device.Protocol is not
                ("图像文件" or "点云 PCD" or "USB / DirectShow" or "海康 MVS" or "深视3D" or "SDK 适配器"))
                continue;
            node.Options.Add(new OptionItem
            {
                Value = node.Value == device.Name ? device.Name : device.Id,
                Label = $"{device.Name} · {device.Protocol}"
            });
        }
        if (node.Value.Length > 0 && node.Options.All(o => o.Value != node.Value))
            node.Options.Add(new OptionItem { Value = node.Value, Label = $"设备不可用（{node.Value}）" });
    }

    private SsznParameterDefinition CurrentSsznParameter()
    {
        var key = Params.FirstOrDefault(p => p.Name == "Parameter")?.Value;
        return SsznParameterCatalog.All.FirstOrDefault(p => p.Key == key || p.Name == key);
    }

    /// <summary>按当前条目的范围或枚举构造写值编辑器，避免修改全局驱动定义。</summary>
    private ParamSpec SsznValueSpec(ParamSpec original)
    {
        var definition = CurrentSsznParameter();
        return new ParamSpec
        {
            Name = "Value", DisplayName = "写入值", Field = "basic", Depends = original?.Depends,
            Type = definition?.Options.Count > 0 ? "enum" : "int",
            Minimum = definition?.Minimum, Maximum = definition?.Maximum
        };
    }

    private bool AddSsznChoices(ParameterNode node)
    {
        switch (node.Name)
        {
            case "Action":
                node.Options.Add(new OptionItem { Value = "Read", Label = "读取参数" });
                node.Options.Add(new OptionItem { Value = "Write", Label = "写入参数" });
                return true;
            case "Parameter":
                foreach (var definition in SsznParameterCatalog.All)
                    node.Options.Add(new OptionItem { Value = node.Value == definition.Name ? definition.Name : definition.Key, Label = definition.Name });
                return true;
            case "Value" when CurrentSsznParameter() is { } parameter:
                foreach (var option in parameter.Options)
                    node.Options.Add(new OptionItem { Value = option.Value.ToString(CultureInfo.InvariantCulture), Label = option.Label });
                return true;
            default:
                return false;
        }
    }

    
    private void ValidateSsznWriteValue(string value)
    {
        var definition = CurrentSsznParameter() ?? throw new FormatException("请选择有效的深视参数");
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            throw new FormatException("写入值须为整数");
        try { definition.Validate(number); }
        catch (ArgumentException error) { throw new FormatException(error.Message, error); }
    }

    /// <summary>切换参数时用新参数的首个合法值初始化写入框，与选择变更一起保存和撤销。</summary>
    private bool UpdateSsznDependentValue(string name, string value, YamlMappingNode values)
    {
        if (SelectedOperation.Driver != "ES Sszn Parameter" || name is not ("Parameter" or "Action"))
            return false;
        if (name == "Parameter" && CurrentSsznParameter() is { } definition)
        {
            int first = definition.Options.Count > 0 ? definition.Options[0].Value : definition.Minimum;
            values.Children[new YamlScalarNode("Value")] = new YamlScalarNode(first.ToString(CultureInfo.InvariantCulture));
        }
        // 切换项目或从写改读后，之前未通过校验的输入已经不适用。
        if (name == "Parameter" || value == "Read")
        {
            _invalidParameters.Remove((SelectedOperation.Uuid, "Value"));
            foreach (var node in AllParameterNodes.Where(n => n.Parent == null && n.Name == "Value"))
                _nodeDrafts.Remove((node.OperationId, NodePathKey(node)));
        }
        return true;
    }
}

using System.Globalization;
using AiVisionStudio.Services;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>流程中独立的深视控制器参数步骤。输出值取自设备回读，以供后续判断或绑定。</summary>
public sealed class SsznParameterOp : IOperator
{
    public const string DriverName = "ES Sszn Parameter";
    public string Driver => DriverName;

    public bool Run(OpContext ctx, ParamBag parameters)
    {
        var device = DeviceAcquireOp.Device(ctx, parameters);
        if (device.Protocol != "深视3D")
            throw new ArgumentException("此步骤需要深视3D控制器：" + device.Name);
        var definition = SsznParameterCatalog.Get(parameters.Str("Parameter"));
        var token = ctx.CancellationToken;
        var action = parameters.Str("Action", "Read");
        var result = action switch
        {
            "Read" => Sszn3DService.ReadParameterAsync(device, ctx.ProjectDir, definition.Key, token).GetAwaiter().GetResult(),
            "Write" => Sszn3DService.WriteParameterAsync(device, ctx.ProjectDir, definition.Key,
                GetWriteValue(parameters), token).GetAwaiter().GetResult(),
            _ => throw new ArgumentException("未知深视参数操作：" + action)
        };
        if (result.IsCanceled) return false;
        ctx.Log(result.Message, !result.Success);
        if (!result.Success) return false;
        ctx.Vars.Set("Device", device.Name);
        ctx.Vars.Set("Parameter", definition.Key);
        ctx.Vars.Set("Value", result.Value.Value);
        ctx.Vars.Set("Display", definition.Format(result.Value.Value));
        return true;
    }

    // 无效文本和缺失绑定都不能回退成 0，0 对多种设备枚举是有效的写入命令。
    private static int GetWriteValue(ParamBag parameters)
    {
        var text = Convert.ToString(parameters.Raw("Value"), CultureInfo.InvariantCulture);
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            throw new ArgumentException("深视参数写入值必须是有效整数");
        return value;
    }
}

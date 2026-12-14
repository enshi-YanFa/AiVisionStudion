using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>解析上游的图像绑定或 IM 槽位，在推理前清除该工具的上一帧结果。</summary>
internal static class DeepLearningInput
{
    internal static Mat Prepare(OpContext context, ParamBag parameters, int output, out string inputName)
    {
        WeldInspectionDisplay.Range(output, 0, 31, "结果窗口");
        Mat source;
        try { source = ResolveImage(context, parameters, out inputName); }
        catch
        {
            ClearResult(context, output);
            throw;
        }
        if (context.Images.Get(output) is { } destination && source.Data == destination.Data)
            throw new ArgumentException("输入图像与结果图像需要使用不同的窗口");
        ClearResult(context, output);
        return source;
    }

    internal static void ClearResult(OpContext context, int output)
    {
        context.ClearCaptureSlot(output);
        context.NativeOverlays.RemoveAll(overlay => overlay.ViewIndex == output);
    }

    private static Mat ResolveImage(OpContext context, ParamBag parameters, out string inputName)
    {
        const string input = "IM In";
        if (parameters.Bindings.TryGetValue(input, out var link)
            && context.OpOutputs.TryGetValue(link.Uuid, out var upstream)
            && upstream.Get("Result") is false && !upstream.TryGet(link.Var, out _)
            && upstream.Get("Message") is string reason && reason.Length > 0)
            throw new InvalidOperationException("输入图像的上游工具失败：" + reason);

        object value = parameters.Has(input) ? parameters.Raw(input) : 0;
        if (value is Mat image)
        {
            inputName = "绑定图像";
            if (image.IsDisposed || image.Empty()) throw new InvalidOperationException("绑定的输入图像为空或已释放");
            return image;
        }
        if (value is not (byte or short or int or long or string) || !int.TryParse(value.ToString(), out int slot)
            || slot is < 0 or > 31)
            throw new ArgumentException("输入图像应绑定图像输出或有效的 IM 窗口编号（0–31）");
        inputName = $"IM{slot}";
        return context.Images.Get(slot) ?? throw new InvalidOperationException($"IM{slot} 缺少待检测图像");
    }

}

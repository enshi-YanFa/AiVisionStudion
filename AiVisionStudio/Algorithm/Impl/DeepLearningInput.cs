using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>解析上游的图像绑定或 IM 槽位，在推理前清除该工具的上一帧结果。</summary>
internal static class DeepLearningInput
{
    internal static int ResultSlot(ParamBag parameters)
    {
        var value = parameters.Has("IM Out") ? parameters.Raw("IM Out") : 1;
        if (!TryReadSlot(value, out var slot))
            throw new ArgumentException("请选择有效的检测结果窗口（IM0–IM31）");
        return slot;
    }

    internal static Mat Prepare(OpContext context, ParamBag parameters, int output, out string inputName)
    {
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
        if (!TryReadSlot(value, out int slot))
            throw new ArgumentException("输入图像应绑定图像输出或有效的 IM 窗口编号（0–31）");
        inputName = $"IM{slot}";
        var source = context.Images.Get(slot);
        if (source == null || source.IsDisposed || source.Empty())
            throw new InvalidOperationException($"IM{slot} 缺少待检测图像");
        return source;
    }

    private static bool TryReadSlot(object value, out int slot)
        => int.TryParse(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture), out slot)
            && slot is >= 0 and < 32;
}

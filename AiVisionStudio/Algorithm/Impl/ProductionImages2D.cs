using System.Collections;
using AiVisionStudio.Services;

namespace AiVisionStudio.Algorithm.Impl;

internal static class ProductionImages2D
{
    /// <summary>归档图统一绘制判定，渲染图额外合成当前结果窗口的矢量标注。</summary>
    public static void Write(OpContext ctx, int slot, bool rendered, int jpegQuality, string path, ProductionImageCaption caption, CancellationToken token, int divisor)
    {
        token.ThrowIfCancellationRequested();
        var image = ctx.Images.Get(slot) ?? throw new InvalidOperationException($"{(rendered ? "结果图" : "原图")} IM{slot} 为空");
        var overlays = rendered ? ctx.NativeOverlays.Where(o => o.ViewIndex == slot || o.ViewIndex < 0).ToArray() : [];
        if (overlays.Length == 0 && caption.Blocks.Count == 0) caption = null;
        ResultImageWriter2D.Write(image, overlays, path, jpegQuality, token, caption, archiveJpeg: true, divisor: divisor);
        token.ThrowIfCancellationRequested();
    }

    /// <summary>读取图片标注使用的唯一缺陷类型。</summary>
    public static string[] ReadDefectTypes(object candidates)
    {
        if (candidates is not IEnumerable rows || candidates is string or IReadOnlyDictionary<string, object>)
            throw new ArgumentException("绑定的 2D 缺陷列表无效，请选择 Candidates 数组");
        var labels = new List<string>();
        foreach (var item in rows)
        {
            if (item is not IReadOnlyDictionary<string, object> row)
                throw new ArgumentException("2D 缺陷列表中的条目无效，请选择 Candidates 数组");
            var label = row.GetValueOrDefault("ClassName") ?? row.GetValueOrDefault("DefectType") ??
                row.GetValueOrDefault("Kind") ?? row.GetValueOrDefault("Label");
            labels.Add(label is string text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : "未分类");
        }
        return labels.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}

using System.Collections;
using System.Globalization;
using AiVisionStudio.Services;

namespace AiVisionStudio.Algorithm.Impl;

internal static class ProductionImages2D
{
    /// <summary>原图直接编码；渲染图保留算子绘制的像素，并合成当前结果窗口的矢量标注。</summary>
    public static void Write(OpContext ctx, int slot, bool rendered, int jpegQuality, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var image = ctx.Images.Get(slot) ?? throw new InvalidOperationException($"{(rendered ? "结果图" : "原图")} IM{slot} 为空");
        var overlays = rendered ? ctx.NativeOverlays.Where(o => o.ViewIndex == slot || o.ViewIndex < 0).ToArray() : [];
        ResultImageWriter2D.Write(image, overlays, path, jpegQuality, token);
        token.ThrowIfCancellationRequested();
    }

    /// <summary>只比较检测算子实际给出的面积。只绑定到框、缺少面积或混合不同单位时，NG 由归档工具放入未分类目录。</summary>
    public static IReadOnlyList<ArchiveDefect> ReadDefects(object candidates)
    {
        if (candidates is null or string) return [];
        IEnumerable rows = candidates is IReadOnlyDictionary<string,object> single ? new[] { single }
            : candidates as IEnumerable ?? Array.Empty<object>();
        var defects = new List<ArchiveDefect>();
        string commonArea = null;
        foreach (var item in rows)
        {
            if (item is not IReadOnlyDictionary<string,object> row) return [];
            string areaKey = row.ContainsKey("AreaPixels") ? "AreaPixels" : row.ContainsKey("AreaMm2") ? "AreaMm2" : "Area";
            if (commonArea != null && commonArea != areaKey) return [];
            if (!row.TryGetValue(areaKey, out var areaValue) ||
                !double.TryParse(Convert.ToString(areaValue, CultureInfo.InvariantCulture), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out double area) || !double.IsFinite(area) || area <= 0) return [];
            commonArea = areaKey;
            var label = row.GetValueOrDefault("ClassName") ?? row.GetValueOrDefault("DefectType") ??
                row.GetValueOrDefault("Kind") ?? row.GetValueOrDefault("Label");
            var name = label as string;
            defects.Add(new ArchiveDefect(string.IsNullOrWhiteSpace(name) ? "未分类" : name, area));
        }
        return defects;
    }
}

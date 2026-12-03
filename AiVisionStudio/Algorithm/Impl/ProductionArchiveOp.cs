using System.Globalization;
using System.IO;
using AiVisionStudio.Services;
using AiVisionStudio.Views;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>按配方选择的图像窗口，将每次过站的原图或渲染结果归档为一张 JPG。</summary>
public sealed class ProductionArchiveOp : IOperator
{
    public string Driver => "Production Archive";

    public bool Run(OpContext ctx, ParamBag parameters)
    {
        var directory = ctx.ResolveOutputPath(parameters.Str("Directory", "./生产存图"));
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("请选择归档目录");
        var barcode = parameters.TextValue("Barcode");
        if (string.IsNullOrWhiteSpace(barcode)) throw new ArgumentException("请填写电芯条码，或绑定读码工具的 Text 输出");
        bool isOk = parameters.Raw("State") switch
        {
            bool passed => passed,
            string text when string.Equals(text.Trim(), "OK", StringComparison.OrdinalIgnoreCase) => true,
            string text when string.Equals(text.Trim(), "NG", StringComparison.OrdinalIgnoreCase) => false,
            _ => throw new ArgumentException("请绑定本件检测判定，支持 OK、NG 或合格布尔值")
        };
        var capturedAt = ctx.FrameStartedAt;
        var time = parameters.Raw("Station Time");
        if (time is DateTimeOffset stamp) capturedAt = stamp;
        else if (time is DateTime local) capturedAt = new DateTimeOffset(local);
        else if (time is string s && !string.IsNullOrWhiteSpace(s))
        {
            if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal, out capturedAt))
                throw new ArgumentException("过站时间格式无效，请使用带日期的 ISO 时间");
        }
        else if (parameters.Bindings.ContainsKey("Station Time") || parameters.Globals.ContainsKey("Station Time") || time is not (null or string))
            throw new ArgumentException("绑定的过站时间无效");

        var mode = parameters.Str("Mode", "2D");
        if (mode is not ("2D" or "3D")) throw new ArgumentException("存图模式应为 2D 或 3D");
        int quality = parameters.Int("JPEG Quality", 90);
        if (quality is < 1 or > 100) throw new ArgumentOutOfRangeException("JPEG Quality", "JPEG 质量范围为 1 至 100");
        bool rendered = parameters.Bool("Save Rendered", true);
        int slot = rendered ? parameters.Int("Result IM", 1) : parameters.Int("Raw IM", 0);
        string role = rendered ? "结果图.jpg" : "原图.jpg";
        var candidates = parameters.Raw("Defects");
        var defects = candidates is null or "" ? Array.Empty<ArchiveDefect>() : ProductionImages2D.ReadDefects(candidates);
        string retention = parameters.Str("Retention Mode", "Time");
        const long bytesPerGb = 1L << 30;
        long maxBytes = 10 * bytesPerGb;
        if (retention == "Capacity")
        {
            double gb = parameters.Dbl("Max Size GB", parameters.Has("Max Size GB") ? double.NaN : 10);
            double bytes = gb * bytesPerGb;
            if (!double.IsFinite(bytes) || bytes < 1 || bytes >= (double)long.MaxValue)
                throw new ArgumentOutOfRangeException("Max Size GB", "归档容量上限须为有效正数（GB），且至少能容纳 1 字节");
            maxBytes = (long)bytes;
        }
        var options = new ProductionArchiveOptions(directory, parameters.Int("Retention Days", 10),
            parameters.Int("Day Start Hour", 8), parameters.Int("Night Start Hour", 20), retention, maxBytes);
        var file = ProductionArchive.Save(options, capturedAt.ToLocalTime(), barcode, isOk, defects, role, path =>
        {
            if (mode == "3D")
                CloudArchiveImages.Write(ctx, slot, parameters.Int("Raw IM", 0), rendered, quality, path, ctx.CancellationToken);
            else
                ProductionImages2D.Write(ctx, slot, rendered, quality, path, ctx.CancellationToken);
        }, ctx.CancellationToken);

        ctx.Vars.Set("Saved File", file);
        ctx.Vars.Set("Raw File", rendered ? "" : file);
        ctx.Vars.Set("Result File", rendered ? file : "");
        // Version 1 recipes can still read their retired output bindings; an empty path means no cloud was saved.
        if (ctx.OperationVersion == 1)
        {
            ctx.Vars.Set("Raw Cloud File", "");
            ctx.Vars.Set("Result Cloud File", "");
        }
        ctx.Vars.Set("Directory", Path.GetDirectoryName(file));
        ctx.Log("生产存图完成：" + file, false);
        var warning = ProductionArchive.TakeMaintenanceWarning(directory);
        if (!string.IsNullOrEmpty(warning))
        {
            ctx.Vars.Set("Warning", true);
            ctx.Vars.Set("Message", warning);
            ctx.Log(warning, false);
        }
        return true;
    }
}

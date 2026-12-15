using System.Globalization;
using System.IO;
using AiVisionStudio.Services;
using AiVisionStudio.Views;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>按配方选择的图像窗口，将每次过站的原图或渲染结果归档为一张 JPG。</summary>
public sealed class ProductionArchiveOp : IOperator
{
    private const string ArchiveFolderName = "生产存图";
    public string Driver => "Production Archive";

    internal static (string Mode, bool Rendered, int Slot) ReadImageSelection(ParamBag parameters)
    {
        string mode = parameters.Str("Mode", "2D");
        bool rendered = parameters.Bool("Save Rendered", true);
        int slot = rendered ? parameters.Int("Result IM", 1) : parameters.Int("Raw IM", 0);
        return (mode, rendered, slot);
    }

    public bool Run(OpContext ctx, ParamBag parameters)
    {
        var (mode, rendered, slot) = ReadImageSelection(parameters);
        if (mode is not ("2D" or "3D")) throw new ArgumentException("存图模式应为 2D 或 3D");
        bool is3D = mode == "3D";
        string[] defectTypes = [];
        double height = 0;
        if (is3D)
        {
            var measurement = ReadRequiredBinding(parameters, "Height Difference", "3D 存图必须绑定 3D 高度差（mm）");
            if (measurement is not (sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal)
                || !double.IsFinite(height = Convert.ToDouble(measurement, CultureInfo.InvariantCulture)))
                throw new ArgumentException("绑定的 3D 高度差必须是有效数值（mm）");
        }
        else
        {
            var candidates = ReadRequiredBinding(parameters, "Defects", "2D 存图必须绑定缺陷列表（Candidates）");
            defectTypes = ProductionImages2D.ReadDefectTypes(candidates);
        }

        var configuredDirectory = parameters.Str("Directory", "./" + ArchiveFolderName);
        // The default is relative to the project, which may already live inside 生产存图.
        if ((Path.TrimEndingDirectorySeparator(configuredDirectory) is ArchiveFolderName or "./" + ArchiveFolderName or @".\" + ArchiveFolderName) &&
            string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(ctx.ProjectDir)), ArchiveFolderName, StringComparison.OrdinalIgnoreCase))
            configuredDirectory = ".";
        var directory = ctx.ResolveOutputPath(configuredDirectory);
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("请选择归档目录");
        bool hasBarcodeBinding = parameters.Bindings.ContainsKey("Barcode") || parameters.Globals.ContainsKey("Barcode");
        var barcode = hasBarcodeBinding ? parameters.TextValue("Barcode").Trim() : "";
        if (barcode.Length == 0) barcode = "无条码";
        bool isOk = parameters.Raw("State") switch
        {
            bool passed => passed,
            string text when string.Equals(text.Trim(), "OK", StringComparison.OrdinalIgnoreCase) => true,
            string text when string.Equals(text.Trim(), "NG", StringComparison.OrdinalIgnoreCase) => false,
            _ => throw new ArgumentException("请绑定本件检测判定，支持 OK、NG 或合格布尔值")
        };
        string captionDetail = barcode;
        if (is3D)
            captionDetail += "\n3D 高度差：" + height.ToString("F3", CultureInfo.InvariantCulture) + " mm";
        else if (!isOk)
            captionDetail += "\n缺陷类型：" + (defectTypes.Length == 0 ? "未分类" : string.Join("、", defectTypes));
        var caption = new ProductionImageCaption(isOk, captionDetail);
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

        int quality = parameters.Int("JPEG Quality", 90);
        if (quality is < 1 or > 100) throw new ArgumentOutOfRangeException("JPEG Quality", "JPEG 质量范围为 1 至 100");
        string role = rendered ? "结果图.jpg" : "原图.jpg";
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
        var file = ProductionArchive.Save(options, capturedAt.ToLocalTime(), barcode, mode, isOk, role, path =>
        {
            if (is3D)
                CloudArchiveImages.Write(ctx, slot, parameters.Int("Raw IM", 0), rendered, quality, path, caption, ctx.CancellationToken);
            else
                ProductionImages2D.Write(ctx, slot, rendered, quality, path, caption, ctx.CancellationToken);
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

    private static object ReadRequiredBinding(ParamBag parameters, string field, string message)
    {
        if (!parameters.Bindings.ContainsKey(field) && !parameters.Globals.ContainsKey(field))
            throw new ArgumentException(message);
        return parameters.Bound(field);
    }
}

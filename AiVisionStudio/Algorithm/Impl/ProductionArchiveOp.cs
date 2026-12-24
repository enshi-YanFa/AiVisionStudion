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
        var fields = new ArchiveFields(parameters);
        if (!fields.ShouldSave)
        {
            SetOutputs(ctx, "", rendered);
            ctx.Log("未满足存图条件，已跳过本件", false);
            return true;
        }
        var capturedAt = fields.CaptureTime(ctx.FrameStartedAt);

        var configuredDirectory = parameters.Str("Directory", "./" + ArchiveFolderName);
        // The default is relative to the project, which may already live inside 生产存图.
        if ((Path.TrimEndingDirectorySeparator(configuredDirectory) is ArchiveFolderName or "./" + ArchiveFolderName or @".\" + ArchiveFolderName) &&
            string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(ctx.ProjectDir)), ArchiveFolderName, StringComparison.OrdinalIgnoreCase))
            configuredDirectory = ".";
        var directory = ctx.ResolveOutputPath(configuredDirectory);
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("请选择归档目录");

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
        var schedule = ArchiveSchedule.Read(parameters);
        var options = new ProductionArchiveOptions(directory, parameters.Int("Retention Days", 10),
            RetentionMode: retention, MaxBytes: maxBytes)
        {
            Schedule = schedule,
            DirectDirectory = parameters.Bool("Direct Directory", false)
        };
        var shift = schedule.At(capturedAt);
        var (caption, stem) = fields.Render(capturedAt, mode, Path.GetFileNameWithoutExtension(role), shift);
        var file = ProductionArchive.SaveImage(options, capturedAt, mode, fields.Passed, role, stem, path =>
        {
            if (is3D)
                CloudArchiveImages.Write(ctx, slot, parameters.Int("Raw IM", 0), rendered, quality, path, caption, ctx.CancellationToken);
            else
                ProductionImages2D.Write(ctx, slot, rendered, quality, path, caption, ctx.CancellationToken);
        }, ctx.CancellationToken);

        SetOutputs(ctx, file, rendered);
        ctx.Log("生产存图完成：" + file, false);
        var warning = ProductionArchive.TakeMaintenanceWarning(directory, options.DirectDirectory);
        if (!string.IsNullOrEmpty(warning))
        {
            ctx.Vars.Set("Warning", true);
            ctx.Vars.Set("Message", warning);
            ctx.Log(warning, false);
        }
        return true;
    }

    private static void SetOutputs(OpContext ctx, string file, bool rendered)
    {
        ctx.Vars.Set("Saved File", file);
        ctx.Vars.Set("Raw File", rendered ? "" : file);
        ctx.Vars.Set("Result File", rendered ? file : "");
        ctx.Vars.Set("Directory", Path.GetDirectoryName(file) ?? "");
        if (ctx.OperationVersion == 1)
        {
            ctx.Vars.Set("Raw Cloud File", "");
            ctx.Vars.Set("Result Cloud File", "");
        }
    }
}

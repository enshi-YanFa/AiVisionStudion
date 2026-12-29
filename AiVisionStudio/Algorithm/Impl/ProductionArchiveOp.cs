using System.Diagnostics;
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

    internal static string ResolveDirectory(OpContext ctx, ParamBag parameters)
    {
        var configured = parameters.Str("Directory", "./" + ArchiveFolderName);
        // Some projects already live inside the default archive directory.
        if ((Path.TrimEndingDirectorySeparator(configured) is ArchiveFolderName or "./" + ArchiveFolderName or @".\" + ArchiveFolderName) &&
            string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(ctx.ProjectDir)), ArchiveFolderName, StringComparison.OrdinalIgnoreCase))
            configured = ".";
        var directory = ctx.ResolveOutputPath(configured);
        return string.IsNullOrWhiteSpace(directory) ? throw new ArgumentException("请选择归档目录") : directory;
    }

    public bool Run(OpContext ctx, ParamBag parameters)
    {
        var (mode, rendered, slot) = ReadImageSelection(parameters);
        if (mode is not ("2D" or "3D")) throw new ArgumentException("存图模式应为 2D 或 3D");
        bool is3D = mode == "3D";
        SetOutputs(ctx, "", rendered);
        ctx.Vars.Set("Warning", false);
        ctx.Vars.Set("Message", "");
        var fields = new ArchiveFields(parameters);
        var product = ctx.Inspection?.Product;
        if (!fields.ShouldSave)
        {
            product?.RecordStation(mode, fields.Passed, null, fields.TraceFields());
            ctx.Log("未满足存图条件，已跳过本件", false);
            return true;
        }
        var capturedAt = fields.CaptureTime(ctx.FrameStartedAt);

        var directory = ResolveDirectory(ctx, parameters);
        var retention = ProductionArchivePlan.Retention.Read(parameters);
        bool direct = parameters.Bool("Direct Directory");
        ctx.DeviceRuntime?.ArchivePlan?.Register(directory, direct, retention);

        int quality = parameters.Int("JPEG Quality", 90);
        if (quality is < 1 or > 100) throw new ArgumentOutOfRangeException("JPEG Quality", "JPEG 质量范围为 1 至 100");
        int divisor = ImageSaveScale.ReadDivisor(parameters, fields.Passed);
        string role = rendered ? "结果图.jpg" : "原图.jpg";
        var settings = StudioSettings.Current;
        const long bytesPerGb = 1L << 30;
        var schedule = ArchiveSchedule.Read(parameters);
        var options = new ProductionArchiveOptions(directory, retention.Days,
            RetentionMode: retention.Mode, MaxBytes: retention.Bytes)
        {
            Schedule = schedule,
            UseSharedCapacity = retention.Shared,
            ReserveBytes = settings.ArchiveReserveGiB * bytesPerGb,
            WarningBytes = settings.ArchiveWarningGiB * bytesPerGb,
            DirectDirectory = direct
        };
        var shift = schedule.At(capturedAt);
        var (caption, stem) = fields.Render(capturedAt, mode, Path.GetFileNameWithoutExtension(role), shift);
        var traceFields = product != null ? fields.TraceFields() : null;
        if (product != null) stem = product.ImageStem(mode, fields.Passed);
        var saveStarted = Stopwatch.GetTimestamp();
        var file = ProductionArchive.SaveImage(options, capturedAt, mode, fields.Passed, role, stem, path =>
        {
            if (is3D)
                CloudArchiveImages.Write(ctx, slot, parameters.Int("Raw IM", 0), rendered, quality, path, caption, ctx.CancellationToken, divisor);
            else
                ProductionImages2D.Write(ctx, slot, rendered, quality, path, caption, ctx.CancellationToken, divisor);
        }, ctx.CancellationToken, out long writtenBytes, traceImage: product != null);

        double saveMs = Stopwatch.GetElapsedTime(saveStarted).TotalMilliseconds;
        SetOutputs(ctx, file, rendered);
        product?.RecordStation(mode, fields.Passed, file, traceFields);
        ctx.DeviceRuntime?.RunHealth?.RecordArchive(directory, writtenBytes, options.DirectDirectory, product != null, mode, saveMs);
        ctx.Log("生产存图完成：" + file, false);
        var warning = ProductionArchive.ReadWarnings(directory, options.DirectDirectory, out bool log);
        if (warning != null)
        {
            ctx.Vars.Set("Warning", true);
            ctx.Vars.Set("Message", warning);
            if (log) ctx.Log(warning, false);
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

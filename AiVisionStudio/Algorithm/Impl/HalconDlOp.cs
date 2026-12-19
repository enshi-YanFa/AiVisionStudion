using System.Globalization;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using AiVisionStudio.Services;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>使用配方选定的 HALCON 模型和设备推理，在原图坐标发布结果并按已配置的缺陷类别判定。</summary>
public sealed class HalconDlOp : IInspectionOperator
{
    public string Driver => "HALCON DL Inference";

    public bool Run(OpContext context, ParamBag parameters)
    {
        int output = parameters.Int("IM Out", 1);
        var source = DeepLearningInput.Prepare(context, parameters, output, out var inputName);
#if HALCON_DL
        var token = context.CancellationToken;
        token.ThrowIfCancellationRequested();
        var model = ResolveFile(context, parameters.Str("Model File"), ".hdl", "模型");
        var preprocess = parameters.Str("Preprocess File").Trim();
        if (preprocess.Length > 0)
            preprocess = ResolveFile(context, preprocess, ".hdict", "预处理参数");
        var device = parameters.Str("Inference Device", "tensorrt");
        var precision = parameters.Str("Precision", "float32");
        double minConfidence = parameters.Dbl("Min Confidence", .5);
        if (!double.IsFinite(minConfidence) || minConfidence < 0 || minConfidence > 1)
            throw new ArgumentOutOfRangeException("Min Confidence", "最低置信度必须在 0 到 1 之间");
        var defectClasses = ParseClasses(parameters.TextValue("Defect Class IDs"));
        int backgroundId = parameters.Int("Background ID", 0);
        using var mask = parameters.Bool("Use Region")
            ? BlobDetectOp.RegionMask(source.Size(), parameters.Raw("Region"), parameters)
            : null;
        if (mask != null && Cv2.CountNonZero(mask) == 0)
            throw new ArgumentException("检测区域未覆盖输入图像");
        var session = HalconModelSession.For(context, context.OperationUuid);
        var idle = context.ParallelRoot is { } root && StudioSettings.Current.KeepTensorRtWarm &&
            device.StartsWith("tensorrt", StringComparison.OrdinalIgnoreCase)
            ? root.GetOrCreateResource("tensor-rt-idle", static () => new TensorRtIdleWarmup()) : null;
        HalconDlResult result = null;
        idle?.BeginInference();
        try
        {
            result = session.Inference.Run(session.Runtime, model, preprocess, device, precision, source, mask, minConfidence,
                backgroundId, token);
        }
        finally
        {
            idle?.EndInference(result == null || token.IsCancellationRequested ? null : session.Runtime);
        }
        Mat ownedImage = result.MarkedImage;
        try
        {
            token.ThrowIfCancellationRequested();
            var unknownClasses = defectClasses.Except(result.ClassIds).Order().ToArray();
            if (unknownClasses.Length > 0)
                throw new ArgumentException($"模型未声明此 NG 类别 ID：{string.Join(", ", unknownClasses)}。可用 ID：{string.Join(", ", result.ClassIds.Order())}");
            if (result.ModelType == "segmentation" && defectClasses.Contains(backgroundId))
                throw new ArgumentException($"分割背景类别 {backgroundId} 已被排除，无法同时设为 NG 类别。需要检测该类别时请修改背景 ID。");
            var candidates = result.Candidates.Select(item =>
            {
                var row = new Dictionary<string, object>
                {
                    ["ClassId"] = item.ClassId, ["ClassName"] = item.ClassName, ["Confidence"] = item.Confidence,
                    ["X"] = item.X, ["Y"] = item.Y, ["Width"] = item.Width, ["Height"] = item.Height
                };
                if (result.ModelType == "segmentation") row["AreaPixels"] = item.AreaPixels;
                return row;
            }).ToList();
            bool classification = result.ModelType == "classification";
            var defects = candidates.Where(item => defectClasses.Contains((int)item["ClassId"])).ToList();
            bool hasRule = defectClasses.Count > 0;
            bool uncertain = hasRule && classification && (result.ClassId is not int || !(result.ClassConfidence >= minConfidence));
            int defectCount = classification ? (result.ClassId is int classId && defectClasses.Contains(classId) ? 1 : 0) : defects.Count;
            string state = !hasRule ? "已推理" : uncertain ? "REVIEW" : defectCount > 0 ? "NG" : "OK";
            string summary = classification
                ? $"分类 {result.ClassName}（{result.ClassConfidence:P1}）"
                : $"检出 {candidates.Count} 个候选";
            string message = $"{(mask == null ? "整图" : "ROI")} · {summary} · {result.DeviceName} · {precision}";

            context.SetImage(output, ownedImage);
            ownedImage = null; // The image pool now owns the result.
            context.PublishImageOutput(result.MarkedImage);
            var vars = context.Vars;
            vars.Set("State", state);
            vars.Set("Model Type", result.ModelType);
            vars.Set("Model Class IDs", result.ClassIds.Order().ToArray());
            vars.Set("Candidates", candidates);
            vars.Set("Candidate Count", candidates.Count);
            vars.Set("Defects", defects);
            vars.Set("JudgmentApplied", hasRule && !uncertain);
            if (hasRule && !uncertain) vars.Set("DefectCount", defectCount);
            if (classification)
            {
                vars.Set("Class ID", result.ClassId);
                vars.Set("Class Name", result.ClassName);
                vars.Set("Confidence", result.ClassConfidence);
            }
            vars.Set("Provider", result.DeviceName);
            vars.Set("Precision", precision);
            vars.Set("InferenceMs", result.InferenceMs);
            vars.Set("InspectionCompleted", true);
            vars.Set("Result", state is "OK" or "已推理");
            
            vars.Set("Message", message);
            context.Log($"{inputName} → IM{output} · {state} · {message}", false);
            return true;
        }
        catch
        {
            DeepLearningInput.ClearResult(context, output);
            throw;
        }
        finally { ownedImage?.Dispose(); }
#else
        throw HalconDlRuntime.Unavailable();
#endif
    }

    
    



    internal static HalconModelSession.Key WarmupKey(OpContext context, ParamBag p)
    {
        var file = new FileInfo(ResolveFile(context, p.Str("Model File"), ".hdl", "模型"));
        var value = p.Str("Preprocess File").Trim();
        var settings = value.Length == 0 ? null : new FileInfo(ResolveFile(context, value, ".hdict", "预处理参数"));
        return new(file.FullName, settings?.FullName ?? "", p.Str("Inference Device", "tensorrt"),
            p.Str("Precision", "float32"), file.Length, file.LastWriteTimeUtc,
            settings?.Length ?? 0, settings?.LastWriteTimeUtc ?? default);
    }

    private static string ResolveFile(OpContext context, string value, string extension, string label)
    {
        if (string.IsNullOrWhiteSpace(value) || !Path.GetExtension(value.Trim()).Equals(extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"请选择 HALCON {label}文件（{extension}）");
        var resolved = context.ResolvePath(value.Trim());
        if (!File.Exists(resolved)) throw new FileNotFoundException($"未找到 HALCON {label}文件：{resolved}", resolved);
        return resolved;
    }

    private static HashSet<int> ParseClasses(string text)
    {
        var result = new HashSet<int>();
        foreach (var item in (text ?? "").Split([',', '，', ';', '；', ' ', '\t', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out int id))
                throw new ArgumentException($"无效的缺陷类别 ID：{item}。多个非负整数用逗号分隔");
            result.Add(id);
        }
        return result;
    }

    

    
}

using OpenCvSharp;
using SealInspection.DeepLearning;
using System.Globalization;
using System.Runtime.InteropServices;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>对整图或 ROI 执行语义分割或实例分割，并在结果窗口标出原图坐标下的候选区域。</summary>
public sealed class OnnxSegmentationOp : IInspectionOperator
{
    public string Driver => "ONNX Segmentation";

    internal static SealInferenceSession SessionFor(OpContext context, string uuid) =>
        context.GetOrCreateModelResource("onnx-segmentation/" + uuid, () => new SealInferenceSession());

    public bool Run(OpContext context, ParamBag parameters)
    {
        try
        {
            return DetectAndPublish(context, parameters);
        }
        catch (OperationCanceledException)
        {
            SetRecipeResults(context, "CANCELLED", null, null, "本帧检测已停止");
            throw;
        }
        catch (Exception ex) when (context.CancellationToken.IsCancellationRequested)
        {
            // ONNX Runtime can report an interrupted model run as a provider exception.
            SetRecipeResults(context, "CANCELLED", null, null, "本帧检测已停止");
            throw new OperationCanceledException("本帧检测已停止", ex, context.CancellationToken);
        }
        catch (Exception ex)
        {
            SetRecipeResults(context, "ERROR", null, null, ex.Message);
            throw;
        }
    }

    private static bool DetectAndPublish(OpContext context, ParamBag parameters)
    {
        int output = parameters.Int("IM Out", 1);
        var source = DeepLearningInput.Prepare(context, parameters, output, out var inputName);
        SetRecipeResults(context, "RUNNING", null, null, "正在执行 ONNX 检测");

        string modelPath = context.ResolvePath(parameters.Str("Model File"));
        if (string.IsNullOrEmpty(modelPath)) throw new ArgumentException("请选择 ONNX 分割模型文件");
        var device = SealInferenceSession.ParseDevice(parameters.Str("Inference Device", "Cpu"));
        var options = ReadOptions(parameters);
        var configPath = context.ResolvePath(parameters.Str("Config File").Trim());
        var session = SessionFor(context, context.OperationUuid);
        bool useRegion = parameters.Bool("Use Region");
        var rgb = SealInspectionData.ToRgb(source);
        var result = useRegion
            ? session.DetectRegion(modelPath, rgb, ReadRegionMask(source.Size(), parameters), context.CancellationToken, device, options, configPath)
            : session.DetectFullFrame(modelPath, rgb, context.CancellationToken, device, options, configPath);
        // 先保留全部模型候选和标注，再按 JSON 中的类别编号判定，实例编号 Id 与 ClassId 不同。
        var candidates = (object[])SealInspectionData.Output(result.Candidates);
        var defects = options.DefectClassIds == null ? candidates :
            candidates.Where((_, i) => options.DefectClassIds.Contains(result.Candidates[i].ClassId)).ToArray();
        bool judged = options.JudgmentApplied;
        bool detected = defects.Length > 0;
        string state = !judged ? "已推理" : detected ? "NG" : "OK";
        string message = $"{(useRegion ? "ROI" : "整图")} ONNX 检出 {candidates.Length} 个候选" +
            (judged ? $"，其中 {defects.Length} 个 NG" : "，未设置 NG 类别，仅推理");
        var marked = SealInspectionDisplay.Photo(source, null, result, judged ? state : "INFERENCE");
        if (context.CancellationToken.IsCancellationRequested)
        {
            marked.Dispose();
            context.CancellationToken.ThrowIfCancellationRequested();
        }
        context.SetImage(output, marked);
        context.PublishImageOutput(marked);
        context.Vars.Set("State", state);
        context.Vars.Set("JudgmentApplied", judged);
        if (judged) context.Vars.Set("DefectCount", defects.Length);
        context.Vars.Set("Defects", defects);
        context.Vars.Set("Candidate Count", candidates.Length);
        context.Vars.Set("Candidates", candidates);
        context.Vars.Set("Provider", session.Provider);
        context.Vars.Set("InferenceMs", session.LastInferenceMs);
        context.Vars.Set("InspectionCompleted", true);
        context.Vars.Set("Result", !detected);
        context.Vars.Set("Message", message);
        SetRecipeResults(context, state, judged ? detected : null, judged ? defects.Length : null, message);
        context.Log($"{state} · {message} · {inputName} → IM{output}", false);
        return true;
    }

    private static SegmentationOptions ReadOptions(ParamBag parameters)
    {
        var text = parameters.TextValue("Min Confidence");
        double threshold = 0.50;
        if (!string.IsNullOrWhiteSpace(text) &&
            !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out threshold))
            throw new FormatException("类别置信度阈值必须为 0 到 1 之间的数字");
        return new SegmentationOptions(threshold, parameters.Has("Defect Class IDs")
            ? parameters.TextValue("Defect Class IDs") : null);
    }

    private static byte[] ReadRegionMask(Size size, ParamBag parameters)
    {
        using var mask = BlobDetectOp.RegionMask(size, parameters.Raw("Region"), parameters);
        var pixels = new byte[checked(size.Width * size.Height)];
        Marshal.Copy(mask.Data, pixels, 0, pixels.Length);
        return pixels;
    }

    // 更新原焊点配方已经声明的全局变量，供 HMI 使用。普通工程只发布本算子的输出。
    private static void SetRecipeResults(OpContext context, string state, bool? detected, int? count, string message)
    {
        void SetDeclared(string name, object value)
        {
            if (context.Globals.TryGet(name, out _)) context.Globals.Set(name, value);
        }

        SetDeclared("Seal.State", state);
        SetDeclared("Seal.DetectedNg", detected);
        SetDeclared("Seal.AppearanceCount", count);
        SetDeclared("Seal.Message", message);
    }
}

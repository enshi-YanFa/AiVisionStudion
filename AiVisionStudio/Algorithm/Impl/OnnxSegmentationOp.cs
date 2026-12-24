using OpenCvSharp;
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
        var session = SessionFor(context, context.OperationUuid);
        bool useRegion = parameters.Bool("Use Region");
        var rgb = SealInspectionData.ToRgb(source);
        var result = useRegion
            ? session.DetectRegion(modelPath, rgb, ReadRegionMask(source.Size(), parameters), context.CancellationToken, device)
            : session.DetectFullFrame(modelPath, rgb, context.CancellationToken, device);
        int count = result.Candidates.Count;
        bool detected = count > 0;
        string state = detected ? "NG" : "OK";
        string message = $"{(useRegion ? "ROI" : "整图")} ONNX 检出 {count} 个缺陷候选";
        var candidates = SealInspectionData.Output(result.Candidates);
        var marked = SealInspectionDisplay.Photo(source, null, result, state);
        if (context.CancellationToken.IsCancellationRequested)
        {
            marked.Dispose();
            context.CancellationToken.ThrowIfCancellationRequested();
        }
        context.SetImage(output, marked);
        context.PublishImageOutput(marked);
        context.Vars.Set("State", state);
        context.Vars.Set("DefectCount", count);
        context.Vars.Set("Candidates", candidates);
        context.Vars.Set("Provider", session.Provider);
        context.Vars.Set("InferenceMs", session.LastInferenceMs);
        context.Vars.Set("InspectionCompleted", true);
        context.Vars.Set("Result", !detected);
        context.Vars.Set("Message", message);
        SetRecipeResults(context, state, detected, count, message);
        context.Log($"{state} · {message} · {inputName} → IM{output}", false);
        return true;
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

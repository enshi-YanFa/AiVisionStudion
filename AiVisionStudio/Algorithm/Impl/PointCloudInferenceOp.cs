using System.IO;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>
/// Runs an end-to-end point cloud detector. Input columns are X, Y, Z and intensity.
/// Output columns are box center X/Y/Z, length/width/height, yaw in radians, confidence and class ID.
/// Box coordinates and dimensions use the same units as the input point cloud.
/// </summary>
public sealed class PointCloudInferenceOp : IOperator
{
    public string Driver => "3D Point Cloud Inference";

    public bool Run(OpContext context, ParamBag parameters)
    {
        var token = context.CancellationToken;
        var slot = parameters.Int("IM In", 0);
        var outputSlot = parameters.Int("IM Out", 1);
        DetectionOverlay2D.Begin(context, Driver);
        var cloud = context.Clouds.Get(slot);
        if (cloud == null || cloud.Count == 0)
            throw new ArgumentException($"输入点云 IM{slot} 为空");

        var path = context.ResolvePath(parameters.Str("Model File"));
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("请选择有效的端到端点云 ONNX 模型", path);

        var threshold = parameters.Dbl("Min Confidence", 0.5);
        if (!double.IsFinite(threshold) || threshold < 0 || threshold > 1)
            throw new ArgumentException("最低置信度必须在 0 到 1 之间");

        using var options = new SessionOptions();
        switch (parameters.Str("Inference Device", "CPU"))
        {
            case "CPU": break;
            case "GPU": options.AppendExecutionProvider_CUDA(0); break;
            default: throw new ArgumentException("推理设备必须为 CPU 或 GPU");
        }

        token.ThrowIfCancellationRequested();
        using var session = new InferenceSession(path, options);
        if (session.InputMetadata.Count != 1 ||
            !session.InputMetadata.TryGetValue("points", out var input) ||
            input.ElementType != typeof(float) || input.Dimensions.Length != 2 ||
            input.Dimensions[1] != 4 ||
            (input.Dimensions[0] > 0 && input.Dimensions[0] != cloud.Count) ||
            !session.OutputMetadata.TryGetValue("detections", out var output) ||
            output.ElementType != typeof(float) || output.Dimensions.Length != 2 ||
            output.Dimensions[1] != 9)
            throw new InvalidDataException("模型需要 float32 points[N,4] 输入及 detections[M,9] 输出");

        var points = new DenseTensor<float>([cloud.Count, 4]);
        var values = points.Buffer.Span;
        for (int i = 0; i < cloud.Count; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            int offset = i * 4;
            values[offset] = cloud.X[i];
            values[offset + 1] = cloud.Y[i];
            values[offset + 2] = cloud.Z[i];
            values[offset + 3] = cloud.I[i];
        }

        using var runOptions = new RunOptions();
        using var cancellation = token.Register(() => runOptions.Terminate = true);
        using var results = RunModel(session, points, runOptions, token);
        token.ThrowIfCancellationRequested();
        var tensor = results.Single().AsTensor<float>();
        var detections = new List<object>();
        for (int i = 0; i < tensor.Dimensions[0]; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = new float[9];
            for (int column = 0; column < row.Length; column++)
                row[column] = tensor[i, column];
            if (row.Any(value => !float.IsFinite(value)) ||
                row[3] <= 0 || row[4] <= 0 || row[5] <= 0 ||
                row[7] < 0 || row[7] > 1 ||
                row[8] < 0 || (double)row[8] > int.MaxValue || row[8] != MathF.Truncate(row[8]))
                throw new InvalidDataException($"模型返回的第 {i + 1} 个检测框无效");
            if (row[7] < threshold) continue;
            detections.Add(new Dictionary<string, object>
            {
                ["X"] = row[0], ["Y"] = row[1], ["Z"] = row[2],
                ["Length"] = row[3], ["Width"] = row[4], ["Height"] = row[5],
                ["Yaw"] = row[6], ["Confidence"] = row[7], ["ClassId"] = (int)row[8]
            });
        }

        if (outputSlot != slot)
            context.Clouds.Set(outputSlot, cloud.Clone());

        foreach (var detection in detections.Cast<Dictionary<string, object>>())
        {
            DetectionOverlay2D.Add(context, parameters, Driver, "orientedbox", new()
            {
                ["Center"] = CreateRoiArrayOp.Point((float)detection["X"], (float)detection["Y"], (float)detection["Z"]),
                ["Size"] = CreateRoiArrayOp.Point((float)detection["Length"], (float)detection["Width"], (float)detection["Height"]),
                ["Rotation"] = CreateRoiArrayOp.Point(0, 0, (float)detection["Yaw"] * 180 / Math.PI)
            }, view: outputSlot);
        }

        context.Vars.Set("Detections", detections);
        context.Vars.Set("Count", detections.Count);
        context.Vars.Set("PointCount", cloud.Count);
        context.OperationSummary = $"IM{slot} → IM{outputSlot}，检出 {detections.Count} 个候选";
        return true;
    }

    private static IDisposableReadOnlyCollection<DisposableNamedOnnxValue> RunModel(
        InferenceSession session, DenseTensor<float> points, RunOptions options, CancellationToken token)
    {
        try
        {
            return session.Run([NamedOnnxValue.CreateFromTensor("points", points)], ["detections"], options);
        }
        catch (OnnxRuntimeException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }
}

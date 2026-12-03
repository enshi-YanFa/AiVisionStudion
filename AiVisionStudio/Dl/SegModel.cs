using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace AiVisionStudio.Dl;

/// <summary>模型配置（对应训练侧导出的 model.json）。</summary>
public sealed class SegContract
{
    public int InputWidth { get; set; } = 640;
    public int InputHeight { get; set; } = 640;
    public string[] Labels { get; set; } = { "背景", "缺陷" };
    public float[] Mean { get; set; } = { 0.485f, 0.456f, 0.406f };
    public float[] Std { get; set; } = { 0.229f, 0.224f, 0.225f };
    public bool OutputIsLogits { get; set; } = true;
    public float Confidence { get; set; } = 0.75f;
    public int MinAreaPixels { get; set; } = 150;
    public int CropMarginPixels { get; set; } = 32;
    public string OutputName { get; set; }
    public string Architecture { get; set; }

    public static SegContract Load(string path)
    {
        var c = JsonSerializer.Deserialize<SegContract>(File.ReadAllText(path),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new SegContract();
        if (c.InputWidth < 32 || c.InputHeight < 32 || c.InputWidth > 4096 || c.InputHeight > 4096)
            throw new InvalidDataException("model.json 的输入尺寸不合法");
        if (c.Mean is not { Length: 3 } || c.Std is not { Length: 3 })
            throw new InvalidDataException("model.json 的 Mean/Std 必须是 3 个值");
        return c;
    }
}

/// <summary>一个分割连通域 = 一个候选缺陷。</summary>
public sealed class SegCandidate
{
    public int Id;
    public string Label = "";
    public double Score;
    public int X, Y, W, H, AreaPx;
    public double Cx, Cy;
    /// <summary>角度（度，图像坐标系，0 = +X）与该候选中心半径，便于和 3D 环带对位。</summary>
    public double AngleDeg, RadiusPx;
}

/// <summary>
/// ONNX 分割推理（CUDA 优先，CPU 兜底）。裁剪焊道 ROI → 双线性缩放到模型输入 →
/// NCHW 归一化 → logits/softmax → 阈值 → 环带内连通域 → 候选缺陷。
/// </summary>
public enum DeviceMode { Cpu, Cuda, TensorRt }

public sealed class SegModel : IDisposable
{
    readonly InferenceSession session;
    readonly string inputName, outputName;
    readonly string profilePrefix;

    public SegContract Contract { get; }
    public string Provider { get; private set; } = "CPU";
    public double LastInferenceMs { get; private set; }
    public string LastCudaError { get; private set; }

    SegModel(InferenceSession session, SegContract contract, string inputName, string outputName, string profilePrefix)
    {
        this.session = session;
        Contract = contract;
        this.inputName = inputName;
        this.outputName = outputName;
        this.profilePrefix = profilePrefix;
    }

    /// <summary>
    /// 建立会话。cuda=true 时先预加载 CUDA/cuDNN；加载失败不抛异常，记为 LastCudaError 并回退 CPU，
    /// 这样界面上能明确告诉用户「CUDA 没用上，原因是什么」，而不是整个算子报错。
    /// </summary>
    public static SegModel Load(string modelPath, string contractPath, bool cuda, string profilePrefix = null)
        => Load(modelPath, contractPath, cuda ? DeviceMode.Cuda : DeviceMode.Cpu, profilePrefix);

    /// <summary>
    /// 建立会话。TensorRt 优先，其次 CUDA，最后 CPU。
    /// 任一 GPU 后端初始化失败都不抛异常：记进 LastCudaError 并降级，界面能说明原因，
    /// 而不是整个算子报错（现场最怕这种"突然算不出来"）。
    /// </summary>
    public static SegModel Load(string modelPath, string contractPath, DeviceMode mode,
        string profilePrefix = null, string engineCacheDir = null)
    {
        var contract = SegContract.Load(contractPath);
        using var opts = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Min(4, Environment.ProcessorCount)
        };
        string note = null;
        string provider = "CPU";

        // ① TensorRT：fp16 + engine 缓存（首次构建 engine 要几十秒到几分钟，之后直接读缓存）
        if (mode == DeviceMode.TensorRt)
        {
            string trtDir = TrtBootstrap.Prepare();
            if (trtDir == null)
            {
                note = "TensorRT 不可用：" + TrtBootstrap.LastError;
                mode = DeviceMode.Cuda;
            }
            else
            {
                try
                {
                    var trtOptions = new Dictionary<string, string>
                    {
                        { "device_id", "0" },
                        { "trt_fp16_enable", "1" },
                        { "trt_max_workspace_size", "2147483648" },
                        { "trt_builder_optimization_level", "3" },
                        { "trt_timing_cache_enable", "1" }
                    };
                    if (!string.IsNullOrWhiteSpace(engineCacheDir))
                    {
                        Directory.CreateDirectory(engineCacheDir);
                        trtOptions["trt_engine_cache_enable"] = "1";
                        trtOptions["trt_engine_cache_path"] = engineCacheDir;
                    }
                    using var trt = new OrtTensorRTProviderOptions();
                    trt.UpdateOptions(trtOptions);
                    opts.AppendExecutionProvider_Tensorrt(trt);
                    provider = "TensorRT";
                }
                catch (Exception ex)
                {
                    note = "TensorRT 初始化失败，改用 CUDA：" + ex.Message;
                    mode = DeviceMode.Cuda;
                }
            }
        }

        // ② CUDA：TensorRT 不支持某些算子时由它兜底；单独选 CUDA 时也走这里
        if (mode == DeviceMode.Cuda || provider == "TensorRT")
        {
            string cudaDir = CudaBootstrap.Prepare();
            if (cudaDir == null)
            {
                note = (note == null ? "" : note + "；") + "CUDA 不可用：" + CudaBootstrap.LastError;
            }
            else
            {
                try
                {
                    using var cudaOpts = new OrtCUDAProviderOptions();
                    cudaOpts.UpdateOptions(new Dictionary<string, string>
                    {
                        { "device_id", "0" },
                        { "cudnn_conv_algo_search", "HEURISTIC" },
                        { "cudnn_conv_use_max_workspace", "0" },
                        { "use_tf32", "0" }
                    });
                    opts.AppendExecutionProvider_CUDA(cudaOpts);
                    if (provider == "CPU") provider = "CUDA";
                }
                catch (Exception ex)
                {
                    note = (note == null ? "" : note + "；") + "AppendExecutionProvider_CUDA 失败：" + ex.Message;
                }
            }
        }

        if (profilePrefix != null)
        {
            opts.ProfileOutputPathPrefix = profilePrefix;
            opts.EnableProfiling = true;
        }

        InferenceSession session;
        try
        {
            session = new InferenceSession(modelPath, opts);
        }
        catch (Exception ex) when (provider != "CPU")
        {
            // 建立会话阶段才暴露的 GPU 问题（显存不足、驱动过旧、TRT 引擎构建失败）→ 退回 CPU
            note = (note == null ? "" : note + "；") + $"创建 {provider} 会话失败：" + ex.Message;
            provider = "CPU";
            using var fallback = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                IntraOpNumThreads = Math.Min(4, Environment.ProcessorCount)
            };
            session = new InferenceSession(modelPath, fallback);
        }

        try
        {
            string inName = session.InputNames.First();
            string outName = contract.OutputName ?? session.OutputNames.First();
            return new SegModel(session, contract, inName, outName, profilePrefix) { LastCudaError = note, Provider = provider };
        }
        catch { session.Dispose(); throw; }
    }

    /// <summary>推理。cx/cy/outerR/innerR 为焊道环带（像素），只在环带内保留候选。</summary>
    public List<SegCandidate> Detect(Mat bgr, double cx, double cy, double outerR, double innerR, double? thresholdOverride,
        out Mat mask, out Mat overlay)
        => Detect(bgr, cx, cy, outerR, innerR, thresholdOverride, out mask, out overlay, CancellationToken.None);

    public List<SegCandidate> Detect(Mat bgr, double cx, double cy, double outerR, double innerR, double? thresholdOverride,
        out Mat mask, out Mat overlay, CancellationToken cancellation)
    {
        mask = null; overlay = null;
        cancellation.ThrowIfCancellationRequested();
        var contract = Contract;
        int margin = contract.CropMarginPixels;
        int left = (int)Math.Floor(cx - outerR - margin), top = (int)Math.Floor(cy - outerR - margin);
        int right = (int)Math.Ceiling(cx + outerR + margin), bottom = (int)Math.Ceiling(cy + outerR + margin);
        left = Math.Max(0, left); top = Math.Max(0, top);
        right = Math.Min(bgr.Width, right); bottom = Math.Min(bgr.Height, bottom);
        if (right - left < 32 || bottom - top < 32) throw new InvalidDataException("焊道裁剪范围太小，请检查圆心/半径");

        int cw = right - left, ch = bottom - top, iw = contract.InputWidth, ih = contract.InputHeight;

        // 裁剪 → 双线性缩放到模型输入（OpenCV 的 INTER_LINEAR 就是半像素对齐，与 align_corners=False 一致）
        using var crop = new Mat(bgr, new Rect(left, top, cw, ch));
        using var resized = new Mat();
        Cv2.Resize(crop, resized, new Size(iw, ih), 0, 0, InterpolationFlags.Linear);

        var input = new float[3 * iw * ih];
        int plane = iw * ih;
        unsafe
        {
            // 逐像素取 BGR → RGB，减均值除标准差
            for (int y = 0; y < ih; y++)
            {
                cancellation.ThrowIfCancellationRequested();
                byte* row = (byte*)resized.Ptr(y);
                for (int x = 0; x < iw; x++)
                {
                    byte b = row[x * 3], g = row[x * 3 + 1], r = row[x * 3 + 2];
                    int p = y * iw + x;
                    input[p] = (r / 255f - contract.Mean[0]) / contract.Std[0];
                    input[plane + p] = (g / 255f - contract.Mean[1]) / contract.Std[1];
                    input[2 * plane + p] = (b / 255f - contract.Mean[2]) / contract.Std[2];
                }
            }
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var tensor = OrtValue.CreateTensorValueFromMemory(input, new long[] { 1, 3, ih, iw });
        using var run = new RunOptions();
        using var registration = cancellation.Register(() => run.Terminate = true);
        using var results = session.Run(run, new Dictionary<string, OrtValue> { [inputName] = tensor }, new[] { outputName });
        LastInferenceMs = sw.Elapsed.TotalMilliseconds;

        var shape = results[0].GetTensorTypeAndShape().Shape;
        if (shape.Length != 4 || shape[1] != contract.Labels.Length)
            throw new InvalidDataException($"输出形状 {string.Join("×", shape)} 与 Labels 数不符");
        int oh = (int)shape[2], ow = (int)shape[3], classes = (int)shape[1];
        var values = results[0].GetTensorDataAsSpan<float>();
        double threshold = thresholdOverride ?? contract.Confidence;

        // 逐像素取最大类 + 阈值，得到类别图
        var cls = new byte[ow * oh];
        var conf = new float[ow * oh];
        for (int i = 0; i < cls.Length; i++)
        {
            if ((i & 4095) == 0) cancellation.ThrowIfCancellationRequested();
            int best = 0; float max = float.NegativeInfinity;
            for (int c = 0; c < classes; c++)
            {
                float v = values[c * cls.Length + i];
                if (v > max) { max = v; best = c; }
            }
            double prob;
            if (contract.OutputIsLogits)
            {
                double sum = 0;
                for (int c = 0; c < classes; c++) sum += Math.Exp(values[c * cls.Length + i] - max);
                prob = 1.0 / sum;
            }
            else prob = max;
            conf[i] = (float)prob;
            cls[i] = prob >= threshold ? (byte)best : (byte)0;
        }

        // 类别图回投到原图裁剪区，并且只保留环带内的像素
        var maskData = new byte[bgr.Rows * bgr.Cols];
        for (int y = top; y < bottom; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (int x = left; x < right; x++)
            {
                double dx = x - cx, dy = y - cy;
                double d = Math.Sqrt(dx * dx + dy * dy);
                if (d < innerR || d > outerR) continue;
                int px = Math.Min(ow - 1, (int)((x - left + 0.5) * ow / cw));
                int py = Math.Min(oh - 1, (int)((y - top + 0.5) * oh / ch));
                byte k = cls[py * ow + px];
                if (k != 0) maskData[y * bgr.Cols + x] = 1;
            }
        }
        mask = new Mat(bgr.Rows, bgr.Cols, MatType.CV_8UC1);
        System.Runtime.InteropServices.Marshal.Copy(maskData, 0, mask.Data, maskData.Length);

        // 连通域 → 候选
        var candidates = new List<SegCandidate>();
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int n = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids, PixelConnectivity.Connectivity8);
        for (int i = 1; i < n; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            int area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            if (area < contract.MinAreaPixels) continue;
            int x = stats.At<int>(i, (int)ConnectedComponentsTypes.Left);
            int y = stats.At<int>(i, (int)ConnectedComponentsTypes.Top);
            int w = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
            int h = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);
            double ccx = centroids.At<double>(i, 0), ccy = centroids.At<double>(i, 1);

            // 该连通域内平均置信度
            double sum = 0; int count = 0;
            for (int yy = y; yy < y + h; yy++)
            {
                cancellation.ThrowIfCancellationRequested();
                for (int xx = x; xx < x + w; xx++)
                {
                    if (maskData[yy * bgr.Cols + xx] == 0) continue;
                    if (labels.At<int>(yy, xx) != i) continue;
                    int px = Math.Min(ow - 1, (int)((xx - left + 0.5) * ow / cw));
                    int py = Math.Min(oh - 1, (int)((yy - top + 0.5) * oh / ch));
                    sum += conf[py * ow + px]; count++;
                }
            }

            candidates.Add(new SegCandidate
            {
                Id = candidates.Count + 1,
                Label = contract.Labels.Length > 1 ? contract.Labels[1] : "缺陷",
                Score = count > 0 ? sum / count : 0,
                X = x, Y = y, W = w, H = h, AreaPx = area,
                Cx = ccx, Cy = ccy,
                AngleDeg = (Math.Atan2(ccy - cy, ccx - cx) * 180 / Math.PI + 360) % 360,
                RadiusPx = Math.Sqrt((ccx - cx) * (ccx - cx) + (ccy - cy) * (ccy - cy))
            });
        }
        candidates = candidates.OrderByDescending(c => c.AreaPx).ToList();
        for (int i = 0; i < candidates.Count; i++) candidates[i].Id = i + 1;

        overlay = bgr.Clone();
        Cv2.Circle(overlay, new Point((int)cx, (int)cy), (int)outerR, new Scalar(0, 200, 0), 2);
        Cv2.Circle(overlay, new Point((int)cx, (int)cy), (int)innerR, new Scalar(0, 200, 0), 2);
        foreach (var c in candidates)
        {
            var color = new Scalar(0, 0, 255);
            Cv2.Rectangle(overlay, new Rect(c.X, c.Y, c.W, c.H), color, 3);
            Cv2.PutText(overlay, $"J{c.Id} {c.Score * 100:F0}%", new Point(c.X, Math.Max(20, c.Y - 8)),
                HersheyFonts.HersheySimplex, 0.9, color, 2);
        }
        Cv2.PutText(overlay, $"{Provider}  {LastInferenceMs:F0} ms  {candidates.Count} 个候选", new Point(20, 48),
            HersheyFonts.HersheySimplex, 1.2, new Scalar(0, 255, 255), 3);
        return candidates;
    }

    /// <summary>结束 profiling，返回 profile 文件路径（用于确认真的跑在 CUDA 上）。</summary>
    public string EndProfiling() => profilePrefix == null ? null : session.EndProfiling();

    public void Dispose() => session.Dispose();

    
}

using System.IO;
using SealInspection.Contracts;
using SealInspection.DeepLearning;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>One reusable session per operator. GPU requests use ONNX Runtime's CUDA provider.</summary>
public sealed class SealInferenceSession : IDisposable
{
    private readonly object gate = new();
    private OnnxSegmentation detector;
    private string identity;
    private bool disposed;
    public int ModelLoads { get; private set; }
    public double LastInferenceMs { get { lock (gate) return detector?.LastInferenceMs ?? 0; } }
    public InferenceDevice? LoadedDevice { get; private set; }
    public string Provider => LoadedDevice switch
    {
        InferenceDevice.Gpu => "GPU",
        InferenceDevice.Cpu => "CPU",
        _ => null
    };

    // Older projects store "Cuda" as the device.
    internal static bool IsGpu(string value) =>
        string.Equals(value, "GPU", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "Cuda", StringComparison.OrdinalIgnoreCase);

    public static InferenceDevice ParseDevice(string value)
    {
        if (IsGpu(value)) return InferenceDevice.Gpu;
        if (string.Equals(value, "CPU", StringComparison.OrdinalIgnoreCase)) return InferenceDevice.Cpu;
        throw new ArgumentException("ONNX 推理设备仅支持 CPU 或 GPU：" + value);
    }

    internal void WarmGpu(string path, CancellationToken token, string configPath = null)
        => Warm(path, InferenceDevice.Gpu, token, configPath);

    internal void Warm(string path, InferenceDevice device, CancellationToken token, string configPath = null)
    {
        lock (gate)
        {
            var model = GetDetector(path, token, device, configPath);
            if (model.LastInferenceMs > 0) return;
            int width = model.Contract.InputWidth, height = model.Contract.InputHeight;
            // Use the selected provider and actual model shape. No frame or verdict is published.
            model.DetectFullFrame(new ImageRgb(width, height, new byte[width * height * 3]), token);
        }
    }

    public AppearanceResult Detect(string path, ImageRgb image, Annulus roi, CancellationToken token)
        => Detect(path,image,roi,token,InferenceDevice.Cpu);
    public AppearanceResult Detect(string path, ImageRgb image, Annulus roi, CancellationToken token, InferenceDevice device)
    {
        lock (gate)
            return GetDetector(path, token, device).Detect(image, roi, token);
    }

    /// <summary>按当前模型约定对整幅 RGB 图推理，返回原图坐标的缺陷。</summary>
    public AppearanceResult DetectFullFrame(string modelPath, ImageRgb image, CancellationToken token,
        InferenceDevice device = InferenceDevice.Cpu, SegmentationOptions options = null, string configPath = null)
    {
        lock (gate)
            return GetDetector(modelPath, token, device, configPath).DetectFullFrame(image, token, options);
    }

    /// <summary>用同一个模型会话对原图指定区域推理，返回原图坐标下的结果。</summary>
    public AppearanceResult DetectRegion(string modelPath, ImageRgb image, byte[] mask, CancellationToken token,
        InferenceDevice device = InferenceDevice.Cpu, SegmentationOptions options = null, string configPath = null)
    {
        lock (gate)
            return GetDetector(modelPath, token, device, configPath).DetectRegion(image, mask, token, options);
    }

    internal static string ConfigPath(string modelPath, string configPath) =>
        string.IsNullOrWhiteSpace(configPath) ? Path.ChangeExtension(modelPath, ".json") : configPath.Trim();

    private OnnxSegmentation GetDetector(string path, CancellationToken token, InferenceDevice device, string configPath = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        token.ThrowIfCancellationRequested();
        if (device is not (InferenceDevice.Cpu or InferenceDevice.Gpu))
            throw new ArgumentException("ONNX 推理设备仅支持 CPU 或 GPU");
        path = Path.GetFullPath(path);
        var file = new FileInfo(path);
        if (!file.Exists)
            throw new FileNotFoundException($"找不到 ONNX 模型文件：{file.FullName}", file.FullName);
        var contractFile = new FileInfo(ConfigPath(path, configPath));
        if (!contractFile.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择 ONNX 模型配置文件（.json）");
        if (!contractFile.Exists)
            throw new FileNotFoundException($"找不到 ONNX 配置文件：{contractFile.FullName}", contractFile.FullName);
        string key = $"{path}|{device}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{contractFile.FullName}|{File.ReadAllText(contractFile.FullName)}";
        if (key != identity)
        {
            detector?.Dispose(); detector = null; identity = null; LoadedDevice = null;
            var contract=OnnxSegmentation.LoadContract(contractFile.FullName);
            try { detector = new OnnxSegmentation(path, contract, device); }
            catch (Exception ex) when (device == InferenceDevice.Gpu && ex is not InvalidDataException)
            {
                throw new InvalidOperationException($"GPU 初始化失败：{ex.Message}（未回退到 CPU）", ex);
            }
            identity = key; LoadedDevice=device; ModelLoads++;
        }
        return detector;
    }

    public void Dispose()
    {
        lock (gate) { if (disposed) return; disposed = true; detector?.Dispose(); detector = null; identity=null; LoadedDevice=null; }
    }
}

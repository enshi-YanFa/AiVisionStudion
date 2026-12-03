using System.IO;
using SealInspection.Contracts;
using SealInspection.DeepLearning;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>One bounded session owned by its context/batch. CPU by default; CUDA is an explicit request.</summary>
public sealed class SealInferenceSession : IDisposable
{
    private readonly object gate = new();
    private OnnxSegmentation detector;
    private string identity;
    private bool disposed;
    public int ModelLoads { get; private set; }
    public double LastInferenceMs { get { lock (gate) return detector?.LastInferenceMs ?? 0; } }
    public InferenceDevice? LoadedDevice { get; private set; }
    public static InferenceDevice ParseDevice(string value)
        => Enum.TryParse<InferenceDevice>(value,true,out var device)&&device is InferenceDevice.Cpu or InferenceDevice.Cuda
            ?device:throw new ArgumentException("ONNX计算设备仅支持 Cpu 或 Cuda："+value);
    public AppearanceResult Detect(string path, ImageRgb image, Annulus roi, CancellationToken token)
        => Detect(path,image,roi,token,InferenceDevice.Cpu);
    public AppearanceResult Detect(string path, ImageRgb image, Annulus roi, CancellationToken token, InferenceDevice device)
    {
        lock (gate)
            return GetDetector(path, token, device).Detect(image, roi, token);
    }

    /// <summary>按当前模型约定对整幅 RGB 图推理，返回原图坐标的缺陷。</summary>
    public AppearanceResult DetectFullFrame(string modelPath, ImageRgb image, CancellationToken token,
        InferenceDevice device = InferenceDevice.Cpu)
    {
        lock (gate)
            return GetDetector(modelPath, token, device).DetectFullFrame(image, token);
    }

    /// <summary>用同一个模型会话对原图指定区域推理，返回原图坐标下的结果。</summary>
    public AppearanceResult DetectRegion(string modelPath, ImageRgb image, byte[] mask, CancellationToken token,
        InferenceDevice device = InferenceDevice.Cpu)
    {
        lock (gate)
            return GetDetector(modelPath, token, device).DetectRegion(image, mask, token);
    }

    private OnnxSegmentation GetDetector(string path, CancellationToken token, InferenceDevice device)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        token.ThrowIfCancellationRequested();
        if(device is not(InferenceDevice.Cpu or InferenceDevice.Cuda))throw new ArgumentException("ONNX计算设备仅支持 Cpu 或 Cuda");
        path = Path.GetFullPath(path);
        var file = new FileInfo(path);
        if (!file.Exists)
            throw new FileNotFoundException($"找不到 ONNX 模型文件：{file.FullName}", file.FullName);
        var contractFile = new FileInfo(Path.ChangeExtension(path, ".json"));
        if (!contractFile.Exists)
            throw new FileNotFoundException($"找不到 ONNX 模型的同名配置文件：{contractFile.FullName}", contractFile.FullName);
        string key = $"{path}|{device}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{File.ReadAllText(contractFile.FullName)}";
        if (key != identity)
        {
            detector?.Dispose(); detector = null; identity = null; LoadedDevice = null;
            var contract=OnnxSegmentation.LoadContract(contractFile.FullName);
            try{detector = new OnnxSegmentation(path,contract,device);}
            catch(Exception ex) when(device==InferenceDevice.Cuda)
            {throw new InvalidOperationException("CUDA模型会话创建失败，请检查显卡驱动、CUDA/cuDNN与ONNX Runtime依赖，或将计算设备改为Cpu；未自动回退CPU。原始错误："+ex.Message,ex);}
            identity = key; LoadedDevice=device; ModelLoads++;
        }
        return detector;
    }

    public void Dispose()
    {
        lock (gate) { if (disposed) return; disposed = true; detector?.Dispose(); detector = null; identity=null; LoadedDevice=null; }
    }
}

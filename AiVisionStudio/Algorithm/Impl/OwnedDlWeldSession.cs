using System.IO;
using AiVisionStudio.Dl;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>One replaceable model per operator/context, never shared across branches.
/// The masks belong to this call; the image pool explicitly takes the overlay.</summary>
public sealed class OwnedDlWeldSession : IDisposable
{
    // CUDA/TensorRT bootstrap updates process DLL search state and the engine cache.
    // Serialize initialization only; independent contexts still infer concurrently.
    private static readonly SemaphoreSlim modelInitialization = new(1, 1);
    private readonly SemaphoreSlim gate = new(1, 1);
    private SegModel model;
    private string identity;
    private bool disposed;
    public int ModelLoads { get; private set; }
    public bool IsDisposed => disposed;

    public sealed class Detection : IDisposable
    {
        public required List<SegCandidate> Candidates { get; init; }
        public required string Provider { get; init; }
        public string CudaError { get; init; }
        public double InferenceMs { get; init; }
        public Mat Overlay { get; internal set; }
        public void TransferOverlay() => Overlay = null;
        public void Dispose() { Overlay?.Dispose(); Overlay = null; }
    }

    public Detection Detect(string directory, DeviceMode mode, Mat image, double x, double y,
        double outer, double inner, double threshold, CancellationToken cancellation)
    {
        gate.Wait(cancellation);
        Mat mask = null, overlay = null;
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellation.ThrowIfCancellationRequested();
            directory = Path.GetFullPath(directory);
            var onnx = new FileInfo(Path.Combine(directory, "model.onnx"));
            var contract = Path.Combine(directory, "model.json");
            if (!onnx.Exists) throw new FileNotFoundException("深度学习分割：找不到模型", onnx.FullName);
            string key = $"{onnx.FullName}|{mode}|{onnx.Length}|{onnx.LastWriteTimeUtc.Ticks}|{File.ReadAllText(contract)}";
            if (identity != key)
            {
                model?.Dispose(); model = null; identity = null;
                modelInitialization.Wait(cancellation);
                try { model = SegModel.Load(onnx.FullName, contract, mode, null, Path.Combine(directory, "trt_engine")); }
                finally { modelInitialization.Release(); }
                identity = key; ModelLoads++;
            }
            cancellation.ThrowIfCancellationRequested();
            var candidates = model.Detect(image, x, y, outer, inner, threshold, out mask, out overlay, cancellation);
            cancellation.ThrowIfCancellationRequested();
            var result = new Detection { Candidates = candidates, Overlay = overlay, Provider = model.Provider,
                CudaError = model.LastCudaError, InferenceMs = model.LastInferenceMs };
            overlay = null;
            return result;
        }
        catch (Exception) when (cancellation.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellation);
        }
        finally
        {
            mask?.Dispose(); overlay?.Dispose(); gate.Release();
        }
    }

    public void Dispose()
    {
        gate.Wait();
        try { if (disposed) return; disposed = true; model?.Dispose(); model = null; identity = null; }
        finally { gate.Release(); }
    }
}

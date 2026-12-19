using System.IO;
#if HALCON_DL
using System.Runtime.InteropServices;
using HalconDotNet;
#endif

namespace AiVisionStudio.Services;

public sealed record HalconDlDevice(string Key, string Name, string Interface, string Label);

/// <summary>Holds one selected inference engine per recipe operator. Handles never cross concurrent model switches.</summary>
public sealed class HalconDlRuntime : IDisposable
{
    public static InvalidOperationException Unavailable() => new(
        "此版本未编入 HALCON XL 深度学习 SDK。请在安装 HDevelop XL 的工作站设置 HALCONROOT 并重新构建。");

#if HALCON_DL
    private readonly object _gate = new();
    private static readonly object NativeGate = new();
    private static bool _nativeReady;
    private HTuple _model;
    private ModelKey _key;
    private string _deviceLabel;
    private bool _disposed;

    private sealed record ModelKey(string Path, long Length, DateTime Modified, string DeviceKey, string Precision);

    // Native Library handles are process-wide, as are the vendor's managed P/Invoke entry points.
    private static void EnsureNativeRuntime()
    {
        lock (NativeGate)
        {
            if (_nativeReady) return;
            var root = Environment.GetEnvironmentVariable("HALCONROOT");
            if (string.IsNullOrWhiteSpace(root))
                throw new InvalidOperationException("未配置 HALCONROOT，请安装与框架 SDK 对应的 HALCON XL x64 运行库。");
            var directory = Path.Combine(root, "bin", "x64-win64");
            try
            {
                foreach (var file in new[] { "halconxl.dll", "hdevenginecppxl.dll" })
                {
                    string path = Path.Combine(directory, file);
                    if (!File.Exists(path)) throw new FileNotFoundException("缺少 HALCON XL 运行库", path);
                }
                NativeLibrary.Load(Path.Combine(directory, "halconxl.dll"));
                NativeLibrary.Load(Path.Combine(directory, "hdevenginecppxl.dll"));
            }
            catch (Exception ex) when (ex is DllNotFoundException or FileNotFoundException or BadImageFormatException)
            {
                throw new InvalidOperationException($"无法加载 x64 HALCON XL 运行库（{directory}）：{ex.Message}", ex);
            }
            _nativeReady = true;
        }
    }

    public static IReadOnlyList<HalconDlDevice> GetDevices()
    {
        using var handles = QueryDevices();
        var devices = new List<HalconDlDevice>(handles.Length);
        for (int index = 0; index < handles.Length; index++)
        {
            using var handle = handles.TupleSelect(index);
            devices.Add(Describe(handle));
        }
        return devices;
    }

    /// <summary>一次加载导出模型，读取输入尺寸、文件精度和类别映射，参数编辑时无需创建推理设备。</summary>
    internal static (int Width, int Height, string Precision, IReadOnlyDictionary<int, string> Classes) ReadModelInfo(string file)
    {
        EnsureNativeRuntime();
        HOperatorSet.ReadDlModel(file, out var model);
        using (model)
        using (var width = ModelParam(model, "image_width"))
        using (var height = ModelParam(model, "image_height"))
        using (var precision = ModelParam(model, "precision"))
            return (width.I, height.I, precision.S, HalconDlInference.ModelClasses(model));
    }

    private static HTuple QueryDevices()
    {
        EnsureNativeRuntime();
        using var empty = new HTuple();
        HOperatorSet.QueryAvailableDlDevices(empty, empty, out var handles);
        return handles;
    }

    private static HalconDlDevice Describe(HTuple handle)
    {
        using var name = DeviceParam(handle, "name");
        using var api = DeviceParam(handle, "ai_accelerator_interface");
        using var type = DeviceParam(handle, "type");
        using var id = DeviceParam(handle, "id");
        var keyPrefix = api.S == "none" ? type.S.ToLowerInvariant() : api.S;
        var backend = api.S switch { "tensorrt" => "TensorRT", "openvino" => "OpenVINO", "none" => "HALCON", _ => api.S };
        return new HalconDlDevice($"{keyPrefix}:{id.I}", name.S, api.S, $"{name.S} with {backend}");
    }

    private static HTuple SelectDevice(string requested, out HalconDlDevice device)
    {
        using var handles = QueryDevices();
        for (int index = 0; index < handles.Length; index++)
        {
            using var handle = handles.TupleSelect(index);
            device = Describe(handle);
            if (device.Key.Equals(requested, StringComparison.OrdinalIgnoreCase) ||
                requested.Equals("tensorrt", StringComparison.OrdinalIgnoreCase) && device.Interface == "tensorrt")
                return handles.TupleSelect(index);
        }
        throw new InvalidOperationException($"HALCON 未枚举到指定的推理设备“{requested}”。请检查对应的 AI² 插件、显卡驱动和许可。");
    }

    /// <summary>Build the TensorRT engine on first use and reuse it until the model file, precision or device changes.</summary>
    public T WithModel<T>(string modelPath, string deviceKey, string precision, CancellationToken token,
        Func<HTuple, T> infer, out string deviceName)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(modelPath)) throw new ArgumentException("请选择 HALCON 模型文件（.hdl）");
        if (string.IsNullOrWhiteSpace(deviceKey)) throw new ArgumentException("请选择 HALCON 推理设备。");
        var file = new FileInfo(Path.GetFullPath(modelPath));
        if (!file.Exists) throw new FileNotFoundException("找不到 HALCON 模型：" + file.FullName, file.FullName);
        if (precision is not ("float32" or "float16" or"int8")) throw new ArgumentException("HALCON 推理精度应选择 float32 或 float16、int8。");
        var key = new ModelKey(file.FullName, file.Length, file.LastWriteTimeUtc, deviceKey, precision);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();
            if (_key != key)
            {
                ReleaseModel();
                using var handle = SelectDevice(deviceKey, out var device);
                _model = PrepareModel(file.FullName, handle, device, precision, token);
                _key = key;
                _deviceLabel = device.Label;
            }
            deviceName = _deviceLabel;
            token.ThrowIfCancellationRequested();
            return infer(_model);
        }
    }

    private static HTuple PrepareModel(string file, HTuple device, HalconDlDevice selected, string precision, CancellationToken token)
    {
        using var supported = DeviceParam(device, "precisions");
        if (!supported.SArr.Contains(precision))
            throw new NotSupportedException($"{selected.Label} 不支持 {precision}；可用精度：{string.Join("、", supported.SArr)}。");
        HOperatorSet.ReadDlModel(file, out HTuple model);
        try
        {
            token.ThrowIfCancellationRequested();
            using var converted = ModelParam(model, "precision_is_converted");
            if (converted.S != "true") HOperatorSet.SetDlModelParam(model, "batch_size", 1);
            if (converted.S == "true" || selected.Interface == "none")
            {
                using var existingPrecision = ModelParam(model, "precision");
                if (existingPrecision.S != precision)
                    throw new InvalidOperationException($"模型当前精度为 {existingPrecision.S}，与所选 {precision} 不符。");
                HOperatorSet.SetDlModelParam(model, "device", device);
            }
            else
            {
                using var castPrecisions = DeviceParam(device, "cast_precisions");
                if (!castPrecisions.SArr.Contains(precision))
                    throw new NotSupportedException($"{selected.Label} 不支持将模型优化为 {precision}。");
                // HALCON's AI² plugin supplies its own defaults and validates their keys.
                using (var settings = DeviceParam(device, "optimize_for_inference_params"))
                using (var empty = new HTuple())
                {
                    HOperatorSet.OptimizeDlModelForInference(model, device, precision, empty, settings, out var optimized, out var report);
                    report.Dispose();
                    model.Dispose();
                    model = optimized;
                }
            }
            token.ThrowIfCancellationRequested();
            using var actual = ModelParam(model, "device");
            if (actual.Length != 1 || Describe(actual).Key != selected.Key)
                throw new InvalidOperationException("HALCON 返回的模型推理设备与配方所选设备不一致。");
            return model;
        }
        catch
        {
            model.Dispose();
            throw;
        }
    }

    private static HTuple DeviceParam(HTuple device, string name)
    {
        HOperatorSet.GetDlDeviceParam(device, name, out var value);
        return value;
    }

    private static HTuple ModelParam(HTuple model, string name)
    {
        HOperatorSet.GetDlModelParam(model, name, out var value);
        return value;
    }

    // Only use an already loaded model. Never reload files or retain production images.
    internal void WarmIdleDevice()
    {
        if (!Monitor.TryEnter(_gate)) return;
        try
        {
            if (_disposed || _model == null || !_key.DeviceKey.StartsWith("tensorrt", StringComparison.OrdinalIgnoreCase)) return;
            using var width = ModelParam(_model, "image_width");
            using var height = ModelParam(_model, "image_height");
            using var channels = ModelParam(_model, "image_num_channels");
            if (channels.I is not (1 or 3)) return;
            HOperatorSet.GenImageConst(out var gray, "real", width, height);
            using (gray)
            {
                HOperatorSet.CreateDict(out var sample);
                using (sample)
                using (var empty = new HTuple())
                {
                    if (channels.I == 3)
                    {
                        HOperatorSet.Compose3(gray, gray, gray, out var rgb);
                        using (rgb) HOperatorSet.SetDictObject(rgb, sample, "image");
                    }
                    else HOperatorSet.SetDictObject(gray, sample, "image");
                    HOperatorSet.ApplyDlModel(_model, sample, empty, out var result);
                    result.Dispose();
                }
            }
        }
        finally { Monitor.Exit(_gate); }
    }

    private void ReleaseModel()
    {
        _key = null;
        _model?.Dispose();
        _model = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            ReleaseModel();
        }
    }
#else
    internal static (int Width, int Height, string Precision, IReadOnlyDictionary<int, string> Classes) ReadModelInfo(string file) => throw Unavailable();
    public static IReadOnlyList<HalconDlDevice> GetDevices() => throw Unavailable();
    public void Dispose() { }
#endif
}

#if HALCON_DL
// All parallel targets in a project share a single one-shot timer. Continuous
// work postpones it, and warmup itself never extends the idle window.
internal sealed class TensorRtIdleWarmup : IDisposable
{
    private const int IdleDelayMs = 80;
    private const int PulseIntervalMs = 16;
    private const int WindowMs = 5000;
    private readonly object gate = new();
    private readonly Timer timer;
    private HalconDlRuntime runtime;
    private long lastFrame;
    private int active;
    private bool warming;
    private bool disposed;

    public TensorRtIdleWarmup() => timer = new Timer(Tick);

    public void BeginInference()
    {
        lock (gate)
        {
            if (++active == 1 && !disposed) timer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    public void EndInference(HalconDlRuntime loaded)
    {
        lock (gate)
        {
            if (--active != 0 || disposed || loaded == null) return;
            runtime = loaded;
            lastFrame = Environment.TickCount64;
            timer.Change(IdleDelayMs, Timeout.Infinite);
        }
    }

    private void Tick(object state)
    {
        HalconDlRuntime target;
        lock (gate)
        {
            long idle = Environment.TickCount64 - lastFrame;
            if (disposed || active != 0 || warming || idle >= WindowMs || !StudioSettings.Current.KeepTensorRtWarm) return;
            if (idle < IdleDelayMs) { timer.Change(IdleDelayMs - (int)idle, Timeout.Infinite); return; }
            warming = true;
            target = runtime;
        }
        bool succeeded = false;
        try { target.WarmIdleDevice(); succeeded = true; }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("TensorRT 空闲预热失败：" + error.Message);
        }
        finally
        {
            lock (gate)
            {
                warming = false;
                if (succeeded && !disposed && active == 0) timer.Change(PulseIntervalMs, Timeout.Infinite);
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            timer.Dispose();
        }
    }
}
#endif

using System.Diagnostics;
using System.IO;
using OpenCvSharp;
#if HALCON_DL
using HalconDotNet;
#endif

namespace AiVisionStudio.Services;

public sealed record HalconDlPrediction(int ClassId, string ClassName, double Confidence,
    int X, int Y, int Width, int Height, int AreaPixels);

public sealed record HalconDlResult(string ModelType, string DeviceName, double InferenceMs,
    List<HalconDlPrediction> Candidates, int? ClassId, string ClassName, double? ClassConfidence, Mat MarkedImage)
{
    public IReadOnlyCollection<int> ClassIds { get; init; } = [];
}

/// <summary>
/// 图像训练
/// </summary>
public sealed partial class HalconDlInference : IDisposable
{
    internal void Warm(HalconDlRuntime runtime, HalconModelSession.Key key, CancellationToken token)
    {
#if HALCON_DL
        runtime.WithModel(key.File, key.Device, key.Precision, token, model =>
        {
            using var width = ModelField(model, "image_width");
            using var height = ModelField(model, "image_height");
            using var channels = ModelField(model, "image_num_channels");
            using var sample = new Mat(height.I, width.I,
                channels.I == 1 ? MatType.CV_8UC1 : MatType.CV_8UC3, Scalar.All(127));
            var rect = new Rect(0, 0, width.I, height.I);
            // Use the real preprocessing and execution paths without publishing any
            // image, overlay, result or statistic to the inspection context.
            var prediction = Predict(model, key.File, key.Preprocessing, sample, rect, sample, rect,
                null, .5, 0, token);
            prediction.MarkedImage.Dispose();
            return true;
        }, out _);
#else
        throw HalconDlRuntime.Unavailable();
#endif
    }

    public HalconDlResult Run(HalconDlRuntime runtime, string modelPath, string preprocessPath,
        string deviceKey, string precision, Mat image, Mat roiMask, double minConfidence, int backgroundId,
        CancellationToken token)
    {
#if HALCON_DL
        if (image == null || image.Empty() || image.Depth() != MatType.CV_8U || image.Channels() is not (1 or 3 or 4))
            throw new ArgumentException("HALCON 深度学习输入需要 8 位灰度、BGR 或 BGRA 图像。");
        if (!double.IsFinite(minConfidence) || minConfidence is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(minConfidence), "置信度范围为 0 至 1。");
        if (roiMask != null && (roiMask.Type() != MatType.CV_8UC1 || roiMask.Size() != image.Size()))
            throw new ArgumentException("ROI 掩膜尺寸必须与输入图像一致。");

        var area = roiMask == null ? new Rect(0, 0, image.Width, image.Height) : Cv2.BoundingRect(roiMask);
        if (area.Width <= 0 || area.Height <= 0) throw new ArgumentException("ROI 未覆盖有效像素。");
        using var crop = image.SubMat(area);
        using var bounded = roiMask?.SubMat(area);
        // A mask that fills its bounding box is a plain rectangle: nothing has to be blanked or masked later.
        var mask = bounded != null && Cv2.CountNonZero(bounded) != area.Width * area.Height ? bounded : null;
        // HALCON reads a window of a packed interleaved buffer directly. Only a shaped ROI, a gray crop
        // or a source with row padding needs its own copy of the pixels.
        bool direct = mask == null && image.IsContinuous() && (image.Channels() != 1 || area.Size == image.Size());
        using var packed = direct ? null : new Mat();
        if (mask != null) crop.CopyTo(packed, mask);
        else if (packed != null) crop.CopyTo(packed);
        var pixels = packed ?? image;
        var window = packed == null ? area : new Rect(0, 0, area.Width, area.Height);
        var result = runtime.WithModel(modelPath, deviceKey, precision, token,
            model => Predict(model, modelPath, preprocessPath, pixels, window, image, area, mask, minConfidence, backgroundId, token),
            out var deviceName);
        return result with { DeviceName = deviceName };
#else
        throw HalconDlRuntime.Unavailable();
#endif
    }

#if HALCON_DL
    private HDevEngine _engine;
    private HDevProcedure _preprocess;
    private HDevProcedure _derive;
    private HTuple _preprocessDict;
    private (string File, long Length, DateTime Modified, bool Derived) _preprocessKey;

    private HalconDlResult Predict(HTuple model, string modelPath, string preprocessPath, Mat pixels, Rect window,
        Mat source, Rect area, Mat mask, double threshold, int backgroundId, CancellationToken token)
    {
        using var modelType = ModelField(model, "type");
        string type = modelType.S;
        if (type is not ("classification" or "detection" or "segmentation"))
            throw new NotSupportedException($"当前 HALCON 工具支持分类、目标检测和语义分割。本模型类型为 {type}。");

        EnsureProcedures();
        var settings = Preprocessing(model, modelPath, preprocessPath);
        using var settingsType = DictField(settings, "model_type");
        if (settingsType.S != type)
            throw new ArgumentException($"预处理文件的模型类型 {settingsType.S} 与当前模型 {type} 不匹配。");
        using var empty = new HTuple();
        using var halconImage = CreateImage(pixels, window);
        HOperatorSet.CreateDict(out var sample);
        using (sample)
        {
            HOperatorSet.SetDictObject(halconImage, sample, "image");
            using (var call = new HDevProcedureCall(_preprocess))
            {
                call.SetInputCtrlParamTuple("DLSampleBatch", sample);
                call.SetInputCtrlParamTuple("DLPreprocessParam", settings);
                call.Execute();
            }
            token.ThrowIfCancellationRequested();
            ValidateSampleDimensions(model, sample, modelPath, preprocessPath);
            var watch = Stopwatch.StartNew();
            HOperatorSet.ApplyDlModel(model, sample, empty, out var batch);
            watch.Stop();
            using (batch)
            {
                if (batch.Length != 1) throw new InvalidDataException("HALCON 单图推理返回了意外的结果数量。");
                token.ThrowIfCancellationRequested();
                var marked = new Mat();
                try
                {
                    if (source.Channels() == 1) Cv2.CvtColor(source, marked, ColorConversionCodes.GRAY2BGR);
                    else if (source.Channels() == 4) Cv2.CvtColor(source, marked, ColorConversionCodes.BGRA2BGR);
                    else source.CopyTo(marked);
                    var classes = ModelClasses(model);
                    var result = new HalconDlResult(type, "", watch.Elapsed.TotalMilliseconds, [], null, null, null, marked)
                        { ClassIds = classes.Keys };
                    switch (type)
                    {
                        case "classification": result = ReadClassification(classes, batch, result); break;
                        case "detection": ReadDetections(classes, settings, batch, area, mask, threshold, result); break;
                        case "segmentation": ReadSegmentation(classes, batch, area, mask, threshold, backgroundId, result, token); break;
                    }
                    token.ThrowIfCancellationRequested();
                    HalconResultLabels.Draw(result, area, token);
                    return result;
                }
                catch { marked.Dispose(); throw; }
            }
        }
    }

    private void EnsureProcedures()
    {
        if (_engine != null) return;
        var root = Environment.GetEnvironmentVariable("HALCONROOT") ?? throw new InvalidOperationException("缺少 HALCONROOT。");
        var path = Path.Combine(root, "procedures", "dl");
        if (!File.Exists(Path.Combine(path, "dl_preprocessing.hdpl"))) throw new FileNotFoundException("缺少 HALCON 深度学习预处理过程库。", path);
        var engine = new HDevEngine();
        HDevProcedure preprocess = null;
        try
        {
            engine.AddProcedurePath(path);
            preprocess = new HDevProcedure("preprocess_dl_samples");
            _derive = new HDevProcedure("create_dl_preprocess_param_from_model");
            _preprocess = preprocess;
            _engine = engine;
        }
        catch { preprocess?.Dispose(); engine.Dispose(); throw; }
    }

    /// <summary>Uses the supplied training dictionary; the documented fallback uses no per-image normalization and full domain.</summary>
    private HTuple Preprocessing(HTuple model, string modelPath, string preprocessPath)
    {
        bool derived = string.IsNullOrWhiteSpace(preprocessPath);
        var file = new FileInfo(derived ? modelPath : preprocessPath);
        if (!file.Exists) throw new FileNotFoundException("找不到 HALCON 预处理文件。", file.FullName);
        var key = (file.FullName, file.Length, file.LastWriteTimeUtc, derived);
        if (_preprocessDict != null && _preprocessKey == key) return _preprocessDict;
        using var empty = new HTuple();
        HTuple settings;
        if (derived)
        {
            using var call = new HDevProcedureCall(_derive);
            call.SetInputCtrlParamTuple("DLModelHandle", model);
            call.SetInputCtrlParamTuple("NormalizationType", "none");
            call.SetInputCtrlParamTuple("DomainHandling", "full_domain");
            call.SetInputCtrlParamTuple("SetBackgroundID", empty);
            call.SetInputCtrlParamTuple("ClassIDsBackground", empty);
            call.SetInputCtrlParamTuple("GenParam", empty);
            call.Execute();
            settings = call.GetOutputCtrlParamTuple("DLPreprocessParam");
        }
        else HOperatorSet.ReadDict(file.FullName, empty, empty, out settings);
        _preprocessDict?.Dispose();
        _preprocessDict = settings;
        _preprocessKey = key;
        return settings;
    }

    /// <summary>Copies <paramref name="window"/> of a packed 8-bit buffer into a HALCON image.
    /// A gray buffer is taken whole.</summary>
    private static HObject CreateImage(Mat pixels, Rect window)
    {
        if (pixels.Channels() == 1)
        {
            HOperatorSet.GenImage1(out var gray, "byte", pixels.Width, pixels.Height, pixels.Data.ToInt64());
            return gray;
        }
        HOperatorSet.GenImageInterleaved(out var rgb, pixels.Data.ToInt64(), pixels.Channels() == 4 ? "bgrx" : "bgr",
            pixels.Width, pixels.Height, -1, "byte", window.Width, window.Height, window.Y, window.X, -1, 0);
        return rgb;
    }

    /// <summary>校验真正送入推理的图像；采集图和裁切后的 ROI 可以是任意尺寸。</summary>
    private static void ValidateSampleDimensions(HTuple model, HTuple sample, string modelPath, string preprocessPath)
    {
        using var expected = ModelField(model, "image_dimensions");
        HOperatorSet.GetDictObject(out var image, sample, "image");
        using (image)
        {
            HOperatorSet.GetImageSize(image, out var width, out var height);
            using (width)
            using (height)
            {
                HOperatorSet.CountChannels(image, out var channels);
                using (channels)
                {
                    if (width.I == expected[0].I && height.I == expected[1].I && channels.I == expected[2].I)
                        return;
                    string source = string.IsNullOrWhiteSpace(preprocessPath)
                        ? "从模型生成的预处理参数" : $"预处理字典“{Path.GetFileName(preprocessPath)}”";
                    throw new InvalidDataException(
                        $"模型“{Path.GetFileName(modelPath)}”要求输入 {expected[0].I} × {expected[1].I}（{expected[2].I} 通道），" +
                        $"{source}实际输出 {width.I} × {height.I}（{channels.I} 通道）。请在“训练预处理字典”选择与模型配套的 .hdict。");
                }
            }
        }
    }

    private static HTuple ModelField(HTuple model, string key)
    {
        HOperatorSet.GetDlModelParam(model, key, out var value);
        return value;
    }

    private static HTuple DictField(HTuple dict, string key)
    {
        HOperatorSet.GetDictTuple(dict, key, out var value);
        return value;
    }

    private static bool HasKey(HTuple dict, string key)
    {
        HOperatorSet.GetDictParam(dict, "key_exists", key, out var exists);
        using (exists) return exists.I != 0;
    }
#endif

    public void Dispose()
    {
#if HALCON_DL
        _preprocessDict?.Dispose();
        _derive?.Dispose();
        _preprocess?.Dispose();
        _engine?.Dispose();
        _preprocessDict = null;
        _derive = _preprocess = null;
        _engine = null;
#endif
    }
}

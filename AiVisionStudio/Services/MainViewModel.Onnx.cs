using System.IO;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using Microsoft.ML.OnnxRuntime;
using SealInspection.DeepLearning;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public partial class MainViewModel
{
    // 两个文件分别缓存，修改 NG ID 或单独换 JSON 时不必再加载 ONNX。
    private readonly OnnxPreview _onnxInput = new("模型输入", ".onnx", ReadOnnxInput);
    private readonly OnnxPreview _onnxLabels = new("模型类别", ".json", ReadOnnxLabels);

    private void RefreshOnnxHints()
    {
        string PathValue(string name)
        {
            var node = AllParameterNodes.FirstOrDefault(n => n.Name == name);
            return node?.IsBound == true
                ? Algorithm.ParamBag.FromYaml(SelectedOperation.ParametersRaw as YamlNode, null, _engine.Context).Str(name).Trim()
                : node?.Value?.Trim() ?? "";
        }

        var model = PathValue("Model File");
        var config = PathValue("Config File");
        _onnxInput.Refresh(model, ProjectDirectory, ShowOnnxHints);
        _onnxLabels.Refresh(SealInferenceSession.ConfigPath(model, config), ProjectDirectory, ShowOnnxHints);
        ShowOnnxHints();
    }

    private void ShowOnnxHints()
    {
        if (_disposed || _disposeRequested || SelectedOperation?.Driver != "ONNX Segmentation") return;
        var target = AllParameterNodes.FirstOrDefault(n => n.Name == "Defect Class IDs");
        if (target == null) return;
        target.ModelClassHint = string.Join(Environment.NewLine,
            new[] { _onnxInput.Text, _onnxLabels.Text }.Where(s => !string.IsNullOrEmpty(s)));

        // 旧工程没有 ID 字段，界面按原先的“全部前景类别”回显，打开工程本身不改写配方。
        var values = GetChild(SelectedOperation.ParametersRaw as YamlMappingNode, "value") as YamlMappingNode;
        if (target.HasError || target.IsBound || GetChild(values, target.Name) != null) return;
        var defaults = _onnxLabels.ClassCount > 1
            ? string.Join(",", Enumerable.Range(1, _onnxLabels.ClassCount - 1)) : "";
        var item = Params.First(p => p.Name == target.Name);
        if (item.Value == defaults) return;
        item.PropertyChanged -= OnParameterChanged;
        try { item.Value = defaults; }
        finally { item.PropertyChanged += OnParameterChanged; }
        target.SetValueWithoutCommit(defaults);
    }

    private static (string Text, int Count) ReadOnnxInput(string path)
    {
        using var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_DISABLE_ALL, IntraOpNumThreads = 1 };
        using var model = new InferenceSession(path, options);
        if (model.InputMetadata.Count != 1)
            throw new InvalidDataException("需要一个 RGB 图像输入");
        var input = model.InputMetadata[model.InputNames[0]];
        if (!input.IsTensor || input.Dimensions.Length != 4 || input.Dimensions[1] != 3)
            throw new InvalidDataException("需要 [1,3,H,W] 图像输入");
        string type = input.ElementType == typeof(float) ? "Float32" : input.ElementType == typeof(Float16)
            ? "Float16" : throw new InvalidDataException("输入类型须为 Float32 或 Float16");
        static string Size(int n) => n > 0 ? n.ToString() : "动态";
        return ($"{Size(input.Dimensions[3])} × {Size(input.Dimensions[2])} · {type}", 0);
    }

    private static (string Text, int Count) ReadOnnxLabels(string path)
    {
        var labels = OnnxSegmentation.LoadContract(path).Labels;
        return (string.Join("　·　", labels.Select((name, id) => $"{id} {name}")), labels.Length);
    }

    private sealed class OnnxPreview(string title, string extension, Func<string, (string Text, int Count)> read)
    {
        private (string Path, long Bytes, DateTime Modified)? _file;
        public string Text { get; private set; }
        public int ClassCount { get; private set; }

        public void Refresh(string path, string directory, Action notify)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) { Reset(""); return; }
                var file = new FileInfo(Path.GetFullPath(path, directory));
                if (!file.Extension.Equals(extension, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"请选择 {extension} 文件");
                if (!file.Exists) throw new FileNotFoundException($"找不到 {file.Name}");
                var key = (file.FullName, file.Length, file.LastWriteTimeUtc);
                if (_file == key) return;
                Reset($"{title}　正在读取…");
                _file = key;
                _ = LoadAsync(key, notify);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
            {
                Reset($"{title}　{ex.Message}");
            }
        }

        private void Reset(string text)
        {
            _file = null;
            Text = text;
            ClassCount = 0;
        }

        private async Task LoadAsync((string Path, long Bytes, DateTime Modified) key, Action notify)
        {
            (string Text, int Count) preview;
            try { preview = await Task.Run(() => read(key.Path)).ConfigureAwait(false); }
            catch (Exception ex) { preview = ($"读取失败：{ex.Message}", 0); }
            await OnUiAsync(() =>
            {
                if (_file != key) return;
                Text = $"{title}　{preview.Text}";
                ClassCount = preview.Count;
                notify();
            });
        }
    }
}

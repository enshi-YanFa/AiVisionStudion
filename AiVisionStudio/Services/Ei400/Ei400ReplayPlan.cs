using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

// 本地回放绕过硬件采集。只接受已核对过的采集→检测双步骤分支，不解释工程脚本，不调用设备。
// 用回放专用的参数副本注入演示权重。工程内的生产模型路径及算子配置保持原样。
internal sealed record Ei400ReplayPlan(Ei400Settings Settings, string Project, string WriteRoot, ReplayStep[] Steps);
internal sealed record ReplayStep(string Uuid, bool Measure, YamlMappingNode Values, bool WhitePlate = false);

public partial class MainViewModel
{
    internal Ei400Replay PrepareReplay(Ei400ReplayRecipe recipe)
    {
        var names = CheckReplay();
        if (recipe.Lanes.Length != names.Length)
            throw new InvalidDataException("图片清单路数与工程拍照工位数不一致。");
        var devices = ReadDevices();
        var board = devices.Single(d => d.IsEi400).Ei400.Copy();
        if (board.Archive?.CaptureOnly == true)
        {
            board.Validate(devices.Single(d => d.IsEi400).Host, false);
            if (recipe.DemoModel != null) throw new InvalidDataException("只存图回放清单不能带演示模型。");
            var main = Operations.SingleOrDefault(o => o.Enabled && o.Driver == "Parallel Call");
            if (main == null) throw new InvalidDataException("请先切换到只存图主流程。");
            ValidateCaptureBranches(board, main.Uuid);
            return new(recipe, new(board, ProjectDirectory, WriteRoot, []));
        }
        var steps = new List<ReplayStep>();
        if (names.Length == 5 || recipe.DemoModel != null)
        {
            var calls = Programs.SelectMany(p => p.Operations)
                .Where(o => o.Enabled && o.Driver == "Parallel Call").ToArray();
            if (calls.Length != 1) throw new InvalidDataException("请检查并行分支配置。");
            var call = ParamBag.FromYaml(calls[0].ParametersRaw as YamlNode);
            if (!call.Bool("Independent Queues") || call.Int("Target Count") != names.Length)
                throw new InvalidDataException("请核对独立相机队列和分支数量。");
            var targets = Enumerable.Range(1, names.Length)
                .Select(i => call.Group($"Target{i}")?.GetValueOrDefault("Program")?.ToString()).ToArray();
            var images = new HashSet<int>();
            for (int k = 0; k < names.Length; k++)
            {
                var c = board.Cameras[k];
                bool measure = names.Length == 5 && k == 1;
                string label = $"CCD{k + 1}";
                var program = Programs.SingleOrDefault(p => targets.Contains(p.Name) &&
                    p.Operations.Any(o => o.Uuid == c.OperationId));
                var active = program?.Operations.Where(o => o.Enabled).ToArray();
                if (active?.Length != 2 || active[0].Driver != "ES Device Acquire" || active[1].Uuid != c.OperationId ||
                    active[1].Driver != (measure ? PartDimensionsOp.Id : "ONNX Segmentation") ||
                    c.ResultKey != (measure ? "Measured" : "Result"))
                    throw new InvalidDataException($"请核对 {label} 的采集、{(measure ? "长宽测量" : "深度缺陷检测")}步骤和输出字段。");
                var input = ParamBag.FromYaml(active[0].ParametersRaw as YamlNode);
                var node = active[1].ParametersRaw as YamlMappingNode;
                var p = ParamBag.FromYaml(node);
                if (input.Str("Device") != c.DeviceId || input.Int("IM Out") != p.Int("IM In") ||
                    !images.Add(p.Int("IM In")) || !images.Add(p.Int("IM Out")) ||
                    p.Bindings.Count != 0 || p.Globals.Count != 0 || node?["value"] is not YamlMappingNode original)
                    throw new InvalidDataException($"{label} 输入输出图层、相机或参数绑定不适用于本地回放。");
                var values = new YamlMappingNode();
                foreach (var pair in original.Children)
                    values.Add(pair.Key, pair.Value);
                if (!measure && recipe.DemoModel != null)
                {
                    values.Children["Model File"] = new YamlScalarNode(recipe.DemoModel);
                    values.Children.Remove("Config File"); // 演示模型使用自己的同名 JSON。
                }
                steps.Add(new(c.OperationId, measure, values, !measure && recipe.DemoModel != null));
            }
        }
        return new(recipe, new(board, ProjectDirectory, WriteRoot, steps.ToArray()));
    }
}

internal sealed class ReplayInspector : IDisposable
{
    private readonly ReplayStep _step;
    private readonly OpContext _ctx;
    private readonly ParamBag _parameters;
    private readonly IOperator _operator;

    internal ReplayInspector(string project, ReplayStep step, CancellationToken token)
    {
        _step = step;
        _ctx = new() { ProjectDir = project, OperationUuid = step.Uuid, OperationVersion = 1, CancellationToken = token };
        _parameters = ParamBag.FromYaml(step.Values, null, _ctx);
        _operator = step.Measure ? new PartDimensionsOp() : new OnnxSegmentationOp();
    }

    internal void Warm()
    {
        if (_step.Measure) return;
        string model = _ctx.ResolvePath(_parameters.Str("Model File"));
        if (string.IsNullOrEmpty(model) || model.StartsWith(@"\\") || !File.Exists(model))
            throw new InvalidDataException("请核对本地模型路径。");
        var device = SealInferenceSession.ParseDevice(_parameters.Str("Inference Device", "CPU"));
        var config = _ctx.ResolvePath(_parameters.Str("Config File").Trim());
        if (config?.StartsWith(@"\\") == true) throw new InvalidDataException("请使用本地 ONNX 配置文件。");
        OnnxSegmentationOp.SessionFor(_ctx, _step.Uuid).Warm(model, device, _ctx.CancellationToken, config);
    }

    internal ReplayImage Run(string path, int station, ulong id, Ei400Archive archive)
    {
        double start = Ei400Event.Now;
        var image = ReplayImage.Decode(path, ImreadModes.Unchanged);
        _ctx.SetImage(_parameters.Int("IM In"), image);
        if (image.Empty()) throw new InvalidDataException("无效的回放图像。");
        archive?.Capture(station, id, image);
        if (_step.WhitePlate && !ReplayImage.HasWhiteBackgroundPlate(image))
            return ReplayImage.Unknown(path, station, id, image, archive, start);
        _ctx.Vars = new VarPool();
        _ctx.FrameStartedAt = DateTimeOffset.Now;
        bool ran;
        try { ran = _operator.Run(_ctx, _parameters); }
        catch (InvalidDataException ex) when (_step.Measure && PartDimensionsOp.NotLocated(ex))
        {
            return ReplayImage.Unknown(path, station, id, image, archive, start);
        }
        if (!ran || _ctx.Vars.Get("InspectionCompleted") is not true ||
            _ctx.Vars.Get("Result") is not bool ok || _ctx.Vars.Get("Image") is not Mat preview ||
            preview.Empty() || preview.Type() != MatType.CV_8UC3)
            throw new InvalidDataException($"CCD{station + 1} 未完成有效检测。");
        var size = _step.Measure ? PartSize.Read(_ctx.Vars) : null;
        int? count = _ctx.Vars.Get("DefectCount") as int?;
        if (!_step.Measure && (count == null || (count == 0) != ok))
            throw new InvalidDataException($"CCD{station + 1} 缺陷计数与判定不一致。");
        archive?.Finish(station, id, ok, size, count, preview);
        var retained = new Mat(preview, new Rect(0, 0, preview.Width, preview.Height));
        return new(path, retained, count ?? 0, 0, Ei400Event.Now - start, size, _ctx.Vars.Get("Provider") as string);
    }

    public void Dispose()
    {
        _ctx.Images.Dispose();
        _ctx.DisposeResources();
        _ctx.DeviceRuntime.Dispose();
    }
}

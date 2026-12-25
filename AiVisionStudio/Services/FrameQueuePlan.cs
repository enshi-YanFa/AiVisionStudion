using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public partial class MainViewModel
{
    // 预热复用分支自己的模型会话，避免初始化耗时消耗首批工件的队列容量。
    private async Task WarmQueueModelsAsync(bool checkingDevices, CancellationToken token)
    {
        foreach (var (program, op, scope) in StaticRunPaths().Where(x => x.Op.Driver == "ONNX Segmentation"))
        {
            token.ThrowIfCancellationRequested();
            var p = ParamBag.FromYaml(op.ParametersRaw as YamlNode);
            if (p.Bindings.Keys.Concat(p.Globals.Keys).Any(k => k is "Model File" or "Config File" or "Inference Device"))
            {
                Log($"{program.Name} / {op.Name}：模型或设备由运行结果指定，无法在取图前预热。", true);
                continue;
            }
            var device = SealInferenceSession.ParseDevice(p.Str("Inference Device", "Cpu"));
            // 启动检测的设备自检已经负责 GPU 预热，普通连续运行也需要同样的保护。
            if (checkingDevices && device == SealInspection.DeepLearning.InferenceDevice.Gpu) continue;
            var file = scope.ResolvePath(p.Str("Model File"));
            var config = scope.ResolvePath(p.Str("Config File").Trim());
            Status = $"正在预热 {device} 模型，尚未开始队列取图：{program.Name} / {op.Name}";
            var session = OnnxSegmentationOp.SessionFor(scope, op.Uuid);
            try { await Task.Run(() => session.Warm(file, device, token, config), token); }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                throw new InvalidOperationException($"{program.Name} / {op.Name}：队列启动前模型预热失败，{error.Message}", error);
            }
        }
        token.ThrowIfCancellationRequested();
    }

    // 独立消费是明确选择的连续运行方式。普通并行调用仍按整批提交。
    internal string IndependentQueueCall(IReadOnlyList<DeviceProfile> devices, DeviceProfile[] queued)
    {
        var calls = Programs.SelectMany(p => p.Operations).Where(o => o.Enabled && o.Driver == "Parallel Call" &&
            o.ParametersRaw is YamlMappingNode raw && bool.TryParse(GetChild(GetChild(raw, "value") as YamlMappingNode ?? raw,
                "Independent Queues")?.ToString(), out var enabled) && enabled).ToHashSet();
        if (calls.Count == 0) return null;
        var active = StaticRunPaths(includeNative: true).Where(x => calls.Contains(x.Op)).ToArray();
        if (active.Length == 0) return null;
        var call = active[0].Op;
        if (active.Length != 1 || !Operations.Contains(call) || Operations.Count(o => o.Enabled) != 1)
            throw new ArgumentException("各相机独立循环持续至手动停止，主程序只能启用该并行调用。");
        var p = ParamBag.FromYaml(call.ParametersRaw as YamlMappingNode);
        if (p.Bindings.Count + p.Globals.Count != 0)
            throw new ArgumentException("各相机独立循环需要固定的分支和图层权限。");
        int count = Models.ParallelCallSettings.ReadCount(p.Raw("Target Count"));
        var seen = new HashSet<string>();
        var slots = new HashSet<int>();
        for (int i = 1; i <= count; i++)
        {
            var target = p.Group("Target" + i);
            var name = Convert.ToString(target?.GetValueOrDefault("Program"));
            var program = Programs.SingleOrDefault(x => x.Name == name);
            var first = program?.Operations.FirstOrDefault(o => o.Enabled);
            if (first?.Driver != "ES Device Acquire")
                throw new ArgumentException($"分支 {i}：请在子程序首行启用设备采集。");
            var input = ParamBag.FromYaml(first.ParametersRaw as YamlMappingNode);
            if (input.Bindings.Count + input.Globals.Count != 0)
                throw new ArgumentException($"分支 {i}：独立循环需要固定相机和输出图层。");
            var camera = DeviceAcquireOp.CaptureProfile(devices, input);
            if (!camera.FrameQueueEnabled || !queued.Any(d => d.Id == camera.Id) || !seen.Add(camera.Id))
                throw new ArgumentException($"分支 {i}：请为每路分配一台不同的硬触发队列相机。");
            int slot = input.Int("IM Out", camera.ImageSlot);
            if (target.GetValueOrDefault("IM Write Permission") is not IReadOnlyDictionary<string, object> outputs ||
                outputs.GetValueOrDefault("IM" + slot) is not true)
                throw new ArgumentException($"分支 {i}：缺少相机输出 IM{slot} 写权限。");
            foreach (var item in outputs.Where(kv => kv.Value is true))
                if (!item.Key.StartsWith("IM") || !int.TryParse(item.Key.AsSpan(2), out int n) ||
                    n is < 0 or > 31 || !slots.Add(n))
                    throw new ArgumentException($"分支 {i}：图层 {item.Key} 写权限无效或重复。");
        }
        if (seen.Count != queued.Length)
            throw new ArgumentException("独立循环中每个分支只能有一个队列取图入口。");
        return call.Uuid;
    }

    // 只启动当前入口静态可达的相机。未引用的备用设备不能因勾选队列而自行开始采集。
    internal DeviceProfile[] PlanFrameQueues(IReadOnlyList<DeviceProfile> devices)
    {
        if (!devices.Any(d => d.Enabled && d.IsAreaCamera && d.FrameQueueEnabled) &&
            !Programs.SelectMany(p => p.Operations).Any(o => o.Enabled && o.Driver == "ES Device Acquire" &&
                o.ParametersRaw is YamlMappingNode map &&
                GetChild(GetChild(map, "value") as YamlMappingNode ?? map, "AcquisitionMode")?.ToString() == "队列取图"))
            return [];

        var paths = StaticRunPaths(includeNative: true).ToArray();
        var cameras = new List<DeviceProfile>();
        var direct = new List<DeviceProfile>();
        foreach (var (_, op, _) in paths)
        {
            if (op.Driver is "Call" or "Parallel Call")
            {
                var call = ParamBag.FromYaml(op.ParametersRaw as YamlNode);
                if (call.Bindings.Count + call.Globals.Count != 0)
                    throw new ArgumentException($"{op.Name}：后台图像队列需要在启动前确定采集路径，请使用固定子程序和分支。");
            }
            if (op.Driver is not ("ES Device Acquire" or "Capture" or SerialLightOp.DriverName)) continue;
            var p = ParamBag.FromYaml(op.ParametersRaw as YamlNode);
            if (p.Bindings.ContainsKey("Device") || p.Globals.ContainsKey("Device") ||
                p.Bindings.ContainsKey("AcquisitionMode") || p.Globals.ContainsKey("AcquisitionMode"))
                throw new ArgumentException($"{op.Name}：启用图像队列时请固定设备和取图方式。");
            foreach (var device in CaptureInputs(op, devices, p).Where(d => d.Enabled && d.IsAreaCamera))
            {
                if (!device.FrameQueueEnabled) { direct.Add(device); continue; }
                if (op.Driver == SerialLightOp.DriverName)
                    throw new ArgumentException($"{device.Name}：串口光源联动的开关灯时序不能使用后台图像队列。");
                if (p.Bindings.Keys.Concat(p.Globals.Keys).Any(k => k != "IM Out"))
                    throw new ArgumentException($"{op.Name}：后台取流需要固定的相机配置，请取消动态采集参数绑定。");
                if (NativeCaptureOp.Settings(p).Count > 1)
                    throw new ArgumentException($"{device.Name}：队列取图不支持连拍，请把采集数量设为 1。");
                device.Validate();
                if (cameras.Any(c => c.Id == device.Id || DeviceRuntime.SameAreaCamera(c, device)))
                    throw new ArgumentException($"{device.Name}：每台队列相机只保留一个取图入口，请检查重复通道或并行分支。");
                cameras.Add(device);
            }
        }
        if (cameras.Count == 0) return [];
        if (UseNativeKernel) throw new InvalidOperationException("图像队列需要使用自有源码内核。");
        if (IsExecutionPaused || paths.Any(x => x.Op.Breakpoint))
            throw new InvalidOperationException("图像队列连续运行时无法保留断点前的图像，请先停止调试并关闭断点。");
        if (devices.Any(d => d.IsCaptureSignalSource) || paths.Any(x => InspectionCycle.IsTrigger(x.Op)))
            throw new InvalidOperationException("后台图像队列无法确认通信拍照指令与外部帧的对应关系，请使用独立硬触发流程。");
        foreach (var (_, op, _) in paths.Where(x => x.Op.Driver == "ES Device Exchange"))
        {
            var p = ParamBag.FromYaml(op.ParametersRaw as YamlNode);
            if (p.Str("Action") is "Start / Connect" or "Stop / Disconnect" &&
                cameras.Any(d => d.Id == p.Str("Device") || d.Name == p.Str("Device")))
                throw new ArgumentException($"{op.Name}：相机已由图像队列管理，请移除流程中对同一台相机的连接或断开操作。");
        }
        foreach (var camera in cameras)
        {
            if (direct.Any(d => DeviceRuntime.SameAreaCamera(camera, d)))
                throw new ArgumentException($"{camera.Name}：同一台相机不能同时直接采集和队列取图。");
            if (cameras.Concat(direct).Any(d => d.Protocol == camera.Protocol &&
                string.IsNullOrWhiteSpace(d.SerialNumber) != string.IsNullOrWhiteSpace(camera.SerialNumber)))
                throw new ArgumentException($"{camera.Name}：为避免重复打开同一物理相机，请统一使用序列号或索引选机。");
        }
        return cameras.ToArray();
    }
}

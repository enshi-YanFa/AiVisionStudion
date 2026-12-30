using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public partial class MainViewModel
{
    internal Func<DeviceProfile, bool> ConfirmEi400 { get; set; }

    // 原机控制板卡，视觉端只订阅板卡计数和相机队列。不允许脱离读数直接按帧号拼组。
    private void PlanCaptureOnly(IReadOnlyList<DeviceProfile> devices, DeviceProfile[] queued, string independentCall, DeviceProfile local)
    {
        var s = local.Ei400;
        if (!local.Enabled || s.Sort || devices.Any(d => d.Enabled && d != local && !d.IsAreaCamera))
            throw new InvalidOperationException("只存图需要启用只读 EI400H 和全部硬触发相机，不允许其他控制设备。");
        if (independentCall == null || queued.Length != s.Cameras.Count ||
            s.Cameras.Any(c => queued.Count(d => d.Id == c.DeviceId && d.Enabled) != 1))
            throw new InvalidOperationException("请在主流程逐路绑定独立队列相机。");
        if (!s.SinglePartTrial && s.FrameWindowMs <= s.PollMs)
            throw new InvalidOperationException("请在图像保存页填写实测取图窗口，须大于轮询周期。");
        s.TrialWaitMs = s.SinglePartTrial ? queued.Max(d => d.TimeoutMs) : 0;
        if (s.SinglePartTrial && (s.TrialWaitMs <= s.PollMs || s.TrialWaitMs > 60000))
            throw new InvalidOperationException("单件试采需有效的相机超时，且须大于轮询周期。");
        if (queued.Any(d => !d.KeepCameraParameters))
            throw new InvalidOperationException("只存图工程的相机必须沿用现场硬触发参数。请重新应用设备配置。");
        foreach (var camera in queued) Ei400CameraGuard.Validate(camera, true);
        ValidateCaptureBranches(s, independentCall);
    }

    private void ValidateCaptureBranches(Ei400Settings s, string callId)
    {
        var call = Operations.Single(o => o.Uuid == callId && o.Enabled && o.Driver == "Parallel Call");
        var p = ParamBag.FromYaml(call.ParametersRaw as YamlNode);
        if (Operations.Count(o => o.Enabled) != 1 || !p.Bool("Independent Queues") || p.Int("Target Count") != s.Cameras.Count ||
            p.Bindings.Count + p.Globals.Count != 0)
            throw new InvalidOperationException("只存图入口必须是固定的独立相机并行调用。");
        var slots = new HashSet<int>();
        for (int k = 0; k < s.Cameras.Count; k++)
        {
            var target = p.Group($"Target{k + 1}");
            string name = Convert.ToString(target?.GetValueOrDefault("Program"));
            var steps = Programs.SingleOrDefault(x => x.Name == name)?.Operations.Where(o => o.Enabled).ToArray();
            if (steps is not [{ Driver: "ES Device Acquire" }])
                throw new InvalidOperationException($"CCD{k + 1} 只存图分支只允许一条设备采集步骤。");
            var source = ParamBag.FromYaml(steps[0].ParametersRaw as YamlNode);
            int slot = source.Int("IM Out", -1);
            if (source.Str("Device") != s.Cameras[k].DeviceId || source.Bindings.Count + source.Globals.Count != 0 ||
                slot is < 0 or > 31 || !slots.Add(slot) ||
                target.GetValueOrDefault("IM Write Permission") is not IReadOnlyDictionary<string, object> outputs ||
                outputs.GetValueOrDefault("IM" + slot) is not true)
                throw new InvalidOperationException($"CCD{k + 1} 只存图分支的相机或图层权限不匹配。");
        }
    }

    internal DeviceProfile PlanEi400(IReadOnlyList<DeviceProfile> devices, DeviceProfile[] queued, string independentCall)
    {
        var local = devices.SingleOrDefault(d => d.IsEi400 && d.Ei400?.Archive?.CaptureOnly == true);
        if (local != null) PlanCaptureOnly(devices, queued, independentCall, local);
        var cards = devices.Where(d => d.IsEi400 && d.Enabled).ToArray();
        if (cards.Length == 0) return null;
        if (cards.Length > 1) throw new InvalidOperationException("只能启用一台 EI400H。");
        var board = cards[0];
        board.Validate();
        if (UseNativeKernel) throw new InvalidOperationException("EI400H 需要使用自有源码内核。");
        var s = board.Ei400;
        if (!s.Sort) return board;
        if (independentCall == null || queued.Length != s.Cameras.Count)
            throw new InvalidOperationException("EI400H 分选需要各相机独立循环，队列数量须与拍照工位一致。");

        var call = Operations.Single(o => o.Uuid == independentCall);
        var parameters = ParamBag.FromYaml(call.ParametersRaw as YamlNode);
        int branches = ParallelCallSettings.ReadCount(parameters.Raw("Target Count"));
        var found = new HashSet<string>(StringComparer.Ordinal);
        int sizeStations = 0;
        for (int i = 1; i <= branches; i++)
        {
            string name = Convert.ToString(parameters.Group("Target" + i)?.GetValueOrDefault("Program"));
            var steps = Programs.Single(x => x.Name == name).Operations.Where(o => o.Enabled).ToArray();
            var camera = DeviceAcquireOp.CaptureProfile(devices, ParamBag.FromYaml(steps[0].ParametersRaw as YamlNode));
            var binding = s.Cameras.SingleOrDefault(c => c.DeviceId == camera.Id);
            if (binding == null || !found.Add(camera.Id) || !queued.Any(d => d.Id == camera.Id && d.Enabled))
                throw new InvalidOperationException($"EI400H 无法将 {name} 的队列相机与工位一一匹配。");
            if (steps.Skip(1).Count(o => o.Uuid == binding.OperationId) != 1)
                throw new InvalidOperationException($"EI400H 相机 {camera.Name} 的判定步骤已停用、缺失或不在分支 {name} 中。");
            var decision = steps.Single(o => o.Uuid == binding.OperationId);
            if (decision.Driver == "ONNX Segmentation")
            {
                var rule = ParamBag.FromYaml(decision.ParametersRaw as YamlNode);
                if (rule.Has("Defect Class IDs") && string.IsNullOrWhiteSpace(rule.TextValue("Defect Class IDs")))
                    throw new InvalidOperationException($"EI400H 分选需要质量判定，请先设置 {name} 的 NG 类别 ID。");
            }
            if (decision.Driver == PartDimensionsOp.Id)
            {
                if (++sizeStations > 1 || binding.ResultKey != "Measured" || branches == 1)
                    throw new InvalidOperationException("长宽仅记录，须绑定一个 Measured 工位并保留外观判定工位。");
            }
            else if (binding.ResultKey == "Measured")
                throw new InvalidOperationException($"请将 {name} 的 Measured 绑定到长宽测量步骤。");
            if (steps.Skip(1).Any(o => o.Driver is "ES Device Acquire" or "Capture"))
                throw new InvalidOperationException($"EI400H 分支 {name} 不能再次采集。");
        }
        if (found.Count != s.Cameras.Count) throw new InvalidOperationException("EI400H 拍照工位绑定不完整。");
        return board;
    }
}

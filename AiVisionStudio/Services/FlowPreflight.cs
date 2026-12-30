using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

internal sealed class FlowConfigurationError(Operation operation, string message) : InvalidOperationException(message)
{
    internal Operation Operation { get; } = operation;
}

public partial class ExecutionEngine
{
    internal static void CheckFlow(ProgramModel entry, IEnumerable<ProgramModel> programs, IEnumerable<string> recipes,
        Operation through = null, List<Operation> enabledEntry = null, Action<ParamBag> checkArchive = null)
    {
        var byName = programs.ToDictionary(p => p.Name, StringComparer.Ordinal);
        var recipeNames = recipes.ToHashSet(StringComparer.Ordinal);
        var checkedPrograms = new HashSet<ProgramModel>();
        var path = new List<ProgramModel>();
        Visit(entry);

        void Visit(ProgramModel program)
        {
            if (!checkedPrograms.Add(program)) return;
            path.Add(program);
            var ops = program.Operations.ToList();
            var frame = new Frame(ops);
            if (ops.FirstOrDefault(o => o.Enabled && o.Driver is MultiShotSession.Trigger or MultiShotSession.Check
                    or MultiShotSession.Policy or MultiShotSession.Summary) is { } multi)
            {
                if (program != entry || !ops[0].Enabled || ops[0].Driver != MultiShotSession.Trigger)
                    throw new FlowConfigurationError(multi, "多拍工具须在主程序内使用，首行放置多拍触发");
                try { MultiShotSession.ValidateFlow(ops); }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                { throw new FlowConfigurationError(multi, ex.Message); }
            }
            var last = program == entry && through != null ? ops.IndexOf(through) : ops.Count - 1;
            for (int i = 0; i <= last; i++)
            {
                var op = ops[i];
                if (!op.Enabled)
                {
                    if (frame.Ends.TryGetValue(i, out var end)) i = end;
                    continue;
                }
                // 记录入口程序实际启用的行，整块禁用时也跳过其中未单独禁用的子项。
                if (program == entry) enabledEntry?.Add(op);
                if (op.Driver is not (ImageFrameMeanOp.DriverName or ImageFrameMeanOp.ExposureDriver or "ES Device Acquire" or "Capture" or "Call" or "Jump" or "Parallel Call" or "SwitchRecipe" or "Production Archive")) continue;
                try { CheckNode(op, frame, i); }
                catch (FlowConfigurationError) { throw; }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or OverflowException or System.IO.IOException or NotSupportedException)
                { throw new FlowConfigurationError(op, ex.Message); }
            }
            path.RemoveAt(path.Count - 1);
        }

        void CheckNode(Operation op, Frame frame, int index)
        {
            var p = ParamBag.FromYaml(op.ParametersRaw as YamlNode);
            if (op.Driver == "Production Archive")
            {
                checkArchive?.Invoke(p);
                return;
            }
            bool Bound(string key) => p.Bindings.ContainsKey(key) || p.Globals.ContainsKey(key);
            if (op.Driver is ImageFrameMeanOp.DriverName or ImageFrameMeanOp.ExposureDriver or "ES Device Acquire" or "Capture")
            {
                if (p.Bindings.Count > 0 || p.Globals.Count > 0) return;
                if (ImageFrameMeanOp.HasFrameInputs(op.Driver))
                    ImageFrameMeanOp.Layout(p);
                else
                    NativeCaptureOp.CheckSlots(p, op.Driver == "Capture");
                return;
            }
            if (op.Driver is "Jump" or "SwitchRecipe")
            {
                if (Bound("Active") || Bound("Reverse Active")) return;
                bool active = op.Driver == "Jump" ? ControlValues.Bool(ControlValues.Read(p, "Active", true)) : p.Bool("Active", true);
                if (!(active ^ p.Bool("Reverse Active"))) return;
                if (op.Driver == "Jump" && !Bound("Target")) frame.FindLabel(FlowLabels.Target(op, p), index);
                if (op.Driver == "SwitchRecipe" && !Bound("Recipe") && !recipeNames.Contains(p.Str("Recipe")))
                    throw new FlowConfigurationError(op, "配方不存在：" + p.Str("Recipe"));
                return;
            }
            if (op.Driver == "Call")
            {
                if (!Bound("Target")) CheckCall(p.Str("Target"));
                return;
            }

            if (Bound("Target Count")) return;
            int count = ParallelCallSettings.ReadCount(p.Raw("Target Count"));
            var writers = new Dictionary<int, int>();
            for (int i = 1; i <= count; i++)
            {
                string key = "Target" + i;
                if (Bound(key)) continue;
                var group = p.LiteralValues.GetValueOrDefault(key) as IReadOnlyDictionary<string, object>
                    ?? throw new FlowConfigurationError(op, $"未配置并行目标 {i}");
                if (!Bound(key + ".Program"))
                {
                    var name = Convert.ToString(group.GetValueOrDefault("Program"));
                    if (!byName.ContainsKey(name ?? ""))
                        throw new FlowConfigurationError(op, $"并行目标 {i} 未选择有效的子程序：{name}");
                    CheckCall(name);
                }
                var permission = key + ".IM Write Permission";
                if (Bound(permission) || group.GetValueOrDefault("IM Write Permission") is not IReadOnlyDictionary<string, object> slots) continue;
                foreach (var (keyName, enabled) in slots)
                {
                    if (enabled is not true || Bound(permission + "." + keyName)) continue;
                    if (!keyName.StartsWith("IM", StringComparison.Ordinal) || !int.TryParse(keyName.AsSpan(2), out var slot) || slot is < 0 or >= 32)
                        throw new FlowConfigurationError(op, $"并行目标 {i} 的图像寄存器编号无效：{keyName}");
                    if (!writers.TryAdd(slot, i) && writers[slot] != i)
                        throw new FlowConfigurationError(op, $"并行目标 {writers[slot]} 和 {i} 同时申请写入 IM{slot}");
                }
            }

            void CheckCall(string name)
            {
                if (!byName.TryGetValue(name ?? "", out var child)) throw new FlowConfigurationError(op, $"子程序不存在：{name}");
                if (path.Contains(child))
                    throw new FlowConfigurationError(op, "子程序循环调用：" + string.Join(" → ", path.Select(p => p.Name).Append(name)));
                if (path.Count >= 128) throw new FlowConfigurationError(op, "子程序调用超过 128 层");
                Visit(child);
            }
        }
    }
}

public partial class MainViewModel
{
    private Operation preflightError;

    private void ClearPreflightError()
    {
        if (preflightError != null) preflightError.PreflightMessage = "";
        preflightError = null;
    }

    private bool CheckBeforeRun(Operation through = null, List<Operation> enabledEntry = null)
    {
        ClearPreflightError();
        if (SelectedProgram == null) return false;
        try
        {
            var plan = UseNativeKernel ? null : new ProductionArchivePlan();
            var scope = new OpContext
            {
                ProjectDir = string.IsNullOrEmpty(ProjectPath) ? AppContext.BaseDirectory : System.IO.Path.GetDirectoryName(ProjectPath)!,
                WriteRoot = WriteRoot
            };
            ExecutionEngine.CheckFlow(SelectedProgram, Programs, ReadRecipes().Select(r => r.Name), through, enabledEntry,
                p => plan?.CheckStatic(scope, p));
            DeviceRuntime.ArchivePlan = plan;
            return true;
        }
        catch (FlowConfigurationError error)
        {
            var op = error.Operation;
            SelectedProgram = Programs.First(p => p.Operations.Contains(op));
            foreach (var ancestor in Operations.Where(item => item.Folded && item.Index < op.Index && item.BlockEnd >= op.Index))
                ancestor.Folded = false;
            LayoutBlocks();
            SelectedOperation = op;
            op.PreflightMessage = error.Message;
            preflightError = op;
            Status = $"运行前检查：{SelectedProgram.Name} · 第 {op.RowNumber} 行 · {op.Name}：{error.Message}";
            Log(Status, true);
            return false;
        }
    }
}

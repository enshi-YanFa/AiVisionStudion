using System.Diagnostics;
using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;
using AiVisionStudio.Models;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public partial class MainViewModel
{
    internal Task ModelWarmup { get; private set; } = Task.CompletedTask;

    // Only walk fixed program targets. Never evaluate user scripts, take a frame,
    // open a device or publish outputs while opening the project.
    private IEnumerable<(ProgramModel Program, Operation Op, OpContext Scope)> StaticRunPaths(bool includeNative = false)
    {
        if (SelectedProgram == null || (UseNativeKernel && !includeNative)) yield break;
        var byName = Programs.ToDictionary(p => p.Name, StringComparer.Ordinal);
        var visited = new HashSet<(ProgramModel, OpContext)>();
        var stack = new HashSet<ProgramModel>();
        var root = _engine.Context;
        root.ProjectDir = string.IsNullOrEmpty(ProjectPath) ? AppContext.BaseDirectory : Path.GetDirectoryName(ProjectPath)!;
        foreach (var item in Visit(SelectedProgram, root)) yield return item;

        IEnumerable<(ProgramModel, Operation, OpContext)> Visit(ProgramModel program, OpContext scope)
        {
            if (stack.Count >= 128 || stack.Contains(program) || !visited.Add((program, scope))) yield break;
            stack.Add(program);
            int disabled = 0;
            foreach (var op in program.Operations)
            {
                if (op.Driver is "If" or "Loop" && (!op.Enabled || disabled > 0)) disabled++;
                if (disabled > 0)
                {
                    if (op.Driver is "End If" or "End Loop") disabled--;
                    continue;
                }
                if (!op.Enabled) continue;
                yield return (program, op, scope);
                if (op.Driver is not ("Call" or "Parallel Call")) continue;
                var p = ParamBag.FromYaml(op.ParametersRaw as YamlNode);
                bool dynamic = p.Bindings.Count != 0 || p.Globals.Count != 0;
                if (dynamic) continue;
                bool parallel = op.Driver == "Parallel Call";
                int count = parallel ? Math.Clamp(p.Int("Target Count", 2), 0, ParallelCallSettings.MaxTargets) : 1;
                for (int i = 1; i <= count; i++)
                {
                    var name = parallel ? Convert.ToString(p.Group("Target" + i)?.GetValueOrDefault("Program")) : p.Str("Target");
                    if (name == null || !byName.TryGetValue(name, out var child)) continue;
                    var next = scope;
                    if (parallel)
                    {
                        next = new OpContext { ProjectDir = root.ProjectDir };
                        next.UseParallelModelScope(scope, op.Uuid, i);
                    }
                    foreach (var item in Visit(child, next)) yield return item;
                }
            }
            stack.Remove(program);
        }
    }

    private Task PrepareModels()
    {
        var tasks = new List<Task>();
        try
        {
            var paths = StaticRunPaths().ToArray();
            foreach (var (_, op, scope) in paths.Where(x => x.Op.Driver == "HALCON DL Inference"))
            {
                var p = ParamBag.FromYaml(op.ParametersRaw as YamlNode);
                if (new[] { "Model File", "Preprocess File", "Inference Device", "Precision" }
                    .Any(k => p.Bindings.ContainsKey(k) || p.Globals.ContainsKey(k))) continue;
                var key = HalconDlOp.WarmupKey(scope, p);
                tasks.Add(HalconModelSession.For(scope, op.Uuid).WarmAsync(key));
            }
            if (tasks.Count > 0 && paths.Any(x => x.Op.Driver == "Production Archive"))
                tasks.Add(ArchiveRenderThread.Warmup);
        }
        catch (Exception error) { tasks.Add(Task.FromException(error)); }
        return Task.WhenAll(tasks);
    }

    private void StartProjectWarmup()
    {
        var clock = Stopwatch.StartNew();
        var work = ModelWarmup = PrepareModels();
        if (work.IsCompletedSuccessfully) return;
        Status = "正在后台加载并预热 HALCON 模型…";
        Log(Status);
        _ = ReportAsync();

        async Task ReportAsync()
        {
            string message;
            try
            {
                await work.ConfigureAwait(false);
                message = $"模型预热完成 · {clock.Elapsed.TotalSeconds:F1} 秒";
            }
            catch (OperationCanceledException) { return; }
            catch (Exception error) { message = "模型预热失败：" + error.Message; }
            await OnUiAsync(() =>
            {
                if (_disposed || _disposeRequested || ModelWarmup != work) return;
                Log(message, work.IsFaulted);
                if (CanEdit) Status = message;
            });
        }
    }

    // Inventory shared folders once before accepting a PLC trigger. Merely opening
    // a project never scans or cleans a production archive.
    private async Task PrepareSharedArchivesAsync(CancellationToken token)
    {
        var directories = new HashSet<(string Directory, bool Direct)>();
        foreach (var (_, op, _) in StaticRunPaths().Where(x => x.Op.Driver == "Production Archive"))
        {
            var p = ParamBag.FromYaml(op.ParametersRaw as YamlNode);
            if (p.Str("Retention Mode") != "Capacity" || !p.Bool("Use Shared Capacity") ||
                new[] { "Directory", "Direct Directory", "Retention Mode", "Use Shared Capacity" }
                    .Any(k => p.Bindings.ContainsKey(k) || p.Globals.ContainsKey(k))) continue;
            directories.Add((ProductionArchiveOp.ResolveDirectory(_engine.Context, p), p.Bool("Direct Directory")));
        }
        if (directories.Count == 0) return;
        var limit = ProductionArchive.CapacityBytes(StudioSettings.Current.SharedArchiveCapacityGiB);
        Status = "正在统计存图容量并清理超限旧图，尚未接收检测触发";
        await Task.Run(() =>
        {
            foreach (var (directory, direct) in directories)
                ProductionArchive.PrepareCapacity(directory, direct, token, limit);
        }, token);
    }

    private async Task AwaitModelsAsync(CancellationToken token)
    {
        var work = PrepareModels();
        if (!work.IsCompleted) Status = "正在等待模型预热完成，尚未接收检测触发";
        await work.WaitAsync(token);
    }
}

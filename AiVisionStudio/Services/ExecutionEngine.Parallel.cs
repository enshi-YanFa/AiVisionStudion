using System.Diagnostics;
using System.Runtime.ExceptionServices;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;
using OpenCvSharp;
using YamlDotNet.RepresentationModel;

namespace AiVisionStudio.Services;

public partial class ExecutionEngine
{
    // Only the owning engine changes this collection, between joined batches.
    // Child engines are frame-local, so each slot owns the workers for nested calls.
    private sealed class WorkerScope
    {
        private readonly Dictionary<string, List<BranchWorker>> groups = new();

        public List<BranchWorker> Prepare(string callId, int count)
        {
            if (!groups.TryGetValue(callId, out var workers))
                groups.Add(callId, workers = []);
            // A single target runs inline and needs no dedicated thread.
            if (count == 1 && workers.Count > 1)
            {
                foreach (var worker in workers) worker.Dispose();
                workers.Clear();
            }
            while (workers.Count > count)
            {
                workers[^1].Dispose();
                workers.RemoveAt(workers.Count - 1);
            }
            while (workers.Count < count) workers.Add(new BranchWorker());
            return workers;
        }

        public void Clear()
        {
            foreach (var group in groups.Values)
                foreach (var worker in group) worker.Dispose();
            groups.Clear();
        }
    }

    private WorkerScope _workerScope;

    // Thread-local by design: a task queued by a branch must not inherit its
    // dedicated worker status, especially when starting multiple cameras.
    [ThreadStatic] private static bool _onBranchWorker;
    internal static bool OnBranchWorker => _onBranchWorker;

    internal void ReleaseIdleWorkers()
    {
        lock (_lifecycleGate)
        {
            RequireIdle();
            _workerScope?.Clear();
        }
    }

    // A slot executes one synchronous camera/algorithm pipeline per frame. Reuse
    // its thread across frames without reserving workers for unconfigured slots.
    private sealed class BranchWorker : TaskScheduler, IDisposable
    {
        public WorkerScope Children { get; } = new();
        private readonly object gate = new();
        private Thread thread;
        private Task pending;
        private bool disposed;

        protected override void QueueTask(Task task)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (pending != null) throw new InvalidOperationException("并行支路仍在等待执行");
                if (thread == null)
                {
                    var worker = new Thread(Loop) { IsBackground = true, Name = "Vision branch" };
                    // Each Task carries the caller's own execution context.
                    worker.UnsafeStart();
                    thread = worker;
                }
                pending = task;
                Monitor.Pulse(gate);
            }
        }

        private void Loop()
        {
            _onBranchWorker = true; // This thread belongs exclusively to this branch until it exits.
            while (true)
            {
                Task task;
                lock (gate)
                {
                    if (pending == null && !disposed) Monitor.Wait(gate, TimeSpan.FromSeconds(30));
                    if (pending == null)
                    {
                        thread = null;
                        return;
                    }
                    task = pending;
                    pending = null;
                }
                TryExecuteTask(task);
                task = null;
            }
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
        protected override IEnumerable<Task> GetScheduledTasks()
        {
            lock (gate) return pending == null ? [] : [pending];
        }

        public void Dispose()
        {
            Thread exiting;
            lock (gate)
            {
                disposed = true;
                exiting = thread;
                Monitor.Pulse(gate);
            }
            // Dispose only after the batch has joined. Never hold gate while
            // waiting for the worker to wake up and observe disposal.
            exiting?.Join();
            Children.Clear();
        }
    }

    private sealed record ParallelTarget(string Name, List<Operation> Program, HashSet<int> Reads, HashSet<int> Writes, bool Overlays);
    private sealed record ParallelBranch(ExecutionEngine Engine,List<Operation> Program,HashSet<int> Writes,bool Overlays,BranchLogBuffer Logs,Dictionary<string,Operation> Originals,ExecutionValueSnapshot Inputs,string CursorPrefix)
    {
        public Stopwatch Watch { get; }=new();
        public Operation[] Executed { get; set; }=[];
        public VarPool Output { get; set; }
        public ExecutionValueSnapshot OutputSnapshot { get; set; }
        public HashSet<Mat> OutputImages { get; set; }
    }
    private sealed class BranchLogBuffer
    {
        private readonly Queue<(string Text,bool Error)> entries=new();
        private int characters;
        public long Dropped { get; private set; }
        public IEnumerable<(string Text,bool Error)> Entries=>entries;
        public void Add(string text,bool error)
        {
            text??="";if(text.Length>16_384)text=text[..16_360]+" …（日志已截断）";
            while(entries.Count>=4096||characters+text.Length>2_097_152)
            {characters-=entries.Dequeue().Text.Length;Dropped++;}
            entries.Enqueue((text,error));characters+=text.Length;
        }
    }
    private sealed class ParallelOverlayState : IDisposable
    {
        public List<Box3> Boxes { get; }=[];
        public List<string> Labels { get; }=[];
        public void Dispose(){Boxes.Clear();Labels.Clear();}
    }
    private static ExecutionOutputImages OutputImages(OpContext context)=>context.OutputImageOwner;

    // Avoid serializing every operator to YAML and parsing it again between the
    // PLC read and the two camera commands. Preserve aliases within each copy.
    private static YamlNode CopyParameters(YamlNode source)
    {
        if (source == null) return null;
        var copies = new Dictionary<YamlNode, YamlNode>(ReferenceEqualityComparer.Instance);
        return Copy(source);

        YamlNode Copy(YamlNode node)
        {
            if (copies.TryGetValue(node, out var existing)) return existing;
            YamlNode result = node switch
            {
                YamlScalarNode s => new YamlScalarNode(s.Value) { Style = s.Style },
                YamlSequenceNode seq => new YamlSequenceNode { Style = seq.Style },
                YamlMappingNode map => new YamlMappingNode { Style = map.Style },
                _ => ProjectFile.Clone(node)
            };
            copies.Add(node, result);
            result.Tag = node.Tag;
            result.Anchor = node.Anchor;
            if (node is YamlSequenceNode sequence)
                foreach (var child in sequence.Children) ((YamlSequenceNode)result).Add(Copy(child));
            if (node is YamlMappingNode mapping)
                foreach (var (key, value) in mapping.Children) ((YamlMappingNode)result).Add(Copy(key), Copy(value));
            return result;
        }
    }

    private bool RunParallel(ParamBag p,Action<string,bool> log,string traceParent=null)
    {
        int count = ParallelCallSettings.ReadCount(p.Raw("Target Count"));
        if(_parallelDepth+_frames.Count>=128)throw new InvalidOperationException("子程序调用超过 128 层");
        var initialGlobals=Context.Globals;string callId=Context.OperationUuid;
        var queues = Context.DeviceRuntime?.FrameQueues;
        bool independent = _parallelDepth == 0 && queues?.IndependentCall is { } selected && selected == callId;
        var previews = independent ? new QueuePreview[count] : null;
        if(_callOutputs.Remove(callId,out var previous))foreach(var entry in previous)
            if(_outputVersions.TryGetValue(entry.Key,out var version)&&version==entry.Value)
            {Context.OpOutputs.Remove(entry.Key);_outputVersions.Remove(entry.Key);}
        var targets = new ParallelTarget[count];
        var branches = new ParallelBranch[count];
        var owners = new Dictionary<int,int>();
        var transferredImages=new HashSet<Mat>(ReferenceEqualityComparer.Instance);
        bool completed = false;
        try
        {
            for(int i=1;i<=count;i++)
            {
                Context.CancellationToken.ThrowIfCancellationRequested();
                var target=p.Group("Target"+i)??throw new ArgumentException("并行目标配置不存在：Target"+i);
                var name=Convert.ToString(target.GetValueOrDefault("Program"));
                if(name==null||!_programs.TryGetValue(name,out var targetProgram))throw new InvalidOperationException($"并行目标 {i} 未选择有效的子程序：{name}");
                HashSet<int> Permission(string key)
                    => (target.GetValueOrDefault(key) as IReadOnlyDictionary<string,object>??new Dictionary<string,object>())
                        .Where(kv=>kv.Value is true).Select(kv=>kv.Key.StartsWith("IM")&&int.TryParse(kv.Key[2..],out var slot)&&slot>=0&&slot<32?slot:throw new ArgumentException("并行 IM 权限编号无效")).ToHashSet();
                var reads=Permission("IM Read Permission");var writes=Permission("IM Write Permission");
                foreach(var slot in writes)
                {
                    if(!owners.TryAdd(slot,i))throw new InvalidOperationException($"并行目标 Target{owners[slot]} 和 Target{i} 同时请求 IM{slot} 写权限");
                    Context.Images.CheckWrite?.Invoke(slot);Context.Clouds.CheckWrite?.Invoke(slot);
                }
                targets[i-1] = new(name, targetProgram, reads, writes, target.GetValueOrDefault("Show Overlays") is not false);
            }

            if (independent)
            {
                // 延迟工位在新一轮首次触发前应显示空图，避免上次停机画面与本次首帧混看。
                var slots = owners.Keys.ToArray();
                QueuePreviewReady?.Invoke(() =>
                {
                    foreach (int slot in slots) Context.ClearCaptureSlot(slot);
                    OutputImages(Context).PurgeOwner(callId);
                }, slots);
            }
            var workers = (_workerScope ??= new WorkerScope()).Prepare(callId, count);
            int active = 0, peak = 0;
            var progressGate = new object();
            // Release all targets once their private inputs are ready. There is no
            // further rendezvous between capture and the rest of the program.
            int preparing = count;
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void RunTarget(int index)
            {
                int i = index + 1;
                var (name, targetProgram, reads, writes, overlays) = targets[index];
                var engine=new ExecutionEngine{MaxOperations=Math.Max(1,MaxOperations-_executed),_preserveOutputsOnStart=true,_parallelDepth=_parallelDepth+_frames.Count};
                engine._workerScope = workers[index].Children;
                engine.Trace=Trace;engine._traceScope=(traceParent??_traceScope)+"/target"+i;
                var originals=new Dictionary<string,Operation>();
                // A leaf target can only execute its own operations. A Call may resolve its
                // target from live inputs, so retain every program for branches that can call.
                bool canCallProgram = targetProgram.Any(op => op.Driver is "Call" or "Parallel Call");
                foreach(var entry in _programs)
                {
                    if (!canCallProgram && entry.Key != name)
                        continue;
                    engine._programs[entry.Key]=entry.Value.Select(op=>{
                        originals[op.Uuid]=op;
                        return new Operation{Uuid=op.Uuid,Name=op.Name,Driver=op.Driver,Version=op.Version,Enabled=op.Enabled,ParametersRaw=CopyParameters(op.ParametersRaw as YamlNode),Index=op.Index};
                    }).ToList();
                }
                var snapshot=new ExecutionValueSnapshot(Context.CancellationToken);
                var prefix="@parallel:"+callId+"/Target"+i+"/";
                var branch=new ParallelBranch(engine,engine._programs[name],writes,overlays,new(),originals,snapshot,prefix);
                // Register before allocating native data so failed setup is cleaned up.
                branches[index] = branch;
                var child=engine.Context;
                child.UseParallelModelScope(Context, callId, i);
                child.ProjectDir=Context.ProjectDir;child.WriteRoot=Context.WriteRoot;child.RecipePath=Context.RecipePath;
                foreach(var recipe in Context.Recipes)child.Recipes[recipe.Key]=recipe.Value;
                child.Devices=Context.Devices.Select(device=>device.Copy()).ToArray();
                // Physical connections are shared and synchronized by DeviceRuntime;
                // all configuration and algorithm data remain private.
                child.DeviceRuntime=Context.DeviceRuntime;
                child.Inspection=Context.Inspection;
                child.Shot = Context.Shot;
                child.FrameStartedAt = Context.FrameStartedAt;
                child.Globals=snapshot.Pool(initialGlobals);
                foreach(var slot in reads)
                {
                    if(Context.InputSourceLabels.TryGetValue(slot,out var sourceLabel))child.InputSourceLabels[slot]=sourceLabel;
                    if(Context.Images.Get(slot) is {} image)
                    {
                        child.Images.Set(slot,snapshot.Copy(image));
                        if(Context.Images.GetDepthGeometry(slot) is {} geometry)child.Images.SetDepthGeometry(slot,snapshot.Copy(geometry));
                    }
                    if(Context.Clouds.Get(slot) is {} cloud)
                    {
                        child.Clouds.Set(slot,snapshot.Copy(cloud));
                        if(Context.Clouds.GetPointSets(slot) is {} sets)child.Clouds.SetPointSets(slot,(IReadOnlyList<PointSet3D>)snapshot.CopyValue(sets));
                    }
                    if(Context.Profiles.TryGetValue(slot,out var profile))child.Profiles[slot]=snapshot.Copy(profile);
                }
                var entryIds=branch.Program.Select(op=>op.Uuid).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach(var kv in Context.OpOutputs)if(!entryIds.Contains(kv.Key))child.OpOutputs[kv.Key]=snapshot.Pool(kv.Value);
                engine._outputVersion=_outputVersion;
                foreach(var item in _outputVersions)if(child.OpOutputs.ContainsKey(item.Key))engine._outputVersions[item.Key]=item.Value;
                foreach(var item in _callOutputs)engine._callOutputs[item.Key]=new(item.Value,StringComparer.OrdinalIgnoreCase);
                foreach(var item in _previousInvocations)engine._previousInvocations[item.Key]=new(item.Value,StringComparer.OrdinalIgnoreCase);
                foreach(var kv in Context.InputFiles)
                    if(kv.Key.StartsWith(prefix,StringComparison.Ordinal))child.InputFiles[kv.Key[prefix.Length..]]=kv.Value;
                child.Images.CheckWrite=slot=>CheckWrite(slot,writes);
                child.Clouds.CheckWrite=slot=>CheckWrite(slot,writes);
                Context.CancellationToken.ThrowIfCancellationRequested();
                if (Interlocked.Decrement(ref preparing) == 0) start.TrySetResult(true);
                if (!start.Task.GetAwaiter().GetResult()) return;
                Context.CancellationToken.ThrowIfCancellationRequested();
                if (independent)
                {
                    RunQueueBranch(branch, queues, previews, index, log);
                    return;
                }
                lock (progressGate) peak = Math.Max(peak, ++active);
                branch.Watch.Start();
                try{engine.Run(branch.Program,branch.Logs.Add,Context.CancellationToken);}
                finally
                {
                    branch.Watch.Stop();
                    lock (progressGate) active--;
                }
                Context.CancellationToken.ThrowIfCancellationRequested();
                branch.Executed=branch.Engine._programs.Values.SelectMany(v=>v).Where(op=>op.State is OpState.Ok or OpState.Fail).ToArray();
                ReleaseBranchInputs(branch, initialGlobals);

                // Each worker owns its branch. Copy large result images here so the
                // ordered parent commit doesn't serialize every branch's Mat.Clone().
                bool ok = engine.LastFailCount == 0 && engine.IsCompleted;
                branch.Output = BuildProgramOutputs(branch.Program, child, ok, out var outputSnapshot);
                branch.OutputSnapshot = outputSnapshot;
                branch.Output.Set("Time", branch.Watch.Elapsed.TotalMilliseconds);
                branch.Output.Set("_driver", "Parallel Call");
                branch.Output.Set("Message", ok ? "" : "子程序执行失败");
            }

            void Work(int index)
            {
                try { RunTarget(index); }
                catch (Exception error)
                {
                    start.TrySetResult(false);
                    if (independent && !Context.CancellationToken.IsCancellationRequested)
                        queues.Fail($"分支 {index + 1}：{error.Message}");
                    throw;
                }
            }
            if (count == 1 && !independent) Work(0);
            else
            {
                // Camera SDKs and inference operators can block synchronously. Give
                // each target a worker independent of thread-pool availability.
                var tasks = new List<Task>(count);
                try
                {
                    for (int index = 0; index < count; index++)
                    {
                        Context.CancellationToken.ThrowIfCancellationRequested();
                        int target = index;
                        // Nested calls have their own scope so a parent never queues
                        // work to the same thread on which it is waiting.
                        tasks.Add(Task.Factory.StartNew(() => Work(target), CancellationToken.None,
                            TaskCreationOptions.HideScheduler | TaskCreationOptions.DenyChildAttach, workers[index]));
                    }
                }
                finally
                {
                    // Even on a partial launch, join before disposing any branch.
                    if (tasks.Count < count) start.TrySetResult(false);
                    var all = Task.WhenAll(tasks);
                    try
                    {
                        if (independent && tasks.Count == count)
                            PublishQueuePreviews(callId, previews, all);
                    }
                    catch (Exception error)
                    {
                        queues.Fail("分支显示失败：" + error.Message);
                        throw;
                    }
                    finally { all.GetAwaiter().GetResult(); }
                }
            }
            Context.CancellationToken.ThrowIfCancellationRequested();
            long operations=branches.Sum(branch=>(long)branch.Engine._executed);
            if(_executed+operations>MaxOperations)throw new InvalidOperationException("并行调用超过操作次数限制；分支结果未提交");
            var recipeChanges=branches.Select(b=>b.Engine.Context.RecipePath).Where(path=>path!=Context.RecipePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if(recipeChanges.Length>1)throw new InvalidOperationException("并行子程序切换配方冲突");
            var changes=new Dictionary<string,object>(StringComparer.Ordinal);
            foreach(var branch in branches)foreach(var kv in branch.Engine.Context.Globals.All)
            {
                if(changes.TryGetValue(kv.Key,out var other)&&!ExecutionValueSnapshot.Equivalent(other,kv.Value))throw new InvalidOperationException("并行子程序写入冲突的全局变量："+kv.Key);
                changes[kv.Key]=kv.Value;
            }
            var producers=branches.SelectMany(branch=>branch.Executed.Select(op=>(branch,op))).GroupBy(x=>x.op.Uuid).ToArray();
            var ambiguous=producers.Where(group=>group.Count()>1).Select(group=>group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Context.CancellationToken.ThrowIfCancellationRequested();
            // All validation completed. Commit data before notifying UI subscribers.
            if (Context.Inspection == null || branches.All(b => b.Engine.LastFailCount == 0 && b.Engine.IsCompleted))
                foreach(var kv in changes)Context.Globals.Set(kv.Key,kv.Value);
            if(recipeChanges.Length==1)Context.RecipePath=recipeChanges[0];
            string callOverlayOwner="parallel:"+callId+"/";
            var overlayState=Context.GetOrCreateResource(callOverlayOwner,()=>new ParallelOverlayState());
            Context.Texts.RemoveAll(t=>t.Owner?.StartsWith(callOverlayOwner,StringComparison.Ordinal)==true);
            Context.NativeOverlays.RemoveAll(o=>o.Values.TryGetValue("_parallelOwner",out var owner)&&Convert.ToString(owner)?.StartsWith(callOverlayOwner,StringComparison.Ordinal)==true);
            Context.Boxes.RemoveAll(box=>overlayState.Boxes.Contains(box));
            foreach(var label in overlayState.Labels)Context.DrawTexts.Remove(label);
            overlayState.Dispose();
            var allSuccess=true;
            for(int i=0;i<branches.Length;i++)
            {
                var branch=branches[i];var child=branch.Engine.Context;
                foreach(var slot in branch.Writes)
                {
                    var image=child.Images.Get(slot);var geometry=child.Images.GetDepthGeometry(slot);
                    var cloud=child.Clouds.Get(slot);var sets=child.Clouds.GetPointSets(slot);
                    child.Profiles.TryGetValue(slot,out var profile);
                    Context.Images.Remove(slot);Context.Clouds.Remove(slot);Context.Profiles.Remove(slot);
                    if(child.InputSourceLabels.TryGetValue(slot,out var sourceLabel))Context.InputSourceLabels[slot]=sourceLabel;
                    else Context.InputSourceLabels.Remove(slot);
                    if(image!=null)
                    {
                        image=child.Images.Detach(slot);
                        try{Context.SetImage(slot,image);transferredImages.Add(image);}
                        catch{image.Dispose();throw;}
                        if(geometry!=null)Context.Images.SetDepthGeometry(slot,geometry);
                    }
                    if(cloud!=null){Context.Clouds.Set(slot,cloud);if(sets!=null)Context.Clouds.SetPointSets(slot,sets);}
                    if(profile!=null)Context.Profiles[slot]=profile;
                }
                foreach(var kv in child.InputFiles)Context.InputFiles[branch.CursorPrefix+kv.Key]=kv.Value;
                string overlayOwner="parallel:"+callId+"/Target"+(i+1)+"/";
                if(branch.Overlays)
                {
                    foreach(var text in child.Texts){text.Owner=overlayOwner+text.Owner;Context.Texts.Add(text);}
                    foreach(var overlay in child.NativeOverlays){overlay.Values["_parallelOwner"]=overlayOwner;Context.NativeOverlays.Add(overlay);}
                    Context.Boxes.AddRange(child.Boxes);Context.DrawTexts.AddRange(child.DrawTexts);
                    overlayState.Boxes.AddRange(child.Boxes);overlayState.Labels.AddRange(child.DrawTexts);
                }
                LastOkCount+=branch.Engine.LastOkCount;LastFailCount+=branch.Engine.LastFailCount;
                bool ok=branch.Engine.LastFailCount==0&&branch.Engine.IsCompleted;allSuccess&=ok;
                Context.Vars.Set("Target"+(i+1),branch.Output.All);
            }
            // Replace the entire batch so reducing the target count also releases
            // the previous frame's summaries for targets no longer scheduled.
            var summaryImages = new HashSet<Mat>(ReferenceEqualityComparer.Instance);
            foreach (var branch in branches) summaryImages.UnionWith(branch.OutputSnapshot.TakeImages());
            OutputImages(Context).Replace("parallel-summary:" + callId + "/all", summaryImages, Context.Images.All.Values);
            _executed+=(int)operations;
            foreach(var group in producers)
            {
                if(ambiguous.Contains(group.Key))Context.OpOutputs.Remove(group.Key);
                else{var item=group.Single();Context.OpOutputs[group.Key]=item.branch.Engine.Context.OpOutputs[group.Key];RecordOutput(group.Key);}
                var original=group.First().branch.Originals[group.Key];original.State=group.Any(x=>x.op.State==OpState.Fail)?OpState.Fail:OpState.Ok;
                original.ElapsedMs=group.Max(x=>x.op.ElapsedMs);original.ErrorMessage=string.Join("; ",group.Select(x=>x.op.ErrorMessage).Where(x=>!string.IsNullOrEmpty(x)).Distinct());
                original.RuntimeSummary = group.Count() == 1 ? group.First().op.RuntimeSummary : "";
                original.JudgmentFailed = group.Count() == 1 && group.First().op.JudgmentFailed;
                original.FailureReasons = group.Count() == 1 ? group.First().op.FailureReasons : [];
            }
            _callOutputs[callId]=producers.Where(g=>!ambiguous.Contains(g.Key)).ToDictionary(g=>g.Key,g=>_outputVersions[g.Key],StringComparer.OrdinalIgnoreCase);
            var retained=ExecutionValueSnapshot.FindImages(changes.Values.Concat(producers.Where(g=>!ambiguous.Contains(g.Key)).Select(g=>(object)Context.OpOutputs[g.Key])));
            transferredImages.UnionWith(retained);
            foreach(var branch in branches)
            {
                foreach(var slot in branch.Engine.Context.Images.All.Where(kv=>retained.Contains(kv.Value)).Select(kv=>kv.Key).ToArray())branch.Engine.Context.Images.Detach(slot);
                branch.Inputs.ReleaseImages(transferredImages);
                OutputImages(branch.Engine.Context).Release(transferredImages);
            }
            OutputImages(Context).Replace("parallel-values:"+callId,retained,Context.Images.All.Values);
            Context.OperationSummary = $"{count} 路 · 并发上限 {count} · 峰值 {peak}";
            Context.Vars.Set("Concurrency Limit", count);
            Context.Vars.Set("Peak Concurrency", peak);
            Context.Vars.Set("Result",allSuccess&&branches.All(b=>b.Output.Get("Result") is not false));
            Context.Vars.Set("Warning",ambiguous.Count>0||branches.Any(b=>b.Output.Get("Warning") is true));
            if(ambiguous.Count>0)Context.Vars.Set("Message","同一子程序由多个分支执行；请绑定 Parallel Call 的 TargetN 输出，公共算子 UUID 不提供歧义结果。");
            foreach(var group in producers)OperationCompleted?.Invoke(group.First().branch.Originals[group.Key]);
            for(int i=0;i<branches.Length;i++)
            {
                if(branches[i].Logs.Dropped>0)log($"Target{i+1}：省略 {branches[i].Logs.Dropped} 条较早日志（分支日志缓冲上限）",false);
                foreach(var entry in branches[i].Logs.Entries)log($"Target{i+1}：{entry.Text}",entry.Error);
            }
            completed = true;
            return allSuccess;
        }
        finally
        {
            List<Exception> failures = null;
            if (previews != null)
                foreach (var preview in previews)
                {
                    try { preview?.Dispose(); }
                    catch (Exception error) { (failures ??= []).Add(error); }
                }
            foreach (var branch in branches)
            {
                if (branch == null) continue;
                try { ReleaseBranch(branch, transferredImages); }
                catch (Exception error) { (failures ??= []).Add(error); }
            }
            if (failures != null)
            {
                var failure = new AggregateException("释放并行子程序资源失败", failures);
                if (completed) throw failure;
                // Preserve the original execution error or cancellation.
                System.Diagnostics.Trace.TraceWarning(failure.ToString());
            }
        }
    }

    private static void ReleaseBranch(ParallelBranch branch, HashSet<Mat> transferred)
    {
        var child = branch.Engine.Context;
        // Even a malformed operator output must not keep sibling resources or
        // the callback on the parent's cancellation source alive.
        using var cancellation = branch.Engine._cancellation;
        using var output = branch.OutputSnapshot;
        using var inputs = branch.Inputs;
        inputs.ReleaseImages(transferred);
        try
        {
            using var pool = child.Images;
            var remaining = CollectBranchImages(branch, out var error);
            remaining.ExceptWith(transferred);
            foreach (var image in remaining) image.Dispose();
            if (error != null) ExceptionDispatchInfo.Throw(error);
        }
        finally { child.DisposeResources(); }
    }

    private static HashSet<Mat> CollectBranchImages(ParallelBranch branch, out Exception error)
    {
        // Enumerate even partially invalid outputs once, retaining the images to
        // release before propagating the first error. The worker has finished.
        var child = branch.Engine.Context;
        Exception first = null;
        branch.OutputImages ??= ExecutionValueSnapshot.FindImages(
            child.OpOutputs.Values.Cast<object>().Append(child.Globals).Append(child.Vars),
            ex => first ??= ex);
        error = first;
        return branch.OutputImages;
    }

    private static void ReleaseBranchInputs(ParallelBranch branch, VarPool initialGlobals)
    {
        // Keep only the values needed for the ordered merge. In particular an IM
        // clone can also be referenced by an output or a changed global.
        var child = branch.Engine.Context;
        var produced = branch.Executed.Select(op => op.Uuid).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in child.OpOutputs.Keys.Where(key => !produced.Contains(key)).ToArray())
            child.OpOutputs.Remove(key);
        var changes = new VarPool(caseSensitive: true);
        foreach (var pair in child.Globals.All)
            if (!initialGlobals.TryGet(pair.Key, out var old) || !ExecutionValueSnapshot.Equivalent(old, pair.Value))
                changes.Set(pair.Key, pair.Value);
        child.Globals = changes;

        // Execution is over. Pool cleanup must also be able to detach read-only slots.
        child.Images.CheckWrite = null;
        child.Clouds.CheckWrite = null;
        foreach (int slot in child.Images.All.Keys.Where(slot => !branch.Writes.Contains(slot)).ToArray())
            child.Images.Detach(slot);
        foreach (int slot in child.Clouds.All.Select(pair => pair.Key).Where(slot => !branch.Writes.Contains(slot)).ToArray())
            child.Clouds.Remove(slot);
        foreach (int slot in child.Profiles.Keys.Where(slot => !branch.Writes.Contains(slot)).ToArray())
            child.Profiles.Remove(slot);
        branch.Inputs.ReleaseImages(CollectBranchImages(branch, out var error));
        if (error != null) ExceptionDispatchInfo.Throw(error);
        branch.Inputs.ReleaseImages(child.Images.All.Values);
        branch.Inputs.Dispose();
    }

    private static void CheckWrite(int slot,HashSet<int> writes)
    {if(!writes.Contains(slot))throw new InvalidOperationException($"并行子程序没有 IM{slot} 写权限");}

    private static VarPool BuildProgramOutputs(List<Operation> operations,OpContext context,bool successful,out ExecutionValueSnapshot snapshot)
    {
        snapshot=new ExecutionValueSnapshot(context.CancellationToken);var result=new VarPool(true);bool warning=false;
        try
        {
            for(int i=0;i<operations.Count;i++)if(context.OpOutputs.TryGetValue(operations[i].Uuid,out var output)&&operations[i].State is OpState.Ok or OpState.Fail)
            {
                var values=snapshot.Pool(output);values.Set("_driver",operations[i].Driver);result.Set(i+"-"+operations[i].Name,values.All);
                if(output.Get("Result") is false)successful=false;warning|=output.Get("Warning") is true;
            }
            result.Set("Result",successful);result.Set("Warning",warning);return result;
        }
        catch{snapshot.Dispose();throw;}
    }
    private static VarPool ProgramOutputs(List<Operation> operations,OpContext context,bool successful,string outputOwner=null)
    {
        var result=BuildProgramOutputs(operations,context,successful,out var snapshot);
        using(snapshot)OutputImages(context).Replace("program-summary:"+(outputOwner??context.OperationUuid),snapshot.TakeImages(),context.Images.All.Values);
        return result;
    }
}

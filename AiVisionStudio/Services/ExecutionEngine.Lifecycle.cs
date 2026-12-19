using AiVisionStudio.Models;

namespace AiVisionStudio.Services;

public partial class ExecutionEngine
{
    private readonly object _lifecycleGate=new();
    private bool _executing;
    private bool _stopRequested;
    private long _outputVersion;
    private readonly Dictionary<string,long> _outputVersions=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,Dictionary<string,long>> _previousInvocations=new(StringComparer.Ordinal);
    private readonly Dictionary<string,Dictionary<string,long>> _callOutputs=new(StringComparer.OrdinalIgnoreCase);
    public bool IsRunning { get { lock(_lifecycleGate)return _executing; } }

    private void RequireIdle()
    { if(_executing)throw new InvalidOperationException("当前流程正在执行，请停止并等待执行结束后再修改或重新运行。"); }

    private static void ValidateProgramIdentities(IReadOnlyList<ProgramModel> programs)
    {
        var names=new HashSet<string>(StringComparer.Ordinal);
        var ids=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var program in programs)
        {
            if(string.IsNullOrWhiteSpace(program.Name)||!names.Add(program.Name))throw new ArgumentException("程序名称为空或重复："+program.Name);
            foreach(var op in program.Operations)
                if(op==null||string.IsNullOrWhiteSpace(op.Uuid)||!ids.Add(op.Uuid))throw new ArgumentException("算子 UUID 为空或重复："+op?.Uuid);
        }
    }

    private void ValidateEntryIdentities(List<Operation> operations)
    {
        var ids=new Dictionary<string,Operation>(StringComparer.OrdinalIgnoreCase);
        foreach(var op in _programs.Values.SelectMany(p=>p))
        {
            if(op==null||string.IsNullOrWhiteSpace(op.Uuid)||ids.ContainsKey(op.Uuid))throw new ArgumentException("算子 UUID 为空或重复："+op?.Uuid);
            ids.Add(op.Uuid,op);
        }
        var entry=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var op in operations)
        {
            if(op==null||string.IsNullOrWhiteSpace(op.Uuid)||!entry.Add(op.Uuid)||ids.TryGetValue(op.Uuid,out var other)&&!ReferenceEquals(op,other))throw new ArgumentException("运行入口的算子 UUID 为空或重复："+op?.Uuid);
        }
    }

    private int Execute(IEnumerable<Operation> operations,Action<string,bool> log,bool singleStep,int startIndex,CancellationToken token,Operation testTarget=null)
    {
        List<Operation> list;
        lock(_lifecycleGate)
        {
            RequireIdle();list=operations.ToList();ValidateEntryIdentities(list);
            if(testTarget!=null)InvalidateExecution();
            _executing=true;_stopRequested=false;
        }
        try
        {
            bool resuming = IsPaused && _entry != null && _entry.SequenceEqual(list);
            if (_parallelDepth == 0 && !resuming)
            {
                Context.Shot = null;
                // Keep one station timestamp across step/resume and parallel branches.
                long received = Context.DeviceRuntime.ShotReceivedAt;
                var now = DateTimeOffset.Now;
                Context.FrameStartedAt = received > 0 ? now - System.Diagnostics.Stopwatch.GetElapsedTime(received) : now;
            }
            if (_parallelDepth == 0 && Context.Shot == null && !singleStep && testTarget == null &&
                Context.Devices.FirstOrDefault(d => d.IsCaptureSignalSource && d.ReplyDeadlineMs > 0) is { } trigger)
            {
                trigger.Validate();
                long received = Context.DeviceRuntime.ShotReceivedAt;
                Context.Shot = new ShotTiming(received > 0 ? received : System.Diagnostics.Stopwatch.GetTimestamp(),
                    trigger.InspectionDeadlineMs, trigger.ReplyDeadlineMs);
            }
            return ExecuteCore(list,log,singleStep,startIndex,token,testTarget);
        }
        finally
        {
            if (!IsPaused) Context.Shot = null;
            lock (_lifecycleGate)
            {
                _executing = false;
                if (_parallelDepth == 0 && (_stopRequested || token.IsCancellationRequested || Context.CancellationToken.IsCancellationRequested))
                    _workerScope?.Clear();
            }
        }
    }

    private void RecordOutput(string uuid)
    {
        long version=++_outputVersion;_outputVersions[uuid]=version;
        foreach(var frame in _frames)frame.PublishedOutputs[uuid]=version;
    }

    private void BeginInvocation(string name,List<Operation> program)
    {
        // Only remove descendants still belonging to the last invocation. A later,
        // independent call may already have replaced the same descendant output.
        if(_previousInvocations.Remove(name,out var previous))
            foreach(var entry in previous)
                if(_outputVersions.TryGetValue(entry.Key,out long version)&&version==entry.Value)
                {Context.OpOutputs.Remove(entry.Key);_outputVersions.Remove(entry.Key);}
        foreach(var op in program)
        {
            Context.OpOutputs.Remove(op.Uuid);_outputVersions.Remove(op.Uuid);
            op.State=op.Enabled?OpState.None:OpState.Disabled;op.ElapsedMs=0;op.ErrorMessage=null;
        }
    }

    private void ClearSkipped(Frame frame, int start, int end)
    {
        for (int i = start; i < Math.Min(end, frame.Operations.Count); i++)
        {
            var op = frame.Operations[i];
            Context.OpOutputs.Remove(op.Uuid); _outputVersions.Remove(op.Uuid);
            op.State = op.Enabled ? OpState.None : OpState.Disabled; op.ElapsedMs = 0; op.ErrorMessage = null;
            if (op.Driver is "Call" or "Parallel Call")
            {
                if (_callOutputs.Remove(op.Uuid, out var prior))
                    foreach (var entry in prior)
                        if (_outputVersions.TryGetValue(entry.Key, out long version) && version == entry.Value)
                        { Context.OpOutputs.Remove(entry.Key); _outputVersions.Remove(entry.Key); }
            }
        }
    }
}

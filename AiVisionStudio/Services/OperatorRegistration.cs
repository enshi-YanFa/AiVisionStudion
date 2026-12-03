using System.Collections.Concurrent;
using AiVisionStudio.Algorithm;

namespace AiVisionStudio.Services;

public static partial class OperatorRegistry
{
    private static readonly ConcurrentDictionary<string,Registration> _ops=new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Registers an immutable, stateless implementation shared by all executions.
    /// Mutable/native implementations must use RegisterFactory instead.</summary>
    public static void Register(IOperator op)
    {
        ArgumentNullException.ThrowIfNull(op);ArgumentException.ThrowIfNullOrWhiteSpace(op.Driver);
        _ops[op.Driver]=new(op.Driver,op,null);
    }

    /// <summary>Creates one owned instance per execution context and operation UUID.
    /// The factory must return a fresh instance; Reset and branch cleanup dispose it.</summary>
    public static void RegisterFactory(string driver,Func<IOperator> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(driver);ArgumentNullException.ThrowIfNull(factory);
        _ops[driver]=new(driver,null,factory);
    }

    /// <summary>Looks up a driver without creating a native instance. Factory handles
    /// resolve their instance only when executed in a context with an operation UUID.</summary>
    public static IOperator Get(string driver)=>driver!=null&&_ops.TryGetValue(driver,out var registration)?registration.Handle:null;
    public static int Count=>_ops.Count;
    public static IEnumerable<string> Drivers=>_ops.Keys.ToArray();

    internal static IOperator Resolve(string driver,OpContext context,string operationUuid)
    {
        if(driver==null||!_ops.TryGetValue(driver,out var registration))return null;
        if(registration.Shared!=null)return registration.Shared;
        if(string.IsNullOrWhiteSpace(operationUuid))throw new InvalidOperationException("有状态算子需要独立的算子 UUID，请通过流程引擎执行："+driver);
        return context.GetOrCreateResource("operator-instances",()=>new OwnedInstances()).Resolve(operationUuid,registration);
    }

    private sealed class Registration
    {
        public string Driver { get; }
        public IOperator Shared { get; }
        public IOperator Handle { get; }
        private readonly Func<IOperator> factory;
        private readonly HashSet<IOperator> live=new(ReferenceEqualityComparer.Instance);
        public Registration(string driver,IOperator shared,Func<IOperator> factory)
        {Driver=driver;Shared=shared;this.factory=factory;Handle=shared??new FactoryHandle(this);}
        public IOperator Create()
        {
            var instance=factory()??throw new InvalidOperationException("算子工厂返回空实例："+Driver);
            lock(live)
            {
                // Do not dispose an incorrectly reused instance: another flow owns it.
                if(!live.Add(instance))throw new InvalidOperationException("算子工厂重复返回同一实例，无法隔离并行流程："+Driver);
            }
            if(!string.Equals(instance.Driver,Driver,StringComparison.OrdinalIgnoreCase))
            {Release(instance);throw new InvalidOperationException("算子工厂返回了不同的 Driver："+Driver);}
            return instance;
        }
        public void Release(IOperator instance)
        {lock(live)live.Remove(instance);if(instance is IDisposable disposable)disposable.Dispose();}
        private sealed class FactoryHandle(Registration registration):IOperator
        {
            public string Driver=>registration.Driver;
            public bool Run(OpContext context,ParamBag parameters)=>Resolve(Driver,context,context.OperationUuid).Run(context,parameters);
        }
    }

    private sealed class OwnedInstances : IDisposable
    {
        private readonly Dictionary<string,(Registration Registration,IOperator Instance)> instances=new(StringComparer.OrdinalIgnoreCase);
        public IOperator Resolve(string operationUuid,Registration registration)
        {
            if(instances.TryGetValue(operationUuid,out var current))
            {
                if(ReferenceEquals(current.Registration,registration))return current.Instance;
                // A bad replacement factory must not destroy the working instance.
                var replacement=registration.Create();
                instances.Remove(operationUuid);
                try{current.Registration.Release(current.Instance);}
                catch{registration.Release(replacement);throw;}
                instances.Add(operationUuid,(registration,replacement));return replacement;
            }
            var instance=registration.Create();instances.Add(operationUuid,(registration,instance));return instance;
        }
        public void Dispose()
        {
            List<Exception> failures=null;
            foreach(var current in instances.Values)
                try{current.Registration.Release(current.Instance);}catch(Exception error){(failures??=[]).Add(error);}
            instances.Clear();if(failures!=null)throw new AggregateException("释放有状态算子失败",failures);
        }
    }
}

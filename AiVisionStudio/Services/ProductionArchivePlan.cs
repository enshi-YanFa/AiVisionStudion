using System.IO;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Algorithm.Impl;

namespace AiVisionStudio.Services;

public sealed partial class DeviceRuntime
{
    // 同一次运行的主程序与并行分支共用。重新启动时允许更改保留设置。
    internal ProductionArchivePlan ArchivePlan { get; set; }
}

/// <summary>在首次盘点、清理和采集之前检查固定路径。运行时再校验绑定值。</summary>
internal sealed class ProductionArchivePlan
{
    private readonly Dictionary<string, Retention> _folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Retention> _direct = new(StringComparer.OrdinalIgnoreCase);

    internal readonly record struct Retention(string Mode, bool Shared, long Bytes, int Days)
    {
        internal static Retention Read(ParamBag p)
        {
            string mode = p.Str("Retention Mode", "Time");
            if (mode == "Time")
            {
                int days = p.Int("Retention Days", 10);
                if (days < 1) throw new ArgumentException("归档保留天数须大于 0");
                return new(mode, false, 0, days);
            }
            if (mode != "Capacity") throw new ArgumentException("请选择按时间或按容量保留存图");
            bool shared = p.Bool("Use Shared Capacity");
            double gib = shared ? StudioSettings.Current.SharedArchiveCapacityGiB
                : p.Dbl("Max Size GB", p.Has("Max Size GB") ? double.NaN : 10);
            return new(mode, shared, ProductionArchive.CapacityBytes(gib), 0);
        }

        public override string ToString() => Mode == "Time" ? $"按时间保留 {Days} 天" :
            $"{(Shared ? "共用" : "独立")}容量 {Bytes / (double)(1L << 30):G} GiB";
    }

    internal void CheckStatic(OpContext scope, ParamBag p)
    {
        bool Bound(string key) => p.Bindings.ContainsKey(key) || p.Globals.ContainsKey(key);
        if (Bound("Directory") || Bound("Direct Directory") || Bound("Retention Mode")) return;
        if (p.Str("Retention Mode", "Time") == "Capacity"
            ? Bound("Use Shared Capacity") || !p.Bool("Use Shared Capacity") && Bound("Max Size GB")
            : Bound("Retention Days")) return;
        Register(ProductionArchiveOp.ResolveDirectory(scope, p), p.Bool("Direct Directory"), Retention.Read(p));
    }

    internal void Register(string directory, bool direct, Retention retention)
    {
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var map = direct ? _direct : _folders;
        lock (map)
        {
            if (!map.TryAdd(key, retention) && map[key] != retention)
                throw new ArgumentException($"存图目录“{key}”的保留策略冲突（{map[key]}、{retention}）。请统一保留方式和上限，或使用不同目录。");
        }
    }

    // 仅在启动阶段枚举，此时运行分支尚未开始。
    internal IEnumerable<(string Directory, bool Direct, long Limit)> SharedDirectories()
    {
        foreach (var (key, policy) in _folders)
            if (policy.Shared) yield return (key, false, policy.Bytes);
        foreach (var (key, policy) in _direct)
            if (policy.Shared) yield return (key, true, policy.Bytes);
    }
}

namespace AiVisionStudio.Models;

internal static class ParallelCallSettings
{
    internal const int MaxTargets = 128;
    internal const string LegacyConcurrency = "Max Concurrency";

    internal static int ReadCount(object value) => value == null ? 2 :
        int.TryParse(value.ToString(), out int n) && n is >= 1 and <= MaxTargets ? n :
        throw new ArgumentException($"并行目标数量必须是 1 到 {MaxTargets} 之间的整数");

    internal static int WorkerCount(int count)
    {
        // Keep existing small camera groups eligible to start together.
        if (count <= 8) return count;
        return Math.Min(count, Math.Clamp(Environment.ProcessorCount, 2, 16));
    }

    internal static bool IsTarget(string name) =>
        name.StartsWith("Target", StringComparison.Ordinal) &&
        int.TryParse(name.AsSpan(6), System.Globalization.NumberStyles.None, null, out int n) &&
        n is >= 1 and <= MaxTargets;
}

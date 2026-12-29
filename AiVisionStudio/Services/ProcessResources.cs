using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AiVisionStudio.Services;

// Called on demand by the monitoring worker, never on the camera or UI thread.
internal sealed record ProcessResources(long PrivateBytes, long WorkingSet, int Handles, int Threads, long? GpuBytes,
    long ManagedBytes)
{
    internal static ProcessResources Read()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return new(process.PrivateMemorySize64, process.WorkingSet64, process.HandleCount,
                process.Threads.Count, ReadDedicatedMemory(), GC.GetTotalMemory(forceFullCollection: false));
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // A gauge needs one sample. English PDH counter names work on localized Windows.
    // Each adapter has its own pid_<id>_luid_... instance. Do not count shared RAM.
    private static long? ReadDedicatedMemory()
    {
        try
        {
            if (PdhOpenQueryW(0, 0, out var query) != 0) return null;
            try
            {
                if (PdhAddEnglishCounterW(query, @"\GPU Process Memory(*)\Dedicated Usage", 0, out var counter) != 0 ||
                    PdhCollectQueryData(query) != 0) return null;

                uint bytes = 0;
                if (PdhGetFormattedCounterArrayW(counter, Large, ref bytes, out _, 0) != MoreData ||
                    bytes is 0 or > 4 * 1024 * 1024) return null;
                var buffer = Marshal.AllocHGlobal((int)bytes);
                try
                {
                    int stride = Marshal.SizeOf<CounterItem>();
                    if (PdhGetFormattedCounterArrayW(counter, Large, ref bytes, out uint count, buffer) != 0 ||
                        count > bytes / stride) return null;

                    string prefix = $"pid_{Environment.ProcessId}_";
                    long? total = null;
                    for (int i = 0; i < count; i++)
                    {
                        var item = Marshal.PtrToStructure<CounterItem>(buffer + i * stride);
                        if (Marshal.PtrToStringUni(item.Name)?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) != true)
                            continue;
                        // PDH_CSTATUS_VALID_DATA or PDH_CSTATUS_NEW_DATA.
                        if (item.Status > 1 || item.Value < 0 || item.Value > long.MaxValue - (total ?? 0)) return null;
                        total = (total ?? 0) + item.Value;
                    }
                    return total;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally { PdhCloseQuery(query); }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    private const uint Large = 0x400, MoreData = 0x800007D2;

    // PDH_FMT_COUNTERVALUE_ITEM_W with the PDH_FMT_LARGE member of its union.
    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem
    {
        public nint Name;
        public uint Status;
        public long Value;
    }

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhOpenQueryW(nint source, nuint user, out nint query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(nint query, string path, nuint user, out nint counter);
    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint bytes, out uint count, nint buffer);
    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCloseQuery(nint query);
}

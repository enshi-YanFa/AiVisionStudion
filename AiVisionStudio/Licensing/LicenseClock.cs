using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace EnshiVision.Licensing;

internal readonly record struct ClockSample(DateTimeOffset Utc, long Tick)
{
    internal static ClockSample Now => new(DateTimeOffset.UtcNow, Environment.TickCount64);
    internal DateTimeOffset Floor(DateTimeOffset last, long previousTick)
    {
        // A reboot may reduce uptime. Never subtract elapsed time from the saved floor.
        var projected = last.AddMilliseconds(Math.Max(0, Tick - previousTick));
        return Utc > projected ? Utc : projected;
    }
}

internal sealed class ClockHistory
{
    public DateTimeOffset High { get; set; }
    public long Tick { get; set; }
    public long Revision { get; set; }
    public string Challenge { get; set; }
    public string AcceptedRecovery { get; set; }
    public HashSet<string> Expired { get; set; } = new();

    internal void Lock() => Challenge ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    // Return errors as data so a denial (including expiry) is persisted before it is reported.
    internal string Check(LicenseGrant grant, ClockSample sample, bool import, DateTimeOffset sessionFloor)
    {
        var deadline = grant.Until.Value;
        var floor = sample.Floor(High, Tick);
        if (sessionFloor > floor) floor = sessionFloor;
        if (grant.Issued > floor) floor = grant.Issued.Value;

        // Only a signed replacement for this exact challenge may reset a bad clock.
        // Merely finding a file during automatic discovery must not consume the request.
        if (Challenge != null && grant.Recovery == Challenge && !Expired.Contains(grant.Id))
        {
            if (grant.Issued - sample.Utc > LicenseFormat.ClockTolerance || sample.Utc >= deadline)
                return "请先校准系统时间，并使用有效的恢复授权。";
            if (!import) return null;
            floor = grant.Issued > sample.Utc ? grant.Issued.Value : sample.Utc;
            Challenge = null;
            AcceptedRecovery = grant.Id;
        }
        else if (grant.Recovery != null && AcceptedRecovery != grant.Id)
            return "此恢复授权与本次请求不匹配。";

        if (floor - sample.Utc > LicenseFormat.ClockTolerance) Lock();
        if (floor >= deadline) Expired.Add(grant.Id);
        High = floor;
        Tick = sample.Tick;
        if (Challenge != null) return "检测到系统时间回拨或时间记录异常，限时授权已锁定。请校准时间并联系授权方。";
        if (Expired.Contains(grant.Id))
            return $"此授权已到期（{deadline.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}），请申请新授权。";
        return null;
    }
}

// One history per machine and Windows account, shared by the UI and all workers.
internal sealed class ClockStore
{
    private readonly string file, registry, mutexName;
    private readonly byte[] entropy;
    private const string ValueName = "History";

    internal ClockStore(string machine, string directory, string registryRoot)
    {
        var code = LicenseFormat.Normalize(machine);
        file = Path.Combine(directory, $"clock-{code}.dat");
        registry = registryRoot + @"\" + code;
        mutexName = @"Global\EnshiVision.LicenseClock." + code;
        entropy = Encoding.UTF8.GetBytes("ES-Vision-Studio/clock/v1|" + code);
    }

    private ClockHistory Decode(byte[] bytes)
    {
        if (bytes == null) return null;
        try
        {
            var data = ProtectedData.Unprotect(bytes, entropy, DataProtectionScope.CurrentUser);
            var state = JsonSerializer.Deserialize<ClockHistory>(data);
            return state is { Revision: > 0, Tick: >= 0, Expired: not null } ? state : null;
        }
        catch (Exception error) when (error is CryptographicException or JsonException) { return null; }
    }

    private ClockHistory Read(out bool repair)
    {
        using var key = Registry.CurrentUser.OpenSubKey(registry);
        var a = File.Exists(file) ? Decode(File.ReadAllBytes(file)) : null;
        var b = Decode(key?.GetValue(ValueName) as byte[]);
        repair = a?.Revision != b?.Revision;
        if (a != null || b != null) return (a?.Revision ?? 0) > (b?.Revision ?? 0) ? a : b;
        var state = new ClockHistory();
        if (File.Exists(file) || key != null) { state.Lock(); repair = true; }
        return state;
    }

    private void Save(ClockHistory state)
    {
        state.Revision++;
        var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(state), entropy,
            DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, file, true);
            using var key = Registry.CurrentUser.CreateSubKey(registry);
            key.SetValue(ValueName, bytes, RegistryValueKind.Binary);
        }
        finally { File.Delete(tmp); }
    }

    private T Transaction<T>(Func<ClockHistory, T> action)
    {
        using var gate = new Mutex(false, mutexName);
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(3))) throw new IOException("授权时间记录忙，请重试。");
        }
        catch (AbandonedMutexException) { /* The surviving copy with the latest revision wins. */ }
        try
        {
            var state = Read(out bool repair);
            var before = (state.High, state.Tick, state.Challenge, state.AcceptedRecovery, state.Expired.Count);
            var result = action(state);
            if (repair || before != (state.High, state.Tick, state.Challenge, state.AcceptedRecovery, state.Expired.Count))
                Save(state);
            return result;
        }
        finally { gate.ReleaseMutex(); }
    }

    internal string Challenge => Transaction(state => state.Challenge);

    internal ClockSample Check(LicenseGrant grant, bool import, DateTimeOffset minimum = default)
    {
        var result = Transaction(state =>
        {
            var error = state.Check(grant, ClockSample.Now, import, minimum);
            return (error, time: new ClockSample(state.High, state.Tick));
        });
        if (result.error != null) throw new FormatException(result.error);
        return result.time;
    }
}

internal sealed class LicenseClock(ClockStore store, LicenseGrant grant, ClockSample start)
{
    internal DateTimeOffset Deadline => grant.Until.Value;
    private readonly object sync = new();
    private ClockSample latest = start;
    private long lastSave = start.Tick;

    internal double Remaining(bool flush = false)
    {
        lock (sync)
        {
            var sample = ClockSample.Now;
            var floor = sample.Floor(latest.Utc, latest.Tick);
            latest = new ClockSample(floor, sample.Tick);
            if (flush || sample.Tick - lastSave >= 15000 || floor >= Deadline ||
                floor - sample.Utc > LicenseFormat.ClockTolerance)
            {
                latest = store.Check(grant, false, floor);
                lastSave = latest.Tick;
            }
            return (Deadline - latest.Utc).TotalMilliseconds;
        }
    }
}

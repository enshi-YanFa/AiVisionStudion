using System.Diagnostics;
using AiVisionStudio.Services;

namespace AiVisionStudio.Algorithm.Impl;

public sealed class NativeIoOp(string driver) : IOperator
{
    public string Driver => driver;

    public bool Run(OpContext ctx, ParamBag p)
    {
        p.Context ??= ctx;
        if (driver == "Write I/O" && !NativeDeviceRegistration.Active(p)) return true;
        var device = NativeDeviceRegistration.Device(ctx, p, "Target");
        var io = new DigitalIo(ctx.DeviceRuntime, device, ctx.ProjectDir);
        var token = ctx.CancellationToken;
        int inputs = DigitalIo.Count(device, false);
        if (driver != "Write I/O" && inputs == 0) throw new ArgumentException("请先配置 DI 位地址");
        if (driver == "Read I/O")
        {
            string line = p.Str("Line", "All");
            var bits = io.ReadAsync(false, token).GetAwaiter().GetResult();
            if (line == "All")
            {
                ctx.Vars.Set("Value", bits.Cast<object>().ToList());
                ctx.Vars.Set("DI", bits.Cast<object>().ToList());
                for (int i = 0; i < bits.Length; i++) ctx.Vars.Set("DI " + i, bits[i]);
            }
            else
            {
                if (!line.StartsWith("DI ") || !int.TryParse(line[3..], out var i) || i < 0 || i >= inputs)
                    throw new ArgumentException($"DI 线路必须是 0..{inputs - 1}");
                ctx.Vars.Set("Value", bits[i]);
                ctx.Vars.Set("DI " + i, bits[i]);
            }
        }
        else if (driver == "Write I/O")
        {
            var values = p.Group("Value") ?? throw new ArgumentException("缺少 DO 写入值");
            var updates = new Dictionary<int, bool>();
            foreach (var (name, raw) in values)
            {
                if (raw is "NoChange") continue;
                if (!name.StartsWith("DO ") || !int.TryParse(name[3..], out int index))
                    throw new ArgumentException("无效 DO 线路：" + name);
                updates[index] = raw switch
                {
                    "High" or true => true, "Low" or false => false,
                    _ => throw new ArgumentException("DO 值无效：" + raw)
                };
            }
            io.WriteAsync(updates, p.Int("脉冲时长(ms)"), token).GetAwaiter().GetResult();
            var outputs = io.ReadAsync(true, token).GetAwaiter().GetResult();
            ctx.Vars.Set("DO", outputs.Cast<object>().ToList());
        }
        else
        {
            int index = p.Int("Line"), timeout = p.Int("Timeout", 1000), debounce = p.Int("消抖时间(ms)");
            if (index < 0 || index >= inputs) throw new ArgumentException($"DI 线路必须是 0..{inputs - 1}");
            if (timeout < 0 || debounce is < 0 or > 3600000) throw new ArgumentException("无效等待或消抖时间");
            string mode = p.Str("Wait for", "Low");
            if (mode is not ("Low" or "High" or "Rise" or "Fall" or "Rising Edge" or "Falling Edge"))
                throw new ArgumentException("无效等待状态：" + mode);
            bool target = mode is "High" or "Rise" or "Rising Edge";
            bool armed = mode is "Low" or "High";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (timeout > 0) deadline.CancelAfter(timeout);
            var clock = Stopwatch.StartNew();
            long since = -1;
            try
            {
                while (true)
                {
                    bool current = io.ReadAsync(false, deadline.Token).GetAwaiter().GetResult()[index];
                    deadline.Token.ThrowIfCancellationRequested();
                    if (current != target) { armed = true; since = -1; }
                    else if (armed)
                    {
                        if (since < 0) since = clock.ElapsedMilliseconds;
                        if (clock.ElapsedMilliseconds - since >= debounce) { ctx.Vars.Set("Value", current); break; }
                    }
                    deadline.Token.WaitHandle.WaitOne(device.Protocol == "虚拟 I/O" ? Math.Min(5, device.IoPollMs) : device.IoPollMs);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
            { throw new TimeoutException($"等待 {device.Name} DI {index} {mode} 超时"); }
        }
        return true;
    }
}

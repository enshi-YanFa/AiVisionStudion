using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using AiVisionStudio.Services;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>一个步骤独占串口，收到亮度应答后定时或取图，关灯并回读后才结束。</summary>
public sealed class SerialLightOp : IOperator
{
    public const string DriverName = "ES Serial Light";
    public const string Timed = "定时亮灯";
    public const string Linked = "联动取图";
    public string Driver => DriverName;

    private static int Number(ParamBag p, string name, string label, int min, int max)
    {
        if (!int.TryParse(Convert.ToString(p.Raw(name), CultureInfo.InvariantCulture),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
            throw new ArgumentException($"{label}须为 {min}–{max} 的整数。");
        return value;
    }

    internal static DeviceProfile Camera(IReadOnlyList<DeviceProfile> devices, ParamBag p)
    {
        var key = p.Str("Camera");
        var camera = devices.SingleOrDefault(d => d.Id == key || d.Name == key)?.Copy();
        if (camera is not { Enabled: true, Protocol: "海康 MVS" or "USB / DirectShow" })
            throw new ArgumentException("联动取图需要选择已启用的海康 MVS 或 USB 相机。");
        camera.CheckInspectionConnection();
        if (camera.Protocol == "海康 MVS")
        {
            if (camera.TriggerMode != "软触发" || camera.TriggerSelector is not ("FrameStart" or "FrameBurstStart"))
                throw new ArgumentException("请将联动相机设为软触发，选择 FrameStart 或单帧 FrameBurstStart，避免开灯后等待外部信号。");
            if (camera.Strobe.Mode == HikStrobeSettings.On)
                throw new ArgumentException("联动取图通过串口控制亮度，请先停用该相机的硬件频闪输出。");
        }
        camera.Validate();
        return camera;
    }

    public bool Run(OpContext ctx, ParamBag p)
    {
        var mode = p.Str("Light Mode");
        if (mode is not (Timed or Linked)) throw new ArgumentException("请选择定时亮灯或联动取图。");
        int slot = -1;
        if (mode == Linked)
        {
            slot = Number(p, "IM Out", "输出图像槽位", 0, 31);
            ctx.ClearCaptureSlot(slot);
        }
        var device = DeviceAcquireOp.Device(ctx, p).Copy();
        if (device is not { Enabled: true, Protocol: "串口", Light: not null })
            throw new ArgumentException("请在设备配置中启用串口光源，选择锐视预设或填写 ASCII 模板。");
        device.Validate();
        var codes = device.Light.Codes;
        int channel = Number(p, "Channel", "通道序号", 1, codes.Length);
        var code = codes[channel - 1];
        var command = device.Light.Brightness;
        if (command.Minimum != 0 || command.Maximum < 1)
            throw new ArgumentException("通信触发需要支持写入亮度 0 关灯的控制器。");
        int brightness = Number(p, "Brightness", "点亮亮度", 1, command.Maximum);
        int wait = mode == Timed ? Number(p, "DurationMs", "亮灯时长（ms）", 1, 65535)
            : Number(p, "SettleMs", "取图前等待（ms）", 0, 65535);
        var camera = mode == Linked ? Camera(ctx.Devices, p) : null;
        var token = ctx.CancellationToken;
        token.ThrowIfCancellationRequested();
        using var port = new SerialDevice(device);
        string Exchange(string text, int expected)
        {
            // 已发送开灯报文后，即使用户停止，也要收完应答并允许同一端口发关灯报文。
            port.Send(Encoding.ASCII.GetBytes(text), CancellationToken.None);
            var reply = port.Receive(CancellationToken.None, expected);
            if (reply.Length == 0) throw new IOException($"{device.ComPort} 光源无应答，请检查串口与协议。");
            return Encoding.ASCII.GetString(reply);
        }
        try
        {
            bool success = Execute(command, code, brightness, wait, Exchange,
                camera == null ? null : () => AcquireWithLight(ctx, camera, slot),
                token, out var elapsed);
            if (!success || token.IsCancellationRequested)
            {
                if (slot >= 0) ctx.ClearCaptureSlot(slot);
                return false;
            }
            ctx.Vars.Set("Light", device.Name);
            ctx.Vars.Set("Channel", channel);
            ctx.Vars.Set("Brightness", brightness);
            ctx.Vars.Set("HoldMs", elapsed);
            ctx.Vars.Set("OffConfirmed", true);
            ctx.OperationSummary = $"{device.Name} · CH{channel} · {mode} · 已确认亮度归零";
            return true;
        }
        catch
        {
            if (slot >= 0) ctx.ClearCaptureSlot(slot);
            throw;
        }
    }

    private static bool AcquireWithLight(OpContext ctx, DeviceProfile camera, int slot)
    {
        long requestedAt = Stopwatch.GetTimestamp();
        Task<DeviceFrame> Acquire(CancellationToken ct) =>
            DeviceService.AcquireAsync(camera, ctx.ProjectDir, ct, ctx.DeviceRuntime, requestedAt);
        using var frame = WaitForFrame(camera, requestedAt, Acquire, ctx.CancellationToken).GetAwaiter().GetResult();
        return DeviceAcquireOp.Publish(ctx, camera, slot, requestedAt, frame);
    }

    internal static Task<DeviceFrame> WaitForFrame(DeviceProfile camera, long requestedAt,
        Func<CancellationToken, Task<DeviceFrame>> acquire, CancellationToken token)
    {
        // 海康已配置预算时由采集服务计时，不能重复占用同一相机。其他情况按设备超时关灯，
        // 迟到的驱动帧由现有预算服务回收，不再进入 IM 槽。
        if (camera.SupportsCaptureBudget && camera.CaptureBudgetMs > 0) return acquire(token);
        var limit = camera.Copy();
        limit.CaptureStarted = requestedAt;
        limit.CaptureBudgetMs = camera.TimeoutMs;
        return CaptureBudget.RunAsync(limit, acquire, token);
    }

    internal static bool Execute(LightCommand command, string code, int brightness, int waitMs,
        Func<string, int, string> exchange, Func<bool> capture, CancellationToken token, out double elapsed)
    {
        elapsed = 0;
        int length = command.ReplyLength(code);
        int Read() => command.Read(text => exchange(text, length), code);
        token.ThrowIfCancellationRequested();
        // 先确认控制器和目标通道应答正确，避免向错误端口发送亮度命令。
        Read();
        token.ThrowIfCancellationRequested();
        Exception failure = null;
        long started = 0;
        try
        {
            command.WriteAcknowledged(exchange, code, brightness);
            started = Stopwatch.GetTimestamp();
            if (token.WaitHandle.WaitOne(waitMs)) return false;
            return capture?.Invoke() ?? true;
        }
        catch (Exception error)
        {
            failure = error;
            throw;
        }
        finally
        {
            if (started != 0) elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            try
            {
                command.WriteAcknowledged(exchange, code, 0);
                if (Read() != 0) throw new IOException("亮度回读非零");
            }
            catch (Exception off)
            {
                var earlier = failure == null ? "" : failure.Message + "。";
                throw new IOException($"{earlier}未能确认通道 {code} 已关灯，请立即检查现场光源。{off.Message}", off);
            }
        }
    }
}

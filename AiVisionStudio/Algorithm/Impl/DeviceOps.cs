using System.Text;
using AiVisionStudio.Services;

namespace AiVisionStudio.Algorithm.Impl;

public sealed class DeviceAcquireOp : IOperator
{
    public string Driver => "ES Device Acquire";
    internal static DeviceProfile Device(OpContext ctx, ParamBag p)
    {
        var device = FindDevice(ctx.Devices, p);
        device.CheckInspectionConnection();
        return device;
    }

    private static DeviceProfile FindDevice(IReadOnlyList<DeviceProfile> devices, ParamBag p)
    {
        var key = p.Str("Device");
        return devices.SingleOrDefault(d => d.Id == key || d.Name == key)
            ?? throw new InvalidOperationException("设备未配置：" + key);
    }

    internal static DeviceProfile CaptureProfile(IReadOnlyList<DeviceProfile> devices, ParamBag p)
    {
        var device = FindDevice(devices, p);
        if (device.IsAreaCamera)
        {
            device = device.Copy();
            device.FrameQueueEnabled = p.Str("AcquisitionMode", "跟随设备") switch
            {
                "跟随设备" => device.FrameQueueEnabled,
                "直接采集" => false,
                "队列取图" => true,
                _ => throw new ArgumentException("采集方式无效。")
            };
            if (device.IsLineScan) return device;
            device.TriggerMode = p.Str("TriggerMode", device.TriggerMode);
            device.TriggerSource = p.Str("TriggerSource", device.TriggerSource);
            device.TriggerSelector = p.Str("TriggerSelector", device.TriggerSelector);
            device.TriggerActivation = p.Str("TriggerActivation", device.TriggerActivation);
            device.ExposureUs = p.Dbl("ExposureUs", device.ExposureUs);
            CameraAdjustments.Read(device, p);
        }
        return device;
    }

    /// <summary>采集成功才转移图像所有权；正常停止交由调度器结束，不发布空帧。</summary>
    public bool Run(OpContext ctx, ParamBag p)
    {
        long requestedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var device = CaptureProfile(ctx.Devices, p);
        var slot = p.Int("IM Out", device.ImageSlot);
        if (slot < 0 || slot > 31)
            throw new ArgumentException("输出图像槽位无效");
        if (NativeCaptureOp.Settings(p).Count > 1)
            return NativeCaptureOp.RunBurst(ctx, device, slot, p, requestedAt);
        // A parallel branch may have inherited the last frame. Invalidate it before
        // the SDK can time out, return a failure, or be cancelled.
        ctx.ClearCaptureSlot(slot);
        device.CheckInspectionConnection();
        // A single camera operator already runs on its branch worker. Avoid queuing
        // another worker and blocking this one behind it. Multi-channel Capture
        // and the editor keep the asynchronous path.
        using var frame = DeviceService.AcquireAsync(device, ctx.ProjectDir, ctx.CancellationToken, ctx.DeviceRuntime,
            requestedAt, onCaptureWorker: Thread.CurrentThread.IsThreadPoolThread ||
                NativeCaptureOp.CanRunOnBranch(device, 1)).GetAwaiter().GetResult();
        return Publish(ctx, device, slot, requestedAt, frame);
    }

    internal static bool Publish(OpContext ctx, DeviceProfile device, int slot, long requestedAt, DeviceFrame frame)
    {
        if (frame.IsCanceled || ctx.CancellationToken.IsCancellationRequested)
            return false;
        if (frame.FailureMessage is { } failure)
        {
            ctx.Log(frame.WithCaptureDetails(failure), true);
            return false;
        }
        if (frame.Image != null)
        {
            ctx.Vars.Set("Width", frame.Image.Width);
            ctx.Vars.Set("Height", frame.Image.Height);
            ctx.SetImage(slot, frame.Image);
            frame.Image = null;
        }
        else
        {
            CloudSetOp.Publish(ctx, slot, frame.Cloud);
            ctx.Vars.Set("PointCount", frame.Cloud.Count);
            if (frame.Cloud.OrderedGrid is { } grid)
            {
                ctx.Vars.Set("Width", grid.Width);
                ctx.Vars.Set("Height", grid.Height);
            }
        }
        long readyAt = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            frame.ConfirmReady(device, requestedAt, readyAt);
        }
        catch (TimeoutException)
        {
            ctx.ClearCaptureSlot(slot);
            throw;
        }
        frame.WriteTimings(device, ctx.DeviceRuntime, ctx.OperationUuid, requestedAt, readyAt, ctx.Vars.Set);
        frame.LabelQueuedImage(ctx, device, slot);
        if (frame.SsznDetails != null)
            ctx.InputSourceLabels[slot] = frame.WithCaptureDetails(device.Name);
        ctx.Vars.Set("BurstCount", 1);
        ctx.Vars.Set("IM Out", slot);
        ctx.Vars.Set("Device", device.Name);
        ctx.Log(frame.WithCaptureDetails($"设备采集：{device.Name} -> IM{slot}"), false);
        return true;
    }
}
public sealed class DeviceExchangeOp : IOperator
{
    public string Driver => "ES Device Exchange";
    public bool Run(OpContext ctx, ParamBag p)
    {
        var device = DeviceAcquireOp.Device(ctx, p);
        var token = ctx.CancellationToken;
        switch (p.Str("Action", "Send / Receive"))
        {
            case InspectionCycle.ActionName:
                var cycle = ctx.Inspection ?? throw new InvalidOperationException("检测触发必须放在主程序首行");
                ctx.Vars.Set("Triggered", cycle.Poll(ctx, p.Int("Value"),
                    p.Int("Poll Delay Ms", InspectionCycle.DefaultPollDelayMs)));
                ctx.Vars.Set("Response", cycle.Message);
                ctx.OperationSummary = cycle.Message;
                return true;
            case "Start / Connect" when device.Protocol == "深视3D":
                var connection = Sszn3DService.TestConnectionAsync(device, ctx.ProjectDir, token).GetAwaiter().GetResult();
                if (token.IsCancellationRequested)
                    return false;
                if (!connection.Connected)
                {
                    ctx.Log(connection.Message, true);
                    return false;
                }
                ctx.Vars.Set("Response", connection.Message);
                break;
            case "Start / Connect" when device.Protocol == "Modbus TCP":
                DeviceService.ConnectModbusTcpAsync(device, ctx.DeviceRuntime, token).GetAwaiter().GetResult();
                ctx.Vars.Set("Response", $"Modbus TCP 已连接 {device.Host}:{device.Port}");
                break;
            case "Start / Connect":
                ctx.Vars.Set("Response", DeviceService.TestAsync(device, ctx.ProjectDir, token, ctx.DeviceRuntime).GetAwaiter().GetResult());
                break;
            case "Stop / Disconnect":
                ctx.DeviceRuntime.Stop(device.Id);
                ctx.Vars.Set("Response", "设备已断开");
                break;
            case "Send / Receive":
                var request = p.Str("Request");
                byte[] data;
                if (device.Protocol == "Modbus TCP")
                {
                    data = DeviceService.ExchangeModbusPduAsync(device, ModbusPduText.Parse(request), token, ctx.DeviceRuntime).GetAwaiter().GetResult();
                    ctx.Vars.Set("Response", ModbusPduText.Format(data));
                }
                else
                {
                    var bytes = Encoding.UTF8.GetBytes(request.Replace("\\r", "\r").Replace("\\n", "\n"));
                    data = DeviceService.ExchangeAsync(device, bytes, token, ctx.DeviceRuntime).GetAwaiter().GetResult();
                    ctx.Vars.Set("Response", Encoding.UTF8.GetString(data));
                }
                ctx.Vars.Set("Bytes", data.Length);
                break;
            case "Read Holding Registers":
                var registers = DeviceService.ReadRegistersAsync(device, token, ctx.DeviceRuntime, ctx.ProjectDir).GetAwaiter().GetResult();
                if (registers.Length > 0 && ctx.DeviceRuntime.ModbusProgramCommand is { } command
                    && command.DeviceId == device.Id && command.Address == device.Register)
                    registers[0] = command.Number;
                ctx.Vars.Set("Registers", registers.Select(v => (object)(double)v).ToList());
                if (registers.Length > 0)
                    ctx.Vars.Set("Value", (int)registers[0]);
                break;
            case "Write Single Register":
                var value = p.Int("Value");
                if (value < 0 || value > 65535)
                    throw new ArgumentException("寄存器写入值须为 0..65535");
                DeviceService.WriteRegisterAsync(device, (ushort)value, token, ctx.DeviceRuntime, ctx.ProjectDir).GetAwaiter().GetResult();
                ctx.Vars.Set("Value", value);
                break;
            default:
                throw new ArgumentException("设备通信动作无效");
        }
        ctx.Log("设备通信完成：" + device.Name, false);
        return true;
    }
}

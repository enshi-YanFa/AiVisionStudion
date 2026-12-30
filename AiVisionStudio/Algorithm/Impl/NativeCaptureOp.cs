using AiVisionStudio.Services;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>多通道采集：先收齐本批帧，再统一发布，停止或失败时不输出半批结果。</summary>
public sealed class NativeCaptureOp : IOperator
{
    private sealed record Channel(int Index, int Slot, int TimeoutMs, DeviceProfile Device);
    private sealed record Captured(Channel Channel, DeviceFrame Frame);

    public string Driver => "Capture";

    internal static bool CanRunOnBranch(DeviceProfile device, int channels) =>
        channels == 1 && device.IsAreaCamera && !device.IsLineScan && ExecutionEngine.OnBranchWorker;

    /// <summary>并行等待各相机；全部采集完成后转移缓冲区所有权。</summary>
    public bool Run(OpContext context, ParamBag parameters)
    {
        long requestedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        parameters.Context ??= context;
        var channels = ReadChannels(context.Devices, parameters);
        return RunBatch(context, channels, requestedAt, parameters, false);
    }

    internal static bool RunBurst(OpContext context, DeviceProfile device, int slot, ParamBag parameters, long requestedAt,
        Func<CancellationToken, Task<DeviceFrame>> acquire = null)
        => RunBatch(context, [new Channel(0, slot, device.TimeoutMs, device)], requestedAt, parameters, true, acquire);

    internal static (int Count, int Delay) Settings(ParamBag parameters)
    {
        int count = parameters.Int("BurstCount", 1);
        int delay = parameters.Int("BurstIntervalMs");
        if (count is < 1 or > 32 || delay is < 0 or > 60000)
            throw new ArgumentException("采集数量应为 1~32，帧间等待应为 0~60000 ms");
        return (count, delay);
    }

    internal static IEnumerable<int> Slots(int start, int count)
    {
        if (start < 0 || start > 32 - count)
            throw new ArgumentException("连拍输出超出 IM0~IM31");
        return Enumerable.Range(start, count);
    }

    internal static void CheckSlots(ParamBag parameters, bool multiChannel)
    {
        var (count, _) = Settings(parameters);
        if (!multiChannel)
        {
            Slots(parameters.Int("IM Out"), count);
            return;
        }
        var used = new HashSet<int>();
        foreach (var (index, group) in EnabledChannels(parameters))
            foreach (int slot in Slots(Convert.ToInt32(group.GetValueOrDefault("IM Out") ?? index), count))
                if (!used.Add(slot)) throw new ArgumentException($"采集通道输出槽位 IM{slot} 重叠");
    }

    private static bool RunBatch(OpContext context, List<Channel> channels, long requestedAt, ParamBag parameters, bool singleDevice,
        Func<CancellationToken, Task<DeviceFrame>> acquire = null)
    {
        var (count, delay) = Settings(parameters);
        if (count > 1 && channels.Any(c => c.Device.IsLineScan))
            throw new ArgumentException("独立线扫每次输出一幅完整图像，请将采集数量设为 1");
        if (count > 1 && channels.Any(c => !c.Device.IsAreaCamera))
            throw new ArgumentException("连拍仅支持海康和奥普特面阵相机");
        if (count > 1 && channels.Any(c => c.Device.FrameQueueEnabled))
            throw new ArgumentException("连拍不支持队列取图，请改为直接采集并使用软触发或连续模式");
        if (count > 1 && channels.Any(c => c.Device.TriggerMode == "硬触发"))
            throw new ArgumentException("硬触发仅支持单帧采集，连拍请使用软触发或连续模式");
        if (count > 1)
        {
            foreach (var channel in channels)
            {
                var device = channel.Device;
                if (device.TriggerMode == "连续" ||
                    device.TriggerMode == "软触发" && device.TriggerSelector == "FrameStart") continue;
                if (device.TriggerMode != "软触发" || device.TriggerSelector != "FrameBurstStart")
                    throw new ArgumentException("一次触发采集多张请使用多帧触发，行触发不支持整组连拍");
                // 单设备编辑器在相机控制帧间隔时保留上一次软件等待值，但不应用。
                if (singleDevice) delay = 0;
                if (delay != 0)
                    throw new ArgumentException("多帧触发的帧间隔由相机控制，请将帧间等待设为 0 ms");
            }
        }
        var outputs = channels.SelectMany(c => Slots(c.Slot, count).Select(slot => c with { Slot = slot })).ToArray();
        if (outputs.Select(c => c.Slot).Distinct().Count() != outputs.Length)
            throw new ArgumentException("连拍输出图像槽位重叠");
        ValidateOutputAccess(context, outputs);
        foreach (var channel in outputs)
            context.ClearCaptureSlot(channel.Slot);
        foreach (var channel in channels)
            channel.Device.CheckInspectionConnection();

        using var batch = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        var firstDeadline = channels.Where(c => c.Device.TimesCaptureRequest && c.Device.CaptureBudgetMs > 0)
            .MinBy(c => c.Device.CaptureBudgetMs);
        if (firstDeadline != null)
        {
            double elapsed = CaptureBudget.ConfirmFrameReady(firstDeadline.Device, requestedAt, System.Diagnostics.Stopwatch.GetTimestamp());
            batch.CancelAfter((int)Math.Ceiling(firstDeadline.Device.CaptureBudgetMs - elapsed));
        }
        // A channel owns a contiguous slice in trigger order. Readers only inspect
        // the slots after all producers finish, including on timeout or cancellation.
        var completed = new Captured[outputs.Length];
        try
        {
            if (channels.Count == 1)
            {
                AcquireChannelAsync(channels[0], context, batch, completed, 0, requestedAt, count, delay, acquire)
                    .GetAwaiter().GetResult();
            }
            else
            {
                // Never block on camera A before camera B has been dispatched.
                var tasks = new Task[channels.Count];
                for (int i=0; i<channels.Count; i++)
                    tasks[i]=AcquireChannelAsync(channels[i], context, batch, completed, i*count, requestedAt, count, delay, acquire);
                Task.WhenAll(tasks).GetAwaiter().GetResult();
            }
            if (context.CancellationToken.IsCancellationRequested)
                return false;

            if (Array.Find(completed, entry => entry?.Frame.FailureMessage != null) is { } failed)
            {
                context.Log($"通道 {failed.Channel.Index}（{failed.Channel.Device.Name}）：{failed.Frame.FailureMessage}", true);
                return false;
            }
            if (firstDeadline != null)
            {
                if (batch.IsCancellationRequested)
                    throw new TimeoutException($"{firstDeadline.Device.Name} 取图超出 {firstDeadline.Device.CaptureBudgetMs} ms 预算");
                CaptureBudget.ConfirmFrameReady(firstDeadline.Device, requestedAt, System.Diagnostics.Stopwatch.GetTimestamp());
            }
            if (completed.Any(entry => entry == null || entry.Frame.IsCanceled)) return false;
            long readyAt;
            try
            {
                foreach (var entry in completed) PublishImage(context, entry);
                readyAt = System.Diagnostics.Stopwatch.GetTimestamp();
                context.CancellationToken.ThrowIfCancellationRequested();
                foreach (var entry in completed)
                    entry.Frame.ConfirmReady(entry.Channel.Device, requestedAt, readyAt);
            }
            catch
            {
                foreach (var channel in outputs) context.ClearCaptureSlot(channel.Slot);
                throw;
            }
            foreach (var entry in completed)
                entry.Frame.LabelQueuedImage(context, entry.Channel.Device, entry.Channel.Slot);
            context.Vars.Set("BurstCount", count);
            if (singleDevice)
            {
                var first = completed[0];
                var image = context.Images.Get(first.Channel.Slot);
                context.Vars.Set("Width", image.Width);
                context.Vars.Set("Height", image.Height);
                context.Vars.Set("IM Out", first.Channel.Slot);
                context.Vars.Set("Device", first.Channel.Device.Name);
                completed[^1].Frame.WriteTimings(first.Channel.Device, context.DeviceRuntime, context.OperationUuid,
                    requestedAt, readyAt, context.Vars.Set);
            }
            else
                foreach (var group in completed.GroupBy(e => e.Channel.Index))
                    PublishOutput(context, group.First(), requestedAt, readyAt);
            if (count > 1)
                context.Log($"连拍完成，输出 {string.Join(", ", completed.Select(e => $"IM{e.Channel.Slot}"))}", false);
            return true;
        }
        finally
        {
            // 已发布的 Mat 已置空；未发布或失败的帧在此统一归还。
            foreach (var entry in completed)
                entry?.Frame.Dispose();
        }
    }

    internal static IEnumerable<DeviceProfile> CaptureProfiles(IReadOnlyList<DeviceProfile> devices, ParamBag parameters)
        => ReadChannels(devices, parameters).Select(channel => channel.Device);

    /// <summary>解析配置快照，并在启动任何设备前检查通道、槽位和超时。</summary>
    private static List<Channel> ReadChannels(IReadOnlyList<DeviceProfile> devices, ParamBag parameters)
    {
        var channels = new List<Channel>();
        var slots = new HashSet<int>();
        foreach (var (index, group) in EnabledChannels(parameters))
        {
            var name = Convert.ToString(group.GetValueOrDefault("Sensor"));
            var device = devices.SingleOrDefault(d => d.Id == name || d.Name == name)
                ?? throw new ArgumentException($"通道 {index} 未配置传感器：{name}");
            if (!device.Enabled)
                throw new InvalidOperationException("采集设备已禁用：" + device.Name);

            var slot = Convert.ToInt32(group.GetValueOrDefault("IM Out") ?? index);
            var timeout = Convert.ToInt32(group.GetValueOrDefault("Timeout") ?? 1000);
            if (slot < 0 || slot > 31 || !slots.Add(slot))
                throw new ArgumentException("采集通道输出槽位无效或重复");
            if (timeout < 0)
                throw new ArgumentException("采集超时不能为负");
            var snapshot = device.Copy();
            if (snapshot.IsAreaCamera)
            {
                if (ReadOverride(group, "Exposure") is { } exposure)
                {
                    if (exposure <= 0)
                        throw new ArgumentException($"通道 {index} 的曝光时间必须大于 0 μs");
                    snapshot.ExposureUs = exposure;
                }
                if (ReadOverride(group, "Gain") is { } gain)
                    snapshot.Gain = gain;
            }
            channels.Add(new Channel(index, slot, timeout, snapshot));
        }
        if (channels.Count == 0)
            throw new ArgumentException("至少启用一个采集通道");
        return channels;
    }

    private static IEnumerable<(int Index, IReadOnlyDictionary<string, object> Group)> EnabledChannels(ParamBag parameters)
    {
        var members = parameters.Has("Channels") ? parameters.StringList("Channels").ToHashSet() : null;
        for (var index = 0; index < 8; index++)
        {
            var channelName = "Channel " + index;
            if (members != null && !members.Contains(channelName))
                continue;
            var group = parameters.Group(channelName);
            if (group?.GetValueOrDefault("Enable") is not true)
                continue;
            yield return (index, group);
        }
    }

    private static double? ReadOverride(IReadOnlyDictionary<string, object> channel, string key)
    {
        if (channel.GetValueOrDefault(key) is not IReadOnlyDictionary<string, object> setting
            || setting.GetValueOrDefault("Enable") is not true)
            return null;
        var number = setting.GetValueOrDefault("Value");
        if (number is not (long or double or int or float))
            throw new ArgumentException($"相机参数 {key} 缺少有效数值");
        var value = Convert.ToDouble(number);
        if (!float.IsFinite((float)value))
            throw new ArgumentException($"相机参数 {key} 超出范围");
        return value;
    }

    /// <summary>先验证流程分支的输出权限，避免完成硬件采集后才发现槽位冲突。</summary>
    private static void ValidateOutputAccess(OpContext context, IEnumerable<Channel> channels)
    {
        foreach (var channel in channels)
        {
            context.Images.CheckWrite?.Invoke(channel.Slot);
            context.Clouds.CheckWrite?.Invoke(channel.Slot);
        }
    }

    /// <summary>区分用户停止、同批失败取消和真正超时；面阵硬触发等待信号直到停止。</summary>
    private static async Task AcquireChannelAsync(Channel channel, OpContext context,
        CancellationTokenSource batch, Captured[] completed, int offset, long requestedAt, int count, int delay,
        Func<CancellationToken, Task<DeviceFrame>> acquire)
    {
        if (count > 1 && channel.Device.TriggerMode == "软触发" && channel.Device.TriggerSelector == "FrameBurstStart")
        {
            var snapshot = channel.Device.Copy();
            snapshot.HikBurstCount = count;
            await AcquireOneAsync(channel with { Device = snapshot }, context, batch, completed, offset, requestedAt, count, acquire)
                .ConfigureAwait(false);
            return;
        }
        for (int i = 0; i < count; i++)
        {
            if (i > 0 && delay > 0)
            {
                try { await Task.Delay(delay, batch.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (batch.IsCancellationRequested) { return; }
            }
            if (batch.IsCancellationRequested) return;
            await AcquireOneAsync(channel with { Slot = channel.Slot + i }, context, batch, completed, offset+i,
                requestedAt, count, acquire).ConfigureAwait(false);
        }
    }

    private static async Task AcquireOneAsync(Channel channel, OpContext context,
        CancellationTokenSource batch, Captured[] completed, int offset, long requestedAt, int count,
        Func<CancellationToken, Task<DeviceFrame>> acquire)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(batch.Token);
        var hardwareTrigger = (channel.Device.IsAreaCamera || channel.Device.Protocol == "深视3D") && channel.Device.TriggerMode == "硬触发";
        if (!hardwareTrigger && channel.TimeoutMs > 0)
            timeout.CancelAfter(channel.TimeoutMs);
        try
        {
            bool inline = CanRunOnBranch(channel.Device, completed.Length / count);
            var frame = await (acquire?.Invoke(timeout.Token) ??
                DeviceService.AcquireAsync(channel.Device, context.ProjectDir, timeout.Token, context.DeviceRuntime,
                    requestedAt, onCaptureWorker: inline)).ConfigureAwait(false);
            completed[offset] = new Captured(channel, frame);
            if (frame.FailureMessage != null)
            {
                batch.Cancel();
                return;
            }
            if (frame.IsCanceled || timeout.IsCancellationRequested)
            {
                if (context.CancellationToken.IsCancellationRequested || batch.IsCancellationRequested)
                    return;
                throw new TimeoutException($"通道 {channel.Index} 采集超时：{channel.Device.Name}（{channel.TimeoutMs} ms）");
            }
            if (frame.Image == null && (count > 1 || frame.Cloud == null) || frame.Image?.Empty() == true || frame.Cloud?.Count == 0)
                throw new InvalidOperationException("采集设备未返回有效帧：" + channel.Device.Name);
            var extra = frame.AdditionalFrames;
            bool grouped = count > 1 && channel.Device.TriggerMode == "软触发" && channel.Device.TriggerSelector == "FrameBurstStart";
            if (extra.Length != (grouped ? count-1 : 0) ||
                extra.Any(f => f?.Image == null || f.Image.Empty() || f.IsCanceled || f.FailureMessage != null))
                throw new InvalidOperationException($"{channel.Device.Name} 未收齐 {(grouped ? count : 1)} 张有效图像");
            // The batch now owns each buffer individually, including on failure of another channel.
            frame.AdditionalFrames = [];
            for (int i = 0; i < extra.Length; i++)
                completed[offset+i+1] = new Captured(channel with { Slot = channel.Slot + i + 1 }, extra[i]);
        }
        catch (OperationCanceledException) when (batch.IsCancellationRequested) { }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            batch.Cancel();
            throw new TimeoutException($"通道 {channel.Index} 采集超时：{channel.Device.Name}（{channel.TimeoutMs} ms）");
        }
        catch
        {
            // 任一通道失败时通知仍在等硬触发的其他通道退出，再由 WhenAll 收齐清理。
            batch.Cancel();
            throw;
        }
    }

    /// <summary>成功后发布图像或点云，并保留原有通道输出变量契约。</summary>
    private static void PublishImage(OpContext context, Captured entry)
    {
        if (entry.Frame.Image is { } image)
        {
            context.SetImage(entry.Channel.Slot, image);
            entry.Frame.Image = null;
        }
        else
        {
            CloudSetOp.Publish(context, entry.Channel.Slot, entry.Frame.Cloud);
        }
    }

    private static void PublishOutput(OpContext context, Captured entry, long requestedAt, long readyAt)
    {
        var output = new Dictionary<string, object>
        {
            ["IM Out"] = entry.Channel.Slot,
            ["Device"] = entry.Channel.Device.Name
        };
        entry.Frame.WriteTimings(entry.Channel.Device, context.DeviceRuntime,
            $"{context.OperationUuid}/Channel {entry.Channel.Index}", requestedAt, readyAt, (key, value) => output[key] = value);
        context.Vars.Set("Channel " + entry.Channel.Index, output);
    }
}

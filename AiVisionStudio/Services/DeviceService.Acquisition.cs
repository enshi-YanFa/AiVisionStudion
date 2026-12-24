using System.IO;
using System.Reflection;
using AiVisionStudio.Algorithm;
using OpenCvSharp;

namespace AiVisionStudio.Services;

public static partial class DeviceService
{
    /// <summary>从工程指定的程序集创建设备适配器；不把缺少驱动降级成模拟图像。</summary>
    private static IVisionDeviceAdapter Adapter(DeviceProfile p, string directory)
    {
        if (string.IsNullOrWhiteSpace(p.AssemblyPath))
            throw new NotSupportedException("设备 " + p.NativeDriver + " 尚未配置自有 SDK 适配器，原始参数已保留");
        var path = ResolveFile(directory, p.AssemblyPath);
        if (!System.IO.File.Exists(path))
            throw new FileNotFoundException("SDK 适配器未安装：" + path);
        var type = Assembly.LoadFrom(path).GetType(p.TypeName, true)!;
        return Activator.CreateInstance(type) as IVisionDeviceAdapter ?? throw new InvalidOperationException("驱动须实现 IVisionDeviceAdapter");
    }
    /// <summary>使用配置快照获取一帧。停止返回显式状态，不把取消当作采集失败。</summary>
    public static Task<DeviceFrame> AcquireAsync(DeviceProfile profile, string directory, CancellationToken token = default)
        => AcquireAsync(profile, directory, token, null);

    internal static async Task<DeviceFrame> AcquireAsync(DeviceProfile profile, string directory, CancellationToken token,
        DeviceRuntime runtime, long requestedAt = 0, bool onCaptureWorker = false)
    {
        if (requestedAt == 0) requestedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        ArgumentNullException.ThrowIfNull(profile);
        var snapshot = profile.Copy();
        snapshot.Validate();
        if (!snapshot.Enabled)
            throw new InvalidOperationException("设备已禁用");
        if (token.IsCancellationRequested)
            return DeviceFrame.Canceled();

        if (snapshot.IsAreaCamera && runtime?.FrameQueues?.TryReadAsync(snapshot, token) is { } queued)
            return await queued.ConfigureAwait(false);
        if (snapshot.IsAreaCamera && snapshot.FrameQueueEnabled && runtime?.TracksCaptureSeries == true)
            throw new InvalidOperationException($"{snapshot.Name}：队列未启动，请使用固定设备和静态调用的采集流程。");
        try
        {
            var frame = await AcquireFrameAsync(snapshot, directory, token, runtime, requestedAt, onCaptureWorker).ConfigureAwait(false);
            if (frame.ConnectionFailed && !token.IsCancellationRequested)
                runtime?.ReportDisconnect(snapshot, frame.FailureMessage);
            return frame;
        }
        catch (Exception error) when (error.GetBaseException() is DeviceDisconnectedException && !token.IsCancellationRequested)
        {
            runtime?.ReportDisconnect(snapshot, error.Message);
            throw;
        }
    }

    private static async Task<DeviceFrame> AcquireFrameAsync(DeviceProfile snapshot, string directory,
        CancellationToken token, DeviceRuntime runtime, long requestedAt, bool onCaptureWorker)
    {
        if (snapshot.Protocol == DeviceProfile.OptProtocol)
        {
            DeviceFrame CaptureOpt()
            {
                if (runtime != null) return runtime.OptCamera(snapshot).Capture(snapshot, token, runtime.ManualCameraCapture);
                using var camera = new OptCameraSession();
                return camera.Capture(snapshot, token);
            }
            return onCaptureWorker ? CaptureOpt() : await Task.Run(CaptureOpt).ConfigureAwait(false);
        }
        if (snapshot.Protocol == "海康 MVS")
        {
            var manual = runtime?.ManualCameraCapture == true;
            if (snapshot.CaptureBudgetMs > 0)
            {
                var received = runtime?.CaptureBudgetReceivedAt ?? 0;
                snapshot.CaptureStarted = snapshot.TimesCaptureRequest ? requestedAt
                    : received > 0 ? received : System.Diagnostics.Stopwatch.GetTimestamp();
                // 首次连接、发令和取图共用原有预算。等待超时后仍由预算管理器收回迟到的帧。
                return await CaptureBudget.RunAsync(snapshot, ct => manual
                    ? Task.Run(() => CaptureManualHikAsync(snapshot, runtime, ct))
                    : HikMvsService.AcquireAsync(snapshot, ct, null, runtime?.CameraBatchFor(snapshot)), token).ConfigureAwait(false);
            }
            if (manual)
                return await (onCaptureWorker ? CaptureManualHikAsync(snapshot, runtime, token)
                    : Task.Run(() => CaptureManualHikAsync(snapshot, runtime, token))).ConfigureAwait(false);
            var batch = runtime?.CameraBatchFor(snapshot);
            if (onCaptureWorker && batch != null)
            {
                if (snapshot.TriggerMode == "连续" && runtime.IsHikPreview)
                    return batch.CapturePreview(snapshot, token);
                if (snapshot.TriggerMode is "软触发" or "连续")
                    return batch.Capture(snapshot, token, null);
            }
            return await HikMvsService.AcquireAsync(snapshot, token, null, batch).ConfigureAwait(false);
        }
        if (snapshot.Protocol == "深视3D")
            return await (runtime?.SsznSeries(snapshot.Id)?.CaptureAsync(snapshot, token, onCaptureWorker)
                ?? Sszn3DService.AcquireAsync(snapshot, directory, token)).ConfigureAwait(false);
        if (snapshot.Protocol == "SDK 适配器")
            return await AcquireAdapterAsync(snapshot, directory, token).ConfigureAwait(false);

        // 不向 Task.Run 传取消令牌：取消由任务内部返回正常状态，避免生成取消异常任务。
        return await Task.Run(() => AcquireLocal(snapshot, directory, token)).ConfigureAwait(false);
    }

    private static async Task<DeviceFrame> CaptureManualHikAsync(DeviceProfile snapshot, DeviceRuntime runtime, CancellationToken token)
    {
        if (token.IsCancellationRequested) return DeviceFrame.Canceled();
        var connected = runtime.CameraBatchFor(snapshot);
        if (connected?.ExplicitConnection != true || !connected.HasConnectedCamera(snapshot))
        {
            if (!await runtime.ConnectHikCameraAsync(snapshot, token).ConfigureAwait(false))
                return DeviceFrame.Canceled();
            connected = runtime.CameraBatchFor(snapshot);
        }
        if (connected?.ExplicitConnection != true)
            throw new DeviceDisconnectedException($"海康相机 {snapshot.Name} 未连接。");
        return connected.CaptureManual(snapshot, token);
    }

    /// <summary>隔离第三方适配器的取消约定，并检查结果恰好包含一种有效数据。</summary>
    private static async Task<DeviceFrame> AcquireAdapterAsync(DeviceProfile profile, string directory, CancellationToken token)
    {
        using var adapter = Adapter(profile, directory);
        DeviceFrame frame;
        try
        {
            frame = await adapter.AcquireAsync(profile, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return DeviceFrame.Canceled();
        }
        if (token.IsCancellationRequested)
        {
            frame?.Dispose();
            return DeviceFrame.Canceled();
        }
        if (frame == null || frame.IsCanceled || (frame.Image == null && frame.Cloud == null)
            || frame.Image?.Empty() == true || frame.Cloud?.Count == 0 || (frame.Image != null && frame.Cloud != null))
        {
            frame?.Dispose();
            throw new InvalidDataException("SDK 必须返回一份有效图像或点云");
        }
        return frame;
    }

    /// <summary>文件和 USB 采集在后台执行，返回前再次检查停止，避免发布迟到的帧。</summary>
    private static DeviceFrame AcquireLocal(DeviceProfile profile, string directory, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return DeviceFrame.Canceled();
        if (profile.Protocol == "点云 PCD")
        {
            var cloud = PcdIO.Load(ResolveFile(directory, profile.File));
            return token.IsCancellationRequested ? DeviceFrame.Canceled() : new DeviceFrame { Cloud = cloud };
        }

        Mat image = profile.Protocol switch
        {
            "图像文件" => Cv2.ImDecode(File.ReadAllBytes(ResolveFile(directory, profile.File)), ImreadModes.Unchanged),
            "USB / DirectShow" => ReadUsbFrame(profile.CameraIndex),
            _ => throw new InvalidOperationException("该协议不提供图像采集，请使用收发测试或寄存器操作")
        };
        if (token.IsCancellationRequested)
        {
            image.Dispose();
            return DeviceFrame.Canceled();
        }
        if (image.Empty())
        {
            image.Dispose();
            throw new InvalidDataException("采集图像为空");
        }
        return new DeviceFrame { Image = image };
    }

    /// <summary>复制一帧 USB 图像，读取失败时释放未交出的缓冲区。</summary>
    private static Mat ReadUsbFrame(int index)
    {
        using var camera = new VideoCapture(index, VideoCaptureAPIs.DSHOW);
        if (!camera.IsOpened())
            throw new IOException("相机打开失败，请检查索引、占用情况和驱动");
        var image = new Mat();
        try
        {
            if (!camera.Read(image))
                throw new IOException("相机未返回帧");
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }
}

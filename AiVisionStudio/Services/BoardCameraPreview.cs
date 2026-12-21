using System.IO;
using OpenCvSharp;

namespace AiVisionStudio.Services;

public partial class MainViewModel
{
    // Standalone manual acquisition only. Never execute upstream PLC or machine
    // operations while the user is moving the board.
    internal async Task PreviewBoardAsync(DeviceProfile device, Func<Mat,CancellationToken,Task> show, CancellationToken stop)
    {
        RequireManagementEdit();
        if (IsExecutionPaused || IsMultiShotProject) throw new InvalidOperationException("请在空闲的离线调试工程中引导拍摄。");
        var snapshot = device.Copy();
        var directory = string.IsNullOrEmpty(ProjectPath) ? AppContext.BaseDirectory : Path.GetDirectoryName(Path.GetFullPath(ProjectPath));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var token = cancel.Token;
        _interactiveCancellation = cancel;
        IsRunning = true;
        try
        {
            if (snapshot.IsAreaCamera)
            {
                if (DeviceRuntime.HikCameras?.ManualRun == true) await DeviceRuntime.EndCameraBatchAsync();
                DeviceRuntime.ManualCameraCapture = true;
                if (snapshot.Protocol == "海康 MVS") DeviceRuntime.BeginCameraBatch();
            }
            while (!token.IsCancellationRequested)
            {
                using var frame = await DeviceService.AcquireAsync(snapshot,directory,token,DeviceRuntime);
                if (token.IsCancellationRequested || frame.IsCanceled) break;
                if (!string.IsNullOrEmpty(frame.FailureMessage)) throw new IOException(frame.FailureMessage);
                if (frame.Image == null || frame.Image.Empty()) throw new IOException("该设备没有返回有效的二维图像。");
                await show(frame.Image,token);
                await Task.Delay(35,token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            try
            {
                if (snapshot.IsAreaCamera) await Task.Run(() =>
                {
                    if (snapshot.Protocol == DeviceProfile.OptProtocol) DeviceRuntime.OptCamera(snapshot).EndManualStandby();
                    else DeviceRuntime.CameraBatchFor(snapshot)?.EndManualStandby();
                });
            }
            finally { await EndInteractiveRunAsync(); }
        }
    }
}


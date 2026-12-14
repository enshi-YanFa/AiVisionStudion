using WpfDispatcher = System.Windows.Threading.Dispatcher;

namespace AiVisionStudio.Services;

/// <summary>2D 和 3D 归档分别在独立的 STA 渲染，避免两路存图互相等待或阻塞主窗口。</summary>
internal static class ArchiveRenderThread
{
    private static readonly Lazy<WpfDispatcher> ImageWorker = new(() => Start("2D"));
    private static readonly Lazy<WpfDispatcher> CloudWorker = new(() => Start("3D"));
    public static WpfDispatcher ImageDispatcher => ImageWorker.Value;
    public static WpfDispatcher CloudDispatcher => CloudWorker.Value;
    private static readonly Lazy<Task> RenderWarmup = new(() => Task.WhenAll(
        Task.Run(ResultImageWriter2D.Warmup), Task.Run(Views.CloudArchiveImages.Warmup)));
    internal static Task Warmup => RenderWarmup.Value;

    private static WpfDispatcher Start(string mode)
    {
        var ready = new TaskCompletionSource<WpfDispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ready.SetResult(WpfDispatcher.CurrentDispatcher);
                WpfDispatcher.Run();
            }
            catch (Exception ex) { ready.TrySetException(ex); }
        }) { Name = $"ES-Vision {mode} archive renderer", IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task.GetAwaiter().GetResult();
    }
}

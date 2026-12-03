using WpfDispatcher = System.Windows.Threading.Dispatcher;

namespace AiVisionStudio.Services;

/// <summary>2D 矢量叠加和 3D 归档共用一个 STA。并行检测等待存图时，渲染不依赖主窗口的消息循环。</summary>
internal static class ArchiveRenderThread
{
    private static readonly Lazy<WpfDispatcher> Worker = new(Start);
    public static WpfDispatcher Dispatcher => Worker.Value;

    private static WpfDispatcher Start()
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
        }) { Name = "ES-Vision archive renderer", IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task.GetAwaiter().GetResult();
    }
}

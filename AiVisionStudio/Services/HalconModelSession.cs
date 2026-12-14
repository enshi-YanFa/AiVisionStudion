using System.IO;
using AiVisionStudio.Algorithm;

namespace AiVisionStudio.Services;

/// <summary>Owned by the same operator and parallel call path as production inference.</summary>
internal sealed class HalconModelSession : IDisposable
{
    public HalconDlRuntime Runtime { get; } = new();
    public HalconDlInference Inference { get; } = new();
    private readonly CancellationTokenSource _stop = new();
    private Task _work = Task.CompletedTask;
    private Key _requested;

    internal sealed record Key(string File, string Preprocessing, string Device, string Precision,
        long ModelLength, DateTime ModelTime, long SettingsLength, DateTime SettingsTime);

    public static HalconModelSession For(OpContext context, string uuid) =>
        context.GetOrCreateModelResource("halcon/" + uuid, () => new HalconModelSession());

    // Accessed by the owner when opening a project and again before continuous execution.
    public Task WarmAsync(Key key)
    {
        if (_requested == key && !_work.IsFaulted && !_work.IsCanceled) return _work;
        _requested = key;
        var previous = _work;
        var token = _stop.Token;
        return _work = Task.Run(async () =>
        {
            // An edit can supersede a model while the vendor is compiling it.
            await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            token.ThrowIfCancellationRequested();
            Inference.Warm(Runtime, key, token);
        }, token);
    }

    public void Dispose()
    {
        _stop.Cancel();
        if (_work.IsCompleted) Release();
        else _ = _work.ContinueWith(_ => Release(), TaskScheduler.Default);
    }

    private void Release()
    {
        try { Inference.Dispose(); }
        finally { Runtime.Dispose(); _stop.Dispose(); }
    }
}

using System.IO;
using System.Text.Json;
using AiVisionStudio.Algorithm;
using OpenCvSharp;

namespace AiVisionStudio.Services;

/// <summary>Hold a reference to the captured pixels even if processing reuses the image slot.</summary>
internal sealed class ShotArchive : IDisposable
{
    private Mat _raw;
    internal static ShotArchive For(OpContext ctx) =>
        ctx.GetOrCreateResource("multi-shot-archive", () => new ShotArchive());

    internal void Retain(Mat frame)
    {
        Dispose();
        _raw = new Mat(frame, new Rect(0, 0, frame.Width, frame.Height));
    }

    internal string Finish(OpContext ctx, string directory, int part, int position,
        IReadOnlyList<string> defects, string revision, double captureMs, double processMs)
    {
        using var source = _raw;
        _raw = null;
        if (defects.Count == 0) return "";
        var now = DateTimeOffset.Now;
        var stem = $"{now:HHmmss_fff}_W{part}_P{position:00}_{Guid.NewGuid():N}";
        var path = ctx.ResolveOutputPath(Path.Combine(directory, now.ToString("yyyyMMdd"), stem + ".png"));
        try
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                output.Write(source.ImEncode(".png"));
            File.WriteAllText(Path.ChangeExtension(path, ".json"), JsonSerializer.Serialize(new
            {
                timestamp = now, part, position, revision, captureMs, processMs, defects
            }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            return path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OpenCvSharpException)
        {
            // Storage errors must never convert an NG observation to a pass.
            ctx.Log($"NG 存档失败，工件 {part} 第 {position} 拍：{error.Message}", true);
            ctx.Vars.Set("Warning", true);
            return "";
        }
    }

    public void Dispose() { _raw?.Dispose(); _raw = null; }
}

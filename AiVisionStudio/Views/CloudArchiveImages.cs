using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

/// <summary>在独立的 STA 上使用框架点云视窗渲染本帧，保存期间调用方持有点云。</summary>
internal static class CloudArchiveImages
{
    private static readonly Size ImageSize = new(960, 720);

    public static void Write(OpContext context, int slot, int sourceSlot, bool rendered, int jpegQuality, string path,
        ProductionImageCaption caption, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var cloud = context.Clouds.Get(slot);
        if (cloud?.Count is null or 0)
            throw new InvalidOperationException($"{(rendered ? "结果点云" : "原始点云")} IM{slot} 为空");
        // Retain the acquisition coordinate frame when viewing a cropped result. It is optional for saving.
        var frame = rendered && context.Clouds.Get(sourceSlot) is { Count: > 0 } source ? source : cloud;
        var texts = rendered ? context.Texts.Where(x => x.ViewIndex < 0 || x.ViewIndex == slot).ToArray() : null;
        var boxes = rendered ? context.Boxes.Where(x => x.ViewIndex < 0 || x.ViewIndex == slot).ToArray() : null;
        var overlays = rendered ? context.NativeOverlays.Where(x => x.ViewIndex < 0 || x.ViewIndex == slot).ToArray() : null;

        ArchiveRenderThread.CloudDispatcher.Invoke(() =>
        {
            var view = new CloudView3D { AxisTickValuesVisible = false };
            view.ShowArchiveCloud(cloud, frame);
            if (rendered)
            {
                view.SetOverlays(texts, boxes);
                view.SetNativeOverlays(overlays);
            }
            WriteJpeg(view, path, jpegQuality, caption, token);
        }, DispatcherPriority.Normal, token);
    }

    private static void WriteJpeg(CloudView3D view, string path, int quality, ProductionImageCaption caption, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        view.Measure(ImageSize);
        view.Arrange(new Rect(ImageSize));
        view.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)ImageSize.Width, (int)ImageSize.Height, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(new VisualBrush(view), null, new Rect(ImageSize));
            caption.Draw(drawing, ImageSize);
        }
        bitmap.Render(visual);
        if (view.RenderedPointCount == 0) throw new InvalidDataException("3D 归档视野内无可显示的点。");
        token.ThrowIfCancellationRequested();
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(stream);
    }
}

using System.IO;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Views;
using OpenCvSharp;

namespace AiVisionStudio.Services;

internal static class ResultImageWriter2D
{
    public static void Write(Mat image, IReadOnlyList<NativeOverlay3D> overlays, string path, int jpegQuality = 75,
        CancellationToken token = default, ProductionImageCaption caption = null)
    {
        token.ThrowIfCancellationRequested();
        var extension = Path.GetExtension(path).ToLowerInvariant();
        // ONNX already paints all detections into a full-resolution 8-bit Mat. Encode that buffer
        // directly instead of cloning it into a WPF viewer and marshalling a bitmap back.
        if (caption == null && overlays.Count == 0 && extension is (".jpg" or ".jpeg") &&
            image.Depth() == MatType.CV_8U && image.Channels() is 1 or 3)
        {
            if (!Cv2.ImWrite(path, image, new ImageEncodingParam(ImwriteFlags.JpegQuality, jpegQuality)))
                throw new IOException("JPEG 写入失败：" + path);
            return;
        }

        var bitmap = ImageView.ToBitmap(image, out _, out _);
        if (overlays.Count > 0 || caption != null)
        {
            var source = bitmap;
            void Render()
            {
                bitmap = ImageView.CompositeResultOverlays(source, overlays, caption);
                bitmap.Freeze();
            }
            ArchiveRenderThread.ImageDispatcher.Invoke(Render, DispatcherPriority.Normal, token);
        }

        token.ThrowIfCancellationRequested();
        BitmapEncoder encoder = extension switch
        {
            ".bmp" => new BmpBitmapEncoder(),
            ".jpg" or ".jpeg" => new JpegBitmapEncoder { QualityLevel = jpegQuality },
            ".tif" or ".tiff" => new TiffBitmapEncoder(),
            ".png" => new PngBitmapEncoder(),
            _ => throw new NotSupportedException("结果图像格式仅支持 BMP / PNG / JPEG / TIFF")
        };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}

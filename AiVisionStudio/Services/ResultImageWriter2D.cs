using System.IO;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Views;
using OpenCvSharp;

namespace AiVisionStudio.Services;

internal static class ResultImageWriter2D
{
    internal static void Warmup()
    {
        using var sample = new Mat(360, 480, MatType.CV_8UC3, Scalar.All(100));
        using var marked = WithCaption(sample, new ProductionImageCaption(false, "缺陷类型：预热"), default);
        Cv2.ImEncode(".jpg", marked, out _);
    }

    public static void Write(Mat image, IReadOnlyList<NativeOverlay3D> overlays, string path, int jpegQuality = 75,
        CancellationToken token = default, ProductionImageCaption caption = null)
    {
        token.ThrowIfCancellationRequested();
        var extension = Path.GetExtension(path).ToLowerInvariant();
        // ONNX already paints all detections into a full-resolution 8-bit Mat. Encode that buffer
        // directly instead of cloning it into a WPF viewer and marshalling a bitmap back.
        if (overlays.Count == 0 && extension is (".jpg" or ".jpeg") &&
            image.Depth() == MatType.CV_8U && image.Channels() is 1 or 3)
        {
            using var annotated = caption == null ? null : WithCaption(image, caption, token);
            token.ThrowIfCancellationRequested();
            if (!Cv2.ImWrite(path, annotated ?? image, new ImageEncodingParam(ImwriteFlags.JpegQuality, jpegQuality)))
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

    // Only the caption needs WPF text shaping. Composite its small corner on an
    // owned copy and let the JPEG codec read that full-resolution BGR buffer.
    private static Mat WithCaption(Mat source, ProductionImageCaption caption, CancellationToken token)
    {
        var result = new Mat();
        try
        {
            if (source.Channels() == 1) Cv2.CvtColor(source, result, ColorConversionCodes.GRAY2BGR);
            else source.CopyTo(result);
            ArchiveRenderThread.ImageDispatcher.Invoke(() =>
            {
                var label = new System.Windows.Media.DrawingGroup();
                using (var dc = label.Open())
                    caption.Draw(dc, new System.Windows.Size(result.Width, result.Height));
                var w = Math.Min(result.Width, (int)Math.Ceiling(label.Bounds.Right) + 2);
                var h = Math.Min(result.Height, (int)Math.Ceiling(label.Bounds.Bottom) + 2);
                using var corner = result.SubMat(new Rect(0, 0, w, h));
                using var packed = corner.Clone();
                var background = ImageView.ToBitmap(packed, out _, out _);
                var visual = new System.Windows.Media.DrawingVisual();
                using (var dc = visual.RenderOpen())
                {
                    dc.DrawImage(background, new System.Windows.Rect(0, 0, w, h));
                    dc.DrawDrawing(label);
                }
                var tile = new RenderTargetBitmap(w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                tile.Render(visual);
                var bgr = new FormatConvertedBitmap(tile, System.Windows.Media.PixelFormats.Bgr24, null, 0);
                var stride = checked(w * 3);
                bgr.CopyPixels(System.Windows.Int32Rect.Empty, packed.Data, checked(stride * h), stride);
                packed.CopyTo(corner);
            }, DispatcherPriority.Normal, token);
            return result;
        }
        catch { result.Dispose(); throw; }
    }
}

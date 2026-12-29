using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Views;
using OpenCvSharp;
using WpfSize = System.Windows.Size;

namespace AiVisionStudio.Services;

internal static class ResultImageWriter2D
{
    internal static void Warmup()
    {
        using var sample = new Mat(360, 480, MatType.CV_8UC3, Scalar.All(100));
        Annotate(sample, new WpfSize(sample.Width, sample.Height), [], new ProductionImageCaption(false, "缺陷类型：预热"), default);
        Cv2.ImEncode(".jpg", sample, out _);
    }

    public static void WritePixels(Mat image, string path, int divisor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var thumbnail = ImageSaveScale.CreateThumbnail(image, divisor);
        token.ThrowIfCancellationRequested();
        if (!Cv2.ImWrite(path, thumbnail ?? image)) throw new IOException("图像写入失败：" + path);
    }

    public static void Write(Mat image, IReadOnlyList<NativeOverlay3D> overlays, string path, int jpegQuality = 75,
        CancellationToken token = default, ProductionImageCaption caption = null, bool archiveJpeg = false, int divisor = 1)
    {
        token.ThrowIfCancellationRequested();
        var original = new WpfSize(image.Width, image.Height);
        using var thumbnail = ImageSaveScale.CreateThumbnail(image, divisor);
        var frame = thumbnail ?? image;
        token.ThrowIfCancellationRequested();
        var extension = archiveJpeg ? ".jpg" : Path.GetExtension(path).ToLowerInvariant();
        // Archive images have a caption. Keep the original JPEG encoder for each
        // path, but never pass the camera frame through the WPF renderer.
        if ((overlays.Count == 0 || caption != null) && extension is (".jpg" or ".jpeg") &&
            frame.Depth() == MatType.CV_8U && frame.Channels() is 1 or 3)
        {
            // A color thumbnail is already a private, writable canvas. Only copy a
            // full-resolution frame when annotating it, and expand gray after resizing.
            using var canvas = caption != null && (thumbnail == null || frame.Channels() == 1) ? new Mat() : null;
            if (canvas != null)
            {
                if (frame.Channels() == 1) Cv2.CvtColor(frame, canvas, ColorConversionCodes.GRAY2BGR);
                else frame.CopyTo(canvas);
            }
            var output = canvas ?? frame;
            if (caption != null) Annotate(output, original, overlays, caption, token);
            token.ThrowIfCancellationRequested();
            if (overlays.Count > 0)
            {
                SaveBitmap(ImageView.ToBitmap(output, out _, out _), path, extension, jpegQuality);
                return;
            }
            var quality = new ImageEncodingParam(ImwriteFlags.JpegQuality, jpegQuality);
            if (archiveJpeg && Path.GetExtension(path) == ".part")
            {
                Cv2.ImEncode(".jpg", output, out var bytes, quality);
                if (bytes.Length == 0) throw new IOException("JPEG 编码失败：" + path);
                token.ThrowIfCancellationRequested();
                File.WriteAllBytes(path, bytes);
            }
            else if (!Cv2.ImWrite(path, output, quality))
                throw new IOException("JPEG 写入失败：" + path);
            return;
        }

        var bitmap = ImageView.ToBitmap(frame, out _, out _);
        if (overlays.Count > 0 || caption != null)
        {
            var source = bitmap;
            void Render()
            {
                bitmap = ImageView.CompositeResultOverlays(source, overlays, caption, original);
                bitmap.Freeze();
            }
            ArchiveRenderThread.ImageDispatcher.Invoke(Render, DispatcherPriority.Normal, token);
        }

        token.ThrowIfCancellationRequested();
        SaveBitmap(bitmap, path, extension, jpegQuality);
    }

    private static void SaveBitmap(BitmapSource bitmap, string path, string extension, int jpegQuality)
    {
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

    private static void Annotate(Mat result, WpfSize original, IReadOnlyList<NativeOverlay3D> overlays, ProductionImageCaption caption, CancellationToken token)
    {
        ArchiveRenderThread.ImageDispatcher.Invoke(() =>
        {
            // Keep overlay and caption bounds separate. A single point far from
            // the caption should not force a full-resolution WPF render.
            var size = new WpfSize(result.Width, result.Height);
            if (overlays.Count > 0)
            {
                var overlay = ImageView.LayoutResultOverlay(overlays, original, size);
                Composite(result, VisualTreeHelper.GetDrawing(overlay));
                token.ThrowIfCancellationRequested();
            }
            foreach (var block in caption.Blocks)
            {
                token.ThrowIfCancellationRequested();
                var label = new DrawingGroup();
                using (var dc = label.Open())
                {
                    if (size != original) dc.PushTransform(new ScaleTransform(size.Width / original.Width, size.Height / original.Height));
                    block.Draw(dc, original);
                    if (size != original) dc.Pop();
                }
                Composite(result, label);
            }
        }, DispatcherPriority.Normal, token);
    }

    private static void Composite(Mat image, DrawingGroup drawing)
    {
        if (drawing == null) return;
        var bounds = drawing.Bounds;
        if (bounds.IsEmpty) return;
        bounds.Inflate(2, 2); // Include antialiased edge pixels.
        bounds.Intersect(new System.Windows.Rect(0, 0, image.Width, image.Height));
        if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0) return;
        int x = (int)bounds.Left, y = (int)bounds.Top;
        int w = (int)Math.Ceiling(bounds.Right) - x, h = (int)Math.Ceiling(bounds.Bottom) - y;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new TranslateTransform(-x, -y));
            dc.DrawDrawing(drawing);
            dc.Pop();
        }
        var tile = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        tile.Render(visual);
        using var pixels = new Mat(h, w, MatType.CV_8UC4);
        int stride = checked(w * 4), bytes = checked(stride * h);
        tile.CopyPixels(System.Windows.Int32Rect.Empty, pixels.Data, bytes, stride);
        // Pbgra32 already contains the foreground multiplied by alpha.
        var src = pixels.AsRows<Vec4b>();
        var dst = image.AsRows<Vec3b>();
        for (int row = 0; row < h; row++)
        {
            var input = src[row];
            var output = dst[y + row].Slice(x, w);
            for (int i = 0; i < w; i++)
            {
                var p = input[i];
                if (p.Item3 == 0) continue;
                int remaining = 255 - p.Item3;
                ref var target = ref output[i];
                target.Item0 = (byte)(p.Item0 + (target.Item0 * remaining + 127) / 255);
                target.Item1 = (byte)(p.Item1 + (target.Item1 * remaining + 127) / 255);
                target.Item2 = (byte)(p.Item2 + (target.Item2 * remaining + 127) / 255);
            }
        }
        GC.KeepAlive(image);
    }
}

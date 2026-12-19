using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>
/// QR 补搜专用的 8 位灰度旋转。每次从同一张原图采样，保留 OpenCV 线性插值的坐标精度、
/// 取整和白色边界。每帧每种极性准备一次相邻行，供各个角度只读共享。
/// </summary>
internal sealed class QrRotationSource : IDisposable
{
    private readonly Mat source;
    private readonly int cols, rows, stride;
    private readonly ushort[] pairs;

    public QrRotationSource(Mat source, bool fullSearch)
    {
        this.source = source;
        cols = source.Cols;
        rows = source.Rows;
        // 两个预搜索角度不值得打包整图。其他格式、尺寸和指令集保留原路径。
        if (!fullSearch || !Avx2.IsSupported || source.Type() != MatType.CV_8UC1 ||
            cols is < 1 or > 1024 || rows is < 1 or > 1024) return;

        // 一个 ushort 存同列上下两个像素。连续读取两个 ushort 即为插值所需的 2×2 像素。
        var data = source.AsRows<byte>();
        stride = cols + 4;
        int length = stride * (rows + 3);
        pairs = ArrayPool<ushort>.Shared.Rent(length);
        pairs.AsSpan(0, length).Fill(ushort.MaxValue);
        for (int y = 0; y < rows; y++)
        {
            var pixels = data[y];
            var current = pairs.AsSpan((y + 2) * stride + 2, cols);
            var previous = pairs.AsSpan((y + 1) * stride + 2, cols);
            for (int x = 0; x < cols; x++)
            {
                current[x] = (ushort)(0xff00 | pixels[x]);
                previous[x] = (ushort)((previous[x] & 255) | (pixels[x] << 8));
            }
        }
    }

    public void Dispose()
    {
        if (pairs != null) ArrayPool<ushort>.Shared.Return(pairs);
    }

    public void Render(Mat transform, int width, int height, byte[] pixels)
    {
        if (width <= 0 || height <= 0 || pixels.Length < checked(width * height))
            throw new ArgumentException("QR 旋转缓冲区尺寸不匹配");
        if (pairs == null || width > 1450 || height > 1450)
        {
            using var target = Mat.FromPixelData(height, width, MatType.CV_8UC1, pixels, width);
            Cv2.WarpAffine(source, target, transform, new Size(width, height),
                InterpolationFlags.Linear, BorderTypes.Constant, Scalar.White);
            return;
        }
        RenderLinear(transform, width, height, pixels);
    }

    private unsafe void RenderLinear(Mat transform, int width, int height, byte[] pixels)
    {
        using var inverse = new Mat();
        Cv2.InvertAffineTransform(transform, inverse);
        double a = inverse.At<double>(0, 0), b = inverse.At<double>(0, 1), c = inverse.At<double>(0, 2);
        double d = inverse.At<double>(1, 0), e = inverse.At<double>(1, 1), f = inverse.At<double>(1, 2);

        // 与 WarpAffine 一样，列、行分量分别以 10 位小数取整，最后舍入到 1/32 像素。
        Span<int> xs = stackalloc int[width], ys = stackalloc int[width];
        for (int x = 0; x < width; x++)
        {
            xs[x] = (int)Math.Round(a * x * 1024);
            ys[x] = (int)Math.Round(d * x * 1024);
        }
        int origin = 2 * stride + 2;
        var min = Vector256.Create(-2);
        var maxX = Vector256.Create(cols);
        var maxY = Vector256.Create(rows);
        var mask = Vector256.Create(31);
        fixed (ushort* data = pairs)
        {
            for (int y = 0; y < height; y++)
            {
                int u = (int)Math.Round((b * y + c) * 1024) + 16;
                int v = (int)Math.Round((e * y + f) * 1024) + 16;
                int line = y * width;
                int x = 0;
                for (; x + 8 <= width; x += 8)
                {
                    var rx = Vector256.Create(u) + Vector256.LoadUnsafe(ref xs[x]);
                    var ry = Vector256.Create(v) + Vector256.LoadUnsafe(ref ys[x]);
                    var px = Avx2.Min(maxX, Avx2.Max(min, Avx2.ShiftRightArithmetic(rx, 10)));
                    var py = Avx2.Min(maxY, Avx2.Max(min, Avx2.ShiftRightArithmetic(ry, 10)));
                    // 裁到外侧白边后，index 范围为 [0, stride * (rows + 3) - 2]。
                    // 每组取两个相邻 ushort，即使在最后一个位置也不会越界。
                    var index = Vector256.Create(origin) + px + py * Vector256.Create(stride);
                    var block = Avx2.GatherVector256((int*)data, index, 2);
                    var fx = Avx2.ShiftRightLogical(rx, 5) & mask;
                    var fy = Avx2.ShiftRightLogical(ry, 5) & mask;
                    // 上下权重 [32-fy, fy] 重复两次，左右权重 [32-fx, fx]。
                    // 纵向和最大 8160，横向累加后再一次性取整。
                    var wy = Vector256.Create(0x00200020) + fy * Vector256.Create(0x00ff00ff);
                    var wx = Vector256.Create(32) + fx * Vector256.Create(65535);
                    var vertical = Avx2.MultiplyAddAdjacent(block.AsByte(), wy.AsSByte());
                    var sum = Avx2.MultiplyAddAdjacent(vertical, wx.AsInt16());
                    var values = Avx2.ShiftRightLogical(sum + Vector256.Create(512), 10);
                    var words = Sse2.PackSignedSaturate(values.GetLower(), values.GetUpper());
                    var bytes = Sse2.PackUnsignedSaturate(words, words);
                    Unsafe.WriteUnaligned(ref pixels[line + x], bytes.AsUInt64().ToScalar());
                }
                for (; x < width; x++)
                {
                    int rx = u + xs[x], ry = v + ys[x], fx = (rx >> 5) & 31, fy = (ry >> 5) & 31;
                    int index = origin + Math.Clamp(rx >> 10, -2, cols) + Math.Clamp(ry >> 10, -2, rows) * stride;
                    int left = pairs[index], right = pairs[index + 1];
                    int l = (left & 255) * (32 - fy) + (left >> 8) * fy;
                    int r = (right & 255) * (32 - fy) + (right >> 8) * fy;
                    pixels[line + x] = (byte)((l * (32 - fx) + r * fx + 512) >> 10);
                }
            }
        }
    }
}

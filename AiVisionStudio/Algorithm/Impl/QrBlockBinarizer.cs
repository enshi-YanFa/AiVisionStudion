using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using ZXing;
using ZXing.Common;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>
/// QR 旋转搜索的 8 位灰度视图。按项目所用 ZXing.Net 0.16.11 的 HybridBinarizer
/// 规则计算同一张位图，只加速分块统计和阈值比较。检测、纠错和解码仍由 ZXing 完成。
/// </summary>
internal sealed class QrBlockBinarizer : Binarizer, IDisposable
{
    // 对称角的外接矩形等大。每组只留一张空位图，最多 89 张，不随帧数或 ROI 种类增长。
    private static readonly BitMatrix[] Spares = new BitMatrix[90];
    private readonly int slot;
    private BitMatrix matrix;

    private QrBlockBinarizer(LuminanceSource source, int angle) : base(source)
    {
        int halfTurn = angle % 180;
        slot = Math.Min(halfTurn, 180 - halfTurn);
    }

    // 至少需要 5 × 5 个 8 像素块。大图限制栈上的行缓冲，补搜的可复用位图每边不超过 1450。
    public static Binarizer Create(LuminanceSource source) => ForAngle(source, 0);
    internal static Binarizer ForAngle(LuminanceSource source, int angle)
    {
        int limit = angle == 0 ? 8192 : 1450;
        return Avx2.IsSupported && source.Width >= 40 && source.Width <= limit && source.Height >= 40 && source.Height <= limit
            ? new QrBlockBinarizer(source, angle) : new HybridBinarizer(source);
    }

    public override Binarizer createBinarizer(LuminanceSource source) => Create(source);
    public override BitArray getBlackRow(int y, BitArray row) => new HybridBinarizer(LuminanceSource).getBlackRow(y, row);
    public override BitMatrix BlackMatrix => matrix ??= Binarize(LuminanceSource.Matrix, Width, Height);

    public void Dispose()
    {
        if (matrix == null || slot is <= 0 or >= 90) return;
        matrix.clear();
        Interlocked.Exchange(ref Spares[slot], matrix);
        matrix = null;
    }

    private BitMatrix Binarize(byte[] pixels, int width, int height)
    {
        if (pixels.Length < checked(width * height))
            throw new ArgumentException("QR 灰度缓冲区过小", nameof(pixels));

        int cols = (width + 7) / 8, rows = (height + 7) / 8;
        var levels = ArrayPool<int>.Shared.Rent(cols * rows);
        try
        {
            for (int y = 0; y < rows; y++)
            {
                int top = Math.Min(y * 8, height - 8) * width;
                for (int x = 0; x < cols; x++)
                {
                    int i = y * cols + x;
                    int start = top + Math.Min(x * 8, width - 8);
                    var (min, max, sum) = BlockStats(ref pixels[start], width);
                    int level = sum / 64;
                    if (max - min <= 24)
                    {
                        // 低对比度块的参考值依赖上方、左方和左上方已计算的块，保持原扫描顺序。
                        level = min / 2;
                        if (x > 0 && y > 0)
                        {
                            int neighbor = (levels[i - cols] + 2 * levels[i - 1] + levels[i - cols - 1]) / 4;
                            if (min < neighbor) level = neighbor;
                        }
                    }
                    levels[i] = level;
                }
            }

            var matrix = slot is > 0 and < 90 ? Interlocked.Exchange(ref Spares[slot], null) : null;
            if (matrix == null || matrix.Width != width || matrix.Height != height)
                matrix = new BitMatrix(width, height);
            var row = new BitArray(width);
            Span<int> columns = stackalloc int[cols];
            Span<byte> thresholds = stackalloc byte[cols * 8];
            for (int y = 0; y < rows; y++)
            {
                // 5 × 5 邻域求和。先累加列，最终只做一次整数除法。
                int center = Math.Clamp(y, 2, rows - 3) * cols;
                for (int x = 0; x < cols; x++)
                {
                    int i = center + x;
                    columns[x] = levels[i - 2 * cols] + levels[i - cols] + levels[i] + levels[i + cols] + levels[i + 2 * cols];
                }
                for (int x = 0; x < cols; x++)
                {
                    int c = Math.Clamp(x, 2, cols - 3);
                    var t = (byte)((columns[c - 2] + columns[c - 1] + columns[c] + columns[c + 1] + columns[c + 2]) / 25);
                    if (x * 8 + 8 <= width)
                        Unsafe.WriteUnaligned(ref thresholds[x * 8], 0x0101010101010101UL * t);
                    else
                        // 末块向左对齐到图像边界。重叠像素只要有一次判黑就保留。
                        for (int j = width - 8; j < width; j++)
                            thresholds[j] = j < x * 8 ? Math.Max(thresholds[j], t) : t;
                }

                int firstRow = Math.Min(y * 8, height - 8);
                for (int line = firstRow; line < firstRow + 8; line++)
                {
                    // 底行与上一块重叠时，同样保留已判黑的位。
                    bool merge = line < y * 8;
                    if (merge) matrix.getRow(line, row);
                    WriteRow(pixels.AsSpan(line * width, width), thresholds, row.Array, merge);
                    matrix.setRow(line, row);
                }
            }
            return matrix;
        }
        finally { ArrayPool<int>.Shared.Return(levels); }
    }

    private static void WriteRow(Span<byte> pixels, Span<byte> thresholds, int[] words, bool merge)
    {
        int x = 0;
        for (; x <= pixels.Length - 32; x += 32)
        {
            var gray = Vector256.LoadUnsafe(ref pixels[x]);
            var limits = Vector256.LoadUnsafe(ref thresholds[x]);
            // 无符号 gray <= limit，每个比较结果对应 ZXing 行位图中的一位。
            int bits = Avx2.MoveMask(Avx2.CompareEqual(Avx2.Min(gray, limits), gray));
            words[x / 32] = merge ? words[x / 32] | bits : bits;
        }
        if (x == pixels.Length) return;
        int tail = merge ? words[x / 32] : 0;
        for (int i = x; i < pixels.Length; i++)
            if (pixels[i] <= thresholds[i]) tail |= 1 << (i - x);
        words[x / 32] = tail;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (int Min, int Max, int Sum) BlockStats(ref byte start, int stride)
    {
        // 起点至右边界和下边界各至少 8 像素。每行只加载 8 字节，总和最多 16320。
        var lo = Vector128.Create(byte.MaxValue);
        var hi = Vector128<byte>.Zero;
        var sum = Vector128<ushort>.Zero;
        for (int y = 0; y < 8; y++)
        {
            var p = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref start, y * stride))).AsByte();
            lo = Sse2.Min(lo, p);
            hi = Sse2.Max(hi, p);
            sum = Sse2.Add(sum, Sse2.SumAbsoluteDifferences(p, Vector128<byte>.Zero));
        }
        lo = Sse2.Min(lo, Sse2.ShiftRightLogical128BitLane(lo, 4));
        lo = Sse2.Min(lo, Sse2.ShiftRightLogical128BitLane(lo, 2));
        lo = Sse2.Min(lo, Sse2.ShiftRightLogical128BitLane(lo, 1));
        hi = Sse2.Max(hi, Sse2.ShiftRightLogical128BitLane(hi, 4));
        hi = Sse2.Max(hi, Sse2.ShiftRightLogical128BitLane(hi, 2));
        hi = Sse2.Max(hi, Sse2.ShiftRightLogical128BitLane(hi, 1));
        return (lo.ToScalar(), hi.ToScalar(), sum.ToScalar());
    }
}

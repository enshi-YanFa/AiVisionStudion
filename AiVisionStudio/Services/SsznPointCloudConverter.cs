using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using AiVisionStudio.Algorithm;

namespace AiVisionStudio.Services;

/// <summary>
/// 一次 SR7 批处理的单头数据快照。高度单位为 0.00001 mm，强度为原始 8 位值；
/// 高度和强度按行优先排列，编码器每行一个 int32 计数。缓冲区须在 SDK 回调返回前复制。
/// </summary>
public sealed record SsznBatchData(
    int Width,
    int Height,
    double XPitchMm,
    int BatchNumber,
    int[] Heights,
    byte[] Intensities,
    int[] Encoders)
{
    internal SsznBatchReceipt? Receipt { get; init; }
    internal int RowsPerBatch { get; init; }
}

/// <summary>将深视有序高度数据转换为框架毫米点云，保留缺测拓扑而不生成虚假的零高度点。</summary>
public static class SsznPointCloudConverter
{
    public const int MaximumPoints = 16_000_000;
    public const int InvalidHeightBoundary = 1_000_000_000;
    public const double HeightScaleMm = 0.00001;

    /// <summary>
    /// 转换独立帧；取消返回 null，空数据和无效标定抛出有说明的异常。
    /// 固定行距生成规则 Raster；编码器行距仅保留 OrderedGrid，避免伪造等间距几何。
    /// </summary>
    public static PointCloud Convert(SsznBatchData batch, DeviceProfile profile, CancellationToken token = default)
    {
        var frame = ConvertFrame(batch, profile, token);
        if (frame.FailureMessage != null) throw new InvalidDataException(frame.FailureMessage);
        return frame.Cloud;
    }

    /// <summary>实时采集以成功帧、停止或批次诊断返回；检查编码器轨迹后才分配点云缓冲区。</summary>
    internal static DeviceFrame ConvertFrame(SsznBatchData batch, DeviceProfile profile, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(profile);
        if (token.IsCancellationRequested)
            return DeviceFrame.Canceled();

        // 捕获参数值，防止表单在转换过程中改动单位或坐标原点。
        var originX = profile.SsznOriginX;
        var originY = profile.SsznOriginY;
        var yPitch = profile.SsznYPitchMm;
        var useEncoder = profile.SsznUseEncoder;
        var encoderScale = profile.SsznEncoderMmPerPulse;
        var error = Validate(batch, profile.SsznMaxPoints, originX, originY, yPitch, useEncoder, encoderScale);
        if (error == null && useEncoder)
            error = ValidateEncoderMotion(batch.Encoders, originY, encoderScale, token);
        if (token.IsCancellationRequested) return DeviceFrame.Canceled();
        if (error != null) return new DeviceFrame { FailureMessage = error };

        // Count contiguous row blocks before writing. Prefix offsets preserve the
        // exact row-major order even when a block contains only missing points.
        var blocks = Math.Min(Math.Min(batch.Height, Environment.ProcessorCount),
            Math.Clamp(batch.Heights.Length / 262144, 1, 4));
        int Row(int block) => batch.Height * block / blocks;
        var starts = new int[blocks + 1];
        var encoderStarts = new long[blocks];
        for (int block = 0; block < blocks; block++)
        {
            int first = Row(block), end = Row(block + 1);
            starts[block + 1] = starts[block] + CountValidHeights(
                batch.Heights.AsSpan(first * batch.Width, (end - first) * batch.Width), token);
            if (token.IsCancellationRequested) return DeviceFrame.Canceled();
            if (useEncoder && block + 1 < blocks)
            {
                long offset = encoderStarts[block];
                for (int row = Math.Max(1, first); row < end; row++)
                    offset += unchecked(batch.Encoders[row] - batch.Encoders[row - 1]);
                encoderStarts[block + 1] = offset;
            }
        }
        var validCount = starts[blocks];
        if (token.IsCancellationRequested)
            return DeviceFrame.Canceled();
        if (validCount == 0)
            return new DeviceFrame { FailureMessage = "深视批处理没有有效高度点，请检查激光、曝光、扫描区域及触发设置" };

        var cloud = new PointCloud(validCount);
        // 拓扑表在遍历时逐格赋值。四个坐标列表的最终长度已知，可直接写连续缓冲区。
        var indices = GC.AllocateUninitializedArray<int>(batch.Heights.Length);
        CollectionsMarshal.SetCount(cloud.X, validCount);
        CollectionsMarshal.SetCount(cloud.Y, validCount);
        CollectionsMarshal.SetCount(cloud.Z, validCount);
        CollectionsMarshal.SetCount(cloud.I, validCount);
        void Fill(int block)
        {
            int nextPoint = starts[block], end = Row(block + 1);
            long encoderOffset = encoderStarts[block];
            var xValues = CollectionsMarshal.AsSpan(cloud.X);
            var yValues = CollectionsMarshal.AsSpan(cloud.Y);
            var zValues = CollectionsMarshal.AsSpan(cloud.Z);
            var intensities = CollectionsMarshal.AsSpan(cloud.I);
            for (int row = Row(block); row < end; row++)
            {
                if (useEncoder && row > 0)
                    encoderOffset += unchecked(batch.Encoders[row] - batch.Encoders[row - 1]);
                var y = (float)(originY + (useEncoder ? encoderOffset * encoderScale : row * yPitch));
                int offset = row * batch.Width;
                for (int column = 0; column < batch.Width; column++)
                {
                    if ((column & 4095) == 0 && token.IsCancellationRequested) return;
                    int index = offset + column;
                    var rawHeight = batch.Heights[index];
                    if (!IsValidHeight(rawHeight))
                    {
                        indices[index] = -1;
                        continue;
                    }
                    indices[index] = nextPoint;
                    xValues[nextPoint] = (float)(originX + column * batch.XPitchMm);
                    yValues[nextPoint] = y;
                    zValues[nextPoint] = (float)(rawHeight * HeightScaleMm);
                    intensities[nextPoint] = batch.Intensities == null ? 0 : batch.Intensities[index];
                    nextPoint++;
                }
            }
        }
        if (blocks == 1) Fill(0);
        else Parallel.For(0, blocks, Fill);

        if (token.IsCancellationRequested)
            return DeviceFrame.Canceled();
        cloud.OrderedGrid = new CloudPointGrid(batch.Width, batch.Height, indices);
        if (!useEncoder)
            cloud.Raster = new CloudRaster(batch.Width, batch.Height, originX, originY, batch.XPitchMm, yPitch, indices);
        return new DeviceFrame { Cloud = cloud };
    }

    /// <summary>32 位计数按模展开。重复计数表示相同的实测位置，不影响上一次非零位移的方向。</summary>
    private static string ValidateEncoderMotion(int[] counts, double originY, double scale, CancellationToken token)
    {
        int direction = 0;
        long travel = 0;
        for (int row = 1; row < counts.Length; row++)
        {
            if ((row & 1023) == 0 && token.IsCancellationRequested) return null;
            int previous = counts[row - 1], current = counts[row];
            int delta = unchecked(current - previous);
            if (delta == 0) continue;
            if (delta == int.MinValue)
                return $"深视第 {row + 1} 行编码器与上一行相差 2^31 脉冲，方向无法确定（0x{previous:X8} → 0x{current:X8}）";
            int stepDirection = Math.Sign(delta);
            if (direction != 0 && direction != stepDirection)
                return $"深视第 {row + 1} 行编码器方向反转（0x{previous:X8} → 0x{current:X8}），本次批处理要求单向扫描";
            direction = stepDirection;
            travel += delta;
        }
        if (counts.Length > 1 && direction == 0)
            return $"深视整批 {counts.Length} 行编码器计数均为 0x{counts[0]:X8}，没有测得 Y 向位移。请检查扫描运动和编码器输入";
        // 单向轨迹的首尾界定了全部 Y 坐标；原点已在公共校验中检查。
        return float.IsFinite((float)(originY + travel * scale)) ? null : "深视 Y 坐标超出有效范围，请检查原点和编码器当量";
    }

    /// <summary>SR7/SImagePro 的高度无效边界不参与几何运算；零和负高度均为有效实测值。</summary>
    private static bool IsValidHeight(int value)
        => value > -InvalidHeightBoundary && value < InvalidHeightBoundary;

    /// <summary>按块统计可用高度，向量比较与标量尾部使用完全相同的有效范围。</summary>
    private static int CountValidHeights(ReadOnlySpan<int> heights, CancellationToken token)
    {
        var upper = new Vector<int>(InvalidHeightBoundary);
        var lower = new Vector<int>(-InvalidHeightBoundary);
        var total = 0;
        while (!heights.IsEmpty && !token.IsCancellationRequested)
        {
            var block = heights[..Math.Min(heights.Length, 8192)];
            var sums = Vector<int>.Zero;
            var offset = 0;
            if (Vector.IsHardwareAccelerated)
            {
                for (; offset <= block.Length - Vector<int>.Count; offset += Vector<int>.Count)
                {
                    var values = new Vector<int>(block[offset..]);
                    // 满足两项条件的 lane 是 -1，减去掩码等于累加有效点数。
                    sums -= Vector.GreaterThan(values, lower) & Vector.LessThan(values, upper);
                }
                total += Vector.Sum(sums);
            }
            for (; offset < block.Length; offset++)
                if (IsValidHeight(block[offset])) total++;
            heights = heights[block.Length..];
        }
        return total;
    }

    /// <summary>在任何整幅分配或索引前验证维度、数组长度与坐标标定。</summary>
    private static string Validate(SsznBatchData batch, int maximumPoints, double originX, double originY,
        double yPitch, bool useEncoder, double encoderScale)
    {
        if (maximumPoints < 1 || maximumPoints > MaximumPoints)
            throw new ArgumentException($"深视最大点数须为 1..{MaximumPoints}");
        var count = (long)batch.Width * batch.Height;
        if (batch.RowsPerBatch != 0)
        {
            int rows = batch.RowsPerBatch;
            if (!useEncoder || rows is < 50 or > 15000 || batch.Height < 2 * rows || batch.Height > 65535 ||
                batch.Height % rows != 0 || (long)batch.Width * rows > maximumPoints)
                return "深视拼接数据的单批尺寸或编码器配置无效";
            maximumPoints = SsznScanAssembler.MaximumScanPoints;
        }
        if (batch.Width <= 0 || batch.Height <= 0 || count > maximumPoints)
            return $"深视批处理尺寸 {batch.Width} × {batch.Height} 无效或超过最大点数 {maximumPoints}";
        if (batch.Heights == null || batch.Heights.Length != count)
            return "深视高度数组长度与批处理尺寸不一致";
        if (batch.Intensities != null && batch.Intensities.Length != count)
            return "深视强度数组长度与批处理尺寸不一致";
        if (batch.Encoders != null && batch.Encoders.Length != batch.Height)
            return "深视编码器数组长度与批处理行数不一致";
        if (!double.IsFinite(batch.XPitchMm) || batch.XPitchMm <= 0)
            return "深视 SDK 返回的 X 点间距必须是正有限毫米值";
        if (!double.IsFinite(originX) || !double.IsFinite(originY))
            throw new ArgumentException("深视坐标原点须为有限毫米值");
        if (!double.IsFinite(yPitch) || yPitch <= 0)
            throw new ArgumentException("深视 Y 行间距须为正有限毫米值");
        if (useEncoder && (!double.IsFinite(encoderScale) || encoderScale <= 0))
            throw new ArgumentException("深视编码器毫米每脉冲须为正有限值");
        if (useEncoder && batch.Encoders == null)
            return "深视已启用编码器坐标，但本次批处理没有返回编码器数据";

        if (!float.IsFinite((float)originX) || !float.IsFinite((float)(originX + (batch.Width - 1) * batch.XPitchMm)))
            return "深视 X 坐标超出有效范围，请检查原点和采样间距";
        if (!float.IsFinite((float)originY) || (!useEncoder && !float.IsFinite((float)(originY + (batch.Height - 1) * yPitch))))
            return "深视 Y 坐标超出有效范围，请检查原点和采样间距";
        return null;
    }
}

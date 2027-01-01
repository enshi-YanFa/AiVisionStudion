using System.IO;

namespace AiVisionStudio.Services;

/// <summary>一次外部扫描内接收若干完整 SR7 批次。仅在原生回调锁内使用，失败后整次作废。</summary>
internal sealed class SsznScanAssembler
{
    internal const int MaximumScanPoints = 32_000_000;
    private readonly int _rows, _total, _limit, _step;
    private int _received, _direction, _lastNumber;
    private SsznBatchData _scan;

    internal static bool ValidRowCounts(int rows, int total) =>
        rows is >= SsznBatchSettings.MinimumRows and <= SsznBatchSettings.MaximumRows &&
        total <= 65535 && total >= 2 * rows && total % rows == 0;

    internal SsznScanAssembler(DeviceProfile profile, int rows)
    {
        profile.Validate();
        _total = profile.SsznScanRows;
        if (!ValidRowCounts(rows, _total))
            throw new InvalidDataException($"深视扫描总行数 {_total} 必须是控制器单批 {rows} 行的整数倍，至少两批");
        _rows = rows;
        _limit = profile.SsznMaxPoints;
        _step = checked((int)Math.Round(profile.SsznYPitchMm / profile.SsznEncoderMmPerPulse));
    }

    internal SsznBatchData Append(SsznBatchData part)
    {
        long total = (long)part.Width * _total;
        if (part.Width <= 0 || total > MaximumScanPoints || part.Height != _rows ||
            (long)part.Width * _rows > _limit || _received >= _total ||
            !double.IsFinite(part.XPitchMm) || part.XPitchMm <= 0)
            throw new InvalidDataException($"深视多批扫描尺寸或点数超限（{part.Width} × {_total}，最多 {MaximumScanPoints} 点）");
        int count = part.Width * _rows;
        if (part.Heights?.Length != count || part.Encoders?.Length != _rows ||
            part.Intensities != null && part.Intensities.Length != count)
            throw new InvalidDataException("深视分批数据不完整，请检查高度、强度及 32 位编码器输出");
        if (_scan == null)
        {
            _scan = new(part.Width, _total, part.XPitchMm, part.BatchNumber,
                GC.AllocateUninitializedArray<int>((int)total),
                part.Intensities == null ? null : GC.AllocateUninitializedArray<byte>((int)total), new int[_total])
                { RowsPerBatch = _rows, Receipt = part.Receipt };
        }
        else if (part.BatchNumber != unchecked(_lastNumber + 1) || part.Width != _scan.Width ||
                 part.XPitchMm != _scan.XPitchMm || (part.Intensities == null) != (_scan.Intensities == null))
            throw new InvalidDataException($"深视第 {_received / _rows + 1} 批批号不连续或采集规格已变，整次扫描无效");

        // 检查每一行，包括两批之间的交界。差分允许正反向和 32 位回绕。
        for (int i = 0; i < _rows; i++)
        {
            int row = _received + i;
            if (row != 0)
            {
                int delta = unchecked(part.Encoders[i] - _scan.Encoders[row - 1]);
                if (row == 1) _direction = Math.Sign(delta);
                if (_direction == 0 || delta != _direction * _step)
                    throw new InvalidDataException($"深视第 {row + 1} 行编码器不连续，预期每行 {_step} 脉冲，实际 {delta}");
            }
            _scan.Encoders[row] = part.Encoders[i];
        }
        // SDK 下一次回调会复用源数组，必须在回调返回前完成复制。
        int offset = _received * part.Width;
        part.Heights.CopyTo(_scan.Heights, offset);
        part.Intensities?.CopyTo(_scan.Intensities, offset);
        _received += _rows;
        _lastNumber = part.BatchNumber;
        if (_received != _total) return null;
        if (_scan.Receipt is { } first && part.Receipt is { } last)
            _scan = _scan with { Receipt = first with { CallbackMs = last.CallbackMs } };
        return _scan;
    }
}

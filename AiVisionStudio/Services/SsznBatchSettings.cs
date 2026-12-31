using System.Buffers.Binary;
using System.IO;

namespace AiVisionStudio.Services;

/// <summary>整批采集临时设置。恢复以连接时控制器的实际值为准，包括刚由流程算子写入的参数。</summary>
internal sealed class SsznBatchSettings(ISsznParameterSession session)
{
    internal const int MinimumRows = 50;
    internal const int MaximumRows = ushort.MaxValue;

    private readonly List<(int Category, int Item, byte Value)> _restore = [];

    public int Prepare(bool useEncoder)
    {
        if (Read(0x30, 0, 1)[0] != 0)
            throw new InvalidOperationException("请先将当前配方设为3D模式；2.5D模式不能当作毫米点云采集");
        var rows = BinaryPrimitives.ReadUInt16LittleEndian(Read(0, 0x0a, 2));
        if (rows < MinimumRows)
            throw new InvalidOperationException($"深视批处理行数为 {rows}，至少需要 {MinimumRows} 行，请设置实际扫描行数");
        if (useEncoder && Read(0x30, 8, 1)[0] != 0)
            throw new NotSupportedException("当前采集适配使用32位编码器，请把编码器数据类型设为32bit，或使用已标定的固定行距");

        SetTemporary(0, 3, 1);      // 开启批处理。
        SetTemporary(0, 0x10, 0);   // 关闭循环，避免下一件覆盖本批。
        SetTemporary(0, 0x11, 0);   // 关闭分段缓存，一次回调整批。
        if (Read(0x30, 2, 1)[0] != 0) SetTemporary(0x30, 1, 0); // 关闭16位压缩后才能改数据格式。
        SetTemporary(0x30, 2, 0);   // 32位保留10nm原始高度单位。
        return rows;
    }

    private byte[] Read(int category, int item, int size)
    {
        var bytes = new byte[size];
        SsznNativeApi.Check(session.GetSetting(Sszn3DService.CurrentRecipe, category, item, 0, bytes),
            $"读取当前配方参数 {category:X2}/{item:X2}");
        return bytes;
    }

    private void SetTemporary(int category, int item, byte value)
    {
        var previous = Read(category, item, 1)[0];
        if (previous == value) return;
        _restore.Add((category, item, previous));
        SetAndVerify(category, item, value);
    }

    private void SetAndVerify(int category, int item, byte value)
    {
        SsznNativeApi.Check(session.SetSetting(Sszn3DService.WorkingMemory, Sszn3DService.CurrentRecipe, category, item, 0, [value]),
            $"设置临时批处理参数 {category:X2}/{item:X2}");
        if (Read(category, item, 1)[0] != value)
            throw new IOException($"深视参数 {category:X2}/{item:X2} 回读不一致");
    }

    /// <summary>按逆序恢复，先还原16位通信再恢复压缩。某项失败时仍尝试恢复其余参数。</summary>
    public void Restore(List<string> failures)
    {
        for (int index = _restore.Count - 1; index >= 0; index--)
        {
            var (category, item, value) = _restore[index];
            try { SetAndVerify(category, item, value); }
            catch (Exception error) { failures.Add($"恢复 {category:X2}/{item:X2} 失败：{error.Message}"); }
        }
    }
}

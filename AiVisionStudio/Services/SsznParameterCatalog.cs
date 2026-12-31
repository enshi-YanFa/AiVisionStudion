using System.Buffers.Binary;
using System.Globalization;
using System.IO;

namespace AiVisionStudio.Services;

/// <summary>控制器参数的原始整数与操作员可读的档位名称。</summary>
public sealed record SsznParameterOption(int Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>SR7Link 参数地址、目标、数值约束及传输格式。配方保存 Key 和原始整数。</summary>
public sealed class SsznParameterDefinition
{
    internal SsznParameterDefinition(string key, string name, int category, int item, int size, bool perHead,
        int minimum, int maximum, string description, SsznParameterOption[] options)
    {
        Key = key;
        Name = name;
        Category = category;
        Item = item;
        Size = size;
        PerHead = perHead;
        Minimum = minimum;
        Maximum = maximum;
        Description = description;
        Options = Array.AsReadOnly(options);
    }

    public string Key { get; }
    public string Name { get; }
    public int Category { get; }
    public int Item { get; }
    public int Size { get; }
    public bool PerHead { get; }
    public int Minimum { get; }
    public int Maximum { get; }
    public string Description { get; }
    public IReadOnlyList<SsznParameterOption> Options { get; }
    public override string ToString() => Name;

    /// <summary>在建立连接前校验原始写入值；离散档位拒绝范围内的空号。</summary>
    public void Validate(int value)
    {
        if (Options.Count > 0 && !Options.Any(option => option.Value == value))
            throw new ArgumentOutOfRangeException(nameof(value), value,
                $"{Name}须选择有效档位（{string.Join("、", Options.Select(option => option.Value))}）");
        if (value < Minimum || value > Maximum)
            throw new ArgumentOutOfRangeException(nameof(value), value, $"{Name}的范围为 {Minimum} 至 {Maximum}");
    }

    /// <summary>厂家协议按项指定 1、2 或 4 个字节，采用无符号小端编码。</summary>
    public byte[] Encode(int value)
    {
        Validate(value);
        var buffer = new byte[Size];
        switch (Size)
        {
            case 1: buffer[0] = checked((byte)value); break;
            case 2: BinaryPrimitives.WriteUInt16LittleEndian(buffer, checked((ushort)value)); break;
            case 4: BinaryPrimitives.WriteUInt32LittleEndian(buffer, checked((uint)value)); break;
            default: throw new InvalidOperationException($"{Name}的通信字节数无效");
        }
        return buffer;
    }

    /// <summary>读取控制器的实际值，保留新固件可能返回的未知档位，供界面诊断。</summary>
    public int Decode(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length != Size)
            throw new InvalidDataException($"{Name}回读字节数应为 {Size}，实际为 {buffer.Length}");
        return Size switch
        {
            1 => buffer[0],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(buffer),
            4 => checked((int)BinaryPrimitives.ReadUInt32LittleEndian(buffer)),
            _ => throw new InvalidOperationException($"{Name}的通信字节数无效")
        };
    }

    public string Format(int value)
    {
        var option = Options.FirstOrDefault(x => x.Value == value);
        return option == null ? value.ToString(CultureInfo.InvariantCulture) : $"{option.Label}（{value}）";
    }
}

/// <summary>厂家设置对话框的 26 项，通信地址和约束依据 SR 系列通信库手册的 SetSetting 参数表。</summary>
public static class SsznParameterCatalog
{
    private static SsznParameterOption[] Labels(params string[] labels) =>
        labels.Select((label, index) => new SsznParameterOption(index, label)).ToArray();

    private static SsznParameterOption[] Points(params int[] counts) =>
        counts.Select(count => new SsznParameterOption(count, count == 1 ? "关闭" : $"{count} 点")).ToArray();

    private static SsznParameterOption[] Averages(params int[] counts) =>
        counts.Select(count => new SsznParameterOption(count, $"{count} 次")).ToArray();

    private static SsznParameterDefinition Choice(string key, string name, int category, int item,
        SsznParameterOption[] options, bool perHead = false, int size = 1, string description = "") =>
        new(key, name, category, item, size, perHead, options.Min(x => x.Value), options.Max(x => x.Value), description, options);

    private static SsznParameterDefinition Range(string key, string name, int category, int item, int size,
        int minimum, int maximum, bool perHead = false, string description = "") =>
        new(key, name, category, item, size, perHead, minimum, maximum, description, []);

    public static IReadOnlyList<SsznParameterDefinition> All { get; } = Array.AsReadOnly<SsznParameterDefinition>(
    [
        Choice("TRIG_MODE", "触发模式", 0x00, 0x01, Labels("连续触发", "外部触发", "编码器触发"),
            description: "控制每条轮廓的采样触发方式。整批启动方式在采集设备配置中选择。"),
        Range("SAMPLED_CYCLE", "采样周期", 0x00, 0x02, 4, 10, 67000,
            description: "填入厂家 SDK 的原始整数值。"),
        Choice("BATCH_ON_OFF", "批处理开关", 0x00, 0x03, Labels("关闭", "开启")),
        Choice("ENCODER_TYPE", "编码器类型", 0x00, 0x0B, Labels("单端", "差分")),
        Choice("ENCODER_INPUTMODE", "编码器输入模式", 0x00, 0x07,
            Labels("1 相 1 递增", "2 相 1 递增", "2 相 2 递增", "2 相 4 递增")),
        Range("REFINING_POINTS", "细化点数", 0x00, 0x09, 2, 1, 10000, description: "编码器触发间隔。"),
        Range("BATCH_POINT", "批处理点数", 0x00, 0x0A, 2, SsznBatchSettings.MinimumRows, SsznBatchSettings.MaximumRows,
            description: "单批轮廓行数。实际可用行数取决于控制器、传感头系列、X 测量范围和软件配置的单批最大点数。"),
        Choice("CYCLICAL_PATTERN", "循环模式", 0x00, 0x10, Labels("关闭", "开启")),
        Choice("SEGMENT_BUFER", "分段存储", 0x00, 0x11, Labels("关闭", "开启")),
        Choice("BATCH_OUTPUT", "批处理输出", 0x00, 0x21, Labels("轮廓和亮度", "仅轮廓")),
        Choice("Z_MEASURING_RANGE", "Z方向测量范围(仅SR8020/SR8060)", 0x01, 0x03,
            Labels("840 µm", "768 µm", "512 µm", "384 µm", "256 µm", "192 µm", "128 µm", "96 µm", "64 µm", "48 µm", "32 µm"),
            description: "此项仅适用于 SR8020 和 SR8060。"),
        Choice("SENSITIVITY", "感光灵敏度", 0x01, 0x05,
            Labels("高精度", "高动态范围 1", "高动态范围 2", "高动态范围 3", "高动态范围 4", "自定义高动态"), perHead: true),
        Choice("EXP_TIME", "曝光时间", 0x01, 0x06,
            Labels("10 µs", "15 µs", "30 µs", "60 µs", "120 µs", "240 µs", "480 µs", "960 µs", "1920 µs", "2400 µs", "4900 µs", "9800 µs"), perHead: true),
        Choice("LIGHT_CONTROL", "光亮控制", 0x01, 0x0B, Labels("自动", "手动"), perHead: true),
        Range("LIGHT_MAX", "激光亮度上限", 0x01, 0x0C, 1, 1, 99, perHead: true),
        Range("LIGHT_MIN", "激光亮度下限", 0x01, 0x0D, 1, 1, 99, perHead: true),
        Range("PEAK_SENSITIVITY", "峰值灵敏度", 0x01, 0x0F, 1, 1, 5, perHead: true),
        Choice("PEAK_SELECT", "峰值选择", 0x01, 0x11,
            Labels("标准", "近端", "远端", "置为无效数据", "连续", "胶水 1", "胶水 2"), perHead: true),
        Choice("X_SAMPLING", "X轴压缩设定", 0x02, 0x02,
            [new(1, "关闭"), new(2, "2 倍"), new(4, "4 倍"), new(8, "8 倍"), new(16, "16 倍")],
            description: "仅在 3D 模式下可设置。"),
        Choice("FILTER_X_MEDIAN", "X轴中位数滤波", 0x02, 0x0A, Points(1, 3, 5, 7, 9), perHead: true),
        Choice("FILTER_X_SMOOTH", "X轴平滑滤波", 0x02, 0x0B, Averages(1, 2, 4, 8, 16, 32, 64), perHead: true),
        Choice("FILTER_Y_MEDIAN", "Y轴中位数滤波", 0x02, 0x0C, Points(1, 3, 5, 7, 9), perHead: true),
        Choice("FILTER_Y_SMOOTH", "Y轴平滑滤波", 0x02, 0x0D, Averages(1, 2, 4, 8, 16, 32, 64, 128, 256), perHead: true, size: 2),
        Choice("CHANGE_3D_25D", "3D/2.5D切换", 0x30, 0x00, Labels("3D", "2.5D"),
            description: "切换到 2.5D 后，控制器将 X 轴压缩设定恢复为默认值。"),
        Choice("DATA_COMMUNICATION_COMPRESS", "数据通讯压缩", 0x30, 0x01, Labels("关闭", "开启"),
            description: "在 3D 模式和 16 bit 通讯数据类型下可设置压缩。"),
        Choice("DATA_COMMUNICATION_DATATYPE", "数据通讯数据类型", 0x30, 0x02, Labels("32 bit", "16 bit"))
    ]);

    public static SsznParameterDefinition Get(string key)
    {
        var parameter = All.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase) || x.Name == key);
        return parameter ?? throw new ArgumentException($"未知深视参数“{key}”，请重新选择参数项", nameof(key));
    }
}

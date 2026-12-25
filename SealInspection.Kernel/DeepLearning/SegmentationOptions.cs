using System.Globalization;

namespace SealInspection.DeepLearning;

/// <summary>单次分割的阈值和 NG 规则，无需重新加载模型。</summary>
public sealed class SegmentationOptions
{
    public float? MinConfidence { get; }
    // 缺少此字段的旧配方按所有非背景类别判定。新配方明确留空，只推理。
    public IReadOnlySet<int>? DefectClassIds { get; }
    public bool JudgmentApplied => DefectClassIds is not { Count: 0 };

    public SegmentationOptions(double? minConfidence, string? defectClassIds = null)
    {
        if (minConfidence is double value && (!double.IsFinite(value) || value < 0 || value > 1))
            throw new ArgumentOutOfRangeException(nameof(minConfidence), "类别置信度阈值必须在 0 到 1 之间");
        MinConfidence = (float?)minConfidence;
        DefectClassIds = defectClassIds == null ? null : ParseClassIds(defectClassIds);
    }

    private static IReadOnlySet<int> ParseClassIds(string text)
    {
        var ids = new HashSet<int>();
        if (string.IsNullOrWhiteSpace(text)) return ids;
        foreach (var part in text.Split([',', '，'], StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id < 1)
                throw new FormatException("NG 类别 ID 请填写用逗号分隔的正整数，0 为背景");
            ids.Add(id);
        }
        return ids;
    }

    public void ValidateClassIds(int labelCount)
    {
        if (DefectClassIds == null) return;
        foreach (int id in DefectClassIds)
            if (id >= labelCount)
                throw new FormatException($"配置文件未声明 NG 类别 ID {id}，可用范围为 1 到 {labelCount - 1}");
    }
}

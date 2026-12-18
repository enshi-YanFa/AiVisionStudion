using System.Globalization;
using AiVisionStudio.Algorithm;

namespace AiVisionStudio.Services;

/// <summary>两班和三班按交接时间连续轮班，单班按起止时间归档。区间含开始、不含结束。</summary>
internal sealed record ArchiveSchedule(string Mode, TimeOnly First, TimeOnly Second, TimeOnly Third)
{
    public const string Default = "白班 08:00 17:00";
    public static bool IsFolder(string name) => name is "白班" or "中班" or "夜班" or "班外";

    public static string Legacy(int day, int night) =>
        FormattableString.Invariant($"两班倒 {day:D2}:00 {night:D2}:00");

    public static ArchiveSchedule Read(ParamBag parameters)
    {
        if (parameters.Has("Shift Schedule"))
            return Parse(parameters.TextValue("Shift Schedule"), allowLegacy: true);
        return Parse(parameters.Has("Day Start Hour") || parameters.Has("Night Start Hour")
            ? Legacy(parameters.Int("Day Start Hour", 8), parameters.Int("Night Start Hour", 20)) : Default);
    }

    public static ArchiveSchedule Parse(string value, bool allowLegacy = false)
    {
        var parts = (value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0 && parts[0] == "仅白班") parts[0] = "白班";
        // Read existing night-only projects without offering the retired mode for new edits.
        if (parts.Length == 0 || (parts[0] is not ("白班" or "两班倒" or "三班倒") && !(allowLegacy && parts[0] == "仅夜班")) ||
            parts.Length != (parts[0] == "三班倒" ? 4 : 3))
            throw new ArgumentException("请设置班次模式及对应的交接时间");
        TimeOnly ReadTime(int index)
        {
            if (TimeOnly.TryParseExact(parts[index], "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                return time;
            throw new ArgumentException("请按 24 小时制填写时间，例如 08:30 或 23:45");
        }
        var first = ReadTime(1);
        var second = ReadTime(2);
        var third = parts.Length == 4 ? ReadTime(3) : default;
        if (first == second) throw new ArgumentException("两个时间不能相同");
        if (parts[0] == "三班倒" && !second.IsBetween(first, third))
            throw new ArgumentException("请在 24 小时内按白班、中班、夜班的顺序设置三个不同的交接时间");
        return new ArchiveSchedule(parts[0], first, second, third);
    }

    public TimeOnly DayStart => Mode == "仅夜班" ? Second : First;

    public string At(DateTimeOffset localTime)
    {
        var time = TimeOnly.FromDateTime(localTime.DateTime);
        bool inFirst = time.IsBetween(First, Second);
        return Mode switch
        {
            "白班" => inFirst ? "白班" : "班外",
            "仅夜班" => inFirst ? "夜班" : "班外",
            "三班倒" => inFirst ? "白班" : time.IsBetween(Second, Third) ? "中班" : "夜班",
            _ => inFirst ? "白班" : "夜班"
        };
    }

    public override string ToString() => Mode == "三班倒"
        ? FormattableString.Invariant($"{Mode} {First:HH:mm} {Second:HH:mm} {Third:HH:mm}")
        : FormattableString.Invariant($"{Mode} {First:HH:mm} {Second:HH:mm}");
}

using System.Collections;
using System.Globalization;
using AiVisionStudio.Algorithm;

namespace AiVisionStudio.Services;

internal sealed class LoopCursor
{
    private readonly long first;
    private readonly int step = 1;
    private readonly long count;
    private readonly object[] items;
    private long offset;

    public LoopCursor(ParamBag parameters)
    {
        var method = parameters.Str("Method", "Start To End");
        switch (method)
        {
            case "Start To End":
            case "End To Start":
                var start = ReadInt(parameters, "Start Value", 0);
                var end = ReadInt(parameters, "End Value", 3);
                first = method == "Start To End" ? start : end;
                step = method == "Start To End" ? 1 : -1;
                count = (long)end - start + 1;
                break;
            case "Iterate Array":
                if (parameters.Raw("Array") is not IList list)
                    throw new ArgumentException("遍历数组需要数组输入");
                items = list.Cast<object>().ToArray();
                count = items.Length;
                break;
            case "Infinite":
                count = long.MaxValue;
                break;
            default:
                throw new ArgumentException("未知循环方式：" + method);
        }
    }

    private static int ReadInt(ParamBag parameters, string key, int fallback)
    {
        var raw = parameters.Raw(key) ?? fallback;
        if (!int.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int number))
            throw new ArgumentException(key + " 必须为整数");
        return number;
    }

    public bool HasValue => offset < count;
    public string Progress => count == long.MaxValue ? $"第 {offset + 1} 次" : $"第 {offset + 1} / {count} 次";
    public long Index => first + step * offset;
    public object Value => items == null ? Index : items[(int)offset];
    public void Advance() => offset++;
}

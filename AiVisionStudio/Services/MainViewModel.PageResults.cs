using System.Globalization;

namespace AiVisionStudio.Services;

public sealed record PageResult(string Label, string Value, string Unit);

internal sealed record PageResultField(string Operation, string Output, string Label, string Unit, int Digits,
    bool Signed, string TrueText, string FalseText)
{
    public PageResult Read(object value)
    {
        string text;
        if (value is bool flag)
        {
            text = flag ? TrueText : FalseText;
            if (string.IsNullOrEmpty(text)) text = flag.ToString();
        }
        else if (value is float or double or decimal)
        {
            var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            text = double.IsFinite(number) ? number.ToString("F" + Digits, CultureInfo.InvariantCulture) : "";
            if (Signed && number > 0 && text.Length != 0) text = "+" + text;
        }
        else
            text = Convert.ToString(value, CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(text) ? new(Label, "—", "") : new(Label, text, Unit);
    }
}

public partial class MainViewModel
{
    public IReadOnlyList<PageResult> PageResults { get; private set; } = [];

    // Read the completed operator snapshots, including their failure status. Persistent globals
    // can still contain the previous scan while the next scan is loading or stopped at a breakpoint.
    private void RefreshPageResults(bool clear = false)
    {
        var fields = SelectedProgram?.PageResultFields;
        if (fields is not { Count: > 0 } && PageResults.Count == 0) return;
        var current = fields?.Select(field =>
        {
            object value = !clear && LastOpOutputs.TryGetValue(field.Operation, out var output)
                ? output.Get(field.Output) : null;
            return field.Read(value);
        }).ToArray() ?? [];
        if (PageResults.SequenceEqual(current)) return;
        PageResults = current;
        OnPropertyChanged(nameof(PageResults));
    }
}

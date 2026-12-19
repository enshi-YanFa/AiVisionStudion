using System.Globalization;
using AiVisionStudio.Algorithm;
using AiVisionStudio.Models;

namespace AiVisionStudio.Services;

public sealed record PageResult(string Label, string Value, string Unit);
public sealed record InspectionReadout(string Decision, string Progress, string Detail);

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
    public InspectionReadout InspectionDisplay { get; private set; }
    // Only hold the scalar summary, never a frame or the runtime's mutable output dictionary.
    private VarPool _lastShotSummary;
    private readonly SortedDictionary<int, string> _ngFiles = new();
    private string _currentShotReport;
    private string _previousPartReport;
    private string _lastShotFault;

    private void SetInspectionDisplay(InspectionReadout value)
    {
        if (InspectionDisplay == value) return;
        InspectionDisplay = value;
        OnPropertyChanged(nameof(InspectionDisplay));
    }

    private string ShotReport(VarPool shot)
    {
        var lines = new List<string>
        {
            $"工件 {shot.Get("Part")}　整件 {shot.Get("Part Result")}　已完成 {shot.Get("Count")} 拍"
        };
        void Add(string key, string label)
        {
            if (shot.Get(key) is string text && !string.IsNullOrWhiteSpace(text)) lines.Add($"{label}　{text}");
        }
        Add("Missing", "待拍");
        Add("NG Positions", "不合格拍位");
        Add("Defects", "缺件明细");
        if (shot.Get("Position") is int pos)
        {
            if (shot.Get("NG Path") is string path && path.Length > 0) _ngFiles[pos] = path;
            else if (shot.Get("Warning") is true) _ngFiles[pos] = "存档异常，请查看日志";
            else _ngFiles.Remove(pos);
        }
        var timing = new List<string>();
        foreach (var (key, label) in new[] { ("Capture Ms", "采集"), ("Process Ms", "处理"), ("Elapsed Ms", "整件累计") })
            if (shot.Get(key) is double ms) timing.Add($"{label} {ms:0.0} ms");
        if (timing.Count > 0) lines.Add($"第 {shot.Get("Position")} 拍　" + string.Join("　", timing));
        foreach (var (position, file) in _ngFiles) lines.Add($"第 {position} 拍存档　{file}");
        return string.Join(Environment.NewLine, lines);
    }

    private void RefreshShotDisplay(InspectionCycle cycle, VarPool request, VarPool output)
    {
        var session = cycle.Multi;
        var part = session.CurrentPart;
        var position = request?.Get("Position");
        bool fault = ExecutionFailureCount > 0 || session.ErrorCode != 0;
        if (_lastShotSummary != null && !Equals(_lastShotSummary.Get("Part"), part))
        {
            if (_lastShotSummary.Get("Completed") is true)
                _previousPartReport = _currentShotReport;
            _currentShotReport = null;
            _ngFiles.Clear();
            _lastShotSummary = null;
        }
        if (part == 0) _previousPartReport = null;
        if (ExecutionFailureCount > 0)
            _lastShotFault = cycle.Message ?? Operations.FirstOrDefault(op => op.IsFail)?.ErrorMessage;
        if (!fault) _lastShotFault = null;
        if (!fault && !ReferenceEquals(_lastShotSummary, output) && output?.Get("Part") is int id && id == part &&
            output.Get("Count") is int && output.Get("Completed") is bool)
        {
            _lastShotSummary = output;
            _currentShotReport = ShotReport(output);
        }

        var shot = _lastShotSummary;
        var decision = fault ? "异常" : session.Pending || shot?.Get("Completed") is not true
            ? "未完成" : shot.Get("Part Result")?.ToString() ?? "未完成";
        var message = cycle.Message ?? session.Message ?? "";
        var progress = part > 0 ? $"工件 {part}" : "等待工件";
        if (fault) progress += session.ErrorCode == 0 ? $"　{message}" : $"　异常码 {session.ErrorCode}　{message}";
        else if (session.WaitWarning) progress = message;
        else if (session.Pending) progress += $"　第 {position} 拍　{(IsExecutionPaused ? "已暂停" : "检测中")}";
        else if (shot != null)
            progress += $"　第 {shot.Get("Position")} 拍 {(shot.Get("Result") is true ? "OK" : "NG")}　已检 {shot.Get("Count")}/{request?.Get("Shots")} 拍";
        else progress += $"　{message}";
        var detail = new List<string>();
        if (!string.IsNullOrWhiteSpace(message)) detail.Add(message);
        if (!string.IsNullOrWhiteSpace(_lastShotFault) && _lastShotFault != message) detail.Add(_lastShotFault);
        if (shot != null) detail.Add((fault || session.Pending ? "上次有效记录　" : "") + _currentShotReport);
        if (_previousPartReport != null) detail.Add("上一件记录　" + _previousPartReport);
        SetInspectionDisplay(new(decision, progress, string.Join(Environment.NewLine, detail)));
    }

    // Read the completed operator snapshots, including their failure status. Persistent globals
    // can still contain the previous scan while the next scan is loading or stopped at a breakpoint.
    private void RefreshPageResults(bool clear = false)
    {
        var fields = SelectedProgram?.PageResultFields;
        var trigger = Operations.FirstOrDefault();
        var cycle = _engine.Context.Inspection;
        bool multi = !clear && trigger?.Driver == MultiShotSession.Trigger && cycle?.Multi != null;
        if (multi)
        {
            var summary = Operations.LastOrDefault(op => op.Enabled && op.Driver == MultiShotSession.Summary);
            LastOpOutputs.TryGetValue(trigger.Uuid, out var request);
            VarPool output = null;
            if (summary?.State == OpState.Ok) LastOpOutputs.TryGetValue(summary.Uuid, out output);
            if (output?.Get("Part Result") is "NG") summary.JudgmentFailed = true;
            RefreshShotDisplay(cycle, request, output);
        }
        else
        {
            _lastShotSummary = null;
            _ngFiles.Clear();
            _currentShotReport = _previousPartReport = _lastShotFault = null;
            SetInspectionDisplay(null);
        }
        if (fields is not { Count: > 0 } && PageResults.Count == 0) return;
        var current = fields?.Select(field =>
        {
            object value = !clear && LastOpOutputs.TryGetValue(field.Operation, out var output)
                ? output.Get(field.Output) : null;
            if (multi && field.Operation == cycle.Multi.SummaryId)
                value = field.Output == "Part Result" ? InspectionDisplay.Decision : _lastShotSummary?.Get(field.Output);
            if (multi && field.Operation == trigger.Uuid && field.Output == "Response")
                value = cycle.Message ?? value;
            if (!clear && ExecutionFailureCount > 0 && field.Output == "Part Result") value = "异常";
            return field.Read(value);
        }).ToArray() ?? [];
        if (!multi && !clear && fields?.FirstOrDefault(f => f.Output == "Part Result") is { } result)
        {
            if (ExecutionFailureCount > 0 && Operations.FirstOrDefault(op => op.IsFail) is { } failed)
                SetInspectionDisplay(new("异常", failed.Name, failed.ErrorMessage));
            else if (LastOpOutputs.TryGetValue(result.Operation, out var report) && report.Get(result.Output) is string state)
            {
                if (state == "NG" && Operations.FirstOrDefault(op => op.Uuid == result.Operation) is { } step)
                    step.JudgmentFailed = true;
                var counts = fields.Where(f => f.Output is "Count" or "Targets" or "Missing")
                    .Select(f => f.Read(report.Get(f.Output))).Select(v => $"{v.Label} {v.Value}");
                SetInspectionDisplay(new(state, string.Join("　", counts),
                    string.Join(Environment.NewLine, current.Select(v => $"{v.Label}　{v.Value}"))));
            }
        }
        if (PageResults.SequenceEqual(current)) return;
        PageResults = current;
        OnPropertyChanged(nameof(PageResults));
    }
}

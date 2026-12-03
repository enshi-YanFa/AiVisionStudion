using System.Windows;

namespace AiVisionStudio.Models;

public partial class Operation
{
    private string configuration = "", targetWarning = "", runtimeSummary = "";
    public string RowSummary => preflightMessage.Length > 0 ? preflightMessage : targetWarning.Length > 0 ? targetWarning
        : IsFail && !string.IsNullOrEmpty(ErrorMessage) ? ErrorMessage
        : runtimeSummary.Length > 0 ? runtimeSummary : configuration;
    public bool HasTargetWarning => targetWarning.Length > 0 || preflightMessage.Length > 0;
    private IReadOnlyList<string> failureReasons = [];
    public IReadOnlyList<string> FailureReasons
    {
        get => failureReasons;
        internal set
        {
            if (failureReasons.Count == 0 && value.Count == 0) return;
            failureReasons = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasFailureDetails));
            OnPropertyChanged(nameof(FailureDetailsLabel));
        }
    }
    public bool HasFailureDetails => failureReasons.Count > 1;
    public string FailureDetailsLabel => $"查看 {failureReasons.Count} 项未通过条件";
    private string preflightMessage = "";
    internal string PreflightMessage
    {
        set { preflightMessage = value; OnPropertyChanged(nameof(RowSummary)); OnPropertyChanged(nameof(HasTargetWarning)); }
    }
    private bool judgmentFailed;
    public bool JudgmentFailed
    {
        get => judgmentFailed;
        internal set { if (judgmentFailed == value) return; judgmentFailed = value; OnPropertyChanged(); }
    }
    internal string RuntimeSummary
    {
        get => runtimeSummary;
        set
        {
            if (string.IsNullOrEmpty(value)) { JudgmentFailed = false; FailureReasons = []; }
            if (runtimeSummary == value) return;
            runtimeSummary = value ?? "";
            OnPropertyChanged(nameof(RowSummary));
        }
    }
    internal void SetConfiguration(string summary, string warning)
    {
        if (configuration == summary && warning == targetWarning) return;
        configuration = summary;
        targetWarning = warning;
        OnPropertyChanged(nameof(RowSummary));
        OnPropertyChanged(nameof(HasTargetWarning));
    }

    internal int BlockEnd { get; set; } = -1;
    internal bool Folded { get; set; }
    public int RowNumber { get; private set; }
    public bool IsBlockStart => BlockEnd > Index;
    public string FoldGlyph => Folded ? "▸" : "▾";
    public Thickness NestMargin { get; private set; }
    public Thickness GuideThickness { get; private set; }
    public bool HiddenInBlock { get; private set; }
    internal void SetLayout(int depth, bool hidden, int row)
    {
        NestMargin = new Thickness(depth * 12, 0, 0, 0);
        GuideThickness = new Thickness(depth > 0 ? 1 : 0, 0, 0, 0);
        HiddenInBlock = hidden;
        RowNumber = row;
        OnPropertyChanged(nameof(RowNumber));
        OnPropertyChanged(nameof(IsBlockStart));
        OnPropertyChanged(nameof(FoldGlyph));
        OnPropertyChanged(nameof(NestMargin));
        OnPropertyChanged(nameof(GuideThickness));
        OnPropertyChanged(nameof(HiddenInBlock));
    }
}

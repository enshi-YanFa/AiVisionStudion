using System.Collections.ObjectModel;
using AiVisionStudio.Models;

namespace AiVisionStudio.Services;

public partial class MainViewModel
{
    // 运行指针和参数编辑器共用 SelectedOperation。右下角只跟踪用户点过的实例。
    private ProgramModel _pinnedProgram;
    private Operation _pinnedOperation;
    private bool _pinnedOutputPending;
    private string _pinnedStatus = "";
    public ObservableCollection<VarRow> PinnedOutputs { get; } = new();
    public string PinnedOutputHint { get; private set; } = "单击运行列表中的算子查看输出";
    public string PinnedOutputTitle { get; private set; } = "";

    private void UpdatePinnedTitle()
    {
        var title = "";
        if (_pinnedOperation != null)
        {
            var step = _pinnedOperation.RowNumber;
            if (step == 0) step = _pinnedProgram.Operations.IndexOf(_pinnedOperation) + 1;
            var program = Programs.Count > 1 ? $"  ·  {_pinnedProgram.Name}" : "";
            title = $"第 {step} 步  ·  {_pinnedOperation.Name}{program}    {_pinnedStatus}";
        }
        if (title == PinnedOutputTitle) return;
        PinnedOutputTitle = title;
        OnPropertyChanged(nameof(PinnedOutputTitle));
    }

    internal bool PinOperationOutputs(Operation op)
    {
        if (op == _pinnedOperation || (op != null && !Operations.Contains(op))) return false;
        _pinnedOperation = op;
        _pinnedProgram = op == null ? null : SelectedProgram;
        PinnedOutputs.Clear();
        _pinnedOutputPending = op != null && IsRunning;
        if (_pinnedOutputPending)
            SetPinnedStatus("等待输出", "正在运行，等待输出…");
        else
            RefreshPinnedOutputs();
        return true;
    }

    private void SetPinnedStatus(string status, string hint)
    {
        _pinnedStatus = status;
        UpdatePinnedTitle();
        if (PinnedOutputHint == hint) return;
        PinnedOutputHint = hint;
        OnPropertyChanged(nameof(PinnedOutputHint));
    }

    // 仅在用户点击或完整结果发布时读输出池，不随运行列表的自动选中反复重建。
    private void RefreshPinnedOutputs(IEnumerable<VarRow> snapshot = null)
    {
        _pinnedOutputPending = false;
        var op = _pinnedOperation;
        if (op == null)
        {
            SetPinnedStatus("", "单击运行列表中的算子查看输出");
            return;
        }
        if (!op.Enabled || op.State == OpState.Disabled)
        {
            PinnedOutputs.Clear();
            SetPinnedStatus("已禁用", "此算子已禁用");
            return;
        }
        // 局部测试或运行其他程序时，本轮可能没有执行被查看的算子。
        if (op.State == OpState.None && PinnedOutputs.Count > 0)
        {
            SetPinnedStatus("上次输出", "");
            return;
        }
        VarRow.UpdateRows(PinnedOutputs, snapshot ?? ReadOutputRows(op));
        var status = ResultFor(op, PinnedOutputs.Count > 0);
        if (!string.IsNullOrWhiteSpace(op.RowSummary)) status += "    " + op.RowSummary;
        SetPinnedStatus(status, op.State switch
        {
            OpState.Fail => $"运行失败  {op.ErrorMessage}",
            OpState.Ok => "此算子没有输出参数",
            _ => "运行或测试此算子后可查看输出"
        });
    }

    private void ReconcilePinnedOperation()
    {
        if (_pinnedOperation == null) return;
        if (Programs.Contains(_pinnedProgram) && _pinnedProgram.Operations.Contains(_pinnedOperation))
        {
            UpdatePinnedTitle();
            return;
        }
        // 撤销、重做会重建对象。只按工程内的唯一标识恢复，绝不按行号或名称猜测。
        var id = _pinnedOperation.Uuid;
        var owner = Programs.FirstOrDefault(p => p.Operations.Any(op => op.Uuid == id));
        if (owner == null) { PinOperationOutputs(null); return; }
        _pinnedProgram = owner;
        _pinnedOperation = owner.Operations.First(op => op.Uuid == id);
        RefreshPinnedOutputs();
    }
}

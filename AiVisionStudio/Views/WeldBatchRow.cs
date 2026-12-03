using System.ComponentModel;
using System.IO;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

/// <summary>批量列表的一行：持有输入快照和最近一次检测结果，不持有图像缓冲区。</summary>
public sealed class WeldBatchRow(WeldBatchItem item) : INotifyPropertyChanged
{
    public WeldBatchItem Item { get; set; } = item;
    public string Name => Item.Name;
    public string Mode => Item.Mode == "Joint" ? "2D + 3D" : Item.Mode;
    public string Photo => Path.GetFileName(Item.PhotoFile);
    public string Scan => Path.GetFileName(Item.ScanFile);
    public string Recipe => Path.GetFileName(Item.ProjectPath);
    public string State { get; private set; } = "待检测";
    public int Cycle { get; private set; }
    public string Counts { get; private set; } = "—";
    public string Time { get; private set; } = "—";
    public WeldBatchResult Result { get; private set; }
    public event PropertyChangedEventHandler PropertyChanged;

    /// <summary>输入或结果整体替换后，一次刷新所有派生显示属性。</summary>
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    /// <summary>记录当前轮次与结果；等待状态会清除上一轮的耗时和候选数。</summary>
    public void Update(string state, int cycle = 0, WeldBatchResult result = null)
    {
        State = state;
        Cycle = cycle;
        Result = result;
        Counts = result == null ? "—" : $"{result.AppearanceCount} / {result.GeometryCount}";
        Time = result == null ? "—" : $"{result.ElapsedMs:F0}";
        Refresh();
    }
}

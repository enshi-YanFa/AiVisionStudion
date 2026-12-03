using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

/// <summary>编辑独立数组草稿；取消不会修改调用方的变量。</summary>
public sealed partial class ArrayVariableWindow : Window
{
    public sealed class Cell
    {
        public string Value { get; set; } = "";
    }

    private readonly string _type;
    private readonly ObservableCollection<Cell> _rows = new();
    public ObservableCollection<Cell> Rows => _rows;
    public string Result { get; private set; }

    public ArrayVariableWindow(string type, string value)
    {
        _type = type;
        InitializeComponent();
        Title = "数组编辑 · " + type;
        WindowScreenBehavior.Attach(this);
        foreach (var item in (List<object>)GlobalValue.Parse(type, value))
            _rows.Add(new Cell { Value = GlobalValue.Text(item) });
    }

    /// <summary>先提交当前单元格和行，后续增删、排序和保存均使用已提交值。</summary>
    private bool CommitGrid()
    {
        return _grid.CommitEdit(DataGridEditingUnit.Cell, true)
            && _grid.CommitEdit(DataGridEditingUnit.Row, true);
    }

    /// <summary>追加一个符合当前元素类型的默认值，并滚动到新行。</summary>
    private void OnAdd(object sender, RoutedEventArgs e)
    {
        if (!CommitGrid()) return;
        var row = new Cell { Value = _type == "string[]" ? "" : _type == "bool[]" ? "false" : "0" };
        _rows.Add(row);
        _grid.SelectedItem = row;
        _grid.ScrollIntoView(row);
    }

    /// <summary>删除已选行，不触及调用方尚未确认的数组。</summary>
    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if (CommitGrid() && _grid.SelectedItem is Cell cell)
            _rows.Remove(cell);
    }

    /// <summary>将当前行向前移动，超出首尾边界时保持不变。</summary>
    private void OnMoveUp(object sender, RoutedEventArgs e) => MoveSelected(-1);

    /// <summary>将当前行向后移动，超出首尾边界时保持不变。</summary>
    private void OnMoveDown(object sender, RoutedEventArgs e) => MoveSelected(1);

    /// <summary>保持元素值与选择同步，仅调整草稿顺序。</summary>
    private void MoveSelected(int delta)
    {
        if (!CommitGrid()) return;
        var index = _grid.SelectedIndex;
        var destination = index + delta;
        if (index < 0 || destination < 0 || destination >= _rows.Count) return;
        _rows.Move(index, destination);
        _grid.SelectedIndex = destination;
    }

    /// <summary>按元素类型校验并返回完整数组，失败时保留草稿供修正。</summary>
    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (!CommitGrid()) return;
        try
        {
            Result = GlobalValue.Text(_rows.Select(row => GlobalValue.Parse(_type[..^2], row.Value)).ToList());
            DialogResult = true;
        }
        catch (ArgumentException ex)
        {
            _error.Text = ex.Message;
        }
    }
}

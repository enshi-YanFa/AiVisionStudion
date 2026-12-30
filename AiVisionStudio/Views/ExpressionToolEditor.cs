using System.Collections;
using System.Data;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using AiVisionStudio.Models;
using AiVisionStudio.Services;
using Microsoft.ML.OnnxRuntime;

namespace AiVisionStudio.Views;

public sealed class ExpressionToolEditor : UserControl
{
    public ExpressionToolEditor()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new() { Height = new GridLength(40, GridUnitType.Star), MinHeight = 56 });
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = new GridLength(60, GridUnitType.Star), MinHeight = 88 });
        var editor = new LuaCodeEditor { AcceptsReturn = true, AcceptsTab = true, FontFamily = new FontFamily("Consolas"), FontSize = 14, Padding = new Thickness(12), BorderThickness = new Thickness(0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        editor.SetResourceReference(BackgroundProperty, "InputBg");
        editor.SetResourceReference(ForegroundProperty, "Text");
        editor.SetBinding(TextBox.TextProperty, new Binding("SelectedExpressionParameter.Value") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        editor.SetBinding(TextBox.IsReadOnlyProperty, new Binding(nameof(MainViewModel.IsRunning)));
        editor.SetBinding(IsEnabledProperty, new Binding(nameof(MainViewModel.CanEdit)));
        grid.Children.Add(editor);
        var splitter = new LayoutSplitter { ResizeDirection = GridResizeDirection.Rows };
        Grid.SetRow(splitter, 1); grid.Children.Add(splitter);
        var panel = new DockPanel { Background = Brush("#27272A") };
        var header = new TextBlock { Text = "全局变量", Height = 35, Padding = new Thickness(10,7,0,0), Background = Brush("#323233") };
        DockPanel.SetDock(header, Dock.Top); panel.Children.Add(header);
        var list = new ListView { Background = Brushes.Transparent, Foreground = Brush("#D0D0D4"), BorderThickness = new Thickness(0) };
        list.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(MainViewModel.GlobalVars)));
        list.View = new GridView
        {
            ColumnHeaderContainerStyle = (Style)FindResource("ToolGridHeader"),
            Columns =
            {
                new GridViewColumn { Header = "名称", Width = 180, DisplayMemberBinding = new Binding("Name") },
                new GridViewColumn { Header = "类型", Width = 100, DisplayMemberBinding = new Binding("Type") },
                new GridViewColumn { Header = "值", Width = 180, DisplayMemberBinding = new Binding("Value") }
            }
        };
        list.SizeChanged += SizeVariableColumns;
        list.MouseDoubleClick += (_, _) =>
        {
            if (list.SelectedItem is not VarRow value || editor.IsReadOnly) return;
            var method = value.Type is "int" or "Int32" ? "GetIntVariable" : value.Type is "bool" or "Boolean" ? "GetBoolVariable" : value.Type is "float" or "double" or "Double" ? "GetFloatVariable" : "GetStringVariable";
            editor.SelectedText = method + "(\"" + value.Name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\")";
            editor.Focus();
        };
        panel.Children.Add(list); Grid.SetRow(panel, 2); grid.Children.Add(panel); Content = grid;
    }
    // 与脚本页共用三列布局，为滚动条留出空间，窄至下限后仍允许横向滚动。
    internal static void SizeVariableColumns(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || sender is not ListView { View: GridView view }) return;
        var width = Math.Max(224, e.NewSize.Width - 22);
        var type = Math.Clamp(width * 0.22, 64, 110);
        view.Columns[0].Width = (width - type) * 0.48;
        view.Columns[1].Width = type;
        view.Columns[2].Width = (width - type) * 0.52;
    }

    private static Brush Brush(string hex) => ThemeBrush.From(hex);
}

public sealed class RecipeToolPreview : UserControl
{
    private MainViewModel _vm;
    private readonly DataGrid _table = new() { IsReadOnly = true, AutoGenerateColumns = true, CanUserAddRows = false, Background = ThemeBrush.From("#27272A"), Foreground = ThemeBrush.From("#D0D0D4"), BorderThickness = new Thickness(0) };
    public RecipeToolPreview()
    {
        var panel = new DockPanel();
        var label = new TextBlock { Text = "配方", Height = 35, Padding = new Thickness(10,7,0,0), Background = ThemeBrush.From("#323233") };
        DockPanel.SetDock(label, Dock.Top); panel.Children.Add(label); panel.Children.Add(_table); Content = panel;
        DataContextChanged += (_, _) => Attach(DataContext as MainViewModel);
        Unloaded += (_, _) => { if (_vm != null) _vm.ImageChanged -= Refresh; };
        Loaded += (_, _) => Attach(DataContext as MainViewModel);
    }
    private void Attach(MainViewModel vm)
    {
        if (_vm != null) _vm.ImageChanged -= Refresh;
        _vm = vm;
        if (_vm != null) _vm.ImageChanged += Refresh;
        Refresh(null, EventArgs.Empty);
    }
    private void Refresh(object sender, EventArgs e)
    {
        if (e is InspectionIdleEventArgs) return;
        var value = _vm?.GetSelectedOutputObject("Recipe List");
        if(value==null&&System.IO.File.Exists(_vm?.ActiveRecipePath))
        {
            try{_table.ItemsSource=RecipeDocument.Load(_vm.ActiveRecipePath).Table.DefaultView;return;}
            catch(Exception error)when(error is System.IO.IOException or System.Text.Json.JsonException){_vm.Status="配方预览失败："+error.Message;}
        }
        var table = new DataTable();
        if (value is IEnumerable rows && value is not string)
            foreach (var item in rows)
            {
                if (item is not IDictionary<string, object> row) continue;
                foreach (var key in row.Keys) if (!table.Columns.Contains(key)) table.Columns.Add(key);
                var record = table.NewRow();
                foreach (var pair in row) record[pair.Key] = pair.Value?.ToString() ?? "";
                table.Rows.Add(record);
            }
        _table.ItemsSource = table.DefaultView;
    }
}


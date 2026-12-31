using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using AiVisionStudio.Models;

namespace AiVisionStudio.Views;

/// <summary>One native-schema parameter, recursively including nested structures and arrays.</summary>
public partial class ParameterEditor : UserControl
{
    private ParameterNode _node;
    public static readonly DependencyProperty CompactProperty = DependencyProperty.Register(nameof(Compact), typeof(bool), typeof(ParameterEditor),
        new PropertyMetadata(false, (sender, _) => ((ParameterEditor)sender).UpdateEditor()));
    public bool Compact { get => (bool)GetValue(CompactProperty); set => SetValue(CompactProperty, value); }

    internal void FocusNumberAtEndOnFirstClick()
    {
        NumericText.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (NumericText.IsKeyboardFocused || NumericText.IsReadOnly || args.ClickCount != 1) return;
            if (!NumericText.Focus()) return;
            args.Handled = true;
            // Focus can reformat the value through the numeric multi-binding.
            NumericText.Dispatcher.InvokeAsync(() =>
            {
                if (NumericText.IsKeyboardFocused)
                    NumericText.Select(NumericText.Text.Length, 0);
            }, System.Windows.Threading.DispatcherPriority.Input);
        };
    }

    public ParameterEditor()
    {
        InitializeComponent();
        DataContextChanged += OnNodeChanged;
        EnumValue.DropDownOpened += (_, _) => DiscoverEnumOptions();
        Unloaded += (_, _) => { if (_node != null) _node.PropertyChanged -= OnNodePropertyChanged; };
        Loaded += (_, _) =>
        {
            if (_node != null)
            {
                _node.PropertyChanged -= OnNodePropertyChanged;
                _node.PropertyChanged += OnNodePropertyChanged;
            }
            UpdateEditor();
            DiscoverEnumOptions();
        };
    }

    private void OnNodeChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_node != null) _node.PropertyChanged -= OnNodePropertyChanged;
        _node = DataContext as ParameterNode;
        if (_node != null) _node.PropertyChanged += OnNodePropertyChanged;
        _discoveredNode = null;
        EnumValue?.ClearValue(ToolTipProperty);
        UpdateEditor();
        if (IsLoaded) DiscoverEnumOptions();
    }

    private ParameterNode _discoveredNode;

    private async void DiscoverEnumOptions()
    {
        var node = _node;
        if (node?.DiscoverOptions == null || ReferenceEquals(node, _discoveredNode)) return;
        _discoveredNode = node;
        try
        {
            var options = await node.DiscoverOptions();
            if (!ReferenceEquals(node, _node)) return;
            node.ReplaceDiscoveredOptions(options);
            EnumValue.ToolTip = node.SelectedOption?.Label;
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(node, _node)) return;
            var message = "HALCON 设备枚举失败：" + ex.GetBaseException().Message;
            node.ReplaceDiscoveredOptions([new OptionItem { Value = node.Value, Label = message }]);
            EnumValue.ToolTip = message;
            _discoveredNode = null;
        }
    }

    private void OnNodePropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(ParameterNode.IsBound) or nameof(ParameterNode.IsEnabled)
            or nameof(ParameterNode.IsExpanded) or nameof(ParameterNode.IsVisible))) return;
        if (Dispatcher.CheckAccess()) UpdateEditor();
        else Dispatcher.InvokeAsync(UpdateEditor);
    }

    private void UpdateEditor()
    {
        if (_node == null || Leaf == null) return;
        var structured = _node.Kind is "matrix" or "range";
        var program = _node.ParallelProgram;
        ParallelTarget.Visibility = program == null ? Visibility.Collapsed : Visibility.Visible;
        TargetPopup.PlacementTarget = program == null ? TargetButton : ParallelTarget;
        GroupChildren.ItemsSource = _node.IsGroup && !structured && _node.IsExpanded && _node.IsVisible
            ? program == null ? _node.Children : _node.Children.Where(child => child != program)
            : null;
        Leaf.Visibility = _node.IsGroup && _node.Kind != "range" ? Visibility.Collapsed : Visibility.Visible;
        Group.Visibility = _node.IsGroup && !structured ? Visibility.Visible : Visibility.Collapsed;
        MatrixPanel.Visibility = _node.Kind == "matrix" ? Visibility.Visible : Visibility.Collapsed;
        LabelColumn.Width = Compact ? new GridLength(0) : new GridLength(49, GridUnitType.Star);
        LabelArea.Visibility = Compact ? Visibility.Collapsed : Visibility.Visible;
        Leaf.ColumnDefinitions[2].Width = new GridLength(Compact && !_node.CanBind &&
            (_node.Kind == "archive_coordinate" || _node.Path is [_, "Show" or "Digits" or "Unit"]) ? 0 : 23);
        InsertToken.Visibility = _node.Path is ["File Template"] && _node.Options.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        TextValue.Visibility = Visibility.Collapsed;
        ShiftSchedule.Visibility = Visibility.Collapsed;
        NumberValue.Visibility = Visibility.Collapsed;
        EnumValue.Visibility = Visibility.Collapsed;
        TargetButton.Visibility = Visibility.Collapsed;
        ParallelCount.Visibility = Visibility.Collapsed;
        BooleanValue.Visibility = Visibility.Collapsed;
        FileValue.Visibility = Visibility.Collapsed;
        ColorValue.Visibility = Visibility.Collapsed;
        RangeValue.Visibility = Visibility.Collapsed;
        MultilineValue.Visibility = Visibility.Collapsed;
        BoundValue.Visibility = Visibility.Collapsed;
        ArrayActions.Visibility = _node.AddItemCommand != null || _node.RemoveItemCommand != null ? Visibility.Visible : Visibility.Collapsed;
        AddArrayButton.Visibility = _node.AddItemCommand != null ? Visibility.Visible : Visibility.Collapsed;
        RemoveArrayButton.Visibility = _node.RemoveItemCommand != null ? Visibility.Visible : Visibility.Collapsed;
        LeafRemoveButton.Visibility = _node.RemoveItemCommand != null ? Visibility.Visible : Visibility.Collapsed;
        GroupBinding.Visibility = _node.IsBound ? Visibility.Visible : Visibility.Collapsed;
        DrawGeometryButton.Visibility = GeometryParameterDrawing.Kind(_node) != null ? Visibility.Visible : Visibility.Collapsed;
        if (_node.Kind == "range") { RangeValue.Visibility = Visibility.Visible; return; }
        if (_node.IsGroup) return;
        FrameworkElement editor = _node.IsBound ? BoundValue :
            _node.Kind == "archive_shifts" ? ShiftSchedule :
            _node.AvailableTargets != null ? TargetButton :
            _node.IsParallelCount ? ParallelCount :
            _node.Kind == "color" ? ColorValue :
            _node.IsBoolean ? BooleanValue :
            _node.IsEnum && !_node.IsFreeformEnum ? EnumValue :
            _node.IsNumeric ? NumberValue :
            _node.IsFile ? FileValue :
            _node.IsMultiline ? MultilineValue : TextValue;
        editor.Visibility = Visibility.Visible;
    }

    private void OnCaptureMenu(object sender, RoutedEventArgs e)
    {
        if (_node is not { ResetCaptureField: not null } node) return;
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender };
        var reset = new MenuItem
        {
            Header = node.Name is "BurstCount" or "BurstIntervalMs" or "TriggerDelay" or "ExposureAuto" or "GainAuto" or "FrameRate" or "BlackLevel"
                ? "恢复默认值" : "恢复设备参数",
            IsEnabled = node.CanEditValue && (node.CaptureOverride || node.HasError)
        };
        reset.Click += (_, _) => node.ResetCaptureField(node);
        var copy = new MenuItem { Header = "复制参数值", IsEnabled = !node.IsBound && node.Value.Length > 0 };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(node.SelectedOption?.Label ?? node.Value); }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                MessageBox.Show("剪贴板正被其他程序占用，请稍后重试。", "复制参数值");
            }
        };
        menu.Items.Add(reset);
        menu.Items.Add(copy);
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void OnEditShifts(object sender, RoutedEventArgs e)
    {
        if (_node is not { CanEditValue: true } node) return;
        var editor = new ArchiveShiftWindow(node.Value) { Owner = Window.GetWindow(this) };
        if (editor.ShowDialog() == true) node.Value = editor.Schedule;
    }

    private void OnInsertToken(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = InsertToken, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var token in _node.Options)
        {
            var item = new MenuItem { Header = token.Label };
            item.Click += (_, _) =>
            {
                int start = TextValue.SelectionStart;
                string text = "{" + token.Value + "}";
                TextValue.SelectedText = text;
                TextValue.Select(start + text.Length, 0);
                TextValue.Focus();
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void OnCountKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        ((TextBox)sender).GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
    }

    private void OnTargetsOpened(object sender, EventArgs e)
    {
        TargetSearch.Clear();
        FilterTargets();
        TargetSearch.Focus();
    }

    private void OnTargetSearch(object sender, TextChangedEventArgs e) => FilterTargets();

    private void FilterTargets()
    {
        var target = _node?.ParallelProgram ?? _node;
        if (TargetList == null || target?.AvailableTargets == null) return;
        var items = target.AvailableTargets().Where(name => name.Contains(TargetSearch.Text, StringComparison.OrdinalIgnoreCase)).ToArray();
        TargetList.ItemsSource = items;
        TargetList.SelectedItem = items.Contains(target.Value) ? target.Value : items.FirstOrDefault();
        bool canEnterName = target.AllowTypedTarget && !string.IsNullOrWhiteSpace(TargetSearch.Text)
            && !items.Contains(TargetSearch.Text, StringComparer.Ordinal);
        UseTypedTarget.Visibility = canEnterName ? Visibility.Visible : Visibility.Collapsed;
        NoTargets.Visibility = items.Length == 0 && !canEnterName ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnChooseTarget(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(TargetList, e.OriginalSource as DependencyObject) is ListBoxItem { Content: string value })
            SelectTarget(value);
    }

    private void OnTargetKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) TargetButton.IsChecked = false;
        else if (e.Key == Key.Enter && TargetList.SelectedItem is string value) SelectTarget(value);
        else if (e.Key == Key.Enter && UseTypedTarget.IsVisible) SelectTarget(TargetSearch.Text);
        else if (sender == TargetSearch && e.Key == Key.Down && TargetList.SelectedItem != null)
            (TargetList.ItemContainerGenerator.ContainerFromItem(TargetList.SelectedItem) as ListBoxItem)?.Focus();
        else return;
        e.Handled = true;
    }

    private void OnUseTypedTarget(object sender, RoutedEventArgs e) => SelectTarget(TargetSearch.Text);

    private void SelectTarget(string value)
    {
        TargetButton.IsChecked = false;
        var target = _node?.ParallelProgram ?? _node;
        if (target?.CanEditValue == true) target.Value = value;
    }

    private void OnBindingClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_node != null && Window.GetWindow(this) is ParamsWindow window) window.OpenParameterBinding(_node);
    }

    private void OnDrawGeometry(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_node != null && Window.GetWindow(this) is ParamsWindow window) window.BeginParameterDrawing(_node);
    }
}

/// <summary>Match the native numeric display without rounding the serialized value or interrupting typing.</summary>
public sealed class ParameterNumberConverter : IMultiValueConverter
{
    private string _displayedValue;
    private string _sourceValue;
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var text = values.ElementAtOrDefault(0) as string ?? "";
        var node = values.ElementAtOrDefault(1) as ParameterNode;
        var kind = node?.Kind ?? values.ElementAtOrDefault(1) as string; // 矩阵控件仅传入类型。
        _sourceValue = text;
        if (values.ElementAtOrDefault(2) is true || kind is "int" or "integer") return _displayedValue = text;
        if (node?.DecimalPlaces is int digits)
            return _displayedValue = node.DisplayNumber(digits)?.ToString($"F{digits}", CultureInfo.InvariantCulture) ?? text;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number)) return _displayedValue = text;
        return _displayedValue = number != 0 && Math.Abs(number) < 0.001
            ? number.ToString("G8", CultureInfo.InvariantCulture)
            : number.ToString("0.000", CultureInfo.InvariantCulture);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => [value?.ToString() == _displayedValue && _displayedValue != _sourceValue ? Binding.DoNothing : value?.ToString() ?? "", Binding.DoNothing, Binding.DoNothing];
}

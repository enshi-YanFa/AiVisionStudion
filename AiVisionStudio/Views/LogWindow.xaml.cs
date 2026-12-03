using System.Windows;
using System.Windows.Input;
using AiVisionStudio.Services;
using System.ComponentModel;
using System.Collections.Specialized;
using System.Windows.Data;
using System.Windows.Controls;
using AiVisionStudio.Models;

namespace AiVisionStudio.Views;

public partial class LogWindow : Window
{
    private readonly MainViewModel _vm;
    private ICollectionView _view;

    public LogWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        _view=new CollectionViewSource{Source=vm.Logs}.View;
        LogList.ItemsSource=_view;
        OnSortChanged(null,null);
        _vm.Logs.CollectionChanged+=OnLogsChanged;
        Closed+=(_,_)=>_vm.Logs.CollectionChanged-=OnLogsChanged;
        WindowScreenBehavior.Attach(this);
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnClear(object sender, RoutedEventArgs e) => _vm.ClearLogs();
    private void OnSortChanged(object sender,SelectionChangedEventArgs e)
    {
        if(_view==null)return;
        using(_view.DeferRefresh())
        {
            _view.SortDescriptions.Clear();
            _view.SortDescriptions.Add(new SortDescription(nameof(LogEntry.Sequence),SortOrder.SelectedIndex==0?ListSortDirection.Descending:ListSortDirection.Ascending));
        }
        OnLogsChanged(null,null);
    }
    private void OnLogsChanged(object sender,NotifyCollectionChangedEventArgs e)
    {
        if(FollowLatest?.IsChecked==true&&_vm?.Logs.Count>0)LogList.ScrollIntoView(_vm.Logs[^1]);
    }
}

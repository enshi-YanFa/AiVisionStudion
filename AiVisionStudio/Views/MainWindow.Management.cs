using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

public partial class MainWindow
{
    private void RefreshMenuSettings()
    {
        RestoreLastProject.IsChecked = StudioSettings.Current.RestoreLastProject;
        RestoreLastHmi.IsEnabled = RestoreLastProject.IsChecked;
        RestoreLastHmi.IsChecked = RestoreLastProject.IsChecked && StudioSettings.Current.RestoreLastHmi;
        AutoBackupProject.IsChecked = StudioSettings.Current.AutoBackupProject;
        AutoConnectDevices.IsChecked = StudioSettings.Current.AutoConnectDevices;
        AutoResume.IsEnabled = AutoConnectDevices.IsChecked;
        AutoResume.IsChecked = AutoConnectDevices.IsChecked && StudioSettings.Current.ResumeDetectionAfterReconnect;
        ManualResume.IsChecked = !AutoResume.IsChecked;
    }

    private async void OnSaveMenuSetting(object sender, RoutedEventArgs e)
    {
        var draft = StudioSettings.Current.Copy();
        if (sender == RestoreLastProject || sender == RestoreLastHmi)
        {
            draft.RestoreLastProject = RestoreLastProject.IsChecked;
            draft.RestoreLastHmi = RestoreLastProject.IsChecked && RestoreLastHmi.IsChecked;
        }
        else if (sender == AutoBackupProject) draft.AutoBackupProject = AutoBackupProject.IsChecked;
        else if (sender == AutoConnectDevices) draft.AutoConnectDevices = AutoConnectDevices.IsChecked;
        else draft.ResumeDetectionAfterReconnect = sender == AutoResume;
        try
        {
            draft.SaveMenuSettings();
            if (sender == RestoreLastProject || sender == RestoreLastHmi)
                _vm.Status = !draft.RestoreLastProject ? "已关闭启动恢复。"
                    : draft.RestoreLastHmi ? "启动时恢复工程和 HMI。" : "启动时只恢复工程。";
            else if (sender == AutoBackupProject)
                _vm.Status = draft.AutoBackupProject ? "已开启工程自动备份。覆盖保存时保留上一版本。" : "已关闭自动备份，已有备份保留。";
            else if (sender == AutoConnectDevices)
                _vm.Status = draft.AutoConnectDevices ? "已开启自动连接设备。" : "已关闭自动连接设备，保留已有连接。";
            else
                _vm.Status = draft.ResumeDetectionAfterReconnect ? "断线重连后自动继续先前的连续检测" : "断线重连后等待手动启动";
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "设置未保存", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        finally { RefreshMenuSettings(); }

        if (sender != AutoConnectDevices) return;
        if (_connectionMonitor != null) _connectionMonitor.IsEnabled = draft.AutoConnectDevices;
        if (!draft.AutoConnectDevices)
        {
            _vm.CancelAutomaticConnection();
            return;
        }
        if (_devicesWindow?.IsBusy == true) return;
        try { await _vm.ConnectStartupDevicesAsync(); }
        catch (Exception error) { _vm.ReportStartupError("自动连接失败：" + error.Message); }
    }

    private void OnRestoreProjectBackup(object sender, RoutedEventArgs e)
    {
        var project = _vm.ProjectPath;
        if (string.IsNullOrEmpty(project)) { _vm.Status = "请先打开要恢复的工程"; return; }
        try
        {
            var folder = ProjectFile.BackupDirectory(project);
            if (!Directory.Exists(folder) || !Directory.EnumerateFiles(folder, "*.aivs.bak").Any())
            {
                _vm.Status = "当前工程暂无备份。可在设置中勾选“工程自动备份”。";
                return;
            }
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = $"恢复 {_vm.ProjectName} 的历史版本（保存后生效）",
                InitialDirectory = folder, Filter = "工程备份 (*.aivs.bak)|*.aivs.bak"
            };
            if (dialog.ShowDialog(this) != true || !ConfirmPendingChanges()) return;
            if (_vm.ProjectPath != project) { _vm.Status = "已另存为新工程，请重新选择备份"; return; }
            _vm.RestoreProjectBackup(dialog.FileName);
            _vm.Status = "已载入备份，确认保存后才会覆盖当前工程：" + Path.GetFileName(dialog.FileName);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "恢复工程备份失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private bool _inspectionWarningOpen;
    internal Action<Window, string> ShowInspectionWarning { get; set; } = (owner, error) =>
        MessageBox.Show(owner, error, "一键启动自检", MessageBoxButton.OK, MessageBoxImage.Warning);

    private async void OnStartInspection(object sender, RoutedEventArgs e)
    {
        if (_inspectionWarningOpen || !_vm.CanEdit || _closeWhenStopped || _isClosed) return;
        var error = await _vm.StartInspectionAsync();
        ShowInspectionMessage(error);
    }

    private void ShowInspectionMessage(string error)
    {
        if (string.IsNullOrEmpty(error) || _inspectionWarningOpen || _closeWhenStopped || _isClosed) return;
        // 模态提示仍会处理窗口消息。只拦截提示未关闭时的重复操作，每次手动重试都可再次提示。
        Window owner = _hiddenByHmi && _hmiWindow != null ? _hmiWindow : this;
        _inspectionWarningOpen = true;
        try { ShowInspectionWarning(owner, error); }
        finally { _inspectionWarningOpen = false; }
    }

    private void OnManual(object sender,RoutedEventArgs e){try{ManualCatalog.Open(ManualCatalog.UrlFor(_vm.SelectedOperation?.Driver));}catch(Exception ex){_vm.Status=ex.Message;}}
    private void OnManualAudit(object sender,RoutedEventArgs e)=>new ManualAuditWindow{Owner=this}.Show();
    private void OnNumericalFidelity(object sender,RoutedEventArgs e)
    {
        var file=System.IO.Path.Combine(AppContext.BaseDirectory,"Reports","3D-accuracy","index.html");
        try
        {
            if(!System.IO.File.Exists(file))throw new System.IO.FileNotFoundException("当前目录未包含3D数值差异报告，请从完整发布包启动。",file);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file){UseShellExecute=true});
        }
        catch(Exception ex){_vm.Status=ex.Message;}
    }
    private void OnPause(object sender,RoutedEventArgs e)=>_vm.RequestPause();
    private void OnClearResults(object sender,RoutedEventArgs e){if(_vm.CanEdit)_vm.ClearHmiResults();}
    private void OnSystemSettings(object sender,RoutedEventArgs e)
    {
        var dialog = new StudioSettingsWindow { Owner = this };
        if (StartWithWindows.IsChecked || RestoreLastProject.IsChecked)
            dialog.StartupOverrideNotice.Visibility = Visibility.Visible;
        if (dialog.ShowDialog() != true) return;
        _vm.RefreshGlobalVars();
        RefreshImageViews();
        _vm.Status = "系统参数已保存。";
    }
    private DeviceConfigWindow _devicesWindow;
    private void OnDevices(object sender,RoutedEventArgs e) => ShowDeviceConfiguration();

#if false // EI400H 已停用
    private Ei400Window _ei400Monitor;
    private void OnEi400(object sender, RoutedEventArgs e)
    {
        if (_vm.CanEdit && sender != Ei400Text)
        {
            ShowDeviceConfiguration();
            _devicesWindow?.OpenEi400();
            return;
        }
        var devices = _vm.ReadDevices();
        var state = _vm.DeviceRuntime.Ei400Status;
        var board = devices.FirstOrDefault(d => d.IsEi400 && d.Id == state?.DeviceId);
        if (board == null) { _vm.Status = "本轮没有 EI400H 分选会话。"; return; }
        if (_ei400Monitor != null && (_ei400Monitor.Draft.Id != board.Id ||
            _ei400Monitor.Draft.Host != board.Host || _ei400Monitor.Draft.Ei400.Group != board.Ei400.Group))
            _ei400Monitor.Close();
        if (_ei400Monitor == null)
        {
            _ei400Monitor = new Ei400Window(_vm, board, devices, monitorOnly: true) { Owner = this };
            _ei400Monitor.Closed += (_, _) => _ei400Monitor = null;
            _ei400Monitor.Show();
        }
        if (_ei400Monitor.WindowState == WindowState.Minimized) _ei400Monitor.WindowState = WindowState.Normal;
        _ei400Monitor.Activate();
    }
#endif

    /// <summary>设备菜单与采集步骤共用草稿窗口；跳转只选择设备和参数区域。</summary>
    private void ShowDeviceConfiguration(string controllerId = null)
    {
        if (!_vm.CanEdit) return;
        if (_devicesWindow == null)
        {
            _devicesWindow = new DeviceConfigWindow(_vm) { Owner = this };
            _devicesWindow.Closed += (_, _) => _devicesWindow = null;
        }
        if (!_devicesWindow.IsVisible) _devicesWindow.Show();
        if (_devicesWindow.WindowState == WindowState.Minimized) _devicesWindow.WindowState = WindowState.Normal;
        _devicesWindow.Activate();
        if (controllerId != null) _devicesWindow.FocusSsznParameters(controllerId);
    }

    private void ShowParameterEditor(Window owner)
    {
        var editor = new ParamsWindow(_vm, ShowDeviceConfiguration) { Owner = owner };
        // WPF 会禁用 ShowDialog 开始时在同线程可见的窗口。保留同一份草稿并允许从模态编辑器重新显示它。
        var previous = _vm.SelectedOperation?.Driver == "ES Device Acquire" && _devicesWindow?.IsVisible == true
            ? _devicesWindow : null;
        previous?.Hide();
        try { editor.ShowDialog(); }
        finally
        {
            if (previous != null && ReferenceEquals(previous, _devicesWindow) && !previous.IsVisible)
                previous.Show();
        }
    }
    private void ManageProgram(Action action)
    {try{if(!_vm.CanEdit)return;action();SelectProgramInTree();}catch(Exception ex){_vm.Status=ex.Message;MessageBox.Show(this,ex.Message,"程序管理",MessageBoxButton.OK,MessageBoxImage.Information);}}
    private void OnNewProgram(object sender,RoutedEventArgs e)=>ManageProgram(()=>{var name=ProgramNameDialog.Ask(this,"新建程序","程序"+(_vm.Programs.Count+1));if(name!=null)_vm.CreateProgram(name);});
    private void OnRenameOperation(object sender,RoutedEventArgs e)=>ManageProgram(()=>
    {
        if(_vm.SelectedOperation==null)return;
        var name=ProgramNameDialog.Ask(this,"重命名工具",_vm.SelectedOperation.Name,"工具名称");
        if(name!=null)_vm.RenameOperation(_vm.SelectedOperation,name);
    });
    private void OnRenameProgram(object sender,RoutedEventArgs e)=>ManageProgram(()=>{if(_vm.SelectedProgram==null)return;var name=ProgramNameDialog.Ask(this,"重命名程序",_vm.SelectedProgram.Name);if(name!=null)_vm.RenameProgram(_vm.SelectedProgram,name);});
    private void OnDefaultProgram(object sender,RoutedEventArgs e)=>ManageProgram(()=>_vm.SetDefaultProgram(_vm.SelectedProgram));
    private void OnDeleteProgram(object sender,RoutedEventArgs e)=>ManageProgram(()=>{
        if(_vm.SelectedProgram==null)return;
        if(MessageBox.Show(this,$"删除程序“{_vm.SelectedProgram.Name}”及其 {_vm.SelectedProgram.Operations.Count} 个算子？可通过撤销恢复。","删除程序",MessageBoxButton.YesNo,MessageBoxImage.Question)==MessageBoxResult.Yes)_vm.DeleteProgram(_vm.SelectedProgram);
    });
    private void OnProgramRightClick(object sender,MouseButtonEventArgs e){if(sender is TreeViewItem item){item.IsSelected=true;e.Handled=true;}}
    private void SelectProgramInTree()=>Dispatcher.BeginInvoke(new Action(()=>{
        foreach(var program in _vm.Programs)if(ProgramTree.ItemContainerGenerator.ContainerFromItem(program) is TreeViewItem item)item.IsSelected=ReferenceEquals(program,_vm.SelectedProgram);
    }));

    private void ResetWorkspaceSplits()
    {
        // 所有比例只在初始化和显式恢复布局时成组重置。
        _hiddenSplits.Clear();
        LeftColumn.Width = new(16, GridUnitType.Star);
        RunColumn.Width = new(23, GridUnitType.Star);
        ImageColumn.Width = new(61, GridUnitType.Star);
        ProjectRow.Height = new(30, GridUnitType.Star);
        ToolRow.Height = new(70, GridUnitType.Star);
        ImageRow.Height = new(3, GridUnitType.Star);
        VariablesRow.Height = new(1, GridUnitType.Star);
    }

    private void UpdateResponsiveLayout()
    {
        var compact = ActualWidth < 1050;
        ToolbarStatus.Tag = compact;
        CaptionTitle.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;

        // 仅调整边界，缩放窗口或隐藏面板不改写用户拖出的比例。
        var width = Math.Max(0, ActualWidth - WorkspaceGrid.Margin.Left - WorkspaceGrid.Margin.Right);
        var left = ProjectPanelMenu.IsChecked || ToolPanelMenu.IsChecked;
        var run = RunPanelMenu.IsChecked;
        var extra = Math.Clamp((ActualWidth - MinWidth) / 16, 0, 20);
        LeftColumn.MinWidth = left ? 165 + extra : 0;
        LeftColumn.MaxWidth = left ? Math.Max(LeftColumn.MinWidth, width * 0.4) : 0;
        RunColumn.MinWidth = run ? 202 + extra : 0;
        RunColumn.MaxWidth = run ? double.PositiveInfinity : 0;
        ImageColumn.MinWidth = Math.Clamp(width * 0.35, 300, 560);
    }
}

internal static class ProgramNameDialog
{
    public static string Ask(Window owner,string title,string initial,string label="程序名称")
    {
        var window=new Window{Owner=owner,Title=title,Width=380,Height=180,MinWidth=280,MinHeight=150,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        window.SetResourceReference(Window.BackgroundProperty,"Bg");window.SetResourceReference(Window.ForegroundProperty,"Text");WindowScreenBehavior.Attach(window);
        var panel=new StackPanel{Margin=new(18)};window.Content=panel;panel.Children.Add(new TextBlock{Text=label,Margin=new(0,0,0,7)});
        var input=new TextBox{Text=initial,MinHeight=30};panel.Children.Add(input);var button=new Button{Content="确定",IsDefault=true,HorizontalAlignment=HorizontalAlignment.Right,Padding=new(20,4,20,4),Margin=new(0,12,0,0)};panel.Children.Add(button);
        button.Click+=(_,_)=>{if(!string.IsNullOrWhiteSpace(input.Text))window.DialogResult=true;};window.Loaded+=(_,_)=>{input.Focus();input.SelectAll();};return window.ShowDialog()==true?input.Text.Trim():null;
    }
}

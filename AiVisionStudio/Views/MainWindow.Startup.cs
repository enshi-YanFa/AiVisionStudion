using System.IO;
using System.Windows;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

public partial class MainWindow
{
    internal void ActivateStudioWindow()
    {
        if (_isClosed) return;
        Window target = _hiddenByHmi && _hmiWindow != null ? _hmiWindow : this;
        while (target.OwnedWindows.OfType<Window>().LastOrDefault(w => w.IsVisible && w.IsEnabled) is { } child)
            target = child;
        if (target.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(target);
        target.Activate();
    }

    private readonly StudioStartup _startup = new(
        Environment.GetFolderPath(Environment.SpecialFolder.Startup), AppContext.BaseDirectory);

    private System.Windows.Threading.DispatcherTimer _connectionMonitor;

    private void StartConnectionMonitor()
    {
        // HMI 显示时主窗口的性能计时器会停止，连接监测独立运行。
        _connectionMonitor = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _connectionMonitor.Tick += async (_, _) =>
        {
            if (_isClosed || _closeWhenStopped || _devicesWindow?.IsBusy == true) return;
            try { await _vm.ReconnectIdleDevicesAsync(); }
            catch (Exception error) { _vm.ReportStartupError("设备重连失败：" + error.Message); }
        };
        Closed += (_, _) => _connectionMonitor.Stop();
        _connectionMonitor.IsEnabled = StudioSettings.Current.AutoConnectDevices;
    }

    private bool ReadStartupSetting()
    {
        try
        {
            StartWithWindows.IsChecked = _startup.Enabled;
            return true;
        }
        catch (Exception ex)
        {
            _vm.Status = "无法读取开机自启动设置：" + ex.Message;
            return false;
        }
    }

    private void OnStartWithWindows(object sender, RoutedEventArgs e)
    {
        var enable = StartWithWindows.IsChecked;
        try
        {
            _startup.SetEnabled(enable);
            _vm.Status = enable ? "已开启开机自启动。" : "已关闭开机自启动。";
        }
        catch (Exception ex)
        {
            StartWithWindows.IsChecked = !enable;
            MessageBox.Show(this, ex.Message, "开机自启动设置失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnProjectFileReady(string savedFrom)
    {
        // 另存为仍是同一份工程，打开其他工程时不能沿用之前的 HMI。
        if (savedFrom != null && _hmiWindow != null && _hmiProjectPath == savedFrom)
            _hmiProjectPath = _vm.ProjectPath;
        RememberSession(savedFrom);
    }

    private void RememberHmi()
    {
        if (_hmiProjectPath == _vm.ProjectPath && !string.IsNullOrWhiteSpace(_hmiWindow?.Document.SourcePath))
            RememberSession(null);
    }

    private void RememberSession(string savedFrom)
    {
        try
        {
            var hmi = _hmiProjectPath == _vm.ProjectPath ? _hmiWindow?.Document.SourcePath : null;
            _startup.RememberSession(_vm.ProjectPath, hmi, savedFrom);
        }
        catch (Exception ex) { _vm.ReportStartupError("未能记录上次工程和 HMI：" + ex.Message); }
    }

    private async Task RestoreSessionAsync()
    {
        try
        {
            var last = _startup.ReadSession();
            if (last == null)
            {
                _vm.Status = "暂无工程记录。打开或保存工程后，下次启动将自动恢复。";
                return;
            }
            if (!File.Exists(last.ProjectPath))
                throw new FileNotFoundException("找不到上次打开的工程：" + last.ProjectPath);
            _vm.OpenProject(last.ProjectPath);
            var warning = RestoreLastHmi.IsChecked ? RestoreHmi(last) : null;
            await _vm.ConnectStartupDevicesAsync();
            if (warning != null)
                _vm.ReportStartupError(_vm.Status == warning ? warning : warning + "；" + _vm.Status);
        }
        catch (Exception ex) { _vm.ReportStartupError("启动恢复未完成：" + ex.Message); }
    }

    private string RestoreHmi(LastSession last)
    {
        try
        {
            var hmi = string.IsNullOrWhiteSpace(last.HmiPath)
                ? HmiDocumentService.FindForProject(last.ProjectPath) : last.HmiPath;
            if (!File.Exists(hmi))
                return "未找到对应的 HMI：" + (hmi ?? Path.ChangeExtension(last.ProjectPath, ".aivh"));
            OpenHmi(hmi);
            return _hmiWindow == null ? _vm.Status : null;
        }
        catch (Exception ex) { return "HMI 未恢复：" + ex.Message; }
    }
}

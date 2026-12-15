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

    private void StartConnectionMonitor()
    {
        // HMI 显示时主窗口的性能计时器会停止，连接监测独立运行。
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += async (_, _) =>
        {
            if (_isClosed || _closeWhenStopped || _devicesWindow?.IsBusy == true) return;
            try { await _vm.ReconnectIdleDevicesAsync(); }
            catch (Exception error) { _vm.ReportStartupError("设备重连失败：" + error.Message); }
        };
        Closed += (_, _) => timer.Stop();
        timer.Start();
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
            _vm.Status = enable
                ? "已开启开机自启动。下次启动将恢复上次运行的工程和 HMI，连接设备，等待手动启动检测。"
                : "已关闭开机自启动。下次启动将使用系统参数中的启动设置。";
        }
        catch (Exception ex)
        {
            StartWithWindows.IsChecked = !enable;
            MessageBox.Show(this, ex.Message, "开机自启动设置失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RememberRunningProject()
    {
        try
        {
            var hmi = _hmiProjectPath == _vm.ProjectPath ? _hmiWindow?.Document.SourcePath : null;
            _startup.RememberRun(_vm.ProjectPath, hmi);
        }
        catch (Exception ex) { _vm.ReportStartupError("未能记录上次运行的工程：" + ex.Message); }
    }

    private async Task RestoreLastRunAsync()
    {
        try
        {
            var last = _startup.ReadLastRun();
            if (last == null)
            {
                _vm.Status = "暂无运行记录。请打开并运行一次已保存的工程，下次启动将自动恢复。";
                return;
            }
            if (!File.Exists(last.ProjectPath))
                throw new FileNotFoundException("找不到上次运行的工程：" + last.ProjectPath);
            _vm.OpenProject(last.ProjectPath);
            string warning = null;
            try
            {
                var hmi = string.IsNullOrWhiteSpace(last.HmiPath)
                    ? HmiDocumentService.FindForProject(last.ProjectPath) : last.HmiPath;
                if (hmi == null || !File.Exists(hmi))
                    warning = "未找到对应的 HMI：" + (hmi ?? Path.ChangeExtension(last.ProjectPath, ".aivh"));
                else
                {
                    OpenHmi(hmi);
                    if (_hmiWindow == null) warning = _vm.Status;
                }
            }
            catch (Exception ex) { warning = "HMI 未恢复：" + ex.Message; }
            await _vm.ConnectStartupDevicesAsync();
            if (warning != null) _vm.ReportStartupError(warning + "；" + _vm.Status);
        }
        catch (Exception ex) { _vm.ReportStartupError("启动恢复未完成：" + ex.Message); }
    }
}

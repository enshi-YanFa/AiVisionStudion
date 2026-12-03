using System.Windows;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

public partial class MainWindow
{
    /// <summary>工程空闲时打开批量输入窗口，检测仍由用户显式启动。</summary>
    private void OnWeldBatch(object sender, RoutedEventArgs e)
    {
        if (!_vm.CanEdit)
            return;
        try
        {
            new WeldBatchWindow(MetalWeldSamples.Load()) { Owner = this }.ShowDialog();
        }
        catch (Exception error)
        {
            _vm.Status = "批量检测打开失败：" + error.Message;
        }
    }
}

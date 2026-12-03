using System.Windows;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

public partial class MainWindow
{
    /// <summary>打开样例选择器，确认未保存修改后再切换主窗口工程。</summary>
    private void OnMetalWeldSamples(object sender, RoutedEventArgs e)
    {
        if (!_vm.CanEdit) return;
        try
        {
            var catalog = MetalWeldSamples.Load();
            var dialog = new MetalWeldSamplesWindow(catalog) { Owner = this };
            if (dialog.ShowDialog() != true || !ConfirmPendingChanges()) return;
            _vm.OpenProject(catalog.ProjectPath(dialog.SelectedSample));
            _vm.Status = dialog.SelectedSample.Mode == "2D + 3D"
                ? "双路样例已打开，按 F5；近似对应，仅供复核。"
                : "焊点样例已打开，按 F5 运行检测。";
        }
        catch (Exception ex)
        {
            _vm.Status = "焊点示例打开失败：" + ex.Message;
        }
    }
}

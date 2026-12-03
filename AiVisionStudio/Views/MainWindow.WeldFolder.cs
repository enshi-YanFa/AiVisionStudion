using System.IO;
using System.Windows;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

public partial class MainWindow
{
    /// <summary>兼容原有文件夹配方入口；命令行可覆盖默认配方路径。</summary>
    private void OnWeldFolder(object sender, RoutedEventArgs e)
    {
        if (!_vm.CanEdit)
            return;
        try
        {
            var catalog = MetalWeldSamples.Load();
            var window = new WeldBatchWindow(catalog) { Owner = this };
            var path = Path.Combine(catalog.DirectoryPath, "焊点-文件夹实时检测.json");
            var arguments = Environment.GetCommandLineArgs();
            var index = Array.IndexOf(arguments, "--weld-folder");
            if (index >= 0 && index + 1 < arguments.Length && !arguments[index + 1].StartsWith("--"))
                path = Path.GetFullPath(arguments[index + 1]);
            if (!File.Exists(path))
                throw new FileNotFoundException("文件夹检测配方不存在", path);

            window.LoadRecipe(path);
            window.ShowDialog();
        }
        catch (Exception error)
        {
            _vm.Status = "文件夹检测打开失败：" + error.Message;
        }
    }
}

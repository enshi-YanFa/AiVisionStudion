using System.IO;
using System.Windows;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

public partial class MainWindow
{
    private void OnOpenExecutionTrace(object sender,RoutedEventArgs e)
    {
        var path=_vm.LastTraceDirectory;
        if(string.IsNullOrEmpty(path)||!Directory.Exists(path)){_vm.Status="请先启用“记录逐算子快照”并运行工程。";return;}
        try{System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path){UseShellExecute=true});}
        catch(Exception ex){_vm.Status=ex.Message;}
    }
    private async void OnCompareExecutionTraces(object sender,RoutedEventArgs e)
    {
        var dialog=new Microsoft.Win32.OpenFileDialog{Title="选择基准快照的 manifest.json",Filter="算子快照清单|manifest.json",CheckFileExists=true};
        if(dialog.ShowDialog(this)!=true)return;var baseline=Path.GetDirectoryName(dialog.FileName);
        dialog.Title="选择待比较快照的 manifest.json";if(dialog.ShowDialog(this)!=true)return;var candidate=Path.GetDirectoryName(dialog.FileName);
        var output=Path.Combine(AppContext.BaseDirectory,"UserData","TraceComparisons",DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N")[..8]);
        try
        {
            _vm.Status="正在核对快照文件和逐算子数据…";
            await Task.Run(()=>ExecutionTraceComparison.Compare(baseline,candidate,output));
            _vm.Status="快照对照已生成："+output;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(output,"index.html")){UseShellExecute=true});
        }
        catch(Exception ex){_vm.Status="快照对照失败："+ex.Message;}
    }
}

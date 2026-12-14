using System.IO;
using System.Windows;
using EnshiVision.Licensing;

namespace AiVisionStudio.Views;

public partial class ActivationWindow : Window
{
    private readonly CancellationTokenSource _closed = new();

    public ActivationWindow(string machine, string reason)
    {
        InitializeComponent();
        Code.Text = machine;
        Status.Text = reason;
        ContentRendered += Search;
        Closed += (_, _) => _closed.Cancel();
    }

    private void CopyCode(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(Code.Text); Progress.Text = "机器码已复制，正在等待匹配的授权文件。"; }
        catch { Code.SelectAll(); Code.Focus(); Progress.Text = "请按 Ctrl+C 复制机器码。"; }
    }

    private async void Search(object sender, EventArgs e)
    {
        ContentRendered -= Search;
        var token = _closed.Token;
        var machine = Code.Text;
        try
        {
            while (!token.IsCancellationRequested)
            {
                Progress.Text = "正在自动查找本机和 U 盘上的 ESVision-*.lic …";
                try
                {
                    var path = await LicenseSearch.FindAsync(machine, token);
                    if (token.IsCancellationRequested) return;
                    if (path != null)
                    {
                        // Verify again while reading the copy we will actually cache.
                        OfflineLicense.Import(path, machine);
                        DialogResult = true;
                        return;
                    }
                    Progress.Text = "尚未找到签名、机器码和有效期均匹配的授权。稍后将自动重试。";
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    Progress.Text = "授权读取失败，将自动重试。" + error.Message;
                }
                await Task.Delay(TimeSpan.FromSeconds(20), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { _closed.Dispose(); }
    }
}


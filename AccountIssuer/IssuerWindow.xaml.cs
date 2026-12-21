using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Windows;
using EnshiVision.Licensing;
using Microsoft.Win32;

namespace EnshiVision.Account;
public partial class IssuerWindow : Window
{
    private readonly AccountKey key;
    private static string PrivateFile => Path.Combine(AppContext.BaseDirectory,"签发私钥.p8");
    public IssuerWindow()
    {
        InitializeComponent();
        Account.Text="当前账户  "+WindowsIdentity.GetCurrent().Name+"     电脑  "+Environment.MachineName;
        try
        {
            key=new AccountKey(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "EnshiVision","AccountIssuer"));
            if(key.Enabled) Ready();
            else
            {
                Request.Text=FormatRequest(key.Request());
                Status.Text="等待管理员发放本机专用的 签发绑定.esbind。";
            }
        }
        catch(Exception ex){Enrollment.Visibility=Visibility.Collapsed;Status.Text="无法解锁本机签发凭据。"+ex.Message;}
    }

    private static string FormatRequest(string req) =>
        string.Join(Environment.NewLine,req.Chunk(32).Select(r=>string.Join(" ",r.Chunk(4).Select(c=>new string(c)))));

    private void Ready()
    {
        key.Test();
        Enrollment.Visibility=Visibility.Collapsed;
        Form.Visibility=Actions.Visibility=Visibility.Visible;
        Status.Text="当前 Windows 账户已绑定 · 永久及限期签发自检通过。";
        Backup.Content=key.HasBackup ? "查看备份口令" : "接收备份口令";
        if(key.HasBackup)
        {
            try { key.CheckBackup(PrivateFile); Status.Text+="\n原版备份口令与签发私钥匹配，恢复校验通过。"; }
            catch(Exception ex){ Status.Text+="\n备份检查失败 · "+ex.Message; }
        }
        else if(File.Exists(PrivateFile)) BeginBackup();
    }

    private void ReturnToIssue(object sender,RoutedEventArgs e)
    {
        Enrollment.Visibility=Visibility.Collapsed;
        Form.Visibility=Actions.Visibility=Visibility.Visible;
        Status.Text="当前账户可签发，尚未完成备份口令的接收。";
    }

    private void BeginBackup()
    {
        Request.Text=FormatRequest(key.BackupRequest());
        Hint.Text="原版口令备份请求 · 将本机专用的口令封装文件放到程序旁边，然后点击接收。";
        Recovery.Visibility=Visibility.Collapsed;
        Back.Visibility=Visibility.Visible;
        Bind.Content="接收本账户备份";
        Enrollment.Visibility=Visibility.Visible;
        Form.Visibility=Actions.Visibility=Visibility.Collapsed;
    }

    private void Restore(object sender,RoutedEventArgs e)
    {
        try { key.Recover(PrivateFile,Pass.Password); Ready(); }
        catch(CryptographicException){ Status.Text="备份口令错误或私钥不匹配。"; }
        catch(Exception ex){ Status.Text="恢复失败 · "+ex.Message; }
        finally { Pass.Clear(); }
    }

    private void ShowBackup(object sender,RoutedEventArgs e)
    {
        try
        {
            if(!key.HasBackup){BeginBackup();return;}
            if(MessageBox.Show(this,"下一步会显示原版备份口令。请先停止共享屏幕，确认周围无人旁观。是否继续？",
                "查看备份口令",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
            var text=new System.Windows.Controls.TextBox {Text=key.Reveal(),IsReadOnly=true,TextWrapping=TextWrapping.Wrap,
                FontFamily=new System.Windows.Media.FontFamily("Consolas"),Margin=new Thickness(18),Padding=new Thickness(8)};
            var view=new Window {Owner=this,WindowStartupLocation=WindowStartupLocation.CenterOwner,
                Title="原版备份口令 · 请与私钥分开保存 · 60 秒后关闭",Width=530,SizeToContent=SizeToContent.Height,Content=text};
            var timer=new System.Windows.Threading.DispatcherTimer {Interval=TimeSpan.FromMinutes(1)};
            timer.Tick+=(_,_)=>view.Close();
            view.Closed+=(_,_)=>{timer.Stop();text.Clear();};
            timer.Start();
            view.ShowDialog();
        }
        catch(Exception ex){Status.Text="读取备份失败 · "+ex.Message;}
    }

    private void Enroll(object sender,RoutedEventArgs e)
    {
        try
        {
            bool backup=key.Enabled;
            var path=Path.Combine(AppContext.BaseDirectory,backup ? "口令备份.esbackup" : "签发绑定.esbind");
            if(!File.Exists(path))throw new FileNotFoundException("请将 "+Path.GetFileName(path)+" 放在本程序旁边。");
            if(new FileInfo(path).Length>4096)throw new InvalidDataException("无效绑定文件。");
            if(backup) key.ReceiveBackup(File.ReadAllBytes(path),PrivateFile);
            else key.Import(File.ReadAllBytes(path));
            Ready();
        }
        catch(CryptographicException){Status.Text="绑定文件与当前账户不匹配或文件损坏。";}
        catch(Exception ex){Status.Text="绑定失败 · "+ex.Message;}
    }


    private void Issue(object sender, RoutedEventArgs e)
    {
        try
        {
            var machine = LicenseFormat.Request(Code.Text);
            var preview = Validity.Deadline(DateTimeOffset.UtcNow);
            if (machine.Contains('#') && !Validity.ConfirmRecovery(this, machine, preview)) return;
            var save = new SaveFileDialog
            {
                Filter = "授权文件 (*.lic)|*.lic", DefaultExt = ".lic",
                FileName = $"ESVision-{machine[..8]}.lic", OverwritePrompt = true
            };
            if (save.ShowDialog(this) != true) return;
            if (!System.IO.Enumeration.FileSystemName.MatchesSimpleExpression("ESVision-*.lic", Path.GetFileName(save.FileName), true))
                throw new FormatException("请保留 ESVision- 开头和 .lic 扩展名，以便客户软件自动读取。");
            var issuedAt = DateTimeOffset.UtcNow;
            var until = Validity.Deadline(issuedAt);
            var license = key.Sign(machine, until, issuedAt);
            File.WriteAllText(save.FileName, license);
            Status.Text = (machine.Contains('#') ? "已签发恢复授权 · " : "已签发并校验 · ") + LicenseFormat.Describe(until) + "\n只将此 .lic 文件交给客户。" + save.FileName;
        }
        catch (CryptographicException) { Status.Text = "本机签发凭据无法解锁，请确认电脑和 Windows 账户。"; }
        catch (Exception ex) { Status.Text = "签发失败 · " + ex.Message; }
        
    }

    internal static string Check(string content, string expectedMachine)
    {
        var fields = content.Trim().Split('|');
        if (fields.Length != 4) throw new FormatException("授权文件格式有误。");
        var machine = string.IsNullOrWhiteSpace(expectedMachine) ? fields[1] : expectedMachine;
        var validity = LicenseFormat.Describe(LicenseFormat.Verify(content, machine));
        return $"签名及有效期校验通过 · {validity}\n机器码  {fields[1]}";
    }

    private void CheckFile(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "授权文件 (*.lic)|*.lic" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            using var stream = File.OpenRead(dialog.FileName);
            if (stream.Length > 4096) throw new FormatException("授权文件过大。");
            using var reader = new StreamReader(stream);
            Status.Text = Check(reader.ReadToEnd(), Code.Text);
        }
        catch (Exception ex) { Status.Text = "校验失败 · " + ex.Message; }
    }
}


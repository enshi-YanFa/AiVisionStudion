using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using EnshiVision.Licensing;
using Microsoft.Win32;

namespace EnshiVision.Issuer;

public partial class IssuerWindow : Window
{
    private readonly string savedPassword;
    public IssuerWindow()
    {
        InitializeComponent();
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "EnshiVision", "LicenseIssuer", "password.dpapi");
        try
        {
            savedPassword = Encoding.UTF8.GetString(ProtectedData.Unprotect(
                File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Status.Text = "请使用与 U 盘签发私钥配套的备份口令。";
        }
        if (savedPassword != null)
        {
            PasswordLabel.Visibility = Password.Visibility = Visibility.Collapsed;
            Status.Text = "签发口令已由当前 Windows 帐户解锁。请将口令与私钥分开备份。";
        }
        else Backup.Visibility = Visibility.Collapsed;
    }

    private void ShowBackup(object sender, RoutedEventArgs e)
    {
        new Window
        {
            Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Title = "备份签发口令 · 请单独保管", Width = 430, SizeToContent = SizeToContent.Height,
            Content = new TextBox { Text = savedPassword, IsReadOnly = true, Margin = new Thickness(18), Padding = new Thickness(5) }
        }.ShowDialog();
    }

    internal static string Sign(string machine, DateTimeOffset? until, string password, string keyFile, DateTimeOffset? issuedAt = null)
    {
        using var signer = ECDsa.Create();
        signer.ImportEncryptedPkcs8PrivateKey(password, File.ReadAllBytes(keyFile), out _);
        if (Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo()) != IssuerPublicKey.Value)
            throw new CryptographicException("此私钥与当前软件版本不配套。");
        var payload = LicenseFormat.Payload(machine, until, issuedAt);
        var signature = signer.SignData(Encoding.UTF8.GetBytes(payload), HashAlgorithmName.SHA256);
        var license = payload + "|" + Convert.ToBase64String(signature);
        LicenseFormat.Verify(license, machine);
        return license;
    }

    private void Issue(object sender, RoutedEventArgs e)
    {
        try
        {
            string machine = LicenseFormat.Request(Code.Text);
            var preview = Validity.Deadline(DateTimeOffset.UtcNow);
            if (machine.Contains('#') && !Validity.ConfirmRecovery(this, machine, preview)) return;
            var save = new SaveFileDialog { Filter = "授权文件 (*.lic)|*.lic", FileName = $"ESVision-{machine[..8]}.lic" };
            if (save.ShowDialog(this) != true) return;
            var issuedAt = DateTimeOffset.UtcNow;
            var until = Validity.Deadline(issuedAt);
            var license = Sign(machine, until, savedPassword ?? Password.Password,
                Path.Combine(AppContext.BaseDirectory, "签发私钥.p8"), issuedAt);
            File.WriteAllText(save.FileName, license);
            Status.Text = (machine.Contains('#') ? "已签发恢复授权 · " : "已签发并校验 · ") + LicenseFormat.Describe(until) + "\n只将此 .lic 文件交给客户。" + save.FileName;
        }
        catch (Exception ex) { Status.Text = "签发失败 · " + ex.Message; }
    }
}

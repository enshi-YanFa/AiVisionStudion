using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using EnshiVision.Licensing;
using Microsoft.Win32;

namespace EnshiVision.Portable;

public partial class IssuerWindow : Window
{
    private static string KeyFile => Path.Combine(AppContext.BaseDirectory, "便携签发凭据.eskey");

    public IssuerWindow()
    {
        InitializeComponent();
        Status.Text = File.Exists(KeyFile)
            ? "已找到便携签发凭据。只把生成的 .lic 文件交给对应客户。"
            : "缺少便携签发凭据.eskey。请将它和本程序放在同一目录。";
    }

    internal static string Sign(string machine, DateTimeOffset? until, string password, string keyFile, DateTimeOffset? issuedAt = null)
    {
        if (string.IsNullOrWhiteSpace(password)) throw new FormatException("请输入便携签发口令。");
        if (!File.Exists(keyFile)) throw new FileNotFoundException("请将便携签发凭据.eskey 放到程序旁边。");
        var payload = LicenseFormat.Payload(machine, until, issuedAt);
        using var signer = ECDsa.Create();
        using var stream = File.OpenRead(keyFile);
        if (stream.Length is <= 0 or > 4096) throw new InvalidDataException("签发凭据长度异常。");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        signer.ImportEncryptedPkcs8PrivateKey(password.Trim(), bytes, out var count);
        if (count != bytes.Length || Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo()) != IssuerPublicKey.Value)
            throw new InvalidDataException("签发凭据与已发布的软件不配套。");
        var signature = signer.SignData(Encoding.UTF8.GetBytes(payload), HashAlgorithmName.SHA256);
        var license = payload + "|" + Convert.ToBase64String(signature);
        LicenseFormat.Verify(license, machine);
        return license;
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
            var license = Sign(machine, until, Password.Password, KeyFile, issuedAt);
            File.WriteAllText(save.FileName, license);
            Status.Text = (machine.Contains('#') ? "已签发恢复授权 · " : "已签发并校验 · ") + LicenseFormat.Describe(until) + "\n只将此 .lic 文件交给客户。" + save.FileName;
        }
        catch (CryptographicException) { Status.Text = "口令错误或签发凭据损坏。请向授权管理员核对。"; }
        catch (Exception ex) { Status.Text = "签发失败 · " + ex.Message; }
        finally { Password.Clear(); }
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

using System.IO;
using System.Security.Cryptography;
using System.Text;
using EnshiVision.Licensing;

namespace EnshiVision.Account;

internal sealed partial class AccountKey
{
    private string BackupRequestPath => Path.Combine(directory, "backup-request.dpapi");
    private string BackupPath => Path.Combine(directory, "backup-password.dpapi");
    internal bool HasBackup => File.Exists(BackupPath);

    internal string BackupRequest()
    {
        if (!Enabled || HasBackup) throw new InvalidOperationException("当前状态不能申请口令备份。");
        Test();
        using var transport = Transport(BackupRequestPath);
        var q = transport.ExportParameters(false).Q;
        return Convert.ToHexString(q.X) + Convert.ToHexString(q.Y);
    }

    private static ECDsa Unlock(string path, byte[] password)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("请将原版签发私钥.p8放到本程序旁边。");
        if (new FileInfo(path).Length is <= 0 or > 4096) throw new InvalidDataException("加密私钥格式有误。");
        var bytes = File.ReadAllBytes(path);
        var signer = ECDsa.Create();
        try
        {
            signer.ImportEncryptedPkcs8PrivateKey(password, bytes, out int count);
            if (count != bytes.Length || Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo()) != IssuerPublicKey.Value)
                throw new CryptographicException("签发私钥与本软件不匹配。");
            return signer;
        }
        catch { signer.Dispose(); throw; }
    }

    internal void ReceiveBackup(byte[] envelope, string keyFile)
    {
        if (!Enabled || HasBackup || !File.Exists(BackupRequestPath))
            throw new InvalidOperationException("当前账户没有待完成的口令备份请求。");
        Test();
        var password = Decrypt(envelope, BackupRequestPath);
        try
        {
            using var signer = Unlock(keyFile, password);
            Save(BackupPath, password);
        }
        finally { CryptographicOperations.ZeroMemory(password); }
        File.Delete(BackupRequestPath);
    }

    internal void CheckBackup(string keyFile)
    {
        var password = Load(BackupPath);
        try { using var signer = Unlock(keyFile, password); }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    internal string Reveal()
    {
        using var signer = ReadSigner(Load(Stored));
        var password = Load(BackupPath);
        try { return Encoding.UTF8.GetString(password); }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    internal void Recover(string keyFile, string input)
    {
        if (Enabled || HasBackup) throw new InvalidOperationException("已有账户凭据，不能覆盖。");
        var password = Encoding.UTF8.GetBytes(input.Trim());
        try
        {
            using var signer = Unlock(keyFile, password);
            Save(Stored, signer.ExportPkcs8PrivateKey());
            Save(BackupPath, password);
        }
        finally { CryptographicOperations.ZeroMemory(password); }
        File.Delete(Pending);
    }
}

using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using EnshiVision.Licensing;

namespace EnshiVision.Account;

internal sealed partial class AccountKey
{
    private readonly string directory;
    private readonly byte[] entropy;
    private string Pending => Path.Combine(directory,"pairing.dpapi");
    private string Stored => Path.Combine(directory,"issuer.dpapi");
    internal bool Enabled => File.Exists(Stored);

    internal AccountKey(string directory)
    {
        this.directory=directory;
        var sid=WindowsIdentity.GetCurrent().User?.Value ?? throw new InvalidOperationException("无法读取 Windows 用户。");
        var machine=Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography","MachineGuid",null) as string;
        if (string.IsNullOrWhiteSpace(machine)) throw new InvalidOperationException("无法识别本机。");
        entropy=SHA256.HashData(Encoding.UTF8.GetBytes("ESVision/account/v1|"+sid+"|"+machine));
    }

    private void Save(string path, byte[] secret)
    {
        try
        {
            var blob=ProtectedData.Protect(secret,entropy,DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(directory);
            var tmp=Path.Combine(directory,Guid.NewGuid().ToString("N")+".tmp");
            try { File.WriteAllBytes(tmp,blob); File.Move(tmp,path,false); }
            finally { File.Delete(tmp); }
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }
    private byte[] Load(string path)=>ProtectedData.Unprotect(File.ReadAllBytes(path),entropy,DataProtectionScope.CurrentUser);

    private ECDiffieHellman Transport(string path)
    {
        var key=ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            if (!File.Exists(path)) Save(path,key.ExportPkcs8PrivateKey());
            var bytes=Load(path);
            try {key.ImportPkcs8PrivateKey(bytes,out _);}
            finally {CryptographicOperations.ZeroMemory(bytes);}
            return key;
        }
        catch {key.Dispose();throw;}
    }
    internal string Request()
    {
        if (Enabled) throw new InvalidOperationException("已有签发权限。");
        using var key=Transport(Pending);
        var q=key.ExportParameters(false).Q;
        return Convert.ToHexString(q.X)+Convert.ToHexString(q.Y);
    }

    private static ECDsa ReadSigner(byte[] data)
    {
        var key=ECDsa.Create();
        try
        {
            key.ImportPkcs8PrivateKey(data,out int length);
            if(length!=data.Length || Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())!=IssuerPublicKey.Value)
                throw new CryptographicException("无效签发密钥。");
            return key;
        }
        catch {key.Dispose();throw;}
        finally {CryptographicOperations.ZeroMemory(data);}
    }

    internal void Import(byte[] envelope)
    {
        if (Enabled) throw new InvalidOperationException("已绑定，不能覆盖。");
        using var signer=ReadSigner(Decrypt(envelope,Pending));
        Save(Stored,signer.ExportPkcs8PrivateKey());
        File.Delete(Pending);
    }

    private byte[] Decrypt(byte[] envelope,string path)
    {
        if (envelope.Length is < 93 or > 4096) throw new InvalidDataException("绑定文件无效。");
        using var key=Transport(path);
        using var source=ECDiffieHellman.Create(new ECParameters {Curve=ECCurve.NamedCurves.nistP256,
            Q=new ECPoint{ X=envelope[..32],Y=envelope[32..64] }});
        var aesKey=key.DeriveKeyFromHash(source.PublicKey,HashAlgorithmName.SHA256);
        var data=new byte[envelope.Length-92];
        try
        {
            using var aes=new AesGcm(aesKey,16);
            aes.Decrypt(envelope.AsSpan(64,12),envelope.AsSpan(92),envelope.AsSpan(76,16),data,key.ExportSubjectPublicKeyInfo());
            return data;
        }
        catch { CryptographicOperations.ZeroMemory(data); throw; }
        finally {CryptographicOperations.ZeroMemory(aesKey);}
    }

    internal string Sign(string machine,DateOnly? until)
    {
        if (until < DateOnly.FromDateTime(DateTime.Today)) throw new FormatException("到期日期已过。");
        using var key=ReadSigner(Load(Stored));
        var payload=LicenseFormat.Payload(machine,until);
        var result=payload+"|"+Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(payload),HashAlgorithmName.SHA256));
        LicenseFormat.Verify(result,machine);
        return result;
    }
    internal void Test()
    {
        string machine=Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        Sign(machine,null);
        Sign(machine,DateOnly.FromDateTime(DateTime.Today));
    }
}

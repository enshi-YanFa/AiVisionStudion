using System.Security.Cryptography;
using System.Text.Json;
using SealInspection.Contracts;

namespace SealInspection.Fusion;
public static class RegistrationLoader
{
    public static (ImageRegistration? Registration,string Message) Load(string workspace,SampleRecipe sample)
    {
        if(sample.PairingStatus=="MANUAL_REVIEW_REQUIRED")return(null,"输入已更换，需要重新配准。");
        string path=Path.Combine(workspace,"SealInspection/registration_bindings.json");
        if(!File.Exists(path))return(null,"未提供与这组输入绑定的配准。");
        using var document=JsonDocument.Parse(File.ReadAllText(path));
        if(!document.RootElement.TryGetProperty(sample.Id,out var entry))return(null,"当前样品没有配准记录。");
        string Sha(string source){using var stream=File.OpenRead(source);return Convert.ToHexString(SHA256.HashData(stream));}
        if(!string.Equals(Sha(sample.EcdPath),entry.GetProperty("ecd_sha256").GetString(),StringComparison.OrdinalIgnoreCase)||
           !string.Equals(Sha(sample.PhotoPath),entry.GetProperty("photo_sha256").GetString(),StringComparison.OrdinalIgnoreCase))
            return(null,"输入内容与配准记录不一致，已停用关联；两路仍可独立检测。");
        var h=entry.GetProperty("matrix").EnumerateArray().Select(v=>v.GetDouble()).ToArray();
        try{Projection.Inverse(h);}catch(ArgumentException){return(null,"配准矩阵无效，已停用关联。");}
        return(new ImageRegistration{ScanMmToPhotoPixels=h},"使用已有图像近似配准，仅用于定位复核；60 像素搜索邻域不是测量误差界限。");
    }
}
public static class Projection
{
    public static ImagePoint Map(double[] h,double x,double y)
    {
        double d=h[6]*x+h[7]*y+h[8];if(!double.IsFinite(d)||Math.Abs(d)<1e-10)throw new ArgumentException("投影分母无效");
        double u=(h[0]*x+h[1]*y+h[2])/d,v=(h[3]*x+h[4]*y+h[5])/d;
        if(!double.IsFinite(u+v))throw new ArgumentException("投影坐标无效");return new(u,v);
    }
    public static double[] Inverse(double[] h)
    {
        if(h.Length!=9||h.Any(v=>!double.IsFinite(v)))throw new ArgumentException("配准矩阵无效");
        double[] a=[h[4]*h[8]-h[5]*h[7],h[2]*h[7]-h[1]*h[8],h[1]*h[5]-h[2]*h[4],
                    h[5]*h[6]-h[3]*h[8],h[0]*h[8]-h[2]*h[6],h[2]*h[3]-h[0]*h[5],
                    h[3]*h[7]-h[4]*h[6],h[1]*h[6]-h[0]*h[7],h[0]*h[4]-h[1]*h[3]];
        double det=h[0]*a[0]+h[1]*a[3]+h[2]*a[6];if(Math.Abs(det)<1e-12)throw new ArgumentException("配准矩阵不可逆");
        return a.Select(v=>v/det).ToArray();
    }
}

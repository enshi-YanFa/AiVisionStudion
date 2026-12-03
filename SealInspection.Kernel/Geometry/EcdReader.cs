using System.Text;
using SealInspection.Contracts;
namespace SealInspection.Geometry;

public static class EcdReader
{
    public static ScanGrid Read(string path)
    {
        using var stream=File.OpenRead(path);using var r=new BinaryReader(stream);
        if(stream.Length<10240)throw new InvalidDataException("ECD头不完整");
        int version=r.ReadInt32(),w=r.ReadInt32(),h=r.ReadInt32();double dx=r.ReadDouble(),dy=r.ReadDouble();
        // Fixed-width C string: bytes after its first NUL are reserved, not text.
        string sig=Encoding.ASCII.GetString(r.ReadBytes(32)).Split('\0')[0];
        if(version!=2||sig!="SSZN2021 V00000003")throw new InvalidDataException("仅支持已经验证的 SSZN v2 ECD 格式");
        if(w<=0||h<=0||w>100000||h>100000||!double.IsFinite(dx+dy)||dx<=0||dy<=0)throw new InvalidDataException("ECD尺寸/间距异常");
        long n=(long)w*h;if(n>100_000_000||stream.Length!=10240+n*5+h*4L)throw new InvalidDataException("ECD数据长度异常");
        var z=new float[n];var valid=new bool[n];stream.Position=10240;
        for(int i=0;i<n;i++){int v=r.ReadInt32();valid[i]=v!=-1000000000;z[i]=valid[i]?(float)(v*1e-5):float.NaN;}
        stream.Position=10240+n*4+h*4L;var gray=r.ReadBytes((int)n);
        return new ScanGrid(w,h,dx,dy,z,gray,valid);
    }
    public static ScanGrid Resample(ScanGrid s,double step,CancellationToken token)
    {
        int w=(int)Math.Ceiling((s.Width-1)*s.Dx/step),h=(int)Math.Ceiling((s.Height-1)*s.Dy/step);
        if(w<=0||h<=0||(long)w*h>20_000_000)throw new ArgumentException("分析网格尺寸超限");
        var z=new float[w*h];var g=new byte[z.Length];var ok=new bool[z.Length];
        for(int y=0;y<h;y++){token.ThrowIfCancellationRequested();double sy=y*step/s.Dy;int y0=(int)sy;double fy=sy-y0;
            for(int x=0;x<w;x++){double sx=x*step/s.Dx;int x0=(int)sx;double fx=sx-x0;int i=y*w+x;
                if(x0+1>=s.Width||y0+1>=s.Height){z[i]=float.NaN;continue;}
                int a=y0*s.Width+x0,b=a+1,c=a+s.Width,d=c+1;double wa=(1-fx)*(1-fy),wb=fx*(1-fy),wc=(1-fx)*fy,wd=fx*fy;
                ok[i]=(wa<1e-9||s.Valid[a])&&(wb<1e-9||s.Valid[b])&&(wc<1e-9||s.Valid[c])&&(wd<1e-9||s.Valid[d]);
                double sum=0;if(wa>1e-9)sum+=wa*s.Z[a];if(wb>1e-9)sum+=wb*s.Z[b];if(wc>1e-9)sum+=wc*s.Z[c];if(wd>1e-9)sum+=wd*s.Z[d];
                z[i]=ok[i]?(float)sum:float.NaN;g[i]=(byte)Math.Clamp((int)(wa*s.Gray[a]+wb*s.Gray[b]+wc*s.Gray[c]+wd*s.Gray[d]),0,255);
            }}return new ScanGrid(w,h,step,step,z,g,ok);
    }
}

namespace SealInspection.Geometry;
internal static class Numerics
{
    public static double Median(IEnumerable<double> source){var a=source.ToArray();if(a.Length==0)return 0;Array.Sort(a);return (a[(a.Length-1)/2]+a[a.Length/2])/2;}
    public static double[] Solve3(double[,] a,double[] b){var m=new double[3,4];for(int r=0;r<3;r++){for(int c=0;c<3;c++)m[r,c]=a[r,c];m[r,3]=b[r];}
        for(int c=0;c<3;c++){int pivot=c;for(int r=c+1;r<3;r++)if(Math.Abs(m[r,c])>Math.Abs(m[pivot,c]))pivot=r;if(Math.Abs(m[pivot,c])<1e-12)throw new InvalidDataException("基板点不足以拟合平面");for(int j=c;j<4;j++)(m[c,j],m[pivot,j])=(m[pivot,j],m[c,j]);double v=m[c,c];for(int j=c;j<4;j++)m[c,j]/=v;for(int r=0;r<3;r++)if(r!=c){v=m[r,c];for(int j=c;j<4;j++)m[r,j]-=v*m[c,j];}}
        return [m[0,3],m[1,3],m[2,3]];
    }
    public static float[] Blur(float[] a,int w,int h,double sigma){int r=Math.Max(1,(int)Math.Ceiling(sigma*3));double[] k=Enumerable.Range(-r,r*2+1).Select(x=>Math.Exp(-x*x/(2*sigma*sigma))).ToArray();double sum=k.Sum();for(int i=0;i<k.Length;i++)k[i]/=sum;var b=new float[a.Length];var c=new float[a.Length];
        Parallel.For(0,h,y=>{for(int x=0;x<w;x++){double v=0;for(int j=-r;j<=r;j++){int q=x+j;if(q>=0&&q<w)v+=a[y*w+q]*k[j+r];}b[y*w+x]=(float)v;}});
        Parallel.For(0,h,y=>{for(int x=0;x<w;x++){double v=0;for(int j=-r;j<=r;j++){int q=y+j;if(q>=0&&q<h)v+=b[q*w+x]*k[j+r];}c[y*w+x]=(float)v;}});return c;
    }
    public static double[] Smooth(double[] a,double sigma){int r=Math.Max(1,(int)Math.Ceiling(sigma*3));var b=new double[a.Length];for(int i=0;i<a.Length;i++){double sum=0,den=0;for(int d=-r;d<=r;d++){double k=Math.Exp(-d*d/(2*sigma*sigma));sum+=a[Math.Clamp(i+d,0,a.Length-1)]*k;den+=k;}b[i]=sum/den;}return b;}
}

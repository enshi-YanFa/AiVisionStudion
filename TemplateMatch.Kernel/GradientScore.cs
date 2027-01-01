using System.Numerics;
using System.Runtime.CompilerServices;
using V = System.Numerics.Vector<float>;

namespace TemplateMatch.Kernel;

public readonly record struct Tap(int Offset, float U, float V, int X = 0, int Y = 0);

public static class GradientScore
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static V Batch(Tap[] taps, int polarity, float[] u, float[] v, int center)
    {
        var dot = V.Zero;
        foreach (ref readonly var t in taps.AsSpan())
        {
            int offset = center + t.Offset;
            var d = new V(u, offset) * t.U + new V(v, offset) * t.V;
            dot += polarity == 2 ? Vector.Abs(d) : d;
        }
        if (polarity == 1) dot = Vector.Abs(dot);
        return Vector.Min(V.One, dot / new V(taps.Length));
    }

    // Refinement samples the same pattern on adjacent rows. Reuse each
    // projected tap and its two broadcast coefficients for all three rows.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void ThreeRows(Tap[] taps,int polarity,float[] u,float[] v,int center,int stride,Span<V> output)
    {
        var a=V.Zero;
        var b=V.Zero;
        var c=V.Zero;
        foreach(ref readonly var t in taps.AsSpan())
        {
            int i=center+t.Offset;
            var p=new V(u,i)*t.U + new V(v,i)*t.V;
            var q=new V(u,i+stride)*t.U + new V(v,i+stride)*t.V;
            var r=new V(u,i+2*stride)*t.U + new V(v,i+2*stride)*t.V;
            if(polarity==2) { p=Vector.Abs(p); q=Vector.Abs(q); r=Vector.Abs(r); }
            a+=p; b+=q; c+=r;
        }
        if(polarity==1) { a=Vector.Abs(a); b=Vector.Abs(b); c=Vector.Abs(c); }
        var length=new V(taps.Length);
        output[0]=Vector.Min(V.One,a/length);
        output[1]=Vector.Min(V.One,b/length);
        output[2]=Vector.Min(V.One,c/length);
    }

    // A strip holds one row of spatial cells. Track discovery order as well as
    // maxima to preserve the original tie break on identical scores.
    public struct Cell
    {
        public int X, Y, Order;
        public float Score;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Row(Tap[] taps, int polarity, float[] u, float[] v, int width,
        int left, int right, int y, int cellWidth, double cutoff, Cell[] strip, ref int order)
    {
        int x=left;
        // Keep four independent accumulators in flight. Each lane still sums
        // taps in the original order, including the sign of each gradient.
        int n=V.Count;
        var length=new V(taps.Length);
        for(; x+4*n-1<=right; x+=4*n)
        {
            var a=V.Zero;
            var b=V.Zero;
            var c=V.Zero;
            var d=V.Zero;
            int center=y*width+x;
            foreach(ref readonly var t in taps.AsSpan())
            {
                int i=center+t.Offset;
                // Bounds are validated once per four-vector load, for both planes.
                var us=u.AsSpan(i,4*n);
                var vs=v.AsSpan(i,4*n);
                ref float ux=ref us[0];
                ref float vy=ref vs[0];
                var p=Vector.LoadUnsafe(ref ux)*t.U + Vector.LoadUnsafe(ref vy)*t.V;
                var q=Vector.LoadUnsafe(ref ux,(nuint)n)*t.U + Vector.LoadUnsafe(ref vy,(nuint)n)*t.V;
                var r=Vector.LoadUnsafe(ref ux,(nuint)(2*n))*t.U + Vector.LoadUnsafe(ref vy,(nuint)(2*n))*t.V;
                var s=Vector.LoadUnsafe(ref ux,(nuint)(3*n))*t.U + Vector.LoadUnsafe(ref vy,(nuint)(3*n))*t.V;
                if(polarity==2)
                {
                    p=Vector.Abs(p); q=Vector.Abs(q); r=Vector.Abs(r); s=Vector.Abs(s);
                }
                a+=p; b+=q; c+=r; d+=s;
            }
            if(polarity==1)
            {
                a=Vector.Abs(a); b=Vector.Abs(b); c=Vector.Abs(c); d=Vector.Abs(d);
            }
            Store(Vector.Min(V.One,a/length),x,n,y,cellWidth,cutoff,strip,ref order);
            Store(Vector.Min(V.One,b/length),x+n,n,y,cellWidth,cutoff,strip,ref order);
            Store(Vector.Min(V.One,c/length),x+2*n,n,y,cellWidth,cutoff,strip,ref order);
            Store(Vector.Min(V.One,d/length),x+3*n,n,y,cellWidth,cutoff,strip,ref order);
        }
        for(;x<=right;x+=n)
            Store(Batch(taps,polarity,u,v,y*width+x),x,Math.Min(n,right-x+1),y,cellWidth,cutoff,strip,ref order);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Store(V batch,int x,int count,int y,int cellWidth,double cutoff,Cell[] strip,ref int order)
    {
        if(!Vector.GreaterThanAny(batch,V.Zero)) return;
        int index=x/cellWidth, boundary=(index+1)*cellWidth;
        for(int lane=0;lane<count;lane++)
        {
            if(x+lane==boundary) { index++; boundary+=cellWidth; }
            float score=batch[lane];
            if(score<=0 || score<cutoff) continue;
            ref Cell cell=ref strip[index];
            if(score<=cell.Score) continue;
            if(cell.Score==0) cell.Order=order++;
            cell.Score=score;
            cell.X=x+lane;
            cell.Y=y;
        }
    }
}

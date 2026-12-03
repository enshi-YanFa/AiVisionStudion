// GP3 front construction is ported from Point Cloud Library 1.14.1 (BSD-3-Clause).
// See GreedySurfaceMesh.Front.cs for the retained upstream copyright and license.
// Local k-d search, covariance eigensolver and this API are source-owned C#.
namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Local normal estimation and PCL GP3 advancing-front surface reconstruction.
/// The algorithm assumes locally smooth, sufficiently sampled surfaces. It is not a
/// watertight/manifold guarantee and does not infer surfaces across missing samples.</summary>
public static partial class GreedySurfaceMesh
{
    public readonly record struct Vertex(double X,double Y,double Z)
    {
        public bool Finite=>double.IsFinite(X)&&double.IsFinite(Y)&&double.IsFinite(Z);
        public static Vertex operator +(Vertex a,Vertex b)=>new(a.X+b.X,a.Y+b.Y,a.Z+b.Z);
        public static Vertex operator -(Vertex a,Vertex b)=>new(a.X-b.X,a.Y-b.Y,a.Z-b.Z);
        public static Vertex operator *(Vertex a,double b)=>new(a.X*b,a.Y*b,a.Z*b);
        public static Vertex operator *(double b,Vertex a)=>a*b;
        public static Vertex operator /(Vertex a,double b)=>a*(1/b);
        public double dot(Vertex b)=>X*b.X+Y*b.Y+Z*b.Z;
        public Vertex cross(Vertex b)=>new(Y*b.Z-Z*b.Y,Z*b.X-X*b.Z,X*b.Y-Y*b.X);
        public double squaredNorm()=>dot(this);
        public double norm()=>Math.Sqrt(squaredNorm());
        internal Vertex unitOrthogonal()
        {
            // Eigen's Vector3 unitOrthogonal branch, used by the GP3 projection basis.
            if(Math.Abs(X)>1e-12*Math.Abs(Z)||Math.Abs(Y)>1e-12*Math.Abs(Z))
            {double d=1/Math.Sqrt(X*X+Y*Y);return new(-Y*d,X*d,0);}
            double r=1/Math.Sqrt(Y*Y+Z*Z);return new(0,-Z*r,Y*r);
        }
    }
    public sealed record Options(double SearchRadius,int MaxSearchNeighbours,double Mu,
        int NormalNeighbors=0,double MinimumAngle=Math.PI/18,double MaximumAngle=2*Math.PI/3,
        double MaximumSurfaceAngle=Math.PI/4,bool NormalConsistency=false);
    public readonly record struct Triangle(int A,int B,int C);
    public sealed record Result(IReadOnlyList<Triangle> Triangles,IReadOnlyList<Vertex> Normals,
        IReadOnlyList<int> PointStates,double Area,int InvalidNormals,int DegenerateTriangles,
        int DuplicateTriangles,int NeighborhoodBoundaryRequests);

    public static Result Reconstruct(IReadOnlyList<Vertex> points,Options options,CancellationToken cancellation=default)
    {
        ArgumentNullException.ThrowIfNull(points);ArgumentNullException.ThrowIfNull(options);
        cancellation.ThrowIfCancellationRequested();
        if(points.Count<3)throw new ArgumentException("GP3 曲面重建至少需要三个点");
        if(!double.IsFinite(options.SearchRadius)||options.SearchRadius<=0||!double.IsFinite(options.Mu)||options.Mu<=0
            ||options.MaxSearchNeighbours<3||options.MaxSearchNeighbours>100000
            ||options.NormalNeighbors is <0 or 1 or 2||options.NormalNeighbors>100000
            ||!double.IsFinite(options.MinimumAngle)||!double.IsFinite(options.MaximumAngle)||!double.IsFinite(options.MaximumSurfaceAngle)
            ||options.MinimumAngle<0||options.MinimumAngle>=Math.PI/3||options.MaximumAngle<=options.MinimumAngle||options.MaximumAngle>=Math.PI
            ||options.MaximumSurfaceAngle<=0||options.MaximumSurfaceAngle>Math.PI)
            throw new ArgumentException("GP3 搜索半径、邻点数量、Mu 或角度约束无效");
        var coordinates=points.ToArray();if(coordinates.Any(p=>!p.Finite||!float.IsFinite((float)p.X)||!float.IsFinite((float)p.Y)||!float.IsFinite((float)p.Z)))throw new ArgumentException("GP3 输入包含非有限坐标或超出单精度坐标范围");
        // Exact duplicate positions cannot supply a positive nearest-neighbor distance.
        // Reject explicitly instead of silently inventing a Mu radius or changing indices.
        if(coordinates.Select(p=>new FVertex(p)).Distinct().Count()!=coordinates.Length)throw new ArgumentException("GP3 输入包含重复坐标或单精度下无法区分的坐标，请先去重");
        var tree=new NeighborTree(coordinates,cancellation);
        int normalK=Math.Min(coordinates.Length,options.NormalNeighbors==0?options.MaxSearchNeighbours:options.NormalNeighbors);
        var normals=new Vertex[coordinates.Length];var valid=new bool[coordinates.Length];
        var parallel=new ParallelOptions{CancellationToken=cancellation,MaxDegreeOfParallelism=Math.Min(8,Environment.ProcessorCount)};
        Parallel.For(0,coordinates.Length,parallel,i=>{
            var (neighbors,_)=tree.Find(i,normalK,cancellation);
            valid[i]=EstimateNormal(coordinates,neighbors,out normals[i]);
            // PCL NormalEstimation's default viewpoint is (0,0,0).
            if(valid[i]&&normals[i].dot(coordinates[i])>0)normals[i]=normals[i]*-1;
        });
        var front=new Front(coordinates,normals,valid,tree,options,cancellation);
        var triangles=front.Run();double area=0,compensation=0;int degenerate=0,duplicates=0;
        var seen=new HashSet<(int,int,int)>();
        foreach(var t in triangles)
        {
            cancellation.ThrowIfCancellationRequested();
            double a=(coordinates[t.B]-coordinates[t.A]).cross(coordinates[t.C]-coordinates[t.A]).norm()/2;
            if(!(a>0)||!double.IsFinite(a)){degenerate++;continue;}
            int lo=Math.Min(t.A,Math.Min(t.B,t.C)),hi=Math.Max(t.A,Math.Max(t.B,t.C));
            if(!seen.Add((lo,t.A+t.B+t.C-lo-hi,hi)))duplicates++;
            // Retain the published GP3 triangle set; do not hide overlapping triangles
            // with an uncalibrated area correction. Duplicate diagnostics are exposed.
            double y=a-compensation,sum=area+y;compensation=(sum-area)-y;area=sum;
        }
        if(area<=0||!double.IsFinite(area))throw new ArgumentException("当前参数没有形成有效 GP3 表面三角形");
        return new(triangles,normals,front.States,area,valid.Count(v=>!v),degenerate,duplicates,front.NeighborhoodBoundaryRequests);
    }

    private static bool EstimateNormal(Vertex[] points,int[] neighbors,out Vertex normal)
    {
        normal=default;if(neighbors.Length<3)return false;var center=default(Vertex);
        foreach(int i in neighbors)center+=points[i];center/=neighbors.Length;
        var a=new double[3,3];var vectors=new double[3,3];for(int i=0;i<3;i++)vectors[i,i]=1;
        foreach(int i in neighbors)
        {
            var p=points[i]-center;
            a[0,0]+=p.X*p.X;a[0,1]+=p.X*p.Y;a[0,2]+=p.X*p.Z;
            a[1,1]+=p.Y*p.Y;a[1,2]+=p.Y*p.Z;a[2,2]+=p.Z*p.Z;
        }
        a[1,0]=a[0,1];a[2,0]=a[0,2];a[2,1]=a[1,2];double trace=a[0,0]+a[1,1]+a[2,2];if(!(trace>0))return false;
        for(int iteration=0;iteration<32;iteration++)
        {
            int p=0,q=1;for(int i=0;i<3;i++)for(int j=i+1;j<3;j++)if(Math.Abs(a[i,j])>Math.Abs(a[p,q])){p=i;q=j;}
            if(Math.Abs(a[p,q])<=1e-15*trace)break;
            double angle=.5*Math.Atan2(2*a[p,q],a[q,q]-a[p,p]),c=Math.Cos(angle),s=Math.Sin(angle);
            double app=a[p,p],aqq=a[q,q],apq=a[p,q];a[p,p]=c*c*app-2*c*s*apq+s*s*aqq;a[q,q]=s*s*app+2*c*s*apq+c*c*aqq;a[p,q]=a[q,p]=0;
            for(int k=0;k<3;k++)
            {
                if(k!=p&&k!=q){double akp=a[k,p],akq=a[k,q];a[k,p]=a[p,k]=c*akp-s*akq;a[k,q]=a[q,k]=s*akp+c*akq;}
                double vkp=vectors[k,p],vkq=vectors[k,q];vectors[k,p]=c*vkp-s*vkq;vectors[k,q]=s*vkp+c*vkq;
            }
        }
        var order=Enumerable.Range(0,3).OrderBy(i=>a[i,i]).ToArray();if(a[order[1],order[1]]<=1e-14*trace)return false;
        int smallest=order[0];normal=new(vectors[0,smallest],vectors[1,smallest],vectors[2,smallest]);normal/=normal.norm();return normal.Finite;
    }

    private sealed class NeighborTree
    {
        private readonly Vertex[] points;private readonly int[] order;
        public NeighborTree(Vertex[] input,CancellationToken token){points=input;order=Enumerable.Range(0,input.Length).ToArray();Build(0,order.Length,0,token);}
        private double Coordinate(int i,int axis)=>axis==0?points[i].X:axis==1?points[i].Y:points[i].Z;
        private void Build(int first,int end,int depth,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();if(end-first<=1)return;int mid=(first+end)/2,axis=depth%3,lo=first,hi=end-1;
            while(lo<hi)
            {
                double pivot=Coordinate(order[(lo+hi)/2],axis);int left=lo,cursor=lo,right=hi;
                while(cursor<=right){double value=Coordinate(order[cursor],axis);if(value<pivot){(order[left],order[cursor])=(order[cursor],order[left]);left++;cursor++;}else if(value>pivot){(order[cursor],order[right])=(order[right],order[cursor]);right--;}else cursor++;}
                if(mid<left)hi=left-1;else if(mid>right)lo=right+1;else break;
            }
            Build(first,mid,depth+1,token);Build(mid+1,end,depth+1,token);
        }
        public (int[] Indices,double[] Squared) Find(int query,int k,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();k=Math.Min(k,points.Length);var heap=new (int Index,double Distance)[k];int size=0,visits=0;
            bool Greater((int Index,double Distance) a,(int Index,double Distance) b)=>a.Distance>b.Distance||(a.Distance==b.Distance&&a.Index>b.Index);
            void Offer(int i)
            {
                var v=(Index:i,Distance:(points[i]-points[query]).squaredNorm());int at;
                if(size<k){at=size++;while(at>0){int parent=(at-1)/2;if(!Greater(v,heap[parent]))break;heap[at]=heap[parent];at=parent;}heap[at]=v;}
                else if(Greater(heap[0],v))
                {at=0;while(at*2+1<size){int child=at*2+1;if(child+1<size&&Greater(heap[child+1],heap[child]))child++;if(!Greater(heap[child],v))break;heap[at]=heap[child];at=child;}heap[at]=v;}
            }
            void Search(int first,int end,int depth)
            {
                if(first>=end)return;if((visits++&1023)==0)token.ThrowIfCancellationRequested();int mid=(first+end)/2,point=order[mid],axis=depth%3;
                double delta=Coordinate(query,axis)-Coordinate(point,axis);Offer(point);
                if(delta<0){Search(first,mid,depth+1);if(size<k||delta*delta<=heap[0].Distance)Search(mid+1,end,depth+1);}
                else{Search(mid+1,end,depth+1);if(size<k||delta*delta<=heap[0].Distance)Search(first,mid,depth+1);}
            }
            Search(0,order.Length,0);Array.Sort(heap,(a,b)=>{int c=a.Distance.CompareTo(b.Distance);return c!=0?c:a.Index.CompareTo(b.Index);});
            return(heap.Select(h=>h.Index).ToArray(),heap.Select(h=>h.Distance).ToArray());
        }
    }
    private struct UV
    {
        private float x,y;public double this[int i]{readonly get=>i==0?x:y;set{if(i==0)x=(float)value;else y=(float)value;}}
        public static UV Zero()=>default;
        public static bool operator ==(UV a,UV b)=>a.x==b.x&&a.y==b.y;
        public static bool operator !=(UV a,UV b)=>!(a==b);
        public override readonly bool Equals(object o)=>o is UV v&&this==v;public override readonly int GetHashCode()=>HashCode.Combine(x,y);
    }
    // Eigen::Vector3f arithmetic used by the published GP3 implementation.
    private readonly record struct FVertex(float X,float Y,float Z)
    {
        public FVertex(Vertex p):this((float)p.X,(float)p.Y,(float)p.Z){}
        public static FVertex operator +(FVertex a,FVertex b)=>new(a.X+b.X,a.Y+b.Y,a.Z+b.Z);
        public static FVertex operator -(FVertex a,FVertex b)=>new(a.X-b.X,a.Y-b.Y,a.Z-b.Z);
        public static FVertex operator *(FVertex a,double b)=>new(a.X*(float)b,a.Y*(float)b,a.Z*(float)b);
        public static FVertex operator *(double b,FVertex a)=>a*b;
        public float dot(FVertex b)=>X*b.X+Y*b.Y+Z*b.Z;
        public FVertex cross(FVertex b)=>new(Y*b.Z-Z*b.Y,Z*b.X-X*b.Z,X*b.Y-Y*b.X);
        public float squaredNorm()=>dot(this);
        public FVertex unitOrthogonal()
        {
            if(MathF.Abs(X)>1e-5f*MathF.Abs(Z)||MathF.Abs(Y)>1e-5f*MathF.Abs(Z))
            {float d=1/MathF.Sqrt(X*X+Y*Y);return new(-Y*d,X*d,0);}
            float r=1/MathF.Sqrt(Y*Y+Z*Z);return new(0,-Z*r,Y*r);
        }
    }
}

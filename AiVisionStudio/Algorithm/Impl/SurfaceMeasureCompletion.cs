namespace AiVisionStudio.Algorithm.Impl;

/// <summary>Local-normal GP3 surface reconstruction and explicit volume measurements.</summary>
public sealed class SurfaceMeasureOp(bool volume):IOperator
{
    public string Driver=>volume?"3D Volume":"3D SurfaceArea";
    public bool Run(OpContext ctx,ParamBag p)
    {
        p.Context??=ctx;var cloud=CloudSetOp.Require(ctx,p.Int("IM In"));var groups=CloudRegionSelector.SelectGroups(cloud,p);if(groups.Count==0||groups.Any(g=>g.Count<3))throw new ArgumentException("面积/体积的每个区域至少需要三个点");
        var values=new List<object>();var sets=new List<object>();var reconstruction=new List<object>();var boxes=new List<Dictionary<string,object>>();var centers=new List<MeasureVector3>();string method=volume?p.Str("Algorithm","Bounding Box"):"Surface";
        foreach(var indices in groups)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();var points=MetrologyMath.Local(cloud,indices,p);var center=MetrologyMath.Mean(points);centers.Add(MetrologyMath.World(p.Group("Reference"),center));double value;
            if(method=="Bounding Box")
            {
                var g=p.Group("Bounding Box");var type=g?.GetValueOrDefault("Box Type")?.ToString()??"Axis-aligned Bounding Box";double reference=C3.N(C3.Sub(g,"Reference Height"),"Value",0);if(!double.IsFinite(reference))throw new ArgumentException("参考高度必须有限");
                if(type=="Axis-aligned Bounding Box")
                {
                    double x0=points.Min(q=>q.X),x1=points.Max(q=>q.X),y0=points.Min(q=>q.Y),y1=points.Max(q=>q.Y),z0=Math.Min(reference,points.Min(q=>q.Z)),z1=Math.Max(reference,points.Max(q=>q.Z));
                    value=(x1-x0)*(y1-y0)*(z1-z0);boxes.Add(new(){["Start"]=MetrologyMath.World(p.Group("Reference"),new(x0,y0,z0)).Native(),["End"]=MetrologyMath.World(p.Group("Reference"),new(x1,y1,z1)).Native()});
                }
                else if(type=="Oriented Bounding Box")
                {
                    // Include the reference-height footprint, then compute a PCA enclosing box.
                    var support=points.Concat(points.Select(q=>new MeasureVector3(q.X,q.Y,reference))).ToArray();var basis=MetrologyMath.Principal(support);var extents=basis.Axes.Select(axis=>{var d=support.Select(q=>(q-basis.Center).Dot(axis)).ToArray();return d.Max()-d.Min();}).ToArray();value=extents[0]*extents[1]*extents[2];
                    MetrologyMath.Warning(ctx,"自有旋转包围盒采用 PCA 主轴包围盒，并非最小体积包围盒；须按实际工件校准");
                }
                else throw new ArgumentException("无效包围盒类型："+type);
            }
            else if(method=="Surface")
            {
                var mesh=ReconstructedArea(ctx,p,points);value=mesh.Area;
                reconstruction.Add(new Dictionary<string,object>{["triangle_count"]=mesh.Triangles.Count,["invalid_normals"]=mesh.InvalidNormals,["degenerate_triangles"]=mesh.DegenerateTriangles,["duplicate_triangles"]=mesh.DuplicateTriangles});
            }
            else if(method=="Contour Integration")
            {
                double dx=0,dy=0,reference=0;string mode="Mean";var g=p.Group("Contour Integration");
                if(volume)
                {
                    var res=C3.Sub(g,"Resampling");dx=C3.N(res,"X Resolution",0);dy=C3.N(res,"Y Resolution",0);mode=res?.GetValueOrDefault("Z Mode")?.ToString()??"Mean";reference=C3.N(C3.Sub(g,"Reference Height"),"Value",0);
                    var direction=g?.GetValueOrDefault("Cut Direction")?.ToString()??"X";if(direction is not("X" or "Y"))throw new ArgumentException("轮廓积分仅支持 X/Y 切片方向");
                    var outline=C3.Sub(g,"Outline Setting");if(outline?.GetValueOrDefault("Enable") is true){int n=(int)C3.N(outline,"Number of Contours",1000);if(n<2||n>100000)throw new ArgumentException("切片数必须为 2..100000");if(direction=="X")dx=(points.Max(q=>q.X)-points.Min(q=>q.X))/(n-1);else dy=(points.Max(q=>q.Y)-points.Min(q=>q.Y))/(n-1);}
                }
                if(!double.IsFinite(reference))throw new ArgumentException("参考高度必须有限");
                // Reject multiple surfaces along the raster normal instead of silently fusing them.
                var duplicate=points.GroupBy(q=>(q.X,q.Y)).Any(group=>group.Max(q=>q.Z)-group.Min(q=>q.Z)>1e-5);
                if(duplicate)throw new NotSupportedException("自有网格积分要求沿参考 Z 方向为单层表面；重叠或封闭表面请分区测量");
                var localCloud=new PointCloud();foreach(var q in points)localCloud.Add((float)q.X,(float)q.Y,(float)q.Z);
                var grid=CloudRasterizer.Build(ctx,localCloud,Enumerable.Range(0,localCloud.Count).ToArray(),dx,dy,mode);
                var raster=grid.Raster;var c=grid.Cloud;if(raster.Width<2||raster.Height<2)throw new ArgumentException("输入点云不能形成二维积分网格");
                double radius=p.GroupDbl("Reconstruct Parameters","Search Radius",2.5),multiplier=p.GroupDbl("Reconstruct Parameters","Nearest Neighbor Distance Multiplier",2.5);int neighbors=(int)p.GroupDbl("Reconstruct Parameters","Max Search Neighbours",50);
                if(!volume&&(!double.IsFinite(radius)||radius<=0||!double.IsFinite(multiplier)||multiplier<=0||neighbors<3||neighbors>100))throw new ArgumentException("表面重建搜索半径/邻点数/距离系数无效");
                double limit=volume?double.PositiveInfinity:Math.Min(radius,multiplier*Math.Min(raster.ResolutionX,raster.ResolutionY));int triangles=0;value=0;
                void Triangle(int a,int b,int d)
                {
                    if(a<0||b<0||d<0)return;var x=MetrologyMath.At(c,a);var y=MetrologyMath.At(c,b);var z=MetrologyMath.At(c,d);
                    if((x-y).Length>limit||(x-z).Length>limit||(y-z).Length>limit)return;
                    triangles++;if(!volume)value+=(y-x).Cross(z-x).Length/2;
                    else value+=PositivePrism(x,y,z,reference)+PositivePrism(x with{Z=-x.Z},y with{Z=-y.Z},z with{Z=-z.Z},-reference);
                }
                for(int y=0;y<raster.Height-1;y++)
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();for(int x=0;x<raster.Width-1;x++){int k=y*raster.Width+x;int a=raster.PointIndices[k],b=raster.PointIndices[k+1],c1=raster.PointIndices[k+raster.Width],d=raster.PointIndices[k+raster.Width+1];if(a>=0&&d>=0){Triangle(a,b,d);Triangle(a,d,c1);}else{Triangle(a,b,c1);Triangle(b,d,c1);}}
                }
                if(triangles==0)throw new ArgumentException("没有满足参数的有效表面三角形，请检查点距、区域和搜索范围");
                MetrologyMath.Warning(ctx,volume?"自有轮廓积分采用单层高度场网格和分片线性积分；缺失网格不填充，结果需校准":"自有表面积采用单层高度场网格三角化，搜索距离参与边界过滤；并非原版通用曲面贪心重建");
            }
            else throw new NotSupportedException("未支持的体积测量模式："+method);
            if(!double.IsFinite(value)||value<0)throw new ArgumentException("面积/体积无效");values.Add(value);sets.Add(new PointSet3D(cloud,indices));
        }
        var field=volume?"volume_measurement":"surface_area";
        // SurfaceArea is always an array in 4.5.1. Volume keeps scalar output for
        // the full cloud or a single box, and array output for a region array.
        var region=p.Raw("Region");
        bool array=!volume || groups.Count>1 || (p.Bool("Use Region") &&
            (region is IEnumerable<object> || (region is IReadOnlyDictionary<string,object> map &&
                (map.GetValueOrDefault("Type")?.ToString()?.EndsWith(" array",StringComparison.Ordinal)==true))));
        ctx.Vars.Set(field,array?values:values[0]);ctx.Vars.Set("region",array?sets:sets[0]);if(values.Count==1)ctx.Vars.Set(field+"_value",values[0]);DetectionOverlay2D.Begin(ctx,Driver);
        if(!volume)
        {
            ctx.Vars.Set("reconstruction_diagnostics",reconstruction);
            MetrologyMath.Warning(ctx,"曲面贪心重建已支持三维邻域及法向量；与原版仍有数值差异，结果须校准，规则采样处可能出现重叠三角形");
        }
        if(p.Bool(volume?"Volume Text":"Display Surface Area Text"))for(int i=0;i<values.Count;i++)MetrologyMath.Text(ctx,p,Driver,centers[i],$"{(volume?"Volume":"Surface Area")}: {Convert.ToDouble(values[i]):0.000}");
        if(p.Bool("Box"))foreach(var box in boxes)DetectionOverlay2D.Add(ctx,p,Driver,"box",box,view:p.Int("IM In"));
        if(p.Bool("Pointset")||p.Bool("Pointset Cut"))cloud.DisplayIndices=groups.SelectMany(g=>g).Distinct().ToArray();return true;
    }
    private static GreedySurfaceMesh.Result ReconstructedArea(OpContext ctx,ParamBag p,List<MeasureVector3> points)
    {
        double radius=p.GroupDbl("Reconstruct Parameters","Search Radius",2.5),multiplier=p.GroupDbl("Reconstruct Parameters","Nearest Neighbor Distance Multiplier",2.5);int neighbors=(int)p.GroupDbl("Reconstruct Parameters","Max Search Neighbours",50);
        if(!double.IsFinite(radius)||radius<=0||!double.IsFinite(multiplier)||multiplier<=0||neighbors<3||neighbors>100)throw new ArgumentException("表面重建搜索半径/邻点数/距离系数无效");
        return GreedySurfaceMesh.Reconstruct(points.Select(q=>new GreedySurfaceMesh.Vertex(q.X,q.Y,q.Z)).ToArray(),new(radius,neighbors,multiplier),ctx.CancellationToken);
    }
    // Integral of max(z-reference, 0) over a projected triangle; clipping handles crossings exactly.
    private static double PositivePrism(MeasureVector3 a,MeasureVector3 b,MeasureVector3 c,double reference)
    {
        var input=new[]{a,b,c};var polygon=new List<MeasureVector3>();
        for(int i=0;i<3;i++){var p=input[i];var q=input[(i+1)%3];double h=p.Z-reference,k=q.Z-reference;if(h>=0)polygon.Add(p);if(h>=0!=k>=0)polygon.Add(p+(q-p)*(h/(h-k)));}
        if(polygon.Count<3)return 0;double result=0;
        for(int i=1;i<polygon.Count-1;i++){var p=polygon[0];var q=polygon[i];var r=polygon[i+1];double area=Math.Abs((q.X-p.X)*(r.Y-p.Y)-(q.Y-p.Y)*(r.X-p.X))/2;result+=area*(p.Z+q.Z+r.Z-3*reference)/3;}return result;
    }
}

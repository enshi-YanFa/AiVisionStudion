using OpenCvSharp;

namespace AiVisionStudio.Algorithm.Impl;

/// <summary>建候选表只用于交互选取。执行时仅在已选边缘的法向小范围内重新取样，不复用上帧结果。</summary>
internal static class PairEdgeFinder
{
    internal static Mat Gray(Mat image) => image.Type() == MatType.CV_8UC1
        ? new Mat(image, new Rect(0,0,image.Width,image.Height)) : Img.ToGray8(image);

    internal sealed record Detection(bool Circles,List<PairFeature> Targets,List<PairFeature> Rims);

    internal static Detection Candidates(Mat gray, bool circles, int contrast, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = new Detection(circles,[],[]);
        if (gray.Width < 8 || gray.Height < 8) return result;
        double scale = Math.Min(1, 2048d / Math.Max(gray.Width,gray.Height));
        using var reduced = new Mat();
        if (scale < 1) Cv2.Resize(gray,reduced,
            new(Math.Max(1,(int)Math.Round(gray.Width*scale)), Math.Max(1,(int)Math.Round(gray.Height*scale))),
            interpolation:InterpolationFlags.Area);
        var src = scale < 1 ? reduced : gray;
        if (src.Width < 8 || src.Height < 8) return result;
        double sx = (double)gray.Width/src.Width, sy = (double)gray.Height/src.Height;
        Point2d Map(double x,double y) => new((x+.5)*sx-.5, (y+.5)*sy-.5);
        token.ThrowIfCancellationRequested();
        if (!circles)
        {
            using var detector = LineSegmentDetector.Create(LineSegmentDetectorModes.RefineStd);
            detector.Detect(src, out Vec4f[] lines, out _, out _, out _);
            foreach (var v in lines)
            {
                token.ThrowIfCancellationRequested();
                var a = Map(v.Item0,v.Item1);
                var b = Map(v.Item2,v.Item3);
                if (a.DistanceTo(b) < Math.Max(10,12*sx)) continue;
                // Stable endpoint order for the DistanceStart / DistanceEnd ports.
                if (Math.Abs(b.X-a.X) >= Math.Abs(b.Y-a.Y) ? b.X < a.X : b.Y < a.Y) (a,b)=(b,a);
                result.Targets.Add(new(a,b));
            }
            result=result with {Targets=JoinStraightRuns(gray,result.Targets,Math.Max(sx,sy),contrast,token)};
        }

        var rims=circles ? result.Targets : result.Rims;
        using var smooth = new Mat();
        using var mask = new Mat();
        Cv2.GaussianBlur(src,smooth,new Size(5,5),1.15);
        // Paired Canny contours recover light and dark rims. The second pass closes
        // broken gradients on low-contrast printed dots, without guessing a radius.
        for (int pass=0;pass<2;pass++)
        {
            token.ThrowIfCancellationRequested();
            if (pass==0) Cv2.Canny(smooth,mask,Math.Max(8,contrast),Math.Max(20,2*contrast),3,true);
            else Cv2.Threshold(smooth,mask,0,255,ThresholdTypes.Binary|ThresholdTypes.Otsu);
            Cv2.FindContours(mask,out Point[][] contours,out _,RetrievalModes.List,ContourApproximationModes.ApproxSimple);
            foreach (var contour in contours)
            {
                token.ThrowIfCancellationRequested();
                if (contour.Length < 8) continue;
                var box=Cv2.BoundingRect(contour);
                if (Math.Min(box.Width,box.Height)<7 || Math.Min(box.Width,box.Height)<.80*Math.Max(box.Width,box.Height)) continue;
                double area=Math.Abs(Cv2.ContourArea(contour)), perimeter=Cv2.ArcLength(contour,true);
                if (area<20 || area<.55*box.Width*box.Height || 4*Math.PI*area < .68*perimeter*perimeter) continue;
                var fit=Cv2.FitEllipse(contour);
                if (!float.IsFinite(fit.Center.X+fit.Center.Y+fit.Size.Width+fit.Size.Height) ||
                    Math.Min(fit.Size.Width,fit.Size.Height) < .84*Math.Max(fit.Size.Width,fit.Size.Height)) continue;
                double radius=(fit.Size.Width*sx+fit.Size.Height*sy)*.25;
                if (radius<3 || radius>Math.Min(box.Width*sx,box.Height*sy)*.65) continue;
                rims.Add(PairFeature.Circle(Map(fit.Center.X,fit.Center.Y),radius));
            }
        }
        return result;
    }

    // LSD can split a single straight edge at a lighting transition. Join only
    // adjacent, collinear fragments if the original image also supports the join.
    private static List<PairFeature> JoinStraightRuns(Mat gray,List<PairFeature> parts,double scale,
        int contrast,CancellationToken token)
    {
        double gap=2.75*scale, deviation=Math.Max(1.25,scale);
        var index=new Dictionary<(int,int),List<int>>();
        (int,int) Cell(Point2d p) => ((int)(p.X/gap),(int)(p.Y/gap));
        for (int i=0;i<parts.Count;i++)
        {
            foreach (var end in new[]{parts[i].A,parts[i].B})
            {
                var key=Cell(end);
                if (!index.TryGetValue(key,out var ids)) index[key]=ids=new();
                ids.Add(i);
            }
        }
        var used=new bool[parts.Count];
        var runs=new List<PairFeature>(parts.Count);
        foreach (int i in Enumerable.Range(0,parts.Count).OrderByDescending(j=>parts[j].Length))
        {
            if (used[i]) continue;
            token.ThrowIfCancellationRequested();
            used[i]=true;
            var run=parts[i];
            List<int> joined=null;
            foreach (bool forward in new[]{true,false})
            {
                while (true)
                {
                    var end=forward ? run.B : run.A;
                    var (x,y)=Cell(end);
                    int next=-1;
                    double best=gap;
                    PairFeature extended=null;
                    for(int u=x-1;u<=x+1;u++)
                    for(int v=y-1;v<=y+1;v++)
                    {
                        if (!index.TryGetValue((u,v),out var nearby)) continue;
                        foreach(int id in nearby)
                        {
                            if (used[id]) continue;
                            var part=parts[id];
                            var start=forward ? part.A : part.B;
                            var distance=end.DistanceTo(start);
                            if (distance>best || Geo.LineAngle(run.A,run.B,part.A,part.B)>1) continue;
                            var proposed=forward ? new PairFeature(run.A,part.B) : new PairFeature(part.A,run.B);
                            if (proposed.Length<run.Length+part.Length-gap ||
                                proposed.EdgeDistance(end)>deviation || proposed.EdgeDistance(start)>deviation) continue;
                            var axis=(proposed.B-proposed.A)*(1/proposed.Length);
                            if (!Edge(gray,(start+end)*.5,new(-axis.Y,axis.X),(int)Math.Min(256,Math.Ceiling(deviation+1)),
                                    contrast,out double off,out _) || Math.Abs(off)>deviation) continue;
                            next=id; best=distance; extended=proposed;
                        }
                    }
                    if (next<0) break;
                    used[next]=true;
                    (joined??=new(){i}).Add(next);
                    run=extended;
                }
            }
            if (joined!=null && Refine(gray,run,(int)Math.Min(128,Math.Ceiling(4*scale)),contrast,token)==null)
                runs.AddRange(joined.Select(id=>parts[id]));
            else runs.Add(run);
        }
        return runs;
    }

    // Selection tolerance is measured in viewport pixels. Fit candidates on the
    // original image, independent of the zoom or the scale of the coarse detector.
    internal sealed class Picker(Mat gray,Detection detection,int contrast,int range)
    {
        private readonly List<PairFeature> _detailRims=new();
        private (int X,int Y)? _tile;
        private readonly List<PairFeature> _details=new();

        // At high zoom, a feature may be smaller than a few pixels on the overview.
        // Search the pointer's tile at native resolution. Exclude clipped fragments
        // so a long edge does not become a different short segment on every tile.
        private void ReadDetails(Point2d point,double coarse)
        {
            const int tile=160;
            int x=(int)point.X/tile*tile,y=(int)point.Y/tile*tile;
            if (_tile==(x,y)) return;
            _tile=(x,y);
            _details.Clear();
            int padding=(int)Math.Min(128,Math.Ceiling(20*coarse)+8);
            int left=Math.Max(0,x-padding),top=Math.Max(0,y-padding);
            int right=Math.Min(gray.Width,x+tile+padding),bottom=Math.Min(gray.Height,y+tile+padding);
            using var region=new Mat(gray,new Rect(left,top,right-left,bottom-top));
            var offset=new Point2d(left,top);
            var local=Candidates(region,detection.Circles,contrast,default);
            _detailRims.Clear();
            foreach (var rim in local.Rims)
                _detailRims.Add(PairFeature.Circle(rim.A+offset,rim.Radius));
            foreach(var f in local.Targets)
            {
                if (Math.Max(f.Length,2*f.Radius)>padding-8) continue;
                if (Math.Min(f.A.X,f.B.X)-f.Radius<4 || Math.Min(f.A.Y,f.B.Y)-f.Radius<4 ||
                    Math.Max(f.A.X,f.B.X)+f.Radius>=region.Width-4 || Math.Max(f.A.Y,f.B.Y)+f.Radius>=region.Height-4) continue;
                _details.Add(new(f.A+offset,f.B+offset,f.Radius));
            }
        }

        // Small tangents to a circular rim can pass a least-squares line test.
        // Require a confirmed full circle before excluding a possible straight edge.
        private bool OnRim(PairFeature line,List<PairFeature> rings,double scale)
        {
            var middle=line.Middle;
            foreach (var ring in rings)
            {
                if (line.Length>ring.Radius*1.6 || ring.EdgeDistance(middle)>3*scale+.06*ring.Radius) continue;
                if (!_cache.TryGetValue(ring,out var fit))
                {
                    int span=(int)Math.Clamp(Math.Ceiling(Math.Max(4*scale,.09*ring.Radius)),4,128);
                    _cache[ring]=fit=Refine(gray,ring,span,contrast,default);
                }
                if (fit==null) continue;
                double tolerance=Math.Clamp(.02*fit.Radius,1.5,3);
                if (fit.EdgeDistance(middle)<tolerance && fit.EdgeDistance(line.A)<tolerance*2
                    && fit.EdgeDistance(line.B)<tolerance*2) return true;
            }
            return false;
        }

        readonly Dictionary<PairFeature,PairFeature> _cache = new();
        readonly Dictionary<PairFeature,PairFeature> _seeds = new();
        internal PairFeature SeedFor(PairFeature found) => _seeds[found];
        internal PairFeature Nearest(Point2d point, double zoom)
        {
            if (!(zoom>0 && point.X>=0 && point.Y>=0 && point.X<gray.Width && point.Y<gray.Height)) return null;
            double coarse = Math.Max(1,Math.Max(gray.Width,gray.Height)/2048d);
            // At fit-to-window zoom a few screen pixels can span two different edges.
            // Never reach further than a minimum-length detectable straight segment.
            var candidates=detection.Targets;
            double tolerance = detection.Circles ? Math.Clamp(9/zoom,.75,160)
                : Math.Clamp(6/zoom,.75,12*coarse);
            PairFeature best = null;
            double score = double.PositiveInfinity;
            // A native tile is only needed once it is possible to see the small features.
            bool detail=coarse>1 && zoom*coarse>=1;
            if (detail) ReadDetails(point,coarse);
            int count=candidates.Count+(detail ? _details.Count : 0);
            for (int i=0;i<count;i++)
            {
                var seed=i<candidates.Count ? candidates[i] : _details[i-candidates.Count];
                double resolution=i<candidates.Count ? coarse : 1;
                double d = seed.EdgeDistance(point);
                bool center = seed.IsCircle && point.DistanceTo(seed.A) <= Math.Min(tolerance, seed.Radius*.55);
                if (!center && d > tolerance + 3*resolution + seed.Radius*.07) continue;
                if (!_cache.TryGetValue(seed,out var fit))
                {
                    var half = (int)Math.Ceiling(Math.Max(4*resolution,seed.Radius*.09));
                    var initial = Refine(gray,seed,Math.Min(half,128),contrast,default);
                    // Preview and execution must use the same search band and the same saved seed.
                    fit = initial == null ? null : Refine(gray,initial,range,contrast,default);
                    if (fit!=null && !fit.IsCircle && (OnRim(fit,detection.Rims,coarse)
                        || i>=candidates.Count && OnRim(fit,_detailRims,1))) fit=null;
                    if (fit!=null) _seeds[fit]=initial;
                    _cache[seed]=fit;
                }
                if (fit==null) continue;
                d = fit.EdgeDistance(point);
                if (d>tolerance && !(center && point.DistanceTo(fit.A)<tolerance)) continue;
                if (center) d = Math.Min(d,point.DistanceTo(fit.A)+.35*tolerance);
                // Prefer the nearest edge; break near-ties in favour of long straight runs.
                if (!fit.IsCircle) d += tolerance * .12 / (1+fit.Length*zoom/40);
                if (d < score) { score=d; best=fit; }
            }
            return best;
        }
    }

    internal static void Validate(int range,int contrast)
    {
        if (range is < 0 or > 256 || contrast is < 1 or > 255) throw new ArgumentException("查找范围或最小对比度无效。");
    }

    internal static PairFeature Refine(Mat gray, PairFeature seed, int range, int contrast, CancellationToken token)
    {
        Validate(range,contrast);
        if (gray.Width < 8 || gray.Height < 8) return null;
        bool circle = seed.IsCircle;
        double size = circle ? seed.Radius : seed.Length;
        if (!double.IsFinite(size) || size < (circle ? 3 : 8)) return null;
        int span = range==0 ? (int)Math.Clamp(Math.Round(size*(circle ? .32 : .055)),5,48) : range;
        if (circle) span=Math.Min(span,(int)Math.Min(256,Math.Ceiling(size*.75)));
        int count = circle ? (int)Math.Clamp(size*2.5,48,180) : (int)Math.Clamp(size/4,24,160);
        var positive = new List<Point2d>(count);
        var negative = new List<Point2d>(count);
        var u = (seed.B-seed.A) * (1/size);
        for (int i=0;i<count;i++)
        {
            if ((i & 15)==0) token.ThrowIfCancellationRequested();
            Point2d normal, origin;
            if (circle)
            {
                var (sin,cos)=Math.SinCos(Math.Tau*i/count);
                normal=new(cos,sin);
                origin=seed.A + normal*seed.Radius;
            }
            else
            {
                normal=new(-u.Y,u.X);
                origin=seed.A+(seed.B-seed.A)*(.03+.94*(i+.5)/count);
            }
            if (Edge(gray,origin,normal,span,contrast,out double off,out bool rising))
                (rising ? positive : negative).Add(origin + normal*off);
        }
        var points=positive.Count>=negative.Count ? positive : negative;
        int minimum=(int)Math.Ceiling(count*(circle ? .64 : .60));
        if (points.Count < minimum) return null;
        PairFeature result=null;
        // Trim isolated dirt, glare and corners. Retain a majority of all probes,
        // not just the ones that returned a response on this frame.
        for (int pass=0;pass<3;pass++)
        {
            if (circle)
            {
                var local=points.Select(q=>q-seed.A).ToArray();
                var (x,y,r)=CircleFitOp.Fit(local);
                if (!double.IsFinite(x+y+r) || r<2.5 || Math.Abs(r-size) > Math.Min(span+.8,size*.25)) return null;
                result=PairFeature.Circle(seed.A+new Point2d(x,y),r);
            }
            else
            {
                var (x,y,dx,dy)=LineFitOp.FitLine(points);
                Point2d center=new(x,y), axis=new(dx,dy);
                Point2d Foot(Point2d p)=>center+axis*(p-center).DotProduct(axis);
                result=new(Foot(seed.A),Foot(seed.B));
                if (!double.IsFinite(result.Length) || result.Length<.9*size) return null;
            }
            var residual=points.Select(result.EdgeDistance).Order().ToArray();
            double median=residual[residual.Length/2];
            double limit=circle ? Math.Max(.85,.03*result.Radius) : Math.Clamp(.001*size, .8, 2.5);
            if (pass==2) return median<=limit && residual[(int)(.85*(points.Count-1))]<=limit*2 ? result : null;
            double cutoff=Math.Clamp(3.5*median,.9,limit*3);
            points.RemoveAll(q=>result.EdgeDistance(q)>cutoff);
            if(points.Count<minimum)return null;
        }
        return result;
    }

    // Bilinear samples along an edge normal, symmetric gradient and a quadratic
    // sub-pixel peak. Never infer an edge from the outside of a cropped image.
    static bool Edge(Mat gray, Point2d p, Point2d n, int span, int contrast, out double offset, out bool rising)
    {
        offset=0; rising=false;
        int w=gray.Width-1,h=gray.Height-1;
        var rows=gray.AsRows<byte>();
        Span<double> values=stackalloc double[2*span+7];
        for(int i=0;i<values.Length;i++)
        {
            double x=p.X+n.X*(i-span-3),y=p.Y+n.Y*(i-span-3);
            if (!(x>=0 && x<w && y>=0 && y<h)) { values[i]=double.NaN; continue; }
            int ix=(int)x,iy=(int)y;
            var a=rows[iy]; var b=rows[iy+1];
            double dx=x-ix,dy=y-iy;
            values[i]=(a[ix]*(1-dx)+a[ix+1]*dx)*(1-dy)+(b[ix]*(1-dx)+b[ix+1]*dx)*dy;
        }
        static double Derivative(ReadOnlySpan<double> v,int i) =>
            .58*(v[i+1]-v[i-1])+.42*(v[i+2]-v[i-2]);
        double best=0;
        for(int i=3;i<values.Length-3;i++)
        {
            double g=Derivative(values,i), strength=Math.Abs(g);
            if (!(strength>=contrast*.6 && Math.Abs(values[i+2]-values[i-2])>=contrast)) continue;
            double a=Math.Abs(Derivative(values,i-1)),b=Math.Abs(Derivative(values,i+1));
            if (!(strength>=a && strength>=b && 2*strength>a+b)) continue;
            double off=i-span-3+.5*(b-a)/(2*strength-a-b);
            double score=strength/(1+.65*Math.Abs(off));
            if (score<=best) continue;
            best=score;offset=off;rising=g>0;
        }
        return best>0;
    }
}

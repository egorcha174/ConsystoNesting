using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Clipper2Lib;
using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

public readonly record struct NestPoint(double X,double Y);

/// <summary>Temporary approximate polygons for searching NFP candidates.
/// Manufacturing DXF geometry remains analytic and unmodified.</summary>
public sealed class NestingShape
{
    public required PartDefinition Part {get;init;}
    public required double Angle {get;init;}
    public bool Mirrored {get;init;}
    public required Bounds2D Bounds {get;init;}
    public required Paths64 Paths {get;init;}
    public required double MaterialAreaMm2 {get;init;}
    public required NestPoint[] Vertices {get;init;}
}

public static class NestingPolygonGeometry
{
    public const double Scale=1000d;
    private const double CurveToleranceMm=0.035;
    private const double EndpointToleranceMm=0.00015;
    private const int MaxVertices=16000;
    private sealed record Segment(DxfElement Element,NestPoint Start,NestPoint End);

    private sealed class PartPolygonCache
    {
        public readonly Lazy<List<List<NestPoint>>> LocalLoops;
        public readonly ConcurrentDictionary<(long Angle10000, bool Mirrored), NestingShape> Shapes = new();
        public readonly ConcurrentDictionary<(long Angle10000, bool Mirrored, int MaxVerts, int GuardMicrons, long MinHoleMm2), Paths64> Proxies = new();

        public PartPolygonCache(PartDefinition part)
        {
            LocalLoops = new Lazy<List<List<NestPoint>>>(() => ExtractLocalLoops(part), LazyThreadSafetyMode.ExecutionAndPublication);
        }
    }

    private static readonly ConditionalWeakTable<PartDefinition, PartPolygonCache> PolygonCaches = new();

    public static NestingShape Build(PartDefinition part,double degrees,bool mirrored=false)
    {
        if(!double.IsFinite(degrees))throw new ArgumentOutOfRangeException(nameof(degrees));
        double normAngle=PlacementGeometry.Normalize(degrees);
        long angleKey=(long)Math.Round(normAngle*10000);
        var cache=PolygonCaches.GetValue(part,static p=>new PartPolygonCache(p));
        if(angleKey==0&&!mirrored)
            return cache.Shapes.GetOrAdd((0L,false),_=>BuildFromLocalLoops(part,0d,false,cache.LocalLoops.Value));
        var baseShape=cache.Shapes.GetOrAdd((0L,false),_=>BuildFromLocalLoops(part,0d,false,cache.LocalLoops.Value));
        return cache.Shapes.GetOrAdd((angleKey,mirrored),_=>RotateShapeFromBase(part,baseShape,normAngle,mirrored));
    }

    private static Paths64 TransformPathsFromBase(PartDefinition part,Paths64 basePaths,double degrees,bool mirrored)
    {
        var bounds0=PlacementGeometry.RotatedCutBounds(part,0d,false);
        var boundsRot=PlacementGeometry.RotatedCutBounds(part,degrees,mirrored);
        double rad=degrees*Math.PI/180d,cos=Math.Cos(rad),sin=Math.Sin(rad);
        var result=new Paths64(basePaths.Count);
        foreach(var src in basePaths)
        {
            if(src.Count<3)continue;
            var path=new Path64(src.Count);
            foreach(var pt in src)
            {
                double lx=pt.X/Scale+bounds0.MinX;
                double ly=pt.Y/Scale+bounds0.MinY;
                double mx=mirrored?-lx:lx;
                double rx=mx*cos-ly*sin;
                double ry=mx*sin+ly*cos;
                long x=checked((long)Math.Round((rx-boundsRot.MinX)*Scale));
                long y=checked((long)Math.Round((ry-boundsRot.MinY)*Scale));
                if(path.Count>0&&path[^1].X==x&&path[^1].Y==y)continue;
                path.Add(new Point64(x,y));
            }
            if(path.Count>2&&path[0].X==path[^1].X&&path[0].Y==path[^1].Y)
                path.RemoveAt(path.Count-1);
            if(path.Count<3)continue;
            if(mirrored)path.Reverse();
            result.Add(path);
        }
        return result;
    }

    private static NestingShape RotateShapeFromBase(PartDefinition part,NestingShape baseShape,double degrees,bool mirrored)
    {
        var bounds=PlacementGeometry.RotatedCutBounds(part,degrees,mirrored);
        var paths=TransformPathsFromBase(part,baseShape.Paths,degrees,mirrored);
        if(paths.Count==0)return BuildFromLocalLoops(part,degrees,mirrored,PolygonCaches.GetValue(part,static p=>new PartPolygonCache(p)).LocalLoops.Value);
        var vertices=paths.SelectMany(path=>path.Select(p=>new NestPoint(p.X/Scale,p.Y/Scale))).ToArray();
        return new NestingShape{Part=part,Angle=degrees,Mirrored=mirrored,Bounds=bounds,Paths=paths,
            Vertices=vertices,MaterialAreaMm2=baseShape.MaterialAreaMm2};
    }

    /// <summary>
    /// Builds a cached conservative search polygon with at most <paramref name="maxVerts"/> vertices.
    /// Keeps outer shells and only large interior windows (&gt;= <paramref name="minHoleAreaMm2"/>);
    /// when simplification was required, outer contours expand outward slightly by <paramref name="outwardGuardMm"/>.
    /// Never modifies analytic geometry used for export or final safety checks.
    /// </summary>
    public static Paths64 BuildNfpProxy(
        PartDefinition part,
        double degrees,
        bool mirrored=false,
        int maxVerts=88,
        double outwardGuardMm=0.15,
        double minHoleAreaMm2=2500.0)
    {
        double normAngle=PlacementGeometry.Normalize(degrees);
        long angleKey=(long)Math.Round(normAngle*10000);
        int guardMicrons=(int)Math.Round(Math.Max(0.0,outwardGuardMm)*1000.0);
        long minHoleKey=double.IsInfinity(minHoleAreaMm2)?long.MaxValue:(long)Math.Round(Math.Max(0.0,minHoleAreaMm2));
        var cache=PolygonCaches.GetValue(part,static p=>new PartPolygonCache(p));
        if(angleKey!=0||mirrored)
        {
            var baseProxy=BuildNfpProxy(part,0d,false,maxVerts,outwardGuardMm,minHoleAreaMm2);
            return cache.Proxies.GetOrAdd((angleKey,mirrored,maxVerts,guardMicrons,minHoleKey),_=>
                TransformPathsFromBase(part,baseProxy,normAngle,mirrored));
        }
        return cache.Proxies.GetOrAdd((angleKey,mirrored,maxVerts,guardMicrons,minHoleKey),_=>
        {
            var shape=Build(part,normAngle,mirrored);
            double minHoleScaled=double.IsInfinity(minHoleAreaMm2)?double.PositiveInfinity:minHoleAreaMm2*Scale*Scale;
            var proxy=new Paths64(shape.Paths.Count);
            foreach(var path in shape.Paths)
            {
                if(path.Count<3)continue;
                double a=Clipper.Area(path);
                if(a>=0) proxy.Add(new Path64(path));
                else if(Math.Abs(a)>=minHoleScaled) proxy.Add(new Path64(path));
            }
            if(proxy.Count==0)
            {
                foreach(var p in shape.Paths)
                    if(p.Count>=3)proxy.Add(new Path64(p));
            }
            static int CountVerts(Paths64 ps)
            {
                int sum=0;
                foreach(var p in ps)sum+=p.Count;
                return sum;
            }
            double usedEps=0.0;
            if(CountVerts(proxy)>maxVerts)
            {
                foreach(double eps in new[]{0.12,0.25,0.5,1.0,2.0,4.0,8.0,16.0})
                {
                    var simp=Clipper.SimplifyPaths(proxy,eps*Scale,true);
                    if(simp.Count>0)
                    {
                        proxy=simp;
                        usedEps=eps;
                        if(CountVerts(proxy)<=maxVerts)break;
                    }
                }
            }
            if(usedEps>0&&outwardGuardMm>0)
            {
                double guard=Math.Max(outwardGuardMm,Math.Min(usedEps*0.5,0.6));
                var inflated=Clipper.InflatePaths(proxy,guard*Scale,JoinType.Miter,EndType.Polygon);
                if(inflated.Count>0)proxy=inflated;
            }
            if(CountVerts(proxy)>maxVerts&&proxy.Count>0)
            {
                var capped=new Paths64(proxy.Count);
                int total=CountVerts(proxy);
                foreach(var p in proxy)
                {
                    if(p.Count<3)continue;
                    int target=Math.Max(4,(int)Math.Floor((double)p.Count*maxVerts/Math.Max(1,total)));
                    if(p.Count<=target){capped.Add(p);continue;}
                    var sub=new Path64(target);
                    for(int i=0;i<target;i++)
                        sub.Add(p[(int)((long)i*p.Count/target)]);
                    if(sub.Count>=3)capped.Add(sub);
                }
                if(capped.Count>0)proxy=capped;
            }
            var clean=Clipper.Union(proxy,FillRule.NonZero);
            return clean.Count>0?clean:proxy;
        });
    }

    public static Path64 BuildOuterProxy(PartDefinition part,double degrees,bool mirrored=false,int maxVerts=88)
    {
        var paths=BuildNfpProxy(part,degrees,mirrored,maxVerts,outwardGuardMm:0.12,minHoleAreaMm2:double.PositiveInfinity);
        if(paths.Count==0)return new Path64();
        return paths.OrderByDescending(p=>Math.Abs(Clipper.Area(p))).First();
    }

    private static List<List<NestPoint>> ExtractLocalLoops(PartDefinition part)
    {
        var segments=new List<Segment>();
        var closed=new List<List<NestPoint>>();
        var cutElements = part.Geometry.Elements.Where(e=>e.Layer=="CUT");
        if(part.AllowInteriorOpenCuts||part.SoftContours)
            cutElements=DxfContourValidator.FilterClosedCutElements(cutElements);
        foreach(var entity in cutElements)
        {
            if(entity.Kind==ElementKind.Circle){closed.Add(SampleCircle(entity));continue;}
            var a=entity.Kind==ElementKind.Line?new NestPoint(entity.X,entity.Y):At(entity,entity.StartDegrees);
            var b=entity.Kind==ElementKind.Line?new NestPoint(entity.X2,entity.Y2):At(entity,entity.StartDegrees+entity.SweepDegrees);
            segments.Add(new Segment(entity,a,b));
        }
        var endBuckets=new Dictionary<(long,long),List<int>>(segments.Count*2);
        void AddEndBucket(NestPoint p,int segIdx)
        {
            long gx=(long)Math.Floor(p.X/EndpointToleranceMm);
            long gy=(long)Math.Floor(p.Y/EndpointToleranceMm);
            if(!endBuckets.TryGetValue((gx,gy),out var list))endBuckets[(gx,gy)]=list=new List<int>(4);
            list.Add(segIdx);
        }
        for(int i=0;i<segments.Count;i++)
        {
            AddEndBucket(segments[i].Start,i);
            AddEndBucket(segments[i].End,i);
        }
        bool[] visited=new bool[segments.Count];
        for(int i=0;i<segments.Count;i++)
        {
            if(visited[i])continue;
            var loop=new List<NestPoint>();
            int currentIndex=i;bool forward=true;
            NestPoint first=segments[i].Start,current=first;
            bool loopClosed=true;
            for(int step=0;step<=segments.Count;step++)
            {
                if(visited[currentIndex])
                {
                    if(part.SoftContours){loopClosed=false;break;}
                    throw new InvalidDataException("Повторное ребро контура нестинга.");
                }
                visited[currentIndex]=true;
                var seg=segments[currentIndex];
                var sample=SampleSegment(seg.Element,forward);
                if(loop.Count==0)loop.AddRange(sample);
                else loop.AddRange(sample.Skip(1));
                int loopLimit = (part.SoftContours || part.UsedSoftImport) ? 120_000 : MaxVertices;
                if(loop.Count>loopLimit)throw new InvalidDataException("Контур слишком сложен для оптимизации.");
                current=forward?seg.End:seg.Start;
                if(Near(current,first))break;
                int next=-1;bool direction=true;
                long gx=(long)Math.Floor(current.X/EndpointToleranceMm);
                long gy=(long)Math.Floor(current.Y/EndpointToleranceMm);
                for(long dx=-1;dx<=1&&next<0;dx++)
                for(long dy=-1;dy<=1&&next<0;dy++)
                {
                    if(!endBuckets.TryGetValue((gx+dx,gy+dy),out var bucket))continue;
                    foreach(int j in bucket)
                    {
                        if(visited[j])continue;
                        if(Near(current,segments[j].Start)){next=j;direction=true;break;}
                        if(Near(current,segments[j].End)){next=j;direction=false;break;}
                    }
                }
                if(next<0)
                {
                    if(part.SoftContours){loopClosed=false;break;}
                    throw new InvalidDataException("Контур не удалось замкнуть.");
                }
                currentIndex=next;forward=direction;
            }
            if(!loopClosed||!Near(current,first))
            {
                if(part.SoftContours)continue;
                throw new InvalidDataException("Разомкнутый полигон.");
            }
            if(loop.Count>2&&Near(loop[^1],loop[0]))loop.RemoveAt(loop.Count-1);
            if(loop.Count<3)continue;
            closed.Add(loop);
        }
        return closed;
    }

    private static NestingShape BuildFromLocalLoops(PartDefinition part,double degrees,bool mirrored,List<List<NestPoint>> closed)
    {
        var bounds=PlacementGeometry.RotatedCutBounds(part,degrees,mirrored);
        double rad=degrees*Math.PI/180d,cos=Math.Cos(rad),sin=Math.Sin(rad);
        static NestPoint TransformPoint(NestPoint p,double c,double s,bool mir)
        {
            double x=mir?-p.X:p.X;
            return new NestPoint(x*c-p.Y*s,x*s+p.Y*c);
        }
        var paths=new Paths64(closed.Count);
        foreach(var loop in closed)
        {
            var path=new Path64(loop.Count);
            foreach(var point in loop)
            {
                var tp=TransformPoint(point,cos,sin,mirrored);
                long x=checked((long)Math.Round((tp.X-bounds.MinX)*Scale));
                long y=checked((long)Math.Round((tp.Y-bounds.MinY)*Scale));
                if(path.Count>0&&path[^1].X==x&&path[^1].Y==y)continue;
                path.Add(new Point64(x,y));
            }
            if(path.Count>2&&path[0].X==path[^1].X&&path[0].Y==path[^1].Y)
                path.RemoveAt(path.Count-1);
            if(path.Count>=3)paths.Add(path);
        }
        paths=Clipper.Union(paths,FillRule.EvenOdd);
        if(paths.Count==0)throw new InvalidDataException("После нормализации отсутствует материал детали.");
        double area=Math.Abs(paths.Sum(p=>Clipper.Area(p)))/Scale/Scale;
        if(area<1e-7)throw new InvalidDataException("Нулевая площадь детали.");
        static NestPoint[] CollectVerts(Paths64 ps)=>
            ps.SelectMany(path=>path.Select(p=>new NestPoint(p.X/Scale,p.Y/Scale))).ToArray();
        var vertices=CollectVerts(paths);
        if(vertices.Length>MaxVertices)
        {
            // Drop tiny perforation holes first while preserving outers and large cutouts.
            double minLargeHoleArea=200.0*Scale*Scale;
            var filtered=new Paths64(paths.Count);
            bool hasOuter=false;
            foreach(var p in paths)
            {
                double pa=Clipper.Area(p);
                if(pa>=0){hasOuter=true;filtered.Add(p);}
                else if(Math.Abs(pa)>=minLargeHoleArea)filtered.Add(p);
            }
            if(hasOuter&&filtered.Count<paths.Count)
            {
                paths=filtered;
                vertices=CollectVerts(paths);
            }
        }
        if(vertices.Length>MaxVertices)
        {
            foreach(double eps in new[]{0.05,0.15,0.4})
            {
                paths=Clipper.SimplifyPaths(paths,eps*Scale,true);
                vertices=CollectVerts(paths);
                if(vertices.Length<=MaxVertices)break;
            }
        }
        if(vertices.Length>MaxVertices)
        {
            var outers=paths.Where(p=>Clipper.Area(p)>=0).ToList();
            var holes=paths.Where(p=>Clipper.Area(p)<0).OrderByDescending(p=>Math.Abs(Clipper.Area(p))).ToList();
            if(outers.Count>0&&holes.Count>0)
            {
                var pruned=new Paths64(outers);
                int budget=outers.Sum(p=>p.Count);
                foreach(var hole in holes)
                {
                    if(budget+hole.Count>MaxVertices)continue;
                    pruned.Add(hole);
                    budget+=hole.Count;
                }
                paths=pruned;
                vertices=CollectVerts(paths);
            }
        }
        if(vertices.Length>MaxVertices)
        {
            foreach(double eps in new[]{1.0,2.5})
            {
                paths=Clipper.SimplifyPaths(paths,eps*Scale,true);
                vertices=CollectVerts(paths);
                if(vertices.Length<=MaxVertices)break;
            }
        }
        if(vertices.Length>MaxVertices)throw new InvalidDataException("Слишком много вершин.");
        return new NestingShape{Part=part,Angle=degrees,Mirrored=mirrored,Bounds=bounds,Paths=paths,
            Vertices=vertices,MaterialAreaMm2=area};
    }

    /// <summary>Audits a part before import or nesting across base and angled/mirrored orientations.</summary>
    public static NestingShape AuditForNesting(PartDefinition part)
    {
        if(part.Bounds.Width<=0||part.Bounds.Height<=0||!double.IsFinite(part.Bounds.Width)||!double.IsFinite(part.Bounds.Height))
            throw new InvalidDataException("Неверный габарит режущего контура.");
        var s0=Build(part,0,false);
        Build(part,45,true);
        return s0;
    }
    private static NestPoint At(DxfElement e,double degrees)
    {
        double rad=degrees*Math.PI/180;
        return new NestPoint(e.X+e.Radius*Math.Cos(rad),e.Y+e.Radius*Math.Sin(rad));
    }
    private static bool Near(NestPoint a,NestPoint b)=>
        Math.Abs(a.X-b.X)<=EndpointToleranceMm&&Math.Abs(a.Y-b.Y)<=EndpointToleranceMm;

    private static List<NestPoint> SampleCircle(DxfElement e)
    {
        int n=Segments(e.Radius,360);
        return Enumerable.Range(0,n).Select(i=>At(e,360d*i/n)).ToList();
    }
    private static List<NestPoint> SampleSegment(DxfElement e,bool forward)
    {
        if(e.Kind==ElementKind.Line)
            return forward?new(){new(e.X,e.Y),new(e.X2,e.Y2)}:
                new(){new(e.X2,e.Y2),new(e.X,e.Y)};
        double start=forward?e.StartDegrees:e.StartDegrees+e.SweepDegrees;
        double sweep=forward?e.SweepDegrees:-e.SweepDegrees;
        int n=Segments(e.Radius,Math.Abs(sweep));
        return Enumerable.Range(0,n+1).Select(i=>At(e,start+sweep*i/n)).ToList();
    }
    private static int Segments(double radius,double sweep)
    {
        double step=2*Math.Acos(Math.Clamp(1-CurveToleranceMm/Math.Max(radius,0.001),-1d,1d));
        if(!double.IsFinite(step)||step<=0)throw new InvalidDataException("Некорректная дуга.");
        int n=checked((int)Math.Ceiling(Math.Abs(sweep)*Math.PI/180/step));
        if(n>MaxVertices)throw new InvalidDataException("Дуга требует слишком большого числа сегментов.");
        return Math.Max(2,n);
    }
}

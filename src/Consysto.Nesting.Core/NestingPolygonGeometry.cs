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

    public static NestingShape Build(PartDefinition part,double degrees,bool mirrored=false)
    {
        var bounds=PlacementGeometry.RotatedCutBounds(part,degrees,mirrored);
        var segments=new List<Segment>();
        var closed=new List<List<NestPoint>>();
        foreach(var entity in part.Geometry.Elements.Where(e=>e.Layer=="CUT"))
        {
            var e=PlacementGeometry.Transform(entity,degrees,mirrored);
            if(e.Kind==ElementKind.Circle){closed.Add(SampleCircle(e));continue;}
            var a=e.Kind==ElementKind.Line?new NestPoint(e.X,e.Y):At(e,e.StartDegrees);
            var b=e.Kind==ElementKind.Line?new NestPoint(e.X2,e.Y2):At(e,e.StartDegrees+e.SweepDegrees);
            segments.Add(new Segment(e,a,b));
        }
        bool[] visited=new bool[segments.Count];
        for(int i=0;i<segments.Count;i++)
        {
            if(visited[i])continue;
            var loop=new List<NestPoint>();
            int currentIndex=i;bool forward=true;
            NestPoint first=segments[i].Start,current=first;
            for(int step=0;step<=segments.Count;step++)
            {
                if(visited[currentIndex])throw new InvalidDataException("Повторное ребро контура нестинга.");
                visited[currentIndex]=true;
                var seg=segments[currentIndex];
                var sample=SampleSegment(seg.Element,forward);
                if(loop.Count==0)loop.AddRange(sample);
                else loop.AddRange(sample.Skip(1));
                if(loop.Count>MaxVertices)throw new InvalidDataException("Контур слишком сложен для оптимизации.");
                current=forward?seg.End:seg.Start;
                if(Near(current,first))break;
                int next=-1;bool direction=true;
                for(int j=0;j<segments.Count;j++)
                {
                    if(visited[j])continue;
                    if(Near(current,segments[j].Start)){next=j;direction=true;break;}
                    if(Near(current,segments[j].End)){next=j;direction=false;break;}
                }
                if(next<0)throw new InvalidDataException("Контур не удалось замкнуть.");
                currentIndex=next;forward=direction;
            }
            if(!Near(current,first))throw new InvalidDataException("Разомкнутый полигон.");
            if(loop.Count>2&&Near(loop[^1],loop[0]))loop.RemoveAt(loop.Count-1);
            if(loop.Count<3)throw new InvalidDataException("Контур содержит менее трёх вершин.");
            closed.Add(loop);
        }
        var paths=new Paths64();
        foreach(var loop in closed)
        {
            var path=new Path64();
            foreach(var point in loop)
            {
                long x=checked((long)Math.Round((point.X-bounds.MinX)*Scale));
                long y=checked((long)Math.Round((point.Y-bounds.MinY)*Scale));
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
        var vertices=paths.SelectMany(path=>path.Select(p=>new NestPoint(p.X/Scale,p.Y/Scale))).ToArray();
        if(vertices.Length>MaxVertices)throw new InvalidDataException("Слишком много вершин.");
        return new NestingShape{Part=part,Angle=degrees,Mirrored=mirrored,Bounds=bounds,Paths=paths,
            Vertices=vertices,MaterialAreaMm2=area};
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

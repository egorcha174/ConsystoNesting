using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

/// <summary>Geometry-aware CAD selection. Window includes whole geometry; crossing touches actual
/// cutting contours or the filled material. This is selection UI, not manufacturing QA.</summary>
public static class LayoutSelection
{
    private readonly record struct P(double X,double Y);
    private readonly record struct E(P A,P B);

    public static bool Window(NestingPlacement p,Bounds2D region)
    {
        var b=PlacementGeometry.PlacedCutBounds(p);
        return b.MinX>=region.MinX && b.MaxX<=region.MaxX &&
               b.MinY>=region.MinY && b.MaxY<=region.MaxY;
    }

    public static bool Crosses(NestingPlacement p,Bounds2D region)
    {
        var b=PlacementGeometry.PlacedCutBounds(p);
        if(b.MaxX<region.MinX||b.MinX>region.MaxX||
           b.MaxY<region.MinY||b.MinY>region.MaxY)return false;
        var edges=Edges(p).ToArray();
        foreach(var edge in edges)
            if(SegmentTouchesRectangle(edge,region))return true;
        return MaterialContains(new P(region.MinX,region.MinY),edges)
            ||MaterialContains(new P(region.MaxX,region.MinY),edges)
            ||MaterialContains(new P(region.MinX,region.MaxY),edges)
            ||MaterialContains(new P(region.MaxX,region.MaxY),edges);
    }

    public static bool Hit(NestingPlacement p,double x,double y,double tolerance)
    {
        var b=PlacementGeometry.PlacedCutBounds(p);
        if(x<b.MinX-tolerance||x>b.MaxX+tolerance||y<b.MinY-tolerance||y>b.MaxY+tolerance)
            return false;
        var edges=Edges(p).ToArray();
        var at=new P(x,y);
        return edges.Any(e=>DistToSegment(at,e)<=tolerance) || MaterialContains(at,edges);
    }

    private static IEnumerable<E> Edges(NestingPlacement p)
    {
        int total=0;
        foreach(var e in PlacementGeometry.OnSheet(p).Where(e=>e.Layer=="CUT"))
        {
            if(e.Kind==ElementKind.Line)
            {
                yield return new E(new P(e.X,e.Y),new P(e.X2,e.Y2));
                continue;
            }
            if(e.Kind is not (ElementKind.Circle or ElementKind.Arc))continue;
            double sweep=e.Kind==ElementKind.Circle?360:e.SweepDegrees;
            double start=e.Kind==ElementKind.Circle?0:e.StartDegrees;
            double step=2*Math.Acos(Math.Clamp(1-0.2/Math.Max(e.Radius,0.001),-1d,1d));
            int n=Math.Max(24,(int)Math.Ceiling(Math.Abs(sweep*Math.PI/180)/Math.Max(step,0.005)));
            total+=n;
            if(total>12000)throw new InvalidDataException("Слишком сложный контур для точного рамочного выделения.");
            P At(int i)
            {
                var r=(start+sweep*i/n)*Math.PI/180;
                return new P(e.X+e.Radius*Math.Cos(r),e.Y+e.Radius*Math.Sin(r));
            }
            var previous=At(0);
            for(int i=1;i<=n;i++){var next=At(i);yield return new E(previous,next);previous=next;}
        }
    }

    private static bool SegmentTouchesRectangle(E e,Bounds2D r)
    {
        if(Contains(r,e.A)||Contains(r,e.B))return true;
        P a=new(r.MinX,r.MinY),b=new(r.MaxX,r.MinY);
        P c=new(r.MaxX,r.MaxY),d=new(r.MinX,r.MaxY);
        return SegmentIntersects(e,new E(a,b))||SegmentIntersects(e,new E(b,c))||
               SegmentIntersects(e,new E(c,d))||SegmentIntersects(e,new E(d,a));
    }
    private static bool Contains(Bounds2D r,P p)=>p.X>=r.MinX&&p.X<=r.MaxX&&p.Y>=r.MinY&&p.Y<=r.MaxY;
    private static double Cross(P a,P b,P c)=>(b.X-a.X)*(c.Y-a.Y)-(b.Y-a.Y)*(c.X-a.X);
    private static bool SegmentIntersects(E a,E b)
    {
        double u=Cross(a.A,a.B,b.A),v=Cross(a.A,a.B,b.B);
        double x=Cross(b.A,b.B,a.A),y=Cross(b.A,b.B,a.B);
        if((u>=0&&v<=0||u<=0&&v>=0)&&(x>=0&&y<=0||x<=0&&y>=0))
        {
            // Collinear bounding-box disjoint lines must not count.
            return Math.Min(a.A.X,a.B.X)<=Math.Max(b.A.X,b.B.X)+1e-9 &&
                   Math.Max(a.A.X,a.B.X)>=Math.Min(b.A.X,b.B.X)-1e-9 &&
                   Math.Min(a.A.Y,a.B.Y)<=Math.Max(b.A.Y,b.B.Y)+1e-9 &&
                   Math.Max(a.A.Y,a.B.Y)>=Math.Min(b.A.Y,b.B.Y)-1e-9;
        }
        return false;
    }

    private static bool MaterialContains(P p,IReadOnlyList<E> edges)
    {
        bool inside=false;
        foreach(var e in edges)
        {
            if((e.A.Y>p.Y)!=(e.B.Y>p.Y) &&
               p.X<(e.B.X-e.A.X)*(p.Y-e.A.Y)/(e.B.Y-e.A.Y)+e.A.X)
                inside=!inside;
        }
        return inside;
    }
    private static double DistToSegment(P p,E e)
    {
        double dx=e.B.X-e.A.X,dy=e.B.Y-e.A.Y,sq=dx*dx+dy*dy;
        if(sq<1e-16)return Math.Sqrt(Math.Pow(p.X-e.A.X,2)+Math.Pow(p.Y-e.A.Y,2));
        double t=Math.Clamp(((p.X-e.A.X)*dx+(p.Y-e.A.Y)*dy)/sq,0,1);
        return Math.Sqrt(Math.Pow(e.A.X+t*dx-p.X,2)+Math.Pow(e.A.Y+t*dy-p.Y,2));
    }
}



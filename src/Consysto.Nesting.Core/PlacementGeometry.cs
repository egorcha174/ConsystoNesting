using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

/// <summary>Single canonical transform for preview, validation and DXF export.
/// OriginX/Y is the lower-left corner of the axis-aligned *rotated cutting bounds*.
/// Angles are degrees counter-clockwise; geometry is never simplified for export.</summary>
public static class PlacementGeometry
{
    private readonly record struct Pt(double X, double Y);

    private sealed class PartBoundsCache
    {
        public readonly Pt[] LineHull;
        public readonly DxfElement[] Curves;
        public readonly bool Empty;
        public readonly ConcurrentDictionary<(long Angle10000, bool Mirrored), Bounds2D> Rotated = new();

        public PartBoundsCache(PartDefinition part)
        {
            var pts = new List<Pt>();
            var curves = new List<DxfElement>();
            foreach (var e in part.Geometry.Elements)
            {
                if (e.Layer != "CUT") continue;
                if (e.Kind == ElementKind.Line)
                {
                    pts.Add(new Pt(e.X, e.Y));
                    pts.Add(new Pt(e.X2, e.Y2));
                }
                else
                {
                    curves.Add(e);
                }
            }
            Curves = curves.ToArray();
            LineHull = pts.Count > 0 ? BuildConvexHull(pts) : Array.Empty<Pt>();
            Empty = LineHull.Length == 0 && Curves.Length == 0;
        }

        private static Pt[] BuildConvexHull(List<Pt> raw)
        {
            raw.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
            var unique = new List<Pt>(raw.Count);
            for (int i = 0; i < raw.Count; i++)
            {
                if (unique.Count == 0 || raw[i].X != unique[^1].X || raw[i].Y != unique[^1].Y)
                    unique.Add(raw[i]);
            }
            if (unique.Count <= 2) return unique.ToArray();

            static double Cross(Pt o, Pt a, Pt b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
            var hull = new List<Pt>(unique.Count + 1);
            foreach (var p in unique)
            {
                while (hull.Count >= 2 && Cross(hull[^2], hull[^1], p) <= 0)
                    hull.RemoveAt(hull.Count - 1);
                hull.Add(p);
            }
            int lowerCount = hull.Count + 1;
            for (int i = unique.Count - 2; i >= 0; i--)
            {
                var p = unique[i];
                while (hull.Count >= lowerCount && Cross(hull[^2], hull[^1], p) <= 0)
                    hull.RemoveAt(hull.Count - 1);
                hull.Add(p);
            }
            if (hull.Count > 1) hull.RemoveAt(hull.Count - 1);
            return hull.ToArray();
        }
    }

    private static readonly ConditionalWeakTable<PartDefinition, PartBoundsCache> BoundsCaches = new();

    public static double Normalize(double degrees) => ((degrees % 360) + 360) % 360;

    public static DxfElement Rotate(DxfElement e, double degrees)
    {
        if (!double.IsFinite(degrees)) throw new ArgumentOutOfRangeException(nameof(degrees));
        double angle=degrees * Math.PI / 180d, cos=Math.Cos(angle), sin=Math.Sin(angle);
        (double,double) Transform(double x,double y) => (x*cos-y*sin,x*sin+y*cos);
        var (x,y)=Transform(e.X,e.Y);
        if(e.Kind==ElementKind.Line)
        {
            var (x2,y2)=Transform(e.X2,e.Y2);
            return e with { X=x,Y=y,X2=x2,Y2=y2 };
        }
        if(e.Kind==ElementKind.Arc)
            return e with { X=x,Y=y, StartDegrees=Normalize(e.StartDegrees+degrees) };
        return e with { X=x,Y=y };
    }

    public static DxfElement Mirror(DxfElement e) => e.Kind switch
    {
        ElementKind.Line => e with { X=-e.X, X2=-e.X2 },
        ElementKind.Arc => e with { X=-e.X, StartDegrees=Normalize(180-e.StartDegrees), SweepDegrees=-e.SweepDegrees },
        ElementKind.Circle => e with { X=-e.X },
        _ => throw new InvalidDataException("Unsupported geometry for reflection")
    };

    public static DxfElement Transform(DxfElement e,double angle,bool mirror) =>
        Rotate(mirror ? Mirror(e) : e, angle);

    public static Bounds2D RotatedCutBounds(PartDefinition part, double angle, bool mirrored = false)
    {
        if (!double.IsFinite(angle)) throw new ArgumentOutOfRangeException(nameof(angle));
        double normAngle = Normalize(angle);
        long angleKey = (long)Math.Round(normAngle * 10000);
        var cache = BoundsCaches.GetValue(part, static p => new PartBoundsCache(p));
        if (cache.Empty)
            throw new InvalidDataException("Нет геометрии.");
        return cache.Rotated.GetOrAdd((angleKey, mirrored), _ =>
        {
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            if (cache.LineHull.Length > 0)
            {
                double rad = normAngle * Math.PI / 180d, cos = Math.Cos(rad), sin = Math.Sin(rad);
                foreach (var p in cache.LineHull)
                {
                    double px = mirrored ? -p.X : p.X;
                    double rx = px * cos - p.Y * sin;
                    double ry = px * sin + p.Y * cos;
                    if (rx < minX) minX = rx;
                    if (ry < minY) minY = ry;
                    if (rx > maxX) maxX = rx;
                    if (ry > maxY) maxY = ry;
                }
            }
            if (cache.Curves.Length > 0)
            {
                var cb = GeometryBounds.Of(cache.Curves.Select(e => Transform(e, normAngle, mirrored)));
                minX = Math.Min(minX, cb.MinX);
                minY = Math.Min(minY, cb.MinY);
                maxX = Math.Max(maxX, cb.MaxX);
                maxY = Math.Max(maxY, cb.MaxY);
            }
            return new Bounds2D(minX, minY, maxX, maxY);
        });
    }

    public static IEnumerable<DxfElement> OnSheet(NestingPlacement placement)
    {
        var cutBounds=RotatedCutBounds(placement.Part,placement.RotationDegrees,placement.Mirrored);
        double dx=placement.OriginX-cutBounds.MinX,dy=placement.OriginY-cutBounds.MinY;
        foreach(var element in placement.Part.Geometry.Elements)
        {
            var e=Transform(element,placement.RotationDegrees,placement.Mirrored);
            yield return e with { X=e.X+dx, Y=e.Y+dy,
                X2=e.Kind==ElementKind.Line?e.X2+dx:e.X2,
                Y2=e.Kind==ElementKind.Line?e.Y2+dy:e.Y2 };
        }
    }

    public static Bounds2D PlacedCutBounds(NestingPlacement placement)
    {
        var bounds=RotatedCutBounds(placement.Part,placement.RotationDegrees,placement.Mirrored);
        return new Bounds2D(placement.OriginX,placement.OriginY,
            placement.OriginX+bounds.Width,placement.OriginY+bounds.Height);
    }

    public static NestingPlacement RotateAroundCenter(NestingPlacement p,double degrees)
    {
        var previous=PlacedCutBounds(p);
        double x=previous.MinX+previous.Width/2,y=previous.MinY+previous.Height/2;
        var angle=Normalize(p.RotationDegrees+degrees);
        var bounds=RotatedCutBounds(p.Part,angle,p.Mirrored);
        return p with {OriginX=x-bounds.Width/2,OriginY=y-bounds.Height/2,RotationDegrees=angle};
    }
}

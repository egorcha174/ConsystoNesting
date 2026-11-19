using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

/// <summary>Single canonical transform for preview, validation and DXF export.
/// OriginX/Y is the lower-left corner of the axis-aligned *rotated cutting bounds*.
/// Angles are degrees counter-clockwise; geometry is never simplified for export.</summary>
public static class PlacementGeometry
{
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

    public static Bounds2D RotatedCutBounds(PartDefinition part,double angle) =>
        GeometryBounds.Of(part.Geometry.Elements.Where(e=>e.Layer=="CUT").Select(e=>Rotate(e,angle)));

    public static IEnumerable<DxfElement> OnSheet(NestingPlacement placement)
    {
        var cutBounds=RotatedCutBounds(placement.Part,placement.RotationDegrees);
        double dx=placement.OriginX-cutBounds.MinX,dy=placement.OriginY-cutBounds.MinY;
        foreach(var element in placement.Part.Geometry.Elements)
        {
            var e=Rotate(element,placement.RotationDegrees);
            yield return e with { X=e.X+dx, Y=e.Y+dy,
                X2=e.Kind==ElementKind.Line?e.X2+dx:e.X2,
                Y2=e.Kind==ElementKind.Line?e.Y2+dy:e.Y2 };
        }
    }

    public static Bounds2D PlacedCutBounds(NestingPlacement placement)
    {
        var bounds=RotatedCutBounds(placement.Part,placement.RotationDegrees);
        return new Bounds2D(placement.OriginX,placement.OriginY,
            placement.OriginX+bounds.Width,placement.OriginY+bounds.Height);
    }

    public static NestingPlacement RotateAroundCenter(NestingPlacement p,double degrees)
    {
        var previous=PlacedCutBounds(p);
        double x=previous.MinX+previous.Width/2,y=previous.MinY+previous.Height/2;
        var angle=Normalize(p.RotationDegrees+degrees);
        var bounds=RotatedCutBounds(p.Part,angle);
        return p with {OriginX=x-bounds.Width/2,OriginY=y-bounds.Height/2,RotationDegrees=angle};
    }
}

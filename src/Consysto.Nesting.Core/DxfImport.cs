using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

public static class DxfImport
{
    public static PartDefinition Read(string path,int quantity=1,
        IReadOnlyDictionary<string,LayerOperation>? assignments=null) =>
        DxfLayerMapping.Build(DxfLayerMapping.Inspect(path),quantity,assignments);
}
public static class GeometryBounds
{
    public static Bounds2D Of(IEnumerable<DxfElement> elements)
    {
        double minX=double.PositiveInfinity,minY=double.PositiveInfinity,maxX=double.NegativeInfinity,maxY=double.NegativeInfinity;
        void Add(double x, double y) { minX=Math.Min(minX,x);minY=Math.Min(minY,y);maxX=Math.Max(maxX,x);maxY=Math.Max(maxY,y); }
        foreach(var e in elements)
        {
            if (e.Kind == ElementKind.Line) { Add(e.X,e.Y);Add(e.X2,e.Y2);continue; }
            if (e.Kind == ElementKind.Circle) { Add(e.X-e.Radius,e.Y-e.Radius);Add(e.X+e.Radius,e.Y+e.Radius);continue; }
            if (e.Kind != ElementKind.Arc) throw new InvalidDataException("Unsupported geometry");
            void Angle(double a) => Add(e.X+e.Radius*Math.Cos(a*Math.PI/180), e.Y+e.Radius*Math.Sin(a*Math.PI/180));
            Angle(e.StartDegrees); Angle(e.StartDegrees+e.SweepDegrees);
            for(int a=0;a<360;a+=90)
            {
                double delta=e.SweepDegrees>=0 ? Positive(a-e.StartDegrees) : Positive(e.StartDegrees-a);
                if(delta <= Math.Abs(e.SweepDegrees)+1e-10) Angle(a);
            }
        }
        if (!double.IsFinite(minX)) throw new InvalidDataException("Нет геометрии.");
        return new Bounds2D(minX,minY,maxX,maxY);
    }
    private static double Positive(double a) => (a % 360 + 360) % 360;
}




using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

public static class DxfImport
{
    // Fail closed: source units and layer meaning must be known. The parser currently
    // accepts simple 2D LINE, ARC, CIRCLE and LWPOLYLINE geometry only.
    public static PartDefinition Read(string path, int quantity = 1)
    {
        if (!File.Exists(path) || !path.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Требуется существующий файл DXF.");
        if (quantity < 1 || quantity > 10000)
            throw new ArgumentOutOfRangeException(nameof(quantity));
        if (new FileInfo(path).Length > 24L*1024*1024)
            throw new InvalidDataException("DXF превышает допустимый размер 24 МБ.");
        var text = File.ReadAllText(path);
        // Conservative early guard. CAD-origin DXF often omits units. Do not guess.
        if (!System.Text.RegularExpressions.Regex.IsMatch(text,
            @"(?m)^\s*9\s*\r?\n\s*\$INSUNITS\s*\r?\n\s*70\s*\r?\n\s*4\s*(?:\r?\n|$)"))
            throw new InvalidDataException("DXF без явных единиц 'миллиметры' ($INSUNITS=4). Импорт заблокирован.");
        var drawing = DxfParser.Parse(text);
        var report = DxfContourValidator.Validate(drawing);
        if (!report.CanExport)
            throw new InvalidDataException("Контур DXF не прошёл проверку: " +
                string.Join("; ", report.Issues.Where(i => i.Severity == ContourSeverity.Error)
                    .Take(4).Select(i => i.Message)));
        var cuts = drawing.Elements.Where(e => DxfContourValidator.LayerKind(e.Layer) == "cut").ToArray();
        if (cuts.Length == 0) throw new InvalidDataException("Нет режущих контуров.");
        if (drawing.Elements.Any(e => DxfContourValidator.LayerKind(e.Layer) == "mark"))
            throw new InvalidDataException("Слой разметки MARK/ETCH требует отдельного режима обработки; без него экспорт запрещён.");
        var bounds = GeometryBounds.Of(cuts);
        if (bounds.Width <= 0 || bounds.Height <= 0 || !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height))
            throw new InvalidDataException("Некорректные размеры детали.");
        return new PartDefinition(Path.GetFullPath(path), Path.GetFileNameWithoutExtension(path), drawing, bounds, quantity);
    }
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



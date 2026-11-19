using System.Globalization;
using System.Text;

namespace Consysto.FlatPattern.Geometry;

/// <summary>Only actual DXF geometry is rendered. Unsupported entity types are reported, never guessed.</summary>
public enum ElementKind { Line, Circle, Arc }
public sealed record DxfElement(
    ElementKind Kind, string Layer,
    double X, double Y, double X2 = 0, double Y2 = 0,
    double Radius = 0, double StartDegrees = 0, double SweepDegrees = 0);

public sealed class DxfDrawing
{
    public List<DxfElement> Elements { get; } = new();
    public List<string> Warnings { get; } = new();
}

public static class DxfParser
{
    private readonly record struct Pair(int Code, string Value);
    private sealed class Vertex
    {
        public double X, Y, Bulge;
        public bool HasX, HasY;
    }
    private const int MaxElements = 100_000;
    private const long MaxBytes = 24 * 1024 * 1024;

    public static DxfDrawing Read(string path)
    {
        if (new FileInfo(path).Length > MaxBytes)
            throw new InvalidDataException("DXF слишком велик для безопасного предпросмотра.");
        return Parse(File.ReadAllText(path));
    }

    public static DxfDrawing Parse(string content)
    {
        if (content.Length > MaxBytes)
            throw new InvalidDataException("DXF слишком велик для безопасного предпросмотра.");
        var pairs = new List<Pair>();
        using var input = new StringReader(content);
        while (true)
        {
            var code = input.ReadLine();
            if (code == null) break;
            var value = input.ReadLine() ?? throw new InvalidDataException("DXF: неполная пара код/значение.");
            if (!int.TryParse(code.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int group))
                throw new InvalidDataException("DXF: неверный групповой код.");
            pairs.Add(new Pair(group, value.Trim()));
            if (pairs.Count > 1_000_000)
                throw new InvalidDataException("DXF: слишком много групп.");
        }
        var result = new DxfDrawing();
        bool entities = false;
        var unsupported = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < pairs.Count;)
        {
            var p = pairs[i];
            if (p.Code == 0 && p.Value.Equals("SECTION", StringComparison.OrdinalIgnoreCase))
            {
                entities = i + 1 < pairs.Count && pairs[i + 1].Code == 2 &&
                    pairs[i + 1].Value.Equals("ENTITIES", StringComparison.OrdinalIgnoreCase);
                i += entities ? 2 : 1;
                continue;
            }
            if (p.Code == 0 && p.Value.Equals("ENDSEC", StringComparison.OrdinalIgnoreCase))
            { entities = false; i++; continue; }
            if (!entities || p.Code != 0) { i++; continue; }
            string type = p.Value.ToUpperInvariant();
            int from = i + 1, to = from;
            while (to < pairs.Count && pairs[to].Code != 0) to++;
            var data = pairs.GetRange(from, to - from);
            if (type == "POLYLINE")
            {
                bool closed = (Int(data, 70) & 1) != 0;
                bool is3d = (Int(data, 70) & (8 | 16 | 32 | 64)) != 0 || HasNonPlanarGeometry(data, 30, 40, 41, 43);
                bool malformed = false;
                string layer = Str(data, 8, "0");
                var vertices = new List<Vertex>();
                i = to;
                while (i < pairs.Count && pairs[i].Code == 0 &&
                       pairs[i].Value.Equals("VERTEX", StringComparison.OrdinalIgnoreCase))
                {
                    int start = i + 1, end = start;
                    while (end < pairs.Count && pairs[end].Code != 0) end++;
                    var vertexData = pairs.GetRange(start, end - start);
                    if (HasNonPlanarGeometry(vertexData, 30, 40, 41)) is3d = true;
                    if (vertexData.Any(x=>x.Code==42 && !ParseNumber(x.Value,out _))) malformed = true;
                    vertices.Add(ReadVertex(vertexData));
                    i = end;
                }
                if (i < pairs.Count && pairs[i].Code == 0 && pairs[i].Value.Equals("SEQEND", StringComparison.OrdinalIgnoreCase))
                {
                    i++;
                    while (i < pairs.Count && pairs[i].Code != 0) i++;
                }
                if (is3d) MarkUnsupported(unsupported, "3D POLYLINE");
                else if (malformed) result.Warnings.Add("POLYLINE: некорректное значение дугового сегмента.");
                else if (!malformed) AddPolyline(vertices, closed, layer, result);
                continue;
            }
            switch (type)
            {
                case "LINE":
                    if (HasNonPlanarGeometry(data, 30,31)) { result.Warnings.Add("LINE: 3D-координаты или изменённая система OCS не поддерживаются."); break; }
                    if (Point(data, 10, 20, out var x0, out var y0) &&
                        Point(data, 11, 21, out var x1, out var y1))
                        Add(result, new DxfElement(ElementKind.Line, Str(data, 8, "0"), x0, y0, x1, y1));
                    else result.Warnings.Add("Линия с неполными координатами пропущена.");
                    break;
                case "CIRCLE":
                    if (HasNonPlanarGeometry(data, 30)) { result.Warnings.Add("CIRCLE: 3D-координаты или изменённая система OCS не поддерживаются."); break; }
                    if (Point(data, 10, 20, out var cx, out var cy) &&
                        Double(data, 40, out var r) && r > 0)
                        Add(result, new DxfElement(ElementKind.Circle, Str(data, 8, "0"), cx, cy, Radius:r));
                    else result.Warnings.Add("Окружность с некорректным радиусом пропущена.");
                    break;
                case "ARC":
                    if (HasNonPlanarGeometry(data, 30)) { result.Warnings.Add("ARC: 3D-координаты или изменённая система OCS не поддерживаются."); break; }
                    if (Point(data, 10, 20, out var ax, out var ay) &&
                        Double(data, 40, out var ar) && ar > 0 &&
                        Double(data, 50, out var start) && Double(data, 51, out var end))
                    {
                        double sweep = (end - start) % 360d;
                        if (Math.Abs(sweep) < 1e-9)
                        { result.Warnings.Add("ARC: совпадают углы начала и конца; дуга пропущена."); break; }
                        if (sweep < 0) sweep += 360d;
                        if (sweep >= 359.99999)
                            Add(result, new DxfElement(ElementKind.Circle, Str(data, 8, "0"), ax, ay, Radius:ar));
                        else
                            Add(result, new DxfElement(ElementKind.Arc, Str(data, 8, "0"), ax, ay,
                                Radius:ar, StartDegrees:start, SweepDegrees:sweep));
                    }
                    else result.Warnings.Add("Дуга с некорректными параметрами пропущена.");
                    break;
                case "LWPOLYLINE":
                    if (HasNonPlanarGeometry(data, 38, 40, 41, 43)) { result.Warnings.Add("LWPOLYLINE: 3D-координаты или изменённая система OCS не поддерживаются."); break; }
                    bool invalidBulge = false;
                    var verts = new List<Vertex>();
                    Vertex? current = null;
                    foreach (var g in data)
                    {
                        if (g.Code == 10)
                        {
                            if (current is not null) verts.Add(current);
                            current = new Vertex();
                            current.HasX = ParseNumber(g.Value, out current.X);
                        }
                        else if (current is not null && g.Code == 20) current.HasY = ParseNumber(g.Value, out current.Y);
                        else if (current is not null && g.Code == 42)
                        {
                            if (ParseNumber(g.Value, out double bulge)) current.Bulge = bulge;
                            else invalidBulge = true;
                        }
                    }
                    if (current is not null) verts.Add(current);
                    if (invalidBulge) result.Warnings.Add("LWPOLYLINE: некорректное значение дугового сегмента.");
                    else AddPolyline(verts, (Int(data, 70) & 1) != 0, Str(data, 8, "0"), result);
                    break;
                case "POINT":
                    // Inventor writes hole-center reference points to IV_ARC_CENTERS.
                    // They are not cutting geometry; other POINT entities remain unsupported.
                    if (string.Equals(Str(data, 8, "0"), "IV_ARC_CENTERS", StringComparison.OrdinalIgnoreCase))
                        break;
                    MarkUnsupported(unsupported, "POINT:" + Str(data, 8, "0"));
                    break;
                case "ENDSEC": case "EOF": case "SEQEND":
                    break;
                default:
                    if (!type.StartsWith("ACAD_", StringComparison.Ordinal))
                        MarkUnsupported(unsupported, type);
                    break;
            }
            i = to;
        }
        foreach (var entry in unsupported.OrderBy(x => x.Key))
            result.Warnings.Add("Объект " + entry.Key + " не поддерживается в предпросмотре (" + entry.Value + ").");
        if (result.Elements.Count == 0) result.Warnings.Add("В секции ENTITIES нет поддерживаемых контуров.");
        return result;
    }

    private static void MarkUnsupported(Dictionary<string,int> map, string kind)
    { map[kind] = map.TryGetValue(kind, out int count) ? count + 1 : 1; }

    private static void AddPolyline(List<Vertex> vertices, bool closed, string layer, DxfDrawing target)
    {
        if (vertices.Count < 2)
        {
            target.Warnings.Add("Полилиния с менее чем двумя вершинами пропущена.");
            return;
        }
        if (vertices.Any(v => !v.HasX || !v.HasY))
        {
            target.Warnings.Add("Полилиния с неполными координатами пропущена.");
            return;
        }
        for (int i = 0; i < vertices.Count - (closed ? 0 : 1); i++)
        {
            var a = vertices[i];
            var b = vertices[(i + 1) % vertices.Count];
            if (Math.Abs(a.Bulge) < 1e-10)
            {
                Add(target, new DxfElement(ElementKind.Line, layer, a.X, a.Y, b.X, b.Y));
                continue;
            }
            double dx = b.X - a.X, dy = b.Y - a.Y, len = Math.Sqrt(dx*dx + dy*dy);
            double theta = 4 * Math.Atan(a.Bulge);
            if (len < 1e-9 || Math.Abs(theta) >= 2 * Math.PI - 1e-8) {
                target.Warnings.Add("Вырожденный сегмент полилинии с дугой пропущен."); continue;
            }
            double radius = Math.Abs(len / (2 * Math.Sin(theta / 2)));
            double h = len / (2 * Math.Tan(theta / 2));
            double cx = (a.X + b.X) / 2 - dy / len * h;
            double cy = (a.Y + b.Y) / 2 + dx / len * h;
            double angle = Math.Atan2(a.Y - cy, a.X - cx) * 180 / Math.PI;
            Add(target, new DxfElement(ElementKind.Arc, layer, cx, cy, Radius:radius,
                StartDegrees:angle, SweepDegrees:theta * 180 / Math.PI));
        }
    }

    private static bool HasNonPlanarGeometry(List<Pair> groups, params int[] zCodes)
    {
        foreach (var p in groups)
        {
            if (p.Code == 67 && (!int.TryParse(p.Value, out var paperspace) || paperspace != 0)) return true;
            if (p.Code == 410 && !p.Value.Equals("Model",StringComparison.OrdinalIgnoreCase)) return true;
            if (p.Code == 39)
            {
                if (!ParseNumber(p.Value,out double thickness) || Math.Abs(thickness) > 1e-7) return true;
            }
            if (zCodes.Contains(p.Code))
            {
                if (!ParseNumber(p.Value,out double z) || Math.Abs(z) > 1e-7) return true;
            }
        }
        // 210/220/230 specify the entity's extrusion normal (OCS).
        // Unless it is the default 0,0,1, XY projection would be incorrect.
        if (groups.Any(p => p.Code is 210 or 220 or 230))
        {
            var x=groups.FirstOrDefault(p=>p.Code==210);
            var y=groups.FirstOrDefault(p=>p.Code==220);
            var z=groups.FirstOrDefault(p=>p.Code==230);
            if (x.Value is not null && (!ParseNumber(x.Value,out double nx)||Math.Abs(nx)>1e-7)) return true;
            if (y.Value is not null && (!ParseNumber(y.Value,out double ny)||Math.Abs(ny)>1e-7)) return true;
            if (z.Value is not null && (!ParseNumber(z.Value,out double nz)||Math.Abs(nz-1)>1e-7)) return true;
        }
        return false;
    }
    private static Vertex ReadVertex(List<Pair> pairs)
    {
        var v = new Vertex();
        v.HasX = Double(pairs, 10, out v.X);
        v.HasY = Double(pairs, 20, out v.Y);
        if (Double(pairs, 42, out var bulge)) v.Bulge = bulge;
        return v;
    }

    private static bool Point(List<Pair> groups, int xCode, int yCode, out double x, out double y)
    {
        bool hx = Double(groups, xCode, out x);
        bool hy = Double(groups, yCode, out y);
        return hx && hy;
    }
    private static int Int(List<Pair> groups, int code)
    {
        var p = groups.Find(x => x.Code == code);
        return int.TryParse(p.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : 0;
    }
    private static string Str(List<Pair> groups, int code, string fallback)
    {
        var p = groups.Find(x => x.Code == code);
        return string.IsNullOrWhiteSpace(p.Value) ? fallback : p.Value;
    }
    private static bool Double(List<Pair> groups, int code, out double value)
    {
        var pair = groups.Find(x => x.Code == code);
        return ParseNumber(pair.Value, out value);
    }
    private static bool ParseNumber(string? str, out double value) =>
        double.TryParse(str, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
        double.IsFinite(value) && Math.Abs(value) < 1e12;

    private static void Add(DxfDrawing drawing, DxfElement element)
    {
        if (drawing.Elements.Count >= MaxElements)
            throw new InvalidDataException("DXF: слишком много графических элементов.");
        drawing.Elements.Add(element);
    }
}

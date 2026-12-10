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
    public List<string> Notes { get; } = new();
}

public static class DxfParser
{
    private readonly record struct Pair(int Code, string Value);
    private sealed class Vertex
    {
        public double X, Y, Bulge;
        public bool HasX, HasY;
    }
    private sealed record BlockInsertRef(
        string BlockName, string Layer,
        double X, double Y, double ScaleX, double ScaleY, double RotationDegrees);
    private sealed class BlockDef
    {
        public string Name = "";
        public double BaseX, BaseY;
        public List<DxfElement> Elements { get; } = new();
        public List<BlockInsertRef> Inserts { get; } = new();
        public List<string> Warnings { get; } = new();
        public Dictionary<string, int> Unsupported { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> IgnoredAnnotations { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly HashSet<string> SoftIgnoredAnnotations = new(StringComparer.OrdinalIgnoreCase)
    {
        "VIEWPORT", "TEXT", "MTEXT", "DIMENSION", "IMAGE",
        "LEADER", "MLEADER", "MULTILEADER", "HATCH", "SOLID",
        "POINT", "ATTDEF", "ATTRIB", "WIPEOUT", "RAY", "XLINE",
        "3DFACE", "OLE2FRAME", "REGION"
    };

    private const int MaxElements = 100_000;
    private const long MaxBytes = 24 * 1024 * 1024;
    private const double CurveChordTolMm = 0.015;

    public static DxfDrawing Read(string path)
    {
        if (new FileInfo(path).Length > MaxBytes)
            throw new InvalidDataException("DXF слишком велик для безопасного предпросмотра.");
        return Parse(File.ReadAllText(path));
    }

    public static DxfDrawing Parse(string content, bool softImport = false)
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
        var blocks = new Dictionary<string, BlockDef>(StringComparer.OrdinalIgnoreCase);
        var pendingInserts = new List<BlockInsertRef>();
        string activeSection = "";
        BlockDef? currentBlock = null;
        var unsupported = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var ignoredAnnotations = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int paperSpaceSkipped = 0;

        for (int i = 0; i < pairs.Count;)
        {
            var p = pairs[i];
            if (p.Code == 0 && p.Value.Equals("SECTION", StringComparison.OrdinalIgnoreCase))
            {
                activeSection = i + 1 < pairs.Count && pairs[i + 1].Code == 2
                    ? pairs[i + 1].Value.ToUpperInvariant()
                    : "";
                i += activeSection.Length > 0 ? 2 : 1;
                currentBlock = null;
                continue;
            }
            if (p.Code == 0 && p.Value.Equals("ENDSEC", StringComparison.OrdinalIgnoreCase))
            {
                activeSection = "";
                currentBlock = null;
                i++;
                continue;
            }
            if (p.Code != 0 || activeSection is not ("BLOCKS" or "ENTITIES"))
            {
                i++;
                continue;
            }

            string type = p.Value.ToUpperInvariant();
            int from = i + 1, to = from;
            while (to < pairs.Count && pairs[to].Code != 0) to++;
            var data = pairs.GetRange(from, to - from);

            if (activeSection == "BLOCKS")
            {
                if (type == "BLOCK")
                {
                    string bName = Str(data, 2, "");
                    Point(data, 10, 20, out double bx, out double by);
                    currentBlock = new BlockDef { Name = bName, BaseX = bx, BaseY = by };
                    i = to;
                    continue;
                }
                if (type == "ENDBLK")
                {
                    if (currentBlock != null && !string.IsNullOrWhiteSpace(currentBlock.Name))
                        blocks[currentBlock.Name] = currentBlock;
                    currentBlock = null;
                    i = to;
                    continue;
                }
                if (currentBlock == null) { i = to; continue; }
                i = ParseEntity(type, data, pairs, to, currentBlock.Elements, currentBlock.Inserts, currentBlock.Warnings, currentBlock.Unsupported, currentBlock.IgnoredAnnotations, ref paperSpaceSkipped, softImport);
                continue;
            }

            // ENTITIES section
            i = ParseEntity(type, data, pairs, to, result.Elements, pendingInserts, result.Warnings, unsupported, ignoredAnnotations, ref paperSpaceSkipped, softImport);
        }

        foreach (var ins in pendingInserts)
            ExpandInsert(ins, blocks, result.Elements, result.Warnings, unsupported, ignoredAnnotations, depth: 0);

        foreach (var entry in unsupported.OrderBy(x => x.Key))
            result.Warnings.Add("Объект " + entry.Key + " не поддерживается в предпросмотре (" + entry.Value + ").");
        foreach (var entry in ignoredAnnotations.OrderBy(x => x.Key))
            result.Notes.Add($"Пропущены аннотации {entry.Key}: {entry.Value}");
        if (paperSpaceSkipped > 0)
            result.Notes.Add($"Пропущены объекты листа оформления (Paper Space): {paperSpaceSkipped}");
        if (result.Elements.Count == 0)
            result.Warnings.Add("В секции ENTITIES нет поддерживаемых контуров.");
        return result;
    }

    private static int ParseEntity(
        string type,
        List<Pair> data,
        List<Pair> pairs,
        int to,
        List<DxfElement> target,
        List<BlockInsertRef> inserts,
        List<string> warnings,
        Dictionary<string, int> unsupported,
        Dictionary<string, int> ignoredAnnotations,
        ref int paperSpaceSkipped,
        bool softImport)
    {
        if (type == "POLYLINE")
        {
            bool closed = (Int(data, 70) & 1) != 0;
            bool is3d = softImport
                ? IsNonPlanar(data, softImport: true, out bool flipZ, 30)
                : IsNonPlanar(data, softImport: false, out flipZ, 30, 40, 41, 43);
            bool has3dFlag = (Int(data, 70) & (8 | 16 | 32 | 64)) != 0;
            bool malformed = false;
            string layer = Str(data, 8, "0");
            var vertices = new List<Vertex>();
            int i = to;
            while (i < pairs.Count && pairs[i].Code == 0 &&
                   pairs[i].Value.Equals("VERTEX", StringComparison.OrdinalIgnoreCase))
            {
                int start = i + 1, end = start;
                while (end < pairs.Count && pairs[end].Code != 0) end++;
                var vertexData = pairs.GetRange(start, end - start);
                if (softImport
                    ? IsNonPlanar(vertexData, softImport: true, out _, 30)
                    : IsNonPlanar(vertexData, softImport: false, out _, 30, 40, 41))
                    is3d = true;
                if (vertexData.Any(x => x.Code == 42 && !ParseNumber(x.Value, out _))) malformed = true;
                vertices.Add(ReadVertex(vertexData));
                i = end;
            }
            if (i < pairs.Count && pairs[i].Code == 0 && pairs[i].Value.Equals("SEQEND", StringComparison.OrdinalIgnoreCase))
            {
                i++;
                while (i < pairs.Count && pairs[i].Code != 0) i++;
            }
            if (softImport && IsPaperSpace(data))
            {
                paperSpaceSkipped++;
                return i;
            }
            if (has3dFlag || is3d) MarkUnsupported(unsupported, "3D POLYLINE");
            else if (malformed) warnings.Add("POLYLINE: некорректное значение дугового сегмента.");
            else
            {
                if (flipZ)
                {
                    foreach (var v in vertices)
                    {
                        v.X = -v.X;
                        v.Bulge = -v.Bulge;
                    }
                }
                AddPolyline(vertices, closed, layer, target, warnings, softImport);
            }
            return i;
        }

        if (softImport && IsPaperSpace(data))
        {
            paperSpaceSkipped++;
            return to;
        }

        if (softImport && SoftIgnoredAnnotations.Contains(type))
        {
            MarkUnsupported(ignoredAnnotations, type);
            return to;
        }

        switch (type)
        {
            case "LINE":
                if (IsNonPlanar(data, softImport, out _, 30, 31)) { warnings.Add("LINE: 3D-координаты или изменённая система OCS не поддерживаются."); break; }
                if (Point(data, 10, 20, out var x0, out var y0) &&
                    Point(data, 11, 21, out var x1, out var y1))
                {
                    if (!softImport || Hypot(x1 - x0, y1 - y0) > 1e-8)
                        Add(target, new DxfElement(ElementKind.Line, Str(data, 8, "0"), x0, y0, x1, y1));
                }
                else warnings.Add("Линия с неполными координатами пропущена.");
                break;

            case "CIRCLE":
                if (IsNonPlanar(data, softImport, out bool flipCircle, 30)) { warnings.Add("CIRCLE: 3D-координаты или изменённая система OCS не поддерживаются."); break; }
                if (Point(data, 10, 20, out var cx, out var cy) &&
                    Double(data, 40, out var r) && r > 0)
                    Add(target, new DxfElement(ElementKind.Circle, Str(data, 8, "0"), flipCircle ? -cx : cx, cy, Radius: r));
                else warnings.Add("Окружность с некорректным радиусом пропущена.");
                break;

            case "ARC":
                if (IsNonPlanar(data, softImport, out bool flipArc, 30)) { warnings.Add("ARC: 3D-координаты или изменённая система OCS не поддерживаются."); break; }
                if (Point(data, 10, 20, out var ax, out var ay) &&
                    Double(data, 40, out var ar) && ar > 0 &&
                    Double(data, 50, out var start) && Double(data, 51, out var end))
                {
                    double sweep = (end - start) % 360d;
                    if (Math.Abs(sweep) < 1e-9)
                    {
                        if (!softImport) warnings.Add("ARC: совпадают углы начала и конца; дуга пропущена.");
                        break;
                    }
                    if (sweep < 0) sweep += 360d;
                    if (flipArc)
                    {
                        ax = -ax;
                        start = ((180.0 - (start + sweep)) % 360.0 + 360.0) % 360.0;
                    }
                    if (sweep >= 359.99999)
                        Add(target, new DxfElement(ElementKind.Circle, Str(data, 8, "0"), ax, ay, Radius: ar));
                    else
                        Add(target, new DxfElement(ElementKind.Arc, Str(data, 8, "0"), ax, ay,
                            Radius: ar, StartDegrees: start, SweepDegrees: sweep));
                }
                else warnings.Add("Дуга с некорректными параметрами пропущена.");
                break;

            case "LWPOLYLINE":
                if (softImport
                    ? IsNonPlanar(data, softImport: true, out bool flipLw, 38)
                    : IsNonPlanar(data, softImport: false, out flipLw, 38, 40, 41, 43))
                {
                    warnings.Add("LWPOLYLINE: 3D-координаты или изменённая система OCS не поддерживаются.");
                    break;
                }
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
                if (invalidBulge) warnings.Add("LWPOLYLINE: некорректное значение дугового сегмента.");
                else
                {
                    if (flipLw)
                    {
                        foreach (var v in verts)
                        {
                            v.X = -v.X;
                            v.Bulge = -v.Bulge;
                        }
                    }
                    AddPolyline(verts, (Int(data, 70) & 1) != 0, Str(data, 8, "0"), target, warnings, softImport);
                }
                break;

            case "ELLIPSE":
                if (IsNonPlanar(data, softImport, out bool flipEll, 30, 31)) { warnings.Add("ELLIPSE: 3D-координаты или изменённая система OCS не поддерживаются."); break; }
                ParseEllipse(data, target, warnings, flipEll);
                break;

            case "SPLINE":
                if (IsNonPlanar(data, softImport, out _, 30, 31)) { warnings.Add("SPLINE: 3D-координаты или изменённая система OCS не поддерживаются."); break; }
                ParseSpline(data, target, warnings);
                break;

            case "INSERT":
                if (IsNonPlanar(data, softImport, out bool flipIns, 30)) { warnings.Add("INSERT: 3D-координаты или изменённая система OCS не поддерживаются."); break; }
                string blockName = Str(data, 2, "");
                if (!string.IsNullOrWhiteSpace(blockName) && Point(data, 10, 20, out double ix, out double iy))
                {
                    double sx = Double(data, 41, out double vSx) && Math.Abs(vSx) > 1e-9 ? vSx : 1.0;
                    double sy = Double(data, 42, out double vSy) && Math.Abs(vSy) > 1e-9 ? vSy : 1.0;
                    double rot = Double(data, 50, out double vRot) ? vRot : 0.0;
                    if (flipIns)
                    {
                        ix = -ix;
                        sx = -sx;
                        rot = -rot;
                    }
                    inserts.Add(new BlockInsertRef(blockName, Str(data, 8, "0"), ix, iy, sx, sy, rot));
                }
                else
                {
                    warnings.Add("INSERT с неполными параметрами пропущен.");
                }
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
        return to;
    }

    private static void ParseEllipse(List<Pair> data, List<DxfElement> target, List<string> warnings, bool flipZ = false)
    {
        if (!Point(data, 10, 20, out double cx, out double cy) ||
            !Point(data, 11, 21, out double mx, out double my) ||
            !Double(data, 40, out double ratio) || ratio <= 0)
        {
            warnings.Add("ELLIPSE с некорректными параметрами пропущен.");
            return;
        }
        double a = Math.Sqrt(mx * mx + my * my);
        if (a < 1e-9) { warnings.Add("Вырожденный ELLIPSE пропущен."); return; }
        double b = a * ratio;
        double phi = Math.Atan2(my, mx);
        double cosPhi = Math.Cos(phi), sinPhi = Math.Sin(phi);

        double t0 = Double(data, 41, out double vT0) ? vT0 : 0.0;
        double t1 = Double(data, 42, out double vT1) ? vT1 : Math.PI * 2.0;
        while (t1 <= t0 + 1e-9) t1 += Math.PI * 2.0;
        double dt = t1 - t0;
        bool full = Math.Abs(dt - Math.PI * 2.0) < 1e-5;

        double maxR = Math.Max(a, b);
        double maxStepAngle = maxR > CurveChordTolMm ? 2.0 * Math.Acos(Math.Max(-1.0, 1.0 - CurveChordTolMm / maxR)) : 0.25;
        if (!double.IsFinite(maxStepAngle) || maxStepAngle < 1e-3) maxStepAngle = 0.05;
        int steps = Math.Clamp((int)Math.Ceiling(dt / maxStepAngle), full ? 24 : 8, 256);
        string layer = Str(data, 8, "0");

        (double X, double Y) Eval(double t)
        {
            double lx = a * Math.Cos(t), ly = (flipZ ? -b : b) * Math.Sin(t);
            return (cx + lx * cosPhi - ly * sinPhi, cy + lx * sinPhi + ly * cosPhi);
        }

        var pts = new List<(double X, double Y)>(steps + 1);
        for (int i = 0; i <= steps; i++)
        {
            double t = t0 + dt * i / steps;
            pts.Add(Eval(t));
        }
        if (full && pts.Count > 1) pts[^1] = pts[0];

        for (int i = 0; i < pts.Count - 1; i++)
        {
            var p0 = pts[i];
            var p1 = pts[i + 1];
            if (Hypot(p1.X - p0.X, p1.Y - p0.Y) > 1e-8)
                Add(target, new DxfElement(ElementKind.Line, layer, p0.X, p0.Y, p1.X, p1.Y));
        }
    }

    private static void ParseSpline(List<Pair> data, List<DxfElement> target, List<string> warnings)
    {
        string layer = Str(data, 8, "0");
        int flags = Int(data, 70);
        bool closed = (flags & 1) != 0;
        int degree = Int(data, 71);
        if (degree <= 0) degree = 3;

        var knots = new List<double>();
        var ctrl = new List<(double X, double Y)>();
        var weights = new List<double>();
        var fitPts = new List<(double X, double Y)>();

        double? pendX = null;
        double? pendFitX = null;
        foreach (var g in data)
        {
            switch (g.Code)
            {
                case 40:
                    if (ParseNumber(g.Value, out double k)) knots.Add(k);
                    break;
                case 10:
                    if (ParseNumber(g.Value, out double cx)) pendX = cx;
                    break;
                case 20:
                    if (pendX.HasValue && ParseNumber(g.Value, out double cy))
                    { ctrl.Add((pendX.Value, cy)); pendX = null; }
                    break;
                case 41:
                    if (ParseNumber(g.Value, out double w) && w > 0) weights.Add(w);
                    break;
                case 11:
                    if (ParseNumber(g.Value, out double fx)) pendFitX = fx;
                    break;
                case 21:
                    if (pendFitX.HasValue && ParseNumber(g.Value, out double fy))
                    { fitPts.Add((pendFitX.Value, fy)); pendFitX = null; }
                    break;
            }
        }

        if (ctrl.Count < 2)
        {
            if (fitPts.Count >= 2)
            {
                for (int i = 0; i < fitPts.Count - 1; i++)
                    Add(target, new DxfElement(ElementKind.Line, layer, fitPts[i].X, fitPts[i].Y, fitPts[i + 1].X, fitPts[i + 1].Y));
                if (closed && Hypot(fitPts[^1].X - fitPts[0].X, fitPts[^1].Y - fitPts[0].Y) > 1e-6)
                    Add(target, new DxfElement(ElementKind.Line, layer, fitPts[^1].X, fitPts[^1].Y, fitPts[0].X, fitPts[0].Y));
                return;
            }
            warnings.Add("SPLINE с недостаточным числом точек пропущен.");
            return;
        }

        if (weights.Count != ctrl.Count)
        {
            weights.Clear();
            for (int i = 0; i < ctrl.Count; i++) weights.Add(1.0);
        }

        // Clamped uniform fallback if knot vector is absent or invalid
        if (knots.Count < ctrl.Count + degree + 1)
        {
            knots.Clear();
            int n = ctrl.Count;
            for (int i = 0; i <= degree; i++) knots.Add(0.0);
            int interior = n - degree - 1;
            for (int i = 1; i <= interior; i++) knots.Add(i);
            for (int i = 0; i <= degree; i++) knots.Add(Math.Max(1, interior + 1));
        }

        int numCtrl = ctrl.Count;
        degree = Math.Min(degree, numCtrl - 1);
        double uStart = knots[degree];
        double uEnd = knots[numCtrl];
        if (uEnd <= uStart + 1e-12)
        {
            uStart = knots[0];
            uEnd = knots[^1];
        }
        if (uEnd <= uStart + 1e-12)
        {
            warnings.Add("Вырожденный SPLINE пропущен.");
            return;
        }

        (double X, double Y) EvalNurbs(double u)
        {
            double uClamped = Math.Clamp(u, uStart, uEnd);
            int span = degree;
            if (uClamped >= uEnd - 1e-12)
            {
                span = numCtrl - 1;
                while (span > degree && knots[span] >= uEnd - 1e-12) span--;
            }
            else
            {
                for (int j = degree; j < numCtrl; j++)
                {
                    if (uClamped >= knots[j] && uClamped < knots[j + 1]) { span = j; break; }
                }
            }

            var basis = new double[degree + 1];
            var left = new double[degree + 1];
            var right = new double[degree + 1];
            basis[0] = 1.0;
            for (int j = 1; j <= degree; j++)
            {
                left[j] = uClamped - knots[span + 1 - j];
                right[j] = knots[span + j] - uClamped;
                double saved = 0.0;
                for (int r = 0; r < j; r++)
                {
                    double denom = right[r + 1] + left[j - r];
                    double temp = Math.Abs(denom) > 1e-14 ? basis[r] / denom : 0.0;
                    basis[r] = saved + right[r + 1] * temp;
                    saved = left[j - r] * temp;
                }
                basis[j] = saved;
            }

            double wx = 0, wy = 0, wSum = 0;
            for (int j = 0; j <= degree; j++)
            {
                int idx = Math.Clamp(span - degree + j, 0, numCtrl - 1);
                double bw = basis[j] * weights[idx];
                wx += ctrl[idx].X * bw;
                wy += ctrl[idx].Y * bw;
                wSum += bw;
            }
            return wSum > 1e-14 ? (wx / wSum, wy / wSum) : ctrl[0];
        }

        var polyPts = new List<(double X, double Y)>();
        void Subdivide(double ua, double ub, (double X, double Y) pa, (double X, double Y) pb, int depth)
        {
            double um = 0.5 * (ua + ub);
            var pm = EvalNurbs(um);
            double dx = pb.X - pa.X, dy = pb.Y - pa.Y;
            double len = Hypot(dx, dy);
            double dev = len > 1e-9
                ? Math.Abs((pm.X - pa.X) * dy - (pm.Y - pa.Y) * dx) / len
                : Hypot(pm.X - pa.X, pm.Y - pa.Y);

            if (depth < 5 && (dev > CurveChordTolMm || (depth == 0 && len > 20.0)))
            {
                Subdivide(ua, um, pa, pm, depth + 1);
                Subdivide(um, ub, pm, pb, depth + 1);
            }
            else
            {
                polyPts.Add(pb);
            }
        }

        int seedSteps = Math.Clamp(numCtrl * 4, 12, 128);
        var prevPt = EvalNurbs(uStart);
        polyPts.Add(prevPt);
        double prevU = uStart;
        for (int i = 1; i <= seedSteps; i++)
        {
            double nextU = uStart + (uEnd - uStart) * i / seedSteps;
            var nextPt = EvalNurbs(nextU);
            Subdivide(prevU, nextU, prevPt, nextPt, 0);
            prevU = nextU;
            prevPt = nextPt;
        }
        if (closed && polyPts.Count > 2)
            polyPts[^1] = polyPts[0];

        for (int i = 0; i < polyPts.Count - 1; i++)
        {
            var a = polyPts[i];
            var b = polyPts[i + 1];
            if (Hypot(b.X - a.X, b.Y - a.Y) > 1e-8)
                Add(target, new DxfElement(ElementKind.Line, layer, a.X, a.Y, b.X, b.Y));
        }
    }

    private static void ExpandInsert(
        BlockInsertRef ins,
        Dictionary<string, BlockDef> blocks,
        List<DxfElement> target,
        List<string> warnings,
        Dictionary<string, int> unsupported,
        Dictionary<string, int> ignoredAnnotations,
        int depth)
    {
        if (depth >= 16)
        {
            warnings.Add($"BLOCK «{ins.BlockName}»: превышена глубина вложенности вставок.");
            return;
        }
        if (!blocks.TryGetValue(ins.BlockName, out var block))
        {
            MarkUnsupported(unsupported, "INSERT:" + ins.BlockName);
            return;
        }
        foreach (var w in block.Warnings)
            warnings.Add(w);
        foreach (var kv in block.Unsupported)
            unsupported[kv.Key] = unsupported.TryGetValue(kv.Key, out int cur) ? cur + kv.Value : kv.Value;
        foreach (var kv in block.IgnoredAnnotations)
            ignoredAnnotations[kv.Key] = ignoredAnnotations.TryGetValue(kv.Key, out int cur) ? cur + kv.Value : kv.Value;

        double rad = ins.RotationDegrees * Math.PI / 180.0;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        (double X, double Y) MapPt(double x, double y)
        {
            double lx = (x - block.BaseX) * ins.ScaleX;
            double ly = (y - block.BaseY) * ins.ScaleY;
            return (ins.X + lx * cos - ly * sin, ins.Y + lx * sin + ly * cos);
        }

        bool uniformScale = Math.Abs(Math.Abs(ins.ScaleX) - Math.Abs(ins.ScaleY)) < 1e-6;
        bool mirrored = ins.ScaleX * ins.ScaleY < 0;
        double absScale = Math.Abs(ins.ScaleX);

        foreach (var e in block.Elements)
        {
            string layer = string.Equals(e.Layer, "0", StringComparison.Ordinal) ? ins.Layer : e.Layer;
            switch (e.Kind)
            {
                case ElementKind.Line:
                {
                    var p0 = MapPt(e.X, e.Y);
                    var p1 = MapPt(e.X2, e.Y2);
                    Add(target, new DxfElement(ElementKind.Line, layer, p0.X, p0.Y, p1.X, p1.Y));
                    break;
                }
                case ElementKind.Circle when uniformScale:
                {
                    var c = MapPt(e.X, e.Y);
                    Add(target, new DxfElement(ElementKind.Circle, layer, c.X, c.Y, Radius: e.Radius * absScale));
                    break;
                }
                case ElementKind.Arc when uniformScale && !mirrored:
                {
                    var c = MapPt(e.X, e.Y);
                    Add(target, new DxfElement(ElementKind.Arc, layer, c.X, c.Y,
                        Radius: e.Radius * absScale, StartDegrees: e.StartDegrees + ins.RotationDegrees, SweepDegrees: e.SweepDegrees));
                    break;
                }
                default:
                {
                    // Discretize mirrored arcs or non-uniformly scaled circles/arcs cleanly
                    double a0 = e.Kind == ElementKind.Circle ? 0.0 : e.StartDegrees * Math.PI / 180.0;
                    double sweepRad = e.Kind == ElementKind.Circle ? Math.PI * 2.0 : e.SweepDegrees * Math.PI / 180.0;
                    int segs = e.Kind == ElementKind.Circle ? 48 : Math.Clamp((int)Math.Ceiling(Math.Abs(e.SweepDegrees) / 6.0), 8, 96);
                    var prev = MapPt(e.X + e.Radius * Math.Cos(a0), e.Y + e.Radius * Math.Sin(a0));
                    for (int s = 1; s <= segs; s++)
                    {
                        double a = a0 + sweepRad * s / segs;
                        var cur = MapPt(e.X + e.Radius * Math.Cos(a), e.Y + e.Radius * Math.Sin(a));
                        Add(target, new DxfElement(ElementKind.Line, layer, prev.X, prev.Y, cur.X, cur.Y));
                        prev = cur;
                    }
                    break;
                }
            }
        }

        foreach (var child in block.Inserts)
        {
            var mp = MapPt(child.X, child.Y);
            string childLayer = string.Equals(child.Layer, "0", StringComparison.Ordinal) ? ins.Layer : child.Layer;
            var worldChild = new BlockInsertRef(
                child.BlockName, childLayer, mp.X, mp.Y,
                child.ScaleX * ins.ScaleX, child.ScaleY * ins.ScaleY,
                child.RotationDegrees + ins.RotationDegrees);
            ExpandInsert(worldChild, blocks, target, warnings, unsupported, ignoredAnnotations, depth + 1);
        }
    }

    private static void MarkUnsupported(Dictionary<string, int> map, string kind)
    { map[kind] = map.TryGetValue(kind, out int count) ? count + 1 : 1; }

    private static void AddPolyline(List<Vertex> vertices, bool closed, string layer, List<DxfElement> target, List<string> warnings, bool softImport = false)
    {
        if (vertices.Count < 2)
        {
            if (!softImport) warnings.Add("Полилиния с менее чем двумя вершинами пропущена.");
            return;
        }
        if (vertices.Any(v => !v.HasX || !v.HasY))
        {
            warnings.Add("Полилиния с неполными координатами пропущена.");
            return;
        }
        for (int i = 0; i < vertices.Count - (closed ? 0 : 1); i++)
        {
            var a = vertices[i];
            var b = vertices[(i + 1) % vertices.Count];
            if (Math.Abs(a.Bulge) < 1e-10)
            {
                if (!softImport || Hypot(b.X - a.X, b.Y - a.Y) > 1e-8)
                    Add(target, new DxfElement(ElementKind.Line, layer, a.X, a.Y, b.X, b.Y));
                continue;
            }
            double dx = b.X - a.X, dy = b.Y - a.Y, len = Math.Sqrt(dx * dx + dy * dy);
            double theta = 4 * Math.Atan(a.Bulge);
            if (len < 1e-9 || Math.Abs(theta) >= 2 * Math.PI - 1e-8)
            {
                if (!softImport) warnings.Add("Вырожденный сегмент полилинии с дугой пропущен.");
                continue;
            }
            double radius = Math.Abs(len / (2 * Math.Sin(theta / 2)));
            double h = len / (2 * Math.Tan(theta / 2));
            double cx = (a.X + b.X) / 2 - dy / len * h;
            double cy = (a.Y + b.Y) / 2 + dx / len * h;
            double angle = Math.Atan2(a.Y - cy, a.X - cx) * 180 / Math.PI;
            Add(target, new DxfElement(ElementKind.Arc, layer, cx, cy, Radius: radius,
                StartDegrees: angle, SweepDegrees: theta * 180 / Math.PI));
        }
    }

    private static bool IsPaperSpace(List<Pair> groups)
    {
        foreach (var p in groups)
        {
            if (p.Code == 67 && (!int.TryParse(p.Value, out var paperspace) || paperspace != 0)) return true;
            if (p.Code == 410 && !p.Value.Equals("Model", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool IsNonPlanar(List<Pair> groups, bool softImport, out bool flipZ, params int[] zCodes)
    {
        flipZ = false;
        foreach (var p in groups)
        {
            if (!softImport)
            {
                if (p.Code == 67 && (!int.TryParse(p.Value, out var paperspace) || paperspace != 0)) return true;
                if (p.Code == 410 && !p.Value.Equals("Model", StringComparison.OrdinalIgnoreCase)) return true;
            }
            if (p.Code == 39)
            {
                if (!ParseNumber(p.Value, out double thickness) || Math.Abs(thickness) > 1e-7) return true;
            }
            if (zCodes.Contains(p.Code))
            {
                if (!ParseNumber(p.Value, out double z) || Math.Abs(z) > 1e-7) return true;
            }
        }
        // 210/220/230 specify the entity's extrusion normal (OCS).
        // Strict mode allows only (0,0,+1); soft mode also mirrors 2D OCS (0,0,-1).
        if (groups.Any(p => p.Code is 210 or 220 or 230))
        {
            var x = groups.FirstOrDefault(p => p.Code == 210);
            var y = groups.FirstOrDefault(p => p.Code == 220);
            var z = groups.FirstOrDefault(p => p.Code == 230);
            if (x.Value is not null && (!ParseNumber(x.Value, out double nx) || Math.Abs(nx) > 1e-7)) return true;
            if (y.Value is not null && (!ParseNumber(y.Value, out double ny) || Math.Abs(ny) > 1e-7)) return true;
            if (z.Value is not null)
            {
                if (!ParseNumber(z.Value, out double nz)) return true;
                if (Math.Abs(nz - 1) <= 1e-7) flipZ = false;
                else if (softImport && Math.Abs(nz + 1) <= 1e-7) flipZ = true;
                else return true;
            }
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

    private static double Hypot(double x, double y) => Math.Sqrt(x * x + y * y);

    private static void Add(List<DxfElement> target, DxfElement element)
    {
        if (target.Count >= MaxElements)
            throw new InvalidDataException("DXF: слишком много графических элементов.");
        target.Add(element);
    }
}

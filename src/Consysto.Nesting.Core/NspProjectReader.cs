using System.Globalization;
using System.Xml.Linq;
using Clipper2Lib;
using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

public sealed record LoadedNspProject(
    LoadedNestingProject Project,
    LaserCamOptions CamOptions,
    int LeadInCount,
    int KerfContourCount);

/// <summary>
/// Reads RayTools .nsp XML layout files (GroupNode -> shapes -> PolylineNode with bulges,
/// CUT/ENGRAVE tool layers, O/I outer/inner classification, NormalThickness/NormalMaterial,
/// kerf offsets, and lead-in parameters) into a full LoadedNestingProject.
/// </summary>
public static class NspProjectReader
{
    private const double Scale = NestingPolygonGeometry.Scale;

    private sealed record PolyContour(
        string Layer,       // "CUT" or "ENGRAVE"
        bool IsOuterHint,   // layer == "O"
        bool IsClosed,
        double AreaMm2,
        Bounds2D Bounds,
        Path64? Ring,
        List<DxfElement> Elements);

    public static LoadedNspProject Load(string nspPath)
    {
        if (!File.Exists(nspPath))
            throw new FileNotFoundException("Файл RayTools .nsp не найден.", nspPath);

        var doc = XDocument.Load(nspPath);
        var root = doc.Root ?? throw new InvalidDataException("Пустой XML в файле .nsp.");

        double thicknessMm = ParseDouble(root.Attribute("NormalThickness")?.Value, 0.0);
        if (thicknessMm <= 0) thicknessMm = 0.0;
        string rawMat = (string?)root.Attribute("NormalMaterial") ?? "";
        string material = string.IsNullOrWhiteSpace(rawMat) ? "Не указан" : rawMat.Trim();

        var nestParamEl = root.Element("NestParam");
        double gapMm = Math.Clamp(ParseDouble(nestParamEl?.Attribute("nestDis")?.Value, 8.0), 0.0, 100.0);
        double marginMm = Math.Clamp(ParseDouble(nestParamEl?.Attribute("nestDisBoard")?.Value, 10.0), 0.0, 100.0);

        var polyNodes = root.Descendants("PolylineNode").ToList();
        if (polyNodes.Count == 0)
            throw new InvalidDataException("В файле .nsp не найдено контуров (PolylineNode).");

        int leadInCount = 0;
        int kerfCount = 0;
        double outerKerf = 0.20, innerKerf = 0.15;
        bool hasOuterKerf = false, hasInnerKerf = false;
        CamLeadStyle detectedLeadStyle = CamLeadStyle.LineAndArc;
        double detectedLeadLen = 3.0, detectedLeadRadius = 1.0;

        var parsedContours = new List<PolyContour>();
        foreach (var pn in polyNodes)
        {
            var cp = pn.Element("CommonProperty");
            string ioAttr = ((string?)cp?.Attribute("layer") ?? "O").Trim();
            string tlayer = ((string?)cp?.Attribute("tlayer") ?? "1").Trim();
            string tlayerb = ((string?)cp?.Attribute("tlayerb") ?? "").Trim();

            bool isEngrave = tlayerb.Equals("ENGRAVE", StringComparison.OrdinalIgnoreCase) || tlayer == "8";
            string layer = isEngrave ? "ENGRAVE" : "CUT";
            bool isOuterHint = !isEngrave && ioAttr.Equals("O", StringComparison.OrdinalIgnoreCase);

            double offsetDis = Math.Abs(ParseDouble(cp?.Attribute("offsetDis")?.Value, 0.0));
            if (!isEngrave && offsetDis > 1e-5)
            {
                kerfCount++;
                if (isOuterHint && !hasOuterKerf) { outerKerf = offsetDis; hasOuterKerf = true; }
                else if (!isOuterHint && !hasInnerKerf) { innerKerf = offsetDis; hasInnerKerf = true; }
            }

            var leadInEl = pn.Element("leadIn");
            if (!isEngrave && leadInEl != null)
            {
                int lType = (int)Math.Round(ParseDouble(leadInEl.Attribute("Type")?.Value, 0));
                double lLen = ParseDouble(leadInEl.Attribute("Length")?.Value, 0);
                double lRad = ParseDouble(leadInEl.Attribute("R")?.Value, 0.1);
                if (lType > 0 && lLen > 1e-5)
                {
                    if (leadInCount == 0)
                    {
                        detectedLeadStyle = lType switch
                        {
                            1 => CamLeadStyle.Line,
                            2 => CamLeadStyle.Arc,
                            3 => CamLeadStyle.LineAndArc,
                            _ => CamLeadStyle.LineAndArc
                        };
                        detectedLeadLen = lLen;
                        if (lRad > 0.05) detectedLeadRadius = lRad;
                    }
                    leadInCount++;
                }
            }

            var nodesEl = pn.Element("pListAndBulges");
            if (nodesEl == null) continue;
            var rawPts = new List<(double X, double Y, double Bulge)>();
            foreach (var en in nodesEl.Elements("endNode"))
            {
                double x = ParseDouble(en.Attribute("x")?.Value, double.NaN);
                double y = ParseDouble(en.Attribute("y")?.Value, double.NaN);
                double bul = ParseDouble(en.Attribute("bul")?.Value, 0.0);
                if (double.IsFinite(x) && double.IsFinite(y))
                    rawPts.Add((x, y, double.IsFinite(bul) ? bul : 0.0));
            }
            if (rawPts.Count < 2) continue;

            var els = DecodePolylineNodes(rawPts, layer, out bool isClosed);
            if (els.Count == 0) continue;
            if (!isClosed && layer == "CUT" && els.Sum(ElementLen) <= 0.05) continue;

            var bounds = GeometryBounds.Of(els);
            Path64? ring = null;
            double areaMm2 = 0.0;
            if (isClosed)
            {
                ring = SampleElementsRing(els);
                if (ring.Count >= 3)
                    areaMm2 = Math.Abs(Clipper.Area(ring)) / (Scale * Scale);
            }
            parsedContours.Add(new PolyContour(layer, isOuterHint, isClosed, areaMm2, bounds, ring, els));
        }

        if (parsedContours.Count == 0)
            throw new InvalidDataException("В файле .nsp не удалось декодировать ни одного примитива.");

        // Normalize coordinates if layout is negative or far off sheet
        var allElements = parsedContours.SelectMany(c => c.Elements).ToList();
        var allBounds = GeometryBounds.Of(allElements);
        double margin = 10.0;
        double shiftX = 0, shiftY = 0;
        double sheetW = 3000.0, sheetH = 1500.0;
        if (allBounds.MinX < 0 || allBounds.MinY < 0)
        {
            shiftX = margin - allBounds.MinX;
            shiftY = margin - allBounds.MinY;
        }
        double maxRight = allBounds.MaxX + shiftX;
        double maxTop = allBounds.MaxY + shiftY;
        if (maxRight > sheetW - margin) sheetW = Math.Ceiling((maxRight + margin) / 100.0) * 100.0;
        if (maxTop > sheetH - margin) sheetH = Math.Ceiling((maxTop + margin) / 100.0) * 100.0;

        if (Math.Abs(shiftX) > 1e-6 || Math.Abs(shiftY) > 1e-6)
        {
            parsedContours = parsedContours.Select(c =>
            {
                var shifted = c.Elements.Select(e => TranslateElement(e, shiftX, shiftY)).ToList();
                var b = GeometryBounds.Of(shifted);
                var r = c.IsClosed ? SampleElementsRing(shifted) : null;
                return c with { Elements = shifted, Bounds = b, Ring = r };
            }).ToList();
        }

        // Reconstruct parts: closed outer CUT contours capture enclosed inner CUT + ENGRAVE contours.
        // Sort outer contours smallest-first so parts nested inside a frame's window claim their own holes first.
        var outerIndices = parsedContours
            .Select((c, idx) => (c, idx))
            .Where(x => x.c.Layer == "CUT" && x.c.IsClosed && x.c.Ring != null && x.c.IsOuterHint)
            .OrderBy(x => x.c.AreaMm2)
            .Select(x => x.idx)
            .ToList();

        // Fallback: if file had no layer="O" hints, infer outer contours by even nesting depth
        if (outerIndices.Count == 0)
        {
            var closedCut = parsedContours
                .Select((c, idx) => (c, idx))
                .Where(x => x.c.Layer == "CUT" && x.c.IsClosed && x.c.Ring != null)
                .ToList();
            foreach (var item in closedCut)
            {
                var probe = item.c.Ring![0];
                int depth = 0;
                foreach (var other in closedCut)
                {
                    if (other.idx == item.idx || other.c.AreaMm2 <= item.c.AreaMm2 * 1.001) continue;
                    if (Clipper.PointInPolygon(probe, other.c.Ring!) == PointInPolygonResult.IsInside)
                        depth++;
                }
                if (depth % 2 == 0)
                    outerIndices.Add(item.idx);
            }
            outerIndices = outerIndices.OrderBy(i => parsedContours[i].AreaMm2).ToList();
        }

        var assigned = new bool[parsedContours.Count];
        var islands = new List<List<DxfElement>>();

        var outerSet = outerIndices.ToHashSet();
        var buckets = outerIndices.ToDictionary(i => i, i => new List<DxfElement>(parsedContours[i].Elements));
        foreach (int oi in outerIndices) assigned[oi] = true;

        for (int i = 0; i < parsedContours.Count; i++)
        {
            if (assigned[i]) continue;
            var c = parsedContours[i];
            Point64 probe = c.Ring is { Count: > 0 }
                ? c.Ring[0]
                : new Point64((long)Math.Round(c.Elements[0].X * Scale), (long)Math.Round(c.Elements[0].Y * Scale));

            foreach (int oi in outerIndices)
            {
                var oc = parsedContours[oi];
                if (c.Bounds.MinX < oc.Bounds.MinX - 0.5 || c.Bounds.MaxX > oc.Bounds.MaxX + 0.5 ||
                    c.Bounds.MinY < oc.Bounds.MinY - 0.5 || c.Bounds.MaxY > oc.Bounds.MaxY + 0.5)
                    continue;
                if (oc.Ring != null && Clipper.PointInPolygon(probe, oc.Ring) != PointInPolygonResult.IsOutside)
                {
                    buckets[oi].AddRange(c.Elements);
                    assigned[i] = true;
                    break;
                }
            }
        }

        foreach (int oi in outerIndices)
            islands.Add(buckets[oi]);

        // Any remaining unassigned CUT contours become standalone islands
        for (int i = 0; i < parsedContours.Count; i++)
        {
            if (assigned[i]) continue;
            if (parsedContours[i].Layer == "CUT")
                islands.Add(new List<DxfElement>(parsedContours[i].Elements));
        }

        // Deduplicate identical parts across 0/90/180/270 rotations
        var partDefs = new List<PartDefinition>();
        var partCounts = new List<int>();
        var tempPlacements = new List<(int PartIdx, int Instance, double Ox, double Oy, double Angle)>();
        int autoSeq = 1;
        string baseStem = Path.GetFileNameWithoutExtension(nspPath);

        foreach (var isl in islands)
        {
            var cutEls = isl.Where(e => e.Layer == "CUT").ToList();
            if (cutEls.Count == 0) continue;
            var wb = GeometryBounds.Of(cutEls);
            double ox = wb.MinX, oy = wb.MinY;
            var localEls = isl.Select(e => TranslateElement(e, -ox, -oy)).ToList();
            var localBounds = GeometryBounds.Of(localEls.Where(e => e.Layer == "CUT"));

            int matchedIdx = -1;
            double matchedAngle = 0;
            double candCutLen = localEls.Where(e => e.Layer == "CUT").Sum(ElementLen);
            double candEngLen = localEls.Where(e => e.Layer == "ENGRAVE").Sum(ElementLen);

            for (int pi = 0; pi < partDefs.Count; pi++)
            {
                var ex = partDefs[pi];
                if (ex.Geometry.Elements.Count != localEls.Count) continue;
                if (Math.Abs(ex.Geometry.Elements.Where(e => e.Layer == "CUT").Sum(ElementLen) - candCutLen) > 0.25 ||
                    Math.Abs(ex.Geometry.Elements.Where(e => e.Layer == "ENGRAVE").Sum(ElementLen) - candEngLen) > 0.25)
                    continue;

                foreach (double ang in new[] { 0.0, 90.0, 180.0, 270.0 })
                {
                    var rb = PlacementGeometry.RotatedCutBounds(ex, ang, false);
                    if (Math.Abs(rb.Width - localBounds.Width) <= 0.15 &&
                        Math.Abs(rb.Height - localBounds.Height) <= 0.15 &&
                        GeometriesMatchAtAngle(ex, ang, localEls))
                    {
                        matchedIdx = pi;
                        matchedAngle = ang;
                        partCounts[pi]++;
                        break;
                    }
                }
                if (matchedIdx >= 0) break;
            }

            if (matchedIdx < 0)
            {
                var drawing = new DxfDrawing();
                drawing.Elements.AddRange(localEls);
                string pName = $"{baseStem}_П{autoSeq++}";
                var created = new PartDefinition(
                    $"embedded://nsp/{Guid.NewGuid():N}",
                    pName,
                    drawing,
                    localBounds,
                    1,
                    material,
                    thicknessMm);
                created = ResolvePartContourFlags(created);
                matchedIdx = partDefs.Count;
                partDefs.Add(created);
                partCounts.Add(1);
            }

            tempPlacements.Add((matchedIdx, partCounts[matchedIdx], ox, oy, matchedAngle));
        }

        var finalizedParts = new List<PartDefinition>(partDefs.Count);
        var layerMaps = new List<Dictionary<string, LayerOperation>>(partDefs.Count);
        for (int i = 0; i < partDefs.Count; i++)
        {
            var fp = partDefs[i] with { Quantity = Math.Max(1, partCounts[i]) };
            finalizedParts.Add(fp);
            var map = new Dictionary<string, LayerOperation>(StringComparer.OrdinalIgnoreCase) { ["CUT"] = LayerOperation.Cut };
            if (fp.Geometry.Elements.Any(e => e.Layer == "ENGRAVE"))
                map["ENGRAVE"] = LayerOperation.Engrave;
            layerMaps.Add(map);
        }

        var layout = new NestingResult { Options = new NestingOptions(sheetW, sheetH, gapMm, marginMm) };
        var sheet = new NestingSheet
        {
            Index = 0,
            ThicknessMm = thicknessMm,
            Material = material == "Не указан" ? "" : material
        };
        foreach (var tp in tempPlacements)
        {
            sheet.Placements.Add(new NestingPlacement(
                finalizedParts[tp.PartIdx],
                tp.Instance,
                tp.Ox,
                tp.Oy,
                0,
                tp.Angle,
                false));
        }
        layout.Sheets.Add(sheet);

        var detectedCam = new LaserCamOptions
        {
            EnableKerf = kerfCount > 0,
            OuterKerfMm = outerKerf,
            InnerKerfMm = innerKerf,
            EnableLead = leadInCount > 0,
            LeadStyle = detectedLeadStyle,
            LeadInLengthMm = detectedLeadLen,
            LeadArcRadiusMm = detectedLeadRadius
        };

        return new LoadedNspProject(
            new LoadedNestingProject(finalizedParts, layerMaps, layout),
            detectedCam,
            leadInCount,
            kerfCount);
    }

    private static PartDefinition ResolvePartContourFlags(PartDefinition candidate)
    {
        try
        {
            NestingPolygonGeometry.AuditForNesting(candidate);
            return candidate;
        }
        catch
        {
            var openCuts = candidate with { AllowInteriorOpenCuts = true };
            try
            {
                NestingPolygonGeometry.AuditForNesting(openCuts);
                return openCuts;
            }
            catch
            {
                return candidate with { AllowInteriorOpenCuts = true, SoftContours = true, UsedSoftImport = true };
            }
        }
    }

    private static List<DxfElement> DecodePolylineNodes(
        IReadOnlyList<(double X, double Y, double Bulge)> pts,
        string layer,
        out bool isClosed)
    {
        var result = new List<DxfElement>();
        isClosed = pts.Count >= 3 && Near(pts[0].X, pts[0].Y, pts[^1].X, pts[^1].Y);

        // Full circle stored as 3 endNodes with two semi-circle bulges (+1/+1 or -1/-1)
        if (pts.Count == 3 && isClosed &&
            Math.Abs(Math.Abs(pts[0].Bulge) - 1.0) < 1e-4 &&
            Math.Abs(Math.Abs(pts[1].Bulge) - 1.0) < 1e-4 &&
            Math.Sign(pts[0].Bulge) == Math.Sign(pts[1].Bulge))
        {
            double cx = (pts[0].X + pts[1].X) * 0.5;
            double cy = (pts[0].Y + pts[1].Y) * 0.5;
            double r = Math.Sqrt(Math.Pow(pts[1].X - pts[0].X, 2) + Math.Pow(pts[1].Y - pts[0].Y, 2)) * 0.5;
            if (r > 1e-4)
            {
                result.Add(new DxfElement(ElementKind.Circle, layer, cx, cy, 0, 0, r));
                return result;
            }
        }

        for (int i = 0; i < pts.Count - 1; i++)
        {
            var p1 = pts[i];
            var p2 = pts[i + 1];
            double dx = p2.X - p1.X, dy = p2.Y - p1.Y;
            double chord = Math.Sqrt(dx * dx + dy * dy);
            if (chord < 1e-5) continue;

            if (Math.Abs(p1.Bulge) < 1e-6)
            {
                result.Add(new DxfElement(ElementKind.Line, layer, p1.X, p1.Y, p2.X, p2.Y));
            }
            else
            {
                double sweepRad = 4.0 * Math.Atan(p1.Bulge);
                double sinHalf = Math.Sin(sweepRad * 0.5);
                if (Math.Abs(sinHalf) < 1e-7)
                {
                    result.Add(new DxfElement(ElementKind.Line, layer, p1.X, p1.Y, p2.X, p2.Y));
                    continue;
                }
                double radius = chord / (2.0 * Math.Abs(sinHalf));
                double h = (chord * 0.5) / Math.Tan(sweepRad * 0.5);
                double nx = -dy / chord, ny = dx / chord;
                double mx = (p1.X + p2.X) * 0.5, my = (p1.Y + p2.Y) * 0.5;
                double cx = mx + nx * h, cy = my + ny * h;
                double startDeg = Math.Atan2(p1.Y - cy, p1.X - cx) * 180.0 / Math.PI;
                double sweepDeg = sweepRad * 180.0 / Math.PI;
                result.Add(new DxfElement(ElementKind.Arc, layer, cx, cy, 0, 0, radius, startDeg, sweepDeg));
            }
        }
        return result;
    }

    private static Path64 SampleElementsRing(IReadOnlyList<DxfElement> elements)
    {
        var path = new Path64();
        foreach (var e in elements)
        {
            if (e.Kind == ElementKind.Circle)
            {
                for (int i = 0; i < 36; i++)
                {
                    double a = 2.0 * Math.PI * i / 36.0;
                    path.Add(new Point64((long)Math.Round((e.X + e.Radius * Math.Cos(a)) * Scale),
                        (long)Math.Round((e.Y + e.Radius * Math.Sin(a)) * Scale)));
                }
                break;
            }
            if (e.Kind == ElementKind.Line)
            {
                path.Add(new Point64((long)Math.Round(e.X * Scale), (long)Math.Round(e.Y * Scale)));
            }
            else if (e.Kind == ElementKind.Arc)
            {
                int steps = Math.Max(4, (int)Math.Ceiling(Math.Abs(e.SweepDegrees) / 10.0));
                for (int s = 0; s < steps; s++)
                {
                    double a = (e.StartDegrees + e.SweepDegrees * s / steps) * Math.PI / 180.0;
                    path.Add(new Point64((long)Math.Round((e.X + e.Radius * Math.Cos(a)) * Scale),
                        (long)Math.Round((e.Y + e.Radius * Math.Sin(a)) * Scale)));
                }
            }
        }
        return path;
    }

    private static bool GeometriesMatchAtAngle(PartDefinition existing, double angleDeg, IReadOnlyList<DxfElement> targetLocal)
    {
        var rb = PlacementGeometry.RotatedCutBounds(existing, angleDeg, false);
        var tempPlacement = new NestingPlacement(existing, 1, -rb.MinX, -rb.MinY, 0, angleDeg, false);
        var candEls = PlacementGeometry.OnSheet(tempPlacement).ToList();
        if (candEls.Count != targetLocal.Count) return false;

        var used = new bool[candEls.Count];
        foreach (var t in targetLocal)
        {
            var tb = GeometryBounds.Of(new[] { t });
            int hit = -1;
            for (int j = 0; j < candEls.Count; j++)
            {
                if (used[j] || candEls[j].Kind != t.Kind || candEls[j].Layer != t.Layer) continue;
                var cb = GeometryBounds.Of(new[] { candEls[j] });
                if (Math.Abs(cb.MinX - tb.MinX) <= 0.25 && Math.Abs(cb.MinY - tb.MinY) <= 0.25 &&
                    Math.Abs(cb.MaxX - tb.MaxX) <= 0.25 && Math.Abs(cb.MaxY - tb.MaxY) <= 0.25)
                {
                    hit = j;
                    break;
                }
            }
            if (hit < 0) return false;
            used[hit] = true;
        }
        return true;
    }

    private static DxfElement TranslateElement(DxfElement e, double dx, double dy) => e.Kind switch
    {
        ElementKind.Line => e with { X = e.X + dx, Y = e.Y + dy, X2 = e.X2 + dx, Y2 = e.Y2 + dy },
        ElementKind.Circle or ElementKind.Arc => e with { X = e.X + dx, Y = e.Y + dy },
        _ => e
    };

    private static double ElementLen(DxfElement e) => e.Kind switch
    {
        ElementKind.Line => Math.Sqrt((e.X2 - e.X) * (e.X2 - e.X) + (e.Y2 - e.Y) * (e.Y2 - e.Y)),
        ElementKind.Circle => 2 * Math.PI * e.Radius,
        ElementKind.Arc => e.Radius * Math.Abs(e.SweepDegrees) * Math.PI / 180.0,
        _ => 0.0
    };

    private static bool Near(double x1, double y1, double x2, double y2) =>
        Math.Abs(x1 - x2) <= 0.05 && Math.Abs(y1 - y2) <= 0.05;

    private static double ParseDouble(string? s, double fallback) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : fallback;
}

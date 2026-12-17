using System.Buffers.Binary;
using Clipper2Lib;
using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

public sealed record LoadedPwj5Project(
    LoadedNestingProject Project,
    int ObjectCount,
    int ContourCount,
    int SkippedArtifactCount,
    int ActiveLayerCount);

/// <summary>
/// Reads Trocen / LaserCAD .pwj5 binary project files (GDI+ PathData vector objects,
/// 332-byte per-object metadata, 255-entry layer table, and v5 footer) into a full LoadedNestingProject.
/// </summary>
public static class Pwj5ProjectReader
{
    private const double Scale = NestingPolygonGeometry.Scale;
    private const int LayerEntrySize = 456;

    private sealed record Pwj5LayerInfo(
        int Index,
        bool Used,
        uint ColorRef,
        uint Mode,
        double MaxPower,
        double MinPower,
        double SpeedMmS);

    private sealed record RawObject(
        byte ObjectType,
        int LayerIndex,
        (double X, double Y)[] Points,
        byte[] PointTypes);

    private sealed record PolyContour(
        string Layer,       // "CUT" or "ENGRAVE"
        bool IsClosed,
        double AreaMm2,
        Bounds2D Bounds,
        Path64? Ring,
        List<DxfElement> Elements);

    public static LoadedPwj5Project Load(string pwj5Path)
    {
        if (!File.Exists(pwj5Path))
            throw new FileNotFoundException("Файл LaserCAD .pwj5 не найден.", pwj5Path);

        byte[] data = File.ReadAllBytes(pwj5Path);
        if (data.Length < 16)
            throw new InvalidDataException("Файл .pwj5 слишком мал или повреждён.");

        int pos = 0;
        uint objectCount = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
        pos += 4;
        if (objectCount == 0 || objectCount > 1_000_000)
            throw new InvalidDataException($"Некорректное число объектов в .pwj5: {objectCount}.");

        var rawObjects = new List<RawObject>((int)Math.Min(objectCount, 4096));
        var usedLayerIndices = new HashSet<int>();

        for (uint objIdx = 0; objIdx < objectCount; objIdx++)
        {
            if (pos + 5 > data.Length)
                throw new InvalidDataException($"Неожиданный конец файла .pwj5 при чтении объекта #{objIdx}.");

            byte objType = data[pos++];
            uint npts = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
            pos += 4;

            if (npts > 2_000_000)
                throw new InvalidDataException($"Некорректное число точек ({npts}) в объекте #{objIdx}.");

            long geomBytes = (long)npts * 9L;
            if (pos + geomBytes + 4 > data.Length)
                throw new InvalidDataException($"Неожиданный конец файла .pwj5 в точках объекта #{objIdx}.");

            var pts = new (double X, double Y)[npts];
            for (int j = 0; j < npts; j++)
            {
                float fx = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(pos, 4));
                float fy = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(pos + 4, 4));
                pos += 8;
                // LaserCAD uses GDI+ coordinates (+X right, +Y down); negate Y to Cartesian (+Y up), keep X intact.
                pts[j] = (fx, -fy);
            }

            var ptTypes = new byte[npts];
            Buffer.BlockCopy(data, pos, ptTypes, 0, (int)npts);
            pos += (int)npts;

            uint metaSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
            pos += 4;
            if (metaSize < 0x100 || metaSize > 0x400)
                throw new InvalidDataException($"Неподдерживаемый размер метаданных объекта #{objIdx}: 0x{metaSize:X}.");

            int remainingMeta = (int)metaSize + 32; // for 0x128 (296): +32 => 328 bytes (+4 metaSize = 332 total)
            if (pos + remainingMeta > data.Length)
                throw new InvalidDataException($"Неожиданный конец файла .pwj5 в метаданных объекта #{objIdx}.");

            // +0x00 metaSize (already read), +0x04 enabled, +0x08 layerIndex -> offset 4 in remainingMeta
            int layerIdx = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 4, 4));
            pos += remainingMeta;

            rawObjects.Add(new RawObject(objType, layerIdx, pts, ptTypes));
            usedLayerIndices.Add(layerIdx);
        }

        // Optional Layer Table after vector objects
        var layersByIndex = new Dictionary<int, Pwj5LayerInfo>();
        if (pos + 4 <= data.Length)
        {
            uint layerCount = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
            if (layerCount is >= 1 and <= 1024 && pos + 4L + (long)layerCount * LayerEntrySize <= data.Length)
            {
                pos += 4;
                for (int l = 0; l < layerCount; l++)
                {
                    var span = data.AsSpan(pos, LayerEntrySize);
                    bool used = BinaryPrimitives.ReadUInt32LittleEndian(span[..4]) != 0;
                    uint colorRef = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(0x08, 4));
                    uint mode = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(0x24, 4));
                    int idx = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(0x28, 4));
                    double maxPower = BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(0x30, 8));
                    double minPower = BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(0x38, 8));
                    double speedMmS = BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(0x70, 8));
                    layersByIndex[idx] = new Pwj5LayerInfo(idx, used, colorRef, mode, maxPower, minPower, speedMmS);
                    pos += LayerEntrySize;
                }
            }
        }

        // Classify each referenced layer into CUT vs ENGRAVE
        double maxCutPower = 0.0;
        if (usedLayerIndices.Count > 1)
        {
            foreach (int li in usedLayerIndices)
            {
                if (layersByIndex.TryGetValue(li, out var info) && info.Mode != 0 && double.IsFinite(info.MaxPower))
                    maxCutPower = Math.Max(maxCutPower, info.MaxPower);
            }
        }

        var layerOpMap = new Dictionary<int, string>();
        foreach (int li in usedLayerIndices)
        {
            string op = "CUT";
            if (layersByIndex.TryGetValue(li, out var info))
            {
                if (info.Mode == 0)
                    op = "ENGRAVE";
                else if (usedLayerIndices.Count > 1 && maxCutPower > 0 && info.MaxPower > 0 && info.MaxPower <= maxCutPower * 0.45)
                    op = "ENGRAVE";
            }
            layerOpMap[li] = op;
        }

        int skippedArtifacts = 0;
        var parsedContours = new List<PolyContour>();
        var activeLayersSeen = new HashSet<int>();

        foreach (var obj in rawObjects)
        {
            if (obj.Points.Length < 2)
            {
                skippedArtifacts++;
                continue;
            }

            string layerName = layerOpMap.TryGetValue(obj.LayerIndex, out var mapped) ? mapped : "CUT";
            foreach (var subElsAndClosed in DecodeSubpaths(obj.Points, obj.PointTypes, layerName))
            {
                var els = subElsAndClosed.Elements;
                if (els.Count == 0)
                {
                    skippedArtifacts++;
                    continue;
                }

                var bounds = GeometryBounds.Of(els);
                double totalLen = els.Sum(ElementLen);
                if (Math.Max(bounds.Width, bounds.Height) <= 0.05 || totalLen <= 0.05)
                {
                    skippedArtifacts++;
                    continue;
                }

                activeLayersSeen.Add(obj.LayerIndex);
                bool isClosed = subElsAndClosed.IsClosed;
                Path64? ring = null;
                double areaMm2 = 0.0;
                if (isClosed)
                {
                    ring = SampleElementsRing(els);
                    if (ring.Count >= 3)
                        areaMm2 = Math.Abs(Clipper.Area(ring)) / (Scale * Scale);
                }

                parsedContours.Add(new PolyContour(layerName, isClosed, areaMm2, bounds, ring, els));
            }
        }

        if (parsedContours.Count == 0)
            throw new InvalidDataException("В файле .pwj5 не удалось декодировать ни одного контура.");

        // Normalize coordinates onto positive sheet canvas
        var allElements = parsedContours.SelectMany(c => c.Elements).ToList();
        var allBounds = GeometryBounds.Of(allElements);
        const double margin = 10.0;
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

        // Reconstruct parts: closed outer CUT contours (even nesting depth) capture enclosed holes & ENGRAVE
        var closedCut = parsedContours
            .Select((c, idx) => (c, idx))
            .Where(x => x.c.Layer == "CUT" && x.c.IsClosed && x.c.Ring != null)
            .ToList();

        var outerIndices = new List<int>();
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

        var assigned = new bool[parsedContours.Count];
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

        var islands = new List<List<DxfElement>>();
        foreach (int oi in outerIndices)
            islands.Add(buckets[oi]);

        for (int i = 0; i < parsedContours.Count; i++)
        {
            if (assigned[i]) continue;
            if (parsedContours[i].Layer == "CUT")
                islands.Add(new List<DxfElement>(parsedContours[i].Elements));
        }

        // Optional metadata from file name
        var fnMeta = FileNameMetadataParser.Parse(pwj5Path);
        string material = string.IsNullOrWhiteSpace(fnMeta.Material) ? "Не указан" : fnMeta.Material;
        double thicknessMm = fnMeta.ThicknessMm is > 0 ? fnMeta.ThicknessMm.Value : 0.0;

        // Deduplicate identical parts across 0/90/180/270 rotations
        var partDefs = new List<PartDefinition>();
        var partCounts = new List<int>();
        var tempPlacements = new List<(int PartIdx, int Instance, double Ox, double Oy, double Angle)>();
        int autoSeq = 1;
        string baseStem = Path.GetFileNameWithoutExtension(pwj5Path);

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
                    $"embedded://pwj5/{Guid.NewGuid():N}",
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

        var layout = new NestingResult { Options = new NestingOptions(sheetW, sheetH, 8.0, 10.0) };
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

        return new LoadedPwj5Project(
            new LoadedNestingProject(finalizedParts, layerMaps, layout),
            rawObjects.Count,
            parsedContours.Count,
            skippedArtifacts,
            Math.Max(1, activeLayersSeen.Count));
    }

    private static List<(List<DxfElement> Elements, bool IsClosed)> DecodeSubpaths(
        (double X, double Y)[] pts,
        byte[] ptTypes,
        string layer)
    {
        var output = new List<(List<DxfElement>, bool)>();
        int start = 0;
        while (start < pts.Length)
        {
            int end = start + 1;
            while (end < pts.Length && (ptTypes[end] & 0x07) != 0)
                end++;

            int count = end - start;
            if (count >= 2)
                output.Add(DecodeSingleSubpath(pts.AsSpan(start, count), ptTypes.AsSpan(start, count), layer));

            start = end;
        }
        return output;
    }

    private static (List<DxfElement> Elements, bool IsClosed) DecodeSingleSubpath(
        ReadOnlySpan<(double X, double Y)> pts,
        ReadOnlySpan<byte> types,
        string layer)
    {
        var elements = new List<DxfElement>();
        bool hasCloseFlag = false;
        for (int i = 0; i < types.Length; i++)
        {
            if ((types[i] & 0x80) != 0)
            {
                hasCloseFlag = true;
                break;
            }
        }

        bool geomClosed = pts.Length >= 3 && Near(pts[0].X, pts[0].Y, pts[^1].X, pts[^1].Y);
        bool isClosed = hasCloseFlag || geomClosed;

        // Check for full circle encoded purely as cubic Bezier triplets
        if (isClosed && TryDetectCircle(pts, types, out double circCx, out double circCy, out double circR))
        {
            elements.Add(new DxfElement(ElementKind.Circle, layer, circCx, circCy, 0, 0, circR));
            return (elements, true);
        }

        var cur = pts[0];
        var exactStart = cur;
        var exactEnd = cur;
        bool hasAny = false;

        void AppendLineTo((double X, double Y) target, double minLen = 0.002)
        {
            var from = hasAny ? exactEnd : cur;
            if (Dist(from, target) <= minLen)
                return;
            elements.Add(new DxfElement(ElementKind.Line, layer, from.X, from.Y, target.X, target.Y));
            if (!hasAny)
            {
                exactStart = from;
                hasAny = true;
            }
            exactEnd = target;
        }

        int j = 1;
        while (j < pts.Length)
        {
            byte kind = (byte)(types[j] & 0x07);
            if (kind == 1)
            {
                var next = pts[j];
                AppendLineTo(next);
                cur = next;
                j++;
            }
            else if (kind == 3 && j + 2 < pts.Length && (types[j + 1] & 0x07) == 3 && (types[j + 2] & 0x07) == 3)
            {
                var c1 = pts[j];
                var c2 = pts[j + 1];
                var end = pts[j + 2];
                if (TryFitCircularArc(hasAny ? exactEnd : cur, c1, c2, end, out double cx, out double cy, out double r, out double startDeg, out double sweepDeg))
                {
                    double a0 = startDeg * Math.PI / 180.0;
                    double a1 = (startDeg + sweepDeg) * Math.PI / 180.0;
                    (double X, double Y) arcStart = (cx + r * Math.Cos(a0), cy + r * Math.Sin(a0));
                    (double X, double Y) arcEnd = (cx + r * Math.Cos(a1), cy + r * Math.Sin(a1));

                    if (!hasAny)
                    {
                        exactStart = arcStart;
                        hasAny = true;
                    }
                    else if (Dist(exactEnd, arcStart) > 0.00005)
                    {
                        if (elements[^1].Kind == ElementKind.Line && Dist(exactEnd, arcStart) <= 0.05)
                        {
                            elements[^1] = elements[^1] with { X2 = arcStart.X, Y2 = arcStart.Y };
                        }
                        else
                        {
                            elements.Add(new DxfElement(ElementKind.Line, layer, exactEnd.X, exactEnd.Y, arcStart.X, arcStart.Y));
                        }
                    }

                    elements.Add(new DxfElement(ElementKind.Arc, layer, cx, cy, 0, 0, r, startDeg, sweepDeg));
                    exactEnd = arcEnd;
                }
                else
                {
                    var segStart = hasAny ? exactEnd : cur;
                    int beforeCount = elements.Count;
                    SubdivideCubicBezier(segStart, c1, c2, end, layer, elements, depth: 0);
                    if (elements.Count > beforeCount)
                    {
                        if (!hasAny)
                        {
                            exactStart = (elements[beforeCount].X, elements[beforeCount].Y);
                            hasAny = true;
                        }
                        exactEnd = (elements[^1].X2, elements[^1].Y2);
                    }
                }
                cur = end;
                j += 3;
            }
            else
            {
                var next = pts[j];
                AppendLineTo(next);
                cur = next;
                j++;
            }
        }

        if (isClosed && hasAny && Dist(exactEnd, exactStart) > 0.00005)
        {
            if (elements[^1].Kind == ElementKind.Line && Dist(exactEnd, exactStart) <= 0.05)
                elements[^1] = elements[^1] with { X2 = exactStart.X, Y2 = exactStart.Y };
            else
                elements.Add(new DxfElement(ElementKind.Line, layer, exactEnd.X, exactEnd.Y, exactStart.X, exactStart.Y));
        }

        return (elements, isClosed);
    }

    private static bool TryDetectCircle(
        ReadOnlySpan<(double X, double Y)> pts,
        ReadOnlySpan<byte> types,
        out double cx,
        out double cy,
        out double radius)
    {
        cx = cy = radius = 0;
        if (pts.Length < 10 || (pts.Length - 1) % 3 != 0)
            return false;

        for (int i = 1; i < types.Length; i++)
        {
            if ((types[i] & 0x07) != 3)
                return false;
        }

        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        for (int i = 0; i < pts.Length; i += 3)
        {
            minX = Math.Min(minX, pts[i].X);
            minY = Math.Min(minY, pts[i].Y);
            maxX = Math.Max(maxX, pts[i].X);
            maxY = Math.Max(maxY, pts[i].Y);
        }

        double w = maxX - minX, h = maxY - minY;
        if (w < 0.1 || h < 0.1 || Math.Abs(w - h) > 0.08)
            return false;

        cx = (minX + maxX) * 0.5;
        cy = (minY + maxY) * 0.5;
        radius = (w + h) * 0.25;

        for (int i = 0; i + 3 < pts.Length; i += 3)
        {
            var p0 = pts[i];
            var p1 = pts[i + 1];
            var p2 = pts[i + 2];
            var p3 = pts[i + 3];
            if (Math.Abs(double.Hypot(p0.X - cx, p0.Y - cy) - radius) > 0.06)
                return false;
            var mid = EvalCubic(p0, p1, p2, p3, 0.5);
            if (Math.Abs(double.Hypot(mid.X - cx, mid.Y - cy) - radius) > 0.06)
                return false;
        }

        return true;
    }

    private static bool TryFitCircularArc(
        (double X, double Y) p0,
        (double X, double Y) p1,
        (double X, double Y) p2,
        (double X, double Y) p3,
        out double cx,
        out double cy,
        out double radius,
        out double startDeg,
        out double sweepDeg)
    {
        cx = cy = radius = startDeg = sweepDeg = 0;
        double chord = Dist(p0, p3);
        if (chord < 0.05) return false;

        // Tangent vectors at start and end
        double tx0 = p1.X - p0.X, ty0 = p1.Y - p0.Y;
        double tx1 = p3.X - p2.X, ty1 = p3.Y - p2.Y;
        double len0 = double.Hypot(tx0, ty0), len1 = double.Hypot(tx1, ty1);
        if (len0 < 1e-4 || len1 < 1e-4) return false;

        // Normals to tangents: n0 = (-ty0, tx0), n1 = (-ty1, tx1)
        double nx0 = -ty0 / len0, ny0 = tx0 / len0;
        double nx1 = -ty1 / len1, ny1 = tx1 / len1;
        double det = nx0 * ny1 - ny0 * nx1;

        bool centerFound = false;
        if (Math.Abs(det) > 1e-4)
        {
            double dx = p3.X - p0.X, dy = p3.Y - p0.Y;
            double t = (dx * ny1 - dy * nx1) / det;
            cx = p0.X + t * nx0;
            cy = p0.Y + t * ny0;
            centerFound = double.IsFinite(cx) && double.IsFinite(cy);
        }

        if (!centerFound)
        {
            // Fallback: circumcircle of p0, B(0.5), p3
            var mid = EvalCubic(p0, p1, p2, p3, 0.5);
            if (!TryCircumcircle(p0, mid, p3, out cx, out cy))
                return false;
        }

        radius = double.Hypot(p0.X - cx, p0.Y - cy);
        if (!double.IsFinite(radius) || radius < 0.05 || radius > 50_000.0)
            return false;

        double rEnd = double.Hypot(p3.X - cx, p3.Y - cy);
        if (Math.Abs(rEnd - radius) > 0.03)
            return false;

        double a0 = Math.Atan2(p0.Y - cy, p0.X - cx);
        double a1 = Math.Atan2(p3.Y - cy, p3.X - cx);
        double sweepRad = NormalizeSignedAngle(a1 - a0);

        // Determine orientation from midpoint B(0.5)
        var bMid = EvalCubic(p0, p1, p2, p3, 0.5);
        double aMid = Math.Atan2(bMid.Y - cy, bMid.X - cx);
        double dMid = NormalizeSignedAngle(aMid - a0);
        if (Math.Sign(dMid) != 0 && Math.Sign(dMid) != Math.Sign(sweepRad))
            sweepRad = sweepRad > 0 ? sweepRad - 2 * Math.PI : sweepRad + 2 * Math.PI;

        double absSweepDeg = Math.Abs(sweepRad) * 180.0 / Math.PI;
        if (absSweepDeg < 0.5 || absSweepDeg > 175.0)
            return false;

        // Verify 5 interior sample points lie tightly on the fitted circle
        foreach (double t in new[] { 0.2, 0.35, 0.5, 0.65, 0.8 })
        {
            var pt = EvalCubic(p0, p1, p2, p3, t);
            if (Math.Abs(double.Hypot(pt.X - cx, pt.Y - cy) - radius) > 0.03)
                return false;
        }

        startDeg = a0 * 180.0 / Math.PI;
        sweepDeg = sweepRad * 180.0 / Math.PI;
        return true;
    }

    private static bool TryCircumcircle(
        (double X, double Y) a,
        (double X, double Y) b,
        (double X, double Y) c,
        out double cx,
        out double cy)
    {
        cx = cy = 0;
        double d = 2.0 * (a.X * (b.Y - c.Y) + b.X * (c.Y - a.Y) + c.X * (a.Y - b.Y));
        if (Math.Abs(d) < 1e-6) return false;
        double a2 = a.X * a.X + a.Y * a.Y;
        double b2 = b.X * b.X + b.Y * b.Y;
        double c2 = c.X * c.X + c.Y * c.Y;
        cx = (a2 * (b.Y - c.Y) + b2 * (c.Y - a.Y) + c2 * (a.Y - b.Y)) / d;
        cy = (a2 * (c.X - b.X) + b2 * (a.X - c.X) + c2 * (b.X - a.X)) / d;
        return double.IsFinite(cx) && double.IsFinite(cy);
    }

    private static double NormalizeSignedAngle(double rad)
    {
        while (rad > Math.PI) rad -= 2.0 * Math.PI;
        while (rad < -Math.PI) rad += 2.0 * Math.PI;
        return rad;
    }

    private static (double X, double Y) EvalCubic(
        (double X, double Y) p0,
        (double X, double Y) p1,
        (double X, double Y) p2,
        (double X, double Y) p3,
        double t)
    {
        double u = 1.0 - t;
        double u2 = u * u, t2 = t * t;
        double w0 = u2 * u, w1 = 3 * u2 * t, w2 = 3 * u * t2, w3 = t2 * t;
        return (w0 * p0.X + w1 * p1.X + w2 * p2.X + w3 * p3.X,
                w0 * p0.Y + w1 * p1.Y + w2 * p2.Y + w3 * p3.Y);
    }

    private static void SubdivideCubicBezier(
        (double X, double Y) p0,
        (double X, double Y) p1,
        (double X, double Y) p2,
        (double X, double Y) p3,
        string layer,
        List<DxfElement> output,
        int depth)
    {
        const double flatnessTol = 0.02;
        if (depth >= 6 || (PointToSegmentDist(p1, p0, p3) <= flatnessTol && PointToSegmentDist(p2, p0, p3) <= flatnessTol))
        {
            if (Dist(p0, p3) > 1e-5)
                output.Add(new DxfElement(ElementKind.Line, layer, p0.X, p0.Y, p3.X, p3.Y));
            return;
        }

        var m01 = Mid(p0, p1);
        var m12 = Mid(p1, p2);
        var m23 = Mid(p2, p3);
        var m012 = Mid(m01, m12);
        var m123 = Mid(m12, m23);
        var m0123 = Mid(m012, m123);

        SubdivideCubicBezier(p0, m01, m012, m0123, layer, output, depth + 1);
        SubdivideCubicBezier(m0123, m123, m23, p3, layer, output, depth + 1);
    }

    private static (double X, double Y) Mid((double X, double Y) a, (double X, double Y) b) =>
        ((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5);

    private static double PointToSegmentDist((double X, double Y) p, (double X, double Y) a, (double X, double Y) b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double len2 = dx * dx + dy * dy;
        if (len2 < 1e-10) return Dist(p, a);
        double t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2, 0.0, 1.0);
        return double.Hypot(p.X - (a.X + t * dx), p.Y - (a.Y + t * dy));
    }

    private static double Dist((double X, double Y) a, (double X, double Y) b) =>
        double.Hypot(b.X - a.X, b.Y - a.Y);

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
}

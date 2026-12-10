using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

/// <summary>
/// 2D CAD editing operations (Explode, Scale, Trim, Extend) for both sheet graphics
/// and placed part contours in world sheet coordinates.
/// </summary>
public static class CadGeometryOps
{
    private const double Eps = 1e-5;
    private const double DedupTol = 1e-4;

    public readonly record struct SceneTarget(
        bool IsGraphic,
        Guid GraphicId,
        int PlacementIndex,
        int ElementIndex,
        int SubIndex = 0);

    public sealed record SceneEdge(
        SceneTarget Target,
        ElementKind Kind,
        string Layer,
        double X1,
        double Y1,
        double X2 = 0,
        double Y2 = 0,
        double Radius = 0,
        double StartDegrees = 0,
        double SweepDegrees = 0);

    public sealed record TrimPreviewResult(
        bool Found,
        SceneEdge? TargetEdge,
        DxfElement? CutPortion,
        IReadOnlyList<DxfElement> KeptSegments,
        string? Reason = null);

    public sealed record ExtendPreviewResult(
        bool Found,
        SceneEdge? TargetEdge,
        DxfElement? ExtendedElement,
        double NewEndX,
        double NewEndY,
        bool ExtendsStart,
        string? Reason = null);

    public static double NormalizeDeg(double deg) => ((deg % 360.0) + 360.0) % 360.0;

    /// <summary>Collects all editable/cutting edges on a sheet (graphics + placed part contours).</summary>
    public static List<SceneEdge> CollectSheetEdges(NestingSheet sheet, bool includeText = false)
    {
        var edges = new List<SceneEdge>();
        foreach (var g in sheet.Graphics)
        {
            if (g.Kind == GraphicShapeKind.Text && !includeText) continue;
            var els = SheetGraphicGeometry.ToDxfElements(g);
            for (int si = 0; si < els.Count; si++)
            {
                var e = els[si];
                edges.Add(FromDxfElement(
                    new SceneTarget(true, g.Id, -1, -1, si),
                    e));
            }
        }

        for (int pi = 0; pi < sheet.Placements.Count; pi++)
        {
            int ei = 0;
            foreach (var e in PlacementGeometry.OnSheet(sheet.Placements[pi]))
            {
                edges.Add(FromDxfElement(
                    new SceneTarget(false, Guid.Empty, pi, ei, 0),
                    e));
                ei++;
            }
        }

        return edges;
    }

    public static SceneEdge FromDxfElement(SceneTarget target, DxfElement e) => new(
        target,
        e.Kind,
        e.Layer,
        e.X,
        e.Y,
        e.X2,
        e.Y2,
        e.Radius,
        e.StartDegrees,
        e.SweepDegrees);

    public static DxfElement ToDxfElement(SceneEdge edge) => new(
        edge.Kind,
        edge.Layer,
        edge.X1,
        edge.Y1,
        edge.X2,
        edge.Y2,
        edge.Radius,
        edge.StartDegrees,
        edge.SweepDegrees);

    /// <summary>Explodes a compound sheet graphic (Rectangle or Text) into primitive Line/Arc items.</summary>
    public static bool TryExplodeGraphic(SheetGraphicItem item, out List<SheetGraphicItem> exploded)
    {
        exploded = new List<SheetGraphicItem>();
        if (item.Kind is not (GraphicShapeKind.Rectangle or GraphicShapeKind.Text))
            return false;

        var els = SheetGraphicGeometry.ToDxfElements(item);
        if (els.Count == 0) return false;

        foreach (var e in els)
        {
            var g = FromDxfToGraphic(e, item.Layer);
            if (g != null) exploded.Add(g);
        }
        return exploded.Count > 0;
    }

    /// <summary>Scales a sheet graphic around (cx, cy). Non-uniform scaling on circles/arcs converts to lines.</summary>
    public static List<SheetGraphicItem> ScaleGraphic(
        SheetGraphicItem g,
        double cx,
        double cy,
        double scaleX,
        double scaleY,
        bool preserveId = true)
    {
        if (!double.IsFinite(scaleX) || !double.IsFinite(scaleY) || scaleX <= 1e-4 || scaleY <= 1e-4)
            throw new ArgumentOutOfRangeException(nameof(scaleX), CoreLoc.T("Масштаб должен быть положительным числом.", "Scale must be a positive number."));

        bool uniform = Math.Abs(scaleX - scaleY) < 1e-6;
        Guid id = preserveId ? g.Id : Guid.NewGuid();
        (double X, double Y) Sc(double x, double y) => (cx + (x - cx) * scaleX, cy + (y - cy) * scaleY);

        switch (g.Kind)
        {
            case GraphicShapeKind.Line:
            {
                var p1 = Sc(g.X1, g.Y1);
                var p2 = Sc(g.X2, g.Y2);
                return new List<SheetGraphicItem> { g with { Id = id, X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y } };
            }
            case GraphicShapeKind.Circle:
            {
                if (uniform)
                {
                    var c = Sc(g.X1, g.Y1);
                    return new List<SheetGraphicItem> { g with { Id = id, X1 = c.X, Y1 = c.Y, X2 = Math.Max(0.1, g.X2 * scaleX) } };
                }
                return ScaleElementsAsGraphics(SheetGraphicGeometry.ToDxfElements(g), g.Layer, cx, cy, scaleX, scaleY);
            }
            case GraphicShapeKind.Arc:
            {
                if (uniform)
                {
                    var c = Sc(g.X1, g.Y1);
                    return new List<SheetGraphicItem> { g with { Id = id, X1 = c.X, Y1 = c.Y, X2 = Math.Max(0.1, g.X2 * scaleX) } };
                }
                return ScaleElementsAsGraphics(SheetGraphicGeometry.ToDxfElements(g), g.Layer, cx, cy, scaleX, scaleY);
            }
            case GraphicShapeKind.Rectangle:
            {
                if (uniform || g.CornerRadius <= 1e-3)
                {
                    var p0 = Sc(g.X1, g.Y1);
                    return new List<SheetGraphicItem>
                    {
                        g with
                        {
                            Id = id,
                            X1 = p0.X,
                            Y1 = p0.Y,
                            X2 = Math.Max(0.1, g.X2 * scaleX),
                            Y2 = Math.Max(0.1, g.Y2 * scaleY),
                            CornerRadius = g.CornerRadius * Math.Min(scaleX, scaleY)
                        }
                    };
                }
                return ScaleElementsAsGraphics(SheetGraphicGeometry.ToDxfElements(g), g.Layer, cx, cy, scaleX, scaleY);
            }
            case GraphicShapeKind.Text:
            {
                var c = Sc(g.X1, g.Y1);
                return new List<SheetGraphicItem> { g with { Id = id, X1 = c.X, Y1 = c.Y, X2 = Math.Clamp(g.X2 * scaleY, 1.0, 500.0) } };
            }
            default:
                return new List<SheetGraphicItem> { g with { Id = id } };
        }
    }

    /// <summary>Scales a DXF drawing around (cx, cy). Non-uniform scaling converts Circle/Arc to line chords.</summary>
    public static DxfDrawing ScaleDrawing(DxfDrawing drawing, double cx, double cy, double scaleX, double scaleY)
    {
        if (!double.IsFinite(scaleX) || !double.IsFinite(scaleY) || scaleX <= 1e-4 || scaleY <= 1e-4)
            throw new ArgumentOutOfRangeException(nameof(scaleX), CoreLoc.T("Масштаб должен быть положительным числом.", "Scale must be a positive number."));

        bool uniform = Math.Abs(scaleX - scaleY) < 1e-6;
        var result = new DxfDrawing();
        foreach (var e in drawing.Elements)
        {
            if (e.Kind == ElementKind.Line)
            {
                result.Elements.Add(e with
                {
                    X = cx + (e.X - cx) * scaleX,
                    Y = cy + (e.Y - cy) * scaleY,
                    X2 = cx + (e.X2 - cx) * scaleX,
                    Y2 = cy + (e.Y2 - cy) * scaleY
                });
            }
            else if (uniform)
            {
                result.Elements.Add(e with
                {
                    X = cx + (e.X - cx) * scaleX,
                    Y = cy + (e.Y - cy) * scaleY,
                    Radius = Math.Max(0.05, e.Radius * scaleX)
                });
            }
            else
            {
                foreach (var seg in ApproximateArcOrCircleScaled(e, cx, cy, scaleX, scaleY))
                    result.Elements.Add(seg);
            }
        }
        return result;
    }

    /// <summary>Finds the nearest edge to (pickX, pickY) within tolerance and computes its Trim result.</summary>
    public static TrimPreviewResult ComputeTrim(
        IReadOnlyList<SceneEdge> sceneEdges,
        double pickX,
        double pickY,
        double pickTolMm,
        SceneTarget? explicitTarget = null)
    {
        SceneEdge? target = explicitTarget != null
            ? sceneEdges.FirstOrDefault(e => e.Target == explicitTarget)
            : FindClosestEdge(sceneEdges, pickX, pickY, pickTolMm);

        if (target == null)
            return new TrimPreviewResult(false, null, null, Array.Empty<DxfElement>(), CoreLoc.T("Наведите на линию, дугу или окружность для обрезки.", "Hover over a line, arc, or circle to trim."));

        var boundaries = sceneEdges.Where(e => e.Target != target.Target).ToList();
        if (target.Kind == ElementKind.Line)
            return TrimLine(target, boundaries, pickX, pickY);
        if (target.Kind == ElementKind.Circle)
            return TrimCircle(target, boundaries, pickX, pickY);
        if (target.Kind == ElementKind.Arc)
            return TrimArc(target, boundaries, pickX, pickY);

        return new TrimPreviewResult(false, target, null, Array.Empty<DxfElement>(), CoreLoc.T("Обрезка не поддерживается для этого элемента.", "Trim is not supported for this element."));
    }

    /// <summary>Finds the nearest Line/Arc edge to (pickX, pickY) and computes its Extend result to the closest boundary.</summary>
    public static ExtendPreviewResult ComputeExtend(
        IReadOnlyList<SceneEdge> sceneEdges,
        double pickX,
        double pickY,
        double pickTolMm,
        SceneTarget? explicitTarget = null)
    {
        SceneEdge? target = explicitTarget != null
            ? sceneEdges.FirstOrDefault(e => e.Target == explicitTarget)
            : FindClosestEdge(sceneEdges, pickX, pickY, pickTolMm);

        if (target == null)
            return new ExtendPreviewResult(false, null, null, 0, 0, false, CoreLoc.T("Наведите ближе к концу отрезка для удлинения.", "Hover closer to the endpoint of a line or arc to extend."));

        if (target.Kind == ElementKind.Line)
        {
            var boundaries = sceneEdges.Where(e => e.Target != target.Target).ToList();
            return ExtendLine(target, boundaries, pickX, pickY);
        }

        if (target.Kind == ElementKind.Arc)
        {
            var boundaries = sceneEdges.Where(e => e.Target != target.Target).ToList();
            return ExtendArc(target, boundaries, pickX, pickY);
        }

        return new ExtendPreviewResult(false, target, null, 0, 0, false, CoreLoc.T("Удлинение поддерживается для отрезков и дуг.", "Extend is supported for lines and arcs."));
    }

    public static SceneEdge? FindClosestEdge(IReadOnlyList<SceneEdge> edges, double x, double y, double maxDistMm)
    {
        SceneEdge? best = null;
        double bestDist = maxDistMm;
        foreach (var e in edges)
        {
            double d = DistanceToEdge(e, x, y);
            if (d <= bestDist)
            {
                bestDist = d;
                best = e;
            }
        }
        return best;
    }

    public static SheetGraphicItem? FromDxfToGraphic(DxfElement e, string? layerOverride = null)
    {
        string layer = layerOverride ?? (e.Layer == "ENGRAVE" ? "ENGRAVE" : "CUT");
        return e.Kind switch
        {
            ElementKind.Line => new SheetGraphicItem(Guid.NewGuid(), layer, GraphicShapeKind.Line, e.X, e.Y, e.X2, e.Y2),
            ElementKind.Circle => new SheetGraphicItem(Guid.NewGuid(), layer, GraphicShapeKind.Circle, e.X, e.Y, e.Radius, 0),
            ElementKind.Arc => new SheetGraphicItem(Guid.NewGuid(), layer, GraphicShapeKind.Arc, e.X, e.Y, e.Radius, e.StartDegrees, ArcSweepDegrees: e.SweepDegrees),
            _ => null
        };
    }

    /// <summary>Transforms world-space DxfElements back into a placement's local coordinates.</summary>
    public static DxfElement WorldToPlacementLocal(DxfElement worldElem, NestingPlacement placement)
    {
        var cutBounds = PlacementGeometry.RotatedCutBounds(placement.Part, placement.RotationDegrees, placement.Mirrored);
        double dx = placement.OriginX - cutBounds.MinX;
        double dy = placement.OriginY - cutBounds.MinY;
        double angRad = -placement.RotationDegrees * Math.PI / 180.0;
        double cos = Math.Cos(angRad), sin = Math.Sin(angRad);

        (double X, double Y) InvPt(double wx, double wy)
        {
            double ux = wx - dx, uy = wy - dy;
            double rx = ux * cos - uy * sin;
            double ry = ux * sin + uy * cos;
            return placement.Mirrored ? (-rx, ry) : (rx, ry);
        }

        if (worldElem.Kind == ElementKind.Line)
        {
            var p1 = InvPt(worldElem.X, worldElem.Y);
            var p2 = InvPt(worldElem.X2, worldElem.Y2);
            return worldElem with { X = p1.X, Y = p1.Y, X2 = p2.X, Y2 = p2.Y };
        }
        if (worldElem.Kind == ElementKind.Circle)
        {
            var c = InvPt(worldElem.X, worldElem.Y);
            return worldElem with { X = c.X, Y = c.Y };
        }
        if (worldElem.Kind == ElementKind.Arc)
        {
            var c = InvPt(worldElem.X, worldElem.Y);
            double unrotStart = NormalizeDeg(worldElem.StartDegrees - placement.RotationDegrees);
            double localStart = placement.Mirrored ? NormalizeDeg(180.0 - unrotStart) : unrotStart;
            double localSweep = placement.Mirrored ? -worldElem.SweepDegrees : worldElem.SweepDegrees;
            return worldElem with { X = c.X, Y = c.Y, StartDegrees = localStart, SweepDegrees = localSweep };
        }
        throw new InvalidDataException("Unsupported element kind.");
    }

    /// <summary>
    /// Normalizes edited local elements to (0,0) and returns the updated placement origin
    /// so all untouched elements remain at the exact same world coordinates on the sheet.
    /// </summary>
    public static (PartDefinition UpdatedPart, double NewOriginX, double NewOriginY) NormalizeEditedPart(
        PartDefinition basePart,
        NestingPlacement currentPlacement,
        IReadOnlyList<DxfElement> editedLocalElements,
        string newName,
        int quantity)
    {
        if (!editedLocalElements.Any(e => e.Layer == "CUT"))
            throw new InvalidDataException(CoreLoc.T("У детали должен остаться хотя бы один элемент слоя CUT.", "A part must retain at least one CUT layer element."));

        var oldCutBounds = PlacementGeometry.RotatedCutBounds(currentPlacement.Part, currentPlacement.RotationDegrees, currentPlacement.Mirrored);
        double dxOld = currentPlacement.OriginX - oldCutBounds.MinX;
        double dyOld = currentPlacement.OriginY - oldCutBounds.MinY;

        var rawBounds = GeometryBounds.Of(editedLocalElements);
        double sx = rawBounds.MinX, sy = rawBounds.MinY;

        var shifted = new DxfDrawing();
        foreach (var e in editedLocalElements)
        {
            shifted.Elements.Add(e with
            {
                X = e.X - sx,
                Y = e.Y - sy,
                X2 = e.Kind == ElementKind.Line ? e.X2 - sx : e.X2,
                Y2 = e.Kind == ElementKind.Line ? e.Y2 - sy : e.Y2
            });
        }

        var part = new PartDefinition(
            $"embedded://{Guid.NewGuid():N}",
            newName,
            shifted,
            GeometryBounds.Of(shifted.Elements),
            quantity,
            basePart.Material,
            basePart.ThicknessMm,
            basePart.AllowAutoMirror);

        // Shift vector in rotated/mirrored local frame before translation
        var shiftTransformed = PlacementGeometry.Transform(new DxfElement(ElementKind.Circle, "CUT", sx, sy), currentPlacement.RotationDegrees, currentPlacement.Mirrored);
        var newCutBounds = PlacementGeometry.RotatedCutBounds(part, currentPlacement.RotationDegrees, currentPlacement.Mirrored);

        double newOriginX = dxOld + shiftTransformed.X + newCutBounds.MinX;
        double newOriginY = dyOld + shiftTransformed.Y + newCutBounds.MinY;
        return (part, newOriginX, newOriginY);
    }

    private static TrimPreviewResult TrimLine(SceneEdge target, IReadOnlyList<SceneEdge> boundaries, double px, double py)
    {
        double dx = target.X2 - target.X1, dy = target.Y2 - target.Y1;
        double len2 = dx * dx + dy * dy;
        if (len2 <= 1e-10)
            return new TrimPreviewResult(false, target, null, Array.Empty<DxfElement>(), CoreLoc.T("Отрезок слишком короткий.", "Line segment is too short."));

        double len = Math.Sqrt(len2);
        double tClick = Math.Clamp(((px - target.X1) * dx + (py - target.Y1) * dy) / len2, 0.0, 1.0);

        var cuts = new List<double>();
        foreach (var b in boundaries)
        {
            foreach (var pt in IntersectSegmentWithEdge(target.X1, target.Y1, target.X2, target.Y2, b))
            {
                double t = ((pt.X - target.X1) * dx + (pt.Y - target.Y1) * dy) / len2;
                if (t > 1e-5 && t < 1.0 - 1e-5)
                    cuts.Add(t);
            }
        }

        var sorted = DeduplicateSorted(cuts, 1e-4 / Math.Max(1.0, len));
        if (sorted.Count == 0)
            return new TrimPreviewResult(false, target, null, Array.Empty<DxfElement>(), CoreLoc.T("Нет пересечений с другими линиями для обрезки.", "No intersections with other lines to trim."));

        var stops = new List<double>(sorted.Count + 2) { 0.0 };
        stops.AddRange(sorted);
        stops.Add(1.0);

        int segIdx = 0;
        for (int i = 0; i < stops.Count - 1; i++)
        {
            if (tClick >= stops[i] - 1e-7 && tClick <= stops[i + 1] + 1e-7)
            {
                segIdx = i;
                break;
            }
        }

        double ta = stops[segIdx], tb = stops[segIdx + 1];
        var cutElem = new DxfElement(
            ElementKind.Line,
            target.Layer,
            target.X1 + dx * ta,
            target.Y1 + dy * ta,
            target.X1 + dx * tb,
            target.Y1 + dy * tb);

        var kept = new List<DxfElement>(2);
        if (ta * len > 0.02)
            kept.Add(new DxfElement(ElementKind.Line, target.Layer, target.X1, target.Y1, target.X1 + dx * ta, target.Y1 + dy * ta));
        if ((1.0 - tb) * len > 0.02)
            kept.Add(new DxfElement(ElementKind.Line, target.Layer, target.X1 + dx * tb, target.Y1 + dy * tb, target.X2, target.Y2));

        return new TrimPreviewResult(true, target, cutElem, kept);
    }

    private static TrimPreviewResult TrimCircle(SceneEdge target, IReadOnlyList<SceneEdge> boundaries, double px, double py)
    {
        if (target.Radius <= 1e-4)
            return new TrimPreviewResult(false, target, null, Array.Empty<DxfElement>(), CoreLoc.T("Радиус окружности слишком мал.", "Circle radius is too small."));

        var angles = new List<double>();
        foreach (var b in boundaries)
        {
            foreach (var pt in IntersectCircleOrArcWithEdge(target.X1, target.Y1, target.Radius, 0, 360, isCircle: true, b))
            {
                double ang = NormalizeDeg(Math.Atan2(pt.Y - target.Y1, pt.X - target.X1) * 180.0 / Math.PI);
                angles.Add(ang);
            }
        }

        var sorted = DeduplicateAnglesDeg(angles, 0.05 / Math.Max(1.0, target.Radius));
        if (sorted.Count < 2)
            return new TrimPreviewResult(false, target, null, Array.Empty<DxfElement>(), CoreLoc.T("Для обрезки окружности нужно минимум 2 точки пересечения.", "Trimming a circle requires at least 2 intersection points."));

        double clickAng = NormalizeDeg(Math.Atan2(py - target.Y1, px - target.X1) * 180.0 / Math.PI);
        int segIdx = sorted.Count - 1;
        for (int i = 0; i < sorted.Count - 1; i++)
        {
            if (clickAng >= sorted[i] && clickAng <= sorted[i + 1])
            {
                segIdx = i;
                break;
            }
        }

        double aStart = sorted[segIdx];
        double aEnd = sorted[(segIdx + 1) % sorted.Count];
        double cutSweep = NormalizeDeg(aEnd - aStart);
        if (cutSweep < 1e-3) cutSweep = 360.0;
        double keepSweep = 360.0 - cutSweep;

        var cutArc = new DxfElement(ElementKind.Arc, target.Layer, target.X1, target.Y1, Radius: target.Radius, StartDegrees: aStart, SweepDegrees: cutSweep);
        var kept = keepSweep > 0.05
            ? new List<DxfElement> { new(ElementKind.Arc, target.Layer, target.X1, target.Y1, Radius: target.Radius, StartDegrees: aEnd, SweepDegrees: keepSweep) }
            : new List<DxfElement>();

        return new TrimPreviewResult(true, target, cutArc, kept);
    }

    private static TrimPreviewResult TrimArc(SceneEdge target, IReadOnlyList<SceneEdge> boundaries, double px, double py)
    {
        if (target.Radius <= 1e-4 || Math.Abs(target.SweepDegrees) <= 1e-4)
            return new TrimPreviewResult(false, target, null, Array.Empty<DxfElement>(), CoreLoc.T("Дуга вырождена.", "Arc is degenerate."));

        double clickAng = NormalizeDeg(Math.Atan2(py - target.Y1, px - target.X1) * 180.0 / Math.PI);
        double uClick = Math.Clamp(ArcParamForAngle(target.StartDegrees, target.SweepDegrees, clickAng), 0.0, 1.0);

        var cuts = new List<double>();
        foreach (var b in boundaries)
        {
            foreach (var pt in IntersectCircleOrArcWithEdge(target.X1, target.Y1, target.Radius, target.StartDegrees, target.SweepDegrees, isCircle: false, b))
            {
                double ang = NormalizeDeg(Math.Atan2(pt.Y - target.Y1, pt.X - target.X1) * 180.0 / Math.PI);
                double u = ArcParamForAngle(target.StartDegrees, target.SweepDegrees, ang);
                if (u > 1e-4 && u < 1.0 - 1e-4)
                    cuts.Add(u);
            }
        }

        double tolU = 1e-3 / Math.Max(1.0, Math.Abs(target.SweepDegrees) * Math.PI / 180.0 * target.Radius);
        var sorted = DeduplicateSorted(cuts, tolU);
        if (sorted.Count == 0)
            return new TrimPreviewResult(false, target, null, Array.Empty<DxfElement>(), CoreLoc.T("Нет пересечений с дугой для обрезки.", "No intersections with the arc to trim."));

        var stops = new List<double>(sorted.Count + 2) { 0.0 };
        stops.AddRange(sorted);
        stops.Add(1.0);

        int segIdx = 0;
        for (int i = 0; i < stops.Count - 1; i++)
        {
            if (uClick >= stops[i] - 1e-6 && uClick <= stops[i + 1] + 1e-6)
            {
                segIdx = i;
                break;
            }
        }

        double ua = stops[segIdx], ub = stops[segIdx + 1];
        var cutArc = new DxfElement(
            ElementKind.Arc,
            target.Layer,
            target.X1,
            target.Y1,
            Radius: target.Radius,
            StartDegrees: NormalizeDeg(target.StartDegrees + ua * target.SweepDegrees),
            SweepDegrees: (ub - ua) * target.SweepDegrees);

        var kept = new List<DxfElement>(2);
        double arcLen = target.Radius * Math.Abs(target.SweepDegrees) * Math.PI / 180.0;
        if (ua * arcLen > 0.02)
        {
            kept.Add(new DxfElement(
                ElementKind.Arc,
                target.Layer,
                target.X1,
                target.Y1,
                Radius: target.Radius,
                StartDegrees: target.StartDegrees,
                SweepDegrees: ua * target.SweepDegrees));
        }
        if ((1.0 - ub) * arcLen > 0.02)
        {
            kept.Add(new DxfElement(
                ElementKind.Arc,
                target.Layer,
                target.X1,
                target.Y1,
                Radius: target.Radius,
                StartDegrees: NormalizeDeg(target.StartDegrees + ub * target.SweepDegrees),
                SweepDegrees: (1.0 - ub) * target.SweepDegrees));
        }

        return new TrimPreviewResult(true, target, cutArc, kept);
    }

    private static ExtendPreviewResult ExtendLine(SceneEdge target, IReadOnlyList<SceneEdge> boundaries, double px, double py)
    {
        double dx = target.X2 - target.X1, dy = target.Y2 - target.Y1;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len <= 1e-6)
            return new ExtendPreviewResult(false, target, null, 0, 0, false, CoreLoc.T("Отрезок слишком короткий.", "Line segment is too short."));

        double dStart = Math.Sqrt((px - target.X1) * (px - target.X1) + (py - target.Y1) * (py - target.Y1));
        double dEnd = Math.Sqrt((px - target.X2) * (px - target.X2) + (py - target.Y2) * (py - target.Y2));
        bool extendStart = dStart < dEnd;

        double ox = extendStart ? target.X1 : target.X2;
        double oy = extendStart ? target.Y1 : target.Y2;
        double ux = (extendStart ? -dx : dx) / len;
        double uy = (extendStart ? -dy : dy) / len;

        double bestDist = double.PositiveInfinity;
        double hitX = 0, hitY = 0;

        foreach (var b in boundaries)
        {
            foreach (var pt in IntersectRayWithEdge(ox, oy, ux, uy, b))
            {
                double dist = (pt.X - ox) * ux + (pt.Y - oy) * uy;
                if (dist > 1e-4 && dist < bestDist)
                {
                    bestDist = dist;
                    hitX = pt.X;
                    hitY = pt.Y;
                }
            }
        }

        if (!double.IsFinite(bestDist))
            return new ExtendPreviewResult(false, target, null, 0, 0, extendStart, CoreLoc.T("На продолжении отрезка нет целевой линии.", "No boundary line along the line extension."));

        var updated = extendStart
            ? new DxfElement(ElementKind.Line, target.Layer, hitX, hitY, target.X2, target.Y2)
            : new DxfElement(ElementKind.Line, target.Layer, target.X1, target.Y1, hitX, hitY);

        return new ExtendPreviewResult(true, target, updated, hitX, hitY, extendStart);
    }

    private static ExtendPreviewResult ExtendArc(SceneEdge target, IReadOnlyList<SceneEdge> boundaries, double px, double py)
    {
        if (target.Radius <= 1e-4 || Math.Abs(target.SweepDegrees) <= 1e-4)
            return new ExtendPreviewResult(false, target, null, 0, 0, false, CoreLoc.T("Дуга вырождена.", "Arc is degenerate."));

        double sRad = target.StartDegrees * Math.PI / 180.0;
        double eRad = (target.StartDegrees + target.SweepDegrees) * Math.PI / 180.0;
        double sx = target.X1 + target.Radius * Math.Cos(sRad), sy = target.Y1 + target.Radius * Math.Sin(sRad);
        double ex = target.X1 + target.Radius * Math.Cos(eRad), ey = target.Y1 + target.Radius * Math.Sin(eRad);
        bool extendStart = ((px - sx) * (px - sx) + (py - sy) * (py - sy)) < ((px - ex) * (px - ex) + (py - ey) * (py - ey));

        // Direction along circle outward from chosen endpoint
        int dirSign = extendStart ? -Math.Sign(target.SweepDegrees) : Math.Sign(target.SweepDegrees);
        double anchorDeg = extendStart ? target.StartDegrees : NormalizeDeg(target.StartDegrees + target.SweepDegrees);

        double bestDelta = double.PositiveInfinity;
        double hitX = 0, hitY = 0;

        foreach (var b in boundaries)
        {
            foreach (var pt in IntersectCircleOrArcWithEdge(target.X1, target.Y1, target.Radius, 0, 360, isCircle: true, b))
            {
                double ang = NormalizeDeg(Math.Atan2(pt.Y - target.Y1, pt.X - target.X1) * 180.0 / Math.PI);
                double delta = dirSign > 0 ? NormalizeDeg(ang - anchorDeg) : NormalizeDeg(anchorDeg - ang);
                if (delta > 0.05 && delta < 359.95 - Math.Abs(target.SweepDegrees) && delta < bestDelta)
                {
                    bestDelta = delta;
                    hitX = pt.X;
                    hitY = pt.Y;
                }
            }
        }

        if (!double.IsFinite(bestDelta))
            return new ExtendPreviewResult(false, target, null, 0, 0, extendStart, CoreLoc.T("На продолжении дуги нет целевой линии.", "No boundary line along the arc extension."));

        double newStart = extendStart ? NormalizeDeg(target.StartDegrees + dirSign * bestDelta) : target.StartDegrees;
        double newSweep = extendStart
            ? target.SweepDegrees - dirSign * bestDelta
            : target.SweepDegrees + dirSign * bestDelta;

        var updated = new DxfElement(ElementKind.Arc, target.Layer, target.X1, target.Y1, Radius: target.Radius, StartDegrees: newStart, SweepDegrees: newSweep);
        return new ExtendPreviewResult(true, target, updated, hitX, hitY, extendStart);
    }

    // ── Intersection primitives ──

    private static List<(double X, double Y)> IntersectSegmentWithEdge(double x1, double y1, double x2, double y2, SceneEdge b)
    {
        var pts = new List<(double X, double Y)>();
        if (b.Kind == ElementKind.Line)
        {
            if (IntersectLines(x1, y1, x2, y2, b.X1, b.Y1, b.X2, b.Y2, out double t, out double u) &&
                t is >= -1e-6 and <= 1.0 + 1e-6 && u is >= -1e-6 and <= 1.0 + 1e-6)
            {
                pts.Add((x1 + (x2 - x1) * t, y1 + (y2 - y1) * t));
            }
            return pts;
        }

        foreach (var pt in IntersectInfiniteLineCircle(x1, y1, x2, y2, b.X1, b.Y1, b.Radius))
        {
            double t = ProjectParamOnSegment(x1, y1, x2, y2, pt.X, pt.Y);
            if (t is >= -1e-5 and <= 1.0 + 1e-5 && PointOnCircleOrArc(pt.X, pt.Y, b))
                pts.Add(pt);
        }
        return pts;
    }

    private static List<(double X, double Y)> IntersectRayWithEdge(double ox, double oy, double ux, double uy, SceneEdge b)
    {
        var pts = new List<(double X, double Y)>();
        if (b.Kind == ElementKind.Line)
        {
            if (IntersectLines(ox, oy, ox + ux, oy + uy, b.X1, b.Y1, b.X2, b.Y2, out double t, out double u) &&
                t > 1e-5 && u is >= -1e-5 and <= 1.0 + 1e-5)
            {
                pts.Add((ox + ux * t, oy + uy * t));
            }
            return pts;
        }

        foreach (var pt in IntersectInfiniteLineCircle(ox, oy, ox + ux, oy + uy, b.X1, b.Y1, b.Radius))
        {
            double t = (pt.X - ox) * ux + (pt.Y - oy) * uy;
            if (t > 1e-4 && PointOnCircleOrArc(pt.X, pt.Y, b))
                pts.Add(pt);
        }
        return pts;
    }

    private static List<(double X, double Y)> IntersectCircleOrArcWithEdge(
        double cx, double cy, double r, double startDeg, double sweepDeg, bool isCircle, SceneEdge b)
    {
        var pts = new List<(double X, double Y)>();
        if (b.Kind == ElementKind.Line)
        {
            foreach (var pt in IntersectInfiniteLineCircle(b.X1, b.Y1, b.X2, b.Y2, cx, cy, r))
            {
                double t = ProjectParamOnSegment(b.X1, b.Y1, b.X2, b.Y2, pt.X, pt.Y);
                if (t is >= -1e-5 and <= 1.0 + 1e-5 && (isCircle || AngleOnArc(cx, cy, startDeg, sweepDeg, pt.X, pt.Y)))
                    pts.Add(pt);
            }
            return pts;
        }

        foreach (var pt in IntersectCircles(cx, cy, r, b.X1, b.Y1, b.Radius))
        {
            if ((isCircle || AngleOnArc(cx, cy, startDeg, sweepDeg, pt.X, pt.Y)) && PointOnCircleOrArc(pt.X, pt.Y, b))
                pts.Add(pt);
        }
        return pts;
    }

    private static bool IntersectLines(
        double x1, double y1, double x2, double y2,
        double x3, double y3, double x4, double y4,
        out double t, out double u)
    {
        double rx = x2 - x1, ry = y2 - y1;
        double sx = x4 - x3, sy = y4 - y3;
        double denom = rx * sy - ry * sx;
        if (Math.Abs(denom) < 1e-10)
        {
            t = 0; u = 0;
            return false;
        }
        double dx = x3 - x1, dy = y3 - y1;
        t = (dx * sy - dy * sx) / denom;
        u = (dx * ry - dy * rx) / denom;
        return true;
    }

    private static List<(double X, double Y)> IntersectInfiniteLineCircle(
        double x1, double y1, double x2, double y2,
        double cx, double cy, double r)
    {
        var list = new List<(double X, double Y)>(2);
        double dx = x2 - x1, dy = y2 - y1;
        double a = dx * dx + dy * dy;
        if (a <= 1e-12 || r <= 1e-6) return list;

        double fx = x1 - cx, fy = y1 - cy;
        double b = 2.0 * (fx * dx + fy * dy);
        double c = fx * fx + fy * fy - r * r;
        double disc = b * b - 4.0 * a * c;
        if (disc < -1e-6) return list;
        if (disc < 0) disc = 0;

        double sq = Math.Sqrt(disc);
        double t1 = (-b - sq) / (2.0 * a);
        double t2 = (-b + sq) / (2.0 * a);
        list.Add((x1 + t1 * dx, y1 + t1 * dy));
        if (sq > 1e-7)
            list.Add((x1 + t2 * dx, y1 + t2 * dy));
        return list;
    }

    private static List<(double X, double Y)> IntersectCircles(double x0, double y0, double r0, double x1, double y1, double r1)
    {
        var list = new List<(double X, double Y)>(2);
        double dx = x1 - x0, dy = y1 - y0;
        double d = Math.Sqrt(dx * dx + dy * dy);
        if (d <= 1e-7 || d > r0 + r1 + 1e-5 || d < Math.Abs(r0 - r1) - 1e-5)
            return list;

        double a = (r0 * r0 - r1 * r1 + d * d) / (2.0 * d);
        double h2 = r0 * r0 - a * a;
        if (h2 < -1e-6) return list;
        double h = h2 > 0 ? Math.Sqrt(h2) : 0;

        double xm = x0 + a * dx / d;
        double ym = y0 + a * dy / d;
        double rx = -dy * (h / d);
        double ry = dx * (h / d);

        list.Add((xm + rx, ym + ry));
        if (h > 1e-6)
            list.Add((xm - rx, ym - ry));
        return list;
    }

    private static double ProjectParamOnSegment(double x1, double y1, double x2, double y2, double px, double py)
    {
        double dx = x2 - x1, dy = y2 - y1;
        double len2 = dx * dx + dy * dy;
        return len2 <= 1e-12 ? 0 : ((px - x1) * dx + (py - y1) * dy) / len2;
    }

    private static bool PointOnCircleOrArc(double px, double py, SceneEdge e) =>
        e.Kind == ElementKind.Circle || AngleOnArc(e.X1, e.Y1, e.StartDegrees, e.SweepDegrees, px, py);

    private static bool AngleOnArc(double cx, double cy, double startDeg, double sweepDeg, double px, double py)
    {
        double ang = NormalizeDeg(Math.Atan2(py - cy, px - cx) * 180.0 / Math.PI);
        double u = ArcParamForAngle(startDeg, sweepDeg, ang);
        return u >= -1e-3 && u <= 1.0 + 1e-3;
    }

    private static double ArcParamForAngle(double startDeg, double sweepDeg, double angleDeg)
    {
        if (Math.Abs(sweepDeg) < 1e-7) return 0;
        double delta = sweepDeg >= 0
            ? NormalizeDeg(angleDeg - startDeg)
            : -NormalizeDeg(startDeg - angleDeg);
        // Handle slight overshoot near endpoints
        double u = delta / sweepDeg;
        if (u > 1.0 && Math.Abs(delta - sweepDeg) > 180.0)
            u = (delta - (sweepDeg >= 0 ? 360.0 : -360.0)) / sweepDeg;
        return u;
    }

    private static double DistanceToEdge(SceneEdge e, double px, double py)
    {
        if (e.Kind == ElementKind.Line)
        {
            double t = Math.Clamp(ProjectParamOnSegment(e.X1, e.Y1, e.X2, e.Y2, px, py), 0.0, 1.0);
            double qx = e.X1 + (e.X2 - e.X1) * t;
            double qy = e.Y1 + (e.Y2 - e.Y1) * t;
            return Math.Sqrt((px - qx) * (px - qx) + (py - qy) * (py - qy));
        }

        double distToCenter = Math.Sqrt((px - e.X1) * (px - e.X1) + (py - e.Y1) * (py - e.Y1));
        if (e.Kind == ElementKind.Circle)
            return Math.Abs(distToCenter - e.Radius);

        double ang = NormalizeDeg(Math.Atan2(py - e.Y1, px - e.X1) * 180.0 / Math.PI);
        double u = ArcParamForAngle(e.StartDegrees, e.SweepDegrees, ang);
        if (u is >= 0 and <= 1)
            return Math.Abs(distToCenter - e.Radius);

        double sRad = e.StartDegrees * Math.PI / 180.0;
        double eRad = (e.StartDegrees + e.SweepDegrees) * Math.PI / 180.0;
        double d1 = Math.Sqrt(Math.Pow(px - (e.X1 + e.Radius * Math.Cos(sRad)), 2) + Math.Pow(py - (e.Y1 + e.Radius * Math.Sin(sRad)), 2));
        double d2 = Math.Sqrt(Math.Pow(px - (e.X1 + e.Radius * Math.Cos(eRad)), 2) + Math.Pow(py - (e.Y1 + e.Radius * Math.Sin(eRad)), 2));
        return Math.Min(d1, d2);
    }

    private static List<double> DeduplicateSorted(List<double> values, double tol)
    {
        values.Sort();
        var clean = new List<double>();
        foreach (double v in values)
            if (clean.Count == 0 || Math.Abs(v - clean[^1]) > tol)
                clean.Add(v);
        return clean;
    }

    private static List<double> DeduplicateAnglesDeg(List<double> angles, double tolRad)
    {
        double tolDeg = Math.Max(1e-4, tolRad * 180.0 / Math.PI);
        var sorted = DeduplicateSorted(angles, tolDeg);
        if (sorted.Count > 1 && 360.0 - sorted[^1] + sorted[0] <= tolDeg)
            sorted.RemoveAt(sorted.Count - 1);
        return sorted;
    }

    private static List<SheetGraphicItem> ScaleElementsAsGraphics(
        IReadOnlyList<DxfElement> elements,
        string layer,
        double cx,
        double cy,
        double sx,
        double sy)
    {
        var items = new List<SheetGraphicItem>();
        foreach (var e in elements)
        {
            if (e.Kind == ElementKind.Line)
            {
                items.Add(new SheetGraphicItem(
                    Guid.NewGuid(), layer, GraphicShapeKind.Line,
                    cx + (e.X - cx) * sx, cy + (e.Y - cy) * sy,
                    cx + (e.X2 - cx) * sx, cy + (e.Y2 - cy) * sy));
            }
            else
            {
                foreach (var seg in ApproximateArcOrCircleScaled(e, cx, cy, sx, sy))
                {
                    var g = FromDxfToGraphic(seg, layer);
                    if (g != null) items.Add(g);
                }
            }
        }
        return items;
    }

    private static IEnumerable<DxfElement> ApproximateArcOrCircleScaled(DxfElement e, double cx, double cy, double sx, double sy)
    {
        double startDeg = e.Kind == ElementKind.Circle ? 0.0 : e.StartDegrees;
        double sweepDeg = e.Kind == ElementKind.Circle ? 360.0 : e.SweepDegrees;
        int steps = Math.Clamp((int)Math.Ceiling(Math.Abs(sweepDeg) / 5.0), 8, 128);
        double prevX = 0, prevY = 0;
        for (int i = 0; i <= steps; i++)
        {
            double ang = (startDeg + sweepDeg * i / steps) * Math.PI / 180.0;
            double wx = e.X + e.Radius * Math.Cos(ang);
            double wy = e.Y + e.Radius * Math.Sin(ang);
            double nx = cx + (wx - cx) * sx;
            double ny = cy + (wy - cy) * sy;
            if (i > 0)
                yield return new DxfElement(ElementKind.Line, e.Layer, prevX, prevY, nx, ny);
            prevX = nx; prevY = ny;
        }
    }

    /// <summary>
    /// Groups elements into independent exterior CUT islands, keeping interior CUT holes
    /// and ENGRAVE markings attached to their enclosing exterior contour.
    /// </summary>
    public static List<List<DxfElement>> SplitDisconnectedIslands(IReadOnlyList<DxfElement> elements)
    {
        var cutElements = elements.Where(e => e.Layer == "CUT").ToList();
        if (cutElements.Count == 0)
            return new List<List<DxfElement>> { elements.ToList() };

        var otherElements = elements.Where(e => e.Layer != "CUT").ToList();
        const double connTol2 = 0.15 * 0.15;

        int n = cutElements.Count;
        int[] parent = new int[n];
        for (int i = 0; i < n; i++) parent[i] = i;
        int Find(int x) => parent[x] == x ? x : (parent[x] = Find(parent[x]));
        void Union(int a, int b)
        {
            int ra = Find(a), rb = Find(b);
            if (ra != rb) parent[rb] = ra;
        }

        static (bool HasEnds, double Ax, double Ay, double Bx, double By) Endpoints(DxfElement e)
        {
            if (e.Kind == ElementKind.Line) return (true, e.X, e.Y, e.X2, e.Y2);
            if (e.Kind == ElementKind.Arc)
            {
                double s = e.StartDegrees * Math.PI / 180.0;
                double t = (e.StartDegrees + e.SweepDegrees) * Math.PI / 180.0;
                return (true, e.X + e.Radius * Math.Cos(s), e.Y + e.Radius * Math.Sin(s),
                    e.X + e.Radius * Math.Cos(t), e.Y + e.Radius * Math.Sin(t));
            }
            return (false, 0, 0, 0, 0);
        }

        var eps = cutElements.Select(Endpoints).ToArray();
        for (int i = 0; i < n; i++)
        {
            if (!eps[i].HasEnds) continue;
            for (int j = i + 1; j < n; j++)
            {
                if (!eps[j].HasEnds) continue;
                static double D2(double x1, double y1, double x2, double y2) => (x1 - x2) * (x1 - x2) + (y1 - y2) * (y1 - y2);
                if (D2(eps[i].Ax, eps[i].Ay, eps[j].Ax, eps[j].Ay) <= connTol2 ||
                    D2(eps[i].Ax, eps[i].Ay, eps[j].Bx, eps[j].By) <= connTol2 ||
                    D2(eps[i].Bx, eps[i].By, eps[j].Ax, eps[j].Ay) <= connTol2 ||
                    D2(eps[i].Bx, eps[i].By, eps[j].Bx, eps[j].By) <= connTol2)
                {
                    Union(i, j);
                }
            }
        }

        var rawGroups = new Dictionary<int, List<DxfElement>>();
        for (int i = 0; i < n; i++)
        {
            int r = Find(i);
            if (!rawGroups.TryGetValue(r, out var g))
            {
                g = new List<DxfElement>();
                rawGroups[r] = g;
            }
            g.Add(cutElements[i]);
        }

        if (rawGroups.Count <= 1)
            return new List<List<DxfElement>> { elements.ToList() };

        var comps = rawGroups.Values.Select(elems =>
        {
            var bounds = GeometryBounds.Of(elems);
            var poly = TryBuildClosedPolygon(elems, out double area);
            var probe = GetComponentProbe(elems);
            return (Elements: elems, Bounds: bounds, Poly: poly, Area: area, Probe: probe);
        }).ToList();

        int m = comps.Count;
        var containers = new List<int>[m];
        for (int i = 0; i < m; i++) containers[i] = new List<int>();

        for (int i = 0; i < m; i++)
        {
            for (int j = 0; j < m; j++)
            {
                if (i == j || comps[j].Poly == null) continue;
                if (comps[j].Area <= comps[i].Area + 1e-3) continue;
                var bi = comps[i].Bounds;
                var bj = comps[j].Bounds;
                if (bi.MinX < bj.MinX - 0.1 || bi.MaxX > bj.MaxX + 0.1 ||
                    bi.MinY < bj.MinY - 0.1 || bi.MaxY > bj.MaxY + 0.1)
                    continue;
                if (PointInPolygon(comps[i].Probe.X, comps[i].Probe.Y, comps[j].Poly!))
                    containers[i].Add(j);
            }
        }

        var exteriorIndices = new List<int>();
        for (int i = 0; i < m; i++)
        {
            if (containers[i].Count % 2 == 0)
                exteriorIndices.Add(i);
        }
        if (exteriorIndices.Count <= 1)
            return new List<List<DxfElement>> { elements.ToList() };

        var islands = new Dictionary<int, List<DxfElement>>();
        foreach (int ei in exteriorIndices)
            islands[ei] = new List<DxfElement>(comps[ei].Elements);

        // Attach interior cutout holes to their immediate (smallest-area) enclosing exterior island
        for (int i = 0; i < m; i++)
        {
            if (containers[i].Count % 2 == 0) continue;
            int bestExt = containers[i]
                .Where(c => containers[c].Count % 2 == 0)
                .OrderBy(c => comps[c].Area)
                .FirstOrDefault(-1);
            if (bestExt < 0) bestExt = exteriorIndices[0];
            islands[bestExt].AddRange(comps[i].Elements);
        }

        // Assign non-CUT elements (ENGRAVE, etc.) to enclosing or nearest island
        foreach (var oe in otherElements)
        {
            var pt = GetElementMidpoint(oe);
            int target = -1;
            double bestArea = double.PositiveInfinity;
            foreach (int ei in exteriorIndices)
            {
                var comp = comps[ei];
                if (comp.Poly != null && comp.Area < bestArea && PointInPolygon(pt.X, pt.Y, comp.Poly))
                {
                    bestArea = comp.Area;
                    target = ei;
                }
            }
            if (target < 0)
            {
                double bestD2 = double.PositiveInfinity;
                foreach (int ei in exteriorIndices)
                {
                    var b = comps[ei].Bounds;
                    double cx = (b.MinX + b.MaxX) * 0.5, cy = (b.MinY + b.MaxY) * 0.5;
                    double d2 = (pt.X - cx) * (pt.X - cx) + (pt.Y - cy) * (pt.Y - cy);
                    if (d2 < bestD2) { bestD2 = d2; target = ei; }
                }
            }
            islands[target].Add(oe);
        }

        return exteriorIndices
            .OrderBy(ei => comps[ei].Bounds.MinX)
            .ThenBy(ei => comps[ei].Bounds.MinY)
            .Select(ei => islands[ei])
            .ToList();
    }

    /// <summary>
    /// Splits a closed part's elements along a cutting segment (ax, ay)-(bx, by), adding closing
    /// CUT wall segments to both sides and separating disconnected islands into independent parts.
    /// </summary>
    public static List<List<DxfElement>> SplitElementsByLine(
        IReadOnlyList<DxfElement> localElements,
        double ax,
        double ay,
        double bx,
        double by)
    {
        double dx = bx - ax, dy = by - ay;
        double segLen = Math.Sqrt(dx * dx + dy * dy);
        if (segLen <= 1e-4)
            return new List<List<DxfElement>>();

        double ux = dx / segLen, uy = dy / segLen;
        double nx = -uy, ny = ux;
        double Side(double px, double py) => (px - ax) * nx + (py - ay) * ny;

        var leftElems = new List<DxfElement>();
        var rightElems = new List<DxfElement>();
        var cutParams = new List<double>();
        var cutPolys = BuildClosedCutPolygons(localElements);

        var lineEdge = new SceneEdge(new SceneTarget(true, Guid.Empty, -1, -1), ElementKind.Line, "CUT", ax, ay, bx, by);

        foreach (var e in localElements)
        {
            if (e.Kind == ElementKind.Line)
            {
                double s1 = Side(e.X, e.Y), s2 = Side(e.X2, e.Y2);
                if (Math.Abs(s1) <= 1e-4 && Math.Abs(s2) <= 1e-4)
                {
                    if (e.Layer != "CUT") leftElems.Add(e);
                    continue;
                }

                if (IntersectLines(e.X, e.Y, e.X2, e.Y2, ax, ay, bx, by, out double te, out double tl) &&
                    tl is >= -1e-4 and <= 1.0 + 1e-4)
                {
                    if (e.Layer == "CUT" && te is >= -1e-5 and <= 1.0 + 1e-5)
                        cutParams.Add(Math.Clamp(tl, 0.0, 1.0));

                    if (te > 1e-5 && te < 1.0 - 1e-5)
                    {
                        double ix = e.X + (e.X2 - e.X) * te;
                        double iy = e.Y + (e.Y2 - e.Y) * te;
                        var partA = e with { X2 = ix, Y2 = iy };
                        var partB = e with { X = ix, Y = iy };
                        var mA = GetElementMidpoint(partA);
                        var mB = GetElementMidpoint(partB);
                        (Side(mA.X, mA.Y) >= 0 ? leftElems : rightElems).Add(partA);
                        (Side(mB.X, mB.Y) >= 0 ? leftElems : rightElems).Add(partB);
                        continue;
                    }
                }

                var mid = GetElementMidpoint(e);
                (Side(mid.X, mid.Y) >= 0 ? leftElems : rightElems).Add(e);
            }
            else if (e.Kind == ElementKind.Circle)
            {
                var pts = IntersectInfiniteLineCircle(ax, ay, bx, by, e.X, e.Y, e.Radius)
                    .Where(pt =>
                    {
                        double tl = ((pt.X - ax) * dx + (pt.Y - ay) * dy) / (segLen * segLen);
                        return tl is >= -1e-4 and <= 1.0 + 1e-4;
                    })
                    .ToList();

                if (e.Layer == "CUT")
                {
                    foreach (var pt in pts)
                        cutParams.Add(Math.Clamp(((pt.X - ax) * dx + (pt.Y - ay) * dy) / (segLen * segLen), 0.0, 1.0));
                }

                var angs = DeduplicateAnglesDeg(
                    pts.Select(pt => NormalizeDeg(Math.Atan2(pt.Y - e.Y, pt.X - e.X) * 180.0 / Math.PI)).ToList(),
                    0.05 / Math.Max(1.0, e.Radius));
                if (angs.Count >= 2)
                {
                    for (int i = 0; i < angs.Count; i++)
                    {
                        double a0 = angs[i], a1 = angs[(i + 1) % angs.Count];
                        double sw = NormalizeDeg(a1 - a0);
                        if (sw < 0.05) continue;
                        var arc = new DxfElement(ElementKind.Arc, e.Layer, e.X, e.Y, Radius: e.Radius, StartDegrees: a0, SweepDegrees: sw);
                        var mid = GetElementMidpoint(arc);
                        (Side(mid.X, mid.Y) >= 0 ? leftElems : rightElems).Add(arc);
                    }
                }
                else
                {
                    (Side(e.X, e.Y) >= 0 ? leftElems : rightElems).Add(e);
                }
            }
            else if (e.Kind == ElementKind.Arc)
            {
                var pts = IntersectSegmentWithEdge(ax, ay, bx, by,
                    new SceneEdge(new SceneTarget(false, Guid.Empty, 0, 0), ElementKind.Arc, e.Layer, e.X, e.Y, Radius: e.Radius, StartDegrees: e.StartDegrees, SweepDegrees: e.SweepDegrees));
                var us = new List<double>();
                foreach (var pt in pts)
                {
                    if (e.Layer == "CUT")
                        cutParams.Add(Math.Clamp(((pt.X - ax) * dx + (pt.Y - ay) * dy) / (segLen * segLen), 0.0, 1.0));
                    double ang = NormalizeDeg(Math.Atan2(pt.Y - e.Y, pt.X - e.X) * 180.0 / Math.PI);
                    double u = ArcParamForAngle(e.StartDegrees, e.SweepDegrees, ang);
                    if (u > 1e-4 && u < 1.0 - 1e-4) us.Add(u);
                }
                var sortedU = DeduplicateSorted(us, 1e-3);
                if (sortedU.Count > 0)
                {
                    var stops = new List<double> { 0.0 };
                    stops.AddRange(sortedU);
                    stops.Add(1.0);
                    for (int i = 0; i < stops.Count - 1; i++)
                    {
                        double ua = stops[i], ub = stops[i + 1];
                        if (ub - ua < 1e-4) continue;
                        var sub = new DxfElement(ElementKind.Arc, e.Layer, e.X, e.Y, Radius: e.Radius,
                            StartDegrees: NormalizeDeg(e.StartDegrees + ua * e.SweepDegrees),
                            SweepDegrees: (ub - ua) * e.SweepDegrees);
                        var mid = GetElementMidpoint(sub);
                        (Side(mid.X, mid.Y) >= 0 ? leftElems : rightElems).Add(sub);
                    }
                }
                else
                {
                    var mid = GetElementMidpoint(e);
                    (Side(mid.X, mid.Y) >= 0 ? leftElems : rightElems).Add(e);
                }
            }
        }

        var sortedCutT = DeduplicateSorted(cutParams, 1e-4 / Math.Max(1.0, segLen));
        if (sortedCutT.Count < 2)
            return new List<List<DxfElement>>();

        int wallsAdded = 0;
        for (int i = 0; i < sortedCutT.Count - 1; i++)
        {
            double t0 = sortedCutT[i], t1 = sortedCutT[i + 1];
            if ((t1 - t0) * segLen < 0.05) continue;
            double tm = (t0 + t1) * 0.5;
            double mx = ax + dx * tm, my = ay + dy * tm;
            int insideCount = cutPolys.Count(poly => PointInPolygon(mx, my, poly));
            if (insideCount % 2 == 1)
            {
                var wall = new DxfElement(ElementKind.Line, "CUT", ax + dx * t0, ay + dy * t0, ax + dx * t1, ay + dy * t1);
                leftElems.Add(wall);
                rightElems.Add(wall);
                wallsAdded++;
            }
        }

        if (wallsAdded == 0 || !leftElems.Any(e => e.Layer == "CUT") || !rightElems.Any(e => e.Layer == "CUT"))
            return new List<List<DxfElement>>();

        var result = new List<List<DxfElement>>();
        result.AddRange(SplitDisconnectedIslands(leftElems));
        result.AddRange(SplitDisconnectedIslands(rightElems));
        return result.Where(g => g.Any(e => e.Layer == "CUT")).ToList();
    }

    private static List<List<(double X, double Y)>> BuildClosedCutPolygons(IReadOnlyList<DxfElement> elements)
    {
        var cutOnly = elements.Where(e => e.Layer == "CUT").ToList();
        var polys = new List<List<(double X, double Y)>>();
        foreach (var circle in cutOnly.Where(e => e.Kind == ElementKind.Circle))
        {
            var p = TryBuildClosedPolygon(new[] { circle }, out _);
            if (p != null) polys.Add(p);
        }

        var segs = cutOnly.Where(e => e.Kind != ElementKind.Circle).ToList();
        if (segs.Count > 0)
        {
            var used = new bool[segs.Count];
            for (int i = 0; i < segs.Count; i++)
            {
                if (used[i]) continue;
                var loop = ChainClosedLoop(segs, used, i);
                if (loop != null) polys.Add(loop);
            }
        }
        return polys;
    }

    private static List<(double X, double Y)>? TryBuildClosedPolygon(IReadOnlyList<DxfElement> elems, out double absArea)
    {
        absArea = 0;
        if (elems.Count == 1 && elems[0].Kind == ElementKind.Circle)
        {
            var c = elems[0];
            if (c.Radius <= 1e-4) return null;
            var poly = new List<(double X, double Y)>(24);
            for (int i = 0; i < 24; i++)
            {
                double a = 2.0 * Math.PI * i / 24.0;
                poly.Add((c.X + c.Radius * Math.Cos(a), c.Y + c.Radius * Math.Sin(a)));
            }
            absArea = Math.PI * c.Radius * c.Radius;
            return poly;
        }

        var used = new bool[elems.Count];
        var polyChain = ChainClosedLoop(elems, used, 0);
        if (polyChain == null || polyChain.Count < 3) return null;

        double area2 = 0;
        for (int i = 0; i < polyChain.Count; i++)
        {
            var p1 = polyChain[i];
            var p2 = polyChain[(i + 1) % polyChain.Count];
            area2 += p1.X * p2.Y - p2.X * p1.Y;
        }
        absArea = Math.Abs(area2) * 0.5;
        return polyChain;
    }

    private static List<(double X, double Y)>? ChainClosedLoop(IReadOnlyList<DxfElement> elems, bool[] used, int startIdx)
    {
        static (double X, double Y) StartPt(DxfElement e) => e.Kind == ElementKind.Line
            ? (e.X, e.Y)
            : (e.X + e.Radius * Math.Cos(e.StartDegrees * Math.PI / 180.0), e.Y + e.Radius * Math.Sin(e.StartDegrees * Math.PI / 180.0));
        static (double X, double Y) EndPt(DxfElement e) => e.Kind == ElementKind.Line
            ? (e.X2, e.Y2)
            : (e.X + e.Radius * Math.Cos((e.StartDegrees + e.SweepDegrees) * Math.PI / 180.0), e.Y + e.Radius * Math.Sin((e.StartDegrees + e.SweepDegrees) * Math.PI / 180.0));
        static void AppendPoints(List<(double X, double Y)> pts, DxfElement e, bool rev)
        {
            if (e.Kind == ElementKind.Line)
            {
                pts.Add(rev ? (e.X, e.Y) : (e.X2, e.Y2));
                return;
            }
            double s = e.StartDegrees, sw = e.SweepDegrees;
            int steps = Math.Clamp((int)Math.Ceiling(Math.Abs(sw) / 8.0), 2, 48);
            for (int k = 1; k <= steps; k++)
            {
                double u = rev ? (1.0 - (double)k / steps) : ((double)k / steps);
                double a = (s + sw * u) * Math.PI / 180.0;
                pts.Add((e.X + e.Radius * Math.Cos(a), e.Y + e.Radius * Math.Sin(a)));
            }
        }

        if (elems[startIdx].Kind == ElementKind.Circle) return null;
        used[startIdx] = true;
        var pts = new List<(double X, double Y)>();
        var firstS = StartPt(elems[startIdx]);
        var cur = EndPt(elems[startIdx]);
        pts.Add(firstS);
        AppendPoints(pts, elems[startIdx], rev: false);

        const double tol2 = 0.15 * 0.15;
        static double D2((double X, double Y) a, (double X, double Y) b) => (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y);

        while (D2(cur, firstS) > tol2)
        {
            int next = -1;
            bool rev = false;
            double bestD2 = tol2;
            for (int j = 0; j < elems.Count; j++)
            {
                if (used[j] || elems[j].Kind == ElementKind.Circle) continue;
                var js = StartPt(elems[j]);
                var je = EndPt(elems[j]);
                double ds = D2(cur, js);
                if (ds < bestD2) { bestD2 = ds; next = j; rev = false; }
                double de = D2(cur, je);
                if (de < bestD2) { bestD2 = de; next = j; rev = true; }
            }
            if (next < 0) return null;
            used[next] = true;
            AppendPoints(pts, elems[next], rev);
            cur = rev ? StartPt(elems[next]) : EndPt(elems[next]);
        }

        return pts;
    }

    private static (double X, double Y) GetComponentProbe(IReadOnlyList<DxfElement> elems)
    {
        var first = elems[0];
        if (first.Kind == ElementKind.Circle)
            return (first.X, first.Y);
        return GetElementMidpoint(first);
    }

    private static (double X, double Y) GetElementMidpoint(DxfElement e)
    {
        if (e.Kind == ElementKind.Line) return ((e.X + e.X2) * 0.5, (e.Y + e.Y2) * 0.5);
        if (e.Kind == ElementKind.Circle) return (e.X, e.Y);
        double midRad = (e.StartDegrees + e.SweepDegrees * 0.5) * Math.PI / 180.0;
        return (e.X + e.Radius * Math.Cos(midRad), e.Y + e.Radius * Math.Sin(midRad));
    }

    private static bool PointInPolygon(double x, double y, IReadOnlyList<(double X, double Y)> poly)
    {
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var pi = poly[i];
            var pj = poly[j];
            if (((pi.Y > y) != (pj.Y > y)) &&
                (x < (pj.X - pi.X) * (y - pi.Y) / ((pj.Y - pi.Y) == 0 ? 1e-12 : (pj.Y - pi.Y)) + pi.X))
            {
                inside = !inside;
            }
        }
        return inside;
    }
}

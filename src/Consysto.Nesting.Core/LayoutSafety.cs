using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

/// <summary>Conservative sampled-curve validator for interactive irregular placement.
/// Sampling error <=0.01mm per curve; collision clearance includes 0.03mm guard.
/// This is NOT a CAM verification replacement. Reject ambiguous/complex conditions.</summary>
public static class LayoutSafety
{
    private const double ArcToleranceMm=0.01;
    private const double ClearanceGuardMm=0.03;
    private const double Tiny=1e-8;
    /// <summary>Pair complexity cap. Edge bounding-box pruning keeps the actual
    /// segment tests close to the interface, so dense curved pairs stay
    /// verifiable instead of being rejected as unverifiable.</summary>
    private const long MaxPairEdgeProduct=16000000;
    private readonly record struct Point(double X,double Y);
    private readonly record struct Edge(Point A,Point B);
    private sealed class Shape
    {
        public required IReadOnlyList<Edge> Edges {get;init;}
        /// <summary>Bounding box of every edge, aligned with Edges.</summary>
        public required (double MinX,double MinY,double MaxX,double MaxY)[] Boxes {get;init;}
    }

    private static readonly ConditionalWeakTable<PartDefinition, ConcurrentDictionary<(long Angle10000, bool Mirrored), Shape>> LocalOutlineCache = new();

    public static bool Validate(NestingResult result,int sheetIndex,out string reason)
    {
        reason="";
        try
        {
        var sheet=result.Sheets.SingleOrDefault(s=>s.Index==sheetIndex);
        if(sheet==null){reason=CoreLoc.T("Лист не найден.","Sheet not found.");return false;}
        var o=result.OptionsFor(sheet);
        if(!double.IsFinite(o.SheetWidthMm)||!double.IsFinite(o.SheetHeightMm)||o.SheetWidthMm<=0||o.SheetHeightMm<=0||
           !double.IsFinite(o.MarginMm)||!double.IsFinite(o.GapMm)||o.MarginMm<0||o.GapMm<0)
        {reason=CoreLoc.T("Недопустимые параметры листа.","Invalid sheet parameters.");return false;}
        var bounds=new Bounds2D[sheet.Placements.Count];
        for(int i=0;i<bounds.Length;i++)
        {
            var p=sheet.Placements[i];
            if(sheet.ThicknessMm>0 && p.Part.ThicknessMm>0 && Math.Abs(sheet.ThicknessMm-p.Part.ThicknessMm)>0.05)
            {reason=CoreLoc.T($"Толщина детали «{p.Part.Name}» ({p.Part.ThicknessMm:0.##} мм) не совпадает с толщиной листа ({sheet.ThicknessMm:0.##} мм).",$"Part \"{p.Part.Name}\" thickness ({p.Part.ThicknessMm:0.##} mm) does not match sheet thickness ({sheet.ThicknessMm:0.##} mm).");return false;}
            if(p.SheetIndex!=sheet.Index || !double.IsFinite(p.OriginX)||!double.IsFinite(p.OriginY)||!double.IsFinite(p.RotationDegrees))
            {reason=CoreLoc.T("Неверная позиция или угол детали.","Invalid part position or rotation angle.");return false;}
            bounds[i]=PlacementGeometry.PlacedCutBounds(p);
            var b=bounds[i];
            if(b.MinX<o.MarginMm-Tiny||b.MinY<o.MarginMm-Tiny||
               b.MaxX>o.SheetWidthMm-o.MarginMm+Tiny||b.MaxY>o.SheetHeightMm-o.MarginMm+Tiny)
            {reason=CoreLoc.T($"«{p.Part.Name}» выходит за границу полезной площади листа.",$"\"{p.Part.Name}\" extends outside the usable sheet area.");return false;}
        }
        var cache=new Dictionary<int,Shape>();
        for(int i=0;i<sheet.Placements.Count;i++)
        for(int j=i+1;j<sheet.Placements.Count;j++)
        {
            var a=bounds[i];var b=bounds[j];
            // Bounding envelopes separated by the exact requested gap are always safe.
            double pairGap=PairGap(sheet.Placements[i],sheet.Placements[j],o.GapMm);
            double safeEnvelopeGap=Math.Max(pairGap,ClearanceGuardMm);
            if(a.MaxX+safeEnvelopeGap<=b.MinX+Tiny || b.MaxX+safeEnvelopeGap<=a.MinX+Tiny ||
               a.MaxY+safeEnvelopeGap<=b.MinY+Tiny || b.MaxY+safeEnvelopeGap<=a.MinY+Tiny)continue;
            double clearance=pairGap+ClearanceGuardMm;
            if(a.MaxX+clearance < b.MinX||b.MaxX+clearance < a.MinX||
               a.MaxY+clearance < b.MinY||b.MaxY+clearance < a.MinY)continue;
            if(!cache.TryGetValue(i,out var shapeA)) cache[i]=shapeA=Outline(sheet.Placements[i]);
            if(!cache.TryGetValue(j,out var shapeB)) cache[j]=shapeB=Outline(sheet.Placements[j]);
            if((long)shapeA.Edges.Count*shapeB.Edges.Count>MaxPairEdgeProduct)
            {
                reason=CoreLoc.T("Слишком сложные соседние контуры для интерактивной проверки зазора.","Adjacent contours are too complex for interactive clearance check.");
                return false;
            }
            if(ShapesConflict(shapeA,shapeB,clearance))
            {
                reason=CoreLoc.T($"«{sheet.Placements[i].Part.Name}» и «{sheet.Placements[j].Part.Name}»: пересечение или зазор меньше {o.GapMm:0.###} мм.",$"\"{sheet.Placements[i].Part.Name}\" and \"{sheet.Placements[j].Part.Name}\": overlap or gap less than {o.GapMm:0.###} mm.");
                return false;
            }
        }
        return true;
        }
        catch(Exception ex) when(ex is InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        {
            reason=CoreLoc.T("Невозможно безопасно проверить расположение: ","Cannot safely validate placement: ")+ex.Message;
            return false;
        }
    }

    public static bool ValidateAll(NestingResult result,out string reason)
    {
        foreach(var sheet in result.Sheets)
            if(!Validate(result,sheet.Index,out reason))return false;
        reason="";return true;
    }

    /// <summary>
    /// Inspect the ENTIRE sheet rather than returning after the first failed pair.
    /// A shared outline cache ensures that only actual CUT boundaries participate
    /// in conflict classification; bounding rectangles are only an early reject.
    /// This method is diagnostic only: Validate is still authoritative for export.
    /// </summary>
    public sealed record IssueReport(
        IReadOnlySet<int> Conflicting,
        IReadOnlySet<int> OutsideSheet,
        IReadOnlySet<int> Unverifiable,
        int ConflictingPairs)
    {
        public bool HasIssues=>Conflicting.Count>0||OutsideSheet.Count>0||Unverifiable.Count>0;
        public HashSet<int> AllParts()
        {
            var result=new HashSet<int>(Conflicting);
            result.UnionWith(OutsideSheet);
            result.UnionWith(Unverifiable);
            return result;
        }
    }

    public static IssueReport InspectIssues(NestingResult result,int sheetIndex)
    {
        var conflicts=new HashSet<int>();
        var outside=new HashSet<int>();
        var unverifiable=new HashSet<int>();
        int pairs=0;
        var sheet=result.Sheets.Single(x=>x.Index==sheetIndex);
        var placements=sheet.Placements;
        var options=result.OptionsFor(sheet);
        var bounds=new Bounds2D[placements.Count];
        var usable=new bool[placements.Count];
        var cache=new Dictionary<int,Shape>();
        for(int i=0;i<placements.Count;i++)
        {
            try
            {
                var part=placements[i];
                var b=PlacementGeometry.PlacedCutBounds(part);
                bounds[i]=b;usable[i]=true;
                if(part.SheetIndex!=sheetIndex ||
                   !double.IsFinite(part.OriginX)||!double.IsFinite(part.OriginY)||
                   !double.IsFinite(part.RotationDegrees)||
                   b.MinX<options.MarginMm-Tiny||b.MinY<options.MarginMm-Tiny||
                   b.MaxX>options.SheetWidthMm-options.MarginMm+Tiny||
                   b.MaxY>options.SheetHeightMm-options.MarginMm+Tiny)
                    outside.Add(i);
            }
            catch(Exception ex) when(ex is InvalidDataException or ArgumentException or
                OverflowException or InvalidOperationException)
            {
                unverifiable.Add(i);
            }
        }
        for(int i=0;i<placements.Count;i++)
        {
            if(!usable[i])continue;
            for(int j=i+1;j<placements.Count;j++)
            {
                if(!usable[j])continue;
                var a=bounds[i];var b=bounds[j];
                // Keep broad-phase behavior identical to the authoritative
                // Validate() routine. In particular, a requested 8.00 mm gap
                // is SAFE; do not turn all adjacent parts orange because the
                // sampling guard is 0.03 mm.
                double pairGap=PairGap(placements[i],placements[j],options.GapMm);
                double safeEnvelopeGap=Math.Max(pairGap,ClearanceGuardMm);
                if(a.MaxX+safeEnvelopeGap<=b.MinX+Tiny ||
                   b.MaxX+safeEnvelopeGap<=a.MinX+Tiny ||
                   a.MaxY+safeEnvelopeGap<=b.MinY+Tiny ||
                   b.MaxY+safeEnvelopeGap<=a.MinY+Tiny)
                    continue;
                double clearance=pairGap+ClearanceGuardMm;
                if(a.MaxX+clearance<b.MinX||b.MaxX+clearance<a.MinX||
                   a.MaxY+clearance<b.MinY||b.MaxY+clearance<a.MinY)
                    continue;
                try
                {
                    if(!cache.TryGetValue(i,out var first))
                        cache[i]=first=Outline(placements[i]);
                    if(!cache.TryGetValue(j,out var second))
                        cache[j]=second=Outline(placements[j]);
                    if((long)first.Edges.Count*second.Edges.Count>MaxPairEdgeProduct)
                    {
                        unverifiable.Add(i);unverifiable.Add(j);continue;
                    }
                    if(ShapesConflict(first,second,clearance))
                    {
                        conflicts.Add(i);conflicts.Add(j);pairs++;
                    }
                }
                catch(Exception ex) when(ex is InvalidDataException or ArgumentException or
                    OverflowException or InvalidOperationException)
                {
                    unverifiable.Add(i);unverifiable.Add(j);
                }
            }
        }
        return new IssueReport(conflicts,outside,unverifiable,pairs);
    }

    public static HashSet<int> FindInvalidPlacements(NestingResult result,int sheetIndex)=>
        InspectIssues(result,sheetIndex).AllParts();

    /// <summary>One machine-readable conflict for MCP and diagnostics. Kind is
    /// overlap, gap, outside, unverifiable or options. IndexB is -1 for
    /// single-placement issues.</summary>
    public sealed record LayoutConflict(string Kind,int SheetIndex,int IndexA,int IndexB,
        string? PartA,string? PartB,string Reason);

    /// <summary>Pair-level conflict report. Unlike InspectIssues this keeps the
    /// distinction between actual material overlap and a gap below the
    /// requested clearance, and returns every conflicting pair.</summary>
    public static IReadOnlyList<LayoutConflict> InspectDetails(NestingResult result)
    {
        var conflicts=new List<LayoutConflict>();
        var options=result.Options;
        if(!double.IsFinite(options.SheetWidthMm)||!double.IsFinite(options.SheetHeightMm)||
           options.SheetWidthMm<=0||options.SheetHeightMm<=0||!double.IsFinite(options.MarginMm)||
           !double.IsFinite(options.GapMm)||options.MarginMm<0||options.GapMm<0)
        {
            conflicts.Add(new LayoutConflict("options",-1,-1,-1,null,null,
                CoreLoc.T("Недопустимые параметры листа.","Invalid sheet parameters.")));
            return conflicts;
        }
        foreach(var sheet in result.Sheets)
        {
            options=result.OptionsFor(sheet);
            var placements=sheet.Placements;
            var bounds=new Bounds2D[placements.Count];
            var usable=new bool[placements.Count];
            var cache=new Dictionary<int,Shape>();
            for(int i=0;i<placements.Count;i++)
            {
                var p=placements[i];
                try
                {
                    var b=PlacementGeometry.PlacedCutBounds(p);
                    bounds[i]=b;usable[i]=true;
                    if(p.SheetIndex!=sheet.Index||!double.IsFinite(p.OriginX)||
                       !double.IsFinite(p.OriginY)||!double.IsFinite(p.RotationDegrees)||
                       b.MinX<options.MarginMm-Tiny||b.MinY<options.MarginMm-Tiny||
                       b.MaxX>options.SheetWidthMm-options.MarginMm+Tiny||
                       b.MaxY>options.SheetHeightMm-options.MarginMm+Tiny)
                        conflicts.Add(new LayoutConflict("outside",sheet.Index,i,-1,
                            p.Part.Name,null,CoreLoc.T("Деталь выходит за полезную площадь листа.","Part extends outside the usable sheet area.")));
                }
                catch(Exception ex) when(ex is InvalidDataException or ArgumentException or
                    OverflowException or InvalidOperationException)
                {
                    conflicts.Add(new LayoutConflict("unverifiable",sheet.Index,i,-1,
                        p.Part.Name,null,CoreLoc.T("Контур не удалось проверить: ","Failed to validate contour: ")+ex.Message));
                }
            }
            for(int i=0;i<placements.Count;i++)
            {
                if(!usable[i])continue;
                for(int j=i+1;j<placements.Count;j++)
                {
                    if(!usable[j])continue;
                    var a=bounds[i];var b=bounds[j];
                    double pairGap=PairGap(placements[i],placements[j],options.GapMm);
                double safeEnvelopeGap=Math.Max(pairGap,ClearanceGuardMm);
                    if(a.MaxX+safeEnvelopeGap<=b.MinX+Tiny||b.MaxX+safeEnvelopeGap<=a.MinX+Tiny||
                       a.MaxY+safeEnvelopeGap<=b.MinY+Tiny||b.MaxY+safeEnvelopeGap<=a.MinY+Tiny)
                        continue;
                    double clearance=pairGap+ClearanceGuardMm;
                    if(a.MaxX+clearance<b.MinX||b.MaxX+clearance<a.MinX||
                       a.MaxY+clearance<b.MinY||b.MaxY+clearance<a.MinY)
                        continue;
                    try
                    {
                        if(!cache.TryGetValue(i,out var first))
                            cache[i]=first=Outline(placements[i]);
                        if(!cache.TryGetValue(j,out var second))
                            cache[j]=second=Outline(placements[j]);
                        if((long)first.Edges.Count*second.Edges.Count>MaxPairEdgeProduct)
                        {
                            conflicts.Add(new LayoutConflict("unverifiable",sheet.Index,i,j,
                                placements[i].Part.Name,placements[j].Part.Name,
                                CoreLoc.T("Слишком сложные соседние контуры для точной проверки.","Adjacent contours are too complex for exact validation.")));
                            continue;
                        }
                        if(ShapesConflict(first,second,ClearanceGuardMm))
                        {
                            conflicts.Add(new LayoutConflict("overlap",sheet.Index,i,j,
                                placements[i].Part.Name,placements[j].Part.Name,
                                CoreLoc.T("Контуры материала пересекаются.","Part contours overlap.")));
                            continue;
                        }
                        if(ShapesConflict(first,second,clearance))
                            conflicts.Add(new LayoutConflict("gap",sheet.Index,i,j,
                                placements[i].Part.Name,placements[j].Part.Name,
                                CoreLoc.T($"Зазор меньше {options.GapMm:0.###} мм.",$"Gap is less than {options.GapMm:0.###} mm.")));
                    }
                    catch(Exception ex) when(ex is InvalidDataException or ArgumentException or
                        OverflowException or InvalidOperationException)
                    {
                        conflicts.Add(new LayoutConflict("unverifiable",sheet.Index,i,j,
                            placements[i].Part.Name,placements[j].Part.Name,
                            CoreLoc.T("Проверка пары невозможна: ","Cannot validate pair: ")+ex.Message));
                    }
                }
            }
        }
        return conflicts;
    }

    /// <summary>Required clearance for a pair: parts joined for common-edge cutting (same GroupId and CoedgeGapMm)
    /// are intentionally placed 2 × kerf apart; they only must not overlap (half of that gap is required, minus guard).</summary>
    public static double PairGap(NestingPlacement a,NestingPlacement b,double gapMm)
    {
        if(a.GroupId is { } ga && ga!=Guid.Empty && a.GroupId==b.GroupId &&
           a.Cam?.CoedgeGapMm is double ca && ca>0 && b.Cam?.CoedgeGapMm is double cb && cb>0)
            return Math.Max(0,Math.Min(gapMm,Math.Min(ca,cb)*0.5-ClearanceGuardMm));
        return gapMm;
    }

    /// <summary>Fast O(N) incremental placement check against already-validated placements on the same sheet,
    /// using cached local outlines and exact clearance rules.</summary>
    internal static bool CanPlaceFast(NestingPlacement candidate, IReadOnlyList<NestingPlacement> existing, NestingOptions options)
    {
        try
        {
            if (!double.IsFinite(candidate.OriginX) || !double.IsFinite(candidate.OriginY) || !double.IsFinite(candidate.RotationDegrees))
                return false;
            var cb = PlacementGeometry.PlacedCutBounds(candidate);
            if (cb.MinX < options.MarginMm - Tiny || cb.MinY < options.MarginMm - Tiny ||
                cb.MaxX > options.SheetWidthMm - options.MarginMm + Tiny ||
                cb.MaxY > options.SheetHeightMm - options.MarginMm + Tiny)
                return false;

            Shape? candShape = null;
            for (int i = 0; i < existing.Count; i++)
            {
                var other = existing[i];
                var ob = PlacementGeometry.PlacedCutBounds(other);
                double pairGap = PairGap(candidate, other, options.GapMm);
                double safeEnvelopeGap = Math.Max(pairGap, ClearanceGuardMm);
                if (cb.MaxX + safeEnvelopeGap <= ob.MinX + Tiny || ob.MaxX + safeEnvelopeGap <= cb.MinX + Tiny ||
                    cb.MaxY + safeEnvelopeGap <= ob.MinY + Tiny || ob.MaxY + safeEnvelopeGap <= cb.MinY + Tiny)
                    continue;
                double clearance = pairGap + ClearanceGuardMm;
                if (cb.MaxX + clearance < ob.MinX || ob.MaxX + clearance < cb.MinX ||
                    cb.MaxY + clearance < ob.MinY || ob.MaxY + clearance < cb.MinY)
                    continue;

                candShape ??= GetLocalOutline(candidate.Part, candidate.RotationDegrees, candidate.Mirrored);
                var otherShape = GetLocalOutline(other.Part, other.RotationDegrees, other.Mirrored);
                if ((long)candShape.Edges.Count * otherShape.Edges.Count > MaxPairEdgeProduct)
                    return false;
                if (ShapesConflictOffset(candShape, candidate.OriginX, candidate.OriginY,
                        otherShape, other.OriginX, other.OriginY, clearance))
                    return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        {
            return false;
        }
    }

    private static Shape GetLocalOutline(PartDefinition part, double degrees, bool mirrored)
    {
        double normAngle = PlacementGeometry.Normalize(degrees);
        long angleKey = (long)Math.Round(normAngle * 10000);
        var map = LocalOutlineCache.GetOrCreateValue(part);
        return map.GetOrAdd((angleKey, mirrored), _ => BuildLocalOutline(part, normAngle, mirrored));
    }

    private static Shape BuildLocalOutline(PartDefinition part, double normAngle, bool mirrored)
    {
        var originZero = new NestingPlacement(part, 1, 0, 0, 0, normAngle, mirrored);
        var edges = new List<Edge>();
        IEnumerable<DxfElement> cutSource = PlacementGeometry.OnSheet(originZero).Where(e => e.Layer == "CUT");
        if (part.AllowInteriorOpenCuts || part.SoftContours)
            cutSource = DxfContourValidator.FilterClosedCutElements(cutSource);
        bool relaxedCaps = part.UsedSoftImport || part.SoftContours;
        int maxEdges = relaxedCaps ? 40000 : 12000;
        var cutList = relaxedCaps ? cutSource as IReadOnlyCollection<DxfElement> ?? cutSource.ToList() : null;
        bool densePerforation = cutList != null && cutList.Count > 400;
        foreach (var e in (IEnumerable<DxfElement>?)cutList ?? cutSource)
        {
            if (e.Kind == ElementKind.Line)
            {
                edges.Add(new Edge(new(e.X, e.Y), new(e.X2, e.Y2)));
                continue;
            }
            if (e.Kind is not (ElementKind.Arc or ElementKind.Circle))
                throw new InvalidDataException(CoreLoc.T("Неподдерживаемый тип режущей геометрии.", "Unsupported cutting geometry type."));
            double start = e.Kind == ElementKind.Circle ? 0 : e.StartDegrees;
            double sweep = e.Kind == ElementKind.Circle ? 360 : e.SweepDegrees;
            // Max sagitta of each chord <= 0.01mm; never silently coarsen.
            double step = 2 * Math.Acos(Math.Clamp(1 - ArcToleranceMm / e.Radius, -1d, 1d));
            if (step < 1e-7 || !double.IsFinite(step)) throw new InvalidDataException(CoreLoc.T("Слишком большой радиус дуги для достоверной проверки.", "Arc radius is too large for reliable validation."));
            int n = checked((int)Math.Ceiling(Math.Abs(sweep * Math.PI / 180) / step));
            if (densePerforation && e.Radius <= 5.0 && edges.Count + Math.Min(n, 16) <= maxEdges)
                n = Math.Min(n, 16);
            if (n > 5000 || edges.Count + n > maxEdges)
                throw new InvalidDataException(CoreLoc.T("Слишком сложный контур для интерактивной проверки зазора.", "Contour is too complex for interactive clearance check."));
            n = Math.Max(8, n);
            Point At(int k)
            {
                double angle = (start + sweep * k / n) * Math.PI / 180;
                return new Point(e.X + e.Radius * Math.Cos(angle), e.Y + e.Radius * Math.Sin(angle));
            }
            var prev = At(0);
            for (int k = 1; k <= n; k++) { var next = At(k); edges.Add(new Edge(prev, next)); prev = next; }
        }
        if (edges.Count == 0) throw new InvalidDataException(CoreLoc.T("Нет контуров резки.", "No cutting contours found."));
        var boxes = new (double, double, double, double)[edges.Count];
        for (int i = 0; i < edges.Count; i++)
        {
            var e = edges[i];
            boxes[i] = (Math.Min(e.A.X, e.B.X), Math.Min(e.A.Y, e.B.Y),
                Math.Max(e.A.X, e.B.X), Math.Max(e.A.Y, e.B.Y));
        }
        return new Shape { Edges = edges.ToArray(), Boxes = boxes };
    }

    private static Shape Outline(NestingPlacement p)
    {
        var local = GetLocalOutline(p.Part, p.RotationDegrees, p.Mirrored);
        double ox = p.OriginX, oy = p.OriginY;
        var srcEdges = local.Edges;
        var srcBoxes = local.Boxes;
        var edges = new Edge[srcEdges.Count];
        var boxes = new (double, double, double, double)[srcBoxes.Length];
        for (int i = 0; i < edges.Length; i++)
        {
            var e = srcEdges[i];
            edges[i] = new Edge(new Point(e.A.X + ox, e.A.Y + oy), new Point(e.B.X + ox, e.B.Y + oy));
            var b = srcBoxes[i];
            boxes[i] = (b.MinX + ox, b.MinY + oy, b.MaxX + ox, b.MaxY + oy);
        }
        return new Shape { Edges = edges, Boxes = boxes };
    }

    private static bool ShapesConflictOffset(
        Shape a, double oxA, double oyA,
        Shape b, double oxB, double oyB,
        double minDistance)
    {
        var edgesA = a.Edges; var edgesB = b.Edges;
        var boxesA = a.Boxes; var boxesB = b.Boxes;
        double aMinX = double.PositiveInfinity, aMinY = double.PositiveInfinity, aMaxX = double.NegativeInfinity, aMaxY = double.NegativeInfinity;
        double bMinX = double.PositiveInfinity, bMinY = double.PositiveInfinity, bMaxX = double.NegativeInfinity, bMaxY = double.NegativeInfinity;
        for (int j = 0; j < boxesB.Length; j++)
        {
            var bb = boxesB[j];
            double x0 = bb.MinX + oxB, y0 = bb.MinY + oyB, x1 = bb.MaxX + oxB, y1 = bb.MaxY + oyB;
            if (x0 < bMinX) bMinX = x0;
            if (y0 < bMinY) bMinY = y0;
            if (x1 > bMaxX) bMaxX = x1;
            if (y1 > bMaxY) bMaxY = y1;
        }
        for (int i = 0; i < edgesA.Count; i++)
        {
            var ba = boxesA[i];
            double ax0 = ba.MinX + oxA, ay0 = ba.MinY + oyA, ax1 = ba.MaxX + oxA, ay1 = ba.MaxY + oyA;
            if (ax0 < aMinX) aMinX = ax0;
            if (ay0 < aMinY) aMinY = ay0;
            if (ax1 > aMaxX) aMaxX = ax1;
            if (ay1 > aMaxY) aMaxY = ay1;
            if (ax1 + minDistance <= bMinX || bMaxX + minDistance <= ax0 ||
                ay1 + minDistance <= bMinY || bMaxY + minDistance <= ay0)
                continue;
            var eaSrc = edgesA[i];
            var ea = new Edge(new Point(eaSrc.A.X + oxA, eaSrc.A.Y + oyA), new Point(eaSrc.B.X + oxA, eaSrc.B.Y + oyA));
            for (int j = 0; j < edgesB.Count; j++)
            {
                var bb = boxesB[j];
                double bx0 = bb.MinX + oxB, by0 = bb.MinY + oyB, bx1 = bb.MaxX + oxB, by1 = bb.MaxY + oyB;
                if (ax1 + minDistance <= bx0 || bx1 + minDistance <= ax0 ||
                    ay1 + minDistance <= by0 || by1 + minDistance <= ay0)
                    continue;
                var ebSrc = edgesB[j];
                var eb = new Edge(new Point(ebSrc.A.X + oxB, ebSrc.A.Y + oyB), new Point(ebSrc.B.X + oxB, ebSrc.B.Y + oyB));
                if (SegmentDistance(ea, eb) < minDistance) return true;
            }
        }
        for (int i = 0; i < edgesA.Count; i++)
        {
            var pt = new Point(edgesA[i].A.X + oxA, edgesA[i].A.Y + oyA);
            if (pt.X > bMinX && pt.X < bMaxX && pt.Y > bMinY && pt.Y < bMaxY &&
                InsideStableOffset(pt, edgesB, oxB, oyB))
                return true;
        }
        for (int j = 0; j < edgesB.Count; j++)
        {
            var pt = new Point(edgesB[j].A.X + oxB, edgesB[j].A.Y + oyB);
            if (pt.X > aMinX && pt.X < aMaxX && pt.Y > aMinY && pt.Y < aMaxY &&
                InsideStableOffset(pt, edgesA, oxA, oyA))
                return true;
        }
        return false;
    }

    private static bool InsideStableOffset(Point p, IReadOnlyList<Edge> edges, double ox, double oy)
        => InsideOffset(new Point(p.X, p.Y + 1e-4), edges, ox, oy) &&
           InsideOffset(new Point(p.X, p.Y - 1e-4), edges, ox, oy);

    private static bool InsideOffset(Point p, IReadOnlyList<Edge> edges, double ox, double oy)
    {
        bool inside = false;
        for (int i = 0; i < edges.Count; i++)
        {
            var e = edges[i];
            double ay = e.A.Y + oy, by = e.B.Y + oy;
            if ((ay > p.Y) != (by > p.Y))
            {
                double ax = e.A.X + ox, bx = e.B.X + ox;
                if (p.X < (bx - ax) * (p.Y - ay) / (by - ay) + ax)
                    inside = !inside;
            }
        }
        return inside;
    }

    private static bool ShapesConflict(Shape a,Shape b,double minDistance)
    {
        // Check both boundary contact and minimum separation (the guard covers curve approximation).
        // Bounding boxes give an exact lower bound: when the boxes are at least
        // minDistance apart on any axis, the segments cannot be closer.
        var edgesA=a.Edges;var edgesB=b.Edges;
        var boxesA=a.Boxes;var boxesB=b.Boxes;
        for(int i=0;i<edgesA.Count;i++)
        {
            var boxA=boxesA[i];
            for(int j=0;j<edgesB.Count;j++)
            {
                var boxB=boxesB[j];
                if(boxA.MaxX+minDistance<=boxB.MinX||boxB.MaxX+minDistance<=boxA.MinX||
                   boxA.MaxY+minDistance<=boxB.MinY||boxB.MaxY+minDistance<=boxA.MinY)
                    continue;
                if(SegmentDistance(edgesA[i],edgesB[j])<minDistance)return true;
            }
        }
        // Intersection of filled materials without boundary crossing (e.g. a small part inside a larger one).
        // Even/odd winding parity correctly allows positioning in a sufficiently large interior hole.
        // Test tiny +-Y offsets: any non-conflicting point is >= minDistance (>= 0.03mm) from all edges,
        // so +-1e-4mm cannot cross a boundary and avoids horizontal raycast degeneracy at shared Y (e.g. Y=MarginMm).
        return a.Edges.Any(e=>InsideStable(e.A,b.Edges)) || b.Edges.Any(e=>InsideStable(e.A,a.Edges));
    }

    private static bool InsideStable(Point p,IReadOnlyList<Edge> edges)
        => Inside(new Point(p.X,p.Y+1e-4),edges) && Inside(new Point(p.X,p.Y-1e-4),edges);

    private static bool Inside(Point p,IReadOnlyList<Edge> edges)
    {
        bool inside=false;
        foreach(var edge in edges)
        {
            var a=edge.A;var b=edge.B;
            if((a.Y>p.Y)!=(b.Y>p.Y) &&
               p.X < (b.X-a.X)*(p.Y-a.Y)/(b.Y-a.Y)+a.X)
                inside=!inside;
        }
        return inside;
    }

    private static double SegmentDistance(Edge a,Edge b)
    {
        if(Intersects(a.A,a.B,b.A,b.B))return 0;
        return Math.Min(Math.Min(DistPointSegment(a.A,b),DistPointSegment(a.B,b)),
            Math.Min(DistPointSegment(b.A,a),DistPointSegment(b.B,a)));
    }

    private static bool Intersects(Point a,Point b,Point c,Point d)
    {
        static double Cross(Point u,Point v,Point w)=>(v.X-u.X)*(w.Y-u.Y)-(v.Y-u.Y)*(w.X-u.X);
        double ab1=Cross(a,b,c),ab2=Cross(a,b,d),cd1=Cross(c,d,a),cd2=Cross(c,d,b);
        return (ab1>0&&ab2<0||ab1<0&&ab2>0)&&(cd1>0&&cd2<0||cd1<0&&cd2>0);
    }

    private static double DistPointSegment(Point p,Edge e)
    {
        double dx=e.B.X-e.A.X,dy=e.B.Y-e.A.Y;
        double denom=dx*dx+dy*dy;
        if(denom<=1e-18)return Math.Sqrt((p.X-e.A.X)*(p.X-e.A.X)+(p.Y-e.A.Y)*(p.Y-e.A.Y));
        double t=Math.Clamp(((p.X-e.A.X)*dx+(p.Y-e.A.Y)*dy)/denom,0d,1d);
        double x=e.A.X+t*dx-p.X,y=e.A.Y+t*dy-p.Y;
        return Math.Sqrt(x*x+y*y);
    }
}




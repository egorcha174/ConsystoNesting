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
    private readonly record struct Point(double X,double Y);
    private readonly record struct Edge(Point A,Point B);
    private sealed record Shape(IReadOnlyList<Edge> Edges);

    public static bool Validate(NestingResult result,int sheetIndex,out string reason)
    {
        reason="";
        try
        {
        var sheet=result.Sheets.SingleOrDefault(s=>s.Index==sheetIndex);
        if(sheet==null){reason="Лист не найден.";return false;}
        var o=result.Options;
        if(!double.IsFinite(o.SheetWidthMm)||!double.IsFinite(o.SheetHeightMm)||o.SheetWidthMm<=0||o.SheetHeightMm<=0||
           !double.IsFinite(o.MarginMm)||!double.IsFinite(o.GapMm)||o.MarginMm<0||o.GapMm<0)
        {reason="Недопустимые параметры листа.";return false;}
        var bounds=new Bounds2D[sheet.Placements.Count];
        for(int i=0;i<bounds.Length;i++)
        {
            var p=sheet.Placements[i];
            if(p.SheetIndex!=sheet.Index || !double.IsFinite(p.OriginX)||!double.IsFinite(p.OriginY)||!double.IsFinite(p.RotationDegrees))
            {reason="Неверная позиция или угол детали.";return false;}
            bounds[i]=PlacementGeometry.PlacedCutBounds(p);
            var b=bounds[i];
            if(b.MinX<o.MarginMm-Tiny||b.MinY<o.MarginMm-Tiny||
               b.MaxX>o.SheetWidthMm-o.MarginMm+Tiny||b.MaxY>o.SheetHeightMm-o.MarginMm+Tiny)
            {reason=$"«{p.Part.Name}» выходит за границу полезной площади листа.";return false;}
        }
        var cache=new Dictionary<int,Shape>();
        for(int i=0;i<sheet.Placements.Count;i++)
        for(int j=i+1;j<sheet.Placements.Count;j++)
        {
            var a=bounds[i];var b=bounds[j];
            // Bounding envelopes separated by the exact requested gap are always safe.
            double safeEnvelopeGap=Math.Max(o.GapMm,ClearanceGuardMm);
            if(a.MaxX+safeEnvelopeGap<=b.MinX+Tiny || b.MaxX+safeEnvelopeGap<=a.MinX+Tiny ||
               a.MaxY+safeEnvelopeGap<=b.MinY+Tiny || b.MaxY+safeEnvelopeGap<=a.MinY+Tiny)continue;
            double clearance=o.GapMm+ClearanceGuardMm;
            if(a.MaxX+clearance < b.MinX||b.MaxX+clearance < a.MinX||
               a.MaxY+clearance < b.MinY||b.MaxY+clearance < a.MinY)continue;
            if(!cache.TryGetValue(i,out var shapeA)) cache[i]=shapeA=Outline(sheet.Placements[i]);
            if(!cache.TryGetValue(j,out var shapeB)) cache[j]=shapeB=Outline(sheet.Placements[j]);
            if((long)shapeA.Edges.Count*shapeB.Edges.Count>500000)
            {
                reason="Слишком сложные соседние контуры для интерактивной проверки зазора.";
                return false;
            }
            if(ShapesConflict(shapeA,shapeB,clearance))
            {
                reason=$"«{sheet.Placements[i].Part.Name}» и «{sheet.Placements[j].Part.Name}»: пересечение или зазор меньше {o.GapMm:0.###} мм.";
                return false;
            }
        }
        return true;
        }
        catch(Exception ex) when(ex is InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        {
            reason="Невозможно безопасно проверить расположение: "+ex.Message;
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
        var options=result.Options;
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
                double safeEnvelopeGap=Math.Max(options.GapMm,ClearanceGuardMm);
                if(a.MaxX+safeEnvelopeGap<=b.MinX+Tiny ||
                   b.MaxX+safeEnvelopeGap<=a.MinX+Tiny ||
                   a.MaxY+safeEnvelopeGap<=b.MinY+Tiny ||
                   b.MaxY+safeEnvelopeGap<=a.MinY+Tiny)
                    continue;
                double clearance=options.GapMm+ClearanceGuardMm;
                if(a.MaxX+clearance<b.MinX||b.MaxX+clearance<a.MinX||
                   a.MaxY+clearance<b.MinY||b.MaxY+clearance<a.MinY)
                    continue;
                try
                {
                    if(!cache.TryGetValue(i,out var first))
                        cache[i]=first=Outline(placements[i]);
                    if(!cache.TryGetValue(j,out var second))
                        cache[j]=second=Outline(placements[j]);
                    if((long)first.Edges.Count*second.Edges.Count>500000)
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
                "Недопустимые параметры листа."));
            return conflicts;
        }
        foreach(var sheet in result.Sheets)
        {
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
                            p.Part.Name,null,"Деталь выходит за полезную площадь листа."));
                }
                catch(Exception ex) when(ex is InvalidDataException or ArgumentException or
                    OverflowException or InvalidOperationException)
                {
                    conflicts.Add(new LayoutConflict("unverifiable",sheet.Index,i,-1,
                        p.Part.Name,null,"Контур не удалось проверить: "+ex.Message));
                }
            }
            for(int i=0;i<placements.Count;i++)
            {
                if(!usable[i])continue;
                for(int j=i+1;j<placements.Count;j++)
                {
                    if(!usable[j])continue;
                    var a=bounds[i];var b=bounds[j];
                    double safeEnvelopeGap=Math.Max(options.GapMm,ClearanceGuardMm);
                    if(a.MaxX+safeEnvelopeGap<=b.MinX+Tiny||b.MaxX+safeEnvelopeGap<=a.MinX+Tiny||
                       a.MaxY+safeEnvelopeGap<=b.MinY+Tiny||b.MaxY+safeEnvelopeGap<=a.MinY+Tiny)
                        continue;
                    double clearance=options.GapMm+ClearanceGuardMm;
                    if(a.MaxX+clearance<b.MinX||b.MaxX+clearance<a.MinX||
                       a.MaxY+clearance<b.MinY||b.MaxY+clearance<a.MinY)
                        continue;
                    try
                    {
                        if(!cache.TryGetValue(i,out var first))
                            cache[i]=first=Outline(placements[i]);
                        if(!cache.TryGetValue(j,out var second))
                            cache[j]=second=Outline(placements[j]);
                        if((long)first.Edges.Count*second.Edges.Count>500000)
                        {
                            conflicts.Add(new LayoutConflict("unverifiable",sheet.Index,i,j,
                                placements[i].Part.Name,placements[j].Part.Name,
                                "Слишком сложные соседние контуры для точной проверки."));
                            continue;
                        }
                        if(ShapesConflict(first,second,ClearanceGuardMm))
                        {
                            conflicts.Add(new LayoutConflict("overlap",sheet.Index,i,j,
                                placements[i].Part.Name,placements[j].Part.Name,
                                "Контуры материала пересекаются."));
                            continue;
                        }
                        if(ShapesConflict(first,second,clearance))
                            conflicts.Add(new LayoutConflict("gap",sheet.Index,i,j,
                                placements[i].Part.Name,placements[j].Part.Name,
                                $"Зазор меньше {options.GapMm:0.###} мм."));
                    }
                    catch(Exception ex) when(ex is InvalidDataException or ArgumentException or
                        OverflowException or InvalidOperationException)
                    {
                        conflicts.Add(new LayoutConflict("unverifiable",sheet.Index,i,j,
                            placements[i].Part.Name,placements[j].Part.Name,
                            "Проверка пары невозможна: "+ex.Message));
                    }
                }
            }
        }
        return conflicts;
    }

    private static Shape Outline(NestingPlacement p)
    {
        var edges=new List<Edge>();
        foreach(var e in PlacementGeometry.OnSheet(p).Where(e=>e.Layer=="CUT"))
        {
            if(e.Kind==ElementKind.Line)
            {
                edges.Add(new Edge(new(e.X,e.Y),new(e.X2,e.Y2)));
                continue;
            }
            if(e.Kind is not (ElementKind.Arc or ElementKind.Circle))
                throw new InvalidDataException("Неподдерживаемый тип режущей геометрии.");
            double start=e.Kind==ElementKind.Circle?0:e.StartDegrees;
            double sweep=e.Kind==ElementKind.Circle?360:e.SweepDegrees;
            // Max sagitta of each chord <= 0.01mm; never silently coarsen.
            double step=2*Math.Acos(Math.Clamp(1-ArcToleranceMm/e.Radius,-1d,1d));
            if(step<1e-7||!double.IsFinite(step))throw new InvalidDataException("Слишком большой радиус дуги для достоверной проверки.");
            int n=checked((int)Math.Ceiling(Math.Abs(sweep*Math.PI/180)/step));
            if(n>5000||edges.Count+n>12000)
                throw new InvalidDataException("Слишком сложный контур для интерактивной проверки зазора.");
            n=Math.Max(8,n);
            Point At(int k)
            {
                double angle=(start+sweep*k/n)*Math.PI/180;
                return new Point(e.X+e.Radius*Math.Cos(angle),e.Y+e.Radius*Math.Sin(angle));
            }
            var prev=At(0);
            for(int k=1;k<=n;k++){var next=At(k);edges.Add(new Edge(prev,next));prev=next;}
        }
        if(edges.Count==0)throw new InvalidDataException("Нет контуров резки.");
        return new Shape(edges);
    }

    private static bool ShapesConflict(Shape a,Shape b,double minDistance)
    {
        // Check both boundary contact and minimum separation (the guard covers curve approximation).
        foreach(var x in a.Edges)
            foreach(var y in b.Edges)
                if(SegmentDistance(x,y)<minDistance)return true;
        // Intersection of filled materials without boundary crossing (e.g. a small part inside a larger one).
        // Even/odd winding parity correctly allows positioning in a sufficiently large interior hole.
        return a.Edges.Any(e=>Inside(e.A,b.Edges)) || b.Edges.Any(e=>Inside(e.A,a.Edges));
    }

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




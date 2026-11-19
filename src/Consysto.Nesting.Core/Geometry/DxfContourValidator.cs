namespace Consysto.FlatPattern.Geometry;

public enum ContourSeverity { Error, Warning }
public sealed record ContourIssue(string Code, string Message, ContourSeverity Severity, double? X = null, double? Y = null);

public sealed class ContourReport
{
    public List<ContourIssue> Issues { get; } = new();
    public bool CanExport => Issues.All(i => i.Severity != ContourSeverity.Error);
    public int ClosedContours { get; internal set; }
    public int CuttingPrimitives { get; internal set; }
    public double CuttingLength { get; internal set; }
    public bool HasErrors => !CanExport;
}

/// <summary>
/// Fail-closed geometric checks on cut paths. Does not replace physical CAM verification.
/// All distances use native DXF coordinates; never assumes those are mm.
/// </summary>
public static class DxfContourValidator
{
    public const double DefaultTolerance = 0.0001;
    private readonly record struct Point(double X, double Y);
    private readonly record struct Edge(DxfElement Element, Point A, Point B, int NodeA, int NodeB);
    private readonly record struct Bounds(double MinX, double MinY, double MaxX, double MaxY);
    private sealed class Node
    {
        public Point Point { get; }
        public int Degree;
        public Node(Point point) => Point = point;
    }

    public static ContourReport Validate(DxfDrawing drawing, double tolerance = DefaultTolerance)
    {
        if (!(tolerance > 0 && tolerance < 1 && double.IsFinite(tolerance)))
            throw new ArgumentOutOfRangeException(nameof(tolerance));

        var report = new ContourReport();
        foreach (var warning in drawing.Warnings)
            AddIssue(report, "DXF", warning, ContourSeverity.Error);

        var cuts = new List<DxfElement>();
        var unknownLayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entity in drawing.Elements)
        {
            var kind = LayerKind(entity.Layer);
            if (kind is "cut" or "mark") cuts.Add(entity);
            else if (kind == "unknown") unknownLayers.Add(entity.Layer);
        }
        foreach (string name in unknownLayers.OrderBy(x => x))
            AddIssue(report, "LAYER", "Неизвестный слой «" + name +
                "»: нельзя подтвердить, что он не содержит резку.", ContourSeverity.Error);

        report.CuttingPrimitives = cuts.Count;
        if (cuts.Count == 0)
        {
            AddIssue(report, "NO_CUT", "Не найдены контуры реза на известных режущих слоях.", ContourSeverity.Error);
            return report;
        }
        var nodes = new List<Node>();
        var buckets = new Dictionary<(long,long), List<int>>();
        int GetNode(Point p)
        {
            long gx = (long)Math.Floor(p.X/tolerance);
            long gy = (long)Math.Floor(p.Y/tolerance);
            for (long dx = -1; dx <= 1; dx++)
                for (long dy = -1; dy <= 1; dy++)
                    if (buckets.TryGetValue((gx+dx,gy+dy), out var found))
                        foreach (int index in found)
                            if (Dist(p,nodes[index].Point) <= tolerance)
                                return index;
            int id=nodes.Count;
            nodes.Add(new Node(p));
            if (!buckets.TryGetValue((gx,gy),out var slot))
                buckets[(gx,gy)] = slot = new List<int>();
            slot.Add(id);
            return id;
        }

        var edges = new List<Edge>();
        var closedCircles = new List<DxfElement>();
        foreach(var e in cuts)
        {
            if (!Finite(e) || (e.Kind!=ElementKind.Line && e.Radius <= tolerance))
            {
                AddIssue(report,"INVALID","Контур содержит нечисловые, слишком большие или вырожденные координаты.",ContourSeverity.Error,e.X,e.Y);
                continue;
            }
            double length = Length(e);
            if (!double.IsFinite(length) || length <= tolerance)
            {
                AddIssue(report,"DEGENERATE","Вырожденный режущий элемент.",ContourSeverity.Error,e.X,e.Y);
                continue;
            }
            report.CuttingLength += length;
            if (e.Kind == ElementKind.Circle)
            {
                closedCircles.Add(e);
                report.ClosedContours++;
                continue;
            }
            Point a=Start(e), b=End(e);
            int idA=GetNode(a), idB=GetNode(b);
            nodes[idA].Degree++;
            nodes[idB].Degree++;
            if (idA==idB)
                AddIssue(report,"DEGENERATE","Открытая дуга или линия начинается и заканчивается в одной точке.",ContourSeverity.Error,a.X,a.Y);
            edges.Add(new Edge(e,a,b,idA,idB));
        }
        foreach (var node in nodes)
        {
            if (node.Degree == 2) continue;
            if (node.Degree == 1)
                AddIssue(report,"OPEN","Разрыв режущего контура.",ContourSeverity.Error,node.Point.X,node.Point.Y);
            else
                AddIssue(report,"BRANCH","Разветвление контура: в одной точке сходятся "+node.Degree+" сегментов.",ContourSeverity.Error,node.Point.X,node.Point.Y);
        }
        if (nodes.All(n=>n.Degree==2))
        {
            var seen = new HashSet<int>();
            var adj = new Dictionary<int,List<int>>();
            foreach(var edge in edges)
            {
                if(!adj.TryGetValue(edge.NodeA,out var a)) adj[edge.NodeA]=a=new List<int>();
                if(!adj.TryGetValue(edge.NodeB,out var b)) adj[edge.NodeB]=b=new List<int>();
                a.Add(edge.NodeB);b.Add(edge.NodeA);
            }
            foreach(int id in adj.Keys)
            {
                if(!seen.Add(id)) continue;
                report.ClosedContours++;
                var stack=new Stack<int>();
                stack.Push(id);
                while(stack.Count>0)
                {
                    int current=stack.Pop();
                    foreach(int next in adj[current])
                        if(seen.Add(next)) stack.Push(next);
                }
            }
        }

        // Candidate intersections are filtered by sweep-line interval bounds, not a full n*n scan.
        // Large pathological inputs are rejected instead of locking the Inventor UI.
        var all = cuts.Where(e => Finite(e) && (e.Kind == ElementKind.Line || e.Radius > tolerance) && Length(e) > tolerance)
            .Select((e,index)=>(E:e,Index:index,Box:GetBounds(e)))
            .OrderBy(x=>x.Box.MinX).ToArray();
        int compared=0;
        const int MaxPairs=4_000_000;
        bool stopped=false;
        for(int i=0;i<all.Length&&!stopped;i++)
        {
            var left=all[i];
            for(int j=i+1;j<all.Length;j++)
            {
                var right=all[j];
                if(right.Box.MinX>left.Box.MaxX+tolerance)break;
                if(right.Box.MinY>left.Box.MaxY+tolerance ||
                   right.Box.MaxY<left.Box.MinY-tolerance) continue;
                if(++compared > MaxPairs)
                {
                    AddIssue(report,"COMPLEX","Слишком много пересечений для надёжной проверки: "+
                        "требуется независимая проверка DXF.",ContourSeverity.Error);
                    stopped=true;break;
                }
                if(Coincident(left.E,right.E,tolerance))
                {
                    AddIssue(report,"DUPLICATE","Дублированная режущая геометрия.",ContourSeverity.Error,
                        left.E.X,left.E.Y);
                    continue;
                }
                var collisions=DxfIntersections.Find(left.E,right.E,tolerance);
                foreach(var collision in collisions)
                {
                    if(collision.Overlap)
                    {
                        AddIssue(report,"OVERLAP","Перекрывающиеся режущие элементы.",ContourSeverity.Error,
                            collision.X,collision.Y);
                        break;
                    }
                    var pos=new Point(collision.X,collision.Y);
                    if(AtEndpoint(left.E,pos,tolerance) && AtEndpoint(right.E,pos,tolerance))
                        continue; // a valid corner shared by two consecutive pieces
                    AddIssue(report,"CROSS","Пересечение контуров реза или Т-образный стык.",ContourSeverity.Error,
                        collision.X,collision.Y);
                    break;
                }
            }
        }
        if(report.ClosedContours == 0)
            AddIssue(report,"NO_LOOP","Не найден ни один замкнутый режущий контур.",ContourSeverity.Error);
        return report;
    }

    private static void AddIssue(ContourReport r,string code,string message,ContourSeverity severity,double? x=null,double? y=null)
    {
        if(r.Issues.Count < 250)
            r.Issues.Add(new(code,message,severity,x,y));
        else if(r.Issues.Count==250)
            r.Issues.Add(new("MANY","Более 250 проблем; список усечён.",ContourSeverity.Error));
    }

    public static string LayerKind(string? layer)
    {
        var u = (layer ?? "").Trim().ToUpperInvariant();
        // Only declared machining layers may be treated as laser cutting.
        // Substring matching "PROFILE" was a serious bug: Inventor also exports
        // IV_FEATURE_PROFILES and IV_FEATURE_PROFILES_DOWN for formed geometry.
        if (u is "CUT" or "CUTTING" or "IV_OUTER_PROFILE" or "IV_OUTER_PROFILES" or
            "IV_INTERIOR_PROFILE" or "IV_INTERIOR_PROFILES") return "cut";
        if (u is "BEND_UP" or "BEND_DOWN" or "IV_BEND" or "IV_BEND_UP" or "IV_BEND_DOWN") return "bend";
        if (u is "MARK" or "ETCH" or "MARK_CUT") return "mark";
        if (u is "IV_FEATURE_PROFILES" or "IV_FEATURE_PROFILES_UP" or "IV_FEATURE_PROFILES_DOWN" or
            "IV_TANGENT" or "IV_ROLL_TANGENT" or "IV_ROLL" or
            "IV_TOOL_CENTER" or "IV_TOOL_CENTER_UP" or "IV_TOOL_CENTER_DOWN" or
            "IV_ALTREP_FRONT" or "IV_ALTREP_BACK" or "IV_ARC_CENTERS" or
            "IV_UNCONSUMED_SKETCHES") return "feature";
        return "unknown";
    }
    private static double Length(DxfElement e) => e.Kind switch
    {
        ElementKind.Line => Dist(new(e.X,e.Y),new(e.X2,e.Y2)),
        ElementKind.Circle => 2*Math.PI*e.Radius,
        ElementKind.Arc => e.Radius*Math.Abs(e.SweepDegrees)*Math.PI/180,
        _=>double.NaN
    };

    private static bool Finite(DxfElement e) =>
        new[]{e.X,e.Y,e.X2,e.Y2,e.Radius,e.StartDegrees,e.SweepDegrees}
            .All(v=>double.IsFinite(v) && Math.Abs(v)<1e12);

    private static Point Start(DxfElement e) => e.Kind==ElementKind.Line?new(e.X,e.Y):
        new(e.X+e.Radius*Math.Cos(e.StartDegrees*Math.PI/180),
            e.Y+e.Radius*Math.Sin(e.StartDegrees*Math.PI/180));
    private static Point End(DxfElement e) => e.Kind==ElementKind.Line?new(e.X2,e.Y2):
        new(e.X+e.Radius*Math.Cos((e.StartDegrees+e.SweepDegrees)*Math.PI/180),
            e.Y+e.Radius*Math.Sin((e.StartDegrees+e.SweepDegrees)*Math.PI/180));
    private static double Dist(Point a,Point b)=>Math.Sqrt((a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y));
    private static bool AtEndpoint(DxfElement e,Point p,double tol)=>
        e.Kind!=ElementKind.Circle&&(Dist(p,Start(e))<=tol||Dist(p,End(e))<=tol);
    private static bool Coincident(DxfElement a,DxfElement b,double tol)
    {
        if(a.Kind!=b.Kind)return false;
        if(a.Kind==ElementKind.Circle)
            return Dist(new(a.X,a.Y),new(b.X,b.Y))<=tol && Math.Abs(a.Radius-b.Radius)<=tol;
        if(a.Kind==ElementKind.Line)
            return (Dist(Start(a),Start(b))<=tol&&Dist(End(a),End(b))<=tol) ||
                   (Dist(Start(a),End(b))<=tol&&Dist(End(a),Start(b))<=tol);
        if(Dist(new(a.X,a.Y),new(b.X,b.Y))>tol||Math.Abs(a.Radius-b.Radius)>tol)
            return false;
        if(!(Dist(Start(a),Start(b))<=tol&&Dist(End(a),End(b))<=tol) &&
           !(Dist(Start(a),End(b))<=tol&&Dist(End(a),Start(b))<=tol))
            return false;
        double am=(a.StartDegrees+a.SweepDegrees/2)*Math.PI/180;
        double bm=(b.StartDegrees+b.SweepDegrees/2)*Math.PI/180;
        return Dist(new(a.X+a.Radius*Math.Cos(am),a.Y+a.Radius*Math.Sin(am)),
                    new(b.X+b.Radius*Math.Cos(bm),b.Y+b.Radius*Math.Sin(bm)))<=tol;
    }

    private static Bounds GetBounds(DxfElement e)
    {
        if(e.Kind==ElementKind.Line)
            return new(Math.Min(e.X,e.X2),Math.Min(e.Y,e.Y2),Math.Max(e.X,e.X2),Math.Max(e.Y,e.Y2));
        if(e.Kind==ElementKind.Circle)
            return new(e.X-e.Radius,e.Y-e.Radius,e.X+e.Radius,e.Y+e.Radius);
        var start=Start(e);var end=End(e);
        double minX=Math.Min(start.X,end.X),maxX=Math.Max(start.X,end.X);
        double minY=Math.Min(start.Y,end.Y),maxY=Math.Max(start.Y,end.Y);
        for(int k=0;k<4;k++)
        {
            double angle=k*90;
            if(DxfIntersections.OnArc(e, angle,1e-6))
            {
                double x=e.X+e.Radius*Math.Cos(angle*Math.PI/180);
                double y=e.Y+e.Radius*Math.Sin(angle*Math.PI/180);
                minX=Math.Min(minX,x);maxX=Math.Max(maxX,x);
                minY=Math.Min(minY,y);maxY=Math.Max(maxY,y);
            }
        }
        return new(minX,minY,maxX,maxY);
    }
}

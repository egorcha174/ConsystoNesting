using Clipper2Lib;
using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

public enum CamLeadStyle
{
    None = 0,
    Line = 1,
    LineAndArc = 2,
    Arc = 3
}

public enum CamCutSortMode
{
    SmartNestedFirst = 0,
    SnakeX = 1,
    SnakeY = 2,
    BottomToTop = 3,
    Manual = 4
}

public sealed record CustomMicrojoint(double WorldX, double WorldY, double SizeMm = 2.0, bool? LeadIn = null);

public sealed record ContourTypeOverride(int ContourIndex, bool IsOuter);

/// <summary>Role of a contour produced by common-edge (Coedge) cutting.</summary>
public enum CoedgeRole
{
    None = 0,
    /// <summary>Closed unified external perimeter of the complete coedge group (cut with lead-in).</summary>
    Primary = 1,
    /// <summary>Open external perimeter fragment used when a group boundary cannot be safely stitched closed.</summary>
    Partial = 2,
    /// <summary>Internal shared edge separating the members; emitted after external boundaries.</summary>
    Separation = 3
}

public sealed record PlacementCamSettings(
    bool? EnableKerf = null,
    double? OuterKerfMm = null,
    double? InnerKerfMm = null,
    bool? EnableLead = null,
    CamLeadStyle? LeadStyle = null,
    double? LeadInLengthMm = null,
    double? LeadInAngleDeg = null,
    double? LeadArcRadiusMm = null,
    double? LeadOutLengthMm = null,
    bool? EnableMicrojoints = null,
    double? MicrojointSizeMm = null,
    int? MicrojointsPerContour = null,
    IReadOnlyList<CustomMicrojoint>? CustomMicrojoints = null,
    double? CoedgeGapMm = null,
    IReadOnlyList<ContourTypeOverride>? ContourOverrides = null);

public sealed record LaserCamOptions(
    bool EnableKerf = false,
    double OuterKerfMm = 0.20,
    double InnerKerfMm = 0.15,
    bool EnableLead = false,
    CamLeadStyle LeadStyle = CamLeadStyle.LineAndArc,
    double LeadInLengthMm = 3.0,
    double LeadInAngleDeg = 90.0,
    double CircleLeadAngleDeg = 45.0,
    double LeadArcRadiusMm = 1.0,
    double LeadOutLengthMm = 0.0,
    double OvercutMm = 0.5,
    bool EnableMicrojoints = false,
    double MicrojointSizeMm = 2.0,
    int MicrojointsPerContour = 1,
    double MicrojointSpacingMm = 0.0,
    double MicrojointMaxPartSizeMm = 0.0,
    bool ExportBlocks = true,
    bool MicrojointLeadIn = true)
{
    public static LaserCamOptions Default { get; } = new();
}

public sealed record ContourMicrojointSpec(double PosParam, double SizeMm, bool AtLeadIn, double WorldX, double WorldY);

public sealed record ContourLeadSpec(
    CamLeadStyle Style,
    double PosParam,
    double AngleRad,
    double LengthMm,
    double ArcRadiusMm,
    double OvercutMm,
    double LeadOutLengthMm,
    double LeadOutAngleRad,
    double PierceX,
    double PierceY,
    double EntryX,
    double EntryY);

public sealed record PreparedCamContour(
    string Layer,
    bool IsClosed,
    bool IsOuter,
    bool IsCircle,
    double CircleX,
    double CircleY,
    double CircleRadius,
    IReadOnlyList<(double X, double Y, double Bulge)> PolyPoints,
    bool EnableKerf,
    double KerfOffsetMm,
    ContourLeadSpec? Lead,
    IReadOnlyList<ContourMicrojointSpec> Microjoints)
{
    /// <summary>Common-edge role; Coedge contours already contain baked kerf offset.</summary>
    public CoedgeRole Coedge { get; init; }
    public int PlacementIndex { get; init; } = -1;
    public int ContourIndex { get; init; } = -1;
    public bool IsTypeOverridden { get; init; }
}

public sealed record PreparedCamBlock(
    string Name,
    Guid? GroupId,
    IReadOnlyList<int> PlacementIndices,
    IReadOnlyList<PreparedCamContour> Contours,
    double EntryX,
    double EntryY,
    double ExitX,
    double ExitY);

public static class LaserCamEngine
{
    private const double Scale = NestingPolygonGeometry.Scale;

    /// <summary>
    /// Sorts sheet placements for laser cutting while keeping grouped placements contiguous
    /// and guaranteeing that parts nested inside another part's window are cut BEFORE the outer host frame.
    /// </summary>
    public static List<NestingPlacement> SortPlacements(
        IReadOnlyList<NestingPlacement> placements,
        CamCutSortMode mode)
    {
        if (placements.Count <= 1 || mode == CamCutSortMode.Manual)
            return placements.ToList();

        // Group placements by GroupId (ungrouped placements form singleton units)
        var units = new List<CutUnit>();
        var groupMap = new Dictionary<Guid, List<int>>();
        var assigned = new bool[placements.Count];

        for (int i = 0; i < placements.Count; i++)
        {
            if (placements[i].GroupId is { } gid && gid != Guid.Empty)
            {
                if (!groupMap.TryGetValue(gid, out var list))
                    groupMap[gid] = list = new List<int>();
                list.Add(i);
            }
        }

        for (int i = 0; i < placements.Count; i++)
        {
            if (assigned[i]) continue;
            if (placements[i].GroupId is { } gid && gid != Guid.Empty && groupMap.TryGetValue(gid, out var members))
            {
                foreach (int m in members) assigned[m] = true;
                units.Add(BuildUnit(placements, members));
            }
            else
            {
                assigned[i] = true;
                units.Add(BuildUnit(placements, new[] { i }));
            }
        }

        if (units.Count <= 1)
            return units.SelectMany(u => u.Indices.Select(idx => placements[idx])).ToList();

        // Build containment dependencies: if unit A's bounds lie inside unit B's bounds and A has smaller area, A must precede B!
        int n = units.Count;
        var deps = new HashSet<int>[n];
        for (int i = 0; i < n; i++) deps[i] = new HashSet<int>();

        for (int a = 0; a < n; a++)
        {
            var ba = units[a].Bounds;
            for (int b = 0; b < n; b++)
            {
                if (a == b) continue;
                var bb = units[b].Bounds;
                if (units[a].AreaMm2 < units[b].AreaMm2 * 0.92 &&
                    ba.MinX >= bb.MinX - 1.0 && ba.MaxX <= bb.MaxX + 1.0 &&
                    ba.MinY >= bb.MinY - 1.0 && ba.MaxY <= bb.MaxY + 1.0)
                {
                    // Unit b depends on unit a being cut first
                    deps[b].Add(a);
                }
            }
        }

        var orderedUnits = new List<CutUnit>(n);
        var done = new bool[n];
        double curX = 0, curY = 0;

        if (mode == CamCutSortMode.SnakeX || mode == CamCutSortMode.SnakeY || mode == CamCutSortMode.BottomToTop)
        {
            // Compute stripe order Score for deterministic sweep, still honoring containment dependencies
            double spanX = Math.Max(1.0, units.Max(u => u.CenterX) - units.Min(u => u.CenterX));
            double spanY = Math.Max(1.0, units.Max(u => u.CenterY) - units.Min(u => u.CenterY));
            double avgW = Math.Max(40.0, units.Average(u => u.Bounds.Width));
            double avgH = Math.Max(40.0, units.Average(u => u.Bounds.Height));
            int bandsX = Math.Clamp((int)Math.Round(spanX / (avgW * 1.15)), 1, 24);
            int bandsY = Math.Clamp((int)Math.Round(spanY / (avgH * 1.15)), 1, 24);
            double minX = units.Min(u => u.CenterX), minY = units.Min(u => u.CenterY);

            double OrderKey(CutUnit u)
            {
                if (mode == CamCutSortMode.BottomToTop)
                    return u.Bounds.MinY * 10000.0 + u.Bounds.MinX;
                if (mode == CamCutSortMode.SnakeX)
                {
                    int col = Math.Clamp((int)((u.CenterX - minX) / Math.Max(1.0, spanX / bandsX)), 0, bandsX - 1);
                    double yKey = (col % 2 == 0) ? u.CenterY : (1e6 - u.CenterY);
                    return col * 1e7 + yKey;
                }
                int row = Math.Clamp((int)((u.CenterY - minY) / Math.Max(1.0, spanY / bandsY)), 0, bandsY - 1);
                double xKey = (row % 2 == 0) ? u.CenterX : (1e6 - u.CenterX);
                return row * 1e7 + xKey;
            }

            var keys = units.Select(OrderKey).ToArray();
            for (int step = 0; step < n; step++)
            {
                int best = -1;
                double bestKey = double.PositiveInfinity;
                for (int i = 0; i < n; i++)
                {
                    if (done[i]) continue;
                    if (deps[i].Any(d => !done[d])) continue;
                    if (keys[i] < bestKey) { bestKey = keys[i]; best = i; }
                }
                if (best < 0)
                {
                    for (int i = 0; i < n; i++) if (!done[i] && keys[i] < bestKey) { bestKey = keys[i]; best = i; }
                }
                done[best] = true;
                orderedUnits.Add(units[best]);
            }
        }
        else
        {
            // SmartNestedFirst: topological nearest-neighbor from (0,0) with slight bias toward smaller/lower parts
            for (int step = 0; step < n; step++)
            {
                int best = -1;
                double bestCost = double.PositiveInfinity;
                for (int i = 0; i < n; i++)
                {
                    if (done[i]) continue;
                    if (deps[i].Any(d => !done[d])) continue;
                    double dist = Math.Sqrt(Math.Pow(units[i].CenterX - curX, 2) + Math.Pow(units[i].CenterY - curY, 2));
                    double sizeBias = Math.Sqrt(Math.Max(1.0, units[i].AreaMm2)) * 0.06;
                    double cost = dist + sizeBias;
                    if (cost < bestCost) { bestCost = cost; best = i; }
                }
                if (best < 0)
                {
                    for (int i = 0; i < n; i++)
                    {
                        if (done[i]) continue;
                        double dist = Math.Sqrt(Math.Pow(units[i].CenterX - curX, 2) + Math.Pow(units[i].CenterY - curY, 2));
                        if (dist < bestCost) { bestCost = dist; best = i; }
                    }
                }
                done[best] = true;
                orderedUnits.Add(units[best]);
                curX = units[best].CenterX;
                curY = units[best].CenterY;
            }

            // Dependency-safe 2-opt refinement to uncross rapid travel paths
            bool improved = true;
            int passes = 0;
            while (improved && passes++ < 6)
            {
                improved = false;
                for (int i = 0; i < orderedUnits.Count - 2; i++)
                {
                    for (int k = i + 1; k < orderedUnits.Count; k++)
                    {
                        if (!CanReverseSegment(orderedUnits, deps, units, i, k)) continue;
                        double prevX = i == 0 ? 0 : orderedUnits[i - 1].CenterX;
                        double prevY = i == 0 ? 0 : orderedUnits[i - 1].CenterY;
                        double before = Dist(prevX, prevY, orderedUnits[i].CenterX, orderedUnits[i].CenterY) +
                            (k + 1 < orderedUnits.Count
                                ? Dist(orderedUnits[k].CenterX, orderedUnits[k].CenterY, orderedUnits[k + 1].CenterX, orderedUnits[k + 1].CenterY)
                                : 0);
                        double after = Dist(prevX, prevY, orderedUnits[k].CenterX, orderedUnits[k].CenterY) +
                            (k + 1 < orderedUnits.Count
                                ? Dist(orderedUnits[i].CenterX, orderedUnits[i].CenterY, orderedUnits[k + 1].CenterX, orderedUnits[k + 1].CenterY)
                                : 0);
                        if (after + 1e-3 < before)
                        {
                            orderedUnits.Reverse(i, k - i + 1);
                            improved = true;
                        }
                    }
                }
            }
        }

        return orderedUnits.SelectMany(u => u.Indices.Select(idx => placements[idx])).ToList();
    }

    private static bool CanReverseSegment(List<CutUnit> seq, HashSet<int>[] deps, List<CutUnit> origUnits, int i, int k)
    {
        for (int a = i; a <= k; a++)
        {
            int ua = origUnits.IndexOf(seq[a]);
            for (int b = a + 1; b <= k; b++)
            {
                int ub = origUnits.IndexOf(seq[b]);
                // After reversal ub comes BEFORE ua, so ub cannot depend on ua!
                if (deps[ub].Contains(ua)) return false;
            }
        }
        return true;
    }

    private static double Dist(double x1, double y1, double x2, double y2) =>
        Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1));

    private sealed record CutUnit(IReadOnlyList<int> Indices, Bounds2D Bounds, double CenterX, double CenterY, double AreaMm2);

    private static CutUnit BuildUnit(IReadOnlyList<NestingPlacement> placements, IReadOnlyList<int> indices)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        double area = 0;
        foreach (int idx in indices)
        {
            var b = PlacementGeometry.PlacedCutBounds(placements[idx]);
            minX = Math.Min(minX, b.MinX); minY = Math.Min(minY, b.MinY);
            maxX = Math.Max(maxX, b.MaxX); maxY = Math.Max(maxY, b.MaxY);
            area += Math.Max(1.0, b.Width * b.Height);
        }
        var bounds = new Bounds2D(minX, minY, maxX, maxY);
        return new CutUnit(indices, bounds, (minX + maxX) * 0.5, (minY + maxY) * 0.5, area);
    }

    /// <summary>
    /// Prepares ordered CAM blocks and contours (engrave -> inner holes -> outer contour) with Kerf, Lead-In/Out, and Microjoints.
    /// Coordinates are in sheet world space (before optional CypCut portrait rotation).
    /// </summary>
    public static IReadOnlyList<PreparedCamBlock> PrepareSheetBlocks(
        NestingSheet sheet,
        LaserCamOptions? camOptions = null,
        Dictionary<(PartDefinition Part, long Angle100, bool Mirrored), PlacementEngravingInfo>? labelCache = null)
    {
        var opts = camOptions ?? LaserCamOptions.Default;
        var blocks = new List<PreparedCamBlock>();
        var pls = sheet.Placements;
        var visited = new bool[pls.Count];
        double prevExitX = 0, prevExitY = 0;
        int groupSeq = 1;

        for (int i = 0; i < pls.Count; i++)
        {
            if (visited[i]) continue;
            var memberIndices = new List<int> { i };
            visited[i] = true;
            Guid? groupId = pls[i].GroupId;
            if (groupId is { } gid && gid != Guid.Empty)
            {
                for (int j = i + 1; j < pls.Count; j++)
                {
                    if (!visited[j] && pls[j].GroupId == gid)
                    {
                        visited[j] = true;
                        memberIndices.Add(j);
                    }
                }
            }

            var blockContours = new List<PreparedCamContour>();
            bool coedge = memberIndices.Count > 1 && memberIndices.All(m => pls[m].Cam?.CoedgeGapMm is > 0);
            if (coedge)
            {
                blockContours.AddRange(PrepareCoedgeGroup(pls, memberIndices, opts, labelCache, ref prevExitX, ref prevExitY));
            }
            else
            foreach (int pi in memberIndices)
            {
                var pl = pls[pi];
                var elems = PlacementGeometry.OnSheet(pl)
                    .Where(e => e.Layer is "CUT" or "ENGRAVE")
                    .ToList();
                if (labelCache != null)
                {
                    long a100 = (long)Math.Round(PlacementGeometry.Normalize(pl.RotationDegrees) * 100);
                    if (labelCache.TryGetValue((pl.Part, a100, pl.Mirrored), out var lbl))
                        elems.AddRange(PartNumberEngraver.OnSheetElements(pl, lbl));
                }
                var pb = PlacementGeometry.PlacedCutBounds(pl);
                double maxDim = Math.Max(pb.Width, pb.Height);
                var prepared = PrepareElementSetContours(elems, opts, pl.Cam, maxDim, ref prevExitX, ref prevExitY, placementIndex: pi);
                blockContours.AddRange(prepared);
            }

            if (blockContours.Count == 0) continue;
            string blockName = memberIndices.Count > 1
                ? $"Group_{groupSeq++}"
                : SanitizeBlockName(pls[memberIndices[0]].Part.Name, i + 1);
            var firstPt = GetContourEntryPoint(blockContours[0]);
            blocks.Add(new PreparedCamBlock(
                blockName,
                groupId,
                memberIndices,
                blockContours,
                firstPt.X,
                firstPt.Y,
                prevExitX,
                prevExitY));
        }

        return blocks;
    }

    /// <summary>
    /// Common-edge group: engraving and inner holes of every member first (with normal kerf/leads),
    /// then the kerf-offset full loop of the first member and open remainders of the others.
    /// </summary>
    private static List<PreparedCamContour> PrepareCoedgeGroup(
        IReadOnlyList<NestingPlacement> pls,
        IReadOnlyList<int> members,
        LaserCamOptions opts,
        Dictionary<(PartDefinition Part, long Angle100, bool Mirrored), PlacementEngravingInfo>? labelCache,
        ref double curX,
        ref double curY)
    {
        var inner = new List<PreparedCamContour>();
        var outers = new List<(int PlacementIndex, NestingPlacement Pl, PreparedCamContour? Outer)>();
        foreach (int pi in members)
        {
            var pl = pls[pi];
            var elems = PlacementGeometry.OnSheet(pl).Where(e => e.Layer is "CUT" or "ENGRAVE").ToList();
            if (labelCache != null)
            {
                long a100 = (long)Math.Round(PlacementGeometry.Normalize(pl.RotationDegrees) * 100);
                if (labelCache.TryGetValue((pl.Part, a100, pl.Mirrored), out var lbl))
                    elems.AddRange(PartNumberEngraver.OnSheetElements(pl, lbl));
            }
            var pb = PlacementGeometry.PlacedCutBounds(pl);
            var prepared = PrepareElementSetContours(elems, opts, pl.Cam, Math.Max(pb.Width, pb.Height), ref curX, ref curY, placementIndex: pi);
            var outerList = prepared.Where(c => c.Layer == "CUT" && c.IsClosed && c.IsOuter).ToList();
            inner.AddRange(prepared.Where(c => !outerList.Contains(c)));
            if (outerList.Count == 1 && !outerList[0].IsCircle) outers.Add((pi, pl, outerList[0]));
            else { inner.AddRange(outerList); }
        }

        var result = new List<PreparedCamContour>(inner);
        var preparedRings = outers
            .Select(x => (x.PlacementIndex, x.Pl, Outer: x.Outer!, Ring: CoedgeCam.OffsetClosedCw(EnsureClockwise(x.Outer!.PolyPoints), Math.Max(0, (x.Pl.Cam?.CoedgeGapMm ?? 0) * 0.5))))
            .Where(x => x.Ring is { Count: >= 3 })
            .Select(x => (x.PlacementIndex, x.Pl, x.Outer, Ring: x.Ring!))
            .ToList();
        if (preparedRings.Count == 0) return result;

        var snappedRings = CoedgeCam.SnapSharedEdges(
            preparedRings.Select(x => (IReadOnlyList<(double X, double Y, double Bulge)>)x.Ring).ToList());
        for (int i = 0; i < preparedRings.Count; i++)
            preparedRings[i] = (preparedRings[i].PlacementIndex, preparedRings[i].Pl, preparedRings[i].Outer, snappedRings[i]);

        var ringViews = preparedRings
            .Select(x => (IReadOnlyList<(double X, double Y, double Bulge)>)x.Ring)
            .ToList();
        var externalClosed = new List<(int PlacementIndex, List<(double X, double Y, double Bulge)> Ring)>();
        var externalChains = new List<List<(double X, double Y, double Bulge)>>();

        // Remove every shared segment from every member first. The remaining chains form
        // the outside perimeter of the combined group, rather than cutting one full part
        // (and its shared edge) before moving on to its neighbour.
        for (int i = 0; i < preparedRings.Count; i++)
        {
            var others = ringViews.Where((_, j) => j != i).ToList();
            var chains = CoedgeCam.SubtractSharedEdges(preparedRings[i].Ring, others);
            if (chains == null)
            {
                externalClosed.Add((preparedRings[i].PlacementIndex, preparedRings[i].Ring.ToList()));
                continue;
            }
            externalChains.AddRange(chains.Where(c => c.Count >= 2));
        }

        var sharedEdges = CoedgeCam.CollectSharedEdges(ringViews);
        var assembledLoops = externalChains.Count > 0
            ? CoedgeCam.AssembleClosedBoundaryLoops(externalChains)
            : new List<List<(double X, double Y, double Bulge)>>();

        bool leadOn = opts.EnableLead;
        int leadPlacement = preparedRings[0].PlacementIndex;
        var outsideLoops = new List<(int PlacementIndex, List<(double X, double Y, double Bulge)> Ring)>();
        outsideLoops.AddRange(externalClosed);
        if (assembledLoops != null)
        {
            outsideLoops.AddRange(assembledLoops.Select(r => (leadPlacement, r)));
        }
        else
        {
            // Defensive fallback for unusual multi-branch groups: still cut every outside
            // fragment before any shared edge, never put a separation line into a full loop.
            foreach (var chain in externalChains)
                if (chain.Count >= 2)
                    result.Add(new PreparedCamContour("CUT", false, true, false, 0, 0, 0,
                        CoedgeCam.ReverseOpen(chain), false, 0, null, Array.Empty<ContourMicrojointSpec>())
                    { Coedge = CoedgeRole.Partial, PlacementIndex = leadPlacement });
        }

        foreach (var (placementIndex, ring) in outsideLoops)
        {
            var cwRing = EnsureClockwise(ring);
            var (segIdx, segT, ex, ey, nx, ny, tx, ty) = PickBestPolylineLeadPoint(cwRing, true, curX, curY);
            ContourLeadSpec? lead = null;
            int n = cwRing.Count;
            double ccwPos = (n - 1 - segIdx) + (1 - segT);
            if (leadOn)
            {
                double angRad = Math.Clamp(opts.LeadInAngleDeg, 10, 90) * Math.PI / 180.0;
                double len = Math.Max(0.2, opts.LeadInLengthMm);
                double dirX = nx * Math.Sin(angRad) + tx * Math.Cos(angRad);
                double dirY = ny * Math.Sin(angRad) + ty * Math.Cos(angRad);
                lead = new ContourLeadSpec(CamLeadStyle.Line, ccwPos, angRad, len, Math.Max(0, opts.LeadArcRadiusMm),
                    0, 0, Math.PI * 0.5, ex + dirX * len, ey + dirY * len, ex, ey);
            }
            result.Add(new PreparedCamContour("CUT", true, true, false, 0, 0, 0,
                CoedgeCam.ReverseClosed(cwRing), false, 0, lead, Array.Empty<ContourMicrojointSpec>())
            { Coedge = CoedgeRole.Primary, PlacementIndex = placementIndex });
            curX = ex; curY = ey;
        }

        // Internal common edges are the final cutting operation for the group.
        // Each coincident segment is emitted once, after the complete outside perimeter.
        foreach (var seam in sharedEdges)
        {
            if (seam.Count < 2) continue;
            result.Add(new PreparedCamContour("CUT", false, true, false, 0, 0, 0,
                seam, false, 0, null, Array.Empty<ContourMicrojointSpec>())
            { Coedge = CoedgeRole.Separation, PlacementIndex = leadPlacement });
            curX = seam[^1].X; curY = seam[^1].Y;
        }

        return result;
    }
    public static IReadOnlyList<PreparedCamContour> PrepareElementSetContours(
        IReadOnlyList<DxfElement> elements,
        LaserCamOptions globalOpts,
        PlacementCamSettings? ovr,
        double partMaxDimMm,
        ref double curX,
        ref double curY,
        int placementIndex = -1)
    {
        bool kerfOn = ovr?.EnableKerf ?? globalOpts.EnableKerf;
        double outerKerf = Math.Max(0, ovr?.OuterKerfMm ?? globalOpts.OuterKerfMm);
        double innerKerf = Math.Max(0, ovr?.InnerKerfMm ?? globalOpts.InnerKerfMm);

        bool leadOn = ovr?.EnableLead ?? globalOpts.EnableLead;
        var leadStyle = ovr?.LeadStyle ?? globalOpts.LeadStyle;
        if (!leadOn) leadStyle = CamLeadStyle.None;
        double leadLen = Math.Max(0.2, ovr?.LeadInLengthMm ?? globalOpts.LeadInLengthMm);
        double leadAngDeg = ovr?.LeadInAngleDeg ?? globalOpts.LeadInAngleDeg;
        double circleLeadAngDeg = globalOpts.CircleLeadAngleDeg;
        double leadArcR = Math.Max(0, ovr?.LeadArcRadiusMm ?? globalOpts.LeadArcRadiusMm);
        double leadOutLen = Math.Max(0, ovr?.LeadOutLengthMm ?? globalOpts.LeadOutLengthMm);
        double overcut = Math.Max(0, globalOpts.OvercutMm);

        bool mjOn = ovr?.EnableMicrojoints ?? globalOpts.EnableMicrojoints;
        if (mjOn && ovr?.EnableMicrojoints == null && globalOpts.MicrojointMaxPartSizeMm > 0 && partMaxDimMm > globalOpts.MicrojointMaxPartSizeMm)
            mjOn = false;
        double mjSize = Math.Max(0.2, ovr?.MicrojointSizeMm ?? globalOpts.MicrojointSizeMm);
        int mjCount = Math.Max(0, ovr?.MicrojointsPerContour ?? globalOpts.MicrojointsPerContour);
        double mjSpacing = Math.Max(0, globalOpts.MicrojointSpacingMm);
        var customMj = ovr?.CustomMicrojoints;
        bool mjLeadIn = globalOpts.MicrojointLeadIn;

        var result = new List<PreparedCamContour>();

        // 1) ENGRAVE contours first (no Kerf, no Lead, no Microjoints)
        var engraveElems = elements.Where(e => e.Layer == "ENGRAVE").ToList();
        foreach (var c in engraveElems.Where(e => e.Kind == ElementKind.Circle))
        {
            result.Add(new PreparedCamContour("ENGRAVE", true, false, true, c.X, c.Y, c.Radius,
                Array.Empty<(double, double, double)>(), false, 0, null, Array.Empty<ContourMicrojointSpec>()));
            curX = c.X + c.Radius; curY = c.Y;
        }
        var engChains = BuildChains(engraveElems.Where(e => e.Kind is ElementKind.Line or ElementKind.Arc).ToList());
        foreach (var ch in engChains)
        {
            if (ch.Points.Count < 2) continue;
            result.Add(new PreparedCamContour("ENGRAVE", ch.Closed, false, false, 0, 0, 0,
                ch.Points, false, 0, null, Array.Empty<ContourMicrojointSpec>()));
            if (ch.Points.Count > 0) { curX = ch.Points[^1].X; curY = ch.Points[^1].Y; }
        }

        // 2) CUT contours: classify Closed Outer vs Closed Inner Hole vs Open Cut
        var cutElems = elements.Where(e => e.Layer == "CUT").ToList();
        var rawCutItems = new List<RawCutLoop>();

        foreach (var c in cutElems.Where(e => e.Kind == ElementKind.Circle))
        {
            var sample = SampleCircleRing(c.X, c.Y, c.Radius);
            rawCutItems.Add(new RawCutLoop(true, true, c.X, c.Y, c.Radius, new List<(double X, double Y, double Bulge)>(), sample, Math.PI * c.Radius * c.Radius));
        }

        var cutChains = BuildChains(cutElems.Where(e => e.Kind is ElementKind.Line or ElementKind.Arc).ToList());
        foreach (var ch in cutChains)
        {
            if (ch.Points.Count < 2) continue;
            bool closedLoop = ch.Closed && (ch.Points.Count >= 3 || (ch.Points.Count == 2 && ch.Points.Any(pt => Math.Abs(pt.Bulge) > 1e-4)));
            if (closedLoop)
            {
                var ring = SamplePolyRing(ch.Points);
                double area = Math.Abs(Clipper.Area(ring)) / (Scale * Scale);
                rawCutItems.Add(new RawCutLoop(true, false, 0, 0, 0, ch.Points, ring, area));
            }
            else
            {
                rawCutItems.Add(new RawCutLoop(false, false, 0, 0, 0, ch.Points, new Path64(), 0));
            }
        }

        // Determine nesting depth of each closed loop: even depth (0, 2, ...) = Outer contour; odd depth (1, 3, ...) = Inner hole!
        var isOuterFlags = new bool[rawCutItems.Count];
        for (int i = 0; i < rawCutItems.Count; i++)
        {
            if (!rawCutItems[i].Closed) continue;
            int depth = 0;
            var probe = rawCutItems[i].SampledRing.Count > 0 ? rawCutItems[i].SampledRing[0] : new Point64(0, 0);
            for (int j = 0; j < rawCutItems.Count; j++)
            {
                if (i == j || !rawCutItems[j].Closed || rawCutItems[j].AreaMm2 <= rawCutItems[i].AreaMm2 * 1.001) continue;
                if (Clipper.PointInPolygon(probe, rawCutItems[j].SampledRing) == PointInPolygonResult.IsInside)
                    depth++;
            }
            isOuterFlags[i] = (depth % 2) == 0;
        }

        var overridden = new bool[rawCutItems.Count];
        if (ovr?.ContourOverrides is { Count: > 0 } overrides)
        {
            foreach (var ov in overrides)
            {
                if (ov.ContourIndex >= 0 && ov.ContourIndex < rawCutItems.Count && rawCutItems[ov.ContourIndex].Closed)
                {
                    isOuterFlags[ov.ContourIndex] = ov.IsOuter;
                    overridden[ov.ContourIndex] = true;
                }
            }
        }

        // Order CUT contours strictly: Inner Holes (smallest/nearest first) -> Open Cuts -> Outer Contours!
        var orderedIndices = Enumerable.Range(0, rawCutItems.Count)
            .OrderBy(idx => !rawCutItems[idx].Closed ? 1 : (isOuterFlags[idx] ? 2 : 0))
            .ThenBy(idx => rawCutItems[idx].AreaMm2)
            .ToArray();

        foreach (int idx in orderedIndices)
        {
            var item = rawCutItems[idx];
            bool isOuter = item.Closed && isOuterFlags[idx];
            double kerfVal = kerfOn && item.Closed ? (isOuter ? outerKerf : innerKerf) : 0.0;

            if (item.IsCircle)
            {
                // Pick entry angle facing curX,curY, or move Lead-In directly onto the manual microjoint if present
                double baseAng = Math.Atan2(curY - item.Cy, curX - item.Cx);
                if (baseAng < 0) baseAng += 2 * Math.PI;
                double posParam = baseAng;
                var customCircleMjs = FindCustomCircleMicrojoints(item.Cx, item.Cy, item.Radius, mjSize, customMj, mjLeadIn);
                if (customCircleMjs.Count > 0)
                    posParam = customCircleMjs[^1].PosParam;

                double entryX = item.Cx + item.Radius * Math.Cos(posParam);
                double entryY = item.Cy + item.Radius * Math.Sin(posParam);

                ContourLeadSpec? lead = null;
                bool canCircleLead = isOuter ? item.Radius >= 0.5 : item.Radius > leadLen * 1.25;
                if (leadStyle != CamLeadStyle.None && canCircleLead)
                {
                    double angRad = Math.Clamp(circleLeadAngDeg, 10, 90) * Math.PI / 180.0;
                    // Radial normal: outward for Outer, inward toward center for Hole
                    double nx = isOuter ? Math.Cos(posParam) : -Math.Cos(posParam);
                    double ny = isOuter ? Math.Sin(posParam) : -Math.Sin(posParam);
                    // Tangent along CW sweep
                    double tx = Math.Sin(posParam), ty = -Math.Cos(posParam);
                    double dirX = nx * Math.Sin(angRad) - tx * Math.Cos(angRad);
                    double dirY = ny * Math.Sin(angRad) - ty * Math.Cos(angRad);
                    double effLen = isOuter ? leadLen : Math.Min(leadLen, item.Radius * 0.75);
                    lead = new ContourLeadSpec(
                        leadStyle, posParam, angRad, effLen, leadArcR, overcut,
                        leadOutLen, Math.PI * 0.5,
                        entryX + dirX * effLen, entryY + dirY * effLen, entryX, entryY);
                }

                var mjs = BuildCircleMicrojoints(item.Cx, item.Cy, item.Radius, posParam, mjOn, mjSize, mjCount, mjSpacing, lead != null, customCircleMjs, mjLeadIn);
                result.Add(new PreparedCamContour("CUT", true, isOuter, true, item.Cx, item.Cy, item.Radius,
                    Array.Empty<(double, double, double)>(), kerfOn && item.Closed, kerfVal, lead, mjs)
                {
                    PlacementIndex = placementIndex,
                    ContourIndex = idx,
                    IsTypeOverridden = overridden[idx]
                });
                curX = entryX; curY = entryY;
            }
            else if (item.Closed)
            {
                // Canonicalize closed polyline to CW orientation (SignedArea < 0) matching CypCut Test_1.lxds convention!
                var pts = EnsureClockwise(item.Points);
                var customPolyMjs = FindCustomPolylineMicrojoints(pts, mjSize, customMj, mjLeadIn);
                var (segIdx, segT, entryX, entryY, outNx, outNy, tanX, tanY) = customPolyMjs.Count > 0
                    ? GetPolylineLeadPointAtParam(pts, customPolyMjs[^1].PosParam, isOuter)
                    : PickBestPolylineLeadPoint(pts, isOuter, curX, curY);
                double posParam = segIdx + segT;

                ContourLeadSpec? lead = null;
                if (leadStyle != CamLeadStyle.None)
                {
                    double angRad = Math.Clamp(leadAngDeg, 10, 90) * Math.PI / 180.0;
                    double dirX = outNx * Math.Sin(angRad) - tanX * Math.Cos(angRad);
                    double dirY = outNy * Math.Sin(angRad) - tanY * Math.Cos(angRad);
                    lead = new ContourLeadSpec(
                        leadStyle, posParam, angRad, leadLen, leadArcR, overcut,
                        leadOutLen, Math.PI * 0.5,
                        entryX + dirX * leadLen, entryY + dirY * leadLen, entryX, entryY);
                }

                var mjs = BuildPolylineMicrojoints(pts, posParam, mjOn, mjSize, mjCount, mjSpacing, lead != null, customPolyMjs, mjLeadIn);
                result.Add(new PreparedCamContour("CUT", true, isOuter, false, 0, 0, 0,
                    pts, kerfOn, kerfVal, lead, mjs)
                {
                    PlacementIndex = placementIndex,
                    ContourIndex = idx,
                    IsTypeOverridden = overridden[idx]
                });
                curX = entryX; curY = entryY;
            }
            else
            {
                result.Add(new PreparedCamContour("CUT", false, false, false, 0, 0, 0,
                    item.Points, false, 0, null, Array.Empty<ContourMicrojointSpec>())
                {
                    PlacementIndex = placementIndex,
                    ContourIndex = idx,
                    IsTypeOverridden = overridden[idx]
                });
                if (item.Points.Count > 0) { curX = item.Points[^1].X; curY = item.Points[^1].Y; }
            }
        }

        return result;
    }

    private static List<ContourMicrojointSpec> FindCustomCircleMicrojoints(
        double cx, double cy, double r, double mjSize,
        IReadOnlyList<CustomMicrojoint>? custom, bool mjLeadIn)
    {
        var list = new List<ContourMicrojointSpec>();
        if (custom == null) return list;
        foreach (var cm in custom)
        {
            double d = Math.Abs(Math.Sqrt((cm.WorldX - cx) * (cm.WorldX - cx) + (cm.WorldY - cy) * (cm.WorldY - cy)) - r);
            if (d <= 5.0)
            {
                double ang = Math.Atan2(cm.WorldY - cy, cm.WorldX - cx);
                if (ang < 0) ang += 2 * Math.PI;
                list.Add(new ContourMicrojointSpec(ang, cm.SizeMm > 0 ? cm.SizeMm : mjSize, cm.LeadIn ?? mjLeadIn, cx + r * Math.Cos(ang), cy + r * Math.Sin(ang)));
            }
        }
        return list;
    }

    private static List<ContourMicrojointSpec> BuildCircleMicrojoints(
        double cx, double cy, double r, double leadAngleRad,
        bool mjOn, double mjSize, int mjCount, double mjSpacing, bool hasLead,
        IReadOnlyList<ContourMicrojointSpec> customMatches, bool mjLeadIn)
    {
        var list = new List<ContourMicrojointSpec>(customMatches);
        double perim = 2 * Math.PI * r;
        if (!mjOn || perim <= mjSize * 3.0) return list;

        int count = mjSpacing > 5.0 ? Math.Max(1, (int)Math.Floor(perim / mjSpacing)) : mjCount;
        if (count <= customMatches.Count) return list;

        if (count == 1 && hasLead && customMatches.Count == 0)
        {
            double pos = (leadAngleRad - (mjSize * 0.5 / r) + 2 * Math.PI) % (2 * Math.PI);
            list.Add(new ContourMicrojointSpec(pos, mjSize, mjLeadIn, cx + r * Math.Cos(pos), cy + r * Math.Sin(pos)));
        }
        else
        {
            for (int k = 0; k < count; k++)
            {
                double ang = (leadAngleRad + 2 * Math.PI * (k + 0.5) / count) % (2 * Math.PI);
                list.Add(new ContourMicrojointSpec(ang, mjSize, mjLeadIn, cx + r * Math.Cos(ang), cy + r * Math.Sin(ang)));
            }
        }
        return list;
    }

    private static List<ContourMicrojointSpec> FindCustomPolylineMicrojoints(
        IReadOnlyList<(double X, double Y, double Bulge)> pts, double mjSize,
        IReadOnlyList<CustomMicrojoint>? custom, bool mjLeadIn)
    {
        var list = new List<ContourMicrojointSpec>();
        if (custom == null || pts.Count < 2) return list;
        foreach (var cm in custom)
        {
            if (TryProjectOntoClosedPoly(pts, cm.WorldX, cm.WorldY, 5.0, out double cPos, out double px, out double py))
                list.Add(new ContourMicrojointSpec(cPos, cm.SizeMm > 0 ? cm.SizeMm : mjSize, cm.LeadIn ?? mjLeadIn, px, py));
        }
        return list;
    }

    private static List<ContourMicrojointSpec> BuildPolylineMicrojoints(
        IReadOnlyList<(double X, double Y, double Bulge)> pts,
        double leadPosParam,
        bool mjOn, double mjSize, int mjCount, double mjSpacing, bool hasLead,
        IReadOnlyList<ContourMicrojointSpec> customMatches, bool mjLeadIn)
    {
        var list = new List<ContourMicrojointSpec>(customMatches);
        int n = pts.Count;
        if (n < 2) return list;

        var segLengths = new double[n];
        double perim = 0;
        for (int i = 0; i < n; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            double chord = Dist(a.X, a.Y, b.X, b.Y);
            if (Math.Abs(a.Bulge) > 1e-6 && chord > 1e-6)
            {
                double theta = 4.0 * Math.Atan(Math.Abs(a.Bulge));
                double rad = chord / (2.0 * Math.Sin(theta * 0.5));
                segLengths[i] = Math.Abs(rad * theta);
            }
            else
            {
                segLengths[i] = chord;
            }
            perim += segLengths[i];
        }

        if (!mjOn || perim <= mjSize * 3.0) return list;
        int count = mjSpacing > 5.0 ? Math.Max(1, (int)Math.Floor(perim / mjSpacing)) : mjCount;
        if (count <= customMatches.Count) return list;

        if (count == 1 && hasLead && customMatches.Count == 0)
        {
            int sIdx = Math.Clamp((int)Math.Floor(leadPosParam), 0, n - 1);
            double frac = leadPosParam - sIdx;
            double dt = segLengths[sIdx] > 1e-3 ? Math.Min(0.15, (mjSize * 0.5) / segLengths[sIdx]) : 0.01;
            double mPos = sIdx + Math.Max(0.02, frac - dt);
            var (mx, my) = EvalPolyPoint(pts, mPos);
            list.Add(new ContourMicrojointSpec(mPos, mjSize, mjLeadIn, mx, my));
        }
        else
        {
            // Place evenly by arc-length around perimeter starting offset from leadPosParam
            double startDist = ParamToDistance(segLengths, leadPosParam);
            for (int k = 0; k < count; k++)
            {
                double targetDist = (startDist + perim * (k + 0.5) / count) % perim;
                double mPos = DistanceToParam(segLengths, targetDist);
                var (mx, my) = EvalPolyPoint(pts, mPos);
                list.Add(new ContourMicrojointSpec(mPos, mjSize, mjLeadIn, mx, my));
            }
        }
        return list;
    }

    private static bool TryProjectOntoClosedPoly(
        IReadOnlyList<(double X, double Y, double Bulge)> pts,
        double wx, double wy, double tol,
        out double posParam, out double projX, out double projY)
    {
        posParam = 0; projX = 0; projY = 0;
        double bestD = tol;
        bool found = false;
        int n = pts.Count;
        for (int i = 0; i < n; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            double dx = b.X - a.X, dy = b.Y - a.Y, l2 = dx * dx + dy * dy;
            double t = l2 > 1e-12 ? Math.Clamp(((wx - a.X) * dx + (wy - a.Y) * dy) / l2, 0.02, 0.98) : 0.5;
            var (px, py) = EvalSegmentPoint(a, b, t);
            double d = Dist(wx, wy, px, py);
            if (d <= bestD)
            {
                bestD = d; posParam = i + t; projX = px; projY = py; found = true;
            }
        }
        return found;
    }

    private static double ParamToDistance(double[] segLengths, double posParam)
    {
        int n = segLengths.Length;
        int idx = Math.Clamp((int)Math.Floor(posParam), 0, n - 1);
        double d = 0;
        for (int i = 0; i < idx; i++) d += segLengths[i];
        return d + (posParam - idx) * segLengths[idx];
    }

    private static double DistanceToParam(double[] segLengths, double dist)
    {
        double acc = 0;
        for (int i = 0; i < segLengths.Length; i++)
        {
            double len = segLengths[i];
            if (dist <= acc + len || i == segLengths.Length - 1)
            {
                double t = len > 1e-6 ? Math.Clamp((dist - acc) / len, 0.05, 0.95) : 0.5;
                return i + t;
            }
            acc += len;
        }
        return 0.5;
    }

    private static (double X, double Y) EvalPolyPoint(IReadOnlyList<(double X, double Y, double Bulge)> pts, double posParam)
    {
        int n = pts.Count;
        int idx = ((int)Math.Floor(posParam) % n + n) % n;
        double t = Math.Clamp(posParam - Math.Floor(posParam), 0.0, 1.0);
        return EvalSegmentPoint(pts[idx], pts[(idx + 1) % n], t);
    }

    private static (double X, double Y) EvalSegmentPoint((double X, double Y, double Bulge) a, (double X, double Y, double Bulge) b, double t)
    {
        if (Math.Abs(a.Bulge) <= 1e-6)
            return (a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

        double dx = b.X - a.X, dy = b.Y - a.Y;
        double chord = Math.Sqrt(dx * dx + dy * dy);
        if (chord <= 1e-9) return (a.X, a.Y);
        double sweep = 4.0 * Math.Atan(a.Bulge);
        double radius = chord / (2.0 * Math.Sin(Math.Abs(sweep) * 0.5));
        double sagitta = a.Bulge * chord * 0.5;
        double mx = (a.X + b.X) * 0.5, my = (a.Y + b.Y) * 0.5;
        double nx = -dy / chord, ny = dx / chord;
        double distToCenter = (chord * 0.5) * (1.0 - a.Bulge * a.Bulge) / (2.0 * a.Bulge);
        double cx = mx + nx * distToCenter, cy = my + ny * distToCenter;
        double startAng = Math.Atan2(a.Y - cy, a.X - cx);
        double curAng = startAng + sweep * t;
        _ = sagitta;
        return (cx + radius * Math.Cos(curAng), cy + radius * Math.Sin(curAng));
    }

    private static (int SegIdx, double SegT, double X, double Y, double ScrapNx, double ScrapNy, double TanX, double TanY) GetPolylineLeadPointAtParam(
        IReadOnlyList<(double X, double Y, double Bulge)> cwPts,
        double posParam,
        bool isOuter)
    {
        int n = cwPts.Count;
        int sIdx = ((int)Math.Floor(posParam) % n + n) % n;
        double segT = Math.Clamp(posParam - Math.Floor(posParam), 0.02, 0.98);
        var sa = cwPts[sIdx];
        var sb = cwPts[(sIdx + 1) % n];
        var (ex, ey) = EvalSegmentPoint(sa, sb, segT);
        double dx = sb.X - sa.X, dy = sb.Y - sa.Y;
        double dlen = Math.Max(1e-6, Math.Sqrt(dx * dx + dy * dy));
        double tx = dx / dlen, ty = dy / dlen;
        double scrapNx = isOuter ? -ty : ty;
        double scrapNy = isOuter ? tx : -tx;
        return (sIdx, segT, ex, ey, scrapNx, scrapNy, tx, ty);
    }

    private static (int SegIdx, double SegT, double X, double Y, double ScrapNx, double ScrapNy, double TanX, double TanY) PickBestPolylineLeadPoint(
        IReadOnlyList<(double X, double Y, double Bulge)> cwPts,
        bool isOuter,
        double refX,
        double refY,
        IReadOnlyList<IReadOnlyList<(double X, double Y, double Bulge)>>? excludedRings = null)
    {
        int n = cwPts.Count;
        int bestIdx = 0;
        double bestScore = double.NegativeInfinity;

        for (int i = 0; i < n; i++)
        {
            var a = cwPts[i];
            var b = cwPts[(i + 1) % n];
            double len = Dist(a.X, a.Y, b.X, b.Y);
            if (len < 0.5) continue;
            if (excludedRings != null && excludedRings.Any(r => IsSharedStraightSegment(a, b, r))) continue;
            var (mx, my) = EvalSegmentPoint(a, b, 0.5);
            double straightBonus = Math.Abs(a.Bulge) < 1e-4 ? 1.35 : 0.75;
            double travelPenalty = Dist(mx, my, refX, refY) * 0.04;
            double score = Math.Min(len, 120.0) * straightBonus - travelPenalty;
            if (score > bestScore) { bestScore = score; bestIdx = i; }
        }

        var sa = cwPts[bestIdx];
        var sb = cwPts[(bestIdx + 1) % n];
        var (ex, ey) = EvalSegmentPoint(sa, sb, 0.5);
        double dx = sb.X - sa.X, dy = sb.Y - sa.Y;
        double dlen = Math.Max(1e-6, Math.Sqrt(dx * dx + dy * dy));
        double tx = dx / dlen, ty = dy / dlen;
        // For a CW ring in Cartesian (X right, Y up):
        // Left normal (-ty, tx) points OUTSIDE the ring; Right normal (ty, -tx) points INSIDE the ring!
        double scrapNx = isOuter ? -ty : ty;
        double scrapNy = isOuter ? tx : -tx;
        return (bestIdx, 0.5, ex, ey, scrapNx, scrapNy, tx, ty);
    }


    private static bool IsSharedStraightSegment(
        (double X, double Y, double Bulge) a,
        (double X, double Y, double Bulge) b,
        IReadOnlyList<(double X, double Y, double Bulge)> other)
    {
        if (Math.Abs(a.Bulge) > 1e-9 || other.Count < 2) return false;
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-6) return false;
        double ux = dx / len, uy = dy / len;
        for (int j = 0; j < other.Count; j++)
        {
            var c = other[j]; var d = other[(j + 1) % other.Count];
            if (Math.Abs(c.Bulge) > 1e-9) continue;
            double d1 = Math.Abs((c.X - a.X) * uy - (c.Y - a.Y) * ux);
            double d2 = Math.Abs((d.X - a.X) * uy - (d.Y - a.Y) * ux);
            if (d1 > CoedgeCam.SharedTolMm || d2 > CoedgeCam.SharedTolMm) continue;
            double t1 = ((c.X - a.X) * ux + (c.Y - a.Y) * uy) / len;
            double t2 = ((d.X - a.X) * ux + (d.Y - a.Y) * uy) / len;
            double overlap = Math.Min(1, Math.Max(t1, t2)) - Math.Max(0, Math.Min(t1, t2));
            if (overlap * len > 0.05) return true;
        }
        return false;
    }

    public static List<(double X, double Y, double Bulge)> EnsureClockwise(IReadOnlyList<(double X, double Y, double Bulge)> pts)
    {
        double area2 = 0;
        int n = pts.Count;
        for (int i = 0; i < n; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            area2 += a.X * b.Y - b.X * a.Y;
        }
        if (area2 < -1e-6 || (Math.Abs(area2) <= 1e-6 && pts.Sum(pt => pt.Bulge) <= 0)) return pts.ToList();

        // Reverse closed polyline with bulge: reversed vertex order [0, n-1, n-2, ..., 1],
        // where segment from rev[k] to rev[k+1] corresponds to old segment reversed (negated bulge!)
        var rev = new List<(double X, double Y, double Bulge)>(n);
        for (int k = 0; k < n; k++)
        {
            int curOld = (n - k) % n;
            int prevOld = (curOld - 1 + n) % n;
            rev.Add((pts[curOld].X, pts[curOld].Y, -pts[prevOld].Bulge));
        }
        return rev;
    }

    /// <summary>
    /// Samples a prepared CAM contour into an ordered list of (X, Y) points starting at Lead.PosParam
    /// and following the exact cutting direction (CW for circles/normal closed loops, CCW for Coedge).
    /// </summary>
    public static List<(double X, double Y)> SampleContourPath(PreparedCamContour c)
    {
        var pts = new List<(double X, double Y)>();
        if (c.IsCircle)
        {
            double startAng = c.Lead?.PosParam ?? 0.0;
            const int steps = 40;
            // CW sweep (-2*PI) matching CypCut circle direction
            for (int k = 0; k <= steps; k++)
            {
                double ang = startAng - (2.0 * Math.PI * k / steps);
                pts.Add((c.CircleX + c.CircleRadius * Math.Cos(ang), c.CircleY + c.CircleRadius * Math.Sin(ang)));
            }
            return pts;
        }

        int n = c.PolyPoints.Count;
        if (n < 2) return pts;

        if (!c.IsClosed)
        {
            for (int i = 0; i < n - 1; i++)
                AppendSegmentPoints(pts, c.PolyPoints[i], c.PolyPoints[i + 1], 0.0, 1.0, i == 0);
            return pts;
        }

        double pos = c.Lead?.PosParam ?? 0.0;
        int startSeg = ((int)Math.Floor(pos) % n + n) % n;
        double startT = Math.Clamp(pos - Math.Floor(pos), 0.0, 1.0);

        if (startT < 1.0 - 1e-6)
            AppendSegmentPoints(pts, c.PolyPoints[startSeg], c.PolyPoints[(startSeg + 1) % n], startT, 1.0, includeStart: true);
        for (int off = 1; off < n; off++)
        {
            int si = (startSeg + off) % n;
            AppendSegmentPoints(pts, c.PolyPoints[si], c.PolyPoints[(si + 1) % n], 0.0, 1.0, includeStart: pts.Count == 0);
        }
        if (startT > 1e-6)
            AppendSegmentPoints(pts, c.PolyPoints[startSeg], c.PolyPoints[(startSeg + 1) % n], 0.0, startT, includeStart: pts.Count == 0);
        return pts;
    }

    private static void AppendSegmentPoints(
        List<(double X, double Y)> dest,
        (double X, double Y, double Bulge) a,
        (double X, double Y, double Bulge) b,
        double t0,
        double t1,
        bool includeStart)
    {
        if (Math.Abs(a.Bulge) <= 1e-5)
        {
            if (includeStart) dest.Add(EvalSegmentPoint(a, b, t0));
            dest.Add(EvalSegmentPoint(a, b, t1));
            return;
        }
        double sweep = Math.Abs(4.0 * Math.Atan(a.Bulge)) * Math.Abs(t1 - t0);
        int segs = Math.Clamp((int)Math.Ceiling(sweep / (Math.PI / 12.0)), 2, 24);
        for (int s = includeStart ? 0 : 1; s <= segs; s++)
        {
            double t = t0 + (t1 - t0) * s / segs;
            dest.Add(EvalSegmentPoint(a, b, t));
        }
    }

    private static (double X, double Y) GetContourEntryPoint(PreparedCamContour c)
    {
        if (c.Lead != null) return (c.Lead.EntryX, c.Lead.EntryY);
        if (c.IsCircle) return (c.CircleX + c.CircleRadius, c.CircleY);
        if (c.PolyPoints.Count > 0) return (c.PolyPoints[0].X, c.PolyPoints[0].Y);
        return (0, 0);
    }

    private static string SanitizeBlockName(string rawName, int fallbackIndex)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return $"Part_{fallbackIndex}";
        var sb = new System.Text.StringBuilder(rawName.Length);
        foreach (char ch in rawName)
        {
            if (char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' or '(' or ')')
                sb.Append(ch);
            else if (ch == ' ')
                sb.Append('_');
        }
        return sb.Length > 0 ? sb.ToString() : $"Part_{fallbackIndex}";
    }

    private sealed record RawCutLoop(
        bool Closed,
        bool IsCircle,
        double Cx,
        double Cy,
        double Radius,
        List<(double X, double Y, double Bulge)> Points,
        Path64 SampledRing,
        double AreaMm2);

    private static Path64 SampleCircleRing(double cx, double cy, double r)
    {
        int steps = 36;
        var p = new Path64(steps);
        for (int i = 0; i < steps; i++)
        {
            double a = 2 * Math.PI * i / steps;
            p.Add(new Point64((long)Math.Round((cx + r * Math.Cos(a)) * Scale), (long)Math.Round((cy + r * Math.Sin(a)) * Scale)));
        }
        return p;
    }

    private static Path64 SamplePolyRing(IReadOnlyList<(double X, double Y, double Bulge)> pts)
    {
        var p = new Path64(pts.Count * 2);
        int n = pts.Count;
        for (int i = 0; i < n; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            p.Add(new Point64((long)Math.Round(a.X * Scale), (long)Math.Round(a.Y * Scale)));
            if (Math.Abs(a.Bulge) > 1e-4)
            {
                for (int s = 1; s <= 5; s++)
                {
                    var (mx, my) = EvalSegmentPoint(a, b, s / 6.0);
                    p.Add(new Point64((long)Math.Round(mx * Scale), (long)Math.Round(my * Scale)));
                }
            }
        }
        return p;
    }

    public static List<(string Layer, bool Closed, List<(double X, double Y, double Bulge)> Points)> BuildChains(List<DxfElement> elements)
    {
        var result = new List<(string Layer, bool Closed, List<(double X, double Y, double Bulge)> Points)>();
        var rawSegs = new List<(string Layer, double SX, double SY, double EX, double EY, double Bulge)>(elements.Count);

        foreach (var e in elements)
        {
            if (e.Kind == ElementKind.Line)
            {
                if (!double.IsFinite(e.X) || !double.IsFinite(e.Y) || !double.IsFinite(e.X2) || !double.IsFinite(e.Y2)) continue;
                if (Dist(e.X, e.Y, e.X2, e.Y2) < 1e-4) continue;
                rawSegs.Add((e.Layer, e.X, e.Y, e.X2, e.Y2, 0.0));
            }
            else if (e.Kind == ElementKind.Arc)
            {
                if (!double.IsFinite(e.X) || !double.IsFinite(e.Y) || !double.IsFinite(e.Radius) || e.Radius <= 1e-4 ||
                    !double.IsFinite(e.StartDegrees) || !double.IsFinite(e.SweepDegrees) || Math.Abs(e.SweepDegrees) <= 1e-4)
                    continue;
                if (Math.Abs(e.SweepDegrees) >= 359.0)
                {
                    double halfSweep = e.SweepDegrees * 0.5;
                    double a0 = e.StartDegrees * Math.PI / 180.0;
                    double a1 = (e.StartDegrees + halfSweep) * Math.PI / 180.0;
                    double a2 = (e.StartDegrees + e.SweepDegrees) * Math.PI / 180.0;
                    double b = Math.Tan(halfSweep * Math.PI / 180.0 / 4.0);
                    if (!double.IsFinite(b)) continue;
                    double p0x = e.X + e.Radius * Math.Cos(a0), p0y = e.Y + e.Radius * Math.Sin(a0);
                    double p1x = e.X + e.Radius * Math.Cos(a1), p1y = e.Y + e.Radius * Math.Sin(a1);
                    double p2x = e.X + e.Radius * Math.Cos(a2), p2y = e.Y + e.Radius * Math.Sin(a2);
                    rawSegs.Add((e.Layer, p0x, p0y, p1x, p1y, b));
                    rawSegs.Add((e.Layer, p1x, p1y, p2x, p2y, b));
                }
                else
                {
                    double a0 = e.StartDegrees * Math.PI / 180.0;
                    double a1 = (e.StartDegrees + e.SweepDegrees) * Math.PI / 180.0;
                    double b = Math.Tan(e.SweepDegrees * Math.PI / 180.0 / 4.0);
                    if (!double.IsFinite(b)) continue;
                    rawSegs.Add((e.Layer,
                        e.X + e.Radius * Math.Cos(a0), e.Y + e.Radius * Math.Sin(a0),
                        e.X + e.Radius * Math.Cos(a1), e.Y + e.Radius * Math.Sin(a1),
                        b));
                }
            }
        }

        var used = new bool[rawSegs.Count];
        static bool Near((double X, double Y) a, (double X, double Y) b) =>
            Math.Abs(a.X - b.X) < 0.05 && Math.Abs(a.Y - b.Y) < 0.05;

        for (int i = 0; i < rawSegs.Count; i++)
        {
            if (used[i]) continue;
            used[i] = true;
            var first = rawSegs[i];
            var segs = new List<(double SX, double SY, double EX, double EY, double Bulge)>
            {
                (first.SX, first.SY, first.EX, first.EY, first.Bulge)
            };

            bool grew = true;
            while (grew)
            {
                grew = false;
                var curEnd = (segs[^1].EX, segs[^1].EY);
                for (int j = 0; j < rawSegs.Count; j++)
                {
                    if (used[j] || rawSegs[j].Layer != first.Layer) continue;
                    var sj = rawSegs[j];
                    if (Near(curEnd, (sj.SX, sj.SY)))
                    {
                        segs.Add((sj.SX, sj.SY, sj.EX, sj.EY, sj.Bulge));
                        used[j] = true; grew = true; break;
                    }
                    if (Near(curEnd, (sj.EX, sj.EY)))
                    {
                        segs.Add((sj.EX, sj.EY, sj.SX, sj.SY, -sj.Bulge));
                        used[j] = true; grew = true; break;
                    }
                }
                if (grew) continue;

                var curStart = (segs[0].SX, segs[0].SY);
                if (segs.Count >= 2 && Near(curStart, (segs[^1].EX, segs[^1].EY))) break;
                for (int j = 0; j < rawSegs.Count; j++)
                {
                    if (used[j] || rawSegs[j].Layer != first.Layer) continue;
                    var sj = rawSegs[j];
                    if (Near(curStart, (sj.EX, sj.EY)))
                    {
                        segs.Insert(0, (sj.SX, sj.SY, sj.EX, sj.EY, sj.Bulge));
                        used[j] = true; grew = true; break;
                    }
                    if (Near(curStart, (sj.SX, sj.SY)))
                    {
                        segs.Insert(0, (sj.EX, sj.EY, sj.SX, sj.SY, -sj.Bulge));
                        used[j] = true; grew = true; break;
                    }
                }
            }

            bool closed = segs.Count >= 2 && Near((segs[0].SX, segs[0].SY), (segs[^1].EX, segs[^1].EY));
            var pts = new List<(double X, double Y, double Bulge)>(segs.Count + 1);
            foreach (var s in segs)
                pts.Add((s.SX, s.SY, s.Bulge));
            if (!closed)
                pts.Add((segs[^1].EX, segs[^1].EY, 0.0));
            if (pts.Count >= 2)
                result.Add((first.Layer, closed, pts));
        }
        return result;
    }
}

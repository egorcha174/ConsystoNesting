using System.Collections.Concurrent;
using System.Diagnostics;
using Clipper2Lib;

namespace Consysto.Nesting.Core;

/// <summary>
/// Big-Parts-First contour nesting engine:
/// 1. Packs the largest/most concave parts ("skeleton") first using exact Clipper2 NFP
///    and internal/inter-part cavities across parallel worker strategies.
/// 2. Packs medium and small parts into the remaining sheet voids, holes, and tunnels.
/// 3. Validates every winning layout with LayoutSafety.ValidateAll.
/// </summary>
public static class SkeletonContourPacker
{
    private const double Scale = NestingPolygonGeometry.Scale;
    private const double GuardMm = 0.16;

    private readonly record struct Item(
        PartDefinition Part,
        int InstanceIndex,
        double MaterialAreaMm2,
        double BoundsAreaMm2,
        double CavityAreaMm2,
        double MaxDimMm);

    private sealed record ShapeInfo(NestingShape Shape, Paths64 Proxy, Paths64 Inflated, Path64 Simplified);

    private sealed class PlacedItem
    {
        public NestingPlacement Placement;
        public NestingShape Shape;
        public Paths64 World;
        public Paths64 Inflated;
        public Bounds2D Box;

        public PlacedItem(NestingPlacement placement, NestingShape shape, Paths64 world, Paths64 inflated, Bounds2D box)
        {
            Placement = placement;
            Shape = shape;
            World = world;
            Inflated = inflated;
            Box = box;
        }
    }

    public static NestingResult? TryPack(
        IReadOnlyList<PartDefinition> parts,
        NestingOptions options,
        TimeSpan budget,
        int rotationStep = 90,
        Action<string>? report = null,
        CancellationToken cancellationToken = default)
    {
        if (parts.Count == 0 || budget <= TimeSpan.Zero) return null;
        var sw = Stopwatch.StartNew();

        var shapeCache = new Dictionary<(PartDefinition, long, bool), ShapeInfo>(PartTupleComparers.PartLongBool);
        double inflateDist = (options.GapMm + GuardMm) * Scale;

        var items = new List<Item>();
        foreach (var part in parts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var partAngles = AdaptiveAngleHelper.GetCoarseAngles(part, rotationStep);
            ShapeInfo? baseInfo = null;
            foreach (double ang in partAngles)
            foreach (bool mir in part.AllowAutoMirror ? new[] { false, true } : new[] { false })
            {
                long aKey = (long)Math.Round(PlacementGeometry.Normalize(ang) * 100);
                if (shapeCache.ContainsKey((part, aKey, mir))) continue;
                try
                {
                    var sh = NestingPolygonGeometry.Build(part, ang, mir);
                    var proxy = NestingPolygonGeometry.BuildNfpProxy(part, ang, mir, maxVerts: 88, outwardGuardMm: 0.22, minHoleAreaMm2: 150.0);
                    var inf = Clipper.InflatePaths(proxy, inflateDist, JoinType.Miter, EndType.Polygon);
                    var simp = NestingPolygonGeometry.BuildOuterProxy(part, ang, mir, maxVerts: 64);
                    var info = new ShapeInfo(sh, proxy, inf, simp);
                    shapeCache[(part, aKey, mir)] = info;
                    if (Math.Abs(ang) < 1e-6 && !mir) baseInfo = info;
                }
                catch
                {
                    return null;
                }
            }
            if (baseInfo == null) return null;
            double bArea = baseInfo.Shape.Bounds.Width * baseInfo.Shape.Bounds.Height;
            double cavArea = Math.Max(0, bArea - baseInfo.Shape.MaterialAreaMm2);
            double maxDim = Math.Max(baseInfo.Shape.Bounds.Width, baseInfo.Shape.Bounds.Height);
            for (int q = 1; q <= part.Quantity; q++)
                items.Add(new Item(part, q, baseInfo.Shape.MaterialAreaMm2, bArea, cavArea, maxDim));
        }

        // Prune redundant orientations for near-rectangular parts (fill >= 0.96 -> 0/90 unmirrored only)
        foreach (var part in parts)
        {
            if (!shapeCache.TryGetValue((part, 0, false), out var bInfo)) continue;
            double bArea = bInfo.Shape.Bounds.Width * bInfo.Shape.Bounds.Height;
            if (bInfo.Shape.MaterialAreaMm2 >= bArea * 0.96)
            {
                foreach (var kvp in shapeCache.Keys.Where(k => ReferenceEquals(k.Item1, part)).ToArray())
                {
                    if ((kvp.Item2 == 0 || kvp.Item2 == 9000) && !kvp.Item3) continue;
                    shapeCache.Remove(kvp);
                }
            }
        }

        if (items.Count < 4) return null;

        // Partition into Large Skeleton vs Small Fillers
        var sortedBySize = items.OrderByDescending(x => x.BoundsAreaMm2)
            .ThenByDescending(x => x.MaxDimMm)
            .ToList();
        int maxSkel = items.Count <= 45 ? 9 : Math.Clamp(items.Count / 5, 16, 26);
        int largeCount = sortedBySize.Count(x => x.BoundsAreaMm2 >= 45_000 || x.MaxDimMm >= 400);
        largeCount = Math.Clamp(largeCount, Math.Min(items.Count, 6), Math.Min(items.Count, maxSkel));

        var largeItems = sortedBySize.Take(largeCount).ToList();
        var smallItems = sortedBySize.Skip(largeCount).ToList();

        report?.Invoke(CoreLoc.T($"Крупно-контурный скелет: {largeItems.Count} крупных + {smallItems.Count} мелких деталей...", $"Macro-contour skeleton: {largeItems.Count} large + {smallItems.Count} small parts..."));

        // Shared NFP cache across all workers avoids recomputing the same Minkowski sums 10x
        var sharedNfpCache = new ConcurrentDictionary<(NestingShape, NestingShape), NestPoint[]>();

        // Phase 1: Parallel skeleton search for large parts with diverse geometric strategies
        int workerCount = Math.Clamp(Environment.ProcessorCount / 2, 4, 12);
        var skeletons = new ConcurrentBag<(List<List<PlacedItem>> Sheets, double Score, int Strategy)>();

        Parallel.For(0, workerCount, new ParallelOptions { CancellationToken = cancellationToken }, workerId =>
        {
            if (sw.Elapsed >= budget * 0.65 && skeletons.Count > 0) return;
            var rng = new Random(9187 + workerId * 7919);
            var orderedLarge = OrderLarge(largeItems, workerId, rng);
            int strat = workerId % 5;
            var placedSheets = PackContourSequence(
                orderedLarge, null, shapeCache, rotationStep, options,
                strategy: strat,
                useNfp: true,
                nfpCache: sharedNfpCache,
                deadline: skeletons.IsEmpty ? budget * 0.85 : budget * 0.65,
                sw: sw,
                token: cancellationToken,
                compactAngles: rotationStep < 90 && workerId % 3 == 0);

            if (placedSheets == null)
            {
                if (Environment.GetEnvironmentVariable("CONSYSTO_NEST_DIAG") == "1")
                    Console.Error.WriteLine($"[skel-p1] worker={workerId} strat={strat} NULL");
                return;
            }
            double score = ScoreSkeleton(placedSheets, options);
            skeletons.Add((placedSheets, score, strat));
        });

        var topSkeletons = skeletons
            .OrderBy(s => s.Score)
            .ToList();

        if (topSkeletons.Count == 0) return null;

        // Phase 2: Fill medium/small parts into the best skeletons in parallel
        var completed = new ConcurrentBag<(NestingResult Layout, double Score)>();
        Parallel.ForEach(topSkeletons, new ParallelOptions { CancellationToken = cancellationToken }, skel =>
        {
            if (sw.Elapsed >= budget && !completed.IsEmpty) return;
            var cloned = CloneSheets(skel.Sheets);

            // Order small items: medium concave/long strips first, tiny pieces last
            var orderedSmall = smallItems
                .OrderByDescending(x => x.MaxDimMm >= 180 ? x.MaxDimMm * 1000 + x.MaterialAreaMm2 : x.MaterialAreaMm2)
                .ToList();

            var finalSheets = PackContourSequence(
                orderedSmall, cloned, shapeCache, rotationStep, options,
                strategy: skel.Strategy,
                useNfp: false,
                nfpCache: sharedNfpCache,
                deadline: budget,
                sw: sw,
                token: cancellationToken);

            if (finalSheets == null)
            {
                if (Environment.GetEnvironmentVariable("CONSYSTO_NEST_DIAG") == "1")
                    Console.Error.WriteLine($"[skel-p2] strat={skel.Strategy} NULL");
                return;
            }

            var result = ToNestingResult(finalSheets, options);
            if (!LayoutSafety.ValidateAll(result, out var valReason))
            {
                if (Environment.GetEnvironmentVariable("CONSYSTO_NEST_DIAG") == "1")
                {
                    Console.Error.WriteLine($"[skel-val] strat={skel.Strategy} FAIL: {valReason}");
                    foreach (var p in result.Sheets[0].Placements.Where(p => p.Part.Name.Contains("001") || p.Part.Name.Contains("039") || p.Part.Name.Contains("017")))
                    {
                        var b = PlacementGeometry.PlacedCutBounds(p);
                        Console.Error.WriteLine($"   {p.Part.Name} ({b.MinX:0.0},{b.MinY:0.0})..({b.MaxX:0.0},{b.MaxY:0.0}) a={p.RotationDegrees} mir={p.Mirrored}");
                    }
                }
                return;
            }

            double score = NestingQuality.Score(result);
            double freeSq = result.Sheets.Count == 1
                ? RemnantOrientationRefiner.EstimateLargestFreeRectangleMm2(result.Sheets[0], options)
                : 0;
            if (result.Sheets.Count == 1)
                score -= freeSq * 280;
            if (Environment.GetEnvironmentVariable("CONSYSTO_NEST_DIAG") == "1")
            {
                var q = NestingQuality.Measure(result);
                double mx = result.Sheets.Max(s => s.Placements.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxX));
                double my = result.Sheets.Max(s => s.Placements.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxY));
                Console.Error.WriteLine($"[skel] strat={skel.Strategy} sh={result.Sheets.Count} mx={mx:0} my={my:0} edge={q.LargestCleanEdgeRemnantMm2/1e6:0.000} sq={freeSq/1e6:0.000} score={score:0}");
            }
            completed.Add((result, score));
        });

        var best = completed.OrderBy(c => c.Score).FirstOrDefault();
        return best.Layout;
    }

    private static List<List<PlacedItem>>? PackContourSequence(
        List<Item> sequence,
        List<List<PlacedItem>>? initialSheets,
        Dictionary<(PartDefinition, long, bool), ShapeInfo> shapeCache,
        int rotationStep,
        NestingOptions options,
        int strategy,
        bool useNfp,
        ConcurrentDictionary<(NestingShape, NestingShape), NestPoint[]> nfpCache,
        TimeSpan deadline,
        Stopwatch sw,
        CancellationToken token,
        bool compactAngles = false)
    {
        var sheets = initialSheets ?? new List<List<PlacedItem>>();
        double minMargin = options.MarginMm;
        double maxSheetX = options.SheetWidthMm - options.MarginMm;
        double maxSheetY = options.SheetHeightMm - options.MarginMm;

        // Cache sheet void regions per sheet; for fast filler phase only refresh periodically
        var sheetVoidCandidates = new Dictionary<int, List<NestPoint>>();
        var sheetVoidAddCount = new Dictionary<int, int>();

        foreach (var item in sequence)
        {
            token.ThrowIfCancellationRequested();
            if (sw.Elapsed >= deadline) return null;

            bool placed = false;
            for (int si = 0; si <= sheets.Count; si++)
            {
                if (sw.Elapsed >= deadline) return null;
                if (si == sheets.Count)
                {
                    sheets.Add(new List<PlacedItem>());
                    sheetVoidCandidates.Remove(si);
                    sheetVoidAddCount.Remove(si);
                }

                var existing = sheets[si];
                if (!sheetVoidCandidates.TryGetValue(si, out var voidPts))
                {
                    voidPts = ComputeSheetVoidAnchors(existing, options);
                    sheetVoidCandidates[si] = voidPts;
                    sheetVoidAddCount[si] = 0;
                }

                NestingPlacement? bestPlacement = null;
                ShapeInfo? bestInfo = null;
                double bestCandScore = double.PositiveInfinity;

                double curMaxX = existing.Count == 0 ? minMargin : existing.Max(p => p.Box.MaxX);
                double curMaxY = existing.Count == 0 ? minMargin : existing.Max(p => p.Box.MaxY);
                bool itemUseNfp = useNfp || (item.MaterialAreaMm2 < item.BoundsAreaMm2 * 0.92 && item.MaxDimMm >= 80);

                var itemAngles = compactAngles
                    ? AdaptiveAngleHelper.GetCompactCoarseAngles(item.Part, rotationStep)
                    : AdaptiveAngleHelper.GetCoarseAngles(item.Part, rotationStep);
                foreach (double ang in itemAngles)
                foreach (bool mir in item.Part.AllowAutoMirror ? new[] { false, true } : new[] { false })
                {
                    token.ThrowIfCancellationRequested();
                    if (sw.Elapsed >= deadline) return null;
                    long aKey = (long)Math.Round(PlacementGeometry.Normalize(ang) * 100);
                    if (!shapeCache.TryGetValue((item.Part, aKey, mir), out var info)) continue;
                    var sh = info.Shape;
                    if (sh.Bounds.Width > maxSheetX - minMargin + 1e-6 ||
                        sh.Bounds.Height > maxSheetY - minMargin + 1e-6)
                        continue;

                    var candPts = GenerateCandidatePositions(sh, info.Simplified, existing, voidPts, options, itemUseNfp, nfpCache, sw, deadline, token);
                    foreach (var pt in candPts)
                    {
                        token.ThrowIfCancellationRequested();
                        if (sw.Elapsed >= deadline) return null;
                        double x = pt.X, y = pt.Y;
                        if (x < minMargin - 1e-6 || y < minMargin - 1e-6 ||
                            x + sh.Bounds.Width > maxSheetX + 1e-6 ||
                            y + sh.Bounds.Height > maxSheetY + 1e-6)
                            continue;

                        double candMaxX = Math.Max(curMaxX, x + sh.Bounds.Width);
                        double candMaxY = Math.Max(curMaxY, y + sh.Bounds.Height);
                        double candScore = strategy switch
                        {
                            // 0: Horizontal bands (prefer laying parts wide/low so multiple rows stack in Y)
                            0 => (y + sh.Bounds.Height) * 10000 + x * 12 + sh.Bounds.Height * 50 + candMaxX,
                            // 1: Vertical strips (minimize X frontier)
                            1 => candMaxX * 10000 + y * 20 + x * 5 + candMaxY,
                            // 2: Bottom-left balanced envelope
                            2 => candMaxX * candMaxY + x * 12 + y * 5,
                            // 3: Low-Y + tight envelope (prefer horizontal orientation first)
                            3 => candMaxY * 10000 + candMaxX * 15 + (sh.Bounds.Height > sh.Bounds.Width ? 5000 : 0) + x,
                            // 4: L-corner hugger (keep top-right quadrant open as a square-ish remnant)
                            _ => (x + sh.Bounds.Width) * (y + sh.Bounds.Height) * 2.0 + x * 40 + y * 40
                        };

                        if (candScore >= bestCandScore) continue;

                        if (!FitsFast(sh, info.Proxy, x, y, existing, options)) continue;

                        bestCandScore = candScore;
                        bestPlacement = new NestingPlacement(item.Part, item.InstanceIndex, x, y, si, ang, mir);
                        bestInfo = info;
                    }
                }

                if (bestPlacement != null && bestInfo != null)
                {
                    var world = Translate(bestInfo.Proxy, bestPlacement.OriginX, bestPlacement.OriginY);
                    var inflated = Translate(bestInfo.Inflated, bestPlacement.OriginX, bestPlacement.OriginY);
                    var box = new Bounds2D(
                        bestPlacement.OriginX,
                        bestPlacement.OriginY,
                        bestPlacement.OriginX + bestInfo.Shape.Bounds.Width,
                        bestPlacement.OriginY + bestInfo.Shape.Bounds.Height);
                    existing.Add(new PlacedItem(bestPlacement, bestInfo.Shape, world, inflated, box));
                    int added = sheetVoidAddCount.GetValueOrDefault(si) + 1;
                    sheetVoidAddCount[si] = added;
                    if (useNfp || added % 12 == 0)
                        sheetVoidCandidates.Remove(si);
                    placed = true;
                    break;
                }
            }

            if (!placed) return null;
        }

        return sheets;
    }

    private static List<NestPoint> GenerateCandidatePositions(
        NestingShape shape,
        Path64 simplified,
        List<PlacedItem> existing,
        List<NestPoint> voidAnchors,
        NestingOptions options,
        bool useNfp,
        ConcurrentDictionary<(NestingShape, NestingShape), NestPoint[]> nfpCache,
        Stopwatch sw,
        TimeSpan deadline,
        CancellationToken token = default)
    {
        var pts = new List<NestPoint>(128)
        {
            new(options.MarginMm, options.MarginMm),
            new(options.MarginMm, options.SheetHeightMm - options.MarginMm - shape.Bounds.Height),
            new(options.SheetWidthMm - options.MarginMm - shape.Bounds.Width, options.MarginMm)
        };

        // Add anchors from composite sheet voids (Sheet - Union(Parts))
        foreach (var v in voidAnchors)
        {
            pts.Add(v);
            pts.Add(new NestPoint(v.X - shape.Bounds.Width, v.Y));
            pts.Add(new NestPoint(v.X, v.Y - shape.Bounds.Height));
            pts.Add(new NestPoint(v.X - shape.Bounds.Width, v.Y - shape.Bounds.Height));
        }

        if (existing.Count == 0) return pts;

        // NFP / Minkowski contact points for large/concave parts (last 16 items if large), fast tangents for all
        double sep = options.GapMm + GuardMm;
        int nfpStart = existing.Count > 16 ? existing.Count - 16 : 0;
        for (int idx = 0; idx < existing.Count; idx++)
        {
            token.ThrowIfCancellationRequested();
            if (sw.Elapsed >= deadline) break;
            var ex = existing[idx];
            if (useNfp && idx >= nfpStart)
            {
                var offsets = nfpCache.GetOrAdd((ex.Shape, shape), k => ComputeNfpOffsets(k.Item1, k.Item2, sep));
                for (int k = 0; k < offsets.Length; k++)
                    pts.Add(new NestPoint(ex.Placement.OriginX + offsets[k].X, ex.Placement.OriginY + offsets[k].Y));
            }

            // Tight bounding-box tangent points (plus inner pocket corners)
            pts.Add(new NestPoint(ex.Box.MaxX + sep, ex.Box.MinY));
            pts.Add(new NestPoint(ex.Box.MinX, ex.Box.MaxY + sep));
            pts.Add(new NestPoint(ex.Box.MaxX + sep, ex.Box.MaxY - shape.Bounds.Height));
            pts.Add(new NestPoint(ex.Box.MaxX - shape.Bounds.Width, ex.Box.MaxY + sep));
        }

        // Deduplicate coarsely to avoid redundant Clipper.Intersect calls
        var seen = new HashSet<(int, int)>();
        var unique = new List<NestPoint>(pts.Count);
        foreach (var p in pts)
        {
            var key = ((int)Math.Round(p.X * 2), (int)Math.Round(p.Y * 2));
            if (seen.Add(key)) unique.Add(p);
        }
        return unique;
    }

    private static NestPoint[] ComputeNfpOffsets(NestingShape stationary, NestingShape orbiting, double sepMm)
    {
        try
        {
            var statOuter = NestingPolygonGeometry.BuildOuterProxy(stationary.Part, stationary.Angle, stationary.Mirrored, maxVerts: 64);
            var orbOuter = NestingPolygonGeometry.BuildOuterProxy(orbiting.Part, orbiting.Angle, orbiting.Mirrored, maxVerts: 64);
            if (statOuter.Count < 3 || orbOuter.Count < 3) return Array.Empty<NestPoint>();

            var infStat = Clipper.InflatePaths(new Paths64 { statOuter }, sepMm * Scale, JoinType.Miter, EndType.Polygon);
            if (infStat.Count == 0) return Array.Empty<NestPoint>();

            var negOrb = new Path64(orbOuter.Select(p => new Point64(-p.X, -p.Y)));
            var rawNfp = Clipper.MinkowskiSum(negOrb, infStat[0], true);
            var nfp = rawNfp.Count > 0 ? Clipper.Union(rawNfp, FillRule.NonZero) : rawNfp;
            if (nfp.Count == 0) return Array.Empty<NestPoint>();

            var seen = new HashSet<(long, long)>();
            var result = new List<NestPoint>();
            // Prioritize interior NFP pockets (negative area holes) first for deep concave interlocking
            foreach (var raw in nfp.OrderBy(p => Clipper.Area(p) < 0 ? 0 : 1))
            {
                if (raw.Count < 3) continue;
                int limit = Clipper.Area(raw) < 0 ? 64 : 36;
                int count = Math.Min(limit, raw.Count);
                for (int i = 0; i < count; i++)
                {
                    var pt = raw.Count <= limit ? raw[i] : raw[(int)((long)i * raw.Count / count)];
                    long kx = (long)Math.Round(pt.X / (Scale * 0.5));
                    long ky = (long)Math.Round(pt.Y / (Scale * 0.5));
                    if (seen.Add((kx, ky)))
                        result.Add(new NestPoint(pt.X / Scale, pt.Y / Scale));
                }
            }
            return result.ToArray();
        }
        catch
        {
            return Array.Empty<NestPoint>();
        }
    }

    private static List<NestPoint> ComputeSheetVoidAnchors(List<PlacedItem> existing, NestingOptions options)
    {
        var anchors = new List<NestPoint>();
        if (existing.Count == 0) return anchors;
        try
        {
            long minX = (long)Math.Round(options.MarginMm * Scale);
            long minY = (long)Math.Round(options.MarginMm * Scale);
            long maxX = (long)Math.Round((options.SheetWidthMm - options.MarginMm) * Scale);
            long maxY = (long)Math.Round((options.SheetHeightMm - options.MarginMm) * Scale);
            var sheetBox = new Paths64 { new Path64 { new(minX, minY), new(maxX, minY), new(maxX, maxY), new(minX, maxY) } };

            var unionParts = new Paths64();
            foreach (var p in existing) unionParts.AddRange(p.Inflated);
            var free = Clipper.Difference(sheetBox, unionParts, FillRule.NonZero);

            foreach (var poly in free)
            {
                double area = Math.Abs(Clipper.Area(poly)) / Scale / Scale;
                if (area < 1200) continue;
                var b = Clipper.GetBounds(poly);
                double x0 = b.left / Scale, y0 = b.top / Scale;
                double w = (b.right - b.left) / Scale, h = (b.bottom - b.top) / Scale;
                anchors.Add(new NestPoint(x0, y0));
                anchors.Add(new NestPoint(x0 + w * 0.5, y0 + h * 0.5));
                // Sample real void boundary vertices so angled holes and concave bays
                // receive exact contour-hugging corner anchors.
                int polyStep = Math.Max(1, poly.Count / 14);
                for (int pi = 0; pi < poly.Count; pi += polyStep)
                    anchors.Add(new NestPoint(poly[pi].X / Scale, poly[pi].Y / Scale));
                if (area >= 8000)
                {
                    // Sample 4 interior corners of large voids/windows so big concave parts
                    // land inside frame openings cleanly without excessive candidate bloat.
                    anchors.Add(new NestPoint(x0 + w * 0.12, y0 + h * 0.12));
                    anchors.Add(new NestPoint(x0 + w * 0.30, y0 + h * 0.12));
                    anchors.Add(new NestPoint(x0 + w * 0.12, y0 + h * 0.30));
                    anchors.Add(new NestPoint(x0 + w * 0.28, y0 + h * 0.28));
                    if (area >= 80_000)
                    {
                        // Very large apertures (frames) can host two medium/large parts side-by-side
                        anchors.Add(new NestPoint(x0 + w * 0.55, y0 + h * 0.12));
                        anchors.Add(new NestPoint(x0 + w * 0.55, y0 + h * 0.30));
                    }
                }
            }
        }
        catch { }
        return anchors;
    }

    private static bool FitsFast(NestingShape shape, Paths64 proxy, double x, double y, List<PlacedItem> existing, NestingOptions options)
    {
        double sep = options.GapMm + GuardMm;
        double minX = x, minY = y, maxX = x + shape.Bounds.Width, maxY = y + shape.Bounds.Height;
        Paths64? world = null;

        for (int i = 0; i < existing.Count; i++)
        {
            var ex = existing[i];
            if (maxX + sep <= ex.Box.MinX || ex.Box.MaxX + sep <= minX ||
                maxY + sep <= ex.Box.MinY || ex.Box.MaxY + sep <= minY)
                continue;

            world ??= Translate(proxy, x, y);
            if (Clipper.Intersect(world, ex.Inflated, FillRule.NonZero).Count > 0)
                return false;
        }
        return true;
    }

    private static List<Item> OrderLarge(List<Item> large, int workerId, Random rng)
    {
        if (workerId % 8 == 7 && large.Count >= 4)
        {
            // Host-then-occupants order: place the biggest frame first, then concave
            // medium pieces immediately after so multiple pieces nest inside it before
            // the remaining frames are placed.
            var sorted = large.OrderByDescending(x => x.CavityAreaMm2).ToList();
            var host = sorted[0];
            var rest = sorted.Skip(1).OrderBy(x => x.BoundsAreaMm2 >= host.BoundsAreaMm2 * 0.55 ? 1 : 0)
                .ThenByDescending(x => x.CavityAreaMm2);
            return new[] { host }.Concat(rest).ToList();
        }
        return (workerId % 6) switch
        {
            0 => large.OrderByDescending(x => x.BoundsAreaMm2 + x.CavityAreaMm2 * 0.8).ToList(),
            1 => large.OrderByDescending(x => x.MaterialAreaMm2 + x.CavityAreaMm2 * 1.1).ToList(),
            2 => large.OrderByDescending(x => x.MaxDimMm).ThenByDescending(x => x.BoundsAreaMm2).ToList(),
            3 => large.OrderByDescending(x => x.CavityAreaMm2).ThenByDescending(x => x.BoundsAreaMm2).ToList(),
            4 => large.OrderByDescending(x => x.BoundsAreaMm2 * (0.75 + 0.5 * rng.NextDouble())).ToList(),
            _ => large.OrderByDescending(x => (x.MaterialAreaMm2 + x.CavityAreaMm2) * (0.70 + 0.6 * rng.NextDouble())).ToList()
        };
    }

    private static double ScoreSkeleton(List<List<PlacedItem>> sheets, NestingOptions options)
    {
        int nonEmpty = sheets.Count(s => s.Count > 0);
        double env = 0;
        foreach (var s in sheets)
        {
            if (s.Count == 0) continue;
            double mx = s.Max(p => p.Box.MaxX);
            double my = s.Max(p => p.Box.MaxY);
            double stripCompact = Math.Min(mx * options.SheetHeightMm, my * options.SheetWidthMm);

            // Estimate top-right L-corner free rectangle and reward square-ish offcuts
            double topMaxX = s.Where(p => p.Box.MaxY > options.SheetHeightMm * 0.45)
                .Select(p => p.Box.MaxX).DefaultIfEmpty(options.MarginMm).Max();
            double rightMaxY = s.Where(p => p.Box.MaxX > options.SheetWidthMm * 0.45)
                .Select(p => p.Box.MaxY).DefaultIfEmpty(options.MarginMm).Max();
            double cornerW = Math.Max(0, options.SheetWidthMm - options.MarginMm - topMaxX);
            double cornerH = Math.Max(0, options.SheetHeightMm - options.MarginMm - rightMaxY);
            double squareFactor = 0.7 + 0.3 * Math.Min(cornerW, cornerH) / Math.Max(1.0, Math.Max(cornerW, cornerH));
            double cornerRemnantBonus = cornerW * cornerH * squareFactor;

            env += stripCompact + mx * my * 0.25 - cornerRemnantBonus * 0.85;
        }
        return nonEmpty * 1e12 + env;
    }

    private static List<List<PlacedItem>> CloneSheets(List<List<PlacedItem>> src)
    {
        var copy = new List<List<PlacedItem>>(src.Count);
        foreach (var sh in src)
            copy.Add(new List<PlacedItem>(sh));
        return copy;
    }

    private static NestingResult ToNestingResult(List<List<PlacedItem>> sheets, NestingOptions options)
    {
        var res = new NestingResult { Options = options };
        int idx = 0;
        foreach (var sh in sheets)
        {
            if (sh.Count == 0) continue;
            var ns = new NestingSheet { Index = idx };
            foreach (var p in sh)
                ns.Placements.Add(p.Placement with { SheetIndex = idx });
            res.Sheets.Add(ns);
            idx++;
        }
        return res;
    }

    private static double[] BuildAngles(int rotationStep)
    {
        if (rotationStep >= 90) return new[] { 0.0, 90.0, 180.0, 270.0 };
        var list = new List<double> { 0.0, 90.0, 180.0, 270.0 };
        for (int a = 0; a < 360; a += Math.Max(15, rotationStep))
            if (a % 90 != 0) list.Add(a);
        return list.ToArray();
    }

    private static Path64 SimplifyOuter(Paths64 paths, int maxVerts)
    {
        if (paths.Count == 0) return new Path64();
        var outer = paths.OrderByDescending(p => Math.Abs(Clipper.Area(p))).First();
        if (outer.Count <= maxVerts) return outer;
        int stride = Math.Max(1, outer.Count / maxVerts);
        var res = new Path64(outer.Count / stride + 1);
        for (int i = 0; i < outer.Count; i += stride) res.Add(outer[i]);
        return res;
    }

    private static Paths64 Translate(Paths64 paths, double dxMm, double dyMm)
    {
        long dx = (long)Math.Round(dxMm * Scale);
        long dy = (long)Math.Round(dyMm * Scale);
        var res = new Paths64(paths.Count);
        foreach (var p in paths)
        {
            var np = new Path64(p.Count);
            foreach (var pt in p) np.Add(new Point64(pt.X + dx, pt.Y + dy));
            res.Add(np);
        }
        return res;
    }
}

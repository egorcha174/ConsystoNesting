using System.Collections.Concurrent;
using System.Diagnostics;
using Clipper2Lib;

namespace Consysto.Nesting.Core;

/// <summary>
/// Sparrow-inspired multi-threaded overlap-resolution (separation) solver.
/// Used to eliminate a sparse trailing sheet (1..8 parts) by placing its parts
/// onto an earlier sheet with temporary overlap and iteratively separating all
/// collisions via Guided Local Search across CPU cores until zero overlap.
/// </summary>
public static class SparrowSeparationSolver
{
    private const double Scale = NestingPolygonGeometry.Scale;
    private const double GuardMm = 0.16;

    private sealed class ItemState
    {
        public NestingPlacement Placement;
        public NestingShape Shape;
        public Paths64 World;
        public Paths64 Inflated;
        public Bounds2D Box;
        public double OobPenalty;

        public ItemState(NestingPlacement p, NestingShape sh, Paths64 w, Paths64 inf, Bounds2D b, double oob)
        {
            Placement = p; Shape = sh; World = w; Inflated = inf; Box = b; OobPenalty = oob;
        }
    }

    private sealed class ShapeLookup
    {
        private readonly Dictionary<PartDefinition, int> _partIds = new(ReferenceEqualityComparer.Instance);
        private readonly ConcurrentDictionary<(int PartId, long Angle100, bool Mirrored), (NestingShape Shape, Paths64 Inflated)> _entries = new();
        private readonly double _inflateDist;

        public ShapeLookup(double inflateDist)
        {
            _inflateDist = inflateDist;
        }

        private int GetPartId(PartDefinition part)
        {
            lock (_partIds)
            {
                if (_partIds.TryGetValue(part, out int id)) return id;
                id = _partIds.Count;
                _partIds[part] = id;
                return id;
            }
        }

        public bool TryGet(PartDefinition part, double degrees, bool mirrored,
            out (NestingShape Shape, Paths64 Inflated) entry)
        {
            bool effectiveMir = mirrored && part.AllowAutoMirror;
            double norm = PlacementGeometry.Normalize(degrees);
            long aKey = (long)Math.Round(norm * 100.0);
            var key = (GetPartId(part), aKey, effectiveMir);
            if (_entries.TryGetValue(key, out entry))
                return true;
            try
            {
                var sh = NestingPolygonGeometry.Build(part, norm, effectiveMir);
                var inf = Clipper.InflatePaths(sh.Paths, _inflateDist, JoinType.Round, EndType.Polygon);
                entry = (sh, inf);
                _entries.TryAdd(key, entry);
                return true;
            }
            catch
            {
                entry = default;
                return false;
            }
        }
    }

    public static NestingResult? TryEliminateLastSheet(
        NestingResult source,
        TimeSpan budget,
        int rotationStep = 90,
        Action<string>? report = null,
        CancellationToken cancellationToken = default)
    {
        if (source.Sheets.Count < 2 || budget <= TimeSpan.Zero) return null;
        int lastIdx = source.Sheets.Count - 1;
        var donors = source.Sheets[lastIdx].Placements;
        if (donors.Count == 0 || donors.Count > 12) return null;

        var options = source.Options;
        double usableArea = Math.Max(1, (options.SheetWidthMm - 2 * options.MarginMm) *
                                        (options.SheetHeightMm - 2 * options.MarginMm));

        // Try merging last sheet into the best earlier sheet (preferring sheets with more free area)
        var targetIndices = Enumerable.Range(0, lastIdx)
            .OrderBy(si => source.Sheets[si].Placements.Sum(p =>
            {
                try { return NestingPolygonGeometry.Build(p.Part, 0, false).MaterialAreaMm2; }
                catch { return 0; }
            }))
            .ToArray();

        var watch = Stopwatch.StartNew();
        double inflateDist = (options.GapMm + GuardMm) * Scale;
        var shapeMap = new ShapeLookup(inflateDist);

        foreach (int targetIdx in targetIndices)
        {
            if (watch.Elapsed >= budget) break;
            cancellationToken.ThrowIfCancellationRequested();

            var combined = new List<NestingPlacement>(source.Sheets[targetIdx].Placements.Count + donors.Count);
            combined.AddRange(source.Sheets[targetIdx].Placements);
            double totalMatArea = combined.Concat(donors).Sum(p =>
            {
                try { return NestingPolygonGeometry.Build(p.Part, 0, false).MaterialAreaMm2; }
                catch { return 0; }
            });
            if (totalMatArea > usableArea * 0.96) continue;

            // Pre-warm exact existing orientations (including arbitrary/edge-aligned angles like 149.5°)
            // and basic orthogonal orientations while respecting the time budget.
            bool missingExisting = false;
            foreach (var p in combined.Concat(donors))
            {
                if (watch.Elapsed >= budget) break;
                if (!shapeMap.TryGet(p.Part, p.RotationDegrees, p.Mirrored, out _))
                {
                    missingExisting = true;
                    break;
                }
            }
            if (missingExisting || watch.Elapsed >= budget) continue;

            var orthoAngles = new double[] { 0, 90, 180, 270 };
            foreach (var p in donors)
            {
                if (watch.Elapsed >= budget) break;
                foreach (var ang in orthoAngles)
                {
                    shapeMap.TryGet(p.Part, ang, false, out _);
                    if (p.Part.AllowAutoMirror)
                        shapeMap.TryGet(p.Part, ang, true, out _);
                }
            }
            if (watch.Elapsed >= budget) break;

            int workerCount = Math.Clamp(Environment.ProcessorCount, 2, 8);
            var perWorkerBudget = TimeSpan.FromTicks((budget - watch.Elapsed).Ticks / Math.Max(1, targetIndices.Length));
            if (perWorkerBudget <= TimeSpan.FromMilliseconds(50)) break;
            using var winCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            NestingSheet? solvedSheet = null;
            object winLock = new();

            report?.Invoke(CoreLoc.T($"Sparrow-дожим Листа {lastIdx + 1} ({donors.Count} дет.) в Лист {targetIdx + 1} ({workerCount} потоков)...", $"Sparrow squeeze: Sheet {lastIdx + 1} ({donors.Count} parts) into Sheet {targetIdx + 1} ({workerCount} threads)..."));

            Parallel.For(0, workerCount, wId =>
            {
                if (winCts.IsCancellationRequested) return;
                var res = RunSeparationWorker(
                    combined, donors, options, rotationStep, shapeMap,
                    perWorkerBudget, 20261201 + wId * 997, targetIdx, winCts.Token);
                if (res != null)
                {
                    lock (winLock)
                    {
                        if (solvedSheet == null)
                        {
                            solvedSheet = res;
                            winCts.Cancel();
                        }
                    }
                }
            });

            if (solvedSheet != null)
            {
                var result = new NestingResult { Options = options };
                for (int si = 0; si < lastIdx; si++)
                {
                    var ns = new NestingSheet { Index = si };
                    if (si == targetIdx)
                        ns.Placements.AddRange(solvedSheet.Placements);
                    else
                        ns.Placements.AddRange(source.Sheets[si].Placements.Select(p => p with { SheetIndex = si }));
                    result.Sheets.Add(ns);
                }
                if (LayoutSafety.ValidateAll(result, out _) && result.TotalCount == source.TotalCount)
                    return result;
            }
        }
        return null;
    }

    private static NestingSheet? RunSeparationWorker(
        IReadOnlyList<NestingPlacement> baseParts,
        IReadOnlyList<NestingPlacement> donors,
        NestingOptions options,
        int rotationStep,
        ShapeLookup shapeMap,
        TimeSpan budget,
        int seed,
        int targetSheetIdx,
        CancellationToken token)
    {
        var rng = new Random(seed);
        var watch = Stopwatch.StartNew();
        double m = options.MarginMm;
        double maxSheetX = options.SheetWidthMm - m;
        double maxSheetY = options.SheetHeightMm - m;
        double gap = options.GapMm;

        // Build initial state: baseParts keep their spots (including arbitrary/edge-aligned angles),
        // donors placed in free-ish or random spots.
        var items = new List<ItemState>(baseParts.Count + donors.Count);
        foreach (var bp in baseParts)
        {
            var st = BuildState(bp with { SheetIndex = targetSheetIdx }, options, shapeMap);
            if (st == null) return null;
            items.Add(st);
        }

        var anglesCache = new Dictionary<PartDefinition, double[]>(ReferenceEqualityComparer.Instance);
        double[] GetPartAngles(PartDefinition part)
        {
            if (anglesCache.TryGetValue(part, out var cached)) return cached;
            var arr = AdaptiveAngleHelper.GetCoarseAngles(part, rotationStep);
            if (arr.Length == 0) arr = new[] { 0.0, 90.0, 180.0, 270.0 };
            anglesCache[part] = arr;
            return arr;
        }

        foreach (var dp in donors)
        {
            var partAngles = GetPartAngles(dp.Part);
            double ang = partAngles[rng.Next(partAngles.Length)];
            bool mir = dp.Part.AllowAutoMirror && rng.Next(2) == 1;
            if (!shapeMap.TryGet(dp.Part, ang, mir, out var entry))
            {
                ang = PlacementGeometry.Normalize(dp.RotationDegrees);
                mir = dp.Mirrored && dp.Part.AllowAutoMirror;
                if (!shapeMap.TryGet(dp.Part, ang, mir, out entry))
                    return null;
            }
            double x = m + rng.NextDouble() * Math.Max(1, maxSheetX - m - entry.Shape.Bounds.Width);
            double y = m + rng.NextDouble() * Math.Max(1, maxSheetY - m - entry.Shape.Bounds.Height);
            var st = BuildState(dp with { OriginX = x, OriginY = y, RotationDegrees = ang, Mirrored = mir, SheetIndex = targetSheetIdx }, options, shapeMap);
            if (st == null) return null;
            items.Add(st);
        }

        int n = items.Count;
        var overlap = new double[n, n];
        var weights = new double[n, n];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
                weights[i, j] = 1.0;

        double totalOverlap = 0;
        for (int i = 0; i < n; i++)
        {
            totalOverlap += items[i].OobPenalty;
            for (int j = i + 1; j < n; j++)
            {
                double ov = PairOverlap(items[i], items[j], gap);
                overlap[i, j] = overlap[j, i] = ov;
                totalOverlap += ov;
            }
        }

        int noImprove = 0;
        double bestTotal = totalOverlap;
        int baseCount = baseParts.Count;

        while (watch.Elapsed < budget && !token.IsCancellationRequested)
        {
            if (totalOverlap <= 1e-4)
            {
                var sh = new NestingSheet { Index = targetSheetIdx };
                sh.Placements.AddRange(items.Select(it => it.Placement));
                var check = new NestingResult { Options = options };
                check.Sheets.Add(new NestingSheet { Index = 0 });
                check.Sheets[0].Placements.AddRange(sh.Placements.Select(p => p with { SheetIndex = 0 }));
                if (LayoutSafety.Validate(check, 0, out _))
                    return sh;
                // Tiny numerical boundary residual — add slight jitter and continue
            }

            // Pick a conflicting item (prioritizing donors & high-overlap items)
            var conflicting = new List<int>();
            for (int i = 0; i < n; i++)
            {
                double sum = items[i].OobPenalty;
                for (int j = 0; j < n; j++) sum += overlap[i, j];
                if (sum > 1e-4) conflicting.Add(i);
            }
            if (conflicting.Count == 0) break;

            int idx = conflicting[rng.Next(conflicting.Count)];
            var cur = items[idx];

            // Generate candidate moves for item idx
            var candMoves = new List<(double X, double Y, double Ang, bool Mir)>();
            // 1. Repulsion moves away from overlapping neighbors
            for (int j = 0; j < n; j++)
            {
                if (j == idx || overlap[idx, j] <= 1e-4) continue;
                var nb = items[j];
                double cx = (cur.Box.MinX + cur.Box.MaxX) * 0.5 - (nb.Box.MinX + nb.Box.MaxX) * 0.5;
                double cy = (cur.Box.MinY + cur.Box.MaxY) * 0.5 - (nb.Box.MinY + nb.Box.MaxY) * 0.5;
                double len = Math.Sqrt(cx * cx + cy * cy);
                if (len < 1e-3) { cx = 1; cy = 0; len = 1; }
                cx /= len; cy /= len;
                foreach (double step in new[] { 15.0, 45.0, 110.0, 220.0 })
                {
                    candMoves.Add((cur.Placement.OriginX + cx * step, cur.Placement.OriginY + cy * step, cur.Placement.RotationDegrees, cur.Placement.Mirrored));
                    // Also orthogonal escape
                    candMoves.Add((cur.Placement.OriginX + (rng.Next(2) == 0 ? step : -step), cur.Placement.OriginY, cur.Placement.RotationDegrees, cur.Placement.Mirrored));
                    candMoves.Add((cur.Placement.OriginX, cur.Placement.OriginY + (rng.Next(2) == 0 ? step : -step), cur.Placement.RotationDegrees, cur.Placement.Mirrored));
                }
            }

            // 2. Rotations + mirror + random sheet probes (especially for smaller/donor items)
            var curAngles = GetPartAngles(cur.Placement.Part);
            int probeCount = idx >= baseCount ? 14 : 8;
            for (int p = 0; p < probeCount; p++)
            {
                if (watch.Elapsed >= budget) break;
                double ang = curAngles[rng.Next(curAngles.Length)];
                bool mir = cur.Placement.Part.AllowAutoMirror && rng.Next(2) == 1;
                if (!shapeMap.TryGet(cur.Placement.Part, ang, mir, out var entry)) continue;
                double maxX = Math.Max(m, maxSheetX - entry.Shape.Bounds.Width);
                double maxY = Math.Max(m, maxSheetY - entry.Shape.Bounds.Height);
                double rx = m + rng.NextDouble() * (maxX - m);
                double ry = m + rng.NextDouble() * (maxY - m);
                candMoves.Add((rx, ry, ang, mir));
            }
            // Also try keeping position while rotating across top coarse angles
            foreach (var ang in curAngles.Take(6))
                candMoves.Add((cur.Placement.OriginX, cur.Placement.OriginY, ang, cur.Placement.Mirrored));

            ItemState? bestCand = null;
            double bestWeighted = double.PositiveInfinity;
            double bestRaw = double.PositiveInfinity;
            double[]? bestRow = null;

            double curWeighted = cur.OobPenalty * 10.0;
            double curRaw = cur.OobPenalty;
            for (int j = 0; j < n; j++)
            {
                if (j == idx) continue;
                curWeighted += overlap[idx, j] * weights[idx, j];
                curRaw += overlap[idx, j];
            }

            foreach (var (cx, cy, cAng, cMir) in candMoves)
            {
                if (token.IsCancellationRequested || watch.Elapsed >= budget) break;
                if (!shapeMap.TryGet(cur.Placement.Part, cAng, cMir, out var entry)) continue;
                double clampedX = Math.Clamp(cx, m, Math.Max(m, maxSheetX - entry.Shape.Bounds.Width));
                double clampedY = Math.Clamp(cy, m, Math.Max(m, maxSheetY - entry.Shape.Bounds.Height));
                var candPl = cur.Placement with { OriginX = clampedX, OriginY = clampedY, RotationDegrees = cAng, Mirrored = cMir };
                var candState = BuildState(candPl, options, shapeMap);
                if (candState == null) continue;

                double wSum = candState.OobPenalty * 10.0;
                double rSum = candState.OobPenalty;
                var row = new double[n];
                for (int j = 0; j < n; j++)
                {
                    if (j == idx) continue;
                    double ov = PairOverlap(candState, items[j], gap);
                    row[j] = ov;
                    wSum += ov * weights[idx, j];
                    rSum += ov;
                    if (wSum >= bestWeighted && rSum >= bestRaw) break;
                }
                if (wSum < bestWeighted - 1e-6 || (Math.Abs(wSum - bestWeighted) <= 1e-6 && rSum < bestRaw - 1e-6))
                {
                    bestWeighted = wSum;
                    bestRaw = rSum;
                    bestCand = candState;
                    bestRow = row;
                }
            }

            if (bestCand != null && bestRow != null && (bestWeighted < curWeighted - 1e-6 || (noImprove > 12 && bestRaw <= curRaw + 500)))
            {
                totalOverlap += (bestRaw - curRaw);
                items[idx] = bestCand;
                for (int j = 0; j < n; j++)
                {
                    if (j == idx) continue;
                    overlap[idx, j] = overlap[j, idx] = bestRow[j];
                }
                if (totalOverlap + 1e-4 < bestTotal)
                {
                    bestTotal = totalOverlap;
                    noImprove = 0;
                }
                else noImprove++;
            }
            else
            {
                noImprove++;
            }

            // Guided Local Search weight update when stuck in a local minimum
            if (noImprove > 0 && noImprove % 20 == 0)
            {
                int worstJ = -1;
                double maxOv = 0;
                for (int j = 0; j < n; j++)
                {
                    if (j != idx && overlap[idx, j] > maxOv)
                    { maxOv = overlap[idx, j]; worstJ = j; }
                }
                if (worstJ >= 0)
                {
                    weights[idx, worstJ] += 1.0;
                    weights[worstJ, idx] += 1.0;
                }
            }
        }
        return null;
    }

    private static ItemState? BuildState(NestingPlacement p, NestingOptions o, ShapeLookup shapeMap)
    {
        if (!shapeMap.TryGet(p.Part, p.RotationDegrees, p.Mirrored, out var entry))
            return null;
        var (sh, inf) = entry;
        long dx = (long)Math.Round(p.OriginX * Scale);
        long dy = (long)Math.Round(p.OriginY * Scale);
        var w = Translate(sh.Paths, dx, dy);
        var infW = Translate(inf, dx, dy);
        var b = PlacementGeometry.PlacedCutBounds(p);
        double oob = 0;
        double m = o.MarginMm;
        if (b.MinX < m) oob += (m - b.MinX) * b.Height * 5;
        if (b.MinY < m) oob += (m - b.MinY) * b.Width * 5;
        if (b.MaxX > o.SheetWidthMm - m) oob += (b.MaxX - (o.SheetWidthMm - m)) * b.Height * 5;
        if (b.MaxY > o.SheetHeightMm - m) oob += (b.MaxY - (o.SheetHeightMm - m)) * b.Width * 5;
        return new ItemState(p, sh, w, infW, b, oob);
    }

    private static double PairOverlap(ItemState a, ItemState b, double gap)
    {
        if (a.Box.MaxX + gap <= b.Box.MinX || b.Box.MaxX + gap <= a.Box.MinX ||
            a.Box.MaxY + gap <= b.Box.MinY || b.Box.MaxY + gap <= a.Box.MinY)
            return 0;
        var inter = Clipper.Intersect(a.World, b.Inflated, FillRule.NonZero);
        if (inter.Count == 0) return 0;
        double area = 0;
        for (int i = 0; i < inter.Count; i++)
            area += Math.Abs(Clipper.Area(inter[i]));
        return area / (Scale * Scale);
    }

    private static Paths64 Translate(Paths64 paths, long dx, long dy)
    {
        var res = new Paths64(paths.Count);
        foreach (var path in paths)
        {
            var t = new Path64(path.Count);
            foreach (var pt in path)
                t.Add(new Point64(pt.X + dx, pt.Y + dy));
            res.Add(t);
        }
        return res;
    }
}

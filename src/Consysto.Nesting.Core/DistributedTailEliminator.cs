using System.Collections.Concurrent;
using System.Diagnostics;
using Clipper2Lib;

namespace Consysto.Nesting.Core;

/// <summary>
/// Eliminates sparse trailing sheets (1..16 parts) by distributing donor parts
/// across ALL earlier sheets simultaneously using four complementary mechanisms:
/// 1) Gravity defragmentation (-Y / -X) of floating non-host parts on earlier sheets;
/// 2) Exact Clipper2 free-region extraction + NFP zipper interlocking (0°/180°);
/// 3) Coarse/oblique angle exploration for slender/concave parts when rotationStep &lt; 90°;
/// 4) Bounded 1-step neighbor reorientation and cross-sheet blocker eviction.
/// </summary>
public static class DistributedTailEliminator
{
    private const double Scale = NestingPolygonGeometry.Scale;
    private const double GuardMm = 0.16;

    private sealed class PartGeometryCache
    {
        private readonly Dictionary<PartDefinition, int> _partIds = new(ReferenceEqualityComparer.Instance);
        private readonly ConcurrentDictionary<(int PartId, long Angle100, bool Mirrored), GeomEntry> _entries = new();
        private readonly ConcurrentDictionary<(NestingShape, NestingShape, long), NestPoint[]> _nfpCache = new();
        private readonly double _inflateDist;

        public sealed record GeomEntry(
            NestingShape Shape,
            Paths64 Inflated,
            double FillRatio,
            double MaterialAreaMm2);

        public PartGeometryCache(double separationMm)
        {
            _inflateDist = separationMm * Scale;
        }

        public int GetPartId(PartDefinition part)
        {
            lock (_partIds)
            {
                if (_partIds.TryGetValue(part, out int id)) return id;
                id = _partIds.Count;
                _partIds[part] = id;
                return id;
            }
        }

        public GeomEntry? Get(PartDefinition part, double degrees, bool mirrored)
        {
            int pid = GetPartId(part);
            double norm = PlacementGeometry.Normalize(degrees);
            long keyAngle = (long)Math.Round(norm * 100);
            var key = (pid, keyAngle, mirrored);
            if (_entries.TryGetValue(key, out var existing))
                return existing;

            try
            {
                var sh = NestingPolygonGeometry.Build(part, norm, mirrored);
                var inf = Clipper.InflatePaths(sh.Paths, _inflateDist, JoinType.Round, EndType.Polygon);
                double boxArea = sh.Bounds.Width * sh.Bounds.Height;
                double fill = boxArea > 1e-3 ? sh.MaterialAreaMm2 / boxArea : 1.0;
                var entry = new GeomEntry(sh, inf, fill, sh.MaterialAreaMm2);
                _entries[key] = entry;
                return entry;
            }
            catch
            {
                return null;
            }
        }

        public NestPoint[] GetNfp(NestingShape fixedShape, NestingShape movingShape, double separationMm)
        {
            long sepKey = (long)Math.Round(separationMm * Scale);
            return _nfpCache.GetOrAdd(
                (fixedShape, movingShape, sepKey),
                static k => IrregularNestingOptimizer.BuildNfpCandidates(k.Item1, k.Item2, k.Item3 / Scale, 84));
        }
    }

    private sealed record FreeRegion(Path64 Poly, Bounds2D Box, double AreaMm2);

    private sealed class SheetState
    {
        public readonly int SheetIndex;
        public readonly List<NestingPlacement> Placements = new();
        public readonly List<Bounds2D> Boxes = new();
        public readonly List<Paths64> WorldPaths = new();
        public readonly List<Paths64> InflatedPaths = new();
        public readonly List<NestingShape> Shapes = new();
        public readonly List<double> FillRatios = new();
        public readonly List<double> MaterialAreas = new();
        public List<FreeRegion>? CachedFreeRegions;

        public SheetState(int sheetIndex)
        {
            SheetIndex = sheetIndex;
        }
    }

    public static NestingResult? TryEliminateTrailingSheet(
        NestingResult source,
        TimeSpan budget,
        int rotationStep = 90,
        Action<string>? report = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (source.Sheets.Count < 2 || budget <= TimeSpan.Zero)
            return null;

        int lastIdx = source.Sheets.FindLastIndex(s => s.Placements.Count > 0);
        if (lastIdx < 1) return null;

        var trailingPlacements = source.Sheets[lastIdx].Placements;
        if (trailingPlacements.Count == 0 || trailingPlacements.Count > 28)
            return null;

        var watch = Stopwatch.StartNew();
        var options = source.Options;
        double sep = options.GapMm + GuardMm;
        var cache = new PartGeometryCache(sep);

        report?.Invoke(CoreLoc.T(
            $"Распределённая ликвидация Листа {lastIdx + 1} ({trailingPlacements.Count} дет.) по {lastIdx} листам...",
            $"Distributed elimination of Sheet {lastIdx + 1} ({trailingPlacements.Count} parts) across {lastIdx} sheets..."));

        // Up to two distinct donor orderings:
        // 1) Compact/high-fill parts first so large plates/notched parts claim cavities before slender L-parts fill narrow slits;
        // 2) Material area descending as fallback.
        var orderings = new List<List<NestingPlacement>>(2)
        {
            trailingPlacements
                .OrderByDescending(p => GetFillRatio(p, cache) >= 0.65 ? 1 : 0)
                .ThenByDescending(p =>
                {
                    var b = PlacementGeometry.PlacedCutBounds(p);
                    return b.Width * b.Height;
                })
                .ToList(),
            trailingPlacements
                .OrderByDescending(p => GetMaterialArea(p, cache))
                .ToList()
        };

        NestingResult? bestCandidate = null;
        double bestCandidateScore = double.PositiveInfinity;
        int bestRemainingCount = trailingPlacements.Count;

        for (int ordIdx = 0; ordIdx < orderings.Count; ordIdx++)
        {
            if (watch.Elapsed >= budget) break;
            if (ordIdx > 0 && watch.Elapsed.TotalSeconds > budget.TotalSeconds * 0.60) break;
            cancellationToken.ThrowIfCancellationRequested();

            var candidate = RunSingleAttempt(
                source, lastIdx, orderings[ordIdx], rotationStep,
                cache, watch, budget, report, cancellationToken);

            if (candidate == null) continue;
            if (candidate.TotalCount != source.TotalCount || !LayoutSafety.ValidateAll(candidate, out _))
                continue;

            int remAfter = candidate.Sheets.Count < source.Sheets.Count
                ? 0
                : candidate.Sheets[^1].Placements.Count;
            double sc = NestingQuality.EffectiveScore(candidate);

            bool isBetter = candidate.Sheets.Count < source.Sheets.Count
                ? (bestCandidate == null || candidate.Sheets.Count < bestCandidate.Sheets.Count ||
                   (candidate.Sheets.Count == bestCandidate.Sheets.Count && sc + 1e-6 < bestCandidateScore))
                : (remAfter < bestRemainingCount ||
                   (remAfter == bestRemainingCount && sc + 1e-6 < bestCandidateScore));

            if (isBetter)
            {
                bestCandidate = candidate;
                bestCandidateScore = sc;
                bestRemainingCount = remAfter;
            }

            // Full trailing-sheet elimination achieved: stop immediately.
            if (candidate.Sheets.Count < source.Sheets.Count)
                break;
        }

        if (bestCandidate == null) return null;

        if (bestCandidate.Sheets.Count < source.Sheets.Count)
            return bestCandidate;

        // If sheet count did not drop, accept if trailing sheet shrank AND either quality improved OR tail shrank meaningfully (<= 3 left with >= 3 evacuated).
        if (bestCandidate.Sheets.Count == source.Sheets.Count &&
            bestRemainingCount < trailingPlacements.Count &&
            (bestCandidateScore + 1e-6 < NestingQuality.EffectiveScore(source) ||
             (bestRemainingCount <= 3 && trailingPlacements.Count - bestRemainingCount >= 3)))
        {
            return bestCandidate;
        }

        return null;
    }

    private static NestingResult? RunSingleAttempt(
        NestingResult source,
        int lastIdx,
        List<NestingPlacement> donorOrder,
        int rotationStep,
        PartGeometryCache cache,
        Stopwatch watch,
        TimeSpan budget,
        Action<string>? report,
        CancellationToken cancellationToken)
    {
        var options = source.Options;
        double sep = options.GapMm + GuardMm;

        // Build fast state only for sheets 0..lastIdx-1 (we do not repack empty/intermediate sheets beyond lastIdx).
        var earlierSheets = new List<SheetState>(lastIdx);
        for (int si = 0; si < lastIdx; si++)
        {
            var st = BuildSheetState(source.Sheets[si], si, cache);
            earlierSheets.Add(st);
        }

        var remaining = new List<NestingPlacement>(donorOrder);

        // Phase 1: Targeted gravity defragmentation (-Y / -X) on earlier sheets (cap ~18% of budget).
        var phase1Deadline = TimeSpan.FromTicks((long)(budget.Ticks * 0.18));
        foreach (var st in earlierSheets)
        {
            if (watch.Elapsed >= phase1Deadline || watch.Elapsed >= budget) break;
            cancellationToken.ThrowIfCancellationRequested();
            DefragmentSheetGravity(st, options, cache, watch, phase1Deadline, cancellationToken);
        }

        // Phase 2: Distributed exact Free-Region + NFP Zipper + Oblique placement across all earlier sheets.
        var placedList = new List<NestingPlacement>();
        foreach (var donor in remaining.ToArray())
        {
            if (watch.Elapsed >= budget) break;
            cancellationToken.ThrowIfCancellationRequested();

            if (TryPlaceDonorAcrossSheets(donor, earlierSheets, options, rotationStep, cache, watch, budget, cancellationToken))
            {
                remaining.Remove(donor);
                placedList.Add(donor);
            }
        }

        // Phase 3: When 1..6 donors stay stranded, run bounded 1-step neighbor reorientation
        // and cross-sheet blocker eviction rounds.
        if (remaining.Count > 0 && remaining.Count <= 6 && watch.Elapsed.TotalSeconds < budget.TotalSeconds * 0.92)
        {
            for (int round = 0; round < 2 && remaining.Count > 0; round++)
            {
                if (watch.Elapsed >= budget) break;
                bool roundProgress = false;

                foreach (var donor in remaining.ToArray())
                {
                    if (watch.Elapsed >= budget) break;
                    cancellationToken.ThrowIfCancellationRequested();

                    if (TryRotateNeighborToFit(donor, earlierSheets, options, rotationStep, cache, watch, budget, cancellationToken) ||
                        TryEvictBlockerAcrossSheets(donor, earlierSheets, options, rotationStep, cache, watch, budget, cancellationToken))
                    {
                        remaining.Remove(donor);
                        placedList.Add(donor);
                        roundProgress = true;
                    }
                }

                // Re-try plain placement once more after evictions/rotations freed space
                if (roundProgress && remaining.Count > 0)
                {
                    foreach (var donor in remaining.ToArray())
                    {
                        if (watch.Elapsed >= budget) break;
                        if (TryPlaceDonorAcrossSheets(donor, earlierSheets, options, rotationStep, cache, watch, budget, cancellationToken))
                        {
                            remaining.Remove(donor);
                            placedList.Add(donor);
                        }
                    }
                }

                if (!roundProgress) break;
            }
        }

        if (placedList.Count == 0 && earlierSheets.All(s => s.CachedFreeRegions != null))
        {
            // Even if Phase 1 slid parts, if 0 donors moved, nothing helpful happened for tail elimination.
            if (remaining.Count == donorOrder.Count)
                return null;
        }

        if (remaining.Count == donorOrder.Count)
            return null;

        // Reconstruct full NestingResult
        var result = new NestingResult { Options = options };
        for (int si = 0; si < source.Sheets.Count; si++)
        {
            if (si < lastIdx)
            {
                var srcSheet = source.Sheets[si];
                var targetSheet = new NestingSheet { Index = result.Sheets.Count };
                foreach (var p in earlierSheets[si].Placements)
                    targetSheet.Placements.Add(p with { SheetIndex = targetSheet.Index });
                targetSheet.Graphics.AddRange(srcSheet.Graphics);
                if (targetSheet.Placements.Count > 0)
                    result.Sheets.Add(targetSheet);
            }
            else if (si == lastIdx)
            {
                if (remaining.Count > 0)
                {
                    var tailSheet = new NestingSheet { Index = result.Sheets.Count };
                    foreach (var p in remaining)
                        tailSheet.Placements.Add(p with { SheetIndex = tailSheet.Index });
                    tailSheet.Graphics.AddRange(source.Sheets[si].Graphics);
                    result.Sheets.Add(tailSheet);
                }
            }
            else if (source.Sheets[si].Placements.Count > 0)
            {
                var extra = new NestingSheet { Index = result.Sheets.Count };
                foreach (var p in source.Sheets[si].Placements)
                    extra.Placements.Add(p with { SheetIndex = extra.Index });
                extra.Graphics.AddRange(source.Sheets[si].Graphics);
                result.Sheets.Add(extra);
            }
        }

        if (result.Sheets.Count < source.Sheets.Count)
        {
            report?.Invoke(CoreLoc.T(
                $"Хвост ликвидирован ({placedList.Count} дет. распределены по листам): {result.Sheets.Count} лист(ов)",
                $"Trailing sheet eliminated ({placedList.Count} parts distributed): {result.Sheets.Count} sheet(s)"));
        }

        return result;
    }

    private static SheetState BuildSheetState(NestingSheet sheet, int sheetIndex, PartGeometryCache cache)
    {
        var st = new SheetState(sheetIndex);
        foreach (var p in sheet.Placements)
        {
            var entry = cache.Get(p.Part, p.RotationDegrees, p.Mirrored);
            if (entry == null)
            {
                var emptyBox = PlacementGeometry.PlacedCutBounds(p);
                st.Placements.Add(p);
                st.Boxes.Add(emptyBox);
                st.WorldPaths.Add(new Paths64());
                st.InflatedPaths.Add(new Paths64());
                st.Shapes.Add(NestingPolygonGeometry.Build(p.Part, p.RotationDegrees, p.Mirrored));
                st.FillRatios.Add(1.0);
                st.MaterialAreas.Add(0);
                continue;
            }
            AddEntryToState(st, p, entry);
        }
        return st;
    }

    private static void AddEntryToState(SheetState st, NestingPlacement p, PartGeometryCache.GeomEntry entry)
    {
        st.Placements.Add(p);
        st.Boxes.Add(PlacementGeometry.PlacedCutBounds(p));
        st.WorldPaths.Add(Translate(entry.Shape.Paths, p.OriginX, p.OriginY));
        st.InflatedPaths.Add(Translate(entry.Inflated, p.OriginX, p.OriginY));
        st.Shapes.Add(entry.Shape);
        st.FillRatios.Add(entry.FillRatio);
        st.MaterialAreas.Add(entry.MaterialAreaMm2);
        st.CachedFreeRegions = null;
    }

    private static void UpdateEntryInState(SheetState st, int index, NestingPlacement updated, PartGeometryCache.GeomEntry entry)
    {
        st.Placements[index] = updated;
        st.Boxes[index] = PlacementGeometry.PlacedCutBounds(updated);
        st.WorldPaths[index] = Translate(entry.Shape.Paths, updated.OriginX, updated.OriginY);
        st.InflatedPaths[index] = Translate(entry.Inflated, updated.OriginX, updated.OriginY);
        st.Shapes[index] = entry.Shape;
        st.FillRatios[index] = entry.FillRatio;
        st.MaterialAreas[index] = entry.MaterialAreaMm2;
        st.CachedFreeRegions = null;
    }

    private static double GetFillRatio(NestingPlacement p, PartGeometryCache cache)
    {
        return cache.Get(p.Part, p.RotationDegrees, p.Mirrored)?.FillRatio ?? 1.0;
    }

    private static double GetMaterialArea(NestingPlacement p, PartGeometryCache cache)
    {
        return cache.Get(p.Part, p.RotationDegrees, p.Mirrored)?.MaterialAreaMm2 ?? 0.0;
    }

    private static void DefragmentSheetGravity(
        SheetState st,
        NestingOptions options,
        PartGeometryCache cache,
        Stopwatch watch,
        TimeSpan deadline,
        CancellationToken cancellationToken)
    {
        if (st.Placements.Count == 0) return;

        for (int pass = 0; pass < 2; pass++)
        {
            if (watch.Elapsed >= deadline) break;
            bool movedAny = false;

            // Identify cavity hosts: concave/holed parts whose AABB strictly encloses another part's center.
            var isHost = new bool[st.Placements.Count];
            for (int i = 0; i < st.Placements.Count; i++)
            {
                if (st.FillRatios[i] >= 0.78) continue;
                var hb = st.Boxes[i];
                for (int j = 0; j < st.Placements.Count; j++)
                {
                    if (i == j) continue;
                    var cb = st.Boxes[j];
                    double cx = (cb.MinX + cb.MaxX) * 0.5;
                    double cy = (cb.MinY + cb.MaxY) * 0.5;
                    if (cx > hb.MinX + 4 && cx < hb.MaxX - 4 && cy > hb.MinY + 4 && cy < hb.MaxY - 4)
                    {
                        isHost[i] = true;
                        break;
                    }
                }
            }

            var indices = Enumerable.Range(0, st.Placements.Count)
                .OrderBy(i => st.Boxes[i].MinY)
                .ThenBy(i => st.Boxes[i].MinX)
                .ToArray();

            foreach (int idx in indices)
            {
                if (watch.Elapsed >= deadline) break;
                cancellationToken.ThrowIfCancellationRequested();
                if (isHost[idx]) continue;

                var p = st.Placements[idx];
                var entry = cache.Get(p.Part, p.RotationDegrees, p.Mirrored);
                if (entry == null) continue;

                bool changedThisPart = false;
                double curX = p.OriginX, curY = p.OriginY;

                // 1) Slide down (-Y) toward options.MarginMm using 8-step binary search
                if (curY - options.MarginMm >= 5.0)
                {
                    double lo = options.MarginMm, hi = curY;
                    double bestY = curY;
                    // Quick check at bottom margin first
                    if (CanMovePartFast(st, idx, entry, curX, lo, options))
                    {
                        bestY = lo;
                    }
                    else
                    {
                        for (int step = 0; step < 8 && (hi - lo) > 1.0; step++)
                        {
                            double mid = (lo + hi) * 0.5;
                            if (CanMovePartFast(st, idx, entry, curX, mid, options))
                            {
                                bestY = mid;
                                hi = mid;
                            }
                            else
                            {
                                lo = mid;
                            }
                        }
                    }

                    if (curY - bestY >= 5.0)
                    {
                        var cand = p with { OriginY = Math.Round(bestY, 2) };
                        if (ContourPocketRefiner.CanPlace(cand, st.Placements, idx, options, st.SheetIndex))
                        {
                            p = cand;
                            curY = p.OriginY;
                            changedThisPart = true;
                        }
                    }
                }

                // 2) Slide left (-X) toward options.MarginMm using 8-step binary search
                if (curX - options.MarginMm >= 5.0)
                {
                    double lo = options.MarginMm, hi = curX;
                    double bestX = curX;
                    if (CanMovePartFast(st, idx, entry, lo, curY, options))
                    {
                        bestX = lo;
                    }
                    else
                    {
                        for (int step = 0; step < 8 && (hi - lo) > 1.0; step++)
                        {
                            double mid = (lo + hi) * 0.5;
                            if (CanMovePartFast(st, idx, entry, mid, curY, options))
                            {
                                bestX = mid;
                                hi = mid;
                            }
                            else
                            {
                                lo = mid;
                            }
                        }
                    }

                    if (curX - bestX >= 5.0)
                    {
                        var cand = p with { OriginX = Math.Round(bestX, 2) };
                        if (ContourPocketRefiner.CanPlace(cand, st.Placements, idx, options, st.SheetIndex))
                        {
                            p = cand;
                            changedThisPart = true;
                        }
                    }
                }

                if (changedThisPart)
                {
                    UpdateEntryInState(st, idx, p, entry);
                    movedAny = true;
                }
            }

            if (!movedAny) break;
        }
    }

    private static bool CanMovePartFast(
        SheetState st,
        int idx,
        PartGeometryCache.GeomEntry entry,
        double newX,
        double newY,
        NestingOptions options)
    {
        return CanPlaceFast(st, entry, newX, newY, options, skip1: idx, skip2: -1);
    }

    private static bool CanPlaceFast(
        SheetState st,
        PartGeometryCache.GeomEntry entry,
        double cx,
        double cy,
        NestingOptions options,
        int skip1 = -1,
        int skip2 = -1)
    {
        double w = entry.Shape.Bounds.Width;
        double h = entry.Shape.Bounds.Height;
        if (cx < options.MarginMm - 1e-6 ||
            cy < options.MarginMm - 1e-6 ||
            cx + w > options.SheetWidthMm - options.MarginMm + 1e-6 ||
            cy + h > options.SheetHeightMm - options.MarginMm + 1e-6)
        {
            return false;
        }

        double g = options.GapMm;
        var overlaps = new List<int>(8);
        bool movingSolid = entry.FillRatio >= 0.96;
        for (int j = 0; j < st.Placements.Count; j++)
        {
            if (j == skip1 || j == skip2) continue;
            var ob = st.Boxes[j];
            if (cx + w + g <= ob.MinX || ob.MaxX + g <= cx ||
                cy + h + g <= ob.MinY || ob.MaxY + g <= cy)
                continue;

            if (movingSolid && st.FillRatios[j] >= 0.96)
                return false;

            overlaps.Add(j);
        }

        if (overlaps.Count == 0)
            return true;

        var world = Translate(entry.Shape.Paths, cx, cy);
        foreach (int j in overlaps)
        {
            if (Clipper.Intersect(world, st.InflatedPaths[j], FillRule.NonZero).Count > 0)
                return false;
        }

        var inflated = Translate(entry.Inflated, cx, cy);
        foreach (int j in overlaps)
        {
            if (Clipper.Intersect(st.WorldPaths[j], inflated, FillRule.NonZero).Count > 0)
                return false;
        }

        return true;
    }

    private static List<FreeRegion> GetFreeRegions(SheetState st, NestingOptions options)
    {
        if (st.CachedFreeRegions != null)
            return st.CachedFreeRegions;

        var sheetRect = new Path64
        {
            new Point64((long)Math.Round(options.MarginMm * Scale), (long)Math.Round(options.MarginMm * Scale)),
            new Point64((long)Math.Round((options.SheetWidthMm - options.MarginMm) * Scale), (long)Math.Round(options.MarginMm * Scale)),
            new Point64((long)Math.Round((options.SheetWidthMm - options.MarginMm) * Scale), (long)Math.Round((options.SheetHeightMm - options.MarginMm) * Scale)),
            new Point64((long)Math.Round(options.MarginMm * Scale), (long)Math.Round((options.SheetHeightMm - options.MarginMm) * Scale))
        };

        var obstacles = new Paths64(st.InflatedPaths.Count * 2);
        foreach (var inf in st.InflatedPaths)
            obstacles.AddRange(inf);

        Paths64 diff;
        if (obstacles.Count == 0)
        {
            diff = new Paths64 { sheetRect };
        }
        else
        {
            var clip = new Clipper64();
            clip.AddSubject(sheetRect);
            clip.AddClip(obstacles);
            diff = new Paths64();
            clip.Execute(ClipType.Difference, FillRule.NonZero, diff);
        }

        var regions = new List<FreeRegion>(diff.Count);
        foreach (var poly in diff)
        {
            if (poly.Count < 3) continue;
            double areaScaled = Clipper.Area(poly);
            if (areaScaled <= 0) continue; // child island holes inside free void
            double areaMm2 = areaScaled / (Scale * Scale);
            if (areaMm2 < 2500.0) continue;

            long minX = long.MaxValue, minY = long.MaxValue;
            long maxX = long.MinValue, maxY = long.MinValue;
            foreach (var pt in poly)
            {
                if (pt.X < minX) minX = pt.X;
                if (pt.Y < minY) minY = pt.Y;
                if (pt.X > maxX) maxX = pt.X;
                if (pt.Y > maxY) maxY = pt.Y;
            }
            var box = new Bounds2D(minX / Scale, minY / Scale, maxX / Scale, maxY / Scale);
            regions.Add(new FreeRegion(poly, box, areaMm2));
        }

        regions.Sort((a, b) => b.AreaMm2.CompareTo(a.AreaMm2));
        st.CachedFreeRegions = regions;
        return regions;
    }

    private static double[] BuildCandidateAngles(PartDefinition part, double currentAngle, double fillRatio, int rotationStep)
    {
        if (rotationStep >= 90)
        {
            var ortho = AdaptiveAngleHelper.GetCoarseAngles(part, rotationStep);
            double norm = PlacementGeometry.Normalize(currentAngle);
            if (ortho.Any(a => Math.Abs(a - norm) < 0.5))
                return new[] { norm }.Concat(ortho.Where(a => Math.Abs(a - norm) >= 0.5)).ToArray();
            return ortho;
        }

        var result = new List<double>(16);
        void AddAngle(double a)
        {
            double n = PlacementGeometry.Normalize(a);
            if (!result.Any(x => Math.Abs(x - n) < 0.35 || Math.Abs(360.0 - Math.Abs(x - n)) < 0.35))
                result.Add(n);
        }

        // Always try current + orthogonal orientations first so clean parts remain orthogonal when possible.
        AddAngle(currentAngle);
        AddAngle(0);
        AddAngle(90);
        AddAngle(180);
        AddAngle(270);

        var coarse = AdaptiveAngleHelper.GetCoarseAngles(part, rotationStep);
        if (fillRatio < 0.55)
        {
            // Slender/concave/L-parts gain heavily from oblique rotations (e.g. 15°/105°/195°/285°).
            foreach (double a in coarse) AddAngle(a);
            // Also include explicit dominant step offsets ±step around 0/90/180/270 if coarse truncated at 14.
            int step = Math.Max(15, rotationStep);
            for (int baseA = 0; baseA < 360; baseA += 90)
            {
                AddAngle(baseA + step);
                AddAngle(baseA - step);
            }
        }
        else
        {
            foreach (double a in coarse.Where(x => x % 90 != 0).Take(4))
                AddAngle(a);
        }

        return result.ToArray();
    }

    private static bool TryPlaceDonorAcrossSheets(
        NestingPlacement donor,
        List<SheetState> sheets,
        NestingOptions options,
        int rotationStep,
        PartGeometryCache cache,
        Stopwatch watch,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        double donorFill = GetFillRatio(donor, cache);
        var angles = BuildCandidateAngles(donor.Part, donor.RotationDegrees, donorFill, rotationStep);
        var mirrors = donor.Part.AllowAutoMirror
            ? new[] { donor.Mirrored, !donor.Mirrored }
            : new[] { donor.Mirrored };

        // Check sheets with largest available free-region area first
        var sheetOrder = sheets
            .Select(st => (State: st, MaxFree: GetFreeRegions(st, options).FirstOrDefault()?.AreaMm2 ?? 0.0))
            .OrderByDescending(x => x.MaxFree)
            .ToArray();

        foreach (var (st, _) in sheetOrder)
        {
            if (watch.Elapsed >= budget) break;
            if (TryPlaceOnSingleSheet(
                    donor, st, options, cache, angles, mirrors,
                    restrictSearchBounds: null, skip1: -1, skip2: -1,
                    watch, budget, cancellationToken, out var placed))
            {
                var entry = cache.Get(placed.Part, placed.RotationDegrees, placed.Mirrored);
                if (entry != null)
                {
                    AddEntryToState(st, placed, entry);
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryPlaceOnSingleSheet(
        NestingPlacement donor,
        SheetState st,
        NestingOptions options,
        PartGeometryCache cache,
        double[] angles,
        bool[] mirrors,
        Bounds2D? restrictSearchBounds,
        int skip1,
        int skip2,
        Stopwatch watch,
        TimeSpan budget,
        CancellationToken cancellationToken,
        out NestingPlacement resultPlacement)
    {
        resultPlacement = donor;
        double sep = options.GapMm + GuardMm;
        var regions = GetFreeRegions(st, options);
        if (regions.Count == 0 && restrictSearchBounds == null)
            return false;

        var candidateRegions = restrictSearchBounds is { } rb
            ? new List<FreeRegion> { new(new Path64(), rb, rb.Width * rb.Height) }
            : regions;

        var orthoAngles = angles.Where(a => Math.Abs(a % 90.0) < 0.1).ToArray();
        var obliqueAngles = angles.Where(a => Math.Abs(a % 90.0) >= 0.1).ToArray();

        void TryAngleGroupInRegion(
            FreeRegion reg,
            double[] angleGroup,
            ref NestingPlacement? groupBest,
            ref double groupBestScore)
        {
            foreach (double deg in angleGroup)
            {
                if (watch.Elapsed >= budget) break;
                foreach (bool mir in mirrors)
                {
                    if (watch.Elapsed >= budget) break;
                    cancellationToken.ThrowIfCancellationRequested();

                    var entry = cache.Get(donor.Part, deg, mir);
                    if (entry == null) continue;

                    var dims = entry.Shape.Bounds;
                    double w = dims.Width, h = dims.Height;
                    double sheetMaxX = options.SheetWidthMm - options.MarginMm - w;
                    double sheetMaxY = options.SheetHeightMm - options.MarginMm - h;
                    if (sheetMaxX < options.MarginMm - 1e-5 || sheetMaxY < options.MarginMm - 1e-5)
                        continue;

                    // Area check is an exact polygon lower bound (always safe even for oblique rotated AABBs).
                    if (reg.AreaMm2 < entry.MaterialAreaMm2 * 0.96)
                        continue;

                    // Near-solid parts MUST fit the region's AABB closely; low-fill L-shapes at oblique angles can overhang corners safely.
                    if (entry.FillRatio >= 0.88 && restrictSearchBounds == null)
                    {
                        if (reg.Box.Width + 0.5 < w || reg.Box.Height + 0.5 < h)
                            continue;
                    }
                    else if (restrictSearchBounds == null)
                    {
                        double regSpan = Math.Max(reg.Box.Width, reg.Box.Height);
                        double minPartDim = Math.Min(w, h);
                        if (regSpan + 1.0 < minPartDim)
                            continue;
                    }

                    // Build anchor coords inside/near this free region
                    var coords = new List<(double X, double Y)>(160);
                    var seen = new HashSet<(long, long)>();
                    double padX = entry.FillRatio < 0.72 ? w * 0.35 : 0.5;
                    double padY = entry.FillRatio < 0.72 ? h * 0.35 : 0.5;
                    double minCandX = Math.Max(options.MarginMm, reg.Box.MinX - padX);
                    double maxCandX = Math.Min(sheetMaxX, reg.Box.MaxX - w + padX);
                    double minCandY = Math.Max(options.MarginMm, reg.Box.MinY - padY);
                    double maxCandY = Math.Min(sheetMaxY, reg.Box.MaxY - h + padY);
                    if (maxCandX < minCandX) maxCandX = minCandX;
                    if (maxCandY < minCandY) maxCandY = minCandY;

                    void AddPt(double cx, double cy)
                    {
                        if (!double.IsFinite(cx) || !double.IsFinite(cy)) return;
                        if (cx < options.MarginMm - 0.05 || cx > sheetMaxX + 0.05 ||
                            cy < options.MarginMm - 0.05 || cy > sheetMaxY + 0.05)
                            return;
                        double sx = Math.Clamp(cx, options.MarginMm, sheetMaxX);
                        double sy = Math.Clamp(cy, options.MarginMm, sheetMaxY);
                        long qx = (long)Math.Round(sx * 20), qy = (long)Math.Round(sy * 20);
                        if (seen.Add((qx, qy)))
                            coords.Add((qx / 20.0, qy / 20.0));
                    }

                    // 1. Always add the 4 region AABB corners FIRST so tight left-bottom anchors are never dropped.
                    double cMinX = Math.Clamp(reg.Box.MinX, options.MarginMm, sheetMaxX);
                    double cMaxX = Math.Clamp(reg.Box.MaxX - w, options.MarginMm, sheetMaxX);
                    double cMinY = Math.Clamp(reg.Box.MinY, options.MarginMm, sheetMaxY);
                    double cMaxY = Math.Clamp(reg.Box.MaxY - h, options.MarginMm, sheetMaxY);
                    AddPt(cMinX, cMinY);
                    AddPt(cMaxX, cMinY);
                    AddPt(cMinX, cMaxY);
                    AddPt(cMaxX, cMaxY);

                    // 2. Pairwise NFP / zipper contacts (full stride sample, prioritizing interlocking overlaps).
                    for (int j = 0; j < st.Placements.Count; j++)
                    {
                        if (j == skip1 || j == skip2) continue;
                        if (st.FillRatios[j] >= 0.94 && restrictSearchBounds == null) continue;
                        var jb = st.Boxes[j];
                        if (jb.MaxX < reg.Box.MinX - sep - 25 || jb.MinX > reg.Box.MaxX + sep + 25 ||
                            jb.MaxY < reg.Box.MinY - sep - 25 || jb.MinY > reg.Box.MaxY + sep + 25)
                            continue;

                        var nfp = cache.GetNfp(st.Shapes[j], entry.Shape, sep);
                        if (nfp.Length == 0) continue;

                        var overlapPts = new List<(double X, double Y)>(64);
                        var otherPts = new List<(double X, double Y)>(64);
                        foreach (var v in nfp)
                        {
                            double nx = st.Placements[j].OriginX + v.X;
                            double ny = st.Placements[j].OriginY + v.Y;
                            if (nx < minCandX - 5 || nx > maxCandX + 5 || ny < minCandY - 5 || ny > maxCandY + 5)
                                continue;
                            bool overlapsJ = nx < jb.MaxX + options.GapMm && nx + w + options.GapMm > jb.MinX &&
                                ny < jb.MaxY + options.GapMm && ny + h + options.GapMm > jb.MinY;
                            if (overlapsJ) overlapPts.Add((nx, ny));
                            else otherPts.Add((nx, ny));
                        }

                        static void StrideAdd(List<(double X, double Y)> src, int cap, Action<double, double> emit)
                        {
                            if (src.Count <= cap)
                            {
                                foreach (var pt in src) emit(pt.X, pt.Y);
                                return;
                            }
                            for (int k = 0; k < cap; k++)
                            {
                                var pt = src[(int)((long)k * src.Count / cap)];
                                emit(pt.X, pt.Y);
                            }
                        }

                        StrideAdd(overlapPts, 40, AddPt);
                        StrideAdd(otherPts, 16, AddPt);
                    }

                    // 3. Polygon vertices + 5x5 uniform interior grid
                    if (reg.Poly.Count >= 3)
                    {
                        int stepV = Math.Max(1, reg.Poly.Count / 16);
                        for (int vi = 0; vi < reg.Poly.Count; vi += stepV)
                        {
                            double vx = reg.Poly[vi].X / Scale;
                            double vy = reg.Poly[vi].Y / Scale;
                            AddPt(vx, vy);
                            AddPt(vx - w, vy);
                            AddPt(vx, vy - h);
                            AddPt(vx - w, vy - h);
                        }
                    }
                    for (int iy = 0; iy < 5; iy++)
                    {
                        double gy = cMinY + (cMaxY - cMinY) * iy / 4.0;
                        for (int ix = 0; ix < 5; ix++)
                        {
                            double gx = cMinX + (cMaxX - cMinX) * ix / 4.0;
                            AddPt(gx, gy);
                        }
                    }

                    // Sort left-bottom tightly so leftmost pocket corner & tight zipper anchors test first
                    coords.Sort((a, b) => (a.X + 0.35 * a.Y).CompareTo(b.X + 0.35 * b.Y));

                    int validInRegion = 0;
                    foreach (var (cx, cy) in coords)
                    {
                        if (watch.Elapsed >= budget) break;
                        if (!CanPlaceFast(st, entry, cx, cy, options, skip1, skip2))
                            continue;

                        var cand = donor with
                        {
                            OriginX = cx,
                            OriginY = cy,
                            RotationDegrees = deg,
                            Mirrored = mir,
                            SheetIndex = st.SheetIndex
                        };

                        // Confirm with full analytical safety against sheet parts (ignoring skipped blockers if any).
                        if (!ValidateAgainstState(cand, st, options, skip1, skip2))
                            continue;

                        bool interlocked = false;
                        if (entry.FillRatio < 0.92)
                        {
                            for (int j = 0; j < st.Placements.Count; j++)
                            {
                                if (j == skip1 || j == skip2 || st.FillRatios[j] >= 0.94) continue;
                                var jb = st.Boxes[j];
                                if (cx < jb.MaxX + options.GapMm && cx + w + options.GapMm > jb.MinX &&
                                    cy < jb.MaxY + options.GapMm && cy + h + options.GapMm > jb.MinY)
                                {
                                    interlocked = true;
                                    break;
                                }
                            }
                        }

                        // Prefer compact placement toward bottom-left / tightest frontier, rewarding zipper interlocking
                        double fitScore = cx + 0.45 * cy +
                            (Math.Abs(deg % 90) > 0.1 ? 80.0 : 0.0) -
                            (interlocked ? 120.0 : 0.0);
                        if (fitScore < groupBestScore)
                        {
                            groupBestScore = fitScore;
                            groupBest = cand;
                        }
                        if (++validInRegion >= 12) break;
                    }
                }
            }
        }

        foreach (var reg in candidateRegions)
        {
            if (watch.Elapsed >= budget) break;
            cancellationToken.ThrowIfCancellationRequested();

            NestingPlacement? regBest = null;
            double regBestScore = double.PositiveInfinity;
            if (orthoAngles.Length > 0)
                TryAngleGroupInRegion(reg, orthoAngles, ref regBest, ref regBestScore);
            if (regBest != null)
            {
                resultPlacement = regBest;
                return true;
            }

            if (obliqueAngles.Length > 0)
                TryAngleGroupInRegion(reg, obliqueAngles, ref regBest, ref regBestScore);
            if (regBest != null)
            {
                resultPlacement = regBest;
                return true;
            }
        }

        return false;
    }

    private static bool TryRotateNeighborToFit(
        NestingPlacement donor,
        List<SheetState> sheets,
        NestingOptions options,
        int rotationStep,
        PartGeometryCache cache,
        Stopwatch watch,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        double donorFill = GetFillRatio(donor, cache);
        double donorArea = GetMaterialArea(donor, cache);
        var donorAngles = BuildCandidateAngles(donor.Part, donor.RotationDegrees, donorFill, rotationStep);
        var donorMirrors = donor.Part.AllowAutoMirror
            ? new[] { donor.Mirrored, !donor.Mirrored }
            : new[] { donor.Mirrored };

        // Rank movable medium concave parts globally across ALL earlier sheets by combined free space
        var candidates = new List<(SheetState St, int J, FreeRegion NearbyReg, double CombinedArea)>();
        foreach (var st in sheets)
        {
            if (watch.Elapsed >= budget) break;
            var regions = GetFreeRegions(st, options);
            if (regions.Count == 0) continue;

            for (int j = 0; j < st.Placements.Count; j++)
            {
                if (st.FillRatios[j] >= 0.90) continue;
                var jb = st.Boxes[j];
                double jbArea = jb.Width * jb.Height;
                if (jbArea < 12_000.0 || jbArea > 180_000.0 || Math.Max(jb.Width, jb.Height) > 550.0)
                    continue;

                foreach (var reg in regions)
                {
                    if (reg.Box.MaxX >= jb.MinX - 45 && reg.Box.MinX <= jb.MaxX + 45 &&
                        reg.Box.MaxY >= jb.MinY - 45 && reg.Box.MinY <= jb.MaxY + 45 &&
                        reg.AreaMm2 + st.MaterialAreas[j] >= donorArea + st.MaterialAreas[j] * 0.95)
                    {
                        candidates.Add((st, j, reg, reg.AreaMm2 + st.MaterialAreas[j]));
                        break;
                    }
                }
            }
        }

        foreach (var (st, j, nearbyReg, _) in candidates.OrderByDescending(c => c.CombinedArea).Take(12))
        {
            if (watch.Elapsed >= budget) break;
            cancellationToken.ThrowIfCancellationRequested();

            var jb = st.Boxes[j];
            var neighbor = st.Placements[j];
            double curRot = PlacementGeometry.Normalize(neighbor.RotationDegrees);
            var altAngles = AdaptiveAngleHelper.GetCoarseAngles(neighbor.Part, 90)
                .Where(a => Math.Abs(a - curRot) > 1.0 && Math.Abs(360.0 - Math.Abs(a - curRot)) > 1.0)
                .ToArray();
            if (altAngles.Length == 0) continue;

            var searchBox = new Bounds2D(
                Math.Max(options.MarginMm, Math.Min(jb.MinX, nearbyReg.Box.MinX) - 40),
                Math.Max(options.MarginMm, Math.Min(jb.MinY, nearbyReg.Box.MinY) - 40),
                Math.Min(options.SheetWidthMm - options.MarginMm, Math.Max(jb.MaxX, nearbyReg.Box.MaxX) + 40),
                Math.Min(options.SheetHeightMm - options.MarginMm, Math.Max(jb.MaxY, nearbyReg.Box.MaxY) + 40));

            if (!TryPlaceOnSingleSheet(
                    neighbor, st, options, cache, altAngles, new[] { neighbor.Mirrored },
                    searchBox, skip1: j, skip2: -1, watch, budget, cancellationToken, out var rotatedNeighbor))
                continue;

            var rotEntry = cache.Get(rotatedNeighbor.Part, rotatedNeighbor.RotationDegrees, rotatedNeighbor.Mirrored);
            if (rotEntry == null) continue;

            // Temporarily swap j -> rotatedNeighbor and see if donor now fits into the updated local neighborhood
            var savedP = st.Placements[j];
            var savedEntry = cache.Get(savedP.Part, savedP.RotationDegrees, savedP.Mirrored)!;
            UpdateEntryInState(st, j, rotatedNeighbor, rotEntry);

            if (TryPlaceOnSingleSheet(
                    donor, st, options, cache, donorAngles, donorMirrors,
                    searchBox, skip1: -1, skip2: -1, watch, budget, cancellationToken, out var placedDonor))
            {
                var donorEntry = cache.Get(placedDonor.Part, placedDonor.RotationDegrees, placedDonor.Mirrored);
                if (donorEntry != null)
                {
                    AddEntryToState(st, placedDonor, donorEntry);
                    return true;
                }
            }

            // Revert j if donor still didn't fit
            UpdateEntryInState(st, j, savedP, savedEntry);
        }

        return false;
    }

    private static bool TryEvictBlockerAcrossSheets(
        NestingPlacement donor,
        List<SheetState> sheets,
        NestingOptions options,
        int rotationStep,
        PartGeometryCache cache,
        Stopwatch watch,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        double donorFill = GetFillRatio(donor, cache);
        double donorArea = GetMaterialArea(donor, cache);
        var donorAngles = BuildCandidateAngles(donor.Part, donor.RotationDegrees, donorFill, rotationStep);
        var donorOrtho = donorAngles.Where(a => Math.Abs(a % 90.0) < 0.1).ToArray();
        var fastDonorAngles = (donorFill < 0.50 || donorOrtho.Length == 0) ? donorAngles : donorOrtho;
        var donorMirrors = donor.Part.AllowAutoMirror
            ? new[] { donor.Mirrored, !donor.Mirrored }
            : new[] { donor.Mirrored };

        // Rank movable blockers globally across ALL earlier sheets (preferring thin L-parts & large combined space)
        var blockers = new List<(SheetState St, int Index, FreeRegion Region, double Priority)>();
        foreach (var st in sheets)
        {
            if (watch.Elapsed >= budget) break;
            var regions = GetFreeRegions(st, options);
            if (regions.Count == 0) continue;

            for (int b = 0; b < st.Placements.Count; b++)
            {
                if (st.FillRatios[b] >= 0.85 && st.MaterialAreas[b] > donorArea * 1.15)
                    continue;

                var bb = st.Boxes[b];
                foreach (var reg in regions)
                {
                    if (reg.Box.MaxX >= bb.MinX - 35 && reg.Box.MinX <= bb.MaxX + 35 &&
                        reg.Box.MaxY >= bb.MinY - 35 && reg.Box.MinY <= bb.MaxY + 35 &&
                        reg.AreaMm2 + st.MaterialAreas[b] >= donorArea * 0.96)
                    {
                        double prio = (st.FillRatios[b] < 0.50 ? 0.0 : 1.0) * 1e6 +
                            st.MaterialAreas[b] - reg.AreaMm2 * 0.05;
                        blockers.Add((st, b, reg, prio));
                        break;
                    }
                }
            }
        }

        foreach (var (st, bIdx, nearReg, _) in blockers.OrderBy(x => x.Priority).Take(12))
        {
            if (watch.Elapsed >= budget) break;
            cancellationToken.ThrowIfCancellationRequested();

            var blocker = st.Placements[bIdx];
            var bb = st.Boxes[bIdx];
            var combinedBox = new Bounds2D(
                Math.Max(options.MarginMm, Math.Min(bb.MinX, nearReg.Box.MinX) - 10),
                Math.Max(options.MarginMm, Math.Min(bb.MinY, nearReg.Box.MinY) - 10),
                Math.Min(options.SheetWidthMm - options.MarginMm, Math.Max(bb.MaxX, nearReg.Box.MaxX) + 10),
                Math.Min(options.SheetHeightMm - options.MarginMm, Math.Max(bb.MaxY, nearReg.Box.MaxY) + 10));

            if (!TryPlaceOnSingleSheet(
                    donor, st, options, cache, fastDonorAngles, donorMirrors,
                    combinedBox, skip1: bIdx, skip2: -1, watch, budget, cancellationToken, out var placedDonor))
                continue;

            var donorEntry = cache.Get(placedDonor.Part, placedDonor.RotationDegrees, placedDonor.Mirrored);
            var blockerEntry = cache.Get(blocker.Part, blocker.RotationDegrees, blocker.Mirrored);
            if (donorEntry == null || blockerEntry == null) continue;

            // Tentatively replace blocker in-place with placedDonor on st (preserving all other indices),
            // then re-home blocker onto ANY earlier sheet.
            UpdateEntryInState(st, bIdx, placedDonor, donorEntry);

            double bFill = blockerEntry.FillRatio;
            var bAngles = BuildCandidateAngles(blocker.Part, blocker.RotationDegrees, bFill, rotationStep);
            var bMirrors = blocker.Part.AllowAutoMirror
                ? new[] { blocker.Mirrored, !blocker.Mirrored }
                : new[] { blocker.Mirrored };

            bool rehomed = false;
            // Prefer other sheets before the same sheet so crowded cavities breathe
            var rehomeOrder = sheets.OrderBy(s => s.SheetIndex == st.SheetIndex ? 1 : 0).ToArray();
            foreach (var targetSt in rehomeOrder)
            {
                if (watch.Elapsed >= budget) break;
                if (TryPlaceOnSingleSheet(
                        blocker, targetSt, options, cache, bAngles, bMirrors,
                        restrictSearchBounds: null, skip1: -1, skip2: -1,
                        watch, budget, cancellationToken, out var rehomedBlocker))
                {
                    var rbEntry = cache.Get(rehomedBlocker.Part, rehomedBlocker.RotationDegrees, rehomedBlocker.Mirrored);
                    if (rbEntry != null)
                    {
                        AddEntryToState(targetSt, rehomedBlocker, rbEntry);
                        rehomed = true;
                        break;
                    }
                }
            }

            if (rehomed)
                return true;

            // Revert in-place if blocker could not be re-homed
            UpdateEntryInState(st, bIdx, blocker, blockerEntry);
        }

        return false;
    }

    private static bool ValidateAgainstState(
        NestingPlacement candidate,
        SheetState st,
        NestingOptions options,
        int skip1,
        int skip2)
    {
        if (skip1 < 0 && skip2 < 0)
            return ContourPocketRefiner.CanPlace(candidate, st.Placements, -1, options, st.SheetIndex);

        var filtered = new List<NestingPlacement>(st.Placements.Count);
        for (int i = 0; i < st.Placements.Count; i++)
        {
            if (i != skip1 && i != skip2)
                filtered.Add(st.Placements[i]);
        }
        return ContourPocketRefiner.CanPlace(candidate, filtered, -1, options, st.SheetIndex);
    }

    private static Paths64 Translate(Paths64 paths, double dx, double dy)
    {
        long x = checked((long)Math.Round(dx * Scale));
        long y = checked((long)Math.Round(dy * Scale));
        var result = new Paths64(paths.Count);
        foreach (var path in paths)
        {
            var target = new Path64(path.Count);
            foreach (var p in path)
                target.Add(new Point64(p.X + x, p.Y + y));
            result.Add(target);
        }
        return result;
    }
}

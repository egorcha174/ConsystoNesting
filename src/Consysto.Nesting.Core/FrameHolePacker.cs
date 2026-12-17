using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Clipper2Lib;

namespace Consysto.Nesting.Core;

/// <summary>
/// Multi-part recursive cavity packer for closed frame openings (including nested
/// "matryoshka" holes such as small bars inside a ring inside a large frame).
/// </summary>
public static class FrameHolePacker
{
    private const double Scale = NestingPolygonGeometry.Scale;
    private const double GuardMm = 0.18;
    private const double MinHoleAreaMm2 = 12_000.0;
    private const double MinHoleSideMm = 60.0;

    private enum HoleScanPolicy
    {
        RightBottom = 0,
        LeftBottom = 1,
        BottomRight = 2,
        TopRight = 3,
        TopLeft = 4,
        MixedWallHug = 5
    }

    private enum PoolOrder
    {
        SlenderFirstThenArea = 0,
        AreaDesc = 1,
        MaxDimDesc = 2,
        HollowFirstThenSlender = 3
    }

    private readonly record struct RowSpan(int RowOffset, int PopCount, int FirstWord, int LastWord);

    private sealed class PartMask
    {
        public required int WidthCells { get; init; }
        public required int HeightCells { get; init; }
        public required int Stride { get; init; }
        public required ulong[] Bits { get; init; }
        public required RowSpan[] NonEmptyRows { get; init; }
    }

    private sealed class HoleGrid
    {
        public readonly int Width;
        public readonly int Height;
        public readonly int Stride;
        public readonly ulong[] Bits;
        public readonly int[] RowFreeCount;
        public long FreeCells;

        public HoleGrid(int width, int height, ulong[] baseBits)
        {
            Width = width;
            Height = height;
            Stride = (width + 63) >> 6;
            Bits = (ulong[])baseBits.Clone();
            RowFreeCount = new int[height];
            RefreshStats();
        }

        public HoleGrid Clone()
        {
            var copy = new HoleGrid(Width, Height, Bits);
            return copy;
        }

        public void RefreshStats()
        {
            long free = 0;
            int tailBits = Width & 63;
            ulong validLastMask = tailBits == 0 ? ulong.MaxValue : ((1UL << tailBits) - 1UL);
            for (int r = 0; r < Height; r++)
            {
                int rowBase = r * Stride;
                int occ = 0;
                for (int w = 0; w < Stride - 1; w++)
                    occ += BitOperations.PopCount(Bits[rowBase + w]);
                if (Stride > 0)
                    occ += BitOperations.PopCount(Bits[rowBase + Stride - 1] & validLastMask);
                int rowFree = Math.Max(0, Width - occ);
                RowFreeCount[r] = rowFree;
                free += rowFree;
            }
            FreeCells = free;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Collides(PartMask mask, int gx, int gy)
        {
            if (gx < 0 || gy < 0 || gx + mask.WidthCells > Width || gy + mask.HeightCells > Height)
                return true;
            int bitShift = gx & 63;
            int wordShift = gx >> 6;
            var mBits = mask.Bits;
            var rows = mask.NonEmptyRows;
            for (int i = 0; i < rows.Length; i++)
            {
                ref readonly var row = ref rows[i];
                int gRow = gy + row.RowOffset;
                if (RowFreeCount[gRow] < row.PopCount) return true;
                int gBase = gRow * Stride + wordShift;
                int mBase = row.RowOffset * mask.Stride;
                if (bitShift == 0)
                {
                    for (int w = row.FirstWord; w <= row.LastWord; w++)
                        if ((Bits[gBase + w] & mBits[mBase + w]) != 0UL) return true;
                }
                else
                {
                    int rShift = 64 - bitShift;
                    for (int w = row.FirstWord; w <= row.LastWord; w++)
                    {
                        ulong mw = mBits[mBase + w];
                        if ((Bits[gBase + w] & (mw << bitShift)) != 0UL) return true;
                        int gNext = wordShift + w + 1;
                        if (gNext < Stride && (Bits[gRow * Stride + gNext] & (mw >> rShift)) != 0UL) return true;
                    }
                }
            }
            return false;
        }

        public void StampInflated(Paths64 worldInflated, double originX, double originY, double cellMm)
        {
            if (worldInflated.Count == 0) return;
            var polyList = ExtractPolysMm(worldInflated);
            if (polyList.Count == 0) return;

            var xs = new List<double>(32);
            for (int r = 0; r < Height; r++)
            {
                double y = originY + (r + 0.5) * cellMm;
                xs.Clear();
                for (int pi = 0; pi < polyList.Count; pi++)
                {
                    var pts = polyList[pi];
                    int n = pts.Length;
                    for (int i = 0, j = n - 1; i < n; j = i++)
                    {
                        double y0 = pts[j].Y, y1 = pts[i].Y;
                        if ((y0 <= y && y1 > y) || (y1 <= y && y0 > y))
                        {
                            double x0 = pts[j].X, x1 = pts[i].X;
                            xs.Add(x0 + (y - y0) * (x1 - x0) / (y1 - y0));
                        }
                    }
                }
                if (xs.Count < 2) continue;
                xs.Sort();
                int rowBase = r * Stride;
                for (int k = 0; k + 1 < xs.Count; k += 2)
                {
                    int c0 = Math.Clamp((int)Math.Floor((xs[k] - originX) / cellMm), 0, Width - 1);
                    int c1 = Math.Clamp((int)Math.Floor((xs[k + 1] - originX) / cellMm), 0, Width - 1);
                    for (int cx = c0; cx <= c1; cx++)
                        Bits[rowBase + (cx >> 6)] |= 1UL << (cx & 63);
                }
            }

            // Supercover outline so thin ribs are never skipped between scanlines.
            double stepMm = cellMm * 0.45;
            for (int pi = 0; pi < polyList.Count; pi++)
            {
                var pts = polyList[pi];
                int n = pts.Length;
                for (int i = 0, j = n - 1; i < n; j = i++)
                {
                    double x0 = pts[j].X, y0 = pts[j].Y;
                    double x1 = pts[i].X, y1 = pts[i].Y;
                    double dx = x1 - x0, dy = y1 - y0;
                    double dist = Math.Sqrt(dx * dx + dy * dy);
                    int steps = Math.Max(1, (int)Math.Ceiling(dist / stepMm));
                    for (int s = 0; s <= steps; s++)
                    {
                        double t = (double)s / steps;
                        int cx = (int)Math.Floor(((x0 + dx * t) - originX) / cellMm);
                        int cy = (int)Math.Floor(((y0 + dy * t) - originY) / cellMm);
                        if ((uint)cx < (uint)Width && (uint)cy < (uint)Height)
                            Bits[cy * Stride + (cx >> 6)] |= 1UL << (cx & 63);
                    }
                }
            }

            RefreshStats();
        }
    }

    private sealed class HostHoleInfo
    {
        public required int PlacementIndex { get; init; }
        public required NestingPlacement Host { get; init; }
        public required Bounds2D HostBox { get; init; }
        public required Paths64 WorldHoles { get; init; }
        public required Bounds2D HoleBox { get; init; }
        public required double TotalHoleAreaMm2 { get; init; }
    }

    private sealed class CandidateInfo
    {
        public required int OriginalIndex { get; init; }
        public required NestingPlacement Placement { get; init; }
        public required Bounds2D Bounds { get; init; }
        public required double MaterialArea { get; init; }
        public required double FillRatio { get; init; }
        public required double AspectRatio { get; init; }
        public required bool HasLargeHole { get; init; }
        public required bool OnFrontier { get; init; }
        public required bool AlreadyInside { get; init; }
    }

    private static readonly (PoolOrder Order, HoleScanPolicy Policy)[] TrialPlans =
    {
        (PoolOrder.SlenderFirstThenArea, HoleScanPolicy.MixedWallHug),
        (PoolOrder.SlenderFirstThenArea, HoleScanPolicy.RightBottom),
        (PoolOrder.AreaDesc, HoleScanPolicy.BottomRight),
        (PoolOrder.AreaDesc, HoleScanPolicy.LeftBottom),
        (PoolOrder.AreaDesc, HoleScanPolicy.TopRight),
        (PoolOrder.MaxDimDesc, HoleScanPolicy.MixedWallHug),
        (PoolOrder.HollowFirstThenSlender, HoleScanPolicy.LeftBottom),
        (PoolOrder.HollowFirstThenSlender, HoleScanPolicy.RightBottom)
    };

    public static NestingResult TryPackHoles(
        NestingResult source,
        int rotationStepDegrees,
        TimeSpan budget,
        Action<string>? report = null,
        CancellationToken cancellationToken = default)
    {
        if (source.Sheets.Count == 0 || budget <= TimeSpan.Zero)
            return source;

        var sw = Stopwatch.StartNew();
        var best = CloneResult(source);
        double bestScore = NestingQuality.EffectiveScore(best);
        bool improved = false;

        int trailingIndex = best.Sheets.Count - 1;
        var trailingSheet = best.Sheets[trailingIndex];
        if (trailingSheet.Placements.Count >= 2 && !cancellationToken.IsCancellationRequested && sw.Elapsed < budget)
        {
            var packed = TryPackSingleSheet(best, trailingIndex, rotationStepDegrees, budget - sw.Elapsed, cancellationToken);
            if (packed != null && LayoutSafety.ValidateAll(packed, out _))
            {
                double candScore = NestingQuality.EffectiveScore(packed);
                if (candScore + 1e-6 < bestScore)
                {
                    best = packed;
                    bestScore = candScore;
                    improved = true;
                }
            }
        }

        // On multi-sheet jobs, try pulling trailing-sheet parts into closed holes on earlier sheets.
        if (best.Sheets.Count > 1 && !cancellationToken.IsCancellationRequested && sw.Elapsed < budget)
        {
            var cross = TryPullTrailingIntoEarlierHoles(best, rotationStepDegrees, budget - sw.Elapsed, cancellationToken);
            if (cross != null && LayoutSafety.ValidateAll(cross, out _))
            {
                double candScore = NestingQuality.EffectiveScore(cross);
                if (cross.Sheets.Count < best.Sheets.Count || candScore + 1e-6 < bestScore)
                {
                    best = cross;
                    improved = true;
                }
            }
        }

        if (improved)
        {
            report?.Invoke(CoreLoc.T(
                "Упаковка деталей в окна рамок улучшена",
                "Frame-hole packing improved"));
            return best;
        }
        return source;
    }

    private static NestingResult? TryPackSingleSheet(
        NestingResult current,
        int sheetIndex,
        int rotationStepDegrees,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        if (budget <= TimeSpan.Zero) return null;
        var sw = Stopwatch.StartNew();
        var sheet = current.Sheets[sheetIndex];
        var options = current.OptionsFor(sheet);
        var placements = sheet.Placements;
        if (placements.Count < 2) return null;

        var hosts = FindClosedHoles(placements);
        if (hosts.Count == 0) return null;

        double sheetMaxX = options.MarginMm, sheetMaxY = options.MarginMm;
        var pBounds = new Bounds2D[placements.Count];
        for (int i = 0; i < placements.Count; i++)
        {
            pBounds[i] = PlacementGeometry.PlacedCutBounds(placements[i]);
            if (pBounds[i].MaxX > sheetMaxX) sheetMaxX = pBounds[i].MaxX;
            if (pBounds[i].MaxY > sheetMaxY) sheetMaxY = pBounds[i].MaxY;
        }

        double sep = options.GapMm + GuardMm;
        var maskCache = new Dictionary<(PartDefinition Part, long Angle1000, bool Mirrored), PartMask>(new PartOrientationKeyComparer());
        NestingResult? bestResult = null;
        double bestScore = NestingQuality.EffectiveScore(current);

        foreach (var host in hosts)
        {
            if (sw.Elapsed >= budget || cancellationToken.IsCancellationRequested) break;
            var candidate = TryPackHostOnSheet(
                current, sheetIndex, placements, pBounds, host,
                sheetMaxX, sheetMaxY, sep, options, rotationStepDegrees,
                maskCache, budget - sw.Elapsed, cancellationToken);
            if (candidate == null) continue;
            double candScore = NestingQuality.EffectiveScore(candidate);
            if (candScore + 1e-6 < bestScore)
            {
                bestResult = candidate;
                bestScore = candScore;
                // Recompute on improved layout? One pass per top host is enough and keeps budget predictable.
            }
        }

        return bestResult;
    }

    private static NestingResult? TryPullTrailingIntoEarlierHoles(
        NestingResult current,
        int rotationStepDegrees,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        if (budget <= TimeSpan.Zero || current.Sheets.Count < 2) return null;
        var sw = Stopwatch.StartNew();
        int tailIdx = current.Sheets.Count - 1;
        var tailSheet = current.Sheets[tailIdx];
        if (tailSheet.Placements.Count == 0) return null;

        var maskCache = new Dictionary<(PartDefinition Part, long Angle1000, bool Mirrored), PartMask>(new PartOrientationKeyComparer());
        var working = CloneResult(current);
        double bestScore = NestingQuality.EffectiveScore(working);
        bool anyMoved = false;

        for (int si = 0; si < working.Sheets.Count - 1; si++)
        {
            if (sw.Elapsed >= budget || cancellationToken.IsCancellationRequested) break;
            var targetSheet = working.Sheets[si];
            var hosts = FindClosedHoles(targetSheet.Placements);
            if (hosts.Count == 0) continue;

            var options = working.OptionsFor(targetSheet);
            double sep = options.GapMm + GuardMm;

            foreach (var host in hosts)
            {
                if (sw.Elapsed >= budget || cancellationToken.IsCancellationRequested) break;
                var tailPls = working.Sheets[^1].Placements;
                if (tailPls.Count == 0) break;

                var targetBounds = targetSheet.Placements.Select(PlacementGeometry.PlacedCutBounds).ToArray();
                var insideIndices = new List<int>();
                for (int i = 0; i < targetSheet.Placements.Count; i++)
                {
                    if (i == host.PlacementIndex) continue;
                    if (IsInsideHostHole(targetBounds[i], host))
                        insideIndices.Add(i);
                }

                var pool = new List<CandidateInfo>();
                foreach (int idx in insideIndices)
                    pool.Add(BuildCandidateInfo(idx, targetSheet.Placements[idx], targetBounds[idx], 0, 0, true, true));

                for (int ti = 0; ti < tailPls.Count && pool.Count < insideIndices.Count + 24; ti++)
                {
                    var tp = tailPls[ti];
                    var tb = PlacementGeometry.PlacedCutBounds(tp);
                    if (!FitsHoleBox(tb, host.HoleBox, sep)) continue;
                    pool.Add(BuildCandidateInfo(-1 - ti, tp, tb, 0, 0, true, false));
                }

                if (pool.Count == insideIndices.Count) continue;

                var packed = RunGridTrialsForHost(
                    host, pool, insideIndices.Count, options, sep, rotationStepDegrees,
                    maskCache, budget - sw.Elapsed, cancellationToken);
                if (packed == null) continue;

                var (placedInHole, absorbedTailNegativeIndices) = packed.Value;
                if (absorbedTailNegativeIndices.Count == 0) continue;

                var trial = CloneResult(working);
                var newTargetPls = new List<NestingPlacement>();
                var insideSet = new HashSet<int>(insideIndices);
                for (int i = 0; i < targetSheet.Placements.Count; i++)
                {
                    if (insideSet.Contains(i)) continue;
                    newTargetPls.Add(targetSheet.Placements[i]);
                }
                foreach (var pl in placedInHole)
                    newTargetPls.Add(pl with { SheetIndex = si });

                trial.Sheets[si].Placements.Clear();
                trial.Sheets[si].Placements.AddRange(newTargetPls);

                var absorbedTailSet = new HashSet<int>(absorbedTailNegativeIndices.Select(neg => -1 - neg));
                var remainingTail = new List<NestingPlacement>();
                for (int ti = 0; ti < trial.Sheets[^1].Placements.Count; ti++)
                {
                    if (!absorbedTailSet.Contains(ti))
                        remainingTail.Add(trial.Sheets[^1].Placements[ti]);
                }
                trial.Sheets[^1].Placements.Clear();
                trial.Sheets[^1].Placements.AddRange(remainingTail);
                if (trial.Sheets[^1].Placements.Count == 0)
                    trial.Sheets.RemoveAt(trial.Sheets.Count - 1);

                if (trial.TotalCount == current.TotalCount && LayoutSafety.ValidateAll(trial, out _))
                {
                    double sc = NestingQuality.EffectiveScore(trial);
                    if (trial.Sheets.Count < working.Sheets.Count || sc + 1e-6 < bestScore)
                    {
                        working = trial;
                        bestScore = sc;
                        anyMoved = true;
                        break;
                    }
                }
            }
        }

        return anyMoved ? working : null;
    }

    private static NestingResult? TryPackHostOnSheet(
        NestingResult current,
        int sheetIndex,
        IReadOnlyList<NestingPlacement> placements,
        Bounds2D[] pBounds,
        HostHoleInfo host,
        double sheetMaxX,
        double sheetMaxY,
        double sep,
        NestingOptions options,
        int rotationStepDegrees,
        Dictionary<(PartDefinition Part, long Angle1000, bool Mirrored), PartMask> maskCache,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        if (budget <= TimeSpan.Zero) return null;

        var insideIndices = new List<int>();
        var exteriorList = new List<CandidateInfo>();

        for (int i = 0; i < placements.Count; i++)
        {
            if (i == host.PlacementIndex) continue;
            var b = pBounds[i];
            if (IsInsideHostHole(b, host))
            {
                insideIndices.Add(i);
                continue;
            }
            if (!FitsHoleBox(b, host.HoleBox, sep)) continue;
            var info = BuildCandidateInfo(i, placements[i], b, sheetMaxX, sheetMaxY,
                onFrontier: b.MaxX >= sheetMaxX - 40.0 || b.MaxY >= sheetMaxY - 40.0,
                alreadyInside: false);
            if (info.MaterialArea < host.TotalHoleAreaMm2 * 0.95)
                exteriorList.Add(info);
        }

        if (exteriorList.Count == 0) return null;

        var pool = new List<CandidateInfo>(insideIndices.Count + exteriorList.Count);
        foreach (int idx in insideIndices)
        {
            pool.Add(BuildCandidateInfo(idx, placements[idx], pBounds[idx], sheetMaxX, sheetMaxY,
                onFrontier: false, alreadyInside: true));
        }

        foreach (var ext in exteriorList
            .OrderByDescending(c => c.OnFrontier)
            .ThenByDescending(c => c.MaterialArea))
        {
            pool.Add(ext);
        }

        var packed = RunGridTrialsForHost(
            host, pool, insideIndices.Count, options, sep, rotationStepDegrees,
            maskCache, budget, cancellationToken);
        if (packed == null) return null;

        var (placedInHole, absorbedOrigIndices) = packed.Value;
        if (absorbedOrigIndices.Count == 0) return null;

        var absorbedSet = new HashSet<int>(absorbedOrigIndices);
        foreach (int idx in insideIndices) absorbedSet.Add(idx);

        var trial = CloneResult(current);
        var nextSheetPls = new List<NestingPlacement>(placements.Count);
        for (int i = 0; i < placements.Count; i++)
        {
            if (absorbedSet.Contains(i)) continue;
            nextSheetPls.Add(placements[i]);
        }
        foreach (var pl in placedInHole)
            nextSheetPls.Add(pl with { SheetIndex = sheetIndex });

        trial.Sheets[sheetIndex].Placements.Clear();
        trial.Sheets[sheetIndex].Placements.AddRange(nextSheetPls);

        if (trial.TotalCount != current.TotalCount || !LayoutSafety.ValidateAll(trial, out _))
            return null;

        return trial;
    }

    private static (List<NestingPlacement> PlacedInHole, List<int> AbsorbedExteriorIndices)? RunGridTrialsForHost(
        HostHoleInfo host,
        List<CandidateInfo> pool,
        int requiredInsideCount,
        NestingOptions options,
        double sep,
        int rotationStepDegrees,
        Dictionary<(PartDefinition Part, long Angle1000, bool Mirrored), PartMask> maskCache,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        if (budget <= TimeSpan.Zero) return null;
        var sw = Stopwatch.StartNew();

        double originX = host.HoleBox.MinX;
        double originY = host.HoleBox.MinY;
        double holeW = host.HoleBox.Width;
        double holeH = host.HoleBox.Height;
        double cellMm = Math.Clamp(Math.Max(holeW, holeH) / 360.0, 1.0, 2.5);
        int gridW = Math.Max(1, (int)Math.Ceiling(holeW / cellMm));
        int gridH = Math.Max(1, (int)Math.Ceiling(holeH / cellMm));

        var baseBits = BuildBaseHoleGrid(host, originX, originY, gridW, gridH, cellMm, sep);
        if (baseBits == null) return null;
        var baseGrid = new HoleGrid(gridW, gridH, baseBits);
        if (baseGrid.FreeCells <= 0) return null;

        // Precompute allowed orientations per distinct PartDefinition in the pool.
        var oriLookup = new Dictionary<PartDefinition, (double Angle, bool Mirrored)[]>(ReferenceEqualityComparer.Instance);
        foreach (var c in pool)
        {
            if (!oriLookup.ContainsKey(c.Placement.Part))
                oriLookup[c.Placement.Part] = BuildAllowedOrientations(c.Placement.Part, c.FillRatio, rotationStepDegrees);
        }

        List<NestingPlacement>? bestPlaced = null;
        List<int>? bestAbsorbed = null;
        int bestAbsorbedCount = 0;
        double bestPlacedArea = 0;

        for (int ti = 0; ti < TrialPlans.Length; ti++)
        {
            if (sw.Elapsed >= budget || cancellationToken.IsCancellationRequested) break;
            var (order, policy) = TrialPlans[ti];
            var ordered = OrderPool(pool, order);
            var grid = baseGrid.Clone();
            var placedInHole = new List<NestingPlacement>(pool.Count);
            var checkList = new List<NestingPlacement>(pool.Count + 1) { host.Host };
            var absorbedExt = new List<int>();
            int placedInsideCount = 0;
            double absorbedArea = 0;

            foreach (var item in ordered)
            {
                if (sw.Elapsed >= budget || cancellationToken.IsCancellationRequested) break;
                if (grid.FreeCells <= 0) break;

                var oris = oriLookup[item.Placement.Part];
                var partPolicy = ResolvePolicyForPart(policy, item, holeW, holeH);
                if (!TryPlaceInHoleGrid(
                    item.Placement, item.Bounds, oris, partPolicy,
                    originX, originY, cellMm, grid, checkList, options, sep,
                    maskCache, sw, budget, cancellationToken, out var chosenPl, out var chosenInflated))
                {
                    if (item.AlreadyInside)
                    {
                        placedInsideCount = -1;
                        break;
                    }
                    continue;
                }

                placedInHole.Add(chosenPl!);
                checkList.Add(chosenPl!);
                grid.StampInflated(chosenInflated!, originX, originY, cellMm);

                if (item.AlreadyInside)
                    placedInsideCount++;
                else
                {
                    absorbedExt.Add(item.OriginalIndex);
                    absorbedArea += item.MaterialArea;
                }
            }

            if (placedInsideCount != requiredInsideCount || absorbedExt.Count == 0)
                continue;

            if (absorbedExt.Count > bestAbsorbedCount ||
                (absorbedExt.Count == bestAbsorbedCount && absorbedArea > bestPlacedArea + 1.0))
            {
                bestAbsorbedCount = absorbedExt.Count;
                bestPlacedArea = absorbedArea;
                bestPlaced = placedInHole;
                bestAbsorbed = absorbedExt;
                if (absorbedExt.Count == pool.Count - requiredInsideCount)
                    break; // All candidates absorbed!
            }
        }

        return bestPlaced != null && bestAbsorbed != null ? (bestPlaced, bestAbsorbed) : null;
    }

    private static bool TryPlaceInHoleGrid(
        NestingPlacement template,
        Bounds2D origBounds,
        (double Angle, bool Mirrored)[] orientations,
        HoleScanPolicy policy,
        double originX,
        double originY,
        double cellMm,
        HoleGrid grid,
        List<NestingPlacement> checkList,
        NestingOptions options,
        double sep,
        Dictionary<(PartDefinition Part, long Angle1000, bool Mirrored), PartMask> maskCache,
        Stopwatch budgetWatch,
        TimeSpan budget,
        CancellationToken cancellationToken,
        out NestingPlacement? bestPlacement,
        out Paths64? bestInflatedWorld)
    {
        bestPlacement = null;
        bestInflatedWorld = null;
        double bestScore = double.PositiveInfinity;

        for (int oi = 0; oi < orientations.Length; oi++)
        {
            if (budgetWatch.Elapsed >= budget || cancellationToken.IsCancellationRequested) break;
            var (angle, mirrored) = orientations[oi];
            var mask = GetOrCreatePartMask(template.Part, angle, mirrored, cellMm, maskCache);
            if (mask.WidthCells > grid.Width || mask.HeightCells > grid.Height) continue;

            int maxGx = grid.Width - mask.WidthCells;
            int maxGy = grid.Height - mask.HeightCells;
            int step = (mask.WidthCells >= 12 && mask.HeightCells >= 12) ? 2 : 1;
            bool TryCandidateCell(int gx, int gy, out NestingPlacement cand)
            {
                int fGx = gx, fGy = gy;
                if (step > 1)
                {
                    if (policy is HoleScanPolicy.RightBottom or HoleScanPolicy.TopRight or HoleScanPolicy.BottomRight)
                    {
                        if (fGx < maxGx && !grid.Collides(mask, fGx + 1, fGy)) fGx++;
                    }
                    else
                    {
                        if (fGx > 0 && !grid.Collides(mask, fGx - 1, fGy)) fGx--;
                    }
                    if (policy is HoleScanPolicy.TopRight or HoleScanPolicy.TopLeft)
                    {
                        if (fGy < maxGy && !grid.Collides(mask, fGx, fGy + 1)) fGy++;
                    }
                    else
                    {
                        if (fGy > 0 && !grid.Collides(mask, fGx, fGy - 1)) fGy--;
                    }
                }
                double wx = originX + fGx * cellMm;
                double wy = originY + fGy * cellMm;
                cand = template with { OriginX = wx, OriginY = wy, RotationDegrees = angle, Mirrored = mirrored };
                return ContourPocketRefiner.CanPlace(cand, checkList, -1, options, cand.SheetIndex);
            }

            bool isOrtho = Math.Abs(angle % 90.0) < 0.01;
            double orthoPen = isOrtho ? 0.0 : 500.0;

            bool xAsc = policy is HoleScanPolicy.LeftBottom or HoleScanPolicy.TopLeft;
            bool yAsc = policy is HoleScanPolicy.RightBottom or HoleScanPolicy.LeftBottom or HoleScanPolicy.BottomRight;
            bool xOuter = policy is HoleScanPolicy.RightBottom or HoleScanPolicy.LeftBottom;

            if (xOuter)
            {
                for (int gx = xAsc ? 0 : maxGx; xAsc ? gx <= maxGx : gx >= 0; gx = NextCoord(gx, maxGx, step, xAsc))
                {
                    for (int gy = yAsc ? 0 : maxGy; yAsc ? gy <= maxGy : gy >= 0; gy = NextCoord(gy, maxGy, step, yAsc))
                    {
                        if (budgetWatch.Elapsed >= budget || cancellationToken.IsCancellationRequested) goto NextOri;
                        if (grid.Collides(mask, gx, gy)) continue;
                        if (TryCandidateCell(gx, gy, out var cand))
                        {
                            double score = ScorePlacement(cand, policy, originX, originY, grid.Width * cellMm, grid.Height * cellMm) + orthoPen;
                            if (score < bestScore)
                            {
                                bestScore = score;
                                bestPlacement = cand;
                            }
                            goto NextOri;
                        }
                        }
                }
            }
            else
            {
                for (int gy = yAsc ? 0 : maxGy; yAsc ? gy <= maxGy : gy >= 0; gy = NextCoord(gy, maxGy, step, yAsc))
                {
                    for (int gx = xAsc ? 0 : maxGx; xAsc ? gx <= maxGx : gx >= 0; gx = NextCoord(gx, maxGx, step, xAsc))
                    {
                        if (budgetWatch.Elapsed >= budget || cancellationToken.IsCancellationRequested) goto NextOri;
                        if (grid.Collides(mask, gx, gy)) continue;
                        if (TryCandidateCell(gx, gy, out var cand))
                        {
                            double score = ScorePlacement(cand, policy, originX, originY, grid.Width * cellMm, grid.Height * cellMm) + orthoPen;
                            if (score < bestScore)
                            {
                                bestScore = score;
                                bestPlacement = cand;
                            }
                            goto NextOri;
                        }
                        }
                }
            }
        NextOri:;
        }

        if (bestPlacement == null) return false;
        bestInflatedWorld = BuildInflatedWorld(bestPlacement, sep);
        return bestInflatedWorld != null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int NextCoord(int cur, int max, int step, bool asc)
    {
        if (asc) return (cur < max && cur + step > max) ? max : cur + step;
        return (cur > 0 && cur - step < 0) ? 0 : cur - step;
    }

    private static double ScorePlacement(NestingPlacement pl, HoleScanPolicy policy, double ox, double oy, double w, double h)
    {
        double lx = pl.OriginX - ox;
        double ly = pl.OriginY - oy;
        return policy switch
        {
            HoleScanPolicy.RightBottom => (w - lx) * 100.0 + ly,
            HoleScanPolicy.LeftBottom => lx * 100.0 + ly,
            HoleScanPolicy.BottomRight => ly * 100.0 + (w - lx),
            HoleScanPolicy.TopRight => (h - ly) * 100.0 + (w - lx),
            HoleScanPolicy.TopLeft => (h - ly) * 100.0 + lx,
            _ => lx + ly
        };
    }

    private static HoleScanPolicy ResolvePolicyForPart(HoleScanPolicy basePolicy, CandidateInfo item, double holeW, double holeH)
    {
        if (basePolicy != HoleScanPolicy.MixedWallHug) return basePolicy;
        if (item.AspectRatio >= 2.8)
            return holeH >= holeW ? HoleScanPolicy.RightBottom : HoleScanPolicy.BottomRight;
        if (item.HasLargeHole)
            return HoleScanPolicy.LeftBottom;
        return item.MaterialArea >= 20_000 ? HoleScanPolicy.TopRight : HoleScanPolicy.LeftBottom;
    }

    private static List<CandidateInfo> OrderPool(List<CandidateInfo> pool, PoolOrder order)
    {
        return order switch
        {
            PoolOrder.SlenderFirstThenArea => pool
                .OrderByDescending(c => c.AlreadyInside)
                .ThenByDescending(c => c.AspectRatio >= 2.8)
                .ThenByDescending(c => c.MaterialArea)
                .ToList(),
            PoolOrder.AreaDesc => pool
                .OrderByDescending(c => c.AlreadyInside)
                .ThenByDescending(c => c.MaterialArea)
                .ToList(),
            PoolOrder.MaxDimDesc => pool
                .OrderByDescending(c => c.AlreadyInside)
                .ThenByDescending(c => Math.Max(c.Bounds.Width, c.Bounds.Height))
                .ToList(),
            PoolOrder.HollowFirstThenSlender => pool
                .OrderByDescending(c => c.AlreadyInside)
                .ThenByDescending(c => c.HasLargeHole)
                .ThenByDescending(c => c.AspectRatio >= 2.8)
                .ThenByDescending(c => c.MaterialArea)
                .ToList(),
            _ => pool
        };
    }

    private static List<HostHoleInfo> FindClosedHoles(IReadOnlyList<NestingPlacement> placements)
    {
        var hosts = new List<HostHoleInfo>();
        for (int i = 0; i < placements.Count; i++)
        {
            var p = placements[i];
            Paths64 proxy;
            try
            {
                proxy = NestingPolygonGeometry.BuildNfpProxy(
                    p.Part, p.RotationDegrees, p.Mirrored, maxVerts: 96, outwardGuardMm: 0.15, minHoleAreaMm2: 150.0);
            }
            catch { continue; }

            var worldHoles = new Paths64();
            double totalHoleArea = 0;
            double hMinX = double.PositiveInfinity, hMinY = double.PositiveInfinity;
            double hMaxX = double.NegativeInfinity, hMaxY = double.NegativeInfinity;
            long ox = (long)Math.Round(p.OriginX * Scale);
            long oy = (long)Math.Round(p.OriginY * Scale);

            foreach (var ring in proxy)
            {
                if (ring.Count < 4) continue;
                double area = Clipper.Area(ring) / (Scale * Scale);
                if (area >= 0) continue; // Only negative-oriented closed holes
                double absArea = -area;
                if (absArea < MinHoleAreaMm2) continue;

                var wp = new Path64(ring.Count);
                for (int k = 0; k < ring.Count; k++)
                    wp.Add(new Point64(ring[k].X + ox, ring[k].Y + oy));
                var rb = Clipper.GetBounds(wp);
                double rw = (rb.right - rb.left) / Scale;
                double rh = (rb.bottom - rb.top) / Scale;
                if (rw < MinHoleSideMm || rh < MinHoleSideMm) continue;

                // Reverse to positive orientation for containment/intersection tests.
                wp.Reverse();
                worldHoles.Add(wp);
                totalHoleArea += absArea;
                hMinX = Math.Min(hMinX, rb.left / Scale);
                hMinY = Math.Min(hMinY, rb.top / Scale);
                hMaxX = Math.Max(hMaxX, rb.right / Scale);
                hMaxY = Math.Max(hMaxY, rb.bottom / Scale);
            }

            if (worldHoles.Count == 0) continue;
            hosts.Add(new HostHoleInfo
            {
                PlacementIndex = i,
                Host = p,
                HostBox = PlacementGeometry.PlacedCutBounds(p),
                WorldHoles = worldHoles,
                HoleBox = new Bounds2D(hMinX, hMinY, hMaxX, hMaxY),
                TotalHoleAreaMm2 = totalHoleArea
            });
        }

        hosts.Sort((a, b) => b.TotalHoleAreaMm2.CompareTo(a.TotalHoleAreaMm2));
        if (hosts.Count > 4) hosts.RemoveRange(4, hosts.Count - 4);
        return hosts;
    }

    private static ulong[]? BuildBaseHoleGrid(
        HostHoleInfo host,
        double originX,
        double originY,
        int gridW,
        int gridH,
        double cellMm,
        double sep)
    {
        var hostInflated = BuildInflatedWorld(host.Host, sep);
        if (hostInflated == null) return null;

        Paths64 freeHole;
        try
        {
            freeHole = Clipper.Difference(host.WorldHoles, hostInflated, FillRule.NonZero);
            if (freeHole.Count == 0) return null;
        }
        catch { return null; }

        var freePolys = ExtractPolysMm(freeHole);
        if (freePolys.Count == 0) return null;

        int stride = (gridW + 63) >> 6;
        var bits = new ulong[gridH * stride];
        // Initialize all bits to 1 (blocked), then clear bits inside freeHole to 0 (free).
        Array.Fill(bits, ulong.MaxValue);

        var xs = new List<double>(32);
        for (int r = 0; r < gridH; r++)
        {
            double y = originY + (r + 0.5) * cellMm;
            xs.Clear();
            for (int pi = 0; pi < freePolys.Count; pi++)
            {
                var pts = freePolys[pi];
                int n = pts.Length;
                for (int i = 0, j = n - 1; i < n; j = i++)
                {
                    double y0 = pts[j].Y, y1 = pts[i].Y;
                    if ((y0 <= y && y1 > y) || (y1 <= y && y0 > y))
                    {
                        double x0 = pts[j].X, x1 = pts[i].X;
                        xs.Add(x0 + (y - y0) * (x1 - x0) / (y1 - y0));
                    }
                }
            }
            if (xs.Count < 2) continue;
            xs.Sort();
            int rowBase = r * stride;
            for (int k = 0; k + 1 < xs.Count; k += 2)
            {
                int c0 = Math.Clamp((int)Math.Ceiling((xs[k] - originX) / cellMm), 0, gridW - 1);
                int c1 = Math.Clamp((int)Math.Floor((xs[k + 1] - originX) / cellMm), 0, gridW - 1);
                for (int cx = c0; cx <= c1; cx++)
                    bits[rowBase + (cx >> 6)] &= ~(1UL << (cx & 63));
            }
        }
        return bits;
    }

    private static PartMask GetOrCreatePartMask(
        PartDefinition part,
        double angle,
        bool mirrored,
        double cellMm,
        Dictionary<(PartDefinition Part, long Angle1000, bool Mirrored), PartMask> cache)
    {
        long angleKey = (long)Math.Round(PlacementGeometry.Normalize(angle) * 1000.0);
        var key = (part, angleKey, mirrored);
        if (cache.TryGetValue(key, out var existing))
            return existing;

        var proxy = NestingPolygonGeometry.BuildNfpProxy(part, angle, mirrored, maxVerts: 88, outwardGuardMm: 0.15);
        var bounds = PlacementGeometry.RotatedCutBounds(part, angle, mirrored);
        int widthCells = Math.Max(1, (int)Math.Ceiling(bounds.Width / cellMm));
        int heightCells = Math.Max(1, (int)Math.Ceiling(bounds.Height / cellMm));
        int stride = (widthCells + 63) >> 6;
        var bits = new ulong[heightCells * stride];

        var polyList = ExtractPolysMm(proxy);
        var xs = new List<double>(32);
        for (int r = 0; r < heightCells; r++)
        {
            double y = (r + 0.5) * cellMm;
            xs.Clear();
            for (int pi = 0; pi < polyList.Count; pi++)
            {
                var pts = polyList[pi];
                int n = pts.Length;
                for (int i = 0, j = n - 1; i < n; j = i++)
                {
                    double y0 = pts[j].Y, y1 = pts[i].Y;
                    if ((y0 <= y && y1 > y) || (y1 <= y && y0 > y))
                    {
                        double x0 = pts[j].X, x1 = pts[i].X;
                        xs.Add(x0 + (y - y0) * (x1 - x0) / (y1 - y0));
                    }
                }
            }
            if (xs.Count < 2) continue;
            xs.Sort();
            int rowBase = r * stride;
            for (int k = 0; k + 1 < xs.Count; k += 2)
            {
                int c0 = Math.Clamp((int)Math.Floor(xs[k] / cellMm), 0, widthCells - 1);
                int c1 = Math.Clamp((int)Math.Floor(xs[k + 1] / cellMm), 0, widthCells - 1);
                for (int cx = c0; cx <= c1; cx++)
                    bits[rowBase + (cx >> 6)] |= 1UL << (cx & 63);
            }
        }

        double stepMm = cellMm * 0.45;
        for (int pi = 0; pi < polyList.Count; pi++)
        {
            var pts = polyList[pi];
            int n = pts.Length;
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                double x0 = pts[j].X, y0 = pts[j].Y;
                double x1 = pts[i].X, y1 = pts[i].Y;
                double dx = x1 - x0, dy = y1 - y0;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                int steps = Math.Max(1, (int)Math.Ceiling(dist / stepMm));
                for (int s = 0; s <= steps; s++)
                {
                    double t = (double)s / steps;
                    int cx = (int)Math.Floor((x0 + dx * t) / cellMm);
                    int cy = (int)Math.Floor((y0 + dy * t) / cellMm);
                    if ((uint)cx < (uint)widthCells && (uint)cy < (uint)heightCells)
                        bits[cy * stride + (cx >> 6)] |= 1UL << (cx & 63);
                }
            }
        }

        var nonEmpty = new List<RowSpan>(heightCells);
        for (int r = 0; r < heightCells; r++)
        {
            int rowBase = r * stride;
            int pop = 0, firstW = -1, lastW = -1;
            for (int w = 0; w < stride; w++)
            {
                ulong val = bits[rowBase + w];
                if (val != 0UL)
                {
                    if (firstW < 0) firstW = w;
                    lastW = w;
                    pop += BitOperations.PopCount(val);
                }
            }
            if (pop > 0)
                nonEmpty.Add(new RowSpan(r, pop, firstW, lastW));
        }
        nonEmpty.Sort((a, b) => b.PopCount.CompareTo(a.PopCount));

        var mask = new PartMask
        {
            WidthCells = widthCells,
            HeightCells = heightCells,
            Stride = stride,
            Bits = bits,
            NonEmptyRows = nonEmpty.ToArray()
        };
        cache[key] = mask;
        return mask;
    }

    private static (double Angle, bool Mirrored)[] BuildAllowedOrientations(
        PartDefinition part,
        double fillRatio,
        int rotationStepDegrees)
    {
        bool nearRect = fillRatio >= 0.96;
        var angles = new List<double>(8);

        if (rotationStepDegrees >= 90)
        {
            angles.Add(0);
            angles.Add(90);
            if (!nearRect)
            {
                angles.Add(180);
                angles.Add(270);
            }
        }
        else
        {
            angles.Add(0);
            angles.Add(90);
            if (!nearRect)
            {
                angles.Add(180);
                angles.Add(270);
                foreach (double a in AdaptiveAngleHelper.GetCoarseAngles(part, rotationStepDegrees))
                {
                    double norm = PlacementGeometry.Normalize(a);
                    if (!angles.Any(x => Math.Abs(x - norm) < 0.5 || Math.Abs(360.0 - Math.Abs(x - norm)) < 0.5))
                    {
                        angles.Add(norm);
                        if (angles.Count >= 8) break;
                    }
                }
            }
        }

        bool canMirror = part.AllowAutoMirror && !nearRect;
        var result = new List<(double, bool)>(angles.Count * (canMirror ? 2 : 1));
        foreach (double a in angles)
            result.Add((a, false));
        if (canMirror)
        {
            foreach (double a in angles)
                result.Add((a, true));
        }
        return result.ToArray();
    }

    private static bool IsInsideHostHole(Bounds2D b, HostHoleInfo host)
    {
        if (b.MinX < host.HostBox.MinX - 2.0 || b.MaxX > host.HostBox.MaxX + 2.0 ||
            b.MinY < host.HostBox.MinY - 2.0 || b.MaxY > host.HostBox.MaxY + 2.0)
            return false;
        var pt = new Point64(
            (long)Math.Round((b.MinX + b.MaxX) * 0.5 * Scale),
            (long)Math.Round((b.MinY + b.MaxY) * 0.5 * Scale));
        foreach (var hole in host.WorldHoles)
        {
            if (Clipper.PointInPolygon(pt, hole) != PointInPolygonResult.IsOutside)
                return true;
        }
        return false;
    }

    private static bool FitsHoleBox(Bounds2D partBox, Bounds2D holeBox, double sep)
    {
        double minP = Math.Min(partBox.Width, partBox.Height) + 2.0 * sep;
        double maxP = Math.Max(partBox.Width, partBox.Height) + 2.0 * sep;
        double minH = Math.Min(holeBox.Width, holeBox.Height);
        double maxH = Math.Max(holeBox.Width, holeBox.Height);
        return minP <= minH + 0.5 && maxP <= maxH + 0.5;
    }

    private static CandidateInfo BuildCandidateInfo(
        int origIdx,
        NestingPlacement pl,
        Bounds2D b,
        double sheetMaxX,
        double sheetMaxY,
        bool onFrontier,
        bool alreadyInside)
    {
        double matArea = b.Width * b.Height;
        bool hasHole = false;
        try
        {
            var sh = NestingPolygonGeometry.Build(pl.Part, 0, false);
            matArea = sh.MaterialAreaMm2;
            hasHole = sh.Paths.Count > 1 && matArea < b.Width * b.Height * 0.65;
        }
        catch { }
        double boxArea = Math.Max(1.0, b.Width * b.Height);
        double fill = Math.Clamp(matArea / boxArea, 0.0, 1.0);
        double minSide = Math.Max(1.0, Math.Min(b.Width, b.Height));
        double maxSide = Math.Max(b.Width, b.Height);
        return new CandidateInfo
        {
            OriginalIndex = origIdx,
            Placement = pl,
            Bounds = b,
            MaterialArea = matArea,
            FillRatio = fill,
            AspectRatio = maxSide / minSide,
            HasLargeHole = hasHole,
            OnFrontier = onFrontier,
            AlreadyInside = alreadyInside
        };
    }

    private static Paths64? BuildInflatedWorld(NestingPlacement p, double sepMm)
    {
        try
        {
            var proxy = NestingPolygonGeometry.BuildNfpProxy(p.Part, p.RotationDegrees, p.Mirrored, maxVerts: 88);
            long ox = (long)Math.Round(p.OriginX * Scale);
            long oy = (long)Math.Round(p.OriginY * Scale);
            var world = new Paths64(proxy.Count);
            foreach (var ring in proxy)
            {
                var wp = new Path64(ring.Count);
                for (int k = 0; k < ring.Count; k++)
                    wp.Add(new Point64(ring[k].X + ox, ring[k].Y + oy));
                world.Add(wp);
            }
            return Clipper.InflatePaths(world, sepMm * Scale, JoinType.Miter, EndType.Polygon);
        }
        catch { return null; }
    }

    private static List<(double X, double Y)[]> ExtractPolysMm(Paths64 paths)
    {
        var list = new List<(double X, double Y)[]>(paths.Count);
        foreach (var p in paths)
        {
            if (p.Count < 3) continue;
            var arr = new (double, double)[p.Count];
            for (int i = 0; i < p.Count; i++)
                arr[i] = (p[i].X / Scale, p[i].Y / Scale);
            list.Add(arr);
        }
        return list;
    }

    private static NestingResult CloneResult(NestingResult src)
    {
        var copy = new NestingResult { Options = src.Options };
        foreach (var sh in src.Sheets)
        {
            var ns = new NestingSheet { Index = sh.Index, Material = sh.Material, ThicknessMm = sh.ThicknessMm, Options = sh.Options };
            ns.Placements.AddRange(sh.Placements);
            copy.Sheets.Add(ns);
        }
        return copy;
    }

    private sealed class PartOrientationKeyComparer : IEqualityComparer<(PartDefinition Part, long Angle1000, bool Mirrored)>
    {
        public bool Equals((PartDefinition Part, long Angle1000, bool Mirrored) x, (PartDefinition Part, long Angle1000, bool Mirrored) y) =>
            ReferenceEquals(x.Part, y.Part) && x.Angle1000 == y.Angle1000 && x.Mirrored == y.Mirrored;

        public int GetHashCode((PartDefinition Part, long Angle1000, bool Mirrored) obj) =>
            System.HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Part), obj.Angle1000, obj.Mirrored);
    }
}

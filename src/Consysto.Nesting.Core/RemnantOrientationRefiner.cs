using Clipper2Lib;

namespace Consysto.Nesting.Core;

public enum PackingCornerPreference
{
    Auto = 0,
    TopLeft = 1,
    BottomLeft = 2,
    TopRight = 3,
    BottomRight = 4
}

/// <summary>
/// Post-optimization pass that reorients/mirrors large concave parts (U/C/L shapes)
/// on each sheet so their concave cavities face open free space instead of walls/margins,
/// merging fragmented gaps into larger reusable rectangular offcuts.
/// </summary>
public static class RemnantOrientationRefiner
{
    private const double Scale = NestingPolygonGeometry.Scale;
    private const double GuardMm = 0.16;

    public static NestingResult Refine(
        NestingResult source,
        Action<string>? report = null,
        CancellationToken cancellationToken = default,
        TimeSpan? budget = null,
        PackingCornerPreference cornerPreference = PackingCornerPreference.Auto,
        double minimumRemnantDimensionMm = 100)
    {
        if (source.Sheets.Count == 0) return source;
        var options = source.Options;
        double sep = options.GapMm + GuardMm;
        double minRemDim = minimumRemnantDimensionMm >= 10.0 ? minimumRemnantDimensionMm : 100.0;
        int sheetCount = Math.Max(1, source.Sheets.Count);
        long reorientPerSheetMs = budget.HasValue
            ? Math.Clamp((long)(budget.Value.TotalMilliseconds * 0.10 / sheetCount), 350, 1200)
            : (sheetCount <= 1 ? 1000 : 800);
        long compactPerSheetMs = budget.HasValue
            ? Math.Clamp((long)(budget.Value.TotalMilliseconds * 0.12 / sheetCount), 400, 1800)
            : (sheetCount <= 1 ? 1500 : 1000);
        long relocatePerSheetMs = budget.HasValue
            ? Math.Clamp((long)(budget.Value.TotalMilliseconds * 0.22 / sheetCount), 650, 5000)
            : (sheetCount <= 1 ? 2800 : 2000);
        long frontierPerSheetMs = budget.HasValue
            ? Math.Clamp((long)(budget.Value.TotalMilliseconds * 0.30 / sheetCount), 800, 3500)
            : (sheetCount <= 1 ? 3000 : 2000);
        long evacuatePerSheetMs = budget.HasValue
            ? Math.Clamp((long)(budget.Value.TotalMilliseconds * 0.16 / sheetCount), 600, 2200)
            : (sheetCount <= 1 ? 1800 : 1400);

        var totalWatch = System.Diagnostics.Stopwatch.StartNew();
        long CapRemaining(long desiredMs, int sheetDivisor = 1)
        {
            if (!budget.HasValue) return desiredMs;
            long left = (long)budget.Value.TotalMilliseconds - totalWatch.ElapsedMilliseconds;
            if (left <= 120) return 0;
            return Math.Min(desiredMs, Math.Max(120, left / Math.Max(1, sheetDivisor)));
        }

        var working = CloneResult(source);
        int compactedCount = CloseExteriorMarginGaps(working, cancellationToken, cornerPreference);

        int changedTotal = 0;
        if (sheetCount >= 2 && Environment.ProcessorCount >= 2 &&
            (!budget.HasValue || budget.Value.TotalMilliseconds - totalWatch.ElapsedMilliseconds >= 450))
        {
            long parallelSheetBudgetMs = budget.HasValue
                ? Math.Max(300L, (long)(budget.Value.TotalMilliseconds - totalWatch.ElapsedMilliseconds))
                : 6000L;
            var parallelBudget = TimeSpan.FromMilliseconds(parallelSheetBudgetMs);
            var sheetResults = new (List<NestingPlacement>? Placements, int Changes)[sheetCount];
            object reportGate = new();
            Action<string>? safeReport = report == null ? null : msg => { lock (reportGate) report(msg); };
            int dop = Math.Clamp(Environment.ProcessorCount, 1, Math.Max(1, sheetCount));

            Parallel.For(0, sheetCount, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = dop }, si =>
            {
                var srcSheet = working.Sheets[si];
                if (srcSheet.Placements.Count < 2) return;
                var isolated = new NestingResult { Options = options };
                var cloneSheet = new NestingSheet { Index = 0 };
                foreach (var pl in srcSheet.Placements)
                    cloneSheet.Placements.Add(pl with { SheetIndex = 0 });
                isolated.Sheets.Add(cloneSheet);
                int c = RefineSingleSheetPhases(isolated, options, sep, minRemDim, parallelBudget, safeReport, cancellationToken, cornerPreference);
                if (c > 0 && LayoutSafety.Validate(isolated, 0, out _))
                    sheetResults[si] = (isolated.Sheets[0].Placements, c);
            });

            for (int si = 0; si < sheetCount; si++)
            {
                var r = sheetResults[si];
                if (r.Placements != null && r.Changes > 0)
                {
                    working.Sheets[si].Placements.Clear();
                    foreach (var pl in r.Placements)
                        working.Sheets[si].Placements.Add(pl with { SheetIndex = si });
                    changedTotal += r.Changes;
                }
            }
        }
        else
        {
            long c1Ms = CapRemaining(compactPerSheetMs, sheetCount);
            if (c1Ms > 0)
                compactedCount += CompactPocketsMultiDirection(working, report, cancellationToken, c1Ms, cornerPreference);

            int improvedCount = 0;
            for (int si = 0; si < working.Sheets.Count; si++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long reoMs = CapRemaining(reorientPerSheetMs);
                if (reoMs <= 0) break;
                improvedCount += ReorientSingleSheet(working, si, options, sep, reoMs, cancellationToken);
            }
            if (improvedCount > 0)
                report?.Invoke(CoreLoc.T($"Оптимизация делового остатка: переориентировано деталей: {improvedCount}", $"Remnant optimization: reoriented {improvedCount} part(s)"));

            long fMs = CapRemaining(frontierPerSheetMs, sheetCount);
            int frontierCount = fMs > 0
                ? CompressFrontierWithBarrierShift(working, report, cancellationToken, fMs, cornerPreference)
                : 0;
            long relMs = CapRemaining(relocatePerSheetMs, sheetCount);
            int relocatedCount = relMs > 0
                ? RelocateSpoilingParts(working, report, cancellationToken, relMs, cornerPreference)
                : 0;
            if (relocatedCount > 0 || frontierCount > 0)
            {
                long c2Ms = CapRemaining(Math.Min(compactPerSheetMs, 1200), sheetCount);
                if (c2Ms > 0)
                    compactedCount += CompactPocketsMultiDirection(working, report, cancellationToken, c2Ms, cornerPreference);
            }
            long evMs = CapRemaining(evacuatePerSheetMs, sheetCount);
            int evacuatedWindows = evMs > 0
                ? EvacuateSpoiledWindows(working, report, cancellationToken, evMs, minRemDim)
                : 0;
            changedTotal += improvedCount + frontierCount + relocatedCount + evacuatedWindows;
        }

        bool anyChange = compactedCount > 0 || changedTotal > 0;
        return anyChange && LayoutSafety.ValidateAll(working, out _) ? working : source;
    }

    private static int RefineSingleSheetPhases(
        NestingResult isolated,
        NestingOptions options,
        double sep,
        double minRemDim,
        TimeSpan budget,
        Action<string>? report,
        CancellationToken cancellationToken,
        PackingCornerPreference cornerPreference)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        long totalMs = (long)budget.TotalMilliseconds;
        long compactMs = Math.Clamp((long)(totalMs * 0.14), 300, 1600);
        long reorientMs = Math.Clamp((long)(totalMs * 0.12), 250, 1200);
        long relocateMs = Math.Clamp((long)(totalMs * 0.24), 450, 4000);
        long frontierMs = Math.Clamp((long)(totalMs * 0.30), 600, 3200);
        long evacuateMs = Math.Clamp((long)(totalMs * 0.20), 400, 2000);

        long Cap(long desired)
        {
            long left = totalMs - watch.ElapsedMilliseconds;
            if (left <= 80) return 0;
            return Math.Min(desired, left);
        }

        int changes = 0;
        long c1 = Cap(compactMs);
        if (c1 > 0)
            changes += CompactPocketsMultiDirection(isolated, report, cancellationToken, c1, cornerPreference);
        long r1 = Cap(reorientMs);
        if (r1 > 0)
            changes += ReorientSingleSheet(isolated, 0, options, sep, r1, cancellationToken);
        long f1 = Cap(frontierMs);
        int frontier = f1 > 0 ? CompressFrontierWithBarrierShift(isolated, report, cancellationToken, f1, cornerPreference) : 0;
        long rel1 = Cap(relocateMs);
        int relocated = rel1 > 0 ? RelocateSpoilingParts(isolated, report, cancellationToken, rel1, cornerPreference) : 0;
        changes += frontier + relocated;
        if (relocated > 0 || frontier > 0)
        {
            long c2 = Cap(Math.Min(compactMs, 1000));
            if (c2 > 0)
                changes += CompactPocketsMultiDirection(isolated, report, cancellationToken, c2, cornerPreference);
        }
        long ev1 = Cap(evacuateMs);
        if (ev1 > 0)
            changes += EvacuateSpoiledWindows(isolated, report, cancellationToken, ev1, minRemDim);
        return changes;
    }

    private static int ReorientSingleSheet(
        NestingResult working,
        int si,
        NestingOptions options,
        double sep,
        long reoMs,
        CancellationToken cancellationToken)
    {
        var sheet = working.Sheets[si];
        if (sheet.Placements.Count < 2) return 0;
        int improvedCount = 0;
        var sheetWatch = System.Diagnostics.Stopwatch.StartNew();
        double baseFreeRect = EvaluateRemnantUtility(sheet, options);
        double baseQuality = NestingQuality.Score(working);
        double baseCleanStrip = SheetCleanEdgeStripArea(sheet, options);
        var pBounds = new Bounds2D[sheet.Placements.Count];
        for (int i = 0; i < sheet.Placements.Count; i++)
            pBounds[i] = PlacementGeometry.PlacedCutBounds(sheet.Placements[i]);

        // Identify large concave parts (FillRatio < 0.80, BoundsArea >= 25_000 mm2)
        // Sort largest first so big U/C frames open up their pockets first.
        var candidatesIndices = new List<(int Index, double Area)>();
        for (int i = 0; i < sheet.Placements.Count; i++)
        {
            var p = sheet.Placements[i];
            try
            {
                var sh = NestingPolygonGeometry.Build(p.Part, p.RotationDegrees, p.Mirrored);
                double bArea = sh.Bounds.Width * sh.Bounds.Height;
                if (bArea >= 25_000 && sh.MaterialAreaMm2 < bArea * 0.82)
                    candidatesIndices.Add((i, bArea));
            }
            catch { }
        }

        if (candidatesIndices.Count == 0) return 0;

        foreach (var (idx, _) in candidatesIndices.OrderByDescending(x => x.Area))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sheetWatch.ElapsedMilliseconds > reoMs) break;
            var orig = sheet.Placements[idx];
            var origBounds = pBounds[idx];

            var bestPlacement = orig;
            double bestFreeRect = baseFreeRect;
            double bestQuality = baseQuality;

            var mirrorModes = orig.Part.AllowAutoMirror ? new[] { false, true } : new[] { orig.Mirrored };
            var orthoAngles = new[] { 0.0, 90.0, 180.0, 270.0 };
            var angles = orthoAngles.Contains(orig.RotationDegrees)
                ? orthoAngles
                : orthoAngles.Append(orig.RotationDegrees).ToArray();

            foreach (double ang in angles)
            foreach (bool mir in mirrorModes)
            {
                if (sheetWatch.ElapsedMilliseconds > reoMs) break;
                if (Math.Abs(ang - orig.RotationDegrees) < 1e-6 && mir == orig.Mirrored)
                    continue;

                NestingShape sh;
                try
                {
                    sh = NestingPolygonGeometry.Build(orig.Part, ang, mir);
                }
                catch { continue; }

                double w = sh.Bounds.Width, h = sh.Bounds.Height;
                var tryPositions = new List<(double X, double Y)>
                {
                    (origBounds.MinX, origBounds.MinY),
                    (origBounds.MaxX - w, origBounds.MinY),
                    (origBounds.MinX, origBounds.MaxY - h),
                    (origBounds.MaxX - w, origBounds.MaxY - h),
                    (options.SheetWidthMm - options.MarginMm - w, origBounds.MinY),
                    (options.SheetWidthMm - options.MarginMm - w, origBounds.MaxY - h),
                    (origBounds.MinX, options.SheetHeightMm - options.MarginMm - h),
                    (origBounds.MaxX - w, options.SheetHeightMm - options.MarginMm - h),
                    (options.SheetWidthMm - options.MarginMm - w, options.SheetHeightMm - options.MarginMm - h)
                };

                foreach (var (tx, ty) in tryPositions)
                {
                    if (tx < options.MarginMm - 1e-6 || ty < options.MarginMm - 1e-6 ||
                        tx + w > options.SheetWidthMm - options.MarginMm + 1e-6 ||
                        ty + h > options.SheetHeightMm - options.MarginMm + 1e-6)
                        continue;

                    var cand = orig with { OriginX = tx, OriginY = ty, RotationDegrees = ang, Mirrored = mir };
                    if (!FastLocalValid(cand, tx, ty, w, h, sheet.Placements, pBounds, idx, sep, options))
                        continue;

                    sheet.Placements[idx] = cand;
                    double newFreeRect = EvaluateRemnantUtility(sheet, options);
                    double newQuality = NestingQuality.Score(working);

                    if (newFreeRect > bestFreeRect + 4_000 &&
                        PassesRemnantQualityGate(sheet, options, bestQuality, baseCleanStrip, newQuality, newFreeRect, bestFreeRect) &&
                        LayoutSafety.Validate(working, si, out _))
                    {
                        bestPlacement = cand;
                        bestFreeRect = newFreeRect;
                        bestQuality = newQuality;
                    }
                }
            }

            sheet.Placements[idx] = bestPlacement;
            if (!ReferenceEquals(bestPlacement, orig) && bestFreeRect > baseFreeRect + 4_000)
            {
                baseFreeRect = bestFreeRect;
                baseQuality = bestQuality;
                baseCleanStrip = SheetCleanEdgeStripArea(sheet, options);
                pBounds[idx] = PlacementGeometry.PlacedCutBounds(bestPlacement);
                improvedCount++;
            }
        }
        return improvedCount;
    }

    /// <summary>
    /// Compacts parts tightly toward the best edge or corner (or the user's preferred default corner)
    /// that maximizes unspoiled free remnant utility on the sheet.
    /// </summary>
    private static int CompactPocketsMultiDirection(
        NestingResult working,
        Action<string>? report,
        CancellationToken cancellationToken,
        long sheetBudgetMs,
        PackingCornerPreference cornerPreference = PackingCornerPreference.Auto)
    {
        var options = working.Options;
        double sep = options.GapMm + GuardMm;
        double usableW = Math.Max(0, options.SheetWidthMm - 2 * options.MarginMm);
        double usableH = Math.Max(0, options.SheetHeightMm - 2 * options.MarginMm);
        if (usableW <= 20 || usableH <= 20) return 0;

        int movedTotal = 0;

        for (int si = 0; si < working.Sheets.Count; si++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sheet = working.Sheets[si];
            if (sheet.Placements.Count < 2) continue;

            var sheetWatch = System.Diagnostics.Stopwatch.StartNew();

            double baseQuality = NestingQuality.Score(working);
            double baseUtility = EvaluateRemnantUtility(sheet, options);
            double baseCleanStrip = SheetCleanEdgeStripArea(sheet, options);

            var sheetBox = MakeSheetBox(options);
            var pBounds = new Bounds2D[sheet.Placements.Count];
            var shapes = new NestingShape?[sheet.Placements.Count];
            var inflated = new Paths64?[sheet.Placements.Count];
            for (int i = 0; i < sheet.Placements.Count; i++)
                RefreshPartCache(sheet.Placements[i], sep, out shapes[i], out pBounds[i], out inflated[i]);

            (int dx1, int dy1, int dx2, int dy2)[] baseSlidePatterns =
            {
                (-1, 0, 0, 0),   // pure left (deepest curve of arch without wedging up/down)
                (1, 0, 0, 0),    // pure right
                (0, 1, 0, 0),    // pure up
                (0, -1, 0, 0),   // pure down
                (-1, 0, 0, 1),   // left -> up
                (-1, 0, 0, -1),  // left -> down
                (1, 0, 0, 1),    // right -> up
                (1, 0, 0, -1)    // right -> down
            };
            var slidePatterns = cornerPreference switch
            {
                PackingCornerPreference.TopLeft => new[] { (-1, 0, 0, 1) }.Concat(baseSlidePatterns).ToArray(),
                PackingCornerPreference.BottomLeft => new[] { (-1, 0, 0, -1) }.Concat(baseSlidePatterns).ToArray(),
                PackingCornerPreference.TopRight => new[] { (1, 0, 0, 1) }.Concat(baseSlidePatterns).ToArray(),
                PackingCornerPreference.BottomRight => new[] { (1, 0, 0, -1) }.Concat(baseSlidePatterns).ToArray(),
                _ => baseSlidePatterns
            };

            for (int pass = 0; pass < 2; pass++)
            {
                if (sheetWatch.ElapsedMilliseconds > sheetBudgetMs) break;
                bool passChanged = false;

                // Check parts inside concave parent windows first, then compact sheet parts.
                var ordered = Enumerable.Range(0, sheet.Placements.Count)
                    .Where(i => shapes[i] != null && pBounds[i].Width * pBounds[i].Height <= usableW * usableH * 0.40)
                    .Select(i =>
                    {
                        bool insideConcave = false;
                        double minX = pBounds[i].MinX, maxY = pBounds[i].MaxY;
                        for (int j = 0; j < sheet.Placements.Count; j++)
                        {
                            if (j == i || shapes[j] == null) continue;
                            double jbArea = pBounds[j].Width * pBounds[j].Height;
                            if (shapes[j]!.MaterialAreaMm2 < jbArea * 0.72 &&
                                minX >= pBounds[j].MinX - 1 &&
                                pBounds[i].MaxX <= pBounds[j].MaxX + 1 &&
                                pBounds[i].MinY >= pBounds[j].MinY - 1 &&
                                maxY <= pBounds[j].MaxY + 1)
                            {
                                insideConcave = true;
                                break;
                            }
                        }
                        return (Index: i, InsideConcave: insideConcave, MinX: minX, MaxX: pBounds[i].MaxX, MaxY: maxY);
                    })
                    .OrderBy(x => x.InsideConcave ? 0 : 1)
                    .ThenBy(x => !x.InsideConcave && baseCleanStrip <= 1.0 ? -x.MaxX : x.MinX)
                    .ThenByDescending(x => x.MaxY)
                    .ToArray();

                foreach (var item in ordered)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (sheetWatch.ElapsedMilliseconds > sheetBudgetMs) break;

                    int idx = item.Index;
                    var orig = sheet.Placements[idx];
                    var origBounds = pBounds[idx];

                    NestingPlacement SlideAlong(NestingPlacement start, int dx, int dy, double w, double h)
                    {
                        if (dx == 0 && dy == 0) return start;
                        double maxDist = dx < 0 ? start.OriginX - options.MarginMm
                            : dx > 0 ? (options.SheetWidthMm - options.MarginMm) - (start.OriginX + w)
                            : dy > 0 ? (options.SheetHeightMm - options.MarginMm) - (start.OriginY + h)
                            : start.OriginY - options.MarginMm;
                        if (maxDist <= 0.4) return start;
                        double dist = BinarySlideMax(start, dx, dy, Math.Min(maxDist, 450), w, h, sheet.Placements, pBounds, idx, sep, options);
                        return dist > 0.25
                            ? start with { OriginX = start.OriginX + dx * dist, OriginY = start.OriginY + dy * dist }
                            : start;
                    }

                    var candidates = new List<(NestingPlacement Pl, Bounds2D Bounds, double W, double H)>();
                    var seen = new HashSet<(long, long, int)>();
                    void CollectSlides(NestingPlacement seed, double w, double h)
                    {
                        foreach (var (dx1, dy1, dx2, dy2) in slidePatterns)
                        {
                            var p1 = SlideAlong(seed, dx1, dy1, w, h);
                            var p2 = SlideAlong(p1, dx2, dy2, w, h);
                            var key = ((long)Math.Round(p2.OriginX * 2), (long)Math.Round(p2.OriginY * 2), (int)Math.Round(p2.RotationDegrees));
                            if (seen.Add(key))
                                candidates.Add((p2, PlacementGeometry.PlacedCutBounds(p2), w, h));
                        }
                    }

                    CollectSlides(orig, origBounds.Width, origBounds.Height);

                    // Inside concave pockets, asymmetric protrusions (like T-hooks) may block packing
                    // toward one side; test a 180-degree flip from the current position and slide all ways.
                    if (item.InsideConcave)
                    {
                        double rot180 = (orig.RotationDegrees + 180.0) % 360.0;
                        try
                        {
                            var sh180 = NestingPolygonGeometry.Build(orig.Part, rot180, orig.Mirrored);
                            double w180 = sh180.Bounds.Width, h180 = sh180.Bounds.Height;
                            double startX = Math.Clamp(origBounds.MinX, options.MarginMm, Math.Max(options.MarginMm, options.SheetWidthMm - options.MarginMm - w180));
                            double startY = Math.Clamp(origBounds.MinY, options.MarginMm, Math.Max(options.MarginMm, options.SheetHeightMm - options.MarginMm - h180));
                            var seed180 = orig with { OriginX = startX, OriginY = startY, RotationDegrees = rot180 };
                            if (FastLocalValid(seed180, startX, startY, w180, h180, sheet.Placements, pBounds, idx, sep, options))
                                CollectSlides(seed180, w180, h180);
                        }
                        catch { }
                    }

                    var best = orig;
                    var bestB = origBounds;
                    double bestUtil = baseUtility;
                    double bestQual = baseQuality;
                    double bestDist = 0;
                    Paths64? diffWithoutSelf = null;

                    foreach (var (cand, cb, cw, ch) in candidates)
                    {
                        double moveDist = Math.Abs(cb.MinX - origBounds.MinX) + Math.Abs(cb.MinY - origBounds.MinY) +
                                          (Math.Abs(cand.RotationDegrees - orig.RotationDegrees) > 1e-6 ? 5.0 : 0.0);
                        if (moveDist < 0.8) continue;

                        sheet.Placements[idx] = cand;
                        double newQuality = NestingQuality.Score(working);
                        if (!FastLocalValid(cand, cand.OriginX, cand.OriginY, cw, ch, sheet.Placements, pBounds, idx, sep, options))
                            continue;

                        if (diffWithoutSelf == null)
                        {
                            try
                            {
                                var occupiedWithout = new Paths64(sheet.Placements.Count);
                                for (int j = 0; j < sheet.Placements.Count; j++)
                                {
                                    if (j == idx || inflated[j] == null) continue;
                                    occupiedWithout.AddRange(inflated[j]!);
                                }
                                diffWithoutSelf = Clipper.Difference(sheetBox, occupiedWithout, FillRule.NonZero);
                            }
                            catch { break; }
                        }

                        var candInflated = BuildInflatedPolygon(cand, sep);
                        double newUtil = EvaluateRemnantUtilityFromBaseFree(diffWithoutSelf, candInflated, options);
                        if (!PassesRemnantQualityGate(sheet, options, baseQuality, baseCleanStrip, newQuality, newUtil, baseUtility, allowEqualUtilOnFullSheet: true))
                            continue;

                        double prefAdj = CornerAlignmentBonus(in cb, options, cornerPreference);
                        double bestPrefAdj = CornerAlignmentBonus(in bestB, options, cornerPreference);
                        double adjDiff = (newUtil + prefAdj) - (bestUtil + bestPrefAdj);
                        // Accept if remnant utility (+ user corner bias) improves, or inside pockets pulls tighter,
                        // or on an already full sheet (no clean edge strip) closes small gaps toward right/bottom margins.
                        bool strictlyBetterUtil = adjDiff > 400.0;
                        bool equalUtilTighter = item.InsideConcave && Math.Abs(adjDiff) <= 400.0 &&
                                                newUtil >= baseUtility - 200.0 && moveDist > bestDist + 2.0 &&
                                                (cb.MinX < bestB.MinX - 1.0 || cb.MaxX > bestB.MaxX + 1.0 ||
                                                 cb.MaxY > bestB.MaxY + 1.0 || cb.MinY < bestB.MinY - 1.0);
                        bool fullSheetEdgeClose = !item.InsideConcave && baseCleanStrip <= 1.0 &&
                                                  cornerPreference == PackingCornerPreference.Auto &&
                                                  newUtil >= baseUtility - 200.0 && moveDist > bestDist + 2.0 &&
                                                  ((origBounds.MaxX >= usableW * 0.62 && cb.MaxX > bestB.MaxX + 1.0) ||
                                                   (origBounds.MinY <= usableH * 0.45 && cb.MinY < bestB.MinY - 1.0));
                        if (strictlyBetterUtil || equalUtilTighter || fullSheetEdgeClose)
                        {
                            best = cand;
                            bestB = cb;
                            bestUtil = Math.Max(bestUtil, newUtil);
                            bestQual = newQuality;
                            bestDist = moveDist;
                        }
                    }

                    sheet.Placements[idx] = best;
                    if (!ReferenceEquals(best, orig) && LayoutSafety.Validate(working, si, out _))
                    {
                        baseQuality = bestQual;
                        baseUtility = Math.Max(baseUtility, bestUtil);
                        baseCleanStrip = SheetCleanEdgeStripArea(sheet, options);
                        RefreshPartCache(best, sep, out shapes[idx], out pBounds[idx], out inflated[idx]);
                        movedTotal++;
                        passChanged = true;
                    }
                    else
                    {
                        sheet.Placements[idx] = orig;
                    }
                }

                if (!passChanged) break;
            }
        }

        if (movedTotal > 0)
            report?.Invoke(CoreLoc.T($"Уплотнение по краям и углам карманов: {movedTotal}", $"Pocket edge/corner compaction: {movedTotal}"));
        return movedTotal;
    }

    /// <summary>
    /// On full non-trailing sheets (without a clean >=100 mm edge strip), closes thin dead gaps
    /// along the right/bottom margins atomically in < 100 ms so adjacent exterior bays widen for pocket evacuation.
    /// </summary>
    private static int CloseExteriorMarginGaps(
        NestingResult working,
        CancellationToken cancellationToken,
        PackingCornerPreference cornerPreference)
    {
        if (cornerPreference != PackingCornerPreference.Auto) return 0;
        var options = working.Options;
        double sep = options.GapMm + GuardMm;
        double usableW = Math.Max(0, options.SheetWidthMm - 2 * options.MarginMm);
        double usableH = Math.Max(0, options.SheetHeightMm - 2 * options.MarginMm);
        if (usableW <= 40 || usableH <= 40) return 0;

        int lastNonEmpty = -1;
        for (int s = working.Sheets.Count - 1; s >= 0; s--)
            if (working.Sheets[s].Placements.Count > 0) { lastNonEmpty = s; break; }

        int totalClosed = 0;
        for (int si = 0; si < working.Sheets.Count; si++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (si == lastNonEmpty && working.Sheets.Count(s => s.Placements.Count > 0) > 1)
                continue;

            var sheet = working.Sheets[si];
            if (sheet.Placements.Count < 4) continue;

            double baseCleanStrip = SheetCleanEdgeStripArea(sheet, options);
            if (baseCleanStrip > 1.0) continue; // protect any sheet with a reusable edge strip

            double baseUtility = EvaluateRemnantUtility(sheet, options);
            var snapshot = sheet.Placements.ToArray();
            var pBounds = new Bounds2D[sheet.Placements.Count];
            var shapes = new NestingShape?[sheet.Placements.Count];
            for (int i = 0; i < sheet.Placements.Count; i++)
            {
                var p = sheet.Placements[i];
                try
                {
                    shapes[i] = NestingPolygonGeometry.Build(p.Part, p.RotationDegrees, p.Mirrored);
                    pBounds[i] = PlacementGeometry.PlacedCutBounds(p);
                }
                catch { }
            }

            bool IsInsideConcave(int i)
            {
                for (int j = 0; j < sheet.Placements.Count; j++)
                {
                    if (j == i || shapes[j] == null) continue;
                    double jbArea = pBounds[j].Width * pBounds[j].Height;
                    if (shapes[j]!.MaterialAreaMm2 < jbArea * 0.72 &&
                        pBounds[i].MinX >= pBounds[j].MinX - 1 && pBounds[i].MaxX <= pBounds[j].MaxX + 1 &&
                        pBounds[i].MinY >= pBounds[j].MinY - 1 && pBounds[i].MaxY <= pBounds[j].MaxY + 1)
                        return true;
                }
                return false;
            }

            int movedOnSheet = 0;
            for (int pass = 0; pass < 2; pass++)
            {
                bool passChanged = false;

                // Right-side parts near the outer margin right-to-left -> close narrow margin gaps (<= 80 mm)
                var rightIndices = Enumerable.Range(0, sheet.Placements.Count)
                    .Where(i => shapes[i] != null && pBounds[i].MinX >= options.MarginMm + usableW * 0.65 && !IsInsideConcave(i))
                    .OrderByDescending(i => pBounds[i].MaxX)
                    .ToArray();

                foreach (int idx in rightIndices)
                {
                    var orig = sheet.Placements[idx];
                    var b = pBounds[idx];
                    double maxR = (options.SheetWidthMm - options.MarginMm) - (orig.OriginX + b.Width);
                    if (maxR <= 1.0) continue;
                    double dist = BinarySlideMax(orig, 1, 0, Math.Min(maxR, 80), b.Width, b.Height, sheet.Placements, pBounds, idx, sep, options);
                    if (dist >= 1.5)
                    {
                        var moved = orig with { OriginX = orig.OriginX + dist };
                        sheet.Placements[idx] = moved;
                        pBounds[idx] = PlacementGeometry.PlacedCutBounds(moved);
                        movedOnSheet++;
                        passChanged = true;
                    }
                }

                // Bottom-side parts near bottom margin -> close narrow margin gaps (<= 80 mm)
                var bottomIndices = Enumerable.Range(0, sheet.Placements.Count)
                    .Where(i => shapes[i] != null && pBounds[i].MinY <= options.MarginMm + 90.0 &&
                                pBounds[i].MaxY <= options.MarginMm + usableH * 0.58 && !IsInsideConcave(i))
                    .OrderBy(i => pBounds[i].MinY)
                    .ToArray();

                foreach (int idx in bottomIndices)
                {
                    var orig = sheet.Placements[idx];
                    var b = pBounds[idx];
                    double maxD = orig.OriginY - options.MarginMm;
                    if (maxD <= 1.0) continue;
                    double dist = BinarySlideMax(orig, 0, -1, Math.Min(maxD, 80), b.Width, b.Height, sheet.Placements, pBounds, idx, sep, options);
                    if (dist >= 1.5)
                    {
                        var moved = orig with { OriginY = orig.OriginY - dist };
                        sheet.Placements[idx] = moved;
                        pBounds[idx] = PlacementGeometry.PlacedCutBounds(moved);
                        movedOnSheet++;
                        passChanged = true;
                    }
                }

                if (!passChanged) break;
            }

            if (movedOnSheet == 0) continue;

            double newCleanStrip = SheetCleanEdgeStripArea(sheet, options);
            double newUtility = EvaluateRemnantUtility(sheet, options);
            if (newCleanStrip >= baseCleanStrip - 1e-3 &&
                newUtility >= baseUtility - 1_500 &&
                LayoutSafety.Validate(working, si, out _))
            {
                totalClosed += movedOnSheet;
            }
            else
            {
                sheet.Placements.Clear();
                sheet.Placements.AddRange(snapshot);
            }
        }

        return totalClosed;
    }

    private static double SheetCleanEdgeStripArea(NestingSheet sheet, NestingOptions options)
    {
        if (sheet.Placements.Count == 0) return 0;
        double usableW = Math.Max(0, options.SheetWidthMm - 2 * options.MarginMm);
        double usableH = Math.Max(0, options.SheetHeightMm - 2 * options.MarginMm);
        double highX = sheet.Placements.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxX);
        double highY = sheet.Placements.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxY);
        double right = Math.Max(0, options.SheetWidthMm - options.MarginMm - highX);
        double top = Math.Max(0, options.SheetHeightMm - options.MarginMm - highY);
        double rightArea = right >= 100.0 ? right * usableH : 0;
        double topArea = top >= 100.0 ? top * usableW : 0;
        return Math.Max(rightArea, topArea);
    }

    private static bool PassesRemnantQualityGate(
        NestingSheet sheet,
        NestingOptions options,
        double baseQuality,
        double baseCleanStrip,
        double newQuality,
        double newUtil,
        double baseUtil,
        bool allowEqualUtilOnFullSheet = false)
    {
        if (newQuality <= baseQuality + 1e4) return true;
        double newStrip = SheetCleanEdgeStripArea(sheet, options);
        if (newStrip < baseCleanStrip - 1e-3) return false;
        return allowEqualUtilOnFullSheet
            ? baseCleanStrip <= 1.0 && newUtil >= baseUtil - 200.0
            : newUtil > baseUtil + 2_500;
    }

    private static double CornerAlignmentBonus(in Bounds2D b, NestingOptions o, PackingCornerPreference pref)
    {
        if (pref == PackingCornerPreference.Auto) return 0;
        double usableW = Math.Max(1.0, o.SheetWidthMm - 2 * o.MarginMm);
        double usableH = Math.Max(1.0, o.SheetHeightMm - 2 * o.MarginMm);
        double cx = (b.MinX + b.MaxX) * 0.5 - o.MarginMm;
        double cy = (b.MinY + b.MaxY) * 0.5 - o.MarginMm;
        double rx = Math.Clamp(cx / usableW, 0.0, 1.0);
        double ry = Math.Clamp(cy / usableH, 0.0, 1.0);
        double closeness = pref switch
        {
            PackingCornerPreference.TopLeft => (1.0 - rx) + ry,
            PackingCornerPreference.BottomLeft => (1.0 - rx) + (1.0 - ry),
            PackingCornerPreference.TopRight => rx + ry,
            PackingCornerPreference.BottomRight => rx + (1.0 - ry),
            _ => 0.0
        };
        return closeness * 1_200.0;
    }

    private static double BinarySlideMax(
        NestingPlacement start,
        int dirX,
        int dirY,
        double maxDist,
        double w,
        double h,
        IReadOnlyList<NestingPlacement> all,
        Bounds2D[] allBounds,
        int selfIdx,
        double sep,
        NestingOptions options)
    {
        if (maxDist <= 0.25) return 0;
        const double coarseStep = 14.0;
        double safe = 0;
        double probe = Math.Min(coarseStep, maxDist);

        // Step incrementally so we never jump across thin walls or neighboring parts.
        while (true)
        {
            double tx = start.OriginX + dirX * probe;
            double ty = start.OriginY + dirY * probe;
            var cand = start with { OriginX = tx, OriginY = ty };
            if (!FastLocalValid(cand, tx, ty, w, h, all, allBounds, selfIdx, sep, options))
                break;
            safe = probe;
            if (probe >= maxDist - 1e-6) return safe;
            probe = Math.Min(maxDist, probe + coarseStep);
        }

        double lo = safe;
        double hi = Math.Min(maxDist, safe + coarseStep);
        for (int it = 0; it < 6; it++)
        {
            double mid = (lo + hi) * 0.5;
            double tx = start.OriginX + dirX * mid;
            double ty = start.OriginY + dirY * mid;
            var cand = start with { OriginX = tx, OriginY = ty };
            if (FastLocalValid(cand, tx, ty, w, h, all, allBounds, selfIdx, sep, options))
                lo = mid;
            else
                hi = mid;
        }
        return lo;
    }

    private readonly record struct FreeRegion(
        Path64 Outer,
        Rect64 Bounds,
        List<(Path64 Poly, Rect64 Bounds)> Holes,
        double NetAreaMm2)
    {
        public double MinX => Bounds.left / Scale;
        public double MinY => Bounds.top / Scale;
        public double MaxX => Bounds.right / Scale;
        public double MaxY => Bounds.bottom / Scale;
        public double WidthMm => (Bounds.right - Bounds.left) / Scale;
        public double HeightMm => (Bounds.bottom - Bounds.top) / Scale;
    }

    /// <summary>
    /// Rescues large clean interior cutouts and offcut rectangles by relocating smaller/medium parts
    /// that sit alone inside a big remnant into tighter, already-busy or narrower pockets on the same sheet.
    /// </summary>
    private static int RelocateSpoilingParts(
        NestingResult working,
        Action<string>? report,
        CancellationToken cancellationToken,
        long sheetBudgetMs,
        PackingCornerPreference cornerPreference = PackingCornerPreference.Auto)
    {
        var options = working.Options;
        double sep = options.GapMm + GuardMm;
        double usableW = Math.Max(0, options.SheetWidthMm - 2 * options.MarginMm);
        double usableH = Math.Max(0, options.SheetHeightMm - 2 * options.MarginMm);
        if (usableW <= 20 || usableH <= 20) return 0;

        var sheetBox = new Paths64
        {
            new Path64
            {
                new((long)Math.Round(options.MarginMm * Scale), (long)Math.Round(options.MarginMm * Scale)),
                new((long)Math.Round((options.SheetWidthMm - options.MarginMm) * Scale), (long)Math.Round(options.MarginMm * Scale)),
                new((long)Math.Round((options.SheetWidthMm - options.MarginMm) * Scale), (long)Math.Round((options.SheetHeightMm - options.MarginMm) * Scale)),
                new((long)Math.Round(options.MarginMm * Scale), (long)Math.Round((options.SheetHeightMm - options.MarginMm) * Scale))
            }
        };

        int relocatedCount = 0;
        var weights = new double[working.Sheets.Count];
        double remainingWeight = 0;
        for (int i = 0; i < working.Sheets.Count; i++)
        {
            int cnt = working.Sheets[i].Placements.Count;
            double w = cnt < 3 ? 0.0 : (cnt <= 12 ? 0.6 : (cnt >= 80 ? 0.75 : 1.65));
            weights[i] = w;
            remainingWeight += w;
        }
        long remainingBudgetMs = sheetBudgetMs * working.Sheets.Count;

        for (int si = 0; si < working.Sheets.Count; si++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sheet = working.Sheets[si];
            if (sheet.Placements.Count < 3) continue;

            // Give each sheet its own polishing budget weighted toward mid-density sheets
            // with open concave windows while still reserving minimum time for dense/trailing sheets.
            long effectiveSheetBudgetMs = working.Sheets.Count <= 1
                ? sheetBudgetMs
                : Math.Clamp(
                    (long)(remainingBudgetMs * weights[si] / Math.Max(0.1, remainingWeight)),
                    Math.Min(sheetBudgetMs, 1500),
                    (long)(sheetBudgetMs * 1.75));
            var sheetWatch = System.Diagnostics.Stopwatch.StartNew();
            report?.Invoke(CoreLoc.T($"Причёсывание деловых остатков: лист {si + 1}/{working.Sheets.Count}...", $"Polishing remnants: sheet {si + 1}/{working.Sheets.Count}..."));

            double baseUtility = EvaluateRemnantUtility(sheet, options);
            double baseQuality = NestingQuality.Score(working);
            double baseCleanStrip = SheetCleanEdgeStripArea(sheet, options);
            long singleBudgetMs = (long)(effectiveSheetBudgetMs * 0.65);

            // Cache inflated polygons and placed bounds once per sheet (updated only when a move succeeds).
            var inflated = new Paths64?[sheet.Placements.Count];
            var pBounds = new Bounds2D[sheet.Placements.Count];
            var shapes = new NestingShape?[sheet.Placements.Count];
            for (int i = 0; i < sheet.Placements.Count; i++)
                RefreshPartCache(sheet.Placements[i], sep, out shapes[i], out pBounds[i], out inflated[i]);

            for (int pass = 0; pass < 2; pass++)
            {
                if (sheetWatch.ElapsedMilliseconds > effectiveSheetBudgetMs) break;
                bool passChanged = false;

                // Prioritize small/medium parts enclosed inside concave cutouts first
                // (most likely to spoil a clean internal window), then remaining compact parts.
                // Prioritize solo spoilers inside large concave windows first (evacuating one part
                // frees the whole cutout), then smaller multi-occupant clusters and remaining parts.
                var hostOf = new (int HostIdx, double HostArea)[sheet.Placements.Count];
                var hostOccupants = new int[sheet.Placements.Count];
                for (int i = 0; i < sheet.Placements.Count; i++)
                {
                    hostOf[i] = (-1, 0);
                    double bArea = pBounds[i].Width * pBounds[i].Height;
                    double bestHArea = double.PositiveInfinity;
                    for (int j = 0; j < sheet.Placements.Count; j++)
                    {
                        if (j == i || shapes[j] == null) continue;
                        double jbArea = pBounds[j].Width * pBounds[j].Height;
                        if (jbArea > bArea * 1.35 && shapes[j]!.MaterialAreaMm2 < jbArea * 0.72 &&
                            pBounds[i].MinX >= pBounds[j].MinX - 1 && pBounds[i].MaxX <= pBounds[j].MaxX + 1 &&
                            pBounds[i].MinY >= pBounds[j].MinY - 1 && pBounds[i].MaxY <= pBounds[j].MaxY + 1 &&
                            jbArea < bestHArea)
                        {
                            bestHArea = jbArea;
                            hostOf[i] = (j, jbArea);
                        }
                    }
                    if (hostOf[i].HostIdx >= 0) hostOccupants[hostOf[i].HostIdx]++;
                }

                var orderedIndices = Enumerable.Range(0, sheet.Placements.Count)
                    .Where(i => pBounds[i].Width * pBounds[i].Height <= usableW * usableH * 0.28)
                    .Select(i =>
                    {
                        var (hIdx, hArea) = hostOf[i];
                        double bArea = pBounds[i].Width * pBounds[i].Height;
                        int insideConcaveBox = hIdx >= 0 ? 0 : 1;
                        int isSubFrame = hostOccupants[i] > 0 ? 1 : 0;
                        int siblings = hIdx >= 0 ? Math.Max(0, hostOccupants[hIdx] - 1) : int.MaxValue;
                        return (Index: i, InsideConcave: insideConcaveBox, IsSubFrame: isSubFrame, Siblings: siblings, HostArea: hArea, Area: bArea);
                    })
                    .OrderBy(x => x.InsideConcave)
                    .ThenBy(x => x.IsSubFrame)
                    .ThenBy(x => x.Siblings)
                    .ThenBy(x => x.Area)
                    .Select(x => x.Index)
                    .ToArray();

                long perPartBudgetMs = Math.Max(900, singleBudgetMs / 3);
                foreach (int idx in orderedIndices)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (sheetWatch.ElapsedMilliseconds > singleBudgetMs) break;
                    long partDeadlineMs = Math.Min(singleBudgetMs, sheetWatch.ElapsedMilliseconds + perPartBudgetMs);

                    var orig = sheet.Placements[idx];
                    var origBounds = pBounds[idx];
                    var occupiedWithout = new Paths64(sheet.Placements.Count);
                    for (int j = 0; j < sheet.Placements.Count; j++)
                    {
                        if (j == idx || inflated[j] == null) continue;
                        occupiedWithout.AddRange(inflated[j]!);
                    }

                    Paths64 diffWithoutSelf;
                    List<FreeRegion> freeRegions;
                    try
                    {
                        diffWithoutSelf = Clipper.Difference(sheetBox, occupiedWithout, FillRule.NonZero);
                        freeRegions = BuildFreeRegions(diffWithoutSelf);
                    }
                    catch { continue; }

                    if (freeRegions.Count == 0) continue;
                    // Smallest-fitting free region first (Best-Fit) fills tighter pockets before giant clean cutouts!
                    freeRegions.Sort((a, b) => a.NetAreaMm2.CompareTo(b.NetAreaMm2));

                    var bestPlacement = orig;
                    double bestUtility = baseUtility;
                    double bestQuality = baseQuality;

                    var orthoAngles = new[] { 0.0, 90.0, 180.0, 270.0 };
                    var angles = orthoAngles.Contains(orig.RotationDegrees)
                        ? orthoAngles
                        : orthoAngles.Append(orig.RotationDegrees).ToArray();
                    var mirrorModes = orig.Part.AllowAutoMirror ? new[] { false, true } : new[] { orig.Mirrored };

                    foreach (var region in freeRegions)
                    {
                        if (sheetWatch.ElapsedMilliseconds > partDeadlineMs) break;
                        double minDim = Math.Min(origBounds.Width, origBounds.Height);
                        if (region.WidthMm + 0.5 < minDim || region.HeightMm + 0.5 < minDim)
                            continue;

                        foreach (double ang in angles)
                        foreach (bool mir in mirrorModes)
                        {
                            if (sheetWatch.ElapsedMilliseconds > partDeadlineMs) break;
                            NestingShape candShape;
                            try { candShape = NestingPolygonGeometry.Build(orig.Part, ang, mir); }
                            catch { continue; }

                            double w = candShape.Bounds.Width;
                            double h = candShape.Bounds.Height;
                            if (region.WidthMm + 0.5 < w || region.HeightMm + 0.5 < h)
                                continue;

                            bool convexish = candShape.MaterialAreaMm2 >= w * h * 0.45;
                            var samplePt = SampleMaterialPoint(candShape);
                            var candidatePositions = BuildRegionCandidatePositions(
                                region, w, h, pBounds, idx, sep, options);
                            int validInCombo = 0;
                            bool diversifyGrid = region.NetAreaMm2 > 220_000;
                            int maxValid = diversifyGrid ? 80 : 24;
                            var cellHits = diversifyGrid ? new HashSet<(int, int)>() : null;

                            foreach (var (tx, ty) in candidatePositions)
                            {
                                if (validInCombo >= maxValid || sheetWatch.ElapsedMilliseconds > partDeadlineMs) break;
                                if (Math.Abs(tx - origBounds.MinX) < 2.0 &&
                                    Math.Abs(ty - origBounds.MinY) < 2.0 &&
                                    Math.Abs(ang - orig.RotationDegrees) < 1e-6 &&
                                    mir == orig.Mirrored)
                                    continue;

                                if (tx < options.MarginMm - 1e-6 || ty < options.MarginMm - 1e-6 ||
                                    tx + w > options.SheetWidthMm - options.MarginMm + 1e-6 ||
                                    ty + h > options.SheetHeightMm - options.MarginMm + 1e-6)
                                    continue;

                                (int, int) ck = ((int)(tx / 180.0), (int)(ty / 180.0));
                                if (cellHits != null && cellHits.Contains(ck))
                                    continue;

                                if (convexish)
                                {
                                    var testPt = new Point64(
                                        (long)Math.Round((tx + samplePt.X) * Scale),
                                        (long)Math.Round((ty + samplePt.Y) * Scale));
                                    if (!PointInRegion(testPt, in region))
                                        continue;
                                }

                                var cand = orig with { OriginX = tx, OriginY = ty, RotationDegrees = ang, Mirrored = mir };
                                if (!FastLocalValid(cand, tx, ty, w, h, sheet.Placements, pBounds, idx, sep, options))
                                    continue;

                                validInCombo++;
                                cellHits?.Add(ck);
                                cand = SlideIntoRegionCorner(cand, tx, ty, w, h, region, sheet.Placements, pBounds, idx, sep, options, cornerPreference);

                                sheet.Placements[idx] = cand;
                                var candInf = BuildInflatedPolygon(cand, sep);
                                double newUtility = EvaluateRemnantUtilityFromBaseFree(diffWithoutSelf, candInf, options);
                                double newQuality = NestingQuality.Score(working);
                                if (newUtility > bestUtility + 2_500 &&
                                    PassesRemnantQualityGate(sheet, options, bestQuality, baseCleanStrip, newQuality, newUtility, bestUtility) &&
                                    LayoutSafety.Validate(working, si, out _))
                                {
                                    bestPlacement = cand;
                                    bestUtility = newUtility;
                                    bestQuality = newQuality;
                                }
                            }
                        }
                    }

                    sheet.Placements[idx] = bestPlacement;
                    if (!ReferenceEquals(bestPlacement, orig) && bestUtility > baseUtility + 2_500)
                    {
                        baseUtility = bestUtility;
                        baseQuality = bestQuality;
                        baseCleanStrip = SheetCleanEdgeStripArea(sheet, options);
                        RefreshPartCache(bestPlacement, sep, out shapes[idx], out pBounds[idx], out inflated[idx]);
                        relocatedCount++;
                        passChanged = true;
                    }
                }

                // 2-step pocket exchange: if evacuating a larger spoiler from a major clean frame
                // requires first vacating a smaller pocket occupant to an exterior slot, try it atomically.
                if (sheetWatch.ElapsedMilliseconds < effectiveSheetBudgetMs)
                {
                    int swapped = TryTwoStepPocketExchange(
                        working, si, sheetBox, sep, options, cornerPreference, sheetWatch, effectiveSheetBudgetMs,
                        shapes, pBounds, inflated, ref baseUtility, ref baseQuality, ref baseCleanStrip, cancellationToken);
                    if (swapped > 0)
                    {
                        relocatedCount += swapped;
                        passChanged = true;
                    }
                }

                if (!passChanged) break;
            }
            remainingBudgetMs = Math.Max(0, remainingBudgetMs - sheetWatch.ElapsedMilliseconds);
            remainingWeight = Math.Max(0, remainingWeight - weights[si]);
        }

        if (relocatedCount > 0)
            report?.Invoke(CoreLoc.T($"Сохранение деловых кусков: переставлено деталей: {relocatedCount}", $"Preserving usable remnants: relocated {relocatedCount} part(s)"));

        return relocatedCount;
    }

    private static NestingPlacement SlideIntoRegionCorner(
        NestingPlacement cand,
        double tx,
        double ty,
        double w,
        double h,
        in FreeRegion region,
        IReadOnlyList<NestingPlacement> all,
        Bounds2D[] allBounds,
        int selfIdx,
        double sep,
        NestingOptions options,
        PackingCornerPreference cornerPreference)
    {
        int dirX = cornerPreference is PackingCornerPreference.TopLeft or PackingCornerPreference.BottomLeft ? -1
            : cornerPreference is PackingCornerPreference.TopRight or PackingCornerPreference.BottomRight ? 1
            : (tx < (region.MinX + region.MaxX - w) * 0.5 ? -1 : 1);
        int dirY = cornerPreference is PackingCornerPreference.TopLeft or PackingCornerPreference.TopRight ? 1
            : cornerPreference is PackingCornerPreference.BottomLeft or PackingCornerPreference.BottomRight ? -1
            : (ty < (region.MinY + region.MaxY - h) * 0.5 ? -1 : 1);

        double maxSlideX = dirX < 0 ? cand.OriginX - options.MarginMm : (options.SheetWidthMm - options.MarginMm) - (cand.OriginX + w);
        double sx = dirX * BinarySlideMax(cand, dirX, 0, Math.Min(28, Math.Max(0, maxSlideX)), w, h, all, allBounds, selfIdx, sep, options);
        if (Math.Abs(sx) > 0.25) cand = cand with { OriginX = cand.OriginX + sx };
        double maxSlideY = dirY < 0 ? cand.OriginY - options.MarginMm : (options.SheetHeightMm - options.MarginMm) - (cand.OriginY + h);
        double sy = dirY * BinarySlideMax(cand, 0, dirY, Math.Min(28, Math.Max(0, maxSlideY)), w, h, all, allBounds, selfIdx, sep, options);
        if (Math.Abs(sy) > 0.25) cand = cand with { OriginY = cand.OriginY + sy };
        return cand;
    }

    private static int TryTwoStepPocketExchange(
        NestingResult working,
        int sheetIdx,
        Paths64 sheetBox,
        double sep,
        NestingOptions options,
        PackingCornerPreference cornerPreference,
        System.Diagnostics.Stopwatch watch,
        long budgetMs,
        NestingShape?[] shapes,
        Bounds2D[] pBounds,
        Paths64?[] inflated,
        ref double baseUtility,
        ref double baseQuality,
        ref double baseCleanStrip,
        CancellationToken cancellationToken)
    {
        var sheet = working.Sheets[sheetIdx];
        int n = sheet.Placements.Count;
        var insideHost = new (int HostIdx, double HostArea, Bounds2D HostBounds)?[n];

        for (int i = 0; i < n; i++)
        {
            double bArea = pBounds[i].Width * pBounds[i].Height;
            if (bArea < 1_000) continue;
            int bestHost = -1;
            double bestHostArea = double.PositiveInfinity;
            for (int j = 0; j < n; j++)
            {
                if (j == i || shapes[j] == null) continue;
                double jbArea = pBounds[j].Width * pBounds[j].Height;
                if (jbArea < bArea * 1.4 || shapes[j]!.MaterialAreaMm2 >= jbArea * 0.72) continue;
                if (pBounds[i].MinX >= pBounds[j].MinX - 1 && pBounds[i].MaxX <= pBounds[j].MaxX + 1 &&
                    pBounds[i].MinY >= pBounds[j].MinY - 1 && pBounds[i].MaxY <= pBounds[j].MaxY + 1 &&
                    jbArea < bestHostArea)
                {
                    bestHost = j;
                    bestHostArea = jbArea;
                }
            }
            if (bestHost >= 0)
                insideHost[i] = (bestHost, bestHostArea, pBounds[bestHost]);
        }

        var donors = Enumerable.Range(0, n)
            .Where(i => insideHost[i] is { HostArea: >= 90_000 })
            .OrderByDescending(i => insideHost[i]!.Value.HostArea)
            .Take(6)
            .ToArray();
        var occupants = Enumerable.Range(0, n)
            .Where(i => insideHost[i] != null)
            .OrderBy(i => pBounds[i].Width * pBounds[i].Height)
            .ToArray();

        if (donors.Length == 0 || occupants.Length < 2) return 0;

        int totalSwapped = 0;
        var orthoAngles = new[] { 0.0, 90.0, 180.0, 270.0 };

        foreach (int donorIdx in donors)
        {
            if (watch.ElapsedMilliseconds > budgetMs) break;
            if (insideHost[donorIdx] is not { } donorHost) continue;
            var donorOrig = sheet.Placements[donorIdx];
            double donorArea = pBounds[donorIdx].Width * pBounds[donorIdx].Height;

            foreach (int occIdx in occupants)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (watch.ElapsedMilliseconds > budgetMs) break;
                if (occIdx == donorIdx || insideHost[occIdx] is not { } occHost) continue;
                if (occHost.HostIdx == donorHost.HostIdx) continue;
                if (occHost.HostArea >= donorHost.HostArea * 0.92) continue;
                double occArea = pBounds[occIdx].Width * pBounds[occIdx].Height;
                if (occArea >= donorArea * 0.92) continue;

                var occOrig = sheet.Placements[occIdx];
                var occOrigBounds = pBounds[occIdx];

                // 1) Remove both donor and occupant to see if donor fits snugly in occupant's freed pocket.
                var occWithoutBoth = new Paths64(n);
                for (int k = 0; k < n; k++)
                {
                    if (k == donorIdx || k == occIdx || inflated[k] == null) continue;
                    occWithoutBoth.AddRange(inflated[k]!);
                }

                List<FreeRegion> freedRegions;
                try { freedRegions = BuildFreeRegions(Clipper.Difference(sheetBox, occWithoutBoth, FillRule.NonZero)); }
                catch { continue; }

                double occCx = (occOrigBounds.MinX + occOrigBounds.MaxX) * 0.5;
                double occCy = (occOrigBounds.MinY + occOrigBounds.MaxY) * 0.5;
                var occCenterPt = new Point64((long)Math.Round(occCx * Scale), (long)Math.Round(occCy * Scale));

                var pocketRegions = freedRegions
                    .Where(r => r.MinX >= occHost.HostBounds.MinX - 15 && r.MaxX <= occHost.HostBounds.MaxX + 15 &&
                                r.MinY >= occHost.HostBounds.MinY - 15 && r.MaxY <= occHost.HostBounds.MaxY + 15 &&
                                (PointInRegion(occCenterPt, in r) ||
                                 (r.MaxX >= occOrigBounds.MinX && r.MinX <= occOrigBounds.MaxX &&
                                  r.MaxY >= occOrigBounds.MinY && r.MinY <= occOrigBounds.MaxY)))
                    .OrderBy(r => r.NetAreaMm2)
                    .ToList();
                if (pocketRegions.Count == 0) continue;

                // Temporarily vacate occIdx from bounds check while fitting donorIdx into occHost.
                pBounds[occIdx] = new Bounds2D(-1e6, -1e6, -1e6 + 1, -1e6 + 1);
                var donorMatches = new List<NestingPlacement>(4);
                var dAngles = orthoAngles.Contains(donorOrig.RotationDegrees)
                    ? orthoAngles : orthoAngles.Append(donorOrig.RotationDegrees).ToArray();
                var dMirrors = donorOrig.Part.AllowAutoMirror ? new[] { false, true } : new[] { donorOrig.Mirrored };

                foreach (var reg in pocketRegions)
                {
                    if (donorMatches.Count >= 4) break;
                    foreach (double ang in dAngles)
                    foreach (bool mir in dMirrors)
                    {
                        NestingShape dSh;
                        try { dSh = NestingPolygonGeometry.Build(donorOrig.Part, ang, mir); }
                        catch { continue; }
                        double dw = dSh.Bounds.Width, dh = dSh.Bounds.Height;
                        if (reg.WidthMm + 0.5 < dw || reg.HeightMm + 0.5 < dh) continue;

                        bool convexish = dSh.MaterialAreaMm2 >= dw * dh * 0.45;
                        var samplePt = SampleMaterialPoint(dSh);
                        int hits = 0;
                        foreach (var (tx, ty) in BuildRegionCandidatePositions(reg, dw, dh, pBounds, donorIdx, sep, options))
                        {
                            if (hits >= 6) break;
                            if (tx < options.MarginMm - 1e-6 || ty < options.MarginMm - 1e-6 ||
                                tx + dw > options.SheetWidthMm - options.MarginMm + 1e-6 ||
                                ty + dh > options.SheetHeightMm - options.MarginMm + 1e-6)
                                continue;
                            if (convexish && !PointInRegion(new Point64((long)Math.Round((tx + samplePt.X) * Scale),
                                (long)Math.Round((ty + samplePt.Y) * Scale)), in reg))
                                continue;
                            var dCand = donorOrig with { OriginX = tx, OriginY = ty, RotationDegrees = ang, Mirrored = mir };
                            if (!FastLocalValid(dCand, tx, ty, dw, dh, sheet.Placements, pBounds, donorIdx, sep, options))
                                continue;
                            dCand = SlideIntoRegionCorner(dCand, tx, ty, dw, dh, reg, sheet.Placements, pBounds, donorIdx, sep, options, cornerPreference);
                            donorMatches.Add(dCand);
                            hits++;
                            break;
                        }
                    }
                }

                if (donorMatches.Count == 0)
                {
                    pBounds[occIdx] = occOrigBounds;
                    continue;
                }

                // 2) Try placing the displaced smaller occupant anywhere outside the donor's evacuated major frame.
                var bestDonor = donorOrig;
                var bestOcc = occOrig;
                double bestUtil = baseUtility;
                double bestQual = baseQuality;
                bool foundSwap = false;

                var oAngles = orthoAngles.Contains(occOrig.RotationDegrees)
                    ? orthoAngles : orthoAngles.Append(occOrig.RotationDegrees).ToArray();
                var oMirrors = occOrig.Part.AllowAutoMirror ? new[] { false, true } : new[] { occOrig.Mirrored };

                foreach (var dCand in donorMatches)
                {
                    if (watch.ElapsedMilliseconds > budgetMs) break;
                    sheet.Placements[donorIdx] = dCand;
                    RefreshPartCache(dCand, sep, out _, out var dNewBounds, out var dNewInf);
                    pBounds[donorIdx] = dNewBounds;

                    var occWithDonor = new Paths64(occWithoutBoth.Count + (dNewInf?.Count ?? 0));
                    occWithDonor.AddRange(occWithoutBoth);
                    if (dNewInf != null) occWithDonor.AddRange(dNewInf);

                    List<FreeRegion> afterFreeRegions;
                    try { afterFreeRegions = BuildFreeRegions(Clipper.Difference(sheetBox, occWithDonor, FillRule.NonZero)); }
                    catch { continue; }

                    // Exclude regions inside donor's evacuated big host first, smallest-fitting regions first.
                    var targetRegions = afterFreeRegions
                        .Where(r => !(r.MinX >= donorHost.HostBounds.MinX - 15 && r.MaxX <= donorHost.HostBounds.MaxX + 15 &&
                                      r.MinY >= donorHost.HostBounds.MinY - 15 && r.MaxY <= donorHost.HostBounds.MaxY + 15))
                        .OrderBy(r => r.NetAreaMm2)
                        .ToList();

                    foreach (var reg in targetRegions)
                    {
                        if (watch.ElapsedMilliseconds > budgetMs) break;
                        double minDim = Math.Min(occOrigBounds.Width, occOrigBounds.Height);
                        if (reg.WidthMm + 0.5 < minDim || reg.HeightMm + 0.5 < minDim) continue;

                        foreach (double ang in oAngles)
                        foreach (bool mir in oMirrors)
                        {
                            NestingShape oSh;
                            try { oSh = NestingPolygonGeometry.Build(occOrig.Part, ang, mir); }
                            catch { continue; }
                            double ow = oSh.Bounds.Width, oh = oSh.Bounds.Height;
                            if (reg.WidthMm + 0.5 < ow || reg.HeightMm + 0.5 < oh) continue;

                            bool convexish = oSh.MaterialAreaMm2 >= ow * oh * 0.45;
                            var samplePt = SampleMaterialPoint(oSh);
                            int validInReg = 0;

                            foreach (var (tx, ty) in BuildRegionCandidatePositions(reg, ow, oh, pBounds, occIdx, sep, options))
                            {
                                if (validInReg >= 16) break;
                                if (tx < options.MarginMm - 1e-6 || ty < options.MarginMm - 1e-6 ||
                                    tx + ow > options.SheetWidthMm - options.MarginMm + 1e-6 ||
                                    ty + oh > options.SheetHeightMm - options.MarginMm + 1e-6)
                                    continue;
                                if (convexish && !PointInRegion(new Point64((long)Math.Round((tx + samplePt.X) * Scale),
                                    (long)Math.Round((ty + samplePt.Y) * Scale)), in reg))
                                    continue;

                                var oCand = occOrig with { OriginX = tx, OriginY = ty, RotationDegrees = ang, Mirrored = mir };
                                if (!FastLocalValid(oCand, tx, ty, ow, oh, sheet.Placements, pBounds, occIdx, sep, options))
                                    continue;

                                validInReg++;
                                oCand = SlideIntoRegionCorner(oCand, tx, ty, ow, oh, reg, sheet.Placements, pBounds, occIdx, sep, options, cornerPreference);
                                sheet.Placements[occIdx] = oCand;
                                var oInf = BuildInflatedPolygon(oCand, sep);
                                double newUtil = EvaluateRemnantUtilityWithCache(sheetBox, inflated, donorIdx, dNewInf, options, occIdx, oInf);
                                double newQual = NestingQuality.Score(working);
                                if (newUtil > bestUtil + 2_500 &&
                                    PassesRemnantQualityGate(sheet, options, bestQual, baseCleanStrip, newQual, newUtil, bestUtil) &&
                                    LayoutSafety.Validate(working, sheetIdx, out _))
                                {
                                    bestDonor = dCand;
                                    bestOcc = oCand;
                                    bestUtil = newUtil;
                                    bestQual = newQual;
                                    foundSwap = true;
                                }
                            }
                        }
                    }
                }

                if (foundSwap && bestUtil > baseUtility + 2_500)
                {
                    sheet.Placements[donorIdx] = bestDonor;
                    sheet.Placements[occIdx] = bestOcc;
                    baseUtility = bestUtil;
                    baseQuality = bestQual;
                    baseCleanStrip = SheetCleanEdgeStripArea(sheet, options);
                    RefreshPartCache(bestDonor, sep, out shapes[donorIdx], out pBounds[donorIdx], out inflated[donorIdx]);
                    RefreshPartCache(bestOcc, sep, out shapes[occIdx], out pBounds[occIdx], out inflated[occIdx]);
                    totalSwapped += 2;
                    break;
                }
                else
                {
                    sheet.Placements[donorIdx] = donorOrig;
                    sheet.Placements[occIdx] = occOrig;
                    RefreshPartCache(donorOrig, sep, out shapes[donorIdx], out pBounds[donorIdx], out inflated[donorIdx]);
                    RefreshPartCache(occOrig, sep, out shapes[occIdx], out pBounds[occIdx], out inflated[occIdx]);
                }
            }
        }

        return totalSwapped;
    }

    private static bool FastLocalValid(
        NestingPlacement cand,
        double tx,
        double ty,
        double w,
        double h,
        IReadOnlyList<NestingPlacement> all,
        Bounds2D[] allBounds,
        int selfIdx,
        double sep,
        NestingOptions options)
    {
        var mini = new NestingResult { Options = options };
        var sh = new NestingSheet { Index = 0 };
        sh.Placements.Add(cand with { SheetIndex = 0 });
        double x1 = tx - sep - 0.5, y1 = ty - sep - 0.5;
        double x2 = tx + w + sep + 0.5, y2 = ty + h + sep + 0.5;
        for (int j = 0; j < all.Count; j++)
        {
            if (j == selfIdx) continue;
            var ob = allBounds[j];
            if (ob.MaxX < x1 || ob.MinX > x2 || ob.MaxY < y1 || ob.MinY > y2)
                continue;
            sh.Placements.Add(all[j] with { SheetIndex = 0 });
        }
        mini.Sheets.Add(sh);
        return LayoutSafety.Validate(mini, 0, out _);
    }

    private static void RefreshPartCache(
        NestingPlacement p,
        double sepMm,
        out NestingShape? shape,
        out Bounds2D bounds,
        out Paths64? inflated)
    {
        try
        {
            shape = NestingPolygonGeometry.Build(p.Part, p.RotationDegrees, p.Mirrored);
            bounds = PlacementGeometry.PlacedCutBounds(p);
            var proxy = NestingPolygonGeometry.BuildNfpProxy(p.Part, p.RotationDegrees, p.Mirrored, maxVerts: 88, outwardGuardMm: 0.15, minHoleAreaMm2: 150.0);
            var world = Translate(proxy, p.OriginX, p.OriginY);
            inflated = Clipper.InflatePaths(world, sepMm * Scale, JoinType.Miter, EndType.Polygon);
        }
        catch
        {
            shape = null;
            bounds = default;
            inflated = null;
        }
    }

    private static (double X, double Y) SampleMaterialPoint(NestingShape shape)
    {
        if (shape.Paths.Count == 0 || shape.Paths[0].Count == 0)
            return (shape.Bounds.Width * 0.5, shape.Bounds.Height * 0.5);
        var p = shape.Paths[0];
        double sx = 0, sy = 0;
        foreach (var v in p) { sx += v.X; sy += v.Y; }
        double cx = sx / p.Count / Scale;
        double cy = sy / p.Count / Scale;
        var pt = new Point64((long)Math.Round(cx * Scale), (long)Math.Round(cy * Scale));
        if (Clipper.PointInPolygon(pt, p) == PointInPolygonResult.IsInside)
            return (cx, cy);
        // Concave frame fallback: point just inward from first vertex midpoint
        var v0 = p[0];
        var v1 = p[1];
        return ((v0.X + v1.X) * 0.5 / Scale, (v0.Y + v1.Y) * 0.5 / Scale);
    }

    private static List<(double X, double Y)> BuildRegionCandidatePositions(
        FreeRegion region,
        double w,
        double h,
        Bounds2D[] allBounds,
        int selfIdx,
        double sep,
        NestingOptions options)
    {
        double rx1 = Math.Max(options.MarginMm, region.MinX);
        double ry1 = Math.Max(options.MarginMm, region.MinY);
        double rx2 = Math.Min(options.SheetWidthMm - options.MarginMm, region.MaxX);
        double ry2 = Math.Min(options.SheetHeightMm - options.MarginMm, region.MaxY);
        double maxX = Math.Max(rx1, rx2 - w);
        double maxY = Math.Max(ry1, ry2 - h);

        var xs = new List<double>(26) { rx1, maxX };
        var ys = new List<double>(26) { ry1, maxY };

        void AddX(double x)
        {
            if (x < rx1 - 0.5 || x + w > rx2 + 0.5) return;
            double cx = Math.Clamp(x, rx1, maxX);
            if (xs.Count < 26 && !xs.Any(v => Math.Abs(v - cx) < 2.0)) xs.Add(cx);
        }
        void AddY(double y)
        {
            if (y < ry1 - 0.5 || y + h > ry2 + 0.5) return;
            double cy = Math.Clamp(y, ry1, maxY);
            if (ys.Count < 26 && !ys.Any(v => Math.Abs(v - cy) < 2.0)) ys.Add(cy);
        }

        // First reserve tab-bypass insets and midpoints BEFORE neighbor bounds can fill slots.
        AddX(rx1 + 9);
        AddX(rx1 + 18);
        AddX(maxX - 9);
        AddX(maxX - 18);
        AddX((rx1 + maxX) * 0.5);
        AddY(ry1 + 9);
        AddY(ry1 + 18);
        AddY(maxY - 9);
        AddY(maxY - 18);
        AddY((ry1 + maxY) * 0.5);

        // Neighbor-aligned coordinates catch L-shaped pockets or half-occupied cutouts.
        // Prioritize interior occupants ahead of outer neighboring parts, skipping enclosing frames.
        var interiorNeighbors = new List<Bounds2D>();
        var borderNeighbors = new List<Bounds2D>();
        for (int j = 0; j < allBounds.Length; j++)
        {
            if (j == selfIdx) continue;
            var ob = allBounds[j];
            if (ob.MaxX + sep < rx1 - 5 || ob.MinX - sep > rx2 + 5 ||
                ob.MaxY + sep < ry1 - 5 || ob.MinY - sep > ry2 + 5)
                continue;
            bool enclosesPocket = ob.MinX <= rx1 - 15 && ob.MaxX >= rx2 + 15 &&
                                  ob.MinY <= ry1 - 15 && ob.MaxY >= ry2 + 15;
            if (enclosesPocket) continue;
            bool insidePocket = ob.MinX >= rx1 - 12 && ob.MaxX <= rx2 + 12 &&
                                ob.MinY >= ry1 - 12 && ob.MaxY <= ry2 + 12;
            if (insidePocket) interiorNeighbors.Add(ob);
            else borderNeighbors.Add(ob);
        }
        foreach (var ob in interiorNeighbors.Concat(borderNeighbors))
        {
            AddX(ob.MaxX + sep);
            AddX(ob.MinX - sep - w);
            AddY(ob.MaxY + sep);
            AddY(ob.MinY - sep - h);
        }

        // Order primary outer corners + tab-inset corners first, then uniform 4x4 grid, then full neighbor pairs.
        var result = new List<(double X, double Y)>(xs.Count * ys.Count + 24);
        var seen = new HashSet<(int, int)>();
        void Push(double x, double y)
        {
            if (seen.Add(((int)Math.Round(x), (int)Math.Round(y))))
                result.Add((x, y));
        }

        Push(rx1, ry1);
        Push(maxX, ry1);
        Push(rx1, maxY);
        Push(maxX, maxY);
        Push(Math.Max(rx1, maxX - 9), Math.Max(ry1, maxY - 9));
        Push(Math.Min(maxX, rx1 + 9), Math.Max(ry1, maxY - 9));
        Push(Math.Max(rx1, maxX - 9), Math.Min(maxY, ry1 + 9));
        Push(Math.Min(maxX, rx1 + 9), Math.Min(maxY, ry1 + 9));

        // 4x4 interior grid ensures narrow corridors past wall tabs always land at least one seed probe.
        for (int gx = 0; gx < 4; gx++)
        {
            double px = rx1 + (maxX - rx1) * gx / 3.0;
            for (int gy = 0; gy < 4; gy++)
            {
                double py = ry1 + (maxY - ry1) * gy / 3.0;
                Push(px, py);
            }
        }

        // Direct bay/corner probes snug against each bordering/interior neighbor catch tight
        // exterior pockets even on giant compound L-shaped free regions before grid fallback.
        void PushIfInside(double x, double y)
        {
            if (x < rx1 - 0.5 || x + w > rx2 + 0.5 || y < ry1 - 0.5 || y + h > ry2 + 0.5) return;
            Push(Math.Clamp(x, rx1, maxX), Math.Clamp(y, ry1, maxY));
        }

        foreach (var ob in interiorNeighbors.Concat(borderNeighbors))
        {
            double xr = ob.MaxX + sep;
            double xl = ob.MinX - sep - w;
            double yt = ob.MaxY + sep;
            double yb = ob.MinY - sep - h;
            PushIfInside(xr, ob.MinY);
            PushIfInside(xr, ob.MaxY - h);
            PushIfInside(xl, ob.MinY);
            PushIfInside(xl, ob.MaxY - h);
            PushIfInside(ob.MinX, yt);
            PushIfInside(ob.MaxX - w, yt);
            PushIfInside(ob.MinX, yb);
            PushIfInside(ob.MaxX - w, yb);
        }

        foreach (double x in xs)
            foreach (double y in ys)
                Push(x, y);
        return result;
    }

    /// <summary>
    /// Computes the approximate area (mm2) of the largest axis-aligned free rectangle
    /// inside UsableSheet \ Union(PlacedParts + Gap) using a fast histogram scan.
    /// </summary>
    public static double EstimateLargestFreeRectangleMm2(NestingSheet sheet, NestingOptions options)
    {
        var (topScore, secondaryScores) = ScanFreeRectangles(sheet, options);
        double secondaryBonus = 0;
        for (int i = 0; i < secondaryScores.Count; i++)
        {
            if (secondaryScores[i] >= 25_000)
                secondaryBonus += secondaryScores[i] * 0.12;
        }
        return topScore + secondaryBonus;
    }

    /// <summary>
    /// Superlinear concentration metric over all clean rectangular offcuts (>= 15,000 mm2)
    /// across the entire sheet so consolidating a secondary business cutout (not only top-1)
    /// strictly outweighs two fragmented pockets.
    /// </summary>
    public static double EvaluateRemnantUtility(NestingSheet sheet, NestingOptions options) =>
        ComputeUtilityFromScores(ScanFreeRectangles(sheet, options));

    private static double ComputeUtilityFromScores((double TopScore, List<double> SecondaryScores) scores)
    {
        static double Weight(double r) => r * (0.20 + 0.80 * (r / 150_000.0));
        double total = scores.TopScore >= 15_000 ? Weight(scores.TopScore) : 0;
        for (int i = 0; i < scores.SecondaryScores.Count; i++)
        {
            if (scores.SecondaryScores[i] >= 15_000)
                total += Weight(scores.SecondaryScores[i]);
        }
        return total;
    }

    private static double EvaluateRemnantUtilityFromBaseFree(
        Paths64 baseFreeMinusSelf,
        Paths64? placementInflated,
        NestingOptions options)
    {
        try
        {
            var freePolys = placementInflated != null && placementInflated.Count > 0
                ? Clipper.Difference(baseFreeMinusSelf, placementInflated, FillRule.NonZero)
                : baseFreeMinusSelf;
            if (freePolys.Count == 0) return 0;
            return ComputeUtilityFromScores(ScoreFreePolygons(freePolys, options));
        }
        catch
        {
            return 0;
        }
    }

    private static double EvaluateRemnantUtilityWithCache(
        Paths64 sheetBox,
        Paths64?[] inflated,
        int skipA,
        Paths64? replA,
        NestingOptions options,
        int skipB = -1,
        Paths64? replB = null)
    {
        try
        {
            var occupied = new Paths64(inflated.Length * 2);
            for (int i = 0; i < inflated.Length; i++)
            {
                if (i == skipA || i == skipB || inflated[i] == null) continue;
                occupied.AddRange(inflated[i]!);
            }
            if (replA != null) occupied.AddRange(replA);
            if (replB != null) occupied.AddRange(replB);
            var freePolys = Clipper.Difference(sheetBox, occupied, FillRule.NonZero);
            if (freePolys.Count == 0) return 0;
            return ComputeUtilityFromScores(ScoreFreePolygons(freePolys, options));
        }
        catch
        {
            return 0;
        }
    }

    private static Paths64? BuildInflatedPolygon(NestingPlacement p, double sepMm)
    {
        try
        {
            var proxy = NestingPolygonGeometry.BuildNfpProxy(p.Part, p.RotationDegrees, p.Mirrored, maxVerts: 88);
            var world = Translate(proxy, p.OriginX, p.OriginY);
            return Clipper.InflatePaths(world, sepMm * Scale, JoinType.Miter, EndType.Polygon);
        }
        catch { return null; }
    }

    private static Paths64 MakeSheetBox(NestingOptions options)
    {
        double minX = options.MarginMm, minY = options.MarginMm;
        double maxX = options.SheetWidthMm - options.MarginMm, maxY = options.SheetHeightMm - options.MarginMm;
        return new Paths64
        {
            new Path64
            {
                new((long)Math.Round(minX * Scale), (long)Math.Round(minY * Scale)),
                new((long)Math.Round(maxX * Scale), (long)Math.Round(minY * Scale)),
                new((long)Math.Round(maxX * Scale), (long)Math.Round(maxY * Scale)),
                new((long)Math.Round(minX * Scale), (long)Math.Round(maxY * Scale))
            }
        };
    }

    private static (double TopScore, List<double> SecondaryScores) ScanFreeRectangles(
        NestingSheet sheet,
        NestingOptions options)
    {
        double usableW = options.SheetWidthMm - 2 * options.MarginMm;
        double usableH = options.SheetHeightMm - 2 * options.MarginMm;
        if (usableW <= 10 || usableH <= 10) return (0, new List<double>());

        Paths64 freePolys;
        try
        {
            var sheetBox = MakeSheetBox(options);
            var occupied = new Paths64();
            double inflate = (options.GapMm + GuardMm) * Scale;
            foreach (var p in sheet.Placements)
            {
                var proxy = NestingPolygonGeometry.BuildNfpProxy(p.Part, p.RotationDegrees, p.Mirrored, maxVerts: 88);
                var world = Translate(proxy, p.OriginX, p.OriginY);
                occupied.AddRange(Clipper.InflatePaths(world, inflate, JoinType.Miter, EndType.Polygon));
            }
            freePolys = Clipper.Difference(sheetBox, occupied, FillRule.NonZero);
            if (freePolys.Count == 0) return (0, new List<double>());
        }
        catch
        {
            return (0, new List<double>());
        }

        return ScoreFreePolygons(freePolys, options);
    }

    private static (double TopScore, List<double> SecondaryScores) ScoreFreePolygons(
        Paths64 freePolys,
        NestingOptions options)
    {
        double minX = options.MarginMm;
        double minY = options.MarginMm;
        double usableW = options.SheetWidthMm - 2 * options.MarginMm;
        double usableH = options.SheetHeightMm - 2 * options.MarginMm;
        var regions = BuildFreeRegions(freePolys);
        if (regions.Count == 0) return (0, new List<double>());

        // Global 80x40 grid scan across the usable sheet, strictly respecting interior holes!
        const int cols = 80;
        const int rows = 40;
        double cellW = usableW / cols;
        double cellH = usableH / rows;
        var heights = new int[cols];
        double globalMaxScore = 0;

        for (int r = 0; r < rows; r++)
        {
            long ly = (long)Math.Round((minY + (r + 0.5) * cellH) * Scale);
            for (int c = 0; c < cols; c++)
            {
                long lx = (long)Math.Round((minX + (c + 0.5) * cellW) * Scale);
                heights[c] = PointInAnyRegion(new Point64(lx, ly), regions) ? heights[c] + 1 : 0;
            }
            globalMaxScore = Math.Max(globalMaxScore, LargestHistogramRectScore(heights, cellW, cellH));
        }

        // Per-region fine local scan: captures interior windows & secondary offcuts cleanly
        // without double-counting holes or fragmented shapes as solid remnants.
        var regionScores = new List<double>(regions.Count);
        foreach (var reg in regions)
        {
            if (reg.NetAreaMm2 < 18_000) continue;
            double rectScore = EstimateRegionLargestRectScore(in reg);
            if (rectScore <= 0) continue;
            // Weight axis-aligned rectangle utility primarily (72%), plus solidity-damped net area (28%)
            // so curved empty arches keep fair value without over-scoring L-shaped bitten leftovers.
            double boundsArea = Math.Max(1.0, reg.WidthMm * reg.HeightMm);
            double solidity = Math.Clamp(reg.NetAreaMm2 / boundsArea, 0.0, 1.0);
            double localScore = 0.72 * rectScore + 0.28 * reg.NetAreaMm2 * solidity;
            regionScores.Add(localScore);
        }
        regionScores.Sort((a, b) => b.CompareTo(a));

        double topScore = regionScores.Count > 0
            ? Math.Max(globalMaxScore, regionScores[0])
            : globalMaxScore;

        var secondary = regionScores.Count > 1
            ? regionScores.GetRange(1, regionScores.Count - 1)
            : new List<double>();
        return (topScore, secondary);
    }

    private static List<FreeRegion> BuildFreeRegions(Paths64 freePolys)
    {
        var outers = new List<(Path64 Poly, Rect64 Bounds, double Area)>();
        var holes = new List<(Path64 Poly, Rect64 Bounds, double Area)>();

        foreach (var p in freePolys)
        {
            if (p.Count < 3) continue;
            double area = Clipper.Area(p) / (Scale * Scale);
            var b = Clipper.GetBounds(p);
            if (area > 1.0) outers.Add((p, b, area));
            else if (area < -1.0) holes.Add((p, b, area));
        }

        if (outers.Count == 0) return new List<FreeRegion>();

        var holeLists = new List<(Path64 Poly, Rect64 Bounds)>[outers.Count];
        var netAreas = new double[outers.Count];
        for (int i = 0; i < outers.Count; i++)
        {
            holeLists[i] = new List<(Path64, Rect64)>();
            netAreas[i] = outers[i].Area;
        }

        // Assign each negative hole ring to the smallest positive outer ring that contains it.
        foreach (var hole in holes)
        {
            var probe = hole.Poly[0];
            int owner = -1;
            double bestArea = double.PositiveInfinity;
            for (int i = 0; i < outers.Count; i++)
            {
                var ob = outers[i].Bounds;
                if (probe.X < ob.left || probe.X > ob.right || probe.Y < ob.top || probe.Y > ob.bottom)
                    continue;
                if (outers[i].Area >= bestArea) continue;
                if (Clipper.PointInPolygon(probe, outers[i].Poly) != PointInPolygonResult.IsOutside)
                {
                    owner = i;
                    bestArea = outers[i].Area;
                }
            }
            if (owner >= 0)
            {
                holeLists[owner].Add((hole.Poly, hole.Bounds));
                netAreas[owner] += hole.Area;
            }
        }

        var regions = new List<FreeRegion>(outers.Count);
        for (int i = 0; i < outers.Count; i++)
        {
            if (netAreas[i] > 1.0)
                regions.Add(new FreeRegion(outers[i].Poly, outers[i].Bounds, holeLists[i], netAreas[i]));
        }
        return regions;
    }

    private static bool PointInAnyRegion(Point64 pt, List<FreeRegion> regions)
    {
        for (int i = 0; i < regions.Count; i++)
        {
            var reg = regions[i];
            if (PointInRegion(pt, in reg)) return true;
        }
        return false;
    }

    private static bool PointInRegion(Point64 pt, in FreeRegion reg)
    {
        var rb = reg.Bounds;
        if (pt.X < rb.left || pt.X > rb.right || pt.Y < rb.top || pt.Y > rb.bottom)
            return false;
        if (Clipper.PointInPolygon(pt, reg.Outer) != PointInPolygonResult.IsInside)
            return false;
        for (int hi = 0; hi < reg.Holes.Count; hi++)
        {
            var (holePoly, hb) = reg.Holes[hi];
            if (pt.X >= hb.left && pt.X <= hb.right && pt.Y >= hb.top && pt.Y <= hb.bottom &&
                Clipper.PointInPolygon(pt, holePoly) != PointInPolygonResult.IsOutside)
                return false;
        }
        return true;
    }

    private static double EstimateRegionLargestRectScore(in FreeRegion reg)
    {
        double rw = reg.WidthMm;
        double rh = reg.HeightMm;
        if (rw < 20 || rh < 20) return 0;

        const int lCols = 24;
        const int lRows = 16;
        double cellW = rw / lCols;
        double cellH = rh / lRows;
        double minX = reg.MinX;
        double minY = reg.MinY;
        var heights = new int[lCols];
        double best = 0;

        for (int r = 0; r < lRows; r++)
        {
            long ly = (long)Math.Round((minY + (r + 0.5) * cellH) * Scale);
            for (int c = 0; c < lCols; c++)
            {
                long lx = (long)Math.Round((minX + (c + 0.5) * cellW) * Scale);
                heights[c] = PointInRegion(new Point64(lx, ly), in reg) ? heights[c] + 1 : 0;
            }
            best = Math.Max(best, LargestHistogramRectScore(heights, cellW, cellH));
        }
        return best;
    }

    private static (double WidthMm, double HeightMm, double AreaMm2) EstimateRegionLargestRectDims(in FreeRegion reg)
    {
        double rw = reg.WidthMm;
        double rh = reg.HeightMm;
        if (rw < 20 || rh < 20) return (0, 0, 0);

        const int lCols = 24;
        const int lRows = 16;
        double cellW = rw / lCols;
        double cellH = rh / lRows;
        double minX = reg.MinX;
        double minY = reg.MinY;
        var heights = new int[lCols];
        double bestW = 0, bestH = 0, bestArea = 0;
        var stack = new Stack<int>(lCols);

        for (int r = 0; r < lRows; r++)
        {
            long ly = (long)Math.Round((minY + (r + 0.5) * cellH) * Scale);
            for (int c = 0; c < lCols; c++)
            {
                long lx = (long)Math.Round((minX + (c + 0.5) * cellW) * Scale);
                heights[c] = PointInRegion(new Point64(lx, ly), in reg) ? heights[c] + 1 : 0;
            }
            stack.Clear();
            for (int i = 0; i <= lCols; i++)
            {
                int cur = i == lCols ? 0 : heights[i];
                while (stack.Count > 0 && cur < heights[stack.Peek()])
                {
                    int hCells = heights[stack.Pop()];
                    int wCells = stack.Count == 0 ? i : i - stack.Peek() - 1;
                    double wMm = wCells * cellW;
                    double hMm = hCells * cellH;
                    double area = wMm * hMm;
                    if (area > bestArea)
                    {
                        bestArea = area;
                        bestW = wMm;
                        bestH = hMm;
                    }
                }
                stack.Push(i);
            }
        }
        return (bestW, bestH, bestArea);
    }

    private static double LargestHistogramRectScore(int[] h, double cellW, double cellH)
    {
        int n = h.Length;
        var stack = new Stack<int>(n);
        double maxScore = 0;
        for (int i = 0; i <= n; i++)
        {
            int cur = i == n ? 0 : h[i];
            while (stack.Count > 0 && cur < h[stack.Peek()])
            {
                int heightCells = h[stack.Pop()];
                int widthCells = stack.Count == 0 ? i : i - stack.Peek() - 1;
                double wMm = widthCells * cellW;
                double hMm = heightCells * cellH;
                double area = wMm * hMm;
                // Reward square-ish offcuts over narrow strips that warp under heat
                double squareFactor = 0.7 + 0.3 * Math.Min(wMm, hMm) / Math.Max(1.0, Math.Max(wMm, hMm));
                maxScore = Math.Max(maxScore, area * squareFactor);
            }
            stack.Push(i);
        }
        return maxScore;
    }

    /// <summary>
    /// Multi-step barrier-shift frontier compressor: lifts protruding frontier parts (plus small
    /// nearby blockers), slides remaining barrier strips perpendicularly toward an outer margin,
    /// and re-inserts the evacuated parts into the opened pockets and frame windows strictly inside
    /// a tighter sheet cutoff.
    /// </summary>
    private static int CompressFrontierWithBarrierShift(
        NestingResult working,
        Action<string>? report,
        CancellationToken cancellationToken,
        long sheetBudgetMs,
        PackingCornerPreference cornerPreference)
    {
        var options = working.Options;
        double sep = options.GapMm + GuardMm;
        double usableW = Math.Max(0, options.SheetWidthMm - 2 * options.MarginMm);
        double usableH = Math.Max(0, options.SheetHeightMm - 2 * options.MarginMm);
        if (usableW <= 20 || usableH <= 20) return 0;

        int totalMoves = 0;
        for (int si = 0; si < working.Sheets.Count; si++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sheet = working.Sheets[si];
            if (sheet.Placements.Count is < 4 or > 120) continue;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            double curMaxX = 0, curMaxY = 0;
            foreach (var pl in sheet.Placements)
            {
                var b = PlacementGeometry.PlacedCutBounds(pl);
                if (b.MaxX > curMaxX) curMaxX = b.MaxX;
                if (b.MaxY > curMaxY) curMaxY = b.MaxY;
            }

            bool tryX = options.SheetWidthMm - options.MarginMm - curMaxX >= 20.0 &&
                        cornerPreference is not (PackingCornerPreference.TopRight or PackingCornerPreference.BottomRight);
            bool tryY = options.SheetHeightMm - options.MarginMm - curMaxY >= 20.0 &&
                        cornerPreference is not (PackingCornerPreference.TopLeft or PackingCornerPreference.TopRight);
            if (!tryX && !tryY) continue;

            long xBudgetMs = tryY ? (long)(sheetBudgetMs * 0.7) : sheetBudgetMs;
            if (tryX)
                totalMoves += CompressAxisWithBarrierShift(working, si, compressX: true, sep, sw, xBudgetMs, cancellationToken);
            if (tryY && sw.ElapsedMilliseconds < sheetBudgetMs - 150)
                totalMoves += CompressAxisWithBarrierShift(working, si, compressX: false, sep, sw, sheetBudgetMs, cancellationToken);
        }

        if (totalMoves > 0)
            report?.Invoke(CoreLoc.T($"Сжатие выступающего фронта: перестроено вариантов: {totalMoves}", $"Frontier barrier-shift compression: {totalMoves} round(s)"));
        return totalMoves;
    }

    private static int CompressAxisWithBarrierShift(
        NestingResult working,
        int sheetIdx,
        bool compressX,
        double sep,
        System.Diagnostics.Stopwatch sw,
        long budgetMs,
        CancellationToken cancellationToken)
    {
        var sheet = working.Sheets[sheetIdx];
        var options = working.Options;
        int n = sheet.Placements.Count;
        int acceptedRounds = 0;

        for (int round = 0; round < 3; round++)
        {
            if (sw.ElapsedMilliseconds >= budgetMs) break;
            cancellationToken.ThrowIfCancellationRequested();

            var pBounds = new Bounds2D[n];
            var pShapes = new NestingShape?[n];
            double curExtent = 0, minPossible = options.MarginMm;
            double totalMaterial = 0;
            for (int i = 0; i < n; i++)
            {
                RefreshPartCache(sheet.Placements[i], sep, out pShapes[i], out pBounds[i], out _);
                double ext = compressX ? pBounds[i].MaxX : pBounds[i].MaxY;
                if (ext > curExtent) curExtent = ext;
                double partMinSpan = Math.Min(pBounds[i].Width, pBounds[i].Height);
                if (options.MarginMm + partMinSpan > minPossible) minPossible = options.MarginMm + partMinSpan;
                totalMaterial += pShapes[i]?.MaterialAreaMm2 ?? 0;
            }
            double crossSpan = compressX
                ? (options.SheetHeightMm - 2 * options.MarginMm)
                : (options.SheetWidthMm - 2 * options.MarginMm);
            minPossible = Math.Max(minPossible, options.MarginMm + totalMaterial / Math.Max(1.0, crossSpan));
            if (curExtent - minPossible < 15.0) break;

            var distinctExt = Enumerable.Range(0, n)
                .Select(i => compressX ? pBounds[i].MaxX : pBounds[i].MaxY)
                .OrderByDescending(v => v)
                .ToList();

            var cutCandidates = new List<double>();
            double prevSeen = double.PositiveInfinity;
            int stepIdx = 0;
            foreach (double val in distinctExt)
            {
                if (prevSeen - val < 1.5) continue;
                prevSeen = val;
                stepIdx++;
                if (stepIdx is >= 2 and <= 6 && curExtent - (val + 3.0) >= 12.0 && val + 3.0 >= minPossible - 5.0)
                    cutCandidates.Add(val + 3.0);
                if (curExtent - (val - 1.5) >= 12.0 && val - 1.5 >= minPossible - 5.0)
                    cutCandidates.Add(val - 1.5);
            }
            if (curExtent - 60.0 >= minPossible - 5.0) cutCandidates.Add(curExtent - 60.0);
            if (curExtent - 105.0 >= minPossible - 5.0) cutCandidates.Add(curExtent - 105.0);

            // Detect host frames whose bbox encloses other parts so we do not lift an occupied host as a blocker.
            var isHost = new bool[n];
            for (int j = 0; j < n; j++)
            {
                if (pShapes[j] == null) continue;
                double jbArea = pBounds[j].Width * pBounds[j].Height;
                if (pShapes[j]!.MaterialAreaMm2 >= jbArea * 0.72) continue;
                for (int i = 0; i < n; i++)
                {
                    if (i == j) continue;
                    if (pBounds[i].MinX >= pBounds[j].MinX - 1 && pBounds[i].MaxX <= pBounds[j].MaxX + 1 &&
                        pBounds[i].MinY >= pBounds[j].MinY - 1 && pBounds[i].MaxY <= pBounds[j].MaxY + 1)
                    {
                        isHost[j] = true;
                        break;
                    }
                }
            }

            int CountFrontier(double cut)
            {
                int cnt = 0;
                for (int i = 0; i < n; i++)
                    if (!isHost[i] && (compressX ? pBounds[i].MaxX : pBounds[i].MaxY) > cut - 1.0)
                        cnt++;
                return cnt;
            }

            var dedupCuts = new List<double>();
            foreach (double c in cutCandidates.OrderByDescending(v => v))
            {
                if (c >= curExtent - 10.0 || c < minPossible - 5.0) continue;
                if (dedupCuts.Count == 0 || dedupCuts[^1] - c >= 8.0)
                    dedupCuts.Add(c);
            }

            var cuts = dedupCuts
                .OrderBy(c =>
                {
                    int cnt = CountFrontier(c);
                    return cnt is >= 3 and <= 5 ? 0 : (cnt is 1 or 2 ? 1 : 2);
                })
                .ThenByDescending(c => c)
                .Take(6)
                .ToList();

            double baseCleanStrip = SheetCleanEdgeStripArea(sheet, options);
            var singleBaseSheet = new NestingSheet
            {
                Index = 0,
                ThicknessMm = sheet.ThicknessMm,
                Material = sheet.Material,
                Options = sheet.Options
            };
            foreach (var pl in sheet.Placements)
                singleBaseSheet.Placements.Add(pl with { SheetIndex = 0 });
            singleBaseSheet.Graphics.AddRange(sheet.Graphics);
            var singleBase = new NestingResult { Options = options };
            singleBase.Sheets.Add(singleBaseSheet);
            double baseLocalObjective = NestingQuality.Measure(singleBase).Objective;

            bool improvedRound = false;
            foreach (double cut in cuts)
            {
                if (sw.ElapsedMilliseconds >= budgetMs || improvedRound) break;

                // Phase A: lift protruding frontier parts; optionally also lift small non-host blockers near frontier.
                var frontierSet = new HashSet<int>();
                for (int i = 0; i < n; i++)
                {
                    double ext = compressX ? pBounds[i].MaxX : pBounds[i].MaxY;
                    if (ext > cut - 1.0 && !isHost[i])
                        frontierSet.Add(i);
                }
                if (frontierSet.Count == 0 || frontierSet.Count > Math.Min(9, Math.Max(4, n / 3)))
                    continue;

                var tinyBlockers = Enumerable.Range(0, n)
                    .Where(i => !frontierSet.Contains(i) && !isHost[i] &&
                                pBounds[i].Width * pBounds[i].Height <= 8_000 &&
                                (compressX ? pBounds[i].MaxX : pBounds[i].MaxY) >= cut - 500.0)
                    .OrderByDescending(i => compressX ? pBounds[i].MaxX : pBounds[i].MaxY)
                    .Take(Math.Max(0, Math.Min(4, Math.Min(12, Math.Max(5, n / 3)) - frontierSet.Count)))
                    .ToArray();

                var medBlockers = Enumerable.Range(0, n)
                    .Where(i => !frontierSet.Contains(i) && !isHost[i] &&
                                pBounds[i].Width * pBounds[i].Height <= 25_000 &&
                                (compressX ? pBounds[i].MaxX : pBounds[i].MaxY) >= cut - 500.0)
                    .OrderByDescending(i => compressX ? pBounds[i].MaxX : pBounds[i].MaxY)
                    .Take(Math.Max(0, Math.Min(4, Math.Min(12, Math.Max(5, n / 3)) - frontierSet.Count)))
                    .ToArray();

                var liftList = new List<HashSet<int>>(3);
                if (tinyBlockers.Length > 0)
                    liftList.Add(new HashSet<int>(frontierSet.Concat(tinyBlockers)));
                liftList.Add(frontierSet);
                if (medBlockers.Length > tinyBlockers.Length)
                    liftList.Add(new HashSet<int>(frontierSet.Concat(medBlockers)));
                var liftConfigs = liftList;

                foreach (var liftSet in liftConfigs)
                {
                    if (sw.ElapsedMilliseconds >= budgetMs || improvedRound) break;
                    var keptOrig = new List<NestingPlacement>(n - liftSet.Count);
                    var evacuated = new List<NestingPlacement>(liftSet.Count);
                    for (int i = 0; i < n; i++)
                    {
                        if (liftSet.Contains(i)) evacuated.Add(sheet.Placements[i]);
                        else keptOrig.Add(sheet.Placements[i]);
                    }

                    // Phase B variants: crossDir = +1 (SlideUp/Right), -1 (SlideDown/Left), 0 (NoSlide)
                    foreach (int crossDir in new[] { 1, -1, 0 })
                    {
                        if (sw.ElapsedMilliseconds >= budgetMs || improvedRound) break;

                        var keptList = new List<NestingPlacement>(keptOrig);
                        var keptBounds = new Bounds2D[keptList.Count];
                        for (int k = 0; k < keptList.Count; k++)
                            keptBounds[k] = PlacementGeometry.PlacedCutBounds(keptList[k]);

                        if (crossDir != 0)
                            SlideBarrierParts(keptList, keptBounds, compressX, crossDir, cut, sep, options);

                        var shrunkOptions = compressX
                            ? options with { SheetWidthMm = cut + options.MarginMm }
                            : options with { SheetHeightMm = cut + options.MarginMm };
                        var shrunkBox = MakeSheetBox(shrunkOptions);

                        var baseOccupied = new Paths64(keptList.Count);
                        for (int k = 0; k < keptList.Count; k++)
                        {
                            var inf = BuildInflatedPolygon(keptList[k], sep);
                            if (inf != null) baseOccupied.AddRange(inf);
                        }
                        Paths64 baseFree;
                        try { baseFree = Clipper.Difference(shrunkBox, baseOccupied, FillRule.NonZero); }
                        catch { continue; }
                        if (baseFree.Count == 0) continue;

                        var orders = new[]
                        {
                            evacuated.OrderByDescending(e =>
                            {
                                var eb = PlacementGeometry.PlacedCutBounds(e);
                                return eb.Width * eb.Height;
                            }).ToArray(),
                            evacuated.OrderByDescending(e =>
                            {
                                var eb = PlacementGeometry.PlacedCutBounds(e);
                                return Math.Max(eb.Width, eb.Height);
                            }).ToArray()
                        };

                        foreach (var orderedEv in orders)
                        {
                            if (sw.ElapsedMilliseconds >= budgetMs || improvedRound) break;
                            if (!TryReinsertEvacuatedParts(
                                orderedEv, keptList, keptBounds, baseFree,
                                compressX, crossDir, sep, shrunkOptions,
                                sw, budgetMs, cancellationToken, out var completePlacements))
                                continue;

                            // Phase D: validate against full original sheet options & check real remnant improvement
                            double newExtent = 0;
                            foreach (var pl in completePlacements)
                            {
                                var pb = PlacementGeometry.PlacedCutBounds(pl);
                                double ex = compressX ? pb.MaxX : pb.MaxY;
                                if (ex > newExtent) newExtent = ex;
                            }
                            if (newExtent >= curExtent - 5.0) continue;

                            var trialSheet = new NestingSheet
                            {
                                Index = 0,
                                ThicknessMm = sheet.ThicknessMm,
                                Material = sheet.Material,
                                Options = sheet.Options
                            };
                            foreach (var pl in completePlacements)
                                trialSheet.Placements.Add(pl with { SheetIndex = 0 });
                            trialSheet.Graphics.AddRange(sheet.Graphics);
                            var singleTrial = new NestingResult { Options = options };
                            singleTrial.Sheets.Add(trialSheet);

                            double newStrip = SheetCleanEdgeStripArea(trialSheet, options);
                            double newLocalObjective = NestingQuality.Measure(singleTrial).Objective;
                            if ((newStrip > baseCleanStrip + 10_000 || newLocalObjective + 1e-6 < baseLocalObjective) &&
                                LayoutSafety.Validate(singleTrial, 0, out _))
                            {
                                sheet.Placements.Clear();
                                foreach (var pl in completePlacements)
                                    sheet.Placements.Add(pl with { SheetIndex = sheetIdx });
                                acceptedRounds++;
                                improvedRound = true;
                                break;
                            }
                        }
                    }
                }
            }

            if (!improvedRound) break;
        }
        return acceptedRounds;
    }

    private static void SlideBarrierParts(
        List<NestingPlacement> kept,
        Bounds2D[] keptBounds,
        bool compressX,
        int crossDir,
        double cutExtent,
        double sep,
        NestingOptions options)
    {
        int kCount = kept.Count;
        var activeZone = Enumerable.Range(0, kCount)
            .Where(i => (compressX ? keptBounds[i].MaxX : keptBounds[i].MaxY) >= cutExtent - 700.0)
            .ToArray();
        var indices = activeZone.OrderByDescending(i =>
        {
            double cMin = compressX ? keptBounds[i].MinY : keptBounds[i].MinX;
            double cMax = compressX ? keptBounds[i].MaxY : keptBounds[i].MaxX;
            return crossDir > 0 ? cMax : -cMin;
        }).ToArray();

        double crossMaxBound = (compressX ? options.SheetHeightMm : options.SheetWidthMm) - options.MarginMm;
        void SlidePass(int[] sweepOrder, int dx, int dy)
        {
            foreach (int i in sweepOrder)
            {
                var cur = kept[i];
                var b = keptBounds[i];
                double maxDist = dx != 0
                    ? (dx < 0 ? b.MinX - options.MarginMm : (options.SheetWidthMm - options.MarginMm) - b.MaxX)
                    : (dy > 0 ? crossMaxBound - b.MaxY : b.MinY - options.MarginMm);
                if (maxDist <= 1.0) continue;
                double d = BinarySlideMax(cur, dx, dy, maxDist, b.Width, b.Height, kept, keptBounds, i, sep, options);
                if (d > 0.5)
                {
                    kept[i] = cur with { OriginX = cur.OriginX + dx * d, OriginY = cur.OriginY + dy * d };
                    keptBounds[i] = PlacementGeometry.PlacedCutBounds(kept[i]);
                }
            }
        }

        // Sweep perpendicular to frontier first (opens pockets under/behind tall barrier columns),
        // then slide barrier parts toward Margin along the frontier axis, then a quick settle pass.
        if (compressX) SlidePass(indices, 0, crossDir);
        else SlidePass(indices, crossDir, 0);

        var mainOrder = Enumerable.Range(0, kCount)
            .Where(i => (compressX ? keptBounds[i].MaxX : keptBounds[i].MaxY) >= cutExtent - 650.0)
            .OrderBy(i => compressX ? keptBounds[i].MinX : keptBounds[i].MinY)
            .ToArray();
        if (compressX) SlidePass(mainOrder, -1, 0);
        else SlidePass(mainOrder, 0, -1);

        if (compressX) SlidePass(indices, 0, crossDir);
        else SlidePass(indices, crossDir, 0);
    }

    private static bool TryReinsertEvacuatedParts(
        NestingPlacement[] evacuated,
        List<NestingPlacement> keptList,
        Bounds2D[] keptBounds,
        Paths64 baseFree,
        bool compressX,
        int crossDir,
        double sep,
        NestingOptions shrunkOptions,
        System.Diagnostics.Stopwatch sw,
        long budgetMs,
        CancellationToken cancellationToken,
        out List<NestingPlacement> finalPlacements,
        Bounds2D? forbiddenBox = null)
    {
        var curList = new List<NestingPlacement>(keptList);
        var curBoundsList = new List<Bounds2D>(keptBounds);
        var freePolys = baseFree;
        var orthoAngles = new[] { 0.0, 90.0, 180.0, 270.0 };

        foreach (var ev in evacuated)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sw.ElapsedMilliseconds >= budgetMs)
            {
                finalPlacements = curList;
                return false;
            }

            List<FreeRegion> regions;
            try { regions = BuildFreeRegions(freePolys); }
            catch { finalPlacements = curList; return false; }
            if (regions.Count == 0) { finalPlacements = curList; return false; }

            var orderedRegions = regions
                .OrderBy(r => compressX ? r.MinX : r.MinY)
                .ThenBy(r => r.NetAreaMm2)
                .ToArray();
            var boundsArr = curBoundsList.ToArray();

            bool nearRect = false;
            try
            {
                var ev0 = NestingPolygonGeometry.Build(ev.Part, 0, false);
                nearRect = ev0.MaterialAreaMm2 >= ev0.Bounds.Width * ev0.Bounds.Height * 0.96;
            }
            catch { }

            var mirrorModes = nearRect
                ? new[] { ev.Mirrored }
                : (ev.Part.AllowAutoMirror ? new[] { false, true } : new[] { ev.Mirrored });
            var baseAngles = nearRect ? new[] { 0.0, 90.0 } : orthoAngles;
            var angles = baseAngles.Any(a => Math.Abs(a - ev.RotationDegrees) < 1e-6)
                ? baseAngles
                : baseAngles.Append(ev.RotationDegrees).ToArray();

            NestingPlacement? bestCand = null;
            double bestW = 0, bestH = 0;
            double bestScore = double.PositiveInfinity;

            foreach (double ang in angles)
            foreach (bool mir in mirrorModes)
            {
                if (sw.ElapsedMilliseconds >= budgetMs) break;
                NestingShape sh;
                try { sh = NestingPolygonGeometry.Build(ev.Part, ang, mir); }
                catch { continue; }
                double w = sh.Bounds.Width, h = sh.Bounds.Height;
                if (w > shrunkOptions.SheetWidthMm - 2 * shrunkOptions.MarginMm + 1e-6 ||
                    h > shrunkOptions.SheetHeightMm - 2 * shrunkOptions.MarginMm + 1e-6)
                    continue;

                foreach (var reg in orderedRegions)
                {
                    if (sw.ElapsedMilliseconds >= budgetMs) break;
                    if (reg.WidthMm < w - 0.5 || reg.HeightMm < h - 0.5) continue;

                    var positions = BuildRegionCandidatePositions(reg, w, h, boundsArr, -1, sep, shrunkOptions);
                    var scoredPositions = positions
                        .Select(p =>
                        {
                            double extent = compressX ? (p.X + w) : (p.Y + h);
                            double crossTie = compressX
                                ? (crossDir >= 0 ? p.Y : -p.Y)
                                : (crossDir >= 0 ? p.X : -p.X);
                            double score = extent * 1000.0 + crossTie * 0.01;
                            return (p.X, p.Y, Score: score);
                        })
                        .OrderBy(p => p.Score);

                    foreach (var (tx, ty, score) in scoredPositions)
                    {
                        if (score >= bestScore) break;
                        if (forbiddenBox is { } fb &&
                            !(tx + w <= fb.MinX + 1.0 || tx >= fb.MaxX - 1.0 ||
                              ty + h <= fb.MinY + 1.0 || ty >= fb.MaxY - 1.0))
                            continue;

                        var cand = ev with { OriginX = tx, OriginY = ty, RotationDegrees = ang, Mirrored = mir };
                        if (!FastLocalValid(cand, tx, ty, w, h, curList, boundsArr, -1, sep, shrunkOptions))
                            continue;

                        bestCand = cand;
                        bestW = w;
                        bestH = h;
                        bestScore = score;
                        break;
                    }
                }
            }

            if (bestCand == null)
            {
                finalPlacements = curList;
                return false;
            }

            // Hug toward Margin on main axis and pocket wall on cross axis within shrunkOptions
            var tightened = bestCand;
            var tBounds = boundsArr;
            double dMain = compressX
                ? BinarySlideMax(tightened, -1, 0, Math.Max(0, tightened.OriginX - shrunkOptions.MarginMm), bestW, bestH, curList, tBounds, -1, sep, shrunkOptions)
                : BinarySlideMax(tightened, 0, -1, Math.Max(0, tightened.OriginY - shrunkOptions.MarginMm), bestW, bestH, curList, tBounds, -1, sep, shrunkOptions);
            if (dMain > 0.5)
                tightened = compressX
                    ? tightened with { OriginX = tightened.OriginX - dMain }
                    : tightened with { OriginY = tightened.OriginY - dMain };

            if (crossDir != 0)
            {
                int settleCross = crossDir > 0 ? -1 : 1;
                double maxSettle = compressX
                    ? (settleCross < 0 ? tightened.OriginY - shrunkOptions.MarginMm : (shrunkOptions.SheetHeightMm - shrunkOptions.MarginMm) - (tightened.OriginY + bestH))
                    : (settleCross < 0 ? tightened.OriginX - shrunkOptions.MarginMm : (shrunkOptions.SheetWidthMm - shrunkOptions.MarginMm) - (tightened.OriginX + bestW));
                if (maxSettle > 0.5)
                {
                    double dc = BinarySlideMax(tightened, compressX ? 0 : settleCross, compressX ? settleCross : 0, maxSettle, bestW, bestH, curList, tBounds, -1, sep, shrunkOptions);
                    if (dc > 0.5)
                        tightened = compressX
                            ? tightened with { OriginY = tightened.OriginY + settleCross * dc }
                            : tightened with { OriginX = tightened.OriginX + settleCross * dc };
                }
            }

            if (forbiddenBox is { } fb2)
            {
                var tb = PlacementGeometry.PlacedCutBounds(tightened);
                if (!(tb.MaxX <= fb2.MinX + 1.0 || tb.MinX >= fb2.MaxX - 1.0 ||
                      tb.MaxY <= fb2.MinY + 1.0 || tb.MinY >= fb2.MaxY - 1.0))
                    tightened = bestCand;
            }

            curList.Add(tightened);
            curBoundsList.Add(PlacementGeometry.PlacedCutBounds(tightened));
            var evInf = BuildInflatedPolygon(tightened, sep);
            if (evInf != null)
            {
                try { freePolys = Clipper.Difference(freePolys, evInf, FillRule.NonZero); }
                catch { finalPlacements = curList; return false; }
            }
        }

        finalPlacements = curList;
        return true;
    }

    /// <summary>
    /// Batch-evacuates clusters of small parts trapped inside structural/composite windows
    /// into other existing voids within the occupied sheet envelope so the cleared window
    /// becomes a clean business offcut without expanding MaxX/MaxY.
    /// </summary>
    private static int EvacuateSpoiledWindows(
        NestingResult working,
        Action<string>? report,
        CancellationToken cancellationToken,
        long sheetBudgetMs,
        double minRemDim = 100.0)
    {
        var options = working.Options;
        double sep = options.GapMm + GuardMm;
        double minWindowSide = Math.Max(100.0, minRemDim);
        int rescuedCount = 0;

        for (int si = 0; si < working.Sheets.Count; si++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sheet = working.Sheets[si];
            if (sheet.Placements.Count is < 4 or > 120) continue;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var bounds = new Bounds2D[sheet.Placements.Count];
            double maxX = options.MarginMm, maxY = options.MarginMm;
            for (int i = 0; i < sheet.Placements.Count; i++)
            {
                bounds[i] = PlacementGeometry.PlacedCutBounds(sheet.Placements[i]);
                if (bounds[i].MaxX > maxX) maxX = bounds[i].MaxX;
                if (bounds[i].MaxY > maxY) maxY = bounds[i].MaxY;
            }
            if (maxX <= options.MarginMm + 20 || maxY <= options.MarginMm + 20) continue;

            double baseUtil = EvaluateRemnantUtility(sheet, options);
            double baseCleanStrip = SheetCleanEdgeStripArea(sheet, options);
            // Unlock unusable < 100 mm dead margin strips so window occupants can evacuate to the sheet edge
            // without eating into any >= 100 mm reusable edge remnant.
            double deadRight = options.SheetWidthMm - options.MarginMm - maxX;
            double deadTop = options.SheetHeightMm - options.MarginMm - maxY;
            double occW = deadRight < 100.0
                ? options.SheetWidthMm
                : Math.Min(options.SheetWidthMm, maxX + options.MarginMm + 0.5);
            double occH = deadTop < 100.0
                ? options.SheetHeightMm
                : Math.Min(options.SheetHeightMm, maxY + options.MarginMm + 0.5);
            var shrunkOpts = options with { SheetWidthMm = occW, SheetHeightMm = occH };
            var occBox = MakeSheetBox(shrunkOpts);

            for (int pass = 0; pass < 2; pass++)
            {
                if (sw.ElapsedMilliseconds >= sheetBudgetMs) break;
                cancellationToken.ThrowIfCancellationRequested();

                var largeOcc = new Paths64();
                for (int i = 0; i < sheet.Placements.Count; i++)
                {
                    if (bounds[i].Width * bounds[i].Height <= 28_000) continue;
                    var inf = BuildInflatedPolygon(sheet.Placements[i], sep);
                    if (inf != null) largeOcc.AddRange(inf);
                }

                Paths64 structFree;
                try { structFree = Clipper.Difference(occBox, largeOcc, FillRule.NonZero); }
                catch { break; }

                var candidates = new List<(Path64 Poly, Bounds2D Box, double Area, List<int> Occupants)>();
                foreach (var poly in structFree)
                {
                    double area = Math.Abs(Clipper.Area(poly)) / Scale / Scale;
                    if (area < minWindowSide * minWindowSide) continue;
                    var rb = Clipper.GetBounds(poly);
                    var pBox = new Bounds2D(rb.left / Scale, rb.top / Scale, rb.right / Scale, rb.bottom / Scale);
                    if (pBox.Width < minWindowSide || pBox.Height < minWindowSide) continue;
                    var freeReg = new FreeRegion(poly, rb, new List<(Path64, Rect64)>(), area);
                    var (rectW, rectH, rectArea) = EstimateRegionLargestRectDims(in freeReg);
                    if (rectW < minWindowSide - 1.0 || rectH < minWindowSide - 1.0 || rectArea < minWindowSide * minWindowSide * 0.95)
                        continue;

                    var occupants = new List<int>();
                    double sumOccArea = 0;
                    for (int i = 0; i < sheet.Placements.Count; i++)
                    {
                        double bArea = bounds[i].Width * bounds[i].Height;
                        if (bArea > 28_000) continue;
                        var pt = new Point64(
                            (long)Math.Round((bounds[i].MinX + bounds[i].MaxX) * 0.5 * Scale),
                            (long)Math.Round((bounds[i].MinY + bounds[i].MaxY) * 0.5 * Scale));
                        if (Clipper.PointInPolygon(pt, poly) != PointInPolygonResult.IsOutside)
                        {
                            occupants.Add(i);
                            sumOccArea += bArea;
                        }
                    }
                    if (occupants.Count is >= 1 and <= 12 && sumOccArea < area * 0.62)
                        candidates.Add((poly, pBox, rectArea, occupants));
                }

                bool improvedPass = false;
                foreach (var (poly, polyBox, _, occupants) in candidates.OrderByDescending(c => c.Area).Take(5))
                {
                    if (sw.ElapsedMilliseconds >= sheetBudgetMs) break;

                    var liftSet = new HashSet<int>(occupants);
                    var kept = new List<NestingPlacement>(sheet.Placements.Count - liftSet.Count);
                    var evList = new List<NestingPlacement>(occupants.Count);
                    for (int i = 0; i < sheet.Placements.Count; i++)
                    {
                        if (liftSet.Contains(i)) evList.Add(sheet.Placements[i]);
                        else kept.Add(sheet.Placements[i]);
                    }
                    var ev = evList.OrderByDescending(p =>
                    {
                        var b = PlacementGeometry.PlacedCutBounds(p);
                        return b.Width * b.Height;
                    }).ToArray();

                    var keptBounds = new Bounds2D[kept.Count];
                    var blocked = new Paths64(kept.Count * 2 + 2);
                    for (int k = 0; k < kept.Count; k++)
                    {
                        keptBounds[k] = PlacementGeometry.PlacedCutBounds(kept[k]);
                        var inf = BuildInflatedPolygon(kept[k], sep);
                        if (inf != null) blocked.AddRange(inf);
                    }
                    var mask = Clipper.InflatePaths(new Paths64 { poly }, 2.0 * Scale, JoinType.Miter, EndType.Polygon);
                    blocked.AddRange(mask.Count > 0 ? mask : new Paths64 { poly });

                    Paths64 availFree;
                    try { availFree = Clipper.Difference(occBox, blocked, FillRule.NonZero); }
                    catch { continue; }
                    if (availFree.Count == 0) continue;

                    if (!TryReinsertEvacuatedParts(
                        ev, kept, keptBounds, availFree,
                        compressX: true, crossDir: 0, sep, shrunkOpts,
                        sw, sheetBudgetMs, cancellationToken,
                        out var placed, forbiddenBox: polyBox))
                        continue;

                    var trial = CloneResult(working);
                    trial.Sheets[si].Placements.Clear();
                    trial.Sheets[si].Placements.AddRange(placed);

                    double newCleanStrip = SheetCleanEdgeStripArea(trial.Sheets[si], options);
                    double newUtil = EvaluateRemnantUtility(trial.Sheets[si], options);
                    if (newCleanStrip >= baseCleanStrip - 1e-3 &&
                        newUtil > baseUtil + 6_000 &&
                        LayoutSafety.Validate(trial, si, out _))
                    {
                        sheet.Placements.Clear();
                        sheet.Placements.AddRange(placed);
                        baseUtil = newUtil;
                        baseCleanStrip = newCleanStrip;
                        bounds = new Bounds2D[sheet.Placements.Count];
                        for (int i = 0; i < sheet.Placements.Count; i++)
                            bounds[i] = PlacementGeometry.PlacedCutBounds(sheet.Placements[i]);
                        rescuedCount++;
                        improvedPass = true;
                        break;
                    }
                }
                if (!improvedPass) break;
            }
        }

        if (rescuedCount > 0)
            report?.Invoke(CoreLoc.T($"Освобождено деловых окон: {rescuedCount}", $"Evacuated business offcut window(s): {rescuedCount}"));
        return rescuedCount;
    }

    private static NestingResult CloneResult(NestingResult src)
    {
        var copy = new NestingResult { Options = src.Options };
        foreach (var sh in src.Sheets)
        {
            var ns = new NestingSheet { Index = sh.Index };
            ns.Placements.AddRange(sh.Placements);
            copy.Sheets.Add(ns);
        }
        return copy;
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

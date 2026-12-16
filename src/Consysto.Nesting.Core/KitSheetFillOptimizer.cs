using System.Diagnostics;

namespace Consysto.Nesting.Core;

public sealed record KitSheetFillRequest(int TargetSheets, int? MaxKits = null);

public sealed record KitSheetFillProgress(
    int Phase,
    int TestedKits,
    int BestKits,
    int LowKits,
    int HighKits,
    int TargetSheets,
    double UtilizationPercent,
    string Message,
    NestingResult? PreviewLayout = null,
    IReadOnlyList<PartDefinition>? PreviewParts = null);

public sealed record KitSheetFillOutcome(
    bool Succeeded,
    int KitsPlaced,
    int TargetSheets,
    int? RequestedMaxKits,
    int TheoreticalUpperBoundKits,
    int MinSheetsForOneKit,
    IReadOnlyList<PartDefinition> ScaledParts,
    NestingResult? Layout,
    double MaterialAreaMm2,
    double UtilizationPercent,
    int TotalAttempts,
    string SummaryMessage,
    bool CappedByInstanceLimit = false);

/// <summary>
/// Packs the maximum number of complete part kits into a user-specified number of sheets.
/// Each part's current Quantity in <c>baseKitParts</c> defines 1 kit.
/// </summary>
public static class KitSheetFillOptimizer
{
    private const int MaxInstancesPerMaterialGroup = 1000;

    private sealed record MaterialGroup(
        string MaterialKey,
        double ThicknessMm,
        string DisplayMaterial,
        PartDefinition[] BaseParts,
        int BaseQty,
        double MaterialAreaMm2);

    private readonly record struct ProbeResult(
        bool Fits,
        NestingResult? Layout,
        PartDefinition[] ScaledParts,
        int ObservedSheets,
        int Attempts);

    public static KitSheetFillOutcome FillSheets(
        IEnumerable<PartDefinition> baseKitParts,
        NestingOptions options,
        KitSheetFillRequest request,
        IrregularNestingSettings? settings = null,
        Action<KitSheetFillProgress>? report = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(baseKitParts);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(request);
        settings ??= new();

        var baseList = baseKitParts as IReadOnlyList<PartDefinition> ?? baseKitParts.ToArray();
        ValidateInputs(baseList, options, request);

        var totalSw = Stopwatch.StartNew();
        double totalLimitSec = Math.Max(3.0, settings.TimeLimitSeconds);
        int targetSheets = request.TargetSheets;
        int? requestedMax = request.MaxKits is > 0 ? request.MaxKits.Value : null;

        var (groups, effectiveOptions, usableSheetArea) = AnalyzeGroups(baseList, options, settings);
        if (groups.Length > targetSheets)
        {
            string msg = CoreLoc.T(
                $"Для {groups.Length} разных групп материала/толщины требуется минимум {groups.Length} лист(ов), а задано {targetSheets}.",
                $"At least {groups.Length} sheet(s) are required for {groups.Length} material/thickness groups, but {targetSheets} sheet(s) were specified.");
            return new KitSheetFillOutcome(false, 0, targetSheets, requestedMax, 0, groups.Length,
                Array.Empty<PartDefinition>(), null, 0, 0, 0, msg);
        }

        int maxGroupBaseQty = groups.Max(g => g.BaseQty);
        if (maxGroupBaseQty > MaxInstancesPerMaterialGroup)
        {
            string msg = CoreLoc.T(
                $"В одном комплекте {maxGroupBaseQty} деталей одной группы материала/толщины — это превышает лимит оптимизатора ({MaxInstancesPerMaterialGroup}).",
                $"A single kit has {maxGroupBaseQty} parts in one material/thickness group, exceeding the optimizer limit ({MaxInstancesPerMaterialGroup}).");
            return new KitSheetFillOutcome(false, 0, targetSheets, requestedMax, 0, targetSheets + 1,
                Array.Empty<PartDefinition>(), null, 0, 0, 0, msg, CappedByInstanceLimit: true);
        }

        int areaUpper = ComputeAreaUpperBound(groups, targetSheets, usableSheetArea);
        int instanceUpper = Math.Max(1, MaxInstancesPerMaterialGroup / maxGroupBaseQty);
        bool cappedByInstanceLimit = areaUpper > instanceUpper;
        int kUpper = Math.Min(areaUpper, instanceUpper);
        if (requestedMax.HasValue)
            kUpper = Math.Min(kUpper, requestedMax.Value);

        if (kUpper < 1)
        {
            int minSheets = Math.Max(targetSheets + 1,
                groups.Sum(g => Math.Max(1, (int)Math.Ceiling(g.MaterialAreaMm2 / usableSheetArea))));
            string msg = CoreLoc.T(
                $"Даже 1 комплект не помещается на {targetSheets} лист(ов) по площади: требуется минимум {minSheets} лист(ов).",
                $"Even 1 kit does not fit on {targetSheets} sheet(s) by area: at least {minSheets} sheet(s) are required.");
            return new KitSheetFillOutcome(false, 0, targetSheets, requestedMax, areaUpper, minSheets,
                Array.Empty<PartDefinition>(), null, 0, 0, 0, msg, cappedByInstanceLimit);
        }

        int totalAttempts = 0;

        ProbeResult TryPack(int k, bool fastOnly, double probeBudgetSec, bool thoroughAllowFull)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var scaled = BuildScaledParts(baseList, k);
            int expectedTotal = scaled.Sum(p => p.Quantity);
            int attempts = 0;
            int minObserved = int.MaxValue;

            // Tier 1: ShelfNesting (only when no right reserve strip)
            if (settings.ReserveRightMm <= 0)
            {
                try
                {
                    attempts++;
                    var shelf = ShelfNesting.PlaceByMaterialAndThickness(scaled, options);
                    if (shelf.TotalCount == expectedTotal && LayoutSafety.ValidateAll(shelf, out _))
                    {
                        minObserved = Math.Min(minObserved, shelf.Sheets.Count);
                        if (shelf.Sheets.Count <= targetSheets)
                            return new ProbeResult(true, shelf, scaled, shelf.Sheets.Count, attempts);
                    }
                }
                catch { /* Larger or rotated parts may still fit via FastRectanglePacker/NFP. */ }
            }

            // Tier 2: FastRectanglePacker per group
            try
            {
                attempts++;
                var rectLayout = PackGrouped(scaled, options, effectiveOptions, settings.ReserveRightMm,
                    (grpParts, opts, _) => FastRectanglePacker.Pack(grpParts, opts, 24, cancellationToken),
                    totalBudgetSec: 0, cancellationToken);
                if (rectLayout != null && rectLayout.TotalCount == expectedTotal && LayoutSafety.ValidateAll(rectLayout, out _))
                {
                    minObserved = Math.Min(minObserved, rectLayout.Sheets.Count);
                    if (rectLayout.Sheets.Count <= targetSheets)
                        return new ProbeResult(true, rectLayout, scaled, rectLayout.Sheets.Count, attempts);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { }

            // Tier 3: RasterBitmaskPacker.PackPortfolio per group
            double remBeforeTier3 = totalLimitSec - totalSw.Elapsed.TotalSeconds;
            if (remBeforeTier3 > 0.35)
            {
                try
                {
                    double tier3Budget = Math.Clamp(Math.Min(probeBudgetSec, remBeforeTier3), 0.35, fastOnly ? 3.5 : 8.0);
                    int coarseTrials = fastOnly ? 10 : 18;
                    int fineTrials = fastOnly ? 4 : 8;
                    int rasterTrials = 0;
                    var rasterLayout = PackGrouped(scaled, options, effectiveOptions, settings.ReserveRightMm,
                        (grpParts, opts, grpSec) =>
                        {
                            var (lay, ran) = RasterBitmaskPacker.PackPortfolio(
                                grpParts, opts, settings.RotationStepDegrees,
                                TimeSpan.FromSeconds(Math.Max(0.25, grpSec)),
                                cancellationToken, coarseTrials, fineTrials);
                            Interlocked.Add(ref rasterTrials, ran);
                            return lay;
                        },
                        totalBudgetSec: tier3Budget, cancellationToken);
                    attempts += Math.Max(1, rasterTrials);
                    if (rasterLayout != null && rasterLayout.TotalCount == expectedTotal && LayoutSafety.ValidateAll(rasterLayout, out _))
                    {
                        minObserved = Math.Min(minObserved, rasterLayout.Sheets.Count);
                        if (rasterLayout.Sheets.Count <= targetSheets)
                            return new ProbeResult(true, rasterLayout, scaled, rasterLayout.Sheets.Count, attempts);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch { }
            }

            // Tier 4: Full IrregularNestingOptimizer (thorough mode only)
            if (!fastOnly && thoroughAllowFull)
            {
                double remBeforeTier4 = totalLimitSec - totalSw.Elapsed.TotalSeconds;
                if (remBeforeTier4 >= 1.5)
                {
                    int sec = Math.Max(2, (int)Math.Floor(Math.Min(probeBudgetSec, remBeforeTier4)));
                    var probeSettings = settings with { TimeLimitSeconds = sec };
                    var fullOutcome = IrregularNestingOptimizer.OptimizeByMaterialAndThickness(
                        scaled, options, probeSettings, report: null, cancellationToken: cancellationToken);
                    attempts += fullOutcome.Attempts;
                    if (fullOutcome.Layout.TotalCount == expectedTotal && LayoutSafety.ValidateAll(fullOutcome.Layout, out _))
                    {
                        minObserved = Math.Min(minObserved, fullOutcome.Layout.Sheets.Count);
                        if (fullOutcome.Layout.Sheets.Count <= targetSheets)
                            return new ProbeResult(true, fullOutcome.Layout, scaled, fullOutcome.Layout.Sheets.Count, attempts);
                    }
                }
            }

            return new ProbeResult(false, null, scaled, minObserved, attempts);
        }

        // Phase 1: Verify at least 1 kit fits within targetSheets
        report?.Invoke(new KitSheetFillProgress(1, 1, 0, 1, kUpper, targetSheets, 0,
            CoreLoc.T($"Проверка 1 комплекта на {targetSheets} лист(ов)...", $"Checking 1 kit on {targetSheets} sheet(s)...")));

        var probe1 = TryPack(1, fastOnly: true, probeBudgetSec: Math.Min(3.0, totalLimitSec * 0.25), thoroughAllowFull: false);
        totalAttempts += probe1.Attempts;

        if (!probe1.Fits)
        {
            double rem1 = totalLimitSec - totalSw.Elapsed.TotalSeconds;
            if (rem1 >= 2.0)
            {
                probe1 = TryPack(1, fastOnly: false, probeBudgetSec: Math.Min(6.0, rem1 * 0.8), thoroughAllowFull: true);
                totalAttempts += probe1.Attempts;
            }
        }

        if (!probe1.Fits || probe1.Layout == null)
        {
            int minSheets = probe1.ObservedSheets < int.MaxValue
                ? Math.Max(targetSheets + 1, probe1.ObservedSheets)
                : Math.Max(targetSheets + 1, groups.Sum(g => Math.Max(1, (int)Math.Ceiling(g.MaterialAreaMm2 / usableSheetArea))));
            string failMsg = CoreLoc.T(
                $"1 комплект не помещается на {targetSheets} лист(ов): требуется минимум {minSheets} лист(ов).",
                $"1 kit does not fit on {targetSheets} sheet(s): at least {minSheets} sheet(s) are required.");
            return new KitSheetFillOutcome(false, 0, targetSheets, requestedMax, kUpper, minSheets,
                Array.Empty<PartDefinition>(), null, 0, 0, totalAttempts, failMsg, cappedByInstanceLimit);
        }

        int bestK = 1;
        NestingResult bestLayout = probe1.Layout;
        PartDefinition[] bestParts = probe1.ScaledParts;
        bool bestAlreadyPolished = false;
        double oneKitArea = groups.Sum(g => g.MaterialAreaMm2);

        double CalcUtil(int k, NestingResult layout)
        {
            int usedSheets = Math.Max(1, layout.Sheets.Count);
            double denom = usedSheets * options.SheetWidthMm * options.SheetHeightMm;
            return denom > 0 ? Math.Round(oneKitArea * k / denom * 100.0, 2) : 0;
        }

        report?.Invoke(new KitSheetFillProgress(1, 1, bestK, bestK, kUpper, targetSheets, CalcUtil(bestK, bestLayout),
            CoreLoc.T($"1 комплект поместился (использование {CalcUtil(bestK, bestLayout):0.##}%). Поиск максимума...",
                $"1 kit fits ({CalcUtil(bestK, bestLayout):0.##}% utilization). Searching maximum..."),
            bestLayout, bestParts));

        // Fast-path when user capped MaxKits: test kUpper directly first
        if (requestedMax.HasValue && kUpper > 1 && totalSw.Elapsed.TotalSeconds < totalLimitSec * 0.6)
        {
            report?.Invoke(new KitSheetFillProgress(2, kUpper, bestK, bestK, kUpper, targetSheets, CalcUtil(bestK, bestLayout),
                CoreLoc.T($"Проверка запрошенных {kUpper} компл. на {targetSheets} лист(ов)...",
                    $"Checking requested {kUpper} kit(s) on {targetSheets} sheet(s)...")));

            var capProbe = TryPack(kUpper, fastOnly: true, probeBudgetSec: Math.Min(3.5, Math.Max(1.0, (totalLimitSec - totalSw.Elapsed.TotalSeconds) * 0.35)), thoroughAllowFull: false);
            totalAttempts += capProbe.Attempts;
            if (capProbe.Fits && capProbe.Layout != null)
            {
                bestK = kUpper;
                bestLayout = capProbe.Layout;
                bestParts = capProbe.ScaledParts;
                report?.Invoke(new KitSheetFillProgress(2, kUpper, bestK, bestK, kUpper, targetSheets, CalcUtil(bestK, bestLayout),
                    CoreLoc.T($"Поместились все {bestK} компл. ({CalcUtil(bestK, bestLayout):0.##}%).",
                        $"All {bestK} kit(s) fit ({CalcUtil(bestK, bestLayout):0.##}%)."),
                    bestLayout, bestParts));
            }
        }

        // Phase 2: Binary search on [bestK .. kUpper]
        int lo = bestK;
        int hi = kUpper;
        double phase2Deadline = Math.Min(totalLimitSec * 0.45, Math.Max(3.0, totalLimitSec - 3.0));
        while (lo < hi && totalSw.Elapsed.TotalSeconds < phase2Deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int mid = lo + (hi - lo + 1) / 2;
            double remPhase2 = Math.Max(0.4, phase2Deadline - totalSw.Elapsed.TotalSeconds);
            double perProbe = Math.Clamp(remPhase2 / Math.Max(1, (int)Math.Ceiling(Math.Log2(hi - lo + 2))), 0.6, 3.0);

            report?.Invoke(new KitSheetFillProgress(2, mid, bestK, lo, hi, targetSheets, CalcUtil(bestK, bestLayout),
                CoreLoc.T($"Бинарный поиск: проверка {mid} компл. (диапазон {lo}..{hi})...",
                    $"Binary search: testing {mid} kit(s) (range {lo}..{hi})...")));

            var p = TryPack(mid, fastOnly: true, probeBudgetSec: perProbe, thoroughAllowFull: false);
            totalAttempts += p.Attempts;
            if (p.Fits && p.Layout != null)
            {
                lo = mid;
                if (mid > bestK)
                {
                    bestK = mid;
                    bestLayout = p.Layout;
                    bestParts = p.ScaledParts;
                    report?.Invoke(new KitSheetFillProgress(2, mid, bestK, lo, hi, targetSheets, CalcUtil(bestK, bestLayout),
                        CoreLoc.T($"Поместилось {bestK} компл. (использование {CalcUtil(bestK, bestLayout):0.##}%).",
                            $"{bestK} kit(s) fit ({CalcUtil(bestK, bestLayout):0.##}% utilization)."),
                        bestLayout, bestParts));
                }
            }
            else
            {
                hi = mid - 1;
            }
        }

        // Phase 3: Thorough boundary push at bestK + 1 (up to 2 increments if time remains)
        int pushAttempts = 0;
        while (bestK < kUpper && pushAttempts < 2)
        {
            double rem = totalLimitSec - totalSw.Elapsed.TotalSeconds;
            if (rem < 2.5) break;
            pushAttempts++;
            int nextK = bestK + 1;
            double pushBudget = Math.Clamp(rem * 0.45, 2.0, 20.0);

            report?.Invoke(new KitSheetFillProgress(3, nextK, bestK, bestK, kUpper, targetSheets, CalcUtil(bestK, bestLayout),
                CoreLoc.T($"Дожим границы: попытка уложить {nextK} компл. на {targetSheets} лист(ов)...",
                    $"Boundary push: trying to fit {nextK} kit(s) onto {targetSheets} sheet(s)...")));

            var pushProbe = TryPack(nextK, fastOnly: false, probeBudgetSec: pushBudget, thoroughAllowFull: true);
            totalAttempts += pushProbe.Attempts;
            if (pushProbe.Fits && pushProbe.Layout != null)
            {
                bestK = nextK;
                bestLayout = pushProbe.Layout;
                bestParts = pushProbe.ScaledParts;
                bestAlreadyPolished = true;
                report?.Invoke(new KitSheetFillProgress(3, nextK, bestK, bestK, kUpper, targetSheets, CalcUtil(bestK, bestLayout),
                    CoreLoc.T($"Дожали до {bestK} компл. ({CalcUtil(bestK, bestLayout):0.##}%).",
                        $"Pushed to {bestK} kit(s) ({CalcUtil(bestK, bestLayout):0.##}%)."),
                    bestLayout, bestParts));
            }
            else
            {
                break;
            }
        }

        // Phase 4: Final polish for bestK to maximize utilization & clean edge remnant
        double remPolish = totalLimitSec - totalSw.Elapsed.TotalSeconds;
        if (remPolish >= 2.0 && (!bestAlreadyPolished || remPolish >= 4.0))
        {
            int polishSec = Math.Max(2, (int)Math.Floor(remPolish));
            report?.Invoke(new KitSheetFillProgress(4, bestK, bestK, bestK, bestK, targetSheets, CalcUtil(bestK, bestLayout),
                CoreLoc.T($"Финальная доводка {bestK} компл. для максимального остатка...",
                    $"Final polish for {bestK} kit(s) to maximize remnant...")));

            try
            {
                var polishSettings = settings with { TimeLimitSeconds = polishSec };
                var polished = IrregularNestingOptimizer.OptimizeByMaterialAndThickness(
                    bestParts, options, polishSettings,
                    p =>
                    {
                        if (p.PreviewLayout != null && p.PreviewLayout.Sheets.Count <= targetSheets &&
                            p.PreviewLayout.TotalCount == bestParts.Sum(x => x.Quantity) &&
                            LayoutSafety.ValidateAll(p.PreviewLayout, out _))
                        {
                            report?.Invoke(new KitSheetFillProgress(4, bestK, bestK, bestK, bestK, targetSheets,
                                p.UtilizationPercent, p.Message, p.PreviewLayout, bestParts));
                        }
                    },
                    cancellationToken, seedLayout: bestLayout);
                totalAttempts += polished.Attempts;
                if (polished.Layout.Sheets.Count <= targetSheets &&
                    polished.Layout.TotalCount == bestParts.Sum(x => x.Quantity) &&
                    LayoutSafety.ValidateAll(polished.Layout, out _))
                {
                    if (polished.Layout.Sheets.Count < bestLayout.Sheets.Count ||
                        NestingQuality.EffectiveScore(polished.Layout) < NestingQuality.EffectiveScore(bestLayout))
                    {
                        bestLayout = polished.Layout;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { /* Keep verified bestLayout. */ }
        }

        double matArea = Math.Round(oneKitArea * bestK, 2);
        double finalUtil = CalcUtil(bestK, bestLayout);
        string summary = BuildSummaryMessage(bestK, targetSheets, requestedMax, bestLayout.Sheets.Count, finalUtil,
            cappedByInstanceLimit && bestK == instanceUpper);

        return new KitSheetFillOutcome(
            true, bestK, targetSheets, requestedMax, kUpper, 1,
            bestParts, bestLayout, matArea, finalUtil, totalAttempts, summary,
            cappedByInstanceLimit && bestK == instanceUpper);
    }

    /// <summary>
    /// Fast rectangular kit fill (Shelf + FastRectanglePacker only, no NFP/raster).
    /// Runs in under a second for quick baseline comparison.
    /// </summary>
    public static KitSheetFillOutcome FillSheetsFast(
        IEnumerable<PartDefinition> baseKitParts,
        NestingOptions options,
        KitSheetFillRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(baseKitParts);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(request);

        var baseList = baseKitParts as IReadOnlyList<PartDefinition> ?? baseKitParts.ToArray();
        ValidateInputs(baseList, options, request);

        var settings = new IrregularNestingSettings();
        int targetSheets = request.TargetSheets;
        int? requestedMax = request.MaxKits is > 0 ? request.MaxKits.Value : null;

        var (groups, effectiveOptions, usableSheetArea) = AnalyzeGroups(baseList, options, settings);
        if (groups.Length > targetSheets)
        {
            string msg = CoreLoc.T(
                $"Для {groups.Length} групп материала/толщины требуется минимум {groups.Length} лист(ов), а задано {targetSheets}.",
                $"At least {groups.Length} sheet(s) are required for {groups.Length} material/thickness groups, but {targetSheets} sheet(s) were specified.");
            return new KitSheetFillOutcome(false, 0, targetSheets, requestedMax, 0, groups.Length,
                Array.Empty<PartDefinition>(), null, 0, 0, 0, msg);
        }

        int maxGroupBaseQty = groups.Max(g => g.BaseQty);
        if (maxGroupBaseQty > MaxInstancesPerMaterialGroup)
        {
            string msg = CoreLoc.T(
                $"В одном комплекте {maxGroupBaseQty} деталей одной группы — превышает лимит ({MaxInstancesPerMaterialGroup}).",
                $"A single kit has {maxGroupBaseQty} parts in one group, exceeding the limit ({MaxInstancesPerMaterialGroup}).");
            return new KitSheetFillOutcome(false, 0, targetSheets, requestedMax, 0, targetSheets + 1,
                Array.Empty<PartDefinition>(), null, 0, 0, 0, msg, CappedByInstanceLimit: true);
        }

        int areaUpper = ComputeAreaUpperBound(groups, targetSheets, usableSheetArea);
        int instanceUpper = Math.Max(1, MaxInstancesPerMaterialGroup / maxGroupBaseQty);
        bool cappedByInstanceLimit = areaUpper > instanceUpper;
        int kUpper = Math.Min(areaUpper, instanceUpper);
        if (requestedMax.HasValue)
            kUpper = Math.Min(kUpper, requestedMax.Value);

        if (kUpper < 1)
        {
            int minSheets = Math.Max(targetSheets + 1,
                groups.Sum(g => Math.Max(1, (int)Math.Ceiling(g.MaterialAreaMm2 / usableSheetArea))));
            string msg = CoreLoc.T(
                $"Даже 1 комплект не помещается на {targetSheets} лист(ов): требуется минимум {minSheets} лист(ов).",
                $"Even 1 kit does not fit on {targetSheets} sheet(s): at least {minSheets} sheet(s) are required.");
            return new KitSheetFillOutcome(false, 0, targetSheets, requestedMax, areaUpper, minSheets,
                Array.Empty<PartDefinition>(), null, 0, 0, 0, msg, cappedByInstanceLimit);
        }

        int totalAttempts = 0;

        ProbeResult TryPackFast(int k)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var scaled = BuildScaledParts(baseList, k);
            int expectedTotal = scaled.Sum(p => p.Quantity);
            int attempts = 0;
            int minObserved = int.MaxValue;

            try
            {
                attempts++;
                var shelf = ShelfNesting.PlaceByMaterialAndThickness(scaled, options);
                if (shelf.TotalCount == expectedTotal && LayoutSafety.ValidateAll(shelf, out _))
                {
                    minObserved = Math.Min(minObserved, shelf.Sheets.Count);
                    if (shelf.Sheets.Count <= targetSheets)
                        return new ProbeResult(true, shelf, scaled, shelf.Sheets.Count, attempts);
                }
            }
            catch { }

            try
            {
                attempts++;
                var rect = PackGrouped(scaled, options, effectiveOptions, 0,
                    (grpParts, opts, _) => FastRectanglePacker.Pack(grpParts, opts, 24, cancellationToken),
                    totalBudgetSec: 0, cancellationToken);
                if (rect != null && rect.TotalCount == expectedTotal && LayoutSafety.ValidateAll(rect, out _))
                {
                    minObserved = Math.Min(minObserved, rect.Sheets.Count);
                    if (rect.Sheets.Count <= targetSheets)
                        return new ProbeResult(true, rect, scaled, rect.Sheets.Count, attempts);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { }

            return new ProbeResult(false, null, scaled, minObserved, attempts);
        }

        var probe1 = TryPackFast(1);
        totalAttempts += probe1.Attempts;
        if (!probe1.Fits || probe1.Layout == null)
        {
            int minSheets = probe1.ObservedSheets < int.MaxValue
                ? Math.Max(targetSheets + 1, probe1.ObservedSheets)
                : Math.Max(targetSheets + 1, groups.Sum(g => Math.Max(1, (int)Math.Ceiling(g.MaterialAreaMm2 / usableSheetArea))));
            string failMsg = CoreLoc.T(
                $"В быстром режиме 1 комплект не помещается на {targetSheets} лист(ов): требуется минимум {minSheets} лист(ов).",
                $"In fast mode, 1 kit does not fit on {targetSheets} sheet(s): at least {minSheets} sheet(s) are required.");
            return new KitSheetFillOutcome(false, 0, targetSheets, requestedMax, kUpper, minSheets,
                Array.Empty<PartDefinition>(), null, 0, 0, totalAttempts, failMsg, cappedByInstanceLimit);
        }

        int bestK = 1;
        NestingResult bestLayout = probe1.Layout;
        PartDefinition[] bestParts = probe1.ScaledParts;

        int lo = 1;
        int hi = kUpper;
        while (lo < hi)
        {
            int mid = lo + (hi - lo + 1) / 2;
            var p = TryPackFast(mid);
            totalAttempts += p.Attempts;
            if (p.Fits && p.Layout != null)
            {
                lo = mid;
                if (mid > bestK)
                {
                    bestK = mid;
                    bestLayout = p.Layout;
                    bestParts = p.ScaledParts;
                }
            }
            else
            {
                hi = mid - 1;
            }
        }

        double oneKitArea = groups.Sum(g => g.MaterialAreaMm2);
        double matArea = Math.Round(oneKitArea * bestK, 2);
        double denom = Math.Max(1, bestLayout.Sheets.Count) * options.SheetWidthMm * options.SheetHeightMm;
        double finalUtil = denom > 0 ? Math.Round(matArea / denom * 100.0, 2) : 0;
        string summary = BuildSummaryMessage(bestK, targetSheets, requestedMax, bestLayout.Sheets.Count, finalUtil,
            cappedByInstanceLimit && bestK == instanceUpper);

        return new KitSheetFillOutcome(
            true, bestK, targetSheets, requestedMax, kUpper, 1,
            bestParts, bestLayout, matArea, finalUtil, totalAttempts, summary,
            cappedByInstanceLimit && bestK == instanceUpper);
    }

    private static void ValidateInputs(
        IReadOnlyList<PartDefinition> baseList,
        NestingOptions options,
        KitSheetFillRequest request)
    {
        if (baseList.Count == 0)
            throw new ArgumentException(CoreLoc.T("Список деталей пуст.", "Part list is empty."), nameof(baseList));
        if (request.TargetSheets < 1 || request.TargetSheets > 100)
            throw new ArgumentOutOfRangeException(nameof(request), CoreLoc.T("Количество листов должно быть от 1 до 100.", "Target sheets must be between 1 and 100."));
        if (request.MaxKits is < 0)
            throw new ArgumentOutOfRangeException(nameof(request), CoreLoc.T("Количество комплектов не может быть отрицательным.", "Max kits cannot be negative."));
        if (!(options.SheetWidthMm > 0 && options.SheetHeightMm > 0 && options.MarginMm >= 0 && options.GapMm >= 0 &&
              double.IsFinite(options.SheetWidthMm) && double.IsFinite(options.SheetHeightMm) &&
              double.IsFinite(options.GapMm) && double.IsFinite(options.MarginMm)))
            throw new ArgumentException(CoreLoc.T("Неверные параметры листа.", "Invalid sheet parameters."), nameof(options));
        if (2 * options.MarginMm >= options.SheetWidthMm || 2 * options.MarginMm >= options.SheetHeightMm)
            throw new ArgumentException(CoreLoc.T("Отступы больше полезной площади листа.", "Margins exceed usable sheet area."), nameof(options));
        foreach (var p in baseList)
        {
            if (p.Quantity < 1)
                throw new ArgumentException(CoreLoc.T($"Некорректное количество для «{p.Name}».", $"Invalid quantity for \"{p.Name}\"."));
        }
    }

    private static (MaterialGroup[] Groups, NestingOptions EffectiveOptions, double UsableSheetArea) AnalyzeGroups(
        IReadOnlyList<PartDefinition> baseList,
        NestingOptions options,
        IrregularNestingSettings settings)
    {
        var effectiveOptions = (settings.ReserveRightMm > 0 &&
            settings.ReserveRightMm <= options.SheetWidthMm - 2 * options.MarginMm - 100)
            ? options with { SheetWidthMm = options.SheetWidthMm - settings.ReserveRightMm }
            : options;

        double usableW = Math.Max(1.0, effectiveOptions.SheetWidthMm - 2 * effectiveOptions.MarginMm);
        double usableH = Math.Max(1.0, effectiveOptions.SheetHeightMm - 2 * effectiveOptions.MarginMm);
        double usableSheetArea = usableW * usableH;

        var groups = baseList
            .GroupBy(p => (Mat: p.Material.Trim().ToUpperInvariant(), Thk: Math.Round(p.ThicknessMm, 3)))
            .OrderBy(g => g.Key.Thk)
            .ThenBy(g => g.Key.Mat)
            .Select(g =>
            {
                var arr = g.ToArray();
                double matArea = arr.Sum(p => NestingPolygonGeometry.Build(p, 0, false).MaterialAreaMm2 * p.Quantity);
                int baseQty = arr.Sum(p => p.Quantity);
                return new MaterialGroup(g.Key.Mat, g.Key.Thk, arr[0].Material, arr, baseQty, matArea);
            })
            .ToArray();

        return (groups, effectiveOptions, usableSheetArea);
    }

    private static int ComputeAreaUpperBound(MaterialGroup[] groups, int targetSheets, double usableSheetArea)
    {
        int k = 0;
        while (k < 10000)
        {
            int next = k + 1;
            int neededSheets = 0;
            foreach (var g in groups)
                neededSheets += Math.Max(1, (int)Math.Ceiling(next * g.MaterialAreaMm2 / usableSheetArea));
            if (neededSheets > targetSheets)
                break;
            k = next;
        }
        return k;
    }

    private static PartDefinition[] BuildScaledParts(IReadOnlyList<PartDefinition> baseList, int k)
    {
        var scaled = new PartDefinition[baseList.Count];
        for (int i = 0; i < baseList.Count; i++)
            scaled[i] = baseList[i] with { Quantity = baseList[i].Quantity * k };
        return scaled;
    }

    private static NestingResult? PackGrouped(
        IReadOnlyList<PartDefinition> scaledParts,
        NestingOptions realOptions,
        NestingOptions effectiveOptions,
        double reserveRightMm,
        Func<PartDefinition[], NestingOptions, double, NestingResult?> packGroup,
        double totalBudgetSec,
        CancellationToken cancellationToken)
    {
        var groups = scaledParts
            .GroupBy(p => (Mat: p.Material.Trim().ToUpperInvariant(), Thk: Math.Round(p.ThicknessMm, 3)))
            .OrderBy(g => g.Key.Thk)
            .ThenBy(g => g.Key.Mat)
            .ToArray();

        int totalQty = Math.Max(1, scaledParts.Sum(p => p.Quantity));
        var combined = new NestingResult { Options = realOptions };
        double maxAllowedX = realOptions.SheetWidthMm - realOptions.MarginMm - Math.Max(0, reserveRightMm);

        foreach (var grp in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var grpParts = grp.ToArray();
            var rep = grpParts[0];
            int grpQty = Math.Max(1, grpParts.Sum(p => p.Quantity));
            double grpBudget = totalBudgetSec > 0
                ? Math.Max(0.25, totalBudgetSec * (grpQty / (double)totalQty))
                : 0;

            var grpLayout = packGroup(grpParts, effectiveOptions, grpBudget);
            if (grpLayout == null || grpLayout.TotalCount != grpQty)
                return null;

            foreach (var sh in grpLayout.Sheets)
            {
                if (sh.Placements.Count == 0) continue;
                if (reserveRightMm > 0)
                {
                    double maxX = sh.Placements.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxX);
                    if (maxX > maxAllowedX + 1e-6)
                        return null;
                }
                int idx = combined.Sheets.Count;
                var copy = new NestingSheet
                {
                    Index = idx,
                    ThicknessMm = Math.Round(rep.ThicknessMm, 3),
                    Material = rep.Material
                };
                foreach (var pl in sh.Placements)
                    copy.Placements.Add(pl with { SheetIndex = idx });
                copy.Graphics.AddRange(sh.Graphics);
                combined.Sheets.Add(copy);
            }
        }

        return combined;
    }

    private static string BuildSummaryMessage(
        int kitsPlaced,
        int targetSheets,
        int? requestedMax,
        int usedSheets,
        double utilPercent,
        bool hitInstanceCap)
    {
        string baseMsg;
        if (requestedMax.HasValue)
        {
            baseMsg = kitsPlaced >= requestedMax.Value
                ? CoreLoc.T(
                    $"Уложено {kitsPlaced} компл. (как задано) на {usedSheets} из {targetSheets} лист(ов), использование {utilPercent:0.##}%.",
                    $"Placed all {kitsPlaced} requested kit(s) on {usedSheets} of {targetSheets} sheet(s), utilization {utilPercent:0.##}%.")
                : CoreLoc.T(
                    $"Поместилось {kitsPlaced} из {requestedMax.Value} компл. на {usedSheets} из {targetSheets} лист(ов), использование {utilPercent:0.##}%.",
                    $"Placed {kitsPlaced} of {requestedMax.Value} kit(s) on {usedSheets} of {targetSheets} sheet(s), utilization {utilPercent:0.##}%.");
        }
        else
        {
            baseMsg = CoreLoc.T(
                $"Подобрано максимум {kitsPlaced} компл. на {usedSheets} из {targetSheets} лист(ов), использование {utilPercent:0.##}%.",
                $"Maximum {kitsPlaced} kit(s) fitted on {usedSheets} of {targetSheets} sheet(s), utilization {utilPercent:0.##}%.");
        }

        if (hitInstanceCap)
        {
            baseMsg += CoreLoc.T(
                $" (достигнут лимит {MaxInstancesPerMaterialGroup} деталей в группе).",
                $" (reached {MaxInstancesPerMaterialGroup}-part per-group limit).");
        }

        return baseMsg;
    }
}

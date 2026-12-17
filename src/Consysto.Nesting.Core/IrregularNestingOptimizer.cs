using System.Collections.Concurrent;
using Clipper2Lib;
using System.Diagnostics;

namespace Consysto.Nesting.Core;

public sealed record IrregularNestingSettings(
    int Trials=5,int RotationStepDegrees=90,int MaxCandidatesPerPlacement=240,
    int TimeLimitSeconds=30,int MaxVerticesForNfp=160,
    /// <summary>Operator principle: keep a clean reusable strip of this width
    /// along the right edge. The search runs inside the truncated sheet; the
    /// returned layout carries the real sheet size and the strip is guaranteed
    /// empty. Zero disables the constraint.</summary>
    double ReserveRightMm=0,
    PackingCornerPreference CornerPreference=PackingCornerPreference.Auto,
    double MinimumRemnantDimensionMm=100);

public sealed record IrregularNestingProgress(
    int Trial,int Trials,int Sheets,double UtilizationPercent,string Message,
    NestingResult? PreviewLayout=null);

public sealed record IrregularNestingOutcome(
    NestingResult Layout,double MaterialAreaMm2,double UtilizationPercent,
    int Attempts,bool ImprovedOverShelf,bool UsedShelfFallback)
{
    public bool StoppedByPlateau { get; init; }
    internal bool RanTailEliminator { get; init; }
}

/// <summary>Polygon-aware nesting: NFP/Minkowski contact candidates, deterministic multi-trial
/// ordering/rotations, Clipper2 geometric filtering and independent LayoutSafety gate.
/// Never changes the source analytic DXF and never returns a layout worse than safe shelf.</summary>
public static class IrregularNestingOptimizer
{
    private const double Scale=NestingPolygonGeometry.Scale;
    private const double PolygonGuardMm=0.16; // Covers flattening and µm quantization.
    private readonly record struct Instance(PartDefinition Part,int InstanceIndex,double Area,
        double CavityAreaMm2);
    private readonly record struct Candidate(double X,double Y);
    private sealed record Placed(NestingPlacement Placement,NestingShape Shape,Paths64 Buffered);

    public static IrregularNestingOutcome OptimizeByMaterialAndThickness(
        IEnumerable<PartDefinition> parts, NestingOptions options,
        IrregularNestingSettings? settings = null,
        Action<IrregularNestingProgress>? report = null,
        CancellationToken cancellationToken = default, NestingResult? seedLayout = null,
        IReadOnlyList<PairCompositeBuilder.Built>? customPairs = null,
        Func<string, double, NestingOptions>? optionsForGroup = null,
        Func<string, double, IrregularNestingSettings>? settingsForGroup = null)
    {
        settings ??= new();
        var all = parts as IReadOnlyList<PartDefinition> ?? parts.ToList();
        var groups = all.GroupBy(p => (Mat: p.Material.Trim().ToUpperInvariant(), Thk: Math.Round(p.ThicknessMm, 3))).ToArray();
        if (groups.Length <= 1)
        {
            var rep = all.Count > 0 ? all[0] : null;
            var singleOpts = rep != null ? (optionsForGroup?.Invoke(rep.Material, rep.ThicknessMm) ?? options) : options;
            var singleSettings = rep != null ? (settingsForGroup?.Invoke(rep.Material, rep.ThicknessMm) ?? settings) : settings;
            var single = Optimize(all, singleOpts, singleSettings, report, cancellationToken, seedLayout, customPairs);
            if (rep != null)
            {
                foreach (var sh in single.Layout.Sheets)
                {
                    sh.ThicknessMm = Math.Round(rep.ThicknessMm, 3);
                    sh.Material = rep.Material;
                    sh.Options = singleOpts;
                }
            }
            return single;
        }

        int totalQty = Math.Max(1, all.Sum(p => p.Quantity));
        int totalBudget = settings.TimeLimitSeconds;
        NestingOptions? firstGroupOpts = null;
        var combined = new NestingResult { Options = options };
        var ordered = groups.OrderBy(g => g.Key.Thk).ThenBy(g => g.Key.Mat).ToArray();
        int totalAttempts = 0;
        double totalMatArea = 0;
        bool allPlateau = true;
        bool anyImproved = false;
        bool anyFallback = false;
        var overallSw = Stopwatch.StartNew();
        double overallLimitSec = Math.Max(2.0, totalBudget);
        int remainingQty = totalQty;
        int gi = 0;
        foreach (var grp in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            gi++;
            var grpParts = grp.ToArray();
            var rep = grpParts[0];
            var grpOpts = optionsForGroup?.Invoke(rep.Material, rep.ThicknessMm) ?? options;
            firstGroupOpts ??= grpOpts;
            var baseGrpSettings = settingsForGroup?.Invoke(rep.Material, rep.ThicknessMm) ?? settings;
            int grpQty = Math.Max(1, grpParts.Sum(p => p.Quantity));
            int remainingGroups = ordered.Length - gi + 1;
            double elapsedSec = overallSw.Elapsed.TotalSeconds;
            double remainingSec = overallLimitSec - elapsedSec;
            double reserveForRest = 0.12 * Math.Max(0, remainingGroups - 1);
            double proportionalSec = remainingGroups <= 1
                ? Math.Max(0.0, remainingSec)
                : Math.Max(0.35, remainingSec * (grpQty / (double)Math.Max(1, remainingQty)));
            double shareSec = remainingGroups <= 1
                ? Math.Max(0.0, remainingSec)
                : Math.Min(Math.Max(0.0, remainingSec - reserveForRest), proportionalSec);

            string grpLabel = rep.ThicknessMm > 0
                ? $"{rep.Material} {rep.ThicknessMm:0.##} мм"
                : rep.Material;

            IrregularNestingOutcome? grpOutcome = null;
            if (remainingSec <= 0.45 || shareSec < 0.45)
            {
                grpOutcome = PackFastGroupFallback(grpParts, grpOpts, baseGrpSettings, cancellationToken);
            }
            if (grpOutcome == null)
            {
                double effectiveShare = Math.Max(0.45, shareSec);
                int grpSeconds = Math.Clamp((int)Math.Ceiling(effectiveShare), 2, 600);
                var grpSettings = baseGrpSettings with { TimeLimitSeconds = grpSeconds };
                double grpDeadline = Math.Min(
                    overallLimitSec + 0.35,
                    overallSw.Elapsed.TotalSeconds + effectiveShare);
                grpOutcome = OptimizeWithBudget(
                    grpParts,
                    grpOpts,
                    grpSettings,
                    p => report?.Invoke(p with { Message = $"[{gi}/{ordered.Length} · {grpLabel}] {p.Message}", PreviewLayout = null }),
                    cancellationToken,
                    seedLayout: null,
                    customPairs: null,
                    sharedSw: overallSw,
                    sharedDeadlineSec: grpDeadline);
            }
            remainingQty = Math.Max(1, remainingQty - grpQty);

            totalAttempts += grpOutcome.Attempts;
            totalMatArea += grpOutcome.MaterialAreaMm2;
            allPlateau &= grpOutcome.StoppedByPlateau;
            anyImproved |= grpOutcome.ImprovedOverShelf;
            anyFallback |= grpOutcome.UsedShelfFallback;

            foreach (var sh in grpOutcome.Layout.Sheets)
            {
                if (sh.Placements.Count == 0) continue;
                int idx = combined.Sheets.Count;
                var copy = new NestingSheet
                {
                    Index = idx,
                    ThicknessMm = Math.Round(rep.ThicknessMm, 3),
                    Material = rep.Material,
                    Options = grpOpts
                };
                foreach (var pl in sh.Placements)
                    copy.Placements.Add(pl with { SheetIndex = idx });
                copy.Graphics.AddRange(sh.Graphics);
                combined.Sheets.Add(copy);
            }
        }
        if (firstGroupOpts != null) combined.Options = firstGroupOpts;
        double totalSheetArea = combined.Sheets.Sum(s =>
        {
            var so = combined.OptionsFor(s);
            return so.SheetWidthMm * so.SheetHeightMm;
        });
        double util = totalSheetArea > 0
            ? Math.Round(totalMatArea / totalSheetArea * 100.0, 2)
            : 0;
        return new IrregularNestingOutcome(combined, totalMatArea, util, totalAttempts, anyImproved, anyFallback)
        {
            StoppedByPlateau = allPlateau
        };
    }

    private static IrregularNestingOutcome? PackFastGroupFallback(
        PartDefinition[] grpParts,
        NestingOptions grpOpts,
        IrregularNestingSettings grpSettings,
        CancellationToken cancellationToken)
    {
        if (grpParts.Length == 0) return null;
        ValidatePartsFitSheet(grpParts, grpOpts, grpSettings, cancellationToken);

        NestingOptions packOpts = grpOpts;
        if (grpSettings.ReserveRightMm > 0 &&
            grpSettings.ReserveRightMm <= grpOpts.SheetWidthMm - 2 * grpOpts.MarginMm - 100)
        {
            packOpts = grpOpts with { SheetWidthMm = grpOpts.SheetWidthMm - grpSettings.ReserveRightMm };
        }

        static NestingResult WithRealOptions(NestingResult layout, NestingOptions realOpts)
        {
            var copy = new NestingResult { Options = realOpts };
            int idx = 0;
            foreach (var sheet in layout.Sheets)
            {
                if (sheet.Placements.Count == 0) continue;
                var ns = new NestingSheet { Index = idx };
                foreach (var p in sheet.Placements) ns.Placements.Add(p with { SheetIndex = idx });
                copy.Sheets.Add(ns);
                idx++;
            }
            return copy;
        }

        NestingResult? shelfB = null;
        NestingResult? bestFb = null;
        double bestObj = double.PositiveInfinity;

        try
        {
            var shelf = ShelfNesting.Place(grpParts, packOpts);
            var realShelf = ReferenceEquals(packOpts, grpOpts) ? shelf : WithRealOptions(shelf, grpOpts);
            if (LayoutSafety.ValidateAll(realShelf, out _))
            {
                shelfB = realShelf;
                bestFb = realShelf;
                bestObj = NestingQuality.Measure(realShelf).Objective;
            }
        }
        catch { /* Try FastRectanglePacker below. */ }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var maxRects = FastRectanglePacker.Pack(grpParts, packOpts, 16, cancellationToken);
            var realMr = ReferenceEquals(packOpts, grpOpts) ? maxRects : WithRealOptions(maxRects, grpOpts);
            if (LayoutSafety.ValidateAll(realMr, out _))
            {
                double mrObj = NestingQuality.Measure(realMr).Objective;
                if (bestFb == null || mrObj + 1e-6 < bestObj)
                {
                    bestFb = realMr;
                    bestObj = mrObj;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { /* Fall back to OptimizeWithBudget if both fast packers fail. */ }

        if (bestFb == null || bestFb.Sheets.Count == 0)
            return null;

        double totalArea = grpParts.Sum(p => NestingPolygonGeometry.Build(p, 0, false).MaterialAreaMm2 * p.Quantity);
        double sheetArea = Math.Max(1.0, grpOpts.SheetWidthMm * grpOpts.SheetHeightMm);
        double util = Math.Round(totalArea / (bestFb.Sheets.Count * sheetArea) * 100.0, 2);
        bool improved = shelfB == null || !ReferenceEquals(bestFb, shelfB);
        bool usedShelf = shelfB != null && ReferenceEquals(bestFb, shelfB);
        return new IrregularNestingOutcome(bestFb, totalArea, util, 1, improved, usedShelf);
    }

    public static IrregularNestingOutcome Optimize(
        IEnumerable<PartDefinition> parts,NestingOptions options,
        IrregularNestingSettings? settings=null,
        Action<IrregularNestingProgress>? report=null,
        CancellationToken cancellationToken=default,NestingResult? seedLayout=null,
        IReadOnlyList<PairCompositeBuilder.Built>? customPairs=null)
        => OptimizeWithBudget(parts, options, settings, report, cancellationToken, seedLayout, customPairs, sharedSw: null, sharedDeadlineSec: null);

    /// <summary>Improves a supplied layout without starting a fresh from-scratch nest.</summary>
    public static NestingResult ImproveExistingLayout(
        NestingResult existingLayout,
        TimeSpan budget,
        int rotationStepDegrees = 90,
        Action<string>? report = null,
        CancellationToken cancellationToken = default,
        double minimumRemnantDimensionMm = 100.0)
        => NestingImprovementOptimizer.ImproveExistingLayout(
            existingLayout, budget, rotationStepDegrees, report, cancellationToken, minimumRemnantDimensionMm);
    private static IrregularNestingOutcome OptimizeWithBudget(
        IEnumerable<PartDefinition> parts,NestingOptions options,
        IrregularNestingSettings? settings,
        Action<IrregularNestingProgress>? report,
        CancellationToken cancellationToken,NestingResult? seedLayout,
        IReadOnlyList<PairCompositeBuilder.Built>? customPairs,
        Stopwatch? sharedSw,double? sharedDeadlineSec)
    {
        settings??=new();
        bool hasSharedDeadline = sharedSw != null && sharedDeadlineSec.HasValue;
        var partList = parts as IReadOnlyList<PartDefinition> ?? parts.ToList();
        if (customPairs != null && customPairs.Count > 0)
        {
            var (pairedSources, remap) = PairCompositeBuilder.ApplyPairs(partList, customPairs);
            Action<IrregularNestingProgress>? pairedReport = report == null ? null : p =>
            {
                if (p.PreviewLayout == null) { report(p); return; }
                var dec = PairCompositeBuilder.Decompose(p.PreviewLayout, customPairs, remap);
                report(LayoutSafety.ValidateAll(dec, out _) ? p with { PreviewLayout = dec } : p with { PreviewLayout = null });
            };
            var pairedOutcome = OptimizeCore(pairedSources, options, settings, pairedReport,
                cancellationToken, seedLayout: null, allowAutoPairs: false,
                globalSw: hasSharedDeadline ? sharedSw : null,
                globalDeadlineSec: hasSharedDeadline ? sharedDeadlineSec : null);
            var decomposed = PairCompositeBuilder.Decompose(pairedOutcome.Layout, customPairs, remap);
            if (!LayoutSafety.ValidateAll(decomposed, out var valErr))
                throw new InvalidOperationException(valErr);
            double util = decomposed.Sheets.Count > 0
                ? pairedOutcome.MaterialAreaMm2 / (decomposed.Sheets.Count * options.SheetWidthMm * options.SheetHeightMm) * 100.0
                : 0.0;
            return new IrregularNestingOutcome(
                decomposed, pairedOutcome.MaterialAreaMm2, util,
                pairedOutcome.Attempts, pairedOutcome.ImprovedOverShelf, pairedOutcome.UsedShelfFallback)
            {
                StoppedByPlateau = pairedOutcome.StoppedByPlateau
            };
        }

        var totalSw = sharedSw ?? Stopwatch.StartNew();
        double groupStartSec = hasSharedDeadline ? totalSw.Elapsed.TotalSeconds : 0.0;
        double softGraceSec = (!hasSharedDeadline && settings.TimeLimitSeconds >= 45)
            ? Math.Clamp(settings.TimeLimitSeconds * 0.15, 10.0, 15.0)
            : 0.0;
        double totalLimitSec = hasSharedDeadline
            ? sharedDeadlineSec!.Value
            : Math.Max(2.0, settings.TimeLimitSeconds) + softGraceSec;
        double groupBudgetSec = Math.Max(0.0, totalLimitSec - groupStartSec);
        int totalInputCount = partList.Sum(p => p.Quantity);
        if (groupBudgetSec >= 2.0 && (totalInputCount <= 60 || settings.ReserveRightMm > 0))
        {
            double macroSec = Math.Min(
                Math.Clamp(groupBudgetSec * 0.06, 0.35, 0.8),
                Math.Max(0.2, totalLimitSec - totalSw.Elapsed.TotalSeconds - 0.5));
            var macro = MacroNestingEngine.BuildMacroLayout(
                partList, options,
                TimeSpan.FromSeconds(macroSec),
                cancellationToken);
            if (macro != null && LayoutSafety.ValidateAll(macro, out _))
            {
                double limit = options.SheetWidthMm - options.MarginMm - settings.ReserveRightMm;
                double maxX = macro.Sheets[0].Placements.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxX);
                if (maxX <= limit + 1e-6 && (seedLayout == null || macro.Sheets.Count < seedLayout.Sheets.Count))
                    seedLayout = macro;
            }
        }

        IrregularNestingOutcome? pairedBestOutcome = null;
        IReadOnlyList<PairCompositeBuilder.Built>? pairedBestList = null;
        IReadOnlyList<PairCompositeBuilder.Built>? selfPairsForPostLock = null;
        double polishReserve = groupBudgetSec >= 8.0
            ? Math.Clamp(groupBudgetSec * 0.15, 1.2, 4.0)
            : 0.0;
        bool ranAutoPaired = false;
        Task<(IrregularNestingOutcome? Outcome, IReadOnlyList<PairCompositeBuilder.Built>? Pairs)>? concurrentPairedTask = null;

        if (groupBudgetSec >= 4.0 && (partList.Any(p => p.Quantity >= 2) || (totalInputCount <= 45 && partList.Count >= 2)))
        {
            var pairSearchOptions = (settings.ReserveRightMm > 0 &&
                settings.ReserveRightMm <= options.SheetWidthMm - 2 * options.MarginMm - 100)
                ? options with { SheetWidthMm = options.SheetWidthMm - settings.ReserveRightMm }
                : options;
            double pairTotalBudgetSec = Math.Clamp(groupBudgetSec * 0.10, 0.5, 1.6);
            var autoPairs = new List<PairCompositeBuilder.Built>();
            if (partList.Any(p => p.Quantity >= 2))
            {
                var selfPairs = PairCompositeBuilder.BuildSelfPairs(
                    partList, pairSearchOptions, settings.RotationStepDegrees,
                    msg => report?.Invoke(new IrregularNestingProgress(0, 0, 0, 0, msg)),
                    cancellationToken,
                    TimeSpan.FromSeconds(totalInputCount <= 45 ? pairTotalBudgetSec * 0.6 : pairTotalBudgetSec));
                selfPairsForPostLock = selfPairs;
                if (totalInputCount > 45)
                {
                    // On large sheets, keep only compact high-saving interlocks (<= 650 mm) so
                    // giant frames and long beams stay flexible for tight multi-sheet packing.
                    double maxPairArea = options.SheetWidthMm * options.SheetHeightMm * 0.25;
                    selfPairs = selfPairs.Where(p =>
                        p.CompositeW * p.CompositeH <= maxPairArea &&
                        Math.Max(p.CompositeW, p.CompositeH) <= 650.0).ToList();
                }
                autoPairs.AddRange(selfPairs);
            }
            double crossRem = pairTotalBudgetSec - (totalSw.Elapsed.TotalSeconds - groupStartSec);
            if (crossRem > 0.25 && totalInputCount <= 45 && partList.Count >= 2)
            {
                autoPairs.AddRange(PairCompositeBuilder.BuildCrossPairs(
                    partList, pairSearchOptions, settings.RotationStepDegrees,
                    msg => report?.Invoke(new IrregularNestingProgress(0, 0, 0, 0, msg)),
                    cancellationToken,
                    TimeSpan.FromSeconds(crossRem),
                    autoPairs));
            }
            if (autoPairs.Count > 0)
            {
                ranAutoPaired = true;
                double availAfterPairs = Math.Max(2.0, totalLimitSec - totalSw.Elapsed.TotalSeconds - polishReserve);
                var (pairedSources, remap) = PairCompositeBuilder.ApplyPairs(partList, autoPairs);
                (IrregularNestingOutcome? Outcome, IReadOnlyList<PairCompositeBuilder.Built>? Pairs) RunPairedRasterLarge()
                {
                    try
                    {
                        double rasterPairBudget = Math.Clamp(availAfterPairs * 0.30, 1.0, 2.5);
                        int coarseTrials = Math.Clamp(settings.Trials * 2, 10, 16);
                        int fineTrials = Environment.ProcessorCount >= 8 ? 6 : 0;
                        var (pLayout, pRan) = RasterBitmaskPacker.PackPortfolio(
                            pairedSources, pairSearchOptions, settings.RotationStepDegrees,
                            TimeSpan.FromSeconds(rasterPairBudget), cancellationToken, coarseTrials, fineTrials);
                        if (pLayout != null)
                        {
                            var restoredOpts = new NestingResult { Options = options };
                            foreach (var sh in pLayout.Sheets)
                            {
                                var ns = new NestingSheet { Index = sh.Index };
                                ns.Placements.AddRange(sh.Placements);
                                restoredOpts.Sheets.Add(ns);
                            }
                            var candDecomp = PairCompositeBuilder.Decompose(restoredOpts, autoPairs, remap);
                            int expectedCount = partList.Sum(p => p.Quantity);
                            if (candDecomp.TotalCount == expectedCount && LayoutSafety.ValidateAll(candDecomp, out _))
                            {
                                double matArea = partList.Sum(p => NestingPolygonGeometry.Build(p, 0, false).MaterialAreaMm2 * p.Quantity);
                                double pairedUtil = candDecomp.Sheets.Count > 0
                                    ? matArea / (candDecomp.Sheets.Count * options.SheetWidthMm * options.SheetHeightMm) * 100.0
                                    : 0.0;
                                var outcome = new IrregularNestingOutcome(
                                    candDecomp, matArea, pairedUtil, pRan, true, false);
                                return (outcome, autoPairs);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch { /* Fall back to standard unpaired search if paired run fails. */ }
                    return (null, null);
                }

                try
                {
                    if (totalInputCount > 45 && settings.ReserveRightMm <= 0 && Environment.ProcessorCount >= 8)
                    {
                        concurrentPairedTask = Task.Run(RunPairedRasterLarge, cancellationToken);
                    }
                    else if (totalInputCount > 45)
                    {
                        (pairedBestOutcome, pairedBestList) = RunPairedRasterLarge();
                        if (pairedBestOutcome != null && (seedLayout == null || !LayoutSafety.ValidateAll(seedLayout, out _) ||
                            NestingQuality.EffectiveScore(pairedBestOutcome.Layout) < NestingQuality.EffectiveScore(seedLayout)))
                            seedLayout = pairedBestOutcome.Layout;
                    }
                    else
                    {
                        int pairedBudget = Math.Clamp((int)Math.Round(availAfterPairs * 0.35), 2, 10);
                        var pairedSettings = settings with { TimeLimitSeconds = pairedBudget };
                        Action<IrregularNestingProgress>? selfPairedReport = report == null ? null : p =>
                        {
                            if (p.PreviewLayout == null) { report(p); return; }
                            var dec = PairCompositeBuilder.Decompose(p.PreviewLayout, autoPairs, remap);
                            report(LayoutSafety.ValidateAll(dec, out _) ? p with { PreviewLayout = dec } : p with { PreviewLayout = null });
                        };
                        double pairedDeadline = Math.Min(totalLimitSec - polishReserve, totalSw.Elapsed.TotalSeconds + pairedBudget);
                        var pairedRes = OptimizeCore(pairedSources, options, pairedSettings, selfPairedReport,
                            cancellationToken, seedLayout: null, allowAutoPairs: false, skipPolish: true,
                            globalSw: totalSw, globalDeadlineSec: pairedDeadline);
                        var candDecomp = PairCompositeBuilder.Decompose(pairedRes.Layout, autoPairs, remap);
                        int expectedCount = partList.Sum(p => p.Quantity);
                        if (candDecomp.TotalCount == expectedCount && LayoutSafety.ValidateAll(candDecomp, out _))
                        {
                            double pairedUtil = candDecomp.Sheets.Count > 0
                                ? pairedRes.MaterialAreaMm2 / (candDecomp.Sheets.Count * options.SheetWidthMm * options.SheetHeightMm) * 100.0
                                : 0.0;
                            pairedBestOutcome = new IrregularNestingOutcome(
                                candDecomp, pairedRes.MaterialAreaMm2, pairedUtil,
                                pairedRes.Attempts, pairedRes.ImprovedOverShelf, pairedRes.UsedShelfFallback);
                            pairedBestList = autoPairs;
                            if (seedLayout == null || !LayoutSafety.ValidateAll(seedLayout, out _) ||
                                NestingQuality.EffectiveScore(candDecomp) < NestingQuality.EffectiveScore(seedLayout))
                                seedLayout = candDecomp;
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { /* Fall back to standard unpaired search if paired run fails. */ }
            }
        }

        double remSearchSec = totalLimitSec - totalSw.Elapsed.TotalSeconds - polishReserve;
        IrregularNestingOutcome? stdOutcome = null;
        if (pairedBestOutcome == null || remSearchSec >= 1.5)
        {
            int stdBudgetSec = ranAutoPaired
                ? Math.Clamp((int)Math.Ceiling(Math.Max(2.0, remSearchSec)), 2, Math.Max(2, settings.TimeLimitSeconds))
                : Math.Max(2, settings.TimeLimitSeconds - (int)Math.Floor(polishReserve));
            var stdSettings = settings with { TimeLimitSeconds = Math.Max(2, stdBudgetSec) };
            bool deferPolish = groupBudgetSec >= 6.0 || (hasSharedDeadline && remSearchSec < 1.5);

            if (stdSettings.ReserveRightMm <= 0)
            {
                stdOutcome = OptimizeCore(partList, options, stdSettings, report, cancellationToken, seedLayout,
                    allowAutoPairs: !ranAutoPaired && totalInputCount <= 45, skipPolish: deferPolish,
                    globalSw: totalSw, globalDeadlineSec: totalLimitSec - polishReserve);
            }
            else
            {
                double freeBudget = Math.Max(2.0, remSearchSec * 0.45);
                var freeSettings = stdSettings with { ReserveRightMm = 0, TimeLimitSeconds = Math.Max(2, (int)Math.Floor(freeBudget)) };
                var freeRun = OptimizeCore(partList, options, freeSettings, report,
                    cancellationToken, seedLayout, allowAutoPairs: !ranAutoPaired && totalInputCount <= 45, skipPolish: true,
                    globalSw: totalSw, globalDeadlineSec: Math.Min(totalLimitSec - polishReserve, totalSw.Elapsed.TotalSeconds + freeBudget));
                NestingResult? seed = null;
                if (freeRun.Layout.Sheets.Count == 1 && totalSw.Elapsed.TotalSeconds < totalLimitSec - polishReserve - 0.5)
                    seed = PairSeed.ForConstrained(freeRun.Layout, options,
                        stdSettings.ReserveRightMm, stdSettings.RotationStepDegrees,
                        message => report?.Invoke(new IrregularNestingProgress(0, 0, 1, 0, message)),
                        cancellationToken);
                if (seed == null || (seedLayout != null && LayoutSafety.ValidateAll(seedLayout, out _) &&
                    NestingQuality.EffectiveScore(seedLayout) < NestingQuality.EffectiveScore(seed)))
                    seed = seedLayout;
                double remAfterFree = Math.Max(2.0, totalLimitSec - totalSw.Elapsed.TotalSeconds - polishReserve);
                var secondSettings = stdSettings with { TimeLimitSeconds = Math.Max(2, (int)Math.Floor(remAfterFree)) };
                stdOutcome = OptimizeCore(partList, options, secondSettings, report, cancellationToken, seed,
                    allowAutoPairs: !ranAutoPaired && totalInputCount <= 45, skipPolish: deferPolish,
                    globalSw: totalSw, globalDeadlineSec: totalLimitSec - polishReserve);
            }
        }

        if (concurrentPairedTask != null)
        {
            var (pOut, pList) = concurrentPairedTask.GetAwaiter().GetResult();
            if (pOut != null)
            {
                pairedBestOutcome = pOut;
                pairedBestList = pList;
            }
        }

        IrregularNestingOutcome chosen;
        if (pairedBestOutcome != null && stdOutcome != null)
        {
            bool preferPaired = false;
            if (pairedBestOutcome.Layout.Sheets.Count != stdOutcome.Layout.Sheets.Count)
            {
                preferPaired = pairedBestOutcome.Layout.Sheets.Count < stdOutcome.Layout.Sheets.Count;
            }
            else if (settings.ReserveRightMm <= 0 && pairedBestOutcome.Layout.Sheets.Count == 1)
            {
                var mp = NestingQuality.Measure(pairedBestOutcome.Layout);
                var ms = NestingQuality.Measure(stdOutcome.Layout);
                if (mp.LargestCleanEdgeRemnantMm2 >= ms.LargestCleanEdgeRemnantMm2 * 0.94 &&
                    mp.OccupiedEnvelopeMm2 < ms.OccupiedEnvelopeMm2 * 0.85)
                    preferPaired = true;
                else
                    preferPaired = NestingQuality.EffectiveScore(pairedBestOutcome.Layout) + 1e-6 < NestingQuality.EffectiveScore(stdOutcome.Layout);
            }
            else
            {
                preferPaired = NestingQuality.EffectiveScore(pairedBestOutcome.Layout) + 1e-6 < NestingQuality.EffectiveScore(stdOutcome.Layout);
            }
            chosen = preferPaired ? pairedBestOutcome : stdOutcome;
            chosen = chosen with { StoppedByPlateau = chosen.StoppedByPlateau || stdOutcome.StoppedByPlateau };
            if (preferPaired)
            {
                report?.Invoke(new IrregularNestingProgress(chosen.Attempts, settings.Trials, chosen.Layout.Sheets.Count, chosen.UtilizationPercent,
                    CoreLoc.T($"Парно-замковый расклад: {chosen.Layout.Sheets.Count} лист(ов)", $"Interlocked-pair layout: {chosen.Layout.Sheets.Count} sheet(s)"),
                    chosen.Layout));
            }
        }
        else
        {
            chosen = pairedBestOutcome ?? stdOutcome!;
        }

        if (!chosen.RanTailEliminator && chosen.Layout.Sheets.Count > 1 && !cancellationToken.IsCancellationRequested)
        {
            double remTail = totalLimitSec - totalSw.Elapsed.TotalSeconds;
            double dteSec = remTail >= 1.2
                ? Math.Clamp(remTail * 0.50, 0.8, 5.0)
                : 0.0;
            if (dteSec >= 1.0)
            {
                double matArea = chosen.MaterialAreaMm2;
                int curSheets = chosen.Layout.Sheets.Count;
                var dteFinal = DistributedTailEliminator.TryEliminateTrailingSheet(
                    chosen.Layout,
                    TimeSpan.FromSeconds(dteSec),
                    rotationStep: settings.RotationStepDegrees,
                    report: msg => report?.Invoke(new IrregularNestingProgress(chosen.Attempts, settings.Trials, curSheets,
                        Math.Round(matArea / (curSheets * options.SheetWidthMm * options.SheetHeightMm) * 100, 2), msg)),
                    cancellationToken: cancellationToken);
                if (dteFinal != null &&
                    (dteFinal.Sheets.Count < chosen.Layout.Sheets.Count ||
                     NestingQuality.EffectiveScore(dteFinal) + 1e-6 < NestingQuality.EffectiveScore(chosen.Layout)))
                {
                    int newSheets = Math.Max(1, dteFinal.Sheets.Count);
                    chosen = chosen with
                    {
                        Layout = dteFinal,
                        UtilizationPercent = Math.Round(matArea / (newSheets * options.SheetWidthMm * options.SheetHeightMm) * 100, 2)
                    };
                }
            }
        }

        if (settings.ReserveRightMm <= 0 &&
            selfPairsForPostLock != null && selfPairsForPostLock.Count > 0 &&
            !cancellationToken.IsCancellationRequested)
        {
            var interlocked = PairCompositeBuilder.TryInterlockSameSheetPairs(
                chosen.Layout, selfPairsForPostLock, settings.RotationStepDegrees, cancellationToken);
            if (!ReferenceEquals(interlocked, chosen.Layout))
                chosen = chosen with { Layout = interlocked };
        }

        void RunRasterRefillPass(double fraction, double minSec, double maxSec)
        {
            if (settings.ReserveRightMm > 0 || chosen.Layout.Sheets.Count <= 1 || cancellationToken.IsCancellationRequested)
                return;
            double remRefill = Math.Max(0.0, totalLimitSec - totalSw.Elapsed.TotalSeconds);
            if (remRefill < minSec) return;
            var refilled = RasterBitmaskPacker.RefillEarlierSheets(
                chosen.Layout,
                settings.RotationStepDegrees,
                TimeSpan.FromSeconds(Math.Clamp(remRefill * fraction, minSec, maxSec)),
                cancellationToken,
                out int refilledCount);
            if (refilled != null && refilledCount > 0)
            {
                double matArea = chosen.MaterialAreaMm2;
                int newSheets = Math.Max(1, refilled.Sheets.Count);
                double newUtil = Math.Round(matArea / (newSheets * options.SheetWidthMm * options.SheetHeightMm) * 100, 2);
                chosen = chosen with { Layout = refilled, UtilizationPercent = newUtil };
                report?.Invoke(new IrregularNestingProgress(chosen.Attempts, settings.Trials, newSheets, newUtil,
                    CoreLoc.T($"Растровый добор на ранние листы: {refilledCount} дет.", $"Raster refill to earlier sheets: {refilledCount} pcs"),
                    refilled));
            }
        }

        // First compact secondary sheets (>=2) so newly freed areas and pockets open up
        // before RefillEarlierSheets pulls trailing-sheet parts into earlier sheets.
        if (settings.ReserveRightMm <= 0 &&
            chosen.Layout.Sheets.Count > 1 &&
            !cancellationToken.IsCancellationRequested)
        {
            double remTailPack = Math.Max(0.0, totalLimitSec - totalSw.Elapsed.TotalSeconds);
            if (remTailPack >= 0.45)
            {
                var repackedSecondary = RasterBitmaskPacker.RepackSecondarySheets(
                    chosen.Layout,
                    settings.RotationStepDegrees,
                    TimeSpan.FromSeconds(Math.Clamp(remTailPack * 0.45, 0.45, 2.4)),
                    cancellationToken,
                    out int repackedSheets);
                if (repackedSecondary != null && repackedSheets > 0)
                {
                    double matArea = chosen.MaterialAreaMm2;
                    int curSheets = Math.Max(1, repackedSecondary.Sheets.Count);
                    double newUtil = Math.Round(matArea / (curSheets * options.SheetWidthMm * options.SheetHeightMm) * 100, 2);
                    chosen = chosen with { Layout = repackedSecondary, UtilizationPercent = newUtil };
                    report?.Invoke(new IrregularNestingProgress(chosen.Attempts, settings.Trials, curSheets, newUtil,
                        CoreLoc.T($"Растровая переупаковка листов (>=2): улучшено {repackedSheets}", $"Raster repack of sheets (>=2): {repackedSheets} improved"),
                        repackedSecondary));
                }
            }
        }

        RunRasterRefillPass(0.55, 0.40, 2.4);

        if (!cancellationToken.IsCancellationRequested && settings.ReserveRightMm <= 0)
        {
            double remTotal = Math.Max(0.0, totalLimitSec - totalSw.Elapsed.TotalSeconds);
            if (remTotal >= 0.45)
            {
                double holeSec = Math.Clamp(remTotal * 0.25, 0.25, 1.5);
                double matArea = chosen.MaterialAreaMm2;
                int curSheets = Math.Max(1, chosen.Layout.Sheets.Count);
                var holed = FrameHolePacker.TryPackHoles(
                    chosen.Layout,
                    settings.RotationStepDegrees,
                    TimeSpan.FromSeconds(holeSec),
                    msg => report?.Invoke(new IrregularNestingProgress(chosen.Attempts, settings.Trials, curSheets,
                        Math.Round(matArea / (curSheets * options.SheetWidthMm * options.SheetHeightMm) * 100, 2), msg)),
                    cancellationToken);
                if (!ReferenceEquals(holed, chosen.Layout) && LayoutSafety.ValidateAll(holed, out _))
                {
                    if (holed.Sheets.Count < chosen.Layout.Sheets.Count ||
                        NestingQuality.EffectiveScore(holed) + 1e-6 < NestingQuality.EffectiveScore(chosen.Layout))
                    {
                        int newSheets = Math.Max(1, holed.Sheets.Count);
                        double newUtil = Math.Round(matArea / (newSheets * options.SheetWidthMm * options.SheetHeightMm) * 100, 2);
                        chosen = chosen with { Layout = holed, UtilizationPercent = newUtil };
                    }
                }
            }
        }

        if (groupBudgetSec >= 6.0 || polishReserve > 0)
        {
            double remPolish = Math.Max(0.0, totalLimitSec - totalSw.Elapsed.TotalSeconds);
            double polishCap = chosen.StoppedByPlateau ? Math.Min(1.5, Math.Max(0.8, polishReserve)) : Math.Max(1.0, polishReserve);
            double finalPolishSec = settings.ReserveRightMm > 0
                ? Math.Clamp(remPolish, 0.0, Math.Max(2.0, polishCap))
                : Math.Clamp(remPolish, 0.0, polishCap);
            if (finalPolishSec >= 0.45 && !cancellationToken.IsCancellationRequested)
            {
                double matArea = chosen.MaterialAreaMm2;
                int curSheets = Math.Max(1, chosen.Layout.Sheets.Count);
                report?.Invoke(new IrregularNestingProgress(chosen.Attempts, settings.Trials, curSheets,
                    Math.Round(matArea / (curSheets * options.SheetWidthMm * options.SheetHeightMm) * 100, 2),
                    CoreLoc.T("Финишная доводка раскладки...", "Finishing layout polish...")));
                var polished = RemnantOrientationRefiner.Refine(
                    chosen.Layout,
                    msg => report?.Invoke(new IrregularNestingProgress(chosen.Attempts, settings.Trials, curSheets,
                        Math.Round(matArea / (curSheets * options.SheetWidthMm * options.SheetHeightMm) * 100, 2), msg)),
                    cancellationToken,
                    TimeSpan.FromSeconds(finalPolishSec),
                    settings.CornerPreference,
                    settings.MinimumRemnantDimensionMm);
                if (LayoutSafety.ValidateAll(polished, out _))
                {
                    if (pairedBestList != null && settings.ReserveRightMm <= 0 && polished.Sheets.Count == 1 && chosen == pairedBestOutcome)
                    {
                        var mc = NestingQuality.Measure(chosen.Layout);
                        var mp = NestingQuality.Measure(polished);
                        if (!(mp.LargestCleanEdgeRemnantMm2 <= mc.LargestCleanEdgeRemnantMm2 * 1.06 &&
                              mp.OccupiedEnvelopeMm2 > mc.OccupiedEnvelopeMm2 * 1.25))
                            chosen = chosen with { Layout = polished };
                    }
                    else
                    {
                        chosen = chosen with { Layout = polished };
                    }
                }
            }
        }

        // Catch any fresh free pockets on penultimate/earlier sheets opened during RemnantOrientationRefiner.
        RunRasterRefillPass(0.75, 0.40, 1.6);
        return chosen;
    }

    private static IrregularNestingOutcome OptimizeCore(
        IEnumerable<PartDefinition> parts,NestingOptions options,
        IrregularNestingSettings? settings=null,
        Action<IrregularNestingProgress>? report=null,
        CancellationToken cancellationToken=default,NestingResult? seedLayout=null,
        bool allowAutoPairs=true,bool skipPolish=false,
        Stopwatch? globalSw=null,double? globalDeadlineSec=null)
    {
        settings??=new();
        if(settings.Trials is <1 or >60 || settings.RotationStepDegrees is <1 or >180 ||
           360%settings.RotationStepDegrees!=0 || settings.MaxCandidatesPerPlacement is <20 or >3000 ||
           settings.TimeLimitSeconds is <2 or >600 || settings.MaxVerticesForNfp is <8 or >1000 ||
           settings.ReserveRightMm is <0 or >2000 || settings.MinimumRemnantDimensionMm is <0 or >5000)
            throw new ArgumentOutOfRangeException(nameof(settings),CoreLoc.T("Недопустимые параметры оптимизатора.","Invalid optimizer settings."));
        // Operator principle "keep a clean strip along the right edge": the
        // whole search runs inside the truncated sheet. Every produced layout
        // carries the trimmed size; the final result is republished with the
        // real sheet size, where the reserved strip becomes a clean remnant.
        var realOptions=options;
        if(settings.ReserveRightMm>0)
        {
            if(settings.ReserveRightMm>options.SheetWidthMm-2*options.MarginMm-100)
                throw new ArgumentOutOfRangeException(nameof(settings),
                    CoreLoc.T("Чистая полоса оставляет меньше 100 мм на детали.","Reserved clean strip leaves less than 100 mm for parts."));
            options=options with{SheetWidthMm=options.SheetWidthMm-settings.ReserveRightMm};
        }
        static NestingResult WithOptions(NestingResult layout,NestingOptions opts)
        {
            var copy=new NestingResult{Options=opts};
            int idx=0;
            foreach(var sheet in layout.Sheets)
            {
                if(sheet.Placements.Count==0)continue;
                var s=new NestingSheet{Index=idx};
                foreach(var p in sheet.Placements)s.Placements.Add(p with{SheetIndex=idx});
                copy.Sheets.Add(s);
                idx++;
            }
            return copy;
        }
        var stopwatch=Stopwatch.StartNew();
        var sources=parts.ToArray();
        ValidatePartsFitSheet(sources, realOptions, settings, cancellationToken);
        // Pair composites: cavity host + occupant as ONE virtual part, so the
        // contact/NFP search places the pair with the cavity mouth accessible
        // by construction. Decomposed back into two placements at the end.
        var pairs = (allowAutoPairs && seedLayout == null)
            ? PairCompositeBuilder.BuildPairs(sources,options,
                message=>report?.Invoke(new IrregularNestingProgress(0,0,0,0,message)),
                cancellationToken)
            : new List<PairCompositeBuilder.Built>();
        NestingResult? SafePreview(NestingResult? candidate)
        {
            if (candidate == null) return null;
            var materialized = pairs.Count > 0
                ? PairCompositeBuilder.Decompose(WithOptions(candidate, realOptions), pairs)
                : WithOptions(candidate, realOptions);
            return LayoutSafety.ValidateAll(materialized, out _) ? materialized : null;
        }
        if(pairs.Count>0)
        {
            var removed=new HashSet<PartDefinition>(ReferenceEqualityComparer.Instance);
            foreach(var p in pairs){removed.Add(p.Host);removed.Add(p.Occupant);}
            sources=sources.Where(p=>!removed.Contains(p))
                .Concat(pairs.Select(x=>x.Composite)).ToArray();
        }
        long count=sources.Sum(p=>(long)p.Quantity);
        if(count is <1 or >1000)throw new ArgumentException(
            CoreLoc.T("В текущей версии геометрического оптимизатора поддерживается от 1 до 1000 заготовок.","The current geometric optimizer supports 1 to 1000 part instances."));
        if(sources.Select(p=>(p.Material.Trim().ToUpperInvariant(),Math.Round(p.ThicknessMm,4))).Distinct().Count()>1)
            throw new InvalidOperationException(CoreLoc.T("Нельзя смешивать материалы и толщины.","Cannot mix different materials and thicknesses."));
        foreach(var p in sources)
            if(p.Quantity<1)throw new ArgumentException(CoreLoc.T("Недопустимое количество деталей.","Invalid part quantity."));

        int coarseStep = settings.RotationStepDegrees >= 90 ? 90 : Math.Max(15, settings.RotationStepDegrees);
        var angles=Enumerable.Range(0,360/coarseStep)
            .Select(i=>(double)(i*coarseStep)).ToArray();
        var shapes=new ConcurrentDictionary<(PartDefinition part,double angle,bool mirrored),NestingShape>(PartTupleComparers.PartDoubleBool);
        NestingShape GetShape(PartDefinition p,double angle,bool reflected)=>
            shapes.GetOrAdd((p,PlacementGeometry.Normalize(angle),reflected),
                static k=>NestingPolygonGeometry.Build(k.part,k.angle,k.mirrored));
        if(sources.Length>1)
            Parallel.ForEach(sources,new ParallelOptions{CancellationToken=cancellationToken},p=>GetShape(p,0,false));
        var instances=sources.SelectMany(p=>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var baseShape=GetShape(p,0,false);
            double cavArea=Math.Max(0,baseShape.Bounds.Width*baseShape.Bounds.Height-baseShape.MaterialAreaMm2);
            return Enumerable.Range(1,p.Quantity).Select(i=>new Instance(p,i,baseShape.MaterialAreaMm2,cavArea));
        }).ToArray();
        double totalArea=instances.Sum(i=>i.Area);
        string? lastFailPart = null;
        string? lastFailReason = null;
        var failGate = new object();
        void RecordFailure(string? partName, string reason)
        {
            if (string.IsNullOrWhiteSpace(reason)) return;
            lock (failGate)
            {
                lastFailPart ??= partName;
                lastFailReason ??= reason;
            }
        }
        // Compute Shelf + MaxRects fallback in the background so RasterBitmaskPacker starts immediately.
        var baselineTask = Task.Run(() =>
        {
            NestingResult? shelfB = null;
            NestingResult? bestFb = null;
            try
            {
                var shelf = ShelfNesting.Place(sources, options);
                if (LayoutSafety.ValidateAll(shelf, out var shelfReason)) { shelfB = shelf; bestFb = shelf; }
                else RecordFailure(null, shelfReason);
            }
            catch (Exception ex) { RecordFailure(null, ex.Message); }
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                int mrAttempts = count > 45 ? 24 : 96;
                var maxRects = FastRectanglePacker.Pack(sources, options, mrAttempts, cancellationToken);
                if (LayoutSafety.ValidateAll(maxRects, out var mrReason))
                {
                    if (bestFb == null || Score(maxRects) + 1e-6 < Score(bestFb))
                        bestFb = maxRects;
                }
                else RecordFailure(null, mrReason);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) { RecordFailure(null, ex.Message); }
            return (ShelfBaseline: shelfB, Fallback: bestFb);
        }, cancellationToken);

        NestingResult? shelfBaseline = null;
        NestingResult? fallback = null;
        int totalParts = parts.Sum(p => p.Quantity);
        if(seedLayout!=null && (seedLayout.Options==realOptions || seedLayout.Options==options) &&
           (seedLayout.TotalCount==count || seedLayout.TotalCount==totalParts) && LayoutSafety.ValidateAll(seedLayout,out _) &&
           seedLayout.Sheets.Count>=1 &&
           seedLayout.Sheets.All(s=>s.Placements.All(p=>
               PlacementGeometry.PlacedCutBounds(p).MaxX
                   <=options.SheetWidthMm-options.MarginMm+1e-6)))
        {
            fallback=WithOptions(seedLayout,options);
        }
        NestingResult? best=fallback;
        double EffectiveScore(NestingResult? r)
            => r==null?double.PositiveInfinity:NestingQuality.EffectiveScore(WithOptions(r,options));
        double bestScore=EffectiveScore(best);
        double polishReserve=!skipPolish && settings.TimeLimitSeconds>=12
            ?Math.Clamp(settings.TimeLimitSeconds*0.12,1.8,8.0):0.0;
        double globalRemSec = globalSw != null && globalDeadlineSec.HasValue
            ? Math.Max(0.0, globalDeadlineSec.Value - globalSw.Elapsed.TotalSeconds)
            : settings.TimeLimitSeconds;
        double effectiveBudget = globalSw != null && globalDeadlineSec.HasValue
            ? Math.Min(settings.TimeLimitSeconds, stopwatch.Elapsed.TotalSeconds + globalRemSec)
            : settings.TimeLimitSeconds;
        double minSearchFloor = globalSw != null && globalDeadlineSec.HasValue ? 0.20 : 1.0;
        double searchLimit = Math.Max(minSearchFloor, effectiveBudget - polishReserve);
        double materialImproveEps = Math.Max(1000.0, options.SheetWidthMm * options.SheetHeightMm * 0.005);
        double plateauWindowSec = Math.Clamp(searchLimit * 0.14, 1.4, settings.TimeLimitSeconds >= 45 ? 7.5 : 3.2);
        double lastImproveSec = stopwatch.Elapsed.TotalSeconds;
        int staleStages = 0;
        int attempt = 0;
        bool plateauTriggered = false;
        bool pocket1Ran = false;
        bool changedSincePocket1 = false;
        bool rasterRan = false;
        bool rasterFoundBest = false;
        bool ranDteInCore = false;
        void RecordStage(bool improved, int prevSheets, double prevScore, NestingResult? current)
        {
            bool materialGain = improved && current != null &&
                (current.Sheets.Count < prevSheets || (prevScore - bestScore) >= materialImproveEps);
            if (materialGain)
            {
                lastImproveSec = stopwatch.Elapsed.TotalSeconds;
                staleStages = 0;
                changedSincePocket1 = true;
            }
            else
            {
                staleStages++;
            }
        }
        bool CheckPlateauReached()
        {
            int minStale = 2;
            if (settings.TimeLimitSeconds < 12 || best == null || staleStages < minStale)
                return false;
            double stagnant = stopwatch.Elapsed.TotalSeconds - lastImproveSec;
            if (stagnant < plateauWindowSec)
                return false;
            if (!plateauTriggered)
            {
                plateauTriggered = true;
                report?.Invoke(new IrregularNestingProgress(attempt, settings.Trials, best.Sheets.Count,
                    Math.Round(totalArea / (Math.Max(1, best.Sheets.Count) * options.SheetWidthMm * options.SheetHeightMm) * 100, 2),
                    CoreLoc.T($"Плато уплотнения ({stagnant:0.#} с без улучшений) — переход к доводке",
                              $"Compaction plateau ({stagnant:0.#}s without gain) — finishing polish")));
            }
            return true;
        }
        bool hasConcaveOrHollow=instances.Any(i=>i.CavityAreaMm2>i.Area*0.08);
        double nfpTrialReserve=(count<=180 && settings.Trials>=2 && searchLimit>=4.0)
            ?Math.Clamp(searchLimit*(hasConcaveOrHollow?0.22:0.12),1.5,14.0)
            :0.0;
        double preNfpLimit=Math.Max(minSearchFloor,searchLimit-nfpTrialReserve);
        var sharedNfpCache=new ConcurrentDictionary<(NestingShape,NestingShape,long),NestPoint[]>();

        try
        {
        // Sheet-by-sheet maximal box-packing runs first on multi-part jobs: packs Sheet 1 to
        // exhaustion ("не продохнуть"), reports Sheet 1 live, then packs Sheet 2 from remaining pool, etc.
        NestingResult? rasterLayout = null;
        int rasterTrialsDone = 0;
        bool useBoxSheetBySheetFirst = count >= 8 && seedLayout == null;
        if (useBoxSheetBySheetFirst && stopwatch.Elapsed.TotalSeconds < preNfpLimit - 0.35)
        {
            double sbsCap = count > 80 && preNfpLimit >= 16.0 ? 7.5 : (count > 80 && preNfpLimit >= 8.0 ? 4.5 : 3.2);
            double sbsBudgetSec = Math.Clamp(preNfpLimit * 0.38, 1.0, sbsCap);
            sbsBudgetSec = Math.Min(sbsBudgetSec, Math.Max(0.20, preNfpLimit - stopwatch.Elapsed.TotalSeconds - 0.15));
            double sheetArea = options.SheetWidthMm * options.SheetHeightMm;
            var (sbsLayout, sbsRan) = RasterBitmaskPacker.PackSheetBySheet(
                sources, options, settings.RotationStepDegrees,
                TimeSpan.FromSeconds(sbsBudgetSec), cancellationToken,
                onSheetCommitted: (partial, sheetNum, remInBox, placedTotal) =>
                {
                    var safePartial = SafePreview(partial);
                    if (safePartial == null) return;
                    double filledArea = 0;
                    foreach (var sh in safePartial.Sheets)
                        foreach (var pl in sh.Placements)
                            filledArea += NestingPolygonGeometry.Build(pl.Part, 0, false).MaterialAreaMm2;
                    double utilSoFar = Math.Round(filledArea / Math.Max(1.0, sheetNum * sheetArea) * 100, 2);
                    string msg = remInBox > 0
                        ? CoreLoc.T($"Лист {sheetNum} заполнен ({placedTotal}/{count} дет., в ящике: {remInBox})",
                                    $"Sheet {sheetNum} filled ({placedTotal}/{count} pcs, left in pool: {remInBox})")
                        : CoreLoc.T($"Лист {sheetNum} (финальный): все {placedTotal} дет. разложены",
                                    $"Sheet {sheetNum} (final): all {placedTotal} pcs placed");
                    report?.Invoke(new IrregularNestingProgress(attempt + sheetNum, 0, sheetNum, utilSoFar, msg, safePartial));
                });
            rasterLayout = sbsLayout;
            rasterTrialsDone += sbsRan;
            rasterRan = rasterTrialsDone > 0;
            attempt += sbsRan;
        }

        if (count >= 2 && stopwatch.Elapsed.TotalSeconds < preNfpLimit - 0.50 &&
            (rasterLayout == null || (rasterLayout.Sheets.Count > 1 && settings.TimeLimitSeconds >= 12)))
        {
            double rasterBudgetSec = rasterLayout == null
                ? Math.Clamp(preNfpLimit * 0.38, 0.8, count <= 24 ? 1.4 : 3.5)
                : Math.Clamp((preNfpLimit - stopwatch.Elapsed.TotalSeconds) * 0.22, 0.8, 2.2);
            rasterBudgetSec = Math.Min(rasterBudgetSec, Math.Max(0.20, preNfpLimit - stopwatch.Elapsed.TotalSeconds - 0.15));
            int coarseTrials = Math.Clamp(settings.Trials * 3, 12, count > 80 ? 18 : 22);
            int fineTrials = count > 24 && rasterLayout == null ? 6 : 0;
            var (msLayout, msRan) = RasterBitmaskPacker.PackPortfolio(
                sources, options, settings.RotationStepDegrees,
                TimeSpan.FromSeconds(rasterBudgetSec), cancellationToken, coarseTrials, fineTrials);
            rasterRan = rasterRan || msRan > 0;
            attempt += msRan;
            if (msLayout != null &&
                (rasterLayout == null || msLayout.Sheets.Count < rasterLayout.Sheets.Count ||
                 (msLayout.Sheets.Count == rasterLayout.Sheets.Count && EffectiveScore(msLayout) + 1e-6 < EffectiveScore(rasterLayout))))
            {
                rasterLayout = msLayout;
            }
        }

        var (bgShelfBaseline, bgFallback) = baselineTask.GetAwaiter().GetResult();
        shelfBaseline = bgShelfBaseline;
        if (bgFallback != null && (fallback == null || Score(bgFallback) + 1e-6 < Score(fallback)))
            fallback = bgFallback;
        // Do not flash multi-sheet Shelf fallback onto the UI when progressive box-packing is running;
        // only fall back to it silently or when raster did not produce a valid layout.
        if (fallback != null && (best == null || EffectiveScore(fallback) + 1e-6 < bestScore))
        {
            best = fallback;
            bestScore = EffectiveScore(best);
            if (rasterLayout == null && !useBoxSheetBySheetFirst)
            {
                report?.Invoke(new IrregularNestingProgress(0,0,best.Sheets.Count,
                    totalArea/(Math.Max(1,best.Sheets.Count)*options.SheetWidthMm*options.SheetHeightMm)*100,
                    CoreLoc.T($"Стартовый расклад: {best.Sheets.Count} лист(ов)",$"Initial layout: {best.Sheets.Count} sheet(s)"),
                    SafePreview(best)));
            }
        }
        {
            int prevRSh = best?.Sheets.Count ?? int.MaxValue;
            double prevRSc = bestScore;
            if (rasterLayout != null &&
                (best == null || rasterLayout.Sheets.Count < best.Sheets.Count ||
                 (rasterLayout.Sheets.Count == best.Sheets.Count && EffectiveScore(rasterLayout) + 1e-6 < bestScore)))
            {
                best = rasterLayout;
                bestScore = EffectiveScore(best);
                rasterFoundBest = true;
                RecordStage(true, prevRSh, prevRSc, best);
                report?.Invoke(new IrregularNestingProgress(
                    attempt, 0, best.Sheets.Count,
                    totalArea / (Math.Max(1, best.Sheets.Count) * options.SheetWidthMm * options.SheetHeightMm) * 100,
                    CoreLoc.T($"Растровый контурный поиск: {best.Sheets.Count} лист(ов)", $"Raster contour search: {best.Sheets.Count} sheet(s)"),
                    SafePreview(best)));
            }
        }

        // Big-Parts-First contour skeleton: pack largest concave parts first using
        // real NFP contours & inter-part voids, then fill medium/small parts.
        if(count>=4 && settings.TimeLimitSeconds>=6 && preNfpLimit-stopwatch.Elapsed.TotalSeconds>=1.2 &&
           !(rasterFoundBest && (best!.Sheets.Count == 1 || count > 48)))
        {
            double availSkel=Math.Max(0.8,preNfpLimit-stopwatch.Elapsed.TotalSeconds-0.4);
            double skelSeconds=Math.Min(Math.Clamp(preNfpLimit*0.24,1.5,8.0),availSkel);
            var skel=SkeletonContourPacker.TryPack(
                sources,options,TimeSpan.FromSeconds(skelSeconds),
                rotationStep:settings.RotationStepDegrees,
                report:msg=>report?.Invoke(new IrregularNestingProgress(
                    0,0,best?.Sheets.Count??0,
                    best!=null?totalArea/(Math.Max(1,best.Sheets.Count)*options.SheetWidthMm*options.SheetHeightMm)*100:0,
                    msg)),
                cancellationToken:cancellationToken);
            int prevSkelSh = best?.Sheets.Count ?? int.MaxValue;
            double prevSkelSc = bestScore;
            bool skelImproved = skel != null && EffectiveScore(skel) + 1e-6 < bestScore;
            if(skelImproved)
            {
                best=skel!;
                bestScore=EffectiveScore(best);
                report?.Invoke(new IrregularNestingProgress(
                    0,0,best.Sheets.Count,
                    totalArea/(Math.Max(1,best.Sheets.Count)*options.SheetWidthMm*options.SheetHeightMm)*100,
                    CoreLoc.T($"Крупно-контурный расклад: {best.Sheets.Count} листов",$"Macro-contour layout: {best.Sheets.Count} sheet(s)"),
                    SafePreview(best)));
            }
            RecordStage(skelImproved, prevSkelSh, prevSkelSc, best);
        }
        // Exact-contour improvement runs before GA/ALNS so internal cutouts get populated early.
        if(best!=null && count>=2 &&
           settings.TimeLimitSeconds>=10 && !CheckPlateauReached())
        {
            double available=preNfpLimit-stopwatch.Elapsed.TotalSeconds;
            double pocketCap=rasterFoundBest ? Math.Min(1.2, Math.Max(0.8, preNfpLimit * 0.10)) : Math.Max(12, preNfpLimit * 0.14);
            double pocketSeconds=Math.Min(pocketCap,Math.Max(0.8,available*.21));
            if(available>pocketSeconds+.4)
            {
                var pockets=ContourPocketRefiner.Refine(best,
                    TimeSpan.FromSeconds(pocketSeconds),
                    rotationStep:settings.RotationStepDegrees,
                    message=>report?.Invoke(new IrregularNestingProgress(
                        0,0,best.Sheets.Count,totalArea/(Math.Max(1,best.Sheets.Count)*options.SheetWidthMm*options.SheetHeightMm)*100,
                        CoreLoc.T("Контурные вложения: ","Contour pockets: ")+message)),
                    cancellationToken);
                int prevPSh = best.Sheets.Count;
                double prevPSc = bestScore;
                double pScore=EffectiveScore(pockets.Layout);
                bool pImproved = pScore + 1e-6 < bestScore;
                if(pImproved)
                {
                    best=pockets.Layout;
                    bestScore=pScore;
                    double remSqM=NestingQuality.Measure(best).LargestCleanEdgeRemnantMm2/1e6;
                    report?.Invoke(new IrregularNestingProgress(
                        pockets.Evaluations,0,best.Sheets.Count,totalArea/
                        (Math.Max(1,best.Sheets.Count)*options.SheetWidthMm*options.SheetHeightMm)*100,
                        CoreLoc.T(
                            $"Вложений в отверстия: {pockets.InsideHoles}, перемещений: {pockets.Moves}; полезный остаток {remSqM:0.###} м²",
                            $"Hole placements: {pockets.InsideHoles}, moves: {pockets.Moves}; usable remnant {remSqM:0.###} m²"),
                        SafePreview(best)));
                }
                RecordStage(pImproved, prevPSh, prevPSc, best);
                pocket1Ran = true;
                changedSincePocket1 = false;
            }
        }
        if (best != null && hasConcaveOrHollow && count >= 3 && settings.TimeLimitSeconds >= 6 &&
            !CheckPlateauReached() && preNfpLimit - stopwatch.Elapsed.TotalSeconds >= 0.6)
        {
            double holeCoreSec = Math.Clamp((preNfpLimit - stopwatch.Elapsed.TotalSeconds) * 0.15, 0.25, 0.9);
            var holedCore = FrameHolePacker.TryPackHoles(
                best,
                settings.RotationStepDegrees,
                TimeSpan.FromSeconds(holeCoreSec),
                msg => report?.Invoke(new IrregularNestingProgress(attempt, 0, best.Sheets.Count,
                    totalArea / (Math.Max(1, best.Sheets.Count) * options.SheetWidthMm * options.SheetHeightMm) * 100, msg)),
                cancellationToken);
            if (!ReferenceEquals(holedCore, best) && LayoutSafety.ValidateAll(holedCore, out _))
            {
                int prevHSh = best.Sheets.Count;
                double prevHSc = bestScore;
                double hScore = EffectiveScore(holedCore);
                bool hImproved = holedCore.Sheets.Count < best.Sheets.Count || hScore + 1e-6 < bestScore;
                if (hImproved)
                {
                    best = holedCore;
                    bestScore = hScore;
                    changedSincePocket1 = true;
                    report?.Invoke(new IrregularNestingProgress(attempt, 0, best.Sheets.Count,
                        totalArea / (Math.Max(1, best.Sheets.Count) * realOptions.SheetWidthMm * realOptions.SheetHeightMm) * 100,
                        CoreLoc.T("Упаковка деталей в окна рамок улучшена", "Frame-hole packing improved"),
                        SafePreview(best)));
                }
                RecordStage(hImproved, prevHSh, prevHSc, best);
            }
        }
        if(best!=null && count>=6 && settings.TimeLimitSeconds>=10 && !CheckPlateauReached())
        {
            double migrateReserve=best.Sheets.Count>1
                ?Math.Clamp(preNfpLimit*0.25,2.0,20.0):0;
            // Use a bounded fraction for GA, and keep an independent budget
            // for genuinely adaptive, partially frozen-layout ALNS.
            double gaBudgetCap=Math.Max(0,preNfpLimit-stopwatch.Elapsed.TotalSeconds-migrateReserve);
            double gaCap=rasterFoundBest && settings.TimeLimitSeconds<=30 ? 1.2 : Math.Max(10,preNfpLimit*0.20);
            double gaSeconds=Math.Min(gaCap,Math.Max(0,gaBudgetCap*.30));
            if(gaSeconds>=0.9 && stopwatch.Elapsed.TotalSeconds+gaSeconds<
               preNfpLimit-migrateReserve)
            {
                var instLookup=new Dictionary<PartDefinition,Dictionary<int,Instance>>(ReferenceEqualityComparer.Instance);
                foreach(var inst in instances)
                {
                    if(!instLookup.TryGetValue(inst.Part,out var m))
                        instLookup[inst.Part]=m=new Dictionary<int,Instance>();
                    m[inst.InstanceIndex]=inst;
                }
                var rasterSeqEval=count>20
                    ? new RasterBitmaskPacker.SequenceEvaluator(sources,options,settings.RotationStepDegrees)
                    : null;
                NestingResult? GaContourEvaluate(
                    IReadOnlyList<(PartDefinition Part,int Instance,double Angle,bool Mirrored)> genes,
                    TimeSpan evalBudget)
                {
                    if(rasterSeqEval!=null)
                        return rasterSeqEval.Evaluate(genes,evalBudget,cancellationToken);
                    var seq=new List<Instance>(genes.Count);
                    var pref=new Dictionary<PartDefinition,Dictionary<int,(double Angle,bool Mirrored)>>(ReferenceEqualityComparer.Instance);
                    foreach(var g in genes)
                    {
                        if(instLookup.TryGetValue(g.Part,out var m) && m.TryGetValue(g.Instance,out var inst))
                            seq.Add(inst);
                        if(!pref.TryGetValue(g.Part,out var pm))
                            pref[g.Part]=pm=new Dictionary<int,(double,bool)>();
                        pm[g.Instance]=(g.Angle,g.Mirrored);
                    }
                    if(seq.Count!=instances.Length)return null;
                    double evalStart=stopwatch.Elapsed.TotalSeconds;
                    double nfpDeadline=Math.Min(preNfpLimit,evalStart+evalBudget.TotalSeconds*0.75);
                    var laid=TryLayout(seq.ToArray(),GetShape,angles,options,settings,
                        stopwatch,cancellationToken,nfpDeadline,sharedNfpCache,pref);
                    if(laid==null)return null;
                    double remForPocket=Math.Min(evalStart+evalBudget.TotalSeconds,preNfpLimit)-stopwatch.Elapsed.TotalSeconds;
                    if(remForPocket>=0.15)
                    {
                        try
                        {
                            var refined=ContourPocketRefiner.Refine(laid,TimeSpan.FromSeconds(remForPocket),
                                rotationStep:settings.RotationStepDegrees,null,cancellationToken);
                            laid=refined.Layout;
                        }
                        catch(OperationCanceledException){throw;}
                        catch { }
                    }
                    return laid;
                }

                var global=GlobalNestingSearch.Refine(sources,options,best,
                    TimeSpan.FromSeconds(gaSeconds),
                    p=>report?.Invoke(new IrregularNestingProgress(p.Evaluated,0,
                        p.Sheets,totalArea/(Math.Max(1,p.Sheets)*
                            options.SheetWidthMm*options.SheetHeightMm)*100,
                        CoreLoc.T(
                            $"GA: {p.Evaluated} перестановок, остаток {p.LargestRemnantMm2/1e6:0.###} м²",
                            $"GA: {p.Evaluated} evaluations, remnant {p.LargestRemnantMm2/1e6:0.###} m²"))),
                    cancellationToken,
                    rotationStep:settings.RotationStepDegrees,
                    contourEvaluator:GaContourEvaluate);
                attempt+=global.Evaluated;
                int prevGSh = best.Sheets.Count;
                double prevGSc = bestScore;
                double gScore=EffectiveScore(global.Layout);
                bool gImproved = gScore + 1e-6 < bestScore;
                if(gImproved)
                {
                    best=global.Layout;
                    bestScore=gScore;
                    report?.Invoke(new IrregularNestingProgress(attempt,0,best.Sheets.Count,
                        totalArea/(Math.Max(1,best.Sheets.Count)*realOptions.SheetWidthMm*realOptions.SheetHeightMm)*100,
                        CoreLoc.T($"GA улучшил раскладку: {best.Sheets.Count} лист(ов)",$"GA improved layout: {best.Sheets.Count} sheet(s)"),
                        SafePreview(best)));
                }
                RecordStage(gImproved, prevGSh, prevGSc, best);
            }
            double remaining=Math.Max(0,preNfpLimit-
                stopwatch.Elapsed.TotalSeconds-migrateReserve);
            // Reserve time for grouped contour repairs after GA and ALNS.
            double pocketReserve=Math.Min(Math.Max(7,remaining*0.18),Math.Max(1.2,remaining*.22));
            double groupReserve=best?.Sheets.Count==1?
                Math.Min(Math.Max(10,remaining*0.20),Math.Max(1.5,remaining*.20)):0;
            double alnsCap=rasterFoundBest && settings.TimeLimitSeconds<=30 ? 1.5 : Math.Max(16,preNfpLimit*0.28);
            double alnsSeconds=Math.Min(alnsCap,
                Math.Max(0,remaining-pocketReserve-groupReserve)*
                (best?.Sheets.Count==1?.95:.75));
            if(alnsSeconds>.2 && best!=null && !CheckPlateauReached())
            {
                var alns=AdaptiveAlnsSearch.Refine(sources,options,best,
                    TimeSpan.FromSeconds(alnsSeconds),
                    p=>report?.Invoke(new IrregularNestingProgress(p.Iterations,0,
                        p.Sheets,totalArea/(Math.Max(1,p.Sheets)*
                            options.SheetWidthMm*options.SheetHeightMm)*100,
                        CoreLoc.T(
                            $"ALNS: {p.Iterations} перестроек, улучшений {p.Improvements}, остаток {p.LargestCleanRemnantMm2/1e6:0.###} м²",
                            $"ALNS: {p.Iterations} iterations, improvements {p.Improvements}, remnant {p.LargestCleanRemnantMm2/1e6:0.###} m²"),
                        SafePreview(p.Layout))),
                    cancellationToken,
                    rotationStep:settings.RotationStepDegrees);
                attempt+=alns.Iterations;
                int prevASh = best.Sheets.Count;
                double prevASc = bestScore;
                double aScore=EffectiveScore(alns.Layout);
                bool aImproved = aScore + 1e-6 < bestScore;
                if(aImproved)
                {
                    best=alns.Layout;
                    bestScore=aScore;
                }
                RecordStage(aImproved, prevASh, prevASc, best);
            }
        }
        // Recheck holes after GA/ALNS: sequence changes can unlock more
        // contour-compatible placements even if a pocket pass already ran.
        if(best!=null && count>=2 &&
           settings.TimeLimitSeconds>=10 &&
           !(pocket1Ran && !changedSincePocket1) &&
           !CheckPlateauReached())
        {
            double remaining=preNfpLimit-stopwatch.Elapsed.TotalSeconds;
            if(remaining>1.5)
            {
                double p2Cap = (rasterFoundBest && settings.TimeLimitSeconds <= 30) ? 1.2 : 9.0;
                var pockets=ContourPocketRefiner.Refine(best,
                    TimeSpan.FromSeconds(Math.Min(p2Cap,Math.Max(1.0,remaining*.35))),
                    rotationStep:settings.RotationStepDegrees,
                    message=>report?.Invoke(new IrregularNestingProgress(
                        0,0,best.Sheets.Count,totalArea/
                        (Math.Max(1,best.Sheets.Count)*options.SheetWidthMm*options.SheetHeightMm)*100,
                        CoreLoc.T("Повторное контурное переуплотнение: ","Second-pass contour compaction: ")+message)),
                    cancellationToken);
                attempt+=pockets.Evaluations;
                int prevP2Sh = best.Sheets.Count;
                double prevP2Sc = bestScore;
                double pScore=EffectiveScore(pockets.Layout);
                bool p2Improved = pScore + 1e-6 < bestScore;
                if(p2Improved)
                {
                    best=pockets.Layout;
                    bestScore=pScore;
                }
                RecordStage(p2Improved, prevP2Sh, prevP2Sc, best);
            }
        }
        // Destroy/rebuild actual groups including pieces already nested in
        // other CUT contours. This can exchange occupants of the same opening
        // instead of stopping after the first individually feasible placement.
        if(best!=null && count>=3 &&
           settings.TimeLimitSeconds>=10 &&
           !CheckPlateauReached())
        {
            double remaining=preNfpLimit-stopwatch.Elapsed.TotalSeconds;
            if(remaining>1.0)
            {
                double grpCap = (rasterFoundBest && settings.TimeLimitSeconds <= 30) ? 1.0 : 12.0;
                var group=ContourGroupSearch.Refine(best,
                    TimeSpan.FromSeconds(Math.Min(grpCap,remaining*.55)),
                    rotationStep:settings.RotationStepDegrees,
                    report:message=>report?.Invoke(new IrregularNestingProgress(
                        0,0,best.Sheets.Count,totalArea/(Math.Max(1,best.Sheets.Count)*options.SheetWidthMm*options.SheetHeightMm)*100,
                        CoreLoc.T("Групповая контурная перестройка: ","Group contour search: ")+message)),
                    cancellationToken:cancellationToken);
                attempt+=group.CandidateChecks;
                int prevGrpSh = best.Sheets.Count;
                double prevGrpSc = bestScore;
                double grpScore=EffectiveScore(group.Layout);
                bool grpImproved = grpScore + 1e-6 < bestScore;
                if(grpImproved)
                {
                    best=group.Layout;
                    bestScore=grpScore;
                    report?.Invoke(new IrregularNestingProgress(attempt,0,best.Sheets.Count,
                        totalArea/(Math.Max(1,best.Sheets.Count)*realOptions.SheetWidthMm*realOptions.SheetHeightMm)*100,
                        CoreLoc.T($"Групповая перестройка: {best.Sheets.Count} лист(ов)",$"Group search: {best.Sheets.Count} sheet(s)"),
                        SafePreview(best)));
                }
                RecordStage(grpImproved, prevGrpSh, prevGrpSc, best);
            }
        }
        // Cross-sheet contour merge & migration: when the search needed 2+ sheets,
        // first try a full merge to 1 sheet (when 2 sheets); if still 2+ sheets,
        // migrate parts from later sheets into pockets of earlier sheets and
        // re-compact donor sheets. Keep at least a minimum slice for multi-start NFP.
        double multiSheetLimit = Math.Max(preNfpLimit, searchLimit - Math.Min(nfpTrialReserve, 3.0));
        if(best!=null&&best.Sheets.Count>1&&settings.TimeLimitSeconds>=5)
        {
            double mergeSeconds=Math.Max(0.0, multiSheetLimit-stopwatch.Elapsed.TotalSeconds);
            if(plateauTriggered && mergeSeconds<1.5)
                mergeSeconds=Math.Clamp(effectiveBudget-stopwatch.Elapsed.TotalSeconds-0.5, 0.0, 4.0);
            if(mergeSeconds>1)
            {
                if(!plateauTriggered && best.Sheets.Count==2 && best.Sheets[1].Placements.Count<=18)
                {
                    var merge=ContourPocketRefiner.TryMergeToFirstSheet(best,
                        TimeSpan.FromSeconds(Math.Min(12,mergeSeconds*.4)),
                        rotationStep:settings.RotationStepDegrees,
                        report:message=>report?.Invoke(new IrregularNestingProgress(
                            0,0,best.Sheets.Count,
                            totalArea/(realOptions.SheetWidthMm*realOptions.SheetHeightMm)*100,
                            CoreLoc.T("Слияние листов по контурам: ","Contour sheet merge: ")+message)),
                        cancellationToken);
                    attempt+=merge.Evaluations;
                    int prevMSh = best.Sheets.Count;
                    double prevMSc = bestScore;
                    bool mImproved = merge.MergedToOne &&
                       (merge.Layout.Sheets.Count < best.Sheets.Count ||
                        (merge.Layout.Sheets.Count == best.Sheets.Count && EffectiveScore(merge.Layout)+1e-6<bestScore));
                    if(mImproved)
                    {
                        best=merge.Layout;
                        bestScore=EffectiveScore(best);
                        report?.Invoke(new IrregularNestingProgress(0,0,1,
                            totalArea/(realOptions.SheetWidthMm*realOptions.SheetHeightMm)*100,
                            CoreLoc.T($"Листы слиты в один через контурные зацепы: {merge.Merged} деталей",$"Sheets merged into 1 via contour pockets: {merge.Merged} parts")));
                    }
                    RecordStage(mImproved, prevMSh, prevMSc, best);
                }
                if(best.Sheets.Count>1)
                {
                    double remMig=Math.Max(mergeSeconds,multiSheetLimit-stopwatch.Elapsed.TotalSeconds);
                    double migCap=plateauTriggered ? 3.5 : 15.0;
                    var migrated=ContourPocketRefiner.MigrateAcrossSheets(best,
                        TimeSpan.FromSeconds(Math.Min(migCap,Math.Max(0.8,remMig*.65))),
                        rotationStep:settings.RotationStepDegrees,
                        report:message=>report?.Invoke(new IrregularNestingProgress(
                            0,0,best.Sheets.Count,
                            totalArea/(Math.Max(1,best.Sheets.Count)*realOptions.SheetWidthMm*realOptions.SheetHeightMm)*100,
                            CoreLoc.T("Межлистовая миграция в карманы: ","Cross-sheet pocket migration: ")+message)),
                        cancellationToken);
                    attempt+=migrated.Evaluations;
                    if(migrated.Merged>0)
                    {
                        var candidate=migrated.Layout;
                        // Repack remaining sparse donor sheets so leftover parts compact
                        // toward the left edge and expose cavities for pocket refinement.
                        RepackDonorSheetsIfBetter(candidate,options,stopwatch,multiSheetLimit,cancellationToken);
                        if(candidate.Sheets.Count>2 && stopwatch.Elapsed.TotalSeconds<multiSheetLimit-1.0)
                        {
                            var pass2=ContourPocketRefiner.MigrateAcrossSheets(candidate,
                                TimeSpan.FromSeconds(2.0),rotationStep:settings.RotationStepDegrees,null,cancellationToken);
                            if(pass2.Merged>0)
                            {
                                candidate=pass2.Layout;
                                RepackDonorSheetsIfBetter(candidate,options,stopwatch,multiSheetLimit,cancellationToken);
                            }
                        }
                        // Re-compact sheets after parts moved into earlier cavities
                        double remComp=multiSheetLimit-stopwatch.Elapsed.TotalSeconds;
                        if(remComp>0.5)
                        {
                        var compacted=ContourPocketRefiner.Refine(candidate,
                            TimeSpan.FromSeconds(Math.Min(6,remComp)),
                            rotationStep:settings.RotationStepDegrees,null,cancellationToken);
                        attempt+=compacted.Evaluations;
                        candidate=compacted.Layout;
                        }
                        int prevMigSh = best.Sheets.Count;
                        double prevMigSc = bestScore;
                        double migCandScore=EffectiveScore(candidate);
                        bool migImproved = migCandScore+1e-6<bestScore;
                        if(migImproved)
                        {
                            best=candidate;
                            bestScore=migCandScore;
                            report?.Invoke(new IrregularNestingProgress(attempt,0,best.Sheets.Count,
                                totalArea/(Math.Max(1,best.Sheets.Count)*realOptions.SheetWidthMm*realOptions.SheetHeightMm)*100,
                                CoreLoc.T($"Перенесено в карманы с последующих листов: {migrated.Merged} деталей",$"Migrated into pockets from later sheets: {migrated.Merged} parts"),
                                SafePreview(best)));
                        }
                        RecordStage(migImproved, prevMigSh, prevMigSc, best);
                    }
                    else
                    {
                        RecordStage(false, best.Sheets.Count, bestScore, best);
                    }
                }
                // Distributed trailing-sheet elimination: distribute 1..28 trailing parts
                // across ALL earlier sheets via gravity defragmentation, exact Clipper2 free
                // regions, NFP zipper interlocking, oblique fills (<90°), and 1-step eviction.
                double remDist=multiSheetLimit-stopwatch.Elapsed.TotalSeconds;
                if(plateauTriggered && remDist<1.5)
                    remDist=Math.Clamp(effectiveBudget-stopwatch.Elapsed.TotalSeconds-0.5, 0.0, 4.5);
                if(best!=null&&best.Sheets.Count>1&&remDist>1.5 && !cancellationToken.IsCancellationRequested)
                {
                    ranDteInCore=true;
                    double dteCap=plateauTriggered ? 4.5 : 12.0;
                    var distLayout=DistributedTailEliminator.TryEliminateTrailingSheet(
                        best,
                        TimeSpan.FromSeconds(Math.Clamp(remDist*0.45,1.5,dteCap)),
                        rotationStep:settings.RotationStepDegrees,
                        report:msg=>report?.Invoke(new IrregularNestingProgress(
                            attempt,0,best.Sheets.Count,
                            totalArea/(Math.Max(1,best.Sheets.Count)*realOptions.SheetWidthMm*realOptions.SheetHeightMm)*100,
                            msg)),
                        cancellationToken:cancellationToken);
                    if(distLayout!=null)
                    {
                        int prevDSh = best.Sheets.Count;
                        double prevDSc = bestScore;
                        double distScore=EffectiveScore(distLayout);
                        bool distImproved = distLayout.Sheets.Count<best.Sheets.Count||distScore+1e-6<bestScore;
                        if(distImproved)
                        {
                            best=distLayout;
                            bestScore=distScore;
                            report?.Invoke(new IrregularNestingProgress(attempt,0,best.Sheets.Count,
                                totalArea/(Math.Max(1,best.Sheets.Count)*realOptions.SheetWidthMm*realOptions.SheetHeightMm)*100,
                                CoreLoc.T($"Распределённая ликвидация хвоста: {best.Sheets.Count} лист(ов)",$"Distributed tail elimination: {best.Sheets.Count} sheet(s)"),
                                SafePreview(best)));
                        }
                        RecordStage(distImproved, prevDSh, prevDSc, best);
                    }
                    else
                    {
                        RecordStage(false, best.Sheets.Count, bestScore, best);
                    }
                }
                // Cross-sheet pair rebalancer: jointly repack under-filled earlier sheets
                // together with the trailing sheet so earlier sheets reach high density.
                double remReb=multiSheetLimit-stopwatch.Elapsed.TotalSeconds;
                if(best!=null&&best.Sheets.Count>1&&remReb>1.5 && !cancellationToken.IsCancellationRequested &&
                   !CheckPlateauReached())
                {
                    remReb=Math.Clamp(remReb,1.5,14.0);
                    var rebalanced=SheetRebalancer.Rebalance(
                        best,
                        TimeSpan.FromSeconds(remReb),
                        rotationStep:settings.RotationStepDegrees,
                        report:msg=>report?.Invoke(new IrregularNestingProgress(
                            attempt,0,best.Sheets.Count,
                            totalArea/(Math.Max(1,best.Sheets.Count)*realOptions.SheetWidthMm*realOptions.SheetHeightMm)*100,
                            msg)),
                        cancellationToken:cancellationToken);
                    int prevRSh = best.Sheets.Count;
                    double prevRSc = bestScore;
                    double rebScore=EffectiveScore(rebalanced);
                    bool rebImproved = rebalanced.Sheets.Count<best.Sheets.Count||rebScore+1e-6<bestScore;
                    if(rebImproved)
                    {
                        best=rebalanced;
                        bestScore=rebScore;
                        report?.Invoke(new IrregularNestingProgress(attempt,0,best.Sheets.Count,
                            totalArea/(Math.Max(1,best.Sheets.Count)*realOptions.SheetWidthMm*realOptions.SheetHeightMm)*100,
                            CoreLoc.T($"Межлистовой ребаланс: {best.Sheets.Count} лист(ов)",$"Cross-sheet rebalance: {best.Sheets.Count} sheet(s)"),
                            SafePreview(best)));
                    }
                    RecordStage(rebImproved, prevRSh, prevRSc, best);
                }
                // Sparrow-style multi-threaded separation solver: if the trailing sheet
                // only has a few parts left (<= 12), try inserting them into earlier sheets
                // via Guided Local Search overlap resolution across CPU cores.
                double remSparrow=Math.Min(multiSheetLimit, effectiveBudget - 0.3) - stopwatch.Elapsed.TotalSeconds;
                if(best!=null&&best.Sheets.Count>1&&remSparrow>1.2 && !cancellationToken.IsCancellationRequested)
                {
                    remSparrow=Math.Clamp(remSparrow,1.2,20.0);
                    var sparrowLayout=SparrowSeparationSolver.TryEliminateLastSheet(
                        best,
                        TimeSpan.FromSeconds(remSparrow),
                        rotationStep:settings.RotationStepDegrees,
                        report:msg=>report?.Invoke(new IrregularNestingProgress(
                            attempt,0,best.Sheets.Count,
                            totalArea/(Math.Max(1,best.Sheets.Count)*realOptions.SheetWidthMm*realOptions.SheetHeightMm)*100,
                            msg)),
                        cancellationToken:cancellationToken);
                    double spScore=EffectiveScore(sparrowLayout);
                    if(sparrowLayout!=null&&(sparrowLayout.Sheets.Count<best.Sheets.Count||spScore+1e-6<bestScore))
                    {
                        best=sparrowLayout;
                        bestScore=spScore;
                        report?.Invoke(new IrregularNestingProgress(attempt,0,best.Sheets.Count,
                            totalArea/(Math.Max(1,best.Sheets.Count)*realOptions.SheetWidthMm*realOptions.SheetHeightMm)*100,
                            CoreLoc.T($"Sparrow-уплотнение: последний лист ликвидирован, осталось листов: {best.Sheets.Count}",$"Sparrow compaction: trailing sheet eliminated, sheets remaining: {best.Sheets.Count}"),
                            SafePreview(best)));
                    }
                }
            }
        }
        // Full Multi-Start NFP search runs regardless of whether an earlier stage
        // already fit onto 1 sheet: diverse deduplicated sequences + angle shifts
        // explore alternative contour packings within the remaining searchLimit budget.
        var multiStartTrials = BuildMultiStartTrials(instances, best, angles, settings.Trials, count <= 180);
        int trialCount = multiStartTrials.Count;
        bool shouldRunMultiStart = trialCount > 0 && (best == null || best.Sheets.Count > 1 || (count <= 180 && settings.Trials >= 2));
        if (shouldRunMultiStart && best != null && CheckPlateauReached())
            shouldRunMultiStart = false;
        if (shouldRunMultiStart && rasterRan && best != null &&
            (count > 24 || best.Sheets.Count == 1) &&
            (best.Sheets.Count == 1 || best.Sheets[^1].Placements.Count > 12 || settings.TimeLimitSeconds <= 30))
            shouldRunMultiStart = false;
        if(shouldRunMultiStart && trialCount>=2 && stopwatch.Elapsed.TotalSeconds<searchLimit)
        {
            report?.Invoke(new IrregularNestingProgress(attempt,trialCount,
                best?.Sheets.Count??0,
                best!=null?Math.Round(totalArea/(Math.Max(1,best.Sheets.Count)*options.SheetWidthMm*options.SheetHeightMm)*100,2):0,
                CoreLoc.T($"Multi-Start NFP: проверка {trialCount} контурных стратегий...",$"Multi-Start NFP: testing {trialCount} contour strategies...")));
            var trialResults=new NestingResult?[trialCount];
            int dop=Math.Clamp(Environment.ProcessorCount-1,1,Math.Min(4,trialCount));
            Parallel.For(0,trialCount,new ParallelOptions{CancellationToken=cancellationToken,MaxDegreeOfParallelism=dop},trial=>
            {
                if(stopwatch.Elapsed.TotalSeconds>=searchLimit && (Volatile.Read(ref attempt)>0 || best!=null))return;
                Interlocked.Increment(ref attempt);
                var (ordered, trialAngles) = multiStartTrials[trial];
                var tl=TryLayout(ordered,GetShape,trialAngles,options,settings,stopwatch,cancellationToken,searchLimit,sharedNfpCache,onFailure:RecordFailure);
                if(tl!=null)
                {
                    if(LayoutSafety.ValidateAll(tl,out var valReason))
                        trialResults[trial]=tl;
                    else
                        RecordFailure(null, valReason);
                }
            });
            for(int t=0;t<trialCount;t++)
            {
                var tl=trialResults[t];
                if(tl==null)continue;
                if(best!=null && tl.Sheets.Count>best.Sheets.Count)continue;
                double sc=EffectiveScore(tl);
                if(best==null || tl.Sheets.Count<best.Sheets.Count || sc+1e-6<bestScore){best=tl;bestScore=sc;}
            }
            if(best!=null)
                report?.Invoke(new IrregularNestingProgress(attempt,trialCount,
                    best.Sheets.Count,Math.Round(totalArea/(best.Sheets.Count*
                    options.SheetWidthMm*options.SheetHeightMm)*100,2),
                    CoreLoc.T($"Попытка {attempt}: {best.Sheets.Count} листов",$"Trial {attempt}: {best.Sheets.Count} sheet(s)"),
                    SafePreview(best)));
        }
        else if(shouldRunMultiStart && (stopwatch.Elapsed.TotalSeconds<searchLimit || best==null))
        {
            for(int trial=0;trial<trialCount;trial++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if(stopwatch.Elapsed.TotalSeconds>=searchLimit && (attempt>0 || best!=null))break;
                attempt++;
                var (ordered, trialAngles) = multiStartTrials[trial];
                var trialLayout=TryLayout(ordered,GetShape,trialAngles,options,settings,
                    stopwatch,cancellationToken,searchLimit,sharedNfpCache,onFailure:RecordFailure);
                if(Environment.GetEnvironmentVariable("CONSYSTO_NEST_DIAG")=="1")
                    Console.Error.WriteLine($"[nest] trial={trial} result={(trialLayout==null?"NULL":trialLayout.Sheets.Count+" sheets score "+Score(trialLayout).ToString("0.0"))} best={bestScore:0.0}");
                if(trialLayout!=null)
                {
                    if(LayoutSafety.ValidateAll(trialLayout,out var valReason))
                    {
                        if(best==null || trialLayout.Sheets.Count<best.Sheets.Count ||
                           (trialLayout.Sheets.Count==best.Sheets.Count && EffectiveScore(trialLayout)+1e-6<bestScore))
                        {
                            best=trialLayout;bestScore=EffectiveScore(trialLayout);
                        }
                    }
                    else
                    {
                        RecordFailure(null, valReason);
                    }
                }
                if(best!=null)
                    report?.Invoke(new IrregularNestingProgress(attempt,trialCount,
                        best.Sheets.Count,Math.Round(totalArea/(best.Sheets.Count*
                        options.SheetWidthMm*options.SheetHeightMm)*100,2),
                        CoreLoc.T($"Попытка {attempt}: {best.Sheets.Count} листов",$"Trial {attempt}: {best.Sheets.Count} sheet(s)"),
                        SafePreview(best)));
            }
        }
        }
        catch (OperationCanceledException)
        {
            if (best != null)
            {
                var snap = SafePreview(best);
                if (snap != null)
                    report?.Invoke(new IrregularNestingProgress(
                        attempt, settings.Trials, snap.Sheets.Count,
                        Math.Round(totalArea / (Math.Max(1, snap.Sheets.Count) * realOptions.SheetWidthMm * realOptions.SheetHeightMm) * 100, 2),
                        CoreLoc.T("Остановка поиска: фиксация лучшей раскладки","Stopping search: keeping best layout"),
                        snap));
            }
            throw;
        }
        if(best==null)
        {
            double uw = Math.Max(0, realOptions.SheetWidthMm - 2 * realOptions.MarginMm);
            double uh = Math.Max(0, realOptions.SheetHeightMm - 2 * realOptions.MarginMm);
            string detail = !string.IsNullOrWhiteSpace(lastFailReason)
                ? "\n\n" + CoreLoc.T("Причина: ", "Reason: ") + lastFailReason
                : "";
            throw new InvalidOperationException(
                CoreLoc.T(
                    $"Не найдена безопасная раскладка для листа {realOptions.SheetWidthMm:0.#}×{realOptions.SheetHeightMm:0.#} мм (рабочая зона {uw:0.#}×{uh:0.#} мм, шаг угла {settings.RotationStepDegrees}°).{detail}",
                    $"No safe layout found for sheet {realOptions.SheetWidthMm:0.#}×{realOptions.SheetHeightMm:0.#} mm (usable area {uw:0.#}×{uh:0.#} mm, rotation step {settings.RotationStepDegrees}°).{detail}"));
        }
        cancellationToken.ThrowIfCancellationRequested();
        var decomposed=PairCompositeBuilder.Decompose(
            WithOptions(best,options),pairs);
        if(!skipPolish && decomposed.Sheets.Count>1 && !cancellationToken.IsCancellationRequested)
        {
            double remLate=effectiveBudget-stopwatch.Elapsed.TotalSeconds;
            if(remLate>=2.5)
            {
                var lateBudget=TimeSpan.FromSeconds(Math.Clamp(remLate-1.2,1.0,6.0));
                var lateLayout=DistributedTailEliminator.TryEliminateTrailingSheet(
                    decomposed,
                    lateBudget,
                    rotationStep:settings.RotationStepDegrees,
                    report:msg=>report?.Invoke(new IrregularNestingProgress(
                        attempt,settings.Trials,decomposed.Sheets.Count,
                        totalArea/(Math.Max(1,decomposed.Sheets.Count)*realOptions.SheetWidthMm*realOptions.SheetHeightMm)*100,
                        msg)),
                    cancellationToken:cancellationToken);
                if(lateLayout!=null &&
                   (lateLayout.Sheets.Count<decomposed.Sheets.Count ||
                    EffectiveScore(lateLayout)+1e-6<EffectiveScore(decomposed)))
                {
                    decomposed=lateLayout;
                    if(decomposed.Sheets.Count<best.Sheets.Count)
                    {
                        best=decomposed;
                        bestScore=EffectiveScore(best);
                    }
                }
            }
        }
        if(!skipPolish)
        {
            var prePolish=SafePreview(best);
            if(prePolish!=null)
                report?.Invoke(new IrregularNestingProgress(attempt,settings.Trials,prePolish.Sheets.Count,
                    Math.Round(totalArea/(Math.Max(1,prePolish.Sheets.Count)*realOptions.SheetWidthMm*realOptions.SheetHeightMm)*100,2),
                    CoreLoc.T("Финишная доводка раскладки...","Finishing layout polish..."),
                    prePolish));
            double remPolish=Math.Max(0.0,effectiveBudget-stopwatch.Elapsed.TotalSeconds);
            double polishBudgetSec=Math.Clamp(remPolish,0.0,Math.Min(10.0,Math.Max(2.0,polishReserve)));
            if(polishBudgetSec>=0.4)
                decomposed=RemnantOrientationRefiner.Refine(decomposed,
                    msg=>report?.Invoke(new IrregularNestingProgress(attempt,settings.Trials,decomposed.Sheets.Count,
                        Math.Round(totalArea/(decomposed.Sheets.Count*realOptions.SheetWidthMm*realOptions.SheetHeightMm)*100,2),msg)),
                    cancellationToken,TimeSpan.FromSeconds(polishBudgetSec),settings.CornerPreference,settings.MinimumRemnantDimensionMm);
        }
        var final=WithOptions(decomposed,realOptions);
        if(!LayoutSafety.ValidateAll(final,out var finalInvalid))
            throw new InvalidDataException(CoreLoc.T("Результат оптимизатора отклонён независимой проверкой: ","Optimizer result rejected by independent safety check: ")+finalInvalid);
        bool improved=shelfBaseline==null||Score(best)+1e-6<Score(shelfBaseline);
        return new IrregularNestingOutcome(final,totalArea,
            totalArea/(final.Sheets.Count*realOptions.SheetWidthMm*realOptions.SheetHeightMm)*100,
            attempt,improved,shelfBaseline!=null&&ReferenceEquals(best,shelfBaseline))
        {
            StoppedByPlateau = plateauTriggered,
            RanTailEliminator = ranDteInCore
        };
    }

    private static List<(Instance[] Sequence, double[] Angles)> BuildMultiStartTrials(
        Instance[] instances,
        NestingResult? incumbent,
        double[] baseAngles,
        int requestedTrials,
        bool ensureMinimumThree)
    {
        int targetCount = ensureMinimumThree && requestedTrials >= 2
            ? Math.Max(3, requestedTrials)
            : Math.Max(1, requestedTrials);

        var partRefIds = new Dictionary<PartDefinition, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < instances.Length; i++)
            if (!partRefIds.ContainsKey(instances[i].Part))
                partRefIds[instances[i].Part] = partRefIds.Count;

        static double[] RotateAngles(double[] src, int shift)
        {
            if (src.Length <= 1) return src;
            int s = ((shift % src.Length) + src.Length) % src.Length;
            if (s == 0) return src;
            var res = new double[src.Length];
            for (int i = 0; i < src.Length; i++)
                res[i] = src[(i + s) % src.Length];
            return res;
        }

        ulong HashTrial(Instance[] seq, double[] aOrder)
        {
            ulong h = 14695981039346656037UL;
            for (int i = 0; i < seq.Length; i++)
            {
                h ^= (uint)(partRefIds.TryGetValue(seq[i].Part, out int pid) ? pid : 0);
                h *= 1099511628211UL;
                h ^= (uint)seq[i].InstanceIndex;
                h *= 1099511628211UL;
            }
            h ^= (uint)(aOrder.Length > 0 ? Math.Round(aOrder[0] * 10) : 0);
            h *= 1099511628211UL;
            return h;
        }

        var result = new List<(Instance[] Sequence, double[] Angles)>(targetCount);
        var seenHashes = new HashSet<ulong>();

        void TryAdd(Instance[] seq, double[] aOrder)
        {
            if (result.Count >= targetCount) return;
            if (seq.Length != instances.Length) return;
            ulong hash = HashTrial(seq, aOrder);
            if (seenHashes.Add(hash))
                result.Add((seq, aOrder));
        }

        double Key(Instance p) => p.Area + p.CavityAreaMm2 * 0.9;

        // 0. Cavity-Host First
        TryAdd(instances.OrderByDescending(Key).ThenBy(p => p.InstanceIndex).ToArray(), baseAngles);

        // 1. Max-Dimension & Perimeter First (frames/beams first)
        TryAdd(instances.OrderByDescending(p =>
                Math.Max(p.Part.Bounds.Width, p.Part.Bounds.Height) * 2.0 +
                (p.Part.Bounds.Width + p.Part.Bounds.Height))
            .ThenByDescending(p => p.Area)
            .ToArray(),
            RotateAngles(baseAngles, 1));

        // 2. Best Incumbent Sequence (e.g. from MaxRects, MacroNesting, Skeleton, or manual seed)
        if (incumbent != null)
        {
            var incSeq = BuildIncumbentSequence(incumbent, instances);
            if (incSeq != null)
            {
                TryAdd(incSeq, baseAngles);
                if (baseAngles.Length > 1)
                    TryAdd(incSeq, RotateAngles(baseAngles, 1));
            }
        }

        // 3. Host-Then-Fillers Interleaved (hollow host immediately followed by likely cavity fillers)
        TryAdd(BuildHostThenFillersSequence(instances), baseAngles);

        // 4. Large-Small Alternating
        TryAdd(BuildAlternatingSequence(instances), RotateAngles(baseAngles, 2));

        // 5+. Deterministic perturbed orders + angle shifts up to requested target
        for (int t = 0; t < targetCount * 4 && result.Count < targetCount; t++)
        {
            var seq = Order(instances, t + 2).ToArray();
            var rotA = RotateAngles(baseAngles, t % Math.Max(1, baseAngles.Length));
            TryAdd(seq, rotA);
        }

        return result;
    }

    private static Instance[]? BuildIncumbentSequence(NestingResult incumbent, Instance[] all)
    {
        var byKey = new Dictionary<PartDefinition, Dictionary<int, int>>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < all.Length; i++)
        {
            if (!byKey.TryGetValue(all[i].Part, out var map))
                byKey[all[i].Part] = map = new Dictionary<int, int>();
            map.TryAdd(all[i].InstanceIndex, i);
        }

        var used = new bool[all.Length];
        var seq = new List<Instance>(all.Length);
        foreach (var sheet in incumbent.Sheets)
        {
            foreach (var pl in sheet.Placements)
            {
                if (byKey.TryGetValue(pl.Part, out var map) &&
                    map.TryGetValue(pl.Instance, out int idx) && !used[idx])
                {
                    used[idx] = true;
                    seq.Add(all[idx]);
                }
            }
        }
        if (seq.Count == 0) return null;
        foreach (var rem in Enumerable.Range(0, all.Length).Where(i => !used[i])
            .OrderByDescending(i => all[i].Area + all[i].CavityAreaMm2 * 0.9))
            seq.Add(all[rem]);
        return seq.ToArray();
    }

    private static Instance[] BuildHostThenFillersSequence(Instance[] all)
    {
        var sorted = all.OrderByDescending(p => p.Area + p.CavityAreaMm2 * 0.9)
            .ThenBy(p => p.InstanceIndex)
            .ToArray();
        var used = new bool[sorted.Length];
        var seq = new List<Instance>(sorted.Length);
        for (int i = 0; i < sorted.Length; i++)
        {
            if (used[i]) continue;
            used[i] = true;
            var host = sorted[i];
            seq.Add(host);
            if (host.CavityAreaMm2 > 10_000)
            {
                double hostMaxDim = Math.Max(host.Part.Bounds.Width, host.Part.Bounds.Height);
                int added = 0;
                for (int j = sorted.Length - 1; j >= 0 && added < 4; j--)
                {
                    if (used[j]) continue;
                    double smallArea = sorted[j].Area;
                    double smallMin = Math.Min(sorted[j].Part.Bounds.Width, sorted[j].Part.Bounds.Height);
                    if (smallArea <= host.CavityAreaMm2 * 0.55 && smallMin <= hostMaxDim * 0.85)
                    {
                        used[j] = true;
                        seq.Add(sorted[j]);
                        added++;
                    }
                }
            }
        }
        return seq.ToArray();
    }

    private static Instance[] BuildAlternatingSequence(Instance[] all)
    {
        var sorted = all.OrderByDescending(p => p.Area + p.CavityAreaMm2 * 0.9)
            .ThenBy(p => p.InstanceIndex)
            .ToArray();
        var seq = new List<Instance>(sorted.Length);
        int lo = 0, hi = sorted.Length - 1;
        while (lo <= hi)
        {
            seq.Add(sorted[lo++]);
            if (lo <= hi) seq.Add(sorted[hi--]);
        }
        return seq.ToArray();
    }

    private static IEnumerable<Instance> Order(Instance[] instances,int trial)
    {
        // Cavity-bearing parts (frames, channels) lead the order with a bonus
        // for their cavity area: their occupants must be placed right after
        // them, or the cavity mouth gets blocked by unrelated parts.
        double Key(Instance p)=>p.Area+p.CavityAreaMm2*0.9;
        var rng=new Random(12773+trial*191);
        return (trial%5) switch
        {
            0=>instances.OrderByDescending(p=>Key(p)).ThenBy(p=>p.InstanceIndex),
            1=>instances.OrderByDescending(p=>Key(p)),
            2=>instances.OrderByDescending(p=>Math.Max(p.Part.Bounds.Width,p.Part.Bounds.Height)),
            3=>instances.OrderByDescending(p=>Key(p)*(0.8+0.4*rng.NextDouble())),
            _=>instances.OrderByDescending(p=>Key(p)*Math.Pow(0.65+0.7*rng.NextDouble(),2))
        };
    }

    private static double Score(NestingResult result)=>NestingQuality.Score(result);

    private static NestingResult? TryLayout(
        Instance[] sequence,Func<PartDefinition,double,bool,NestingShape> getShape,
        double[] angles,NestingOptions options,IrregularNestingSettings settings,
        Stopwatch stopwatch,CancellationToken token,double? deadlineSeconds=null,
        ConcurrentDictionary<(NestingShape,NestingShape,long),NestPoint[]>? sharedNfpCache=null,
        Dictionary<PartDefinition,Dictionary<int,(double Angle,bool Mirrored)>>? preferredOrientations=null,
        Action<string?,string>? onFailure=null)
    {
        double deadline=deadlineSeconds??settings.TimeLimitSeconds;
        var result=new NestingResult{Options=options};
        var placed=new List<List<Placed>>();
        var nfpCache=sharedNfpCache??new ConcurrentDictionary<(NestingShape,NestingShape,long),NestPoint[]>();
        var cavityCache=new Dictionary<Guid,List<(double,double,double,double)>>();
        int cavityFillHosts=0, fineAdjustedParts=0;
        var queue=new List<Instance>(sequence);
        while(queue.Count>0)
        {
            token.ThrowIfCancellationRequested();
            var item=queue[0];queue.RemoveAt(0);
            if(stopwatch.Elapsed.TotalSeconds>=deadline && result.TotalCount>0)
            {
                onFailure?.Invoke(item.Part.Name, CoreLoc.T(
                    $"истёк лимит времени ({settings.TimeLimitSeconds} с) на детали «{item.Part.Name}» (размещено {result.TotalCount} из {sequence.Length})",
                    $"time limit ({settings.TimeLimitSeconds} s) exceeded at part \"{item.Part.Name}\" (placed {result.TotalCount} of {sequence.Length})"));
                if(Environment.GetEnvironmentVariable("CONSYSTO_NEST_DIAG")=="1")
                    Console.Error.WriteLine($"[nest] NULL timeout at {item.Part.Name} " +
                        $"(placed {result.TotalCount}, queue {queue.Count})");
                return null;
            }
            bool inserted=false;
            int sheetIndex;
            for(sheetIndex=0;sheetIndex<=result.Sheets.Count;sheetIndex++)
            {
                if(stopwatch.Elapsed.TotalSeconds>=deadline && result.TotalCount>0)
                    return null;
                if(sheetIndex==result.Sheets.Count)
                {
                    result.Sheets.Add(new NestingSheet{Index=sheetIndex});
                    placed.Add(new List<Placed>());
                }
                var existing=placed[sheetIndex];
                var candidates=new List<(NestingPlacement placement,NestingShape shape,double score)>();
                double[] itemAngles = angles;
                if(settings.RotationStepDegrees<90 && !AdaptiveAngleHelper.AnalyzePart(item.Part).IsNearRectangular)
                {
                    var coarseList = AdaptiveAngleHelper.GetCoarseAngles(item.Part, settings.RotationStepDegrees).ToList();
                    if(angles.Length>0 && angles[0]>1e-4)
                        coarseList = coarseList.OrderBy(a => a < angles[0] - 0.1 ? a + 360.0 : a).ToList();
                    if(existing.Count>0 && existing.Count<=18 && AdaptiveAngleHelper.IsPromisingForFineAngleSearch(item.Part))
                    {
                        foreach(var nb in existing.OrderByDescending(e=>e.Placement.OriginX+e.Shape.Bounds.Width).Take(2))
                        foreach(double ra in AdaptiveAngleHelper.GetRelativeEdgeAlignmentAngles(item.Part,nb.Placement,settings.RotationStepDegrees))
                            if(!coarseList.Any(x=>Math.Abs(x-ra)<0.5))coarseList.Add(ra);
                    }
                    itemAngles = coarseList.ToArray();
                }
                int perOriCap=itemAngles.Length>4?Math.Clamp(settings.MaxCandidatesPerPlacement,120,360):0;
                (double Angle,bool Mirrored) prefOri = default;
                bool hasPref = preferredOrientations!=null &&
                    preferredOrientations.TryGetValue(item.Part,out var prefMap) &&
                    prefMap.TryGetValue(item.InstanceIndex,out prefOri);
                double prefAngle = hasPref ? prefOri.Angle : 0;
                bool prefMir = hasPref && prefOri.Mirrored && item.Part.AllowAutoMirror;
                var oriPairs = new List<(double Angle,bool Mirrored)>();
                if(hasPref) oriPairs.Add((prefAngle,prefMir));
                foreach(double angle in itemAngles)
                foreach(bool reflected in item.Part.AllowAutoMirror?new[]{false,true}:new[]{false})
                    if(!hasPref || Math.Abs(angle-prefAngle)>1e-4 || reflected!=prefMir)
                        oriPairs.Add((angle,reflected));

                foreach(var (angle,reflected) in oriPairs)
                {
                    token.ThrowIfCancellationRequested();
                    if(stopwatch.Elapsed.TotalSeconds>=deadline && result.TotalCount>0)return null;
                    var shape=getShape(item.Part,angle,reflected);
                    if(shape.Bounds.Width>options.SheetWidthMm-2*options.MarginMm+1e-7||
                       shape.Bounds.Height>options.SheetHeightMm-2*options.MarginMm+1e-7)
                        continue;
                    foreach(var position in Candidates(shape,existing,options,settings,
                        nfpCache,token,stopwatch,deadline,perOriCap))
                    {
                        token.ThrowIfCancellationRequested();
                        double x=position.X,y=position.Y;
                        if(x<options.MarginMm-1e-7||y<options.MarginMm-1e-7||
                           x+shape.Bounds.Width>options.SheetWidthMm-options.MarginMm+1e-7||
                           y+shape.Bounds.Height>options.SheetHeightMm-options.MarginMm+1e-7)
                            continue;
                        var candidate=new NestingPlacement(item.Part,item.InstanceIndex,x,y,sheetIndex,angle,reflected);
                        double maxX=Math.Max(x+shape.Bounds.Width,
                            existing.Count==0?options.MarginMm:existing.Max(p=>
                                p.Placement.OriginX+p.Shape.Bounds.Width));
                        double maxY=Math.Max(y+shape.Bounds.Height,
                            existing.Count==0?options.MarginMm:existing.Max(p=>
                                p.Placement.OriginY+p.Shape.Bounds.Height));
                        double score=maxX*maxY+maxY*0.0001+x*0.000001;
                        if(hasPref && Math.Abs(angle-prefAngle)<1e-4 && reflected==prefMir)
                            score -= 0.05;
                        candidates.Add((candidate,shape,score));
                    }
                }
                // Evaluate compact placements first; Clipper2 checks prevent wasting
                // expensive independent LayoutSafety verifications on obvious collisions.
                NestingPlacement? fallback=null;
                NestingShape? fallbackShape=null;
                int pairedTries=0;
                // Pair bonus: cavity-host candidates where a queue occupant
                // immediately fits the cavity rank above everything else.
                IEnumerable<(NestingPlacement,NestingShape,double)> ordered;
                if(itemAngles.Length>4 && candidates.Count>600)
                {
                    // Ensure oblique orientations aren't starved by orientations with smaller bboxes.
                    var perOriTop = candidates
                        .GroupBy(c=>(Math.Round(c.placement.RotationDegrees,2),c.placement.Mirrored))
                        .SelectMany(g=>g.OrderBy(c=>c.score).Take(28))
                        .OrderBy(c=>c.score)
                        .ToList();
                    var seenTop = new HashSet<(NestingPlacement,NestingShape,double)>(perOriTop);
                    ordered = perOriTop.Concat(
                        candidates.Where(c=>!seenTop.Contains(c))
                            .OrderBy(x=>x.score).ThenBy(x=>x.placement.RotationDegrees));
                }
                else
                {
                    ordered = candidates.OrderBy(x=>x.score).ThenBy(x=>x.placement.RotationDegrees);
                }
                if(item.CavityAreaMm2>10000&&queue.Count>1)
                {
                    var cavRects=new Dictionary<NestingShape,(double,double,double,double)>();
                    var ranked=new List<((NestingPlacement,NestingShape,double) Cand,bool Paired)>();
                    var orderedList = ordered.ToList();
                    int tested=0;
                    foreach(var c in orderedList)
                    {
                        bool paired=false;
                        if(tested<30&&c.Item2.MaterialAreaMm2<
                           c.Item2.Bounds.Width*c.Item2.Bounds.Height*0.9)
                        {
                            tested++;
                            paired=OccupantFitsFast(c.Item1,c.Item2,
                                queue,placed[sheetIndex],sheetIndex,options,
                                angles,cavRects,getShape,token);
                        }
                        ranked.Add((c,paired));
                        if(paired&&ranked.Count(r=>r.Paired)>=3)break;
                    }
                    ordered=ranked.Where(r=>r.Paired).Select(r=>r.Cand)
                        .Concat(ranked.Where(r=>!r.Paired).Select(r=>r.Cand))
                        .Concat(orderedList.Skip(tested));
                }
                int candEvalCap=itemAngles.Length>4
                    ?Math.Clamp(settings.MaxCandidatesPerPlacement*3,900,1800)
                    :settings.MaxCandidatesPerPlacement*angles.Length*8*(item.Part.AllowAutoMirror?2:1);
                foreach(var c in ordered.Take(candEvalCap))
                {
                    token.ThrowIfCancellationRequested();
                    if(stopwatch.Elapsed.TotalSeconds>=deadline && result.TotalCount>0)return null;
                    // c is (NestingPlacement,NestingShape,double) from the ordered sequence
                    var (cPlacement,cShape,_) = c;
                    if(!FitsByPolygons(cPlacement,cShape,existing,options))continue;
                    if(!LayoutSafety.CanPlaceFast(cPlacement,result.Sheets[sheetIndex].Placements,options))continue;
                    result.Sheets[sheetIndex].Placements.Add(cPlacement);
                    bool hostCavity=cShape.MaterialAreaMm2<
                        cShape.Bounds.Width*cShape.Bounds.Height*0.9;
                    if(hostCavity&&cavityFillHosts<6&&pairedTries<6&&queue.Count>0)
                    {
                        // Occupant-aware placement: a cavity host keeps this
                        // position only if a queue part lands in the cavity
                        // right away. Otherwise the position is remembered as
                        // a fallback and the search continues — a buried
                        // cavity is worth nothing.
                        pairedTries++;
                        var filled=TryCavityFill(result,sheetIndex,placed,
                            cPlacement,cShape,queue,getShape,angles,options,
                            settings,stopwatch,cavityCache,token,12,2);
                        if(filled>0)
                        {
                            cavityFillHosts++;
                            placed[sheetIndex].Add(Prepare(cPlacement,cShape,options.GapMm));
                            inserted=true;
                            break;
                        }
                        if(fallback==null){fallback=cPlacement;fallbackShape=cShape;}
                        result.Sheets[sheetIndex].Placements.RemoveAt(
                            result.Sheets[sheetIndex].Placements.Count-1);
                        continue;
                    }
                    if(settings.RotationStepDegrees<90 && fineAdjustedParts<10 && existing.Count>=1 &&
                       stopwatch.Elapsed.TotalSeconds+0.1<deadline &&
                       AdaptiveAngleHelper.IsPromisingForFineAngleSearch(item.Part))
                    {
                        var curBestPl=cPlacement;
                        var curBestSh=cShape;
                        double prevEnv=(cPlacement.OriginX+cShape.Bounds.Width)*(cPlacement.OriginY+cShape.Bounds.Height);
                        double prevMaxX=existing.Max(p=>p.Placement.OriginX+p.Shape.Bounds.Width);
                        double curEnv=Math.Max(prevMaxX,cPlacement.OriginX+cShape.Bounds.Width)*
                            Math.Max(existing.Max(p=>p.Placement.OriginY+p.Shape.Bounds.Height),cPlacement.OriginY+cShape.Bounds.Height);
                        double sep=options.GapMm+PolygonGuardMm+0.04;
                        foreach(double fineDeg in AdaptiveAngleHelper.GetFineRefinementAngles(item.Part,cPlacement.RotationDegrees,settings.RotationStepDegrees))
                        {
                            if(stopwatch.Elapsed.TotalSeconds>=deadline)break;
                            var fineSh=getShape(item.Part,fineDeg,cPlacement.Mirrored);
                            if(fineSh.Bounds.Width>options.SheetWidthMm-2*options.MarginMm+1e-7 ||
                               fineSh.Bounds.Height>options.SheetHeightMm-2*options.MarginMm+1e-7)
                                continue;
                            foreach(var (dx,dy) in new[]{(0.0,0.0),(-Math.Min(5.0,Math.Max(0,cPlacement.OriginX-options.MarginMm)),0.0),(0.0,-Math.Min(5.0,Math.Max(0,cPlacement.OriginY-options.MarginMm)))})
                            {
                                double fx=cPlacement.OriginX+dx,fy=cPlacement.OriginY+dy;
                                if(fx<options.MarginMm-1e-7||fy<options.MarginMm-1e-7||
                                   fx+fineSh.Bounds.Width>options.SheetWidthMm-options.MarginMm+1e-7||
                                   fy+fineSh.Bounds.Height>options.SheetHeightMm-options.MarginMm+1e-7)
                                    continue;
                                var fineCand=curBestPl with{OriginX=fx,OriginY=fy,RotationDegrees=fineDeg};
                                double fineEnv=Math.Max(prevMaxX,fx+fineSh.Bounds.Width)*
                                    Math.Max(existing.Max(p=>p.Placement.OriginY+p.Shape.Bounds.Height),fy+fineSh.Bounds.Height);
                                double fineLocal=(fx+fineSh.Bounds.Width)*(fy+fineSh.Bounds.Height);
                                if(fineEnv>curEnv+1e-4 || (Math.Abs(fineEnv-curEnv)<=1e-4 && fineLocal>=prevEnv-1e-4))
                                    continue;
                                if(!FitsByPolygons(fineCand,fineSh,existing,options))continue;
                                var shList=result.Sheets[sheetIndex].Placements;
                                int lastI=shList.Count-1;
                                var priorPlacements=shList.GetRange(0,lastI);
                                if(LayoutSafety.CanPlaceFast(fineCand,priorPlacements,options))
                                {
                                    shList[lastI]=fineCand;
                                    curBestPl=fineCand;curBestSh=fineSh;curEnv=fineEnv;prevEnv=fineLocal;
                                }
                            }
                        }
                        cPlacement=curBestPl;cShape=curBestSh;
                        fineAdjustedParts++;
                    }
                    placed[sheetIndex].Add(Prepare(cPlacement,cShape,options.GapMm));
                    inserted=true;
                    break;
                }
                if(!inserted&&fallback!=null&&fallbackShape!=null)
                {
                    result.Sheets[sheetIndex].Placements.Add(fallback);
                    if(LayoutSafety.Validate(result,sheetIndex,out _))
                    {
                        placed[sheetIndex].Add(Prepare(fallback,fallbackShape,options.GapMm));
                        inserted=true;
                    }
                    else result.Sheets[sheetIndex].Placements.RemoveAt(
                        result.Sheets[sheetIndex].Placements.Count-1);
                }
                if(inserted)break;
                if(existing.Count==0)
                {
                    result.Sheets.RemoveAt(sheetIndex);placed.RemoveAt(sheetIndex);
                    onFailure?.Invoke(item.Part.Name, CoreLoc.T(
                        $"не удалось разместить деталь «{item.Part.Name}» ({item.Part.Bounds.Width:0.#} × {item.Part.Bounds.Height:0.#} мм) на пустом листе {options.SheetWidthMm:0.#}×{options.SheetHeightMm:0.#} мм",
                        $"failed to place part \"{item.Part.Name}\" ({item.Part.Bounds.Width:0.#} × {item.Part.Bounds.Height:0.#} mm) on empty sheet {options.SheetWidthMm:0.#}×{options.SheetHeightMm:0.#} mm"));
                    if(Environment.GetEnvironmentVariable("CONSYSTO_NEST_DIAG")=="1")
                        Console.Error.WriteLine($"[nest] NULL at part {item.Part.Name} " +
                            $"#{item.InstanceIndex} (sheet {sheetIndex} empty)");
                    return null;
                }
            }
            if(!inserted)return null;
        }

        // Fast test: does ANY queue occupant fit the host shape's largest
        // cavity at this candidate position (bbox-level, conservative)?
        bool OccupantFitsFast(NestingPlacement hostCand,NestingShape hostShape,
            List<Instance> remaining,List<Placed> existingPlaced,int sheetIndex,
            NestingOptions options,double[] angles,
            Dictionary<NestingShape,(double,double,double,double)> cavRects,
            Func<PartDefinition,double,bool,NestingShape> getShapeFn,
            CancellationToken token)
        {
            (double,double,double,double)? rect=null;
            if(!cavRects.TryGetValue(hostShape,out var existingRect))
            {
                double sc=NestingPolygonGeometry.Scale;
                var box=new Path64
                {
                    new(0,0),
                    new((long)Math.Round(hostShape.Bounds.Width*sc),0),
                    new((long)Math.Round(hostShape.Bounds.Width*sc),
                        (long)Math.Round(hostShape.Bounds.Height*sc)),
                    new(0,(long)Math.Round(hostShape.Bounds.Height*sc))
                };
                var proxyPaths=NestingPolygonGeometry.BuildNfpProxy(
                    hostShape.Part,hostShape.Angle,hostShape.Mirrored,
                    maxVerts:96,outwardGuardMm:0.22,minHoleAreaMm2:150.0);
                var empty=Clipper.Difference(new Paths64{box},proxyPaths,
                    FillRule.EvenOdd);
                foreach(var poly in empty)
                {
                    if(poly.Count<3)continue;
                    var r=(minX:poly.Min(v=>v.X)/(double)sc,
                        minY:poly.Min(v=>v.Y)/(double)sc,
                        maxX:poly.Max(v=>v.X)/(double)sc,
                        maxY:poly.Max(v=>v.Y)/(double)sc);
                    if(r.maxX-r.minX<45||r.maxY-r.minY<45)continue;
                    var area=(r.maxX-r.minX)*(r.maxY-r.minY);
                    if(rect==null||area>
                        ((double)(rect.Value.Item3-rect.Value.Item1))*
                        ((double)(rect.Value.Item4-rect.Value.Item2)))
                        rect=r;
                }
                if(rect!=null)cavRects[hostShape]=rect.Value;
            }
            else
            {
                rect=existingRect;
            }
            if(rect is not { } cavityRect)return false;
            var (cMinX,cMinY,cMaxX,cMaxY)=cavityRect;
            double wallGap=2*(options.GapMm+0.16);
            double hx1=hostCand.OriginX,hy1=hostCand.OriginY;
            double hx2=hx1+hostShape.Bounds.Width,hy2=hy1+hostShape.Bounds.Height;
            foreach(var occ in remaining.OrderByDescending(o=>o.Area).Take(4))
            {
                foreach(double oa in angles)
                {
                    var oShape=getShapeFn(occ.Part,oa,false);
                    double ow=oShape.Bounds.Width,oh=oShape.Bounds.Height;
                    if(ow>cMaxX-cMinX-2*wallGap||oh>cMaxY-cMinY-2*wallGap)continue;
                    var anchors=new (double,double)[]
                    {
                        (cMinX+wallGap,cMinY+wallGap),
                        (cMaxX-wallGap-ow,cMaxY-wallGap-oh)
                    };
                    foreach(var (ax,ay) in anchors)
                    {
                        double ox1=hx1+ax,oy1=hy1+ay,ox2=ox1+ow,oy2=oy1+oh;
                        bool clash=false;
                        foreach(var p in existingPlaced)
                        {
                            var b=PlacementGeometry.PlacedCutBounds(p.Placement);
                            if(ox1<b.MaxX&&b.MinX<ox2&&oy1<b.MaxY&&b.MinY<oy2)
                            {
                                if(!(b.MinX>=hx1-1e-7&&b.MaxX<=hx2+1e-7&&
                                     b.MinY>=hy1-1e-7&&b.MaxY<=hy2+1e-7))
                                {clash=true;break;}
                            }
                        }
                        if(!clash)return true;
                    }
                }
            }
            return false;
        }
        return result;
    }

    private static int TryCavityFill(NestingResult result,int sheetIndex,
        List<List<Placed>> placed,NestingPlacement host,NestingShape hostShape,
        List<Instance> queue,Func<PartDefinition,double,bool,NestingShape> getShapeFn,
        double[] angles,NestingOptions options,IrregularNestingSettings settings,
        Stopwatch stopwatch,
        Dictionary<Guid,List<(double,double,double,double)>> cavityCache,
        CancellationToken token,int checksCap=25,int filledCap=4)
    {
        // Quick pre-filter: the host must have meaningful emptiness.
        double bboxArea=hostShape.Bounds.Width*hostShape.Bounds.Height;
        if(hostShape.MaterialAreaMm2>bboxArea*0.9)return 0;
        double scale=NestingPolygonGeometry.Scale;
        if(!cavityCache.TryGetValue(host.Id,out var cavities))
        {
        var hostBounds=PlacementGeometry.PlacedCutBounds(host);
        var worldPaths=new Paths64();
        var hostProxy=NestingPolygonGeometry.BuildNfpProxy(
            hostShape.Part,hostShape.Angle,hostShape.Mirrored,
            maxVerts:96,outwardGuardMm:0.22,minHoleAreaMm2:150.0);
        foreach(var path in hostProxy)
        {
            var wp=new Path64();
            foreach(var v in path)
                wp.Add(new Point64(
                    v.X+(long)Math.Round(host.OriginX*scale),
                    v.Y+(long)Math.Round(host.OriginY*scale)));
            worldPaths.Add(wp);
        }
        var box=new Path64
        {
            new Point64((long)Math.Round(hostBounds.MinX*scale),
                (long)Math.Round(hostBounds.MinY*scale)),
            new Point64((long)Math.Round(hostBounds.MaxX*scale),
                (long)Math.Round(hostBounds.MinY*scale)),
            new Point64((long)Math.Round(hostBounds.MaxX*scale),
                (long)Math.Round(hostBounds.MaxY*scale)),
            new Point64((long)Math.Round(hostBounds.MinX*scale),
                (long)Math.Round(hostBounds.MaxY*scale))
        };
        cavities=Clipper.Difference(new Paths64{box},worldPaths,FillRule.EvenOdd)
            .Where(p=>p.Count>=3&&Math.Abs(Clipper.Area(p))>=45*45*scale*scale)
            .Select(p=>(minX:p.Min(v=>v.X)/scale,minY:p.Min(v=>v.Y)/scale,
                maxX:p.Max(v=>v.X)/scale,maxY:p.Max(v=>v.Y)/scale))
            .OrderByDescending(c=>(c.maxX-c.minX)*(c.maxY-c.minY))
            .Take(2).ToList();
        cavityCache[host.Id]=cavities;
        }
        if(cavities.Count==0)return 0;
        double gap=options.GapMm+.16;
        // Buffered precheck: both shapes are inflated by (gap+guard), so an
        // anchor needs twice that distance from the cavity wall to survive
        // FitsByPolygons; the exact validator then needs only GapMm.
        double wallGap=2*(options.GapMm+PolygonGuardMm);
        int filled=0,checks=0;
        foreach(var occ in queue.OrderByDescending(o=>o.Area).ToList())
        {
            if(filled>=filledCap||checks>=checksCap)break;
            if(stopwatch.Elapsed.TotalSeconds>=settings.TimeLimitSeconds)break;
            token.ThrowIfCancellationRequested();
            bool occDone=false;
            foreach(double angle in angles)
            {
                if(occDone)break;
                foreach(var mirrored in occ.Part.AllowAutoMirror?new[]{false,true}:new[]{false})
                {
                    if(occDone)break;
                    var shape=getShapeFn(occ.Part,angle,mirrored);
                    double lx=shape.Paths.Min(p=>p.Min(v=>v.X))/scale;
                    double ly=shape.Paths.Min(p=>p.Min(v=>v.Y))/scale;
                    double w=shape.Bounds.Width,h=shape.Bounds.Height;
                    foreach(var (cMinX,cMinY,cMaxX,cMaxY) in cavities)
                    {
                        if(checks>=checksCap)break;
                        double cw=cMaxX-cMinX,ch=cMaxY-cMinY;
                        var anchors=new List<(double X,double Y)>();
                        if(w<=cw-2*wallGap&&h<=ch-2*wallGap)
                        {
                            anchors.Add((cMinX+wallGap,cMinY+wallGap));
                            anchors.Add((cMaxX-w-wallGap,cMinY+wallGap));
                            anchors.Add((cMinX+wallGap,cMaxY-h-wallGap));
                            anchors.Add((cMaxX-w-wallGap,cMaxY-h-wallGap));
                            anchors.Add(((cMinX+cMaxX)/2-w/2,(cMinY+cMaxY)/2-h/2));
                        }
                        else
                        {
                            foreach(var f in new[]{0.4,0.7,1.0})
                            {
                                double dH=f*ch,dW=f*cw;
                                if(h>ch){anchors.Add((cMinX+wallGap,cMaxY-dH));
                                    anchors.Add((cMaxX-w-wallGap,cMaxY-dH));}
                                if(w>cw){anchors.Add((cMaxX-dW,cMinY+wallGap));
                                    anchors.Add((cMaxX-dW,cMaxY-h-wallGap));}
                            }
                        }
                        foreach(var (ax,ay) in anchors)
                        {
                            if(checks>=checksCap)break;
                            token.ThrowIfCancellationRequested();
                            checks++;
                            var candidate=new NestingPlacement(occ.Part,
                                occ.InstanceIndex,ax-lx,ay-ly,sheetIndex,angle,mirrored);
                            // Pairwise check only: a full-sheet Validate costs
                            // 50-100 ms here (hundreds of edge pairs), while a
                            // single insertion is fully decided by the bounds
                            // and its pairs with the touching neighbours.
                            var placedPlacements=placed[sheetIndex]
                                .Select(p=>p.Placement).ToList();
                            if(!ContourPocketRefiner.CanPlace(candidate,
                                placedPlacements,-1,options,sheetIndex))
                                continue;
                            result.Sheets[sheetIndex].Placements.Add(candidate);
                            placed[sheetIndex].Add(Prepare(candidate,shape,options.GapMm));
                            queue.Remove(occ);
                            filled++;occDone=true;
                            break;
                        }
                        if(occDone)break;
                    }
                }
            }
        }
        return filled;
    }

    private static void RepackDonorSheetsIfBetter(NestingResult layout,NestingOptions options,
        Stopwatch watch,double deadlineSeconds,CancellationToken token)
    {
        for(int s=1;s<layout.Sheets.Count;s++)
        {
            token.ThrowIfCancellationRequested();
            double remSheet = deadlineSeconds - watch.Elapsed.TotalSeconds;
            if(remSheet <= 0.35) break;
            var sheet=layout.Sheets[s];
            if(sheet.Placements.Count<2)continue;
            var oldSingle=new NestingResult{Options=options};
            oldSingle.Sheets.Add(sheet);
            double oldScore=Score(oldSingle);

            var groups=sheet.Placements.GroupBy(p=>p.Part,PartTupleComparers.PartRef).ToList();
            var tempParts=groups.Select(g=>g.Key with{Quantity=g.Count()}).ToArray();
            var partMap=new Dictionary<PartDefinition,PartDefinition>(ReferenceEqualityComparer.Instance);
            var queues=new Dictionary<PartDefinition,Queue<NestingPlacement>>(ReferenceEqualityComparer.Instance);
            for(int gi=0;gi<groups.Count;gi++)
            {
                partMap[groups[gi].Key]=tempParts[gi];
                queues[tempParts[gi]]=new Queue<NestingPlacement>(groups[gi]);
            }

            var currentTemp=new NestingResult{Options=options};
            var cs=new NestingSheet{Index=0};
            foreach(var p in sheet.Placements)
                cs.Placements.Add(p with{Part=partMap[p.Part],SheetIndex=0});
            currentTemp.Sheets.Add(cs);

            NestingResult bestSingle=currentTemp;
            double bestSingleScore=Score(bestSingle);

            try
            {
                var packed=FastRectanglePacker.Pack(tempParts,options,60);
                if(packed.Sheets.Count==1&&LayoutSafety.ValidateAll(packed,out _)&&
                   Score(packed)+1e-6<bestSingleScore)
                {
                    bestSingle=packed;
                    bestSingleScore=Score(packed);
                }
            }
            catch(InvalidOperationException){ }

            if(sheet.Placements.Count<=25)
            {
                double rem = deadlineSeconds - watch.Elapsed.TotalSeconds;
                if(rem >= 0.8)
                {
                    try
                    {
                        var alns=AdaptiveAlnsSearch.Refine(tempParts,options,bestSingle,
                            TimeSpan.FromSeconds(Math.Min(2.0,rem*0.45)),cancellationToken:token);
                        if(alns.Layout.Sheets.Count==1&&LayoutSafety.ValidateAll(alns.Layout,out _)&&
                           Score(alns.Layout)+1e-6<bestSingleScore)
                        {
                            bestSingle=alns.Layout;
                            bestSingleScore=Score(bestSingle);
                        }
                    }
                    catch(OperationCanceledException){ throw; }
                    catch{ }
                }

                rem = deadlineSeconds - watch.Elapsed.TotalSeconds;
                if(rem >= 0.6)
                {
                    try
                    {
                        var grp=ContourGroupSearch.Refine(bestSingle,
                            TimeSpan.FromSeconds(Math.Min(1.5,rem*0.45)),rotationStep:90,
                            cancellationToken:token);
                        if(grp.Layout.Sheets.Count==1&&LayoutSafety.ValidateAll(grp.Layout,out _)&&
                           Score(grp.Layout)+1e-6<bestSingleScore)
                        {
                            bestSingle=grp.Layout;
                            bestSingleScore=Score(bestSingle);
                        }
                    }
                    catch(OperationCanceledException){ throw; }
                    catch{ }
                }

                rem = deadlineSeconds - watch.Elapsed.TotalSeconds;
                if(rem >= 1.5)
                {
                    try
                    {
                        var interlocked=TryPairwiseInterlockPack(tempParts,options,token,watch,deadlineSeconds);
                        if(interlocked!=null&&interlocked.Sheets.Count==1&&
                           LayoutSafety.ValidateAll(interlocked,out _)&&
                           Score(interlocked)+1e-6<bestSingleScore)
                        {
                            bestSingle=interlocked;
                            bestSingleScore=Score(bestSingle);
                        }
                    }
                    catch(OperationCanceledException){ throw; }
                    catch{ }
                }
            }

            if(bestSingleScore+1e-6>=oldScore)continue;

            var remapped=new List<NestingPlacement>(bestSingle.Sheets[0].Placements.Count);
            foreach(var np in bestSingle.Sheets[0].Placements)
            {
                var orig=queues[np.Part].Dequeue();
                remapped.Add(orig with
                {
                    OriginX=np.OriginX,
                    OriginY=np.OriginY,
                    RotationDegrees=np.RotationDegrees,
                    Mirrored=np.Mirrored,
                    SheetIndex=s
                });
            }
            sheet.Placements.Clear();
            sheet.Placements.AddRange(remapped);
        }
    }

    private static NestingResult? TryPairwiseInterlockPack(PartDefinition[] parts,
        NestingOptions options,CancellationToken token,
        Stopwatch? watch=null,double deadlineSeconds=double.PositiveInfinity)
    {
        var instances=parts.SelectMany(p=>Enumerable.Range(1,p.Quantity)
            .Select(i=>(Part:p,Index:i))).ToArray();
        if(instances.Length is <2 or >12)return null;
        if(watch!=null && watch.Elapsed.TotalSeconds>=deadlineSeconds)return null;

        double sep=options.GapMm+PolygonGuardMm;
        var orthoAngles=new[]{0.0,90.0,180.0,270.0};
        var shapeCache=new Dictionary<(PartDefinition,double,bool),NestingShape>(PartTupleComparers.PartDoubleBool);
        var inflatedCache=new Dictionary<(PartDefinition,double,bool),Paths64>(PartTupleComparers.PartDoubleBool);
        foreach(var inst in instances)
        foreach(var ang in orthoAngles)
        foreach(var mir in inst.Part.AllowAutoMirror?new[]{false,true}:new[]{false})
        {
            token.ThrowIfCancellationRequested();
            if(watch!=null && watch.Elapsed.TotalSeconds>=deadlineSeconds)return null;
            if(shapeCache.ContainsKey((inst.Part,ang,mir)))continue;
            var sh=NestingPolygonGeometry.Build(inst.Part,ang,mir);
            shapeCache[(inst.Part,ang,mir)]=sh;
            inflatedCache[(inst.Part,ang,mir)]=Clipper.InflatePaths(sh.Paths,sep*Scale,
                JoinType.Round,EndType.Polygon);
        }

        var nfpCache=new ConcurrentDictionary<(NestingShape,NestingShape,long),NestPoint[]>();
        // Find top interlocking pairs in parallel across CPU cores
        var pairBag=new System.Collections.Concurrent.ConcurrentBag<(int I,int J,double AngI,double AngJ,bool MirJ,double Dx,double Dy,double Saved)>();
        Parallel.For(0,instances.Length,new ParallelOptions{CancellationToken=token},i=>
        {
            if(watch!=null && watch.Elapsed.TotalSeconds>=deadlineSeconds)return;
            var shI0=shapeCache[(instances[i].Part,0,false)];
            if(shI0.MaterialAreaMm2>=shI0.Bounds.Width*shI0.Bounds.Height*0.85)return;
            for(int j=0;j<instances.Length;j++)
            {
                if(i==j)continue;
                token.ThrowIfCancellationRequested();
                if(watch!=null && watch.Elapsed.TotalSeconds>=deadlineSeconds)break;
                double bestSaved=0;
                (double aI,double aJ,bool mJ,double dx,double dy) bestCfg=default;
                foreach(var aI in orthoAngles)
                {
                    if(watch!=null && watch.Elapsed.TotalSeconds>=deadlineSeconds)break;
                    var shI=shapeCache[(instances[i].Part,aI,false)];
                    var infI=inflatedCache[(instances[i].Part,aI,false)];
                    double areaI=shI.Bounds.Width*shI.Bounds.Height;
                    foreach(var aJ in orthoAngles)
                    foreach(var mJ in instances[j].Part.AllowAutoMirror?new[]{false,true}:new[]{false})
                    {
                        if(watch!=null && watch.Elapsed.TotalSeconds>=deadlineSeconds)break;
                        var shJ=shapeCache[(instances[j].Part,aJ,mJ)];
                        double areaJ=shJ.Bounds.Width*shJ.Bounds.Height;
                        bool bothConcave=(shI.MaterialAreaMm2<areaI*0.65)&&(shJ.MaterialAreaMm2<areaJ*0.65);
                        var nfp=BuildNfpCandidates(shI,shJ,sep,160);
                        foreach(var pt in nfp)
                        {
                            double minX=Math.Min(0,pt.X),minY=Math.Min(0,pt.Y);
                            double maxX=Math.Max(shI.Bounds.Width,pt.X+shJ.Bounds.Width);
                            double maxY=Math.Max(shI.Bounds.Height,pt.Y+shJ.Bounds.Height);
                            double w=maxX-minX,h=maxY-minY;
                            if(w>options.SheetWidthMm-2*options.MarginMm||
                               h>options.SheetHeightMm-2*options.MarginMm)continue;
                            double saved=(areaI+areaJ)-w*h;
                            // Also reward mouth-to-mouth C+C / L+L tunnel pairs where bounding boxes
                            // barely overlap, because the enclosed void becomes a usable macro-pocket.
                            double tunnelBonus=bothConcave?Math.Max(0,(w*h-(shI.MaterialAreaMm2+shJ.MaterialAreaMm2))*0.35):0;
                            double score=saved+tunnelBonus;
                            if(score<=bestSaved||score<25000)continue;
                            if(Clipper.Intersect(Translate(shJ.Paths,pt.X,pt.Y),infI,FillRule.NonZero).Count>0)
                                continue;
                            bestSaved=score;
                            bestCfg=(aI,aJ,mJ,pt.X,pt.Y);
                        }
                    }
                }
                if(bestSaved>=25000)
                    pairBag.Add((i,j,bestCfg.aI,bestCfg.aJ,bestCfg.mJ,bestCfg.dx,bestCfg.dy,bestSaved));
            }
        });
        var pairs=pairBag.ToList();
        if(pairs.Count==0)return null;

        NestingResult? bestResult=null;
        double bestScore=double.PositiveInfinity;
        var dummySettings=new IrregularNestingSettings(Trials:1,RotationStepDegrees:90,
            MaxCandidatesPerPlacement:240,TimeLimitSeconds:10,MaxVerticesForNfp:160);

        foreach(var pair in pairs.OrderByDescending(p=>p.Saved).Take(5))
        {
            token.ThrowIfCancellationRequested();
            // Try placing the interlocked pair (at 0 or 90 extra rotation) at bottom-left, then pack rest
            foreach(double extraRot in new[]{0.0,90.0})
            {
                var placed=new List<Placed>();
                double aI=(pair.AngI+extraRot)%360,aJ=(pair.AngJ+extraRot)%360;
                double dx=extraRot==0?pair.Dx:-pair.Dy-shapeCache[(instances[pair.J].Part,pair.AngJ,pair.MirJ)].Bounds.Height;
                double dy=extraRot==0?pair.Dy:pair.Dx;
                var shI=shapeCache[(instances[pair.I].Part,aI,false)];
                var shJ=shapeCache[(instances[pair.J].Part,aJ,pair.MirJ)];
                double shiftX=options.MarginMm-Math.Min(0,dx);
                double shiftY=options.MarginMm-Math.Min(0,dy);

                var pI=new NestingPlacement(instances[pair.I].Part,instances[pair.I].Index,shiftX,shiftY,0,aI,false);
                var pJ=new NestingPlacement(instances[pair.J].Part,instances[pair.J].Index,shiftX+dx,shiftY+dy,0,aJ,pair.MirJ);
                var bI=PlacementGeometry.PlacedCutBounds(pI);
                var bJ=PlacementGeometry.PlacedCutBounds(pJ);
                if(bI.MaxX>options.SheetWidthMm-options.MarginMm+1e-6||bI.MaxY>options.SheetHeightMm-options.MarginMm+1e-6||
                   bJ.MaxX>options.SheetWidthMm-options.MarginMm+1e-6||bJ.MaxY>options.SheetHeightMm-options.MarginMm+1e-6)
                    continue;
                placed.Add(Prepare(pI,shI,options.GapMm));
                if(!FitsByPolygons(pJ,shJ,placed,options))continue;
                placed.Add(Prepare(pJ,shJ,options.GapMm));

                var rest=Enumerable.Range(0,instances.Length)
                    .Where(k=>k!=pair.I&&k!=pair.J)
                    .OrderByDescending(k=>shapeCache[(instances[k].Part,0,false)].Bounds.Width*
                                          shapeCache[(instances[k].Part,0,false)].Bounds.Height)
                    .ToList();

                // Try placing a second disjoint interlocked pair from the remaining parts
                var pair2=pairs
                    .Where(p2=>p2.I!=pair.I&&p2.I!=pair.J&&p2.J!=pair.I&&p2.J!=pair.J)
                    .OrderByDescending(p2=>p2.Saved)
                    .FirstOrDefault();
                if(pair2.Saved>=25000)
                {
                    foreach(double rot2 in new[]{0.0,90.0})
                    {
                        double a2I=(pair2.AngI+rot2)%360,a2J=(pair2.AngJ+rot2)%360;
                        double dx2=rot2==0?pair2.Dx:-pair2.Dy-shapeCache[(instances[pair2.J].Part,pair2.AngJ,pair2.MirJ)].Bounds.Height;
                        double dy2=rot2==0?pair2.Dy:pair2.Dx;
                        var sh2I=shapeCache[(instances[pair2.I].Part,a2I,false)];
                        var sh2J=shapeCache[(instances[pair2.J].Part,a2J,pair2.MirJ)];
                        bool p2Placed=false;
                        foreach(var cand in Candidates(sh2I,placed,options,dummySettings,nfpCache,token).Take(60))
                        {
                            var qI=new NestingPlacement(instances[pair2.I].Part,instances[pair2.I].Index,cand.X,cand.Y,0,a2I,false);
                            if(!FitsByPolygons(qI,sh2I,placed,options))continue;
                            var qJ=new NestingPlacement(instances[pair2.J].Part,instances[pair2.J].Index,cand.X+dx2,cand.Y+dy2,0,a2J,pair2.MirJ);
                            var tempPlaced=new List<Placed>(placed){Prepare(qI,sh2I,options.GapMm)};
                            if(!FitsByPolygons(qJ,sh2J,tempPlaced,options))continue;
                            placed.Add(tempPlaced[^1]);
                            placed.Add(Prepare(qJ,sh2J,options.GapMm));
                            rest.Remove(pair2.I);
                            rest.Remove(pair2.J);
                            p2Placed=true;
                            break;
                        }
                        if(p2Placed)break;
                    }
                }

                bool allOk=true;
                foreach(int k in rest)
                {
                    NestingPlacement? chosen=null;
                    NestingShape? chosenShape=null;
                    double bestCost=double.PositiveInfinity;
                    foreach(var ang in orthoAngles)
                    foreach(var mir in instances[k].Part.AllowAutoMirror?new[]{false,true}:new[]{false})
                    {
                        var shK=shapeCache[(instances[k].Part,ang,mir)];
                        foreach(var cand in Candidates(shK,placed,options,dummySettings,nfpCache,token))
                        {
                            double maxX=Math.Max(placed.Max(p=>PlacementGeometry.PlacedCutBounds(p.Placement).MaxX),
                                cand.X+shK.Bounds.Width);
                            double cost=maxX*1000+cand.X*10+cand.Y;
                            if(cost>=bestCost)continue;
                            var trial=new NestingPlacement(instances[k].Part,instances[k].Index,
                                cand.X,cand.Y,0,ang,mir);
                            if(!FitsByPolygons(trial,shK,placed,options))continue;
                            bestCost=cost;
                            chosen=trial;
                            chosenShape=shK;
                            break;
                        }
                    }
                    if(chosen==null||chosenShape==null){ allOk=false; break; }
                    placed.Add(Prepare(chosen,chosenShape,options.GapMm));
                }
                if(!allOk)continue;

                var candidateResult=new NestingResult{Options=options};
                var sh=new NestingSheet{Index=0};
                sh.Placements.AddRange(placed.Select(p=>p.Placement));
                candidateResult.Sheets.Add(sh);
                if(!LayoutSafety.ValidateAll(candidateResult,out _))continue;
                double sc=Score(candidateResult);
                if(sc+1e-6<bestScore)
                {
                    bestScore=sc;
                    bestResult=candidateResult;
                }
            }
        }
        return bestResult;
    }

    private static Placed Prepare(NestingPlacement p,NestingShape shape,double gap)
    {
        var proxy=NestingPolygonGeometry.BuildNfpProxy(shape.Part,shape.Angle,shape.Mirrored,
            maxVerts:96,outwardGuardMm:0.22,minHoleAreaMm2:150.0);
        var grown=Clipper.InflatePaths(proxy,(gap+PolygonGuardMm)*Scale,
            JoinType.Miter,EndType.Polygon);
        return new Placed(p,shape,Translate(grown,p.OriginX,p.OriginY));
    }

    private static bool FitsByPolygons(NestingPlacement newPlacement,NestingShape shape,
        IReadOnlyList<Placed> placed,NestingOptions options)
    {
        var bb=PlacementGeometry.PlacedCutBounds(newPlacement);
        if(bb.MinX<options.MarginMm-1e-6||bb.MinY<options.MarginMm-1e-6||
           bb.MaxX>options.SheetWidthMm-options.MarginMm+1e-6||
           bb.MaxY>options.SheetHeightMm-options.MarginMm+1e-6)return false;
        Paths64? translated=null;
        foreach(var existing in placed)
        {
            var b=PlacementGeometry.PlacedCutBounds(existing.Placement);
            double threshold=options.GapMm+PolygonGuardMm;
            if(bb.MaxX+threshold < b.MinX||b.MaxX+threshold<bb.MinX||
               bb.MaxY+threshold < b.MinY||b.MaxY+threshold<bb.MinY)continue;
            translated??=Translate(NestingPolygonGeometry.BuildNfpProxy(
                shape.Part,shape.Angle,shape.Mirrored,
                maxVerts:96,outwardGuardMm:0.22,minHoleAreaMm2:150.0),
                newPlacement.OriginX,newPlacement.OriginY);
            if(Clipper.Intersect(translated,existing.Buffered,FillRule.NonZero).Count>0)
                return false;
        }
        return true;
    }
    private static Paths64 Translate(Paths64 paths,double dx,double dy)
    {
        long x=checked((long)Math.Round(dx*Scale)),y=checked((long)Math.Round(dy*Scale));
        var result=new Paths64();
        foreach(var path in paths)
        {
            var target=new Path64();
            foreach(var p in path)target.Add(new Point64(p.X+x,p.Y+y));
            result.Add(target);
        }
        return result;
    }
    private static IEnumerable<Candidate> Candidates(NestingShape moving,
        IReadOnlyList<Placed> existing,NestingOptions options,
        IrregularNestingSettings settings,
        ConcurrentDictionary<(NestingShape,NestingShape,long),NestPoint[]> nfpCache,
        CancellationToken token,
        Stopwatch? stopwatch=null,double deadlineSeconds=double.PositiveInfinity,int maxCount=0)
    {
        var unique=new HashSet<(long x,long y)>();
        var candidates=new List<Candidate>();
        int cap=maxCount>0?maxCount:Math.Max(settings.MaxCandidatesPerPlacement*12,1600);
        void Add(double x,double y)
        {
            if(!double.IsFinite(x)||!double.IsFinite(y))return;
            if(x<options.MarginMm-0.01||y<options.MarginMm-0.01||
               x+moving.Bounds.Width>options.SheetWidthMm-options.MarginMm+0.01||
               y+moving.Bounds.Height>options.SheetHeightMm-options.MarginMm+0.01)return;
            long px=(long)Math.Round(x*100),py=(long)Math.Round(y*100);
            if(unique.Add((px,py))&&candidates.Count<cap)
                candidates.Add(new Candidate(px/100d,py/100d));
        }
        Add(options.MarginMm,options.MarginMm);
        if(existing.Count==0)return candidates;
        double separation=options.GapMm+PolygonGuardMm+0.04;

        // First reserve a bounded slice for skyline contacts across ALL placed parts,
        // without starving NFP/contour candidates when cap is finite (e.g. oblique angles).
        var xGrid=new HashSet<double>{options.MarginMm};
        var yGrid=new HashSet<double>{options.MarginMm};
        foreach(var placed in existing)
        {
            var b=PlacementGeometry.PlacedCutBounds(placed.Placement);
            xGrid.Add(b.MinX);xGrid.Add(b.MaxX+separation);
            xGrid.Add(b.MinX-moving.Bounds.Width-separation);
            yGrid.Add(b.MinY);yGrid.Add(b.MaxY+separation);
            yGrid.Add(b.MinY-moving.Bounds.Height-separation);
        }
        int gridBudget=Math.Max(48,cap/3);
        int maxAxis=(int)Math.Max(6,Math.Floor(Math.Sqrt(gridBudget)));
        var xsOrdered=Sample(xGrid.OrderBy(x=>x).ToArray(),maxAxis);
        var ysOrdered=Sample(yGrid.OrderBy(y=>y).ToArray(),maxAxis);
        foreach(double y in ysOrdered)
            foreach(double x in xsOrdered)
            {
                Add(x,y);
                if(candidates.Count>=gridBudget)break;
            }

        int remainingForNfp=Math.Max(64,cap-candidates.Count);
        int anchorQuota=Math.Max(35,remainingForNfp/existing.Count);
        foreach(var placed in existing)
        {
            token.ThrowIfCancellationRequested();
            if(stopwatch!=null&&stopwatch.Elapsed.TotalSeconds>=deadlineSeconds)break;
            int startCount=candidates.Count;
            var p=placed.Placement;
            var fixedShape=placed.Shape;
            var key=(fixedShape,moving,(long)Math.Round(separation*Scale));
            var nfpVertices=nfpCache.GetOrAdd(key,
                static (k,maxV)=>BuildNfpCandidates(k.Item1,k.Item2,k.Item3/Scale,maxV),
                settings.MaxVerticesForNfp);
            foreach(var v in Sample(nfpVertices,Math.Max(20,anchorQuota/2)))
                Add(p.OriginX+v.X,p.OriginY+v.Y);
            if(candidates.Count>=cap)break;

            var stationaryVertices=Sample(fixedShape.Vertices,Math.Min(28,settings.MaxVerticesForNfp));
            var movingVertices=Sample(moving.Vertices,Math.Min(28,settings.MaxVerticesForNfp));
            foreach(var a in stationaryVertices)
            {
                if(stopwatch!=null&&stopwatch.Elapsed.TotalSeconds>=deadlineSeconds)break;
                foreach(var v in movingVertices)
                {
                    double x=p.OriginX+a.X-v.X,y=p.OriginY+a.Y-v.Y;
                    Add(x+separation,y);Add(x-separation,y);
                    Add(x,y+separation);Add(x,y-separation);
                    Add(x+separation,y+separation);Add(x-separation,y-separation);
                    if(candidates.Count-startCount>=anchorQuota||candidates.Count>=cap)break;
                }
                if(candidates.Count-startCount>=anchorQuota||candidates.Count>=cap)break;
            }
            if(candidates.Count>=cap)break;
        }
        return candidates;
    }
    internal static NestPoint[] BuildNfpCandidates(NestingShape fixedShape,
        NestingShape moving,double separation,int maxVertices)
    {
        try
        {
            var fixedProxy=NestingPolygonGeometry.BuildNfpProxy(
                fixedShape.Part,fixedShape.Angle,fixedShape.Mirrored,maxVerts:84,minHoleAreaMm2:150.0);
            var movingOuter=NestingPolygonGeometry.BuildOuterProxy(
                moving.Part,moving.Angle,moving.Mirrored,maxVerts:84);
            if(fixedProxy.Count==0||movingOuter.Count<3)return Array.Empty<NestPoint>();

            var infFixed=Clipper.InflatePaths(fixedProxy,separation*Scale,JoinType.Miter,EndType.Polygon);
            if(infFixed.Count==0)return Array.Empty<NestPoint>();

            var reflected=new Path64(movingOuter.Count);
            foreach(var p in movingOuter)reflected.Add(new Point64(-p.X,-p.Y));

            var innerPoints=new List<NestPoint>();
            var outerPoints=new List<NestPoint>();
            foreach(var fixedLoop in infFixed.OrderByDescending(l=>Math.Abs(Clipper.Area(l))).Take(4))
            {
                if(fixedLoop.Count<3)continue;
                var rawNfp=Clipper.MinkowskiSum(reflected,fixedLoop,true);
                if(rawNfp.Count==0)continue;
                var nfp=Clipper.Union(rawNfp,FillRule.NonZero);
                if(nfp.Count==0)continue;

                foreach(var path in nfp)
                {
                    if(path.Count<3)continue;
                    bool isPocket=Clipper.Area(path)<0;
                    var dest=isPocket?innerPoints:outerPoints;
                    var sampled=Sample(path.ToArray(),isPocket?Math.Max(96,maxVertices):Math.Max(64,maxVertices/2));
                    foreach(var v in sampled)
                        dest.Add(new NestPoint(v.X/Scale,v.Y/Scale));
                    if(isPocket)
                    {
                        for(int i=0;i<path.Count;i++)
                        {
                            var a=path[i];
                            var b=path[(i+1)%path.Count];
                            dest.Add(new NestPoint((a.X+b.X)*0.5/Scale,(a.Y+b.Y)*0.5/Scale));
                        }
                    }
                    else
                    {
                        for(int i=0;i<sampled.Length;i++)
                        {
                            var a=sampled[i];
                            var b=sampled[(i+1)%sampled.Length];
                            double dx=(b.X-a.X)/Scale,dy=(b.Y-a.Y)/Scale;
                            if(dx*dx+dy*dy>25.0*25.0)
                                dest.Add(new NestPoint((a.X+b.X)*0.5/Scale,(a.Y+b.Y)*0.5/Scale));
                        }
                    }
                }
            }
            if(innerPoints.Count>0)
            {
                var combined=new List<NestPoint>(Math.Min(1500,innerPoints.Count+outerPoints.Count));
                combined.AddRange(innerPoints.Count>800?Sample(innerPoints.ToArray(),800):innerPoints);
                int remBudget=1500-combined.Count;
                if(remBudget>0&&outerPoints.Count>0)
                    combined.AddRange(outerPoints.Count>remBudget?Sample(outerPoints.ToArray(),remBudget):outerPoints);
                return combined.ToArray();
            }
            return outerPoints.Count>1500?Sample(outerPoints.ToArray(),1500):outerPoints.ToArray();
        }
        catch
        {
            return Array.Empty<NestPoint>();
        }
    }

    private static T[] Sample<T>(IReadOnlyList<T> list,int limit)
    {
        if(list.Count<=limit)return list.ToArray();
        var result=new T[limit];
        for(int i=0;i<limit;i++)result[i]=list[(int)((long)i*list.Count/limit)];
        return result;
    }

    private static void ValidatePartsFitSheet(
        IReadOnlyList<PartDefinition> parts,
        NestingOptions options,
        IrregularNestingSettings settings,
        CancellationToken cancellationToken)
    {
        if (parts.Count == 0) return;
        double usableW = options.SheetWidthMm - 2.0 * options.MarginMm;
        double usableH = options.SheetHeightMm - 2.0 * options.MarginMm;
        if (usableW <= 0 || usableH <= 0)
        {
            throw new InvalidOperationException(CoreLoc.T(
                $"Лист {options.SheetWidthMm:0.#}×{options.SheetHeightMm:0.#} мм и отступ {options.MarginMm:0.#} мм оставляют недопустимую рабочую зону ({usableW:0.#}×{usableH:0.#} мм). Увеличьте размер листа или уменьшите отступ.",
                $"Sheet {options.SheetWidthMm:0.#}×{options.SheetHeightMm:0.#} mm with margin {options.MarginMm:0.#} mm leaves an invalid usable area ({usableW:0.#}×{usableH:0.#} mm). Increase sheet size or reduce margin."));
        }

        int step = Math.Clamp(settings.RotationStepDegrees, 1, 180);
        int probeStep = step >= 90 ? 90 : (step == 1 ? 5 : step);
        var probeAngles = Enumerable.Range(0, 360 / probeStep).Select(i => (double)(i * probeStep)).ToArray();

        var failures = new List<string>();
        bool anyAngleHint = false;

        for (int i = 0; i < parts.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var p = parts[i];
            Bounds2D baseBounds;
            try
            {
                baseBounds = NestingPolygonGeometry.Build(p, 0, false).Bounds;
            }
            catch (Exception ex)
            {
                failures.Add(CoreLoc.T(
                    $"• № {i + 1} «{p.Name}»: ошибка геометрии контура ({ex.Message})",
                    $"• #{i + 1} \"{p.Name}\": contour geometry error ({ex.Message})"));
                continue;
            }

            double? fitAngle = null;
            double bestExcess = double.PositiveInfinity;
            double bestW = baseBounds.Width, bestH = baseBounds.Height;

            void ProbeAngles(IEnumerable<double> angleSet)
            {
                foreach (double deg in angleSet)
                {
                    var b = deg == 0 ? baseBounds : NestingPolygonGeometry.Build(p, deg, false).Bounds;
                    double exX = b.Width - usableW;
                    double exY = b.Height - usableH;
                    if (exX <= 1e-6 && exY <= 1e-6)
                    {
                        fitAngle = deg;
                        return;
                    }
                    double excess = Math.Max(exX, exY);
                    if (excess < bestExcess)
                    {
                        bestExcess = excess;
                        bestW = b.Width;
                        bestH = b.Height;
                    }
                }
            }

            ProbeAngles(probeAngles);
            if (!fitAngle.HasValue && step == 1)
            {
                var oneDegAngles = Enumerable.Range(0, 360).Where(a => a % 5 != 0).Select(a => (double)a);
                ProbeAngles(oneDegAngles);
            }

            if (!fitAngle.HasValue)
            {
                string angleNote = "";
                if (step > 15)
                {
                    for (int deg = 15; deg < 180; deg += 15)
                    {
                        if (deg % step == 0) continue;
                        var fb = NestingPolygonGeometry.Build(p, deg, false).Bounds;
                        if (fb.Width <= usableW + 1e-6 && fb.Height <= usableH + 1e-6)
                        {
                            anyAngleHint = true;
                            angleNote = CoreLoc.T(
                                $" (при шаге 15° под {deg}° помещается: {fb.Width:0.#}×{fb.Height:0.#} мм)",
                                $" (fits at {deg}° with 15° step: {fb.Width:0.#}×{fb.Height:0.#} mm)");
                            break;
                        }
                    }
                }
                string sizeStr = Math.Abs(bestW - baseBounds.Width) > 0.2 || Math.Abs(bestH - baseBounds.Height) > 0.2
                    ? $"{baseBounds.Width:0.#}×{baseBounds.Height:0.#} мм, мин. при шаге {step}°: {bestW:0.#}×{bestH:0.#} мм"
                    : $"{baseBounds.Width:0.#}×{baseBounds.Height:0.#} мм";
                string sizeStrEn = Math.Abs(bestW - baseBounds.Width) > 0.2 || Math.Abs(bestH - baseBounds.Height) > 0.2
                    ? $"{baseBounds.Width:0.#}×{baseBounds.Height:0.#} mm, min at {step}° step: {bestW:0.#}×{bestH:0.#} mm"
                    : $"{baseBounds.Width:0.#}×{baseBounds.Height:0.#} mm";

                failures.Add(CoreLoc.T(
                    $"• № {i + 1} «{p.Name}» ({sizeStr}) не помещается в рабочую зону {usableW:0.#}×{usableH:0.#} мм{angleNote}",
                    $"• #{i + 1} \"{p.Name}\" ({sizeStrEn}) exceeds usable sheet area {usableW:0.#}×{usableH:0.#} mm{angleNote}"));
                continue;
            }

            // Single-part safety check (catches overly complex contours or unsupported geometry right away)
            var singleCheck = new NestingResult { Options = options };
            var sh = new NestingSheet { Index = 0 };
            sh.Placements.Add(new NestingPlacement(p, 1, options.MarginMm, options.MarginMm, 0, fitAngle.Value, false));
            singleCheck.Sheets.Add(sh);
            if (!LayoutSafety.Validate(singleCheck, 0, out var safetyReason))
            {
                failures.Add(CoreLoc.T(
                    $"• № {i + 1} «{p.Name}»: {safetyReason}",
                    $"• #{i + 1} \"{p.Name}\": {safetyReason}"));
            }
        }

        if (failures.Count == 0) return;

        var rep = parts[0];
        string groupInfoRu = !string.IsNullOrWhiteSpace(rep.Material) && rep.ThicknessMm > 0
            ? $" ({rep.Material} {rep.ThicknessMm:0.#} мм)"
            : "";
        string groupInfoEn = !string.IsNullOrWhiteSpace(rep.Material) && rep.ThicknessMm > 0
            ? $" ({rep.Material} {rep.ThicknessMm:0.#} mm)"
            : "";

        var shown = failures.Take(8).ToList();
        if (failures.Count > 8)
            shown.Add(CoreLoc.T($"… и ещё {failures.Count - 8} дет.", $"… and {failures.Count - 8} more part(s)"));

        string hint = anyAngleHint
            ? CoreLoc.T(
                "Увеличьте размер листа, уменьшите отступ или выберите меньший шаг угла поворота (например, 15° или «Любой»).",
                "Increase sheet size, reduce margin, or choose a finer rotation step (e.g. 15° or Any).")
            : CoreLoc.T(
                "Увеличьте размер листа или уменьшите отступ от края (для этой группы в «Заготовках»).",
                "Increase sheet size or reduce edge margin (in the Stock tab for this group).");

        throw new InvalidOperationException(CoreLoc.T(
            $"Невозможно выполнить раскладку на листе {options.SheetWidthMm:0.#}×{options.SheetHeightMm:0.#} мм{groupInfoRu} (отступ {options.MarginMm:0.#} мм, шаг угла {step}°):\n\n{string.Join("\n", shown)}\n\n{hint}",
            $"Cannot nest on sheet {options.SheetWidthMm:0.#}×{options.SheetHeightMm:0.#} mm{groupInfoEn} (margin {options.MarginMm:0.#} mm, rotation step {step}°):\n\n{string.Join("\n", shown)}\n\n{hint}"));
    }
}






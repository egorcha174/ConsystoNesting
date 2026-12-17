using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Consysto.Nesting.Core;

/// <summary>
/// Improves an existing, validated layout in place conceptually: every operation works on a
/// snapshot, and a candidate is adopted only when it preserves the complete part inventory,
/// passes independent geometry validation, and strictly improves the best known objective.
/// </summary>
public static class NestingImprovementOptimizer
{
    private sealed class PlacementIdentityComparer : IEqualityComparer<(PartDefinition Part, int Instance)>
    {
        public bool Equals((PartDefinition Part, int Instance) x, (PartDefinition Part, int Instance) y)
            => ReferenceEquals(x.Part, y.Part) && x.Instance == y.Instance;

        public int GetHashCode((PartDefinition Part, int Instance) value)
            => HashCode.Combine(RuntimeHelpers.GetHashCode(value.Part), value.Instance);
    }

    public static NestingResult ImproveExistingLayout(
        NestingResult source,
        TimeSpan budget,
        int rotationStepDegrees = 90,
        Action<string>? report = null,
        CancellationToken cancellationToken = default,
        double minimumRemnantDimensionMm = 100.0)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (rotationStepDegrees < 1 || rotationStepDegrees > 90 || 90 % rotationStepDegrees != 0)
            throw new ArgumentOutOfRangeException(nameof(rotationStepDegrees));
        if (minimumRemnantDimensionMm < 0 || !double.IsFinite(minimumRemnantDimensionMm))
            throw new ArgumentOutOfRangeException(nameof(minimumRemnantDimensionMm));
        if (!LayoutSafety.ValidateAll(source, out var reason))
            throw new ArgumentException($"The existing layout is not safe: {reason}", nameof(source));
        if (source.Sheets.Count == 0 || budget <= TimeSpan.Zero)
            return Clone(source);
        if (!HasCompatibleSheets(source))
            return ImproveMixedSheets(source, budget, rotationStepDegrees, report, cancellationToken);

        var watch = Stopwatch.StartNew();
        var best = Clone(source);
        var inventory = BuildInventory(best);
        double bestScore = NestingQuality.EffectiveScore(best);

        bool TryAdopt(string stage, NestingResult? candidate)
        {
            if (candidate == null || candidate.TotalCount != best.TotalCount || !HasInventory(candidate, inventory))
                return false;
            if (!LayoutSafety.ValidateAll(candidate, out _))
                return false;

            RestorePlacementMetadata(best, candidate);
            double candidateScore = NestingQuality.EffectiveScore(candidate);
            bool better = candidate.Sheets.Count < best.Sheets.Count ||
                (candidate.Sheets.Count == best.Sheets.Count && candidateScore + 1e-6 < bestScore);
            if (!better) return false;

            best = Clone(candidate);
            bestScore = candidateScore;
            report?.Invoke($"{stage}: {best.Sheets.Count} sheet(s), {best.TotalCount} parts");
            return true;
        }

        while (!cancellationToken.IsCancellationRequested && watch.Elapsed < budget)
        {
            bool improvedThisPass = false;
            TimeSpan Remaining() => budget - watch.Elapsed;
            TimeSpan Slice(double fraction)
            {
                var remaining = Remaining();
                return remaining <= TimeSpan.Zero
                    ? TimeSpan.Zero
                    : TimeSpan.FromTicks(Math.Max(1, (long)(remaining.Ticks * fraction)));
            }

            if (best.Sheets.Count > 1 && Remaining() > TimeSpan.FromMilliseconds(100))
            {
                var slice = Slice(0.24);
                var input = Clone(best);
                var candidate = RasterBitmaskPacker.RefillEarlierSheets(
                    input, rotationStepDegrees, slice, cancellationToken, out int moved);
                if (moved > 0 && candidate != null)
                {
                    if (TryAdopt("Raster free-zone refill", candidate)) improvedThisPass = true;
                    if (!cancellationToken.IsCancellationRequested && Remaining() > TimeSpan.FromMilliseconds(100))
                    {
                        var tailCandidate = RasterBitmaskPacker.RepackTrailingSheet(
                            Clone(candidate), rotationStepDegrees, Slice(0.12), cancellationToken,
                            minimumRemnantDimensionMm: minimumRemnantDimensionMm);
                        if (TryAdopt("Refill tail repack", tailCandidate)) improvedThisPass = true;
                    }
                }
            }

            if (!cancellationToken.IsCancellationRequested && Remaining() > TimeSpan.FromMilliseconds(100))
            {
                var slice = Slice(0.12);
                if (slice > TimeSpan.Zero)
                {
                    var candidate = FrameHolePacker.TryPackHoles(
                        Clone(best), rotationStepDegrees, slice, report, cancellationToken);
                    if (TryAdopt("Frame-hole packing", candidate)) improvedThisPass = true;
                }
            }

            if (best.Sheets.Count > 1 && !cancellationToken.IsCancellationRequested && Remaining() > TimeSpan.FromMilliseconds(100))
            {
                var slice = Slice(0.22);
                var candidate = DistributedTailEliminator.TryEliminateTrailingSheet(
                    Clone(best), slice, rotationStepDegrees, report, cancellationToken);
                if (TryAdopt("Distributed tail elimination", candidate)) improvedThisPass = true;
                if (candidate != null && candidate.Sheets.Count > 1 &&
                    !cancellationToken.IsCancellationRequested && Remaining() > TimeSpan.FromMilliseconds(100))
                {
                    var tailCandidate = RasterBitmaskPacker.RepackTrailingSheet(
                        Clone(candidate), rotationStepDegrees, Slice(0.10), cancellationToken,
                        minimumRemnantDimensionMm: minimumRemnantDimensionMm);
                    if (TryAdopt("DTE tail repack", tailCandidate)) improvedThisPass = true;
                }
            }

            if (best.Sheets.Count > 1 && !cancellationToken.IsCancellationRequested && Remaining() > TimeSpan.FromMilliseconds(100))
            {
                var slice = Slice(0.10);
                var candidate = RasterBitmaskPacker.RepackTrailingSheet(
                    Clone(best), rotationStepDegrees, slice, cancellationToken,
                    minimumRemnantDimensionMm: minimumRemnantDimensionMm);
                if (TryAdopt("Trailing-sheet repack", candidate)) improvedThisPass = true;
            }

            if (best.Sheets.Count > 1 && !cancellationToken.IsCancellationRequested && Remaining() > TimeSpan.FromMilliseconds(100))
            {
                var slice = Slice(0.14);
                var candidate = SheetRebalancer.Rebalance(
                    Clone(best), slice, rotationStepDegrees, report, cancellationToken);
                if (TryAdopt("Cross-sheet rebalance", candidate)) improvedThisPass = true;
            }

            if (best.Sheets.Count > 1 && !cancellationToken.IsCancellationRequested && Remaining() > TimeSpan.FromMilliseconds(100))
            {
                var slice = Slice(0.10);
                var candidate = SparrowSeparationSolver.TryEliminateLastSheet(
                    Clone(best), slice, rotationStepDegrees, report, cancellationToken);
                if (TryAdopt("Sparrow separation", candidate)) improvedThisPass = true;
            }

            if (best.Sheets.Count > 1 && !cancellationToken.IsCancellationRequested && Remaining() > TimeSpan.FromMilliseconds(100))
            {
                var slice = Slice(0.08);
                var candidate = RasterBitmaskPacker.RepackSecondarySheets(
                    Clone(best), rotationStepDegrees, slice, cancellationToken, out int repacked);
                if (repacked > 0 && TryAdopt("Secondary-sheet repack", candidate)) improvedThisPass = true;
            }

            if (!improvedThisPass)
                break;
        }
        return best;
    }

    private static NestingResult ImproveMixedSheets(
        NestingResult source,
        TimeSpan budget,
        int rotationStepDegrees,
        Action<string>? report,
        CancellationToken cancellationToken)
    {
        var best = Clone(source);
        var watch = Stopwatch.StartNew();
        double bestScore = NestingQuality.EffectiveScore(best);
        for (int i = 0; i < best.Sheets.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested) break;
            var remaining = budget - watch.Elapsed;
            if (remaining <= TimeSpan.FromMilliseconds(100)) break;
            int sheetsLeft = best.Sheets.Count - i;
            var slice = TimeSpan.FromTicks(Math.Max(1, remaining.Ticks / Math.Max(1, sheetsLeft)));
            var sourceSheet = best.Sheets[i];
            var sheetOptions = best.OptionsFor(sourceSheet);
            var oneSheet = new NestingResult { Options = sheetOptions };
            var one = new NestingSheet
            {
                Index = 0,
                ThicknessMm = sourceSheet.ThicknessMm,
                Material = sourceSheet.Material,
                Options = sheetOptions
            };
            one.Placements.AddRange(sourceSheet.Placements.Select(p => p with { SheetIndex = 0 }));
            one.Graphics.AddRange(sourceSheet.Graphics);
            oneSheet.Sheets.Add(one);

            var candidate = FrameHolePacker.TryPackHoles(oneSheet, rotationStepDegrees, slice, report, cancellationToken);
            if (candidate.TotalCount != oneSheet.TotalCount ||
                !HasInventory(candidate, BuildInventory(oneSheet)) ||
                !LayoutSafety.ValidateAll(candidate, out _))
                continue;
            RestorePlacementMetadata(oneSheet, candidate);
            if (NestingQuality.EffectiveScore(candidate) + 1e-6 >= NestingQuality.EffectiveScore(oneSheet))
                continue;

            var trial = Clone(best);
            var target = trial.Sheets[i];
            target.Placements.Clear();
            target.Placements.AddRange(candidate.Sheets.SelectMany(s => s.Placements)
                .Select(p => p with { SheetIndex = i }));
            double trialScore = NestingQuality.EffectiveScore(trial);
            if (LayoutSafety.ValidateAll(trial, out _) && trialScore + 1e-6 < bestScore)
            {
                best = trial;
                bestScore = trialScore;
                report?.Invoke($"Local improvement on sheet {i + 1}: {best.TotalCount} parts preserved");
            }
        }
        return bestScore + 1e-6 < NestingQuality.EffectiveScore(source) ? best : Clone(source);
    }
    private static bool HasCompatibleSheets(NestingResult layout)
    {
        if (layout.Sheets.Count < 2) return true;
        var first = layout.Sheets[0];
        var options = layout.OptionsFor(first);
        return layout.Sheets.All(sheet =>
            string.Equals(sheet.Material, first.Material, StringComparison.OrdinalIgnoreCase) &&
            Math.Abs(sheet.ThicknessMm - first.ThicknessMm) <= 1e-6 &&
            layout.OptionsFor(sheet) == options);
    }

    private static HashSet<(PartDefinition Part, int Instance)> BuildInventory(NestingResult layout)
        => layout.Sheets.SelectMany(sheet => sheet.Placements)
            .Select(placement => (placement.Part, placement.Instance))
            .ToHashSet(new PlacementIdentityComparer());

    private static bool HasInventory(
        NestingResult candidate,
        HashSet<(PartDefinition Part, int Instance)> expected)
    {
        var actual = BuildInventory(candidate);
        return actual.Count == candidate.TotalCount && actual.SetEquals(expected);
    }

    private static void RestorePlacementMetadata(NestingResult previous, NestingResult candidate)
    {
        var byIdentity = previous.Sheets.SelectMany(sheet => sheet.Placements)
            .ToDictionary(placement => (placement.Part, placement.Instance),
                placement => placement, new PlacementIdentityComparer());
        foreach (var sheet in candidate.Sheets)
        {
            for (int i = 0; i < sheet.Placements.Count; i++)
            {
                var placement = sheet.Placements[i];
                if (!byIdentity.TryGetValue((placement.Part, placement.Instance), out var old))
                    continue;
                sheet.Placements[i] = placement with
                {
                    Id = old.Id,
                    GroupId = old.GroupId,
                    Cam = old.Cam
                };
            }
        }
    }

    private static NestingResult Clone(NestingResult source)
    {
        var clone = new NestingResult { Options = source.Options };
        foreach (var sheet in source.Sheets)
        {
            var copy = new NestingSheet
            {
                Index = sheet.Index,
                ThicknessMm = sheet.ThicknessMm,
                Material = sheet.Material,
                Options = sheet.Options
            };
            copy.Placements.AddRange(sheet.Placements);
            copy.Graphics.AddRange(sheet.Graphics);
            clone.Sheets.Add(copy);
        }
        return clone;
    }
}
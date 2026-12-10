using System.Diagnostics;

namespace Consysto.Nesting.Core;

/// <summary>
/// Cross-sheet pair rebalancer: detects under-filled earlier sheets (e.g. &lt; 68% usable area)
/// or sparse trailing sheets, jointly repacks a pair of sheets (e.g. Sheet A + trailing Sheet B)
/// via SkeletonContourPacker / FastRectanglePacker / ContourPocketRefiner, and commits the
/// result only if it strictly reduces sheet count or improves EffectiveScore with full validation.
/// </summary>
public static class SheetRebalancer
{
    public static NestingResult Rebalance(
        NestingResult source,
        TimeSpan budget,
        int rotationStep = 90,
        Action<string>? report = null,
        CancellationToken cancellationToken = default)
    {
        if (source.Sheets.Count < 2 || budget <= TimeSpan.FromSeconds(1.0))
            return source;

        var sw = Stopwatch.StartNew();
        var best = source;
        double bestScore = NestingQuality.EffectiveScore(best);
        var options = source.Options;
        double usableArea = Math.Max(1, (options.SheetWidthMm - 2 * options.MarginMm) *
                                        (options.SheetHeightMm - 2 * options.MarginMm));

        // Build candidate sheet pairs to jointly repack:
        // 1) Most under-filled earlier sheet + last sheet
        // 2) Second-to-last sheet + last sheet
        // 3) Sheet 0 + Sheet 1 (if >= 3 sheets and Sheet 0 is under-filled)
        var pairs = BuildPairs(best, usableArea);
        foreach (var (idxA, idxB) in pairs)
        {
            if (sw.Elapsed >= budget || cancellationToken.IsCancellationRequested) break;
            if (idxA < 0 || idxB < 0 || idxA >= best.Sheets.Count || idxB >= best.Sheets.Count || idxA == idxB)
                continue;

            var shA = best.Sheets[idxA];
            var shB = best.Sheets[idxB];
            if (shA.Placements.Count == 0 || shB.Placements.Count == 0) continue;

            var combined = shA.Placements.Concat(shB.Placements).ToList();
            if (combined.Count < 4) continue;

            report?.Invoke(CoreLoc.T($"Ребаланс листов {idxA + 1} и {idxB + 1} ({combined.Count} дет.)...", $"Rebalancing sheets {idxA + 1} & {idxB + 1} ({combined.Count} parts)..."));

            // Group placements by exact PartDefinition reference to rebuild original (Part, Instance) safely
            var groups = combined.GroupBy(p => p.Part, ReferenceEqualityComparer.Instance).ToList();
            var tempParts = new PartDefinition[groups.Count];
            var origQueues = new Dictionary<PartDefinition, Queue<(PartDefinition Part, int Instance)>>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < groups.Count; i++)
            {
                var origPart = (PartDefinition)groups[i].Key!;
                var tp = origPart with { Quantity = groups[i].Count() };
                tempParts[i] = tp;
                origQueues[tp] = new Queue<(PartDefinition, int)>(groups[i].Select(pl => (pl.Part, pl.Instance)));
            }

            double remSec = Math.Max(1.0, (budget - sw.Elapsed).TotalSeconds);
            var pairBudget = TimeSpan.FromSeconds(Math.Min(remSec, Math.Max(4.0, budget.TotalSeconds * 0.55)));

            // Run SkeletonContourPacker on the combined pair of sheets
            var repacked = SkeletonContourPacker.TryPack(
                tempParts,
                options,
                pairBudget,
                rotationStep: rotationStep,
                report: null,
                cancellationToken: cancellationToken);

            // Also test FastRectanglePacker + ContourPocketRefiner quickly if budget allows
            NestingResult? mr = null;
            try
            {
                mr = FastRectanglePacker.Pack(tempParts, options, attempts: 35);
                if (sw.Elapsed < budget - TimeSpan.FromSeconds(1.0))
                {
                    var refMr = ContourPocketRefiner.Refine(mr, TimeSpan.FromSeconds(Math.Min(3.0, Math.Max(0.5, (budget - sw.Elapsed).TotalSeconds * 0.4))),
                        rotationStep: 90, null, cancellationToken);
                    mr = refMr.Layout;
                }
            }
            catch { mr = null; }

            var candidateSub = PickBetter(repacked, mr);
            if (candidateSub == null || candidateSub.Sheets.Count > 2)
                continue;

            // Map temporary PartDefinitions back to original references & instances
            var merged = SpliceBack(best, idxA, idxB, candidateSub, origQueues);
            if (merged == null || merged.TotalCount != best.TotalCount)
                continue;
            if (!LayoutSafety.ValidateAll(merged, out _))
                continue;

            double candScore = NestingQuality.EffectiveScore(merged);
            if (merged.Sheets.Count < best.Sheets.Count || candScore + 1e-6 < bestScore)
            {
                best = merged;
                bestScore = candScore;
                report?.Invoke(CoreLoc.T($"Ребаланс улучшил расклад: {best.Sheets.Count} лист(ов)", $"Rebalance improved layout: {best.Sheets.Count} sheet(s)"));
            }
        }

        return best;
    }

    private static List<(int A, int B)> BuildPairs(NestingResult layout, double usableArea)
    {
        int n = layout.Sheets.Count;
        var utils = layout.Sheets.Select((sh, i) =>
        {
            double mat = sh.Placements.Sum(p =>
            {
                try { return NestingPolygonGeometry.Build(p.Part, 0, false).MaterialAreaMm2; }
                catch { return p.Part.Bounds.Width * p.Part.Bounds.Height; }
            });
            return (Idx: i, Util: mat / usableArea, Count: sh.Placements.Count);
        }).ToList();

        var pairs = new List<(int, int)>();
        int last = n - 1;
        // Pair most under-filled earlier sheet with last sheet
        var underFilled = utils.Take(n - 1).OrderBy(x => x.Util).FirstOrDefault();
        if (underFilled.Count > 0)
            pairs.Add((underFilled.Idx, last));

        // Pair second-to-last with last
        if (n - 2 != underFilled.Idx)
            pairs.Add((n - 2, last));

        // Pair sheet 0 with sheet 1 if there are >= 3 sheets and either is under-filled
        if (n >= 3 && (utils[0].Util < 0.65 || utils[1].Util < 0.65))
            pairs.Add((0, 1));

        return pairs;
    }

    private static NestingResult? PickBetter(NestingResult? a, NestingResult? b)
    {
        if (a == null) return b;
        if (b == null) return a;
        return NestingQuality.EffectiveScore(a) <= NestingQuality.EffectiveScore(b) ? a : b;
    }

    private static NestingResult? SpliceBack(
        NestingResult full,
        int idxA,
        int idxB,
        NestingResult sub,
        Dictionary<PartDefinition, Queue<(PartDefinition Part, int Instance)>> origQueues)
    {
        // Clone queues so we never corrupt state on failure
        var queues = origQueues.ToDictionary(
            kv => kv.Key,
            kv => new Queue<(PartDefinition Part, int Instance)>(kv.Value),
            (IEqualityComparer<PartDefinition>)ReferenceEqualityComparer.Instance);

        var res = new NestingResult { Options = full.Options };
        int newIdx = 0;

        for (int si = 0; si < full.Sheets.Count; si++)
        {
            if (si == idxB) continue; // B's placements will come from sub.Sheets[1] if present
            if (si == idxA)
            {
                // Add sub.Sheets[0] in place of idxA
                if (sub.Sheets.Count >= 1 && sub.Sheets[0].Placements.Count > 0)
                {
                    var ns = new NestingSheet { Index = newIdx };
                    foreach (var p in sub.Sheets[0].Placements)
                    {
                        if (!queues.TryGetValue(p.Part, out var q) || q.Count == 0) return null;
                        var orig = q.Dequeue();
                        ns.Placements.Add(p with { Part = orig.Part, Instance = orig.Instance, SheetIndex = newIdx });
                    }
                    res.Sheets.Add(ns);
                    newIdx++;
                }
                continue;
            }

            var untouched = new NestingSheet { Index = newIdx };
            foreach (var p in full.Sheets[si].Placements)
                untouched.Placements.Add(p with { SheetIndex = newIdx });
            if (untouched.Placements.Count > 0)
            {
                res.Sheets.Add(untouched);
                newIdx++;
            }
        }

        // Append sub.Sheets[1..] at the end (keeping earlier sheets denser first)
        for (int ssi = 1; ssi < sub.Sheets.Count; ssi++)
        {
            if (sub.Sheets[ssi].Placements.Count == 0) continue;
            var ns = new NestingSheet { Index = newIdx };
            foreach (var p in sub.Sheets[ssi].Placements)
            {
                if (!queues.TryGetValue(p.Part, out var q) || q.Count == 0) return null;
                var orig = q.Dequeue();
                ns.Placements.Add(p with { Part = orig.Part, Instance = orig.Instance, SheetIndex = newIdx });
            }
            res.Sheets.Add(ns);
            newIdx++;
        }

        return res;
    }
}

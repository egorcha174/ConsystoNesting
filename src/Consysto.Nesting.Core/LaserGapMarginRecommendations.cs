namespace Consysto.Nesting.Core;

/// <summary>
/// One thickness-range rule for recommended fiber-laser nesting gap and sheet edge margin.
/// </summary>
public sealed record GapMarginRule(
    double MaxThicknessMm,
    double GapMm,
    double MarginMm,
    string RangeLabelRu,
    string RangeLabelEn);

/// <summary>
/// Industrial fiber-laser nesting recommendations for part-to-part gap and sheet edge margin
/// based on sheet thickness (calibrated to 3 mm -> 8 mm gap, 10 mm margin).
/// </summary>
public static class LaserGapMarginRecommendations
{
    public static IReadOnlyList<GapMarginRule> Rules { get; } =
    [
        new(1.0, 4.0, 8.0, "до 1,0 мм", "up to 1.0 mm"),
        new(1.5, 5.0, 8.0, "1,2 – 1,5 мм", "1.2 – 1.5 mm"),
        new(2.0, 6.0, 10.0, "2,0 мм", "2.0 mm"),
        new(3.0, 8.0, 10.0, "2,5 – 3,0 мм", "2.5 – 3.0 mm"),
        new(5.0, 10.0, 10.0, "4,0 – 5,0 мм", "4.0 – 5.0 mm"),
        new(6.0, 10.0, 12.0, "6,0 мм", "6.0 mm"),
        new(8.0, 12.0, 12.0, "8,0 мм", "8.0 mm"),
        new(10.0, 14.0, 15.0, "10,0 мм", "10.0 mm"),
        new(14.0, 16.0, 15.0, "12,0 – 14,0 мм", "12.0 – 14.0 mm"),
        new(20.0, 20.0, 20.0, "16,0 – 20,0 мм", "16.0 – 20.0 mm"),
        new(double.PositiveInfinity, 25.0, 20.0, "свыше 20,0 мм", "over 20.0 mm")
    ];

    public static (double GapMm, double MarginMm) Recommend(double thicknessMm)
    {
        if (!double.IsFinite(thicknessMm) || thicknessMm <= 0)
            return (8.0, 10.0);

        foreach (var rule in Rules)
        {
            if (thicknessMm <= rule.MaxThicknessMm + 1e-6)
                return (rule.GapMm, rule.MarginMm);
        }

        return (25.0, 20.0);
    }

    public static double ResolveDominantThicknessMm(
        IReadOnlyList<PartDefinition>? parts,
        NestingResult? layout = null,
        int activeSheetIndex = 0)
    {
        if (layout != null && activeSheetIndex >= 0 && activeSheetIndex < layout.Sheets.Count)
        {
            var sh = layout.Sheets[activeSheetIndex];
            if (double.IsFinite(sh.ThicknessMm) && sh.ThicknessMm > 0)
                return sh.ThicknessMm;

            if (sh.Placements.Count > 0)
            {
                var placedWinner = sh.Placements
                    .Where(p => double.IsFinite(p.Part.ThicknessMm) && p.Part.ThicknessMm > 0)
                    .GroupBy(p => Math.Round(p.Part.ThicknessMm, 2))
                    .OrderByDescending(g => g.Count())
                    .ThenByDescending(g => g.Key)
                    .Select(g => g.Key)
                    .FirstOrDefault();
                if (placedWinner > 0)
                    return placedWinner;
            }
        }

        if (parts != null && parts.Count > 0)
        {
            var partsWinner = parts
                .Where(p => double.IsFinite(p.ThicknessMm) && p.ThicknessMm > 0)
                .GroupBy(p => Math.Round(p.ThicknessMm, 2))
                .OrderByDescending(g => g.Sum(x => Math.Max(1, x.Quantity)))
                .ThenByDescending(g => g.Key)
                .Select(g => g.Key)
                .FirstOrDefault();
            if (partsWinner > 0)
                return partsWinner;
        }

        return 0.0;
    }
}

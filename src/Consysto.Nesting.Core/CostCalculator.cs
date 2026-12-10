using System;
using System.Collections.Generic;
using System.Linq;
using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

public enum MetalCostMode
{
    PartMass = 0,
    BlankMass = 1,
    SheetArea = 2,
    None = 3
}

public sealed record CuttingPriceRate(
    string Material,
    double ThicknessMm,
    double CutPricePerMeter,
    double PiercePrice,
    double MetalPricePerKg = 0,
    double MetalPricePerM2 = 0,
    double BendPrice = 0);

public sealed record CostCalculatorSettings(
    string CurrencySymbol,
    MetalCostMode MetalMode,
    bool IncludeBends,
    double DefaultBendPrice,
    double MarkupPercent,
    IReadOnlyList<CuttingPriceRate> PriceList)
{
    public static CostCalculatorSettings Default { get; } = new(
        "₽",
        MetalCostMode.PartMass,
        false,
        30,
        0,
        BuildDefaultPriceList());

    private static IReadOnlyList<CuttingPriceRate> BuildDefaultPriceList() => new CuttingPriceRate[]
    {
        // Черная сталь (ориентировочные базовые тарифы)
        new("Сталь", 0.5, 40, 3, 85, 0, 20),
        new("Сталь", 0.8, 40, 3, 85, 0, 20),
        new("Сталь", 1.0, 50, 3, 85, 0, 20),
        new("Сталь", 1.5, 50, 3, 85, 0, 25),
        new("Сталь", 2.0, 50, 6, 85, 0, 25),
        new("Сталь", 3.0, 65, 6, 85, 0, 30),
        new("Сталь", 4.0, 65, 6, 85, 0, 35),
        new("Сталь", 5.0, 90, 7.5, 85, 0, 40),
        new("Сталь", 6.0, 115, 9, 85, 0, 50),
        new("Сталь", 8.0, 160, 11.7, 85, 0, 65),
        new("Сталь", 10.0, 210, 15, 85, 0, 80),
        new("Сталь", 12.0, 300, 15, 85, 0, 100),
        new("Сталь", 14.0, 300, 15, 85, 0, 120),
        new("Сталь", 16.0, 500, 15, 85, 0, 140),
        new("Сталь", 20.0, 500, 20, 85, 0, 180),

        // Нержавеющая сталь
        new("Нержавеющая сталь", 0.5, 80, 4, 400, 0, 25),
        new("Нержавеющая сталь", 1.0, 100, 5, 400, 0, 25),
        new("Нержавеющая сталь", 1.5, 100, 5, 400, 0, 30),
        new("Нержавеющая сталь", 2.0, 110, 8, 400, 0, 35),
        new("Нержавеющая сталь", 3.0, 130, 10, 400, 0, 40),
        new("Нержавеющая сталь", 4.0, 150, 12, 400, 0, 50),
        new("Нержавеющая сталь", 5.0, 180, 14, 400, 0, 60),
        new("Нержавеющая сталь", 6.0, 230, 16, 400, 0, 70),
        new("Нержавеющая сталь", 8.0, 320, 22, 400, 0, 90),
        new("Нержавеющая сталь", 10.0, 420, 28, 400, 0, 110),
        new("Нержавеющая сталь", 12.0, 600, 35, 400, 0, 130),

        // Алюминий
        new("Алюминий", 1.0, 70, 4, 400, 0, 25),
        new("Алюминий", 1.5, 80, 4, 400, 0, 25),
        new("Алюминий", 2.0, 90, 6, 400, 0, 30),
        new("Алюминий", 3.0, 110, 8, 400, 0, 35),
        new("Алюминий", 4.0, 130, 10, 400, 0, 45),
        new("Алюминий", 5.0, 160, 12, 400, 0, 55),
        new("Алюминий", 6.0, 200, 14, 400, 0, 65),
        new("Алюминий", 8.0, 280, 18, 400, 0, 85),
        new("Алюминий", 10.0, 360, 24, 400, 0, 100),
    };
}

public sealed record CostEstimatePartRow(
    string Name,
    string Material,
    double ThicknessMm,
    int Quantity,
    double AreaMm2,
    double BlankAreaMm2,
    double CutLengthMm,
    double EngraveLengthMm,
    int PierceCount,
    int BendCount,
    double MassKg,
    double BlankMassKg,
    double MetalCost,
    double CutCost,
    double PierceCost,
    double BendCost,
    double TotalCost,
    string MatchedRateInfo);

public sealed record CostEstimateReport(
    string CurrencySymbol,
    MetalCostMode MetalMode,
    bool IncludeBends,
    double MarkupPercent,
    int SheetCount,
    int PartCount,
    double TotalCutLengthMm,
    double TotalEngraveLengthMm,
    int TotalPierces,
    int TotalBends,
    double TotalPartMassKg,
    double TotalBlankMassKg,
    double TotalStockMassKg,
    double TotalRemnantMassKg,
    double MetalCost,
    double CutCost,
    double PierceCost,
    double BendCost,
    double SubtotalCost,
    double MarkupCost,
    double TotalCost,
    double RemnantValueEstimate,
    IReadOnlyList<CostEstimatePartRow> Parts,
    IReadOnlyList<string> Warnings);

/// <summary>Calculates laser cutting cost estimate from nested layout or part list using configurable price rates.</summary>
public static class CostCalculator
{
    public static CostEstimateReport Calculate(
        IReadOnlyList<PartDefinition> parts,
        NestingResult? layout,
        CostCalculatorSettings? costSettings = null,
        ProductionSettings? prodSettings = null)
    {
        ArgumentNullException.ThrowIfNull(parts);
        costSettings ??= CostCalculatorSettings.Default;
        prodSettings ??= ProductionSettings.Default;

        string currency = string.IsNullOrWhiteSpace(costSettings.CurrencySymbol) ? "₽" : costSettings.CurrencySymbol.Trim();
        var warnings = new List<string>();
        var partRows = new List<CostEstimatePartRow>();

        // Determine part quantities from layout if available, otherwise from parts list
        var partQuantities = new Dictionary<PartDefinition, int>(ReferenceEqualityComparer.Instance);
        if (layout != null && layout.Sheets.Count > 0 && layout.Sheets.Any(s => s.Placements.Count > 0))
        {
            foreach (var pl in layout.Sheets.SelectMany(s => s.Placements))
            {
                partQuantities.TryGetValue(pl.Part, out int cur);
                partQuantities[pl.Part] = cur + 1;
            }
        }
        else
        {
            foreach (var p in parts)
            {
                if (p.Quantity <= 0) continue;
                partQuantities.TryGetValue(p, out int cur);
                partQuantities[p] = cur + p.Quantity;
            }
        }

        double totalCutMm = 0;
        double totalEngMm = 0;
        int totalPierces = 0;
        int totalBends = 0;
        double totalPartMassKg = 0;
        double totalBlankMassKg = 0;
        double totalMetalCost = 0;
        double totalCutCost = 0;
        double totalPierceCost = 0;
        double totalBendCost = 0;
        int totalPartCount = 0;

        foreach (var kv in partQuantities.OrderBy(x => x.Key.Name, StringComparer.OrdinalIgnoreCase))
        {
            var part = kv.Key;
            int qty = kv.Value;
            totalPartCount += qty;

            double areaMm2 = NestingPolygonGeometry.Build(part, 0, false).MaterialAreaMm2;
            double blankAreaMm2 = Math.Max(0, part.Bounds.Width * part.Bounds.Height);
            var (cutLenMm, pierces) = MeasureLayer(part.Geometry.Elements.Where(e => e.Layer.Equals("CUT", StringComparison.OrdinalIgnoreCase)));
            var (engLenMm, _) = MeasureLayer(part.Geometry.Elements.Where(e => e.Layer.Equals("ENGRAVE", StringComparison.OrdinalIgnoreCase)));

            double density = prodSettings.DensityFor(part.Material);
            if (!prodSettings.HasDensityFor(part.Material))
            {
                warnings.Add(CoreLoc.T(
                    $"Для материала «{part.Material}» использована плотность по умолчанию {density:F0} кг/м³.",
                    $"Default density {density:F0} kg/m³ used for material \"{part.Material}\"."));
            }
            if (part.ThicknessMm <= 0)
            {
                warnings.Add(CoreLoc.T(
                    $"Для детали «{part.Name}» не задана толщина — масса и тариф определены приближённо.",
                    $"Thickness is not set for part \"{part.Name}\" — mass and rate are approximated."));
            }

            double singlePartMassKg = areaMm2 * Math.Max(0, part.ThicknessMm) * density / 1e9;
            double singleBlankMassKg = blankAreaMm2 * Math.Max(0, part.ThicknessMm) * density / 1e9;
            double massKg = singlePartMassKg * qty;
            double blankMassKg = singleBlankMassKg * qty;

            var (rate, rateNote) = FindBestRate(costSettings.PriceList, part.Material, part.ThicknessMm);
            if (!string.IsNullOrEmpty(rateNote))
                warnings.Add($"{part.Name}: {rateNote}");

            double cutCost = rate != null ? (cutLenMm / 1000.0) * rate.CutPricePerMeter * qty : 0;
            double pierceCost = rate != null ? pierces * rate.PiercePrice * qty : 0;

            int bendsTotal = Math.Max(0, part.BendCount) * qty;
            double bendUnitPrice = rate != null && rate.BendPrice > 0 ? rate.BendPrice : costSettings.DefaultBendPrice;
            double bendCost = costSettings.IncludeBends ? bendsTotal * bendUnitPrice : 0;

            double metalCost = 0;
            if (rate != null)
            {
                switch (costSettings.MetalMode)
                {
                    case MetalCostMode.PartMass:
                        metalCost = ComputeMetalCost(massKg, areaMm2 / 1e6 * qty, rate);
                        break;
                    case MetalCostMode.BlankMass:
                        metalCost = ComputeMetalCost(blankMassKg, blankAreaMm2 / 1e6 * qty, rate);
                        break;
                    case MetalCostMode.SheetArea:
                    case MetalCostMode.None:
                        metalCost = 0;
                        break;
                }
            }

            string rateInfo = rate == null
                ? CoreLoc.T("Тариф не найден", "No rate found")
                : $"{rate.Material} {rate.ThicknessMm:0.##} {CoreLoc.T("мм", "mm")}";

            double rowTotal = RoundMoney(metalCost + cutCost + pierceCost + bendCost);

            totalCutMm += cutLenMm * qty;
            totalEngMm += engLenMm * qty;
            totalPierces += pierces * qty;
            totalBends += bendsTotal;
            totalPartMassKg += massKg;
            totalBlankMassKg += blankMassKg;
            totalCutCost += cutCost;
            totalPierceCost += pierceCost;
            totalBendCost += bendCost;
            if (costSettings.MetalMode is MetalCostMode.PartMass or MetalCostMode.BlankMass)
                totalMetalCost += metalCost;

            partRows.Add(new CostEstimatePartRow(
                part.Name,
                part.Material,
                part.ThicknessMm,
                qty,
                areaMm2,
                blankAreaMm2,
                cutLenMm,
                engLenMm,
                pierces,
                part.BendCount,
                massKg,
                blankMassKg,
                RoundMoney(metalCost),
                RoundMoney(cutCost),
                RoundMoney(pierceCost),
                RoundMoney(bendCost),
                rowTotal,
                rateInfo));
        }

        double totalStockMassKg = 0;
        double totalRemnantMassKg = 0;
        double remnantValueEstimate = 0;
        int sheetCount = layout?.Sheets.Count ?? 0;

        if (layout != null && layout.Sheets.Count > 0)
        {
            var prodReport = ProductionAnalysis.BuildReport(parts, layout, prodSettings);
            totalStockMassKg = prodReport.StockMassKg;
            totalRemnantMassKg = prodReport.RemnantMassKg;

            // Add sheet graphics CUT length & pierces if any
            double sheetGraphicsCutMm = 0;
            int sheetGraphicsPierces = 0;
            foreach (var sh in layout.Sheets)
            {
                var gc = MeasureLayer(sh.Graphics.Where(g => g.Layer.Equals("CUT", StringComparison.OrdinalIgnoreCase))
                    .SelectMany(SheetGraphicGeometry.ToDxfElements));
                sheetGraphicsCutMm += gc.Length;
                sheetGraphicsPierces += gc.Pierces;
            }
            if (sheetGraphicsCutMm > 0 || sheetGraphicsPierces > 0)
            {
                var firstPl = layout.Sheets.SelectMany(s => s.Placements).FirstOrDefault();
                var (gRate, _) = FindBestRate(costSettings.PriceList, firstPl?.Part.Material ?? "Сталь", firstPl?.Part.ThicknessMm ?? 0);
                if (gRate != null)
                {
                    totalCutMm += sheetGraphicsCutMm;
                    totalPierces += sheetGraphicsPierces;
                    totalCutCost += (sheetGraphicsCutMm / 1000.0) * gRate.CutPricePerMeter;
                    totalPierceCost += sheetGraphicsPierces * gRate.PiercePrice;
                }
            }

            // Compute sheet-level metal cost if MetalMode == SheetArea, and remnant value estimate
            double sheetAreaM2 = layout.Options.SheetWidthMm * layout.Options.SheetHeightMm / 1e6;
            foreach (var sh in layout.Sheets)
            {
                var repPart = sh.Placements.Select(p => p.Part).FirstOrDefault() ?? parts.FirstOrDefault();
                if (repPart == null) continue;
                var (sRate, _) = FindBestRate(costSettings.PriceList, repPart.Material, repPart.ThicknessMm);
                if (sRate == null) continue;

                double density = prodSettings.DensityFor(repPart.Material);
                double sheetMassKg = sheetAreaM2 * Math.Max(0, repPart.ThicknessMm) * density / 1e3;
                if (costSettings.MetalMode == MetalCostMode.SheetArea)
                    totalMetalCost += ComputeMetalCost(sheetMassKg, sheetAreaM2, sRate);

                var shProd = prodReport.Sheets.FirstOrDefault(x => x.SheetIndex == sh.Index);
                if (shProd != null && shProd.RemnantAreaMm2 > 0)
                    remnantValueEstimate += ComputeMetalCost(shProd.RemnantMassKg, shProd.RemnantAreaMm2 / 1e6, sRate);
            }
        }
        else if (costSettings.MetalMode == MetalCostMode.SheetArea && totalPartCount > 0)
        {
            warnings.Add(CoreLoc.T(
                "Режим расчёта металла «По листам» требует выполненной раскладки — стоимость металла по листам равна 0.",
                "Sheet-area metal mode requires a nested layout — sheet metal cost is 0."));
        }

        totalMetalCost = RoundMoney(totalMetalCost);
        totalCutCost = RoundMoney(totalCutCost);
        totalPierceCost = RoundMoney(totalPierceCost);
        totalBendCost = RoundMoney(totalBendCost);
        remnantValueEstimate = RoundMoney(remnantValueEstimate);

        double subtotal = RoundMoney(totalMetalCost + totalCutCost + totalPierceCost + totalBendCost);
        double markupPercent = double.IsFinite(costSettings.MarkupPercent) ? costSettings.MarkupPercent : 0;
        double markupCost = RoundMoney(subtotal * (markupPercent / 100.0));
        double totalCost = RoundMoney(subtotal + markupCost);

        return new CostEstimateReport(
            currency,
            costSettings.MetalMode,
            costSettings.IncludeBends,
            markupPercent,
            sheetCount,
            totalPartCount,
            totalCutMm,
            totalEngMm,
            totalPierces,
            totalBends,
            totalPartMassKg,
            totalBlankMassKg,
            totalStockMassKg,
            totalRemnantMassKg,
            totalMetalCost,
            totalCutCost,
            totalPierceCost,
            totalBendCost,
            subtotal,
            markupCost,
            totalCost,
            remnantValueEstimate,
            partRows,
            warnings.Distinct().ToArray());
    }

    private static double ComputeMetalCost(double massKg, double areaM2, CuttingPriceRate rate)
    {
        if (rate.MetalPricePerKg > 0 && massKg > 0)
            return massKg * rate.MetalPricePerKg;
        if (rate.MetalPricePerM2 > 0 && areaM2 > 0)
            return areaM2 * rate.MetalPricePerM2;
        if (rate.MetalPricePerM2 > 0 && massKg == 0 && areaM2 > 0)
            return areaM2 * rate.MetalPricePerM2;
        return 0;
    }

    public static (CuttingPriceRate? Rate, string Warning) FindBestRate(
        IReadOnlyList<CuttingPriceRate> priceList,
        string material,
        double thicknessMm)
    {
        if (priceList == null || priceList.Count == 0)
            return (null, CoreLoc.T("Прайс-лист пуст.", "Price list is empty."));

        string mat = (material ?? "").Trim();
        var matchingMat = priceList
            .Where(r => !string.IsNullOrWhiteSpace(r.Material) &&
                        (string.Equals(r.Material.Trim(), mat, StringComparison.OrdinalIgnoreCase) ||
                         (!string.IsNullOrEmpty(mat) && (mat.Contains(r.Material.Trim(), StringComparison.OrdinalIgnoreCase) ||
                                                         r.Material.Trim().Contains(mat, StringComparison.OrdinalIgnoreCase)))))
            .ToList();

        string warn = "";
        if (matchingMat.Count == 0)
        {
            // Fallback: try "Сталь" or any first available material
            matchingMat = priceList
                .Where(r => r.Material.Contains("Сталь", StringComparison.OrdinalIgnoreCase) ||
                            r.Material.Contains("Steel", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matchingMat.Count == 0)
                matchingMat = priceList.ToList();

            warn = CoreLoc.T(
                $"Для материала «{(string.IsNullOrEmpty(mat) ? "Не указан" : mat)}» не найден тариф — использован «{matchingMat[0].Material}».",
                $"No rate for material \"{(string.IsNullOrEmpty(mat) ? "Unspecified" : mat)}\" — using \"{matchingMat[0].Material}\".");
        }

        var exact = matchingMat.FirstOrDefault(r => Math.Abs(r.ThicknessMm - thicknessMm) <= 0.05);
        if (exact != null)
            return (exact, warn);

        var nearest = matchingMat
            .OrderBy(r => Math.Abs(r.ThicknessMm - thicknessMm))
            .ThenBy(r => r.ThicknessMm >= thicknessMm ? 0 : 1)
            .First();

        if (thicknessMm > 0)
        {
            string thWarn = CoreLoc.T(
                $"Для толщины {thicknessMm:0.##} мм взят ближайший тариф ({nearest.ThicknessMm:0.##} мм).",
                $"Nearest thickness rate ({nearest.ThicknessMm:0.##} mm) used for {thicknessMm:0.##} mm.");
            warn = string.IsNullOrEmpty(warn) ? thWarn : $"{warn} {thWarn}";
        }
        return (nearest, warn);
    }

    private static (double Length, int Pierces) MeasureLayer(IEnumerable<DxfElement> source)
    {
        var es = source.ToArray();
        double len = 0;
        var pts = new List<(double X, double Y)>();
        var edges = new List<(int A, int B)>();
        int closed = 0;

        foreach (var e in es)
        {
            switch (e.Kind)
            {
                case ElementKind.Line:
                    len += Math.Sqrt(Math.Pow(e.X2 - e.X, 2) + Math.Pow(e.Y2 - e.Y, 2));
                    int li = pts.Count;
                    pts.Add((e.X, e.Y));
                    pts.Add((e.X2, e.Y2));
                    edges.Add((li, li + 1));
                    break;
                case ElementKind.Circle:
                    len += 2 * Math.PI * Math.Abs(e.Radius);
                    closed++;
                    break;
                case ElementKind.Arc:
                    len += Math.Abs(e.Radius * e.SweepDegrees * Math.PI / 180.0);
                    if (Math.Abs(Math.Abs(e.SweepDegrees) - 360) < 1e-4)
                    {
                        closed++;
                        break;
                    }
                    double a = e.StartDegrees * Math.PI / 180.0;
                    double z = (e.StartDegrees + e.SweepDegrees) * Math.PI / 180.0;
                    int ai = pts.Count;
                    pts.Add((e.X + e.Radius * Math.Cos(a), e.Y + e.Radius * Math.Sin(a)));
                    pts.Add((e.X + e.Radius * Math.Cos(z), e.Y + e.Radius * Math.Sin(z)));
                    edges.Add((ai, ai + 1));
                    break;
            }
        }

        int n = pts.Count;
        var parent = Enumerable.Range(0, n).ToArray();
        int Find(int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }
            return i;
        }
        void Join(int a, int b)
        {
            a = Find(a);
            b = Find(b);
            if (a != b) parent[b] = a;
        }

        const double eps = 0.05;
        var grid = new Dictionary<(long, long), List<int>>(n);
        foreach (var edge in edges) Join(edge.A, edge.B);
        for (int i = 0; i < n; i++)
        {
            long gx = (long)Math.Floor(pts[i].X / eps);
            long gy = (long)Math.Floor(pts[i].Y / eps);
            for (long dx = -1; dx <= 1; dx++)
                for (long dy = -1; dy <= 1; dy++)
                    if (grid.TryGetValue((gx + dx, gy + dy), out var list))
                        foreach (int j in list)
                            if (Math.Abs(pts[i].X - pts[j].X) <= eps && Math.Abs(pts[i].Y - pts[j].Y) <= eps)
                                Join(i, j);
            if (!grid.TryGetValue((gx, gy), out var slot))
                grid[(gx, gy)] = slot = new List<int>(4);
            slot.Add(i);
        }

        return (len, closed + (n == 0 ? 0 : Enumerable.Range(0, n).Select(Find).Distinct().Count()));
    }

    private static double RoundMoney(double v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
}

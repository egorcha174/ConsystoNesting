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

public enum CuttingPricingMode
{
    PriceList = 0,
    MachineHour = 1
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
    IReadOnlyList<CuttingPriceRate> PriceList,
    double EngravePricePerMeter = 0,
    double SheetPrepPrice = 0,
    double MetalMarkupPercent = 0,
    double MinimumOrderCost = 0,
    double VatPercent = 0,
    CuttingPricingMode PricingMode = CuttingPricingMode.PriceList,
    double MachineHourRate = 3500,
    double DynamicsFactor = 1.20,
    double LaserPowerKw = 3.0,
    LaserAssistGas AssistGas = LaserAssistGas.Auto,
    double GasCostPerHour = 0)
{
    public static CostCalculatorSettings Default { get; } = new(
        "₽",
        MetalCostMode.PartMass,
        false,
        30,
        0,
        BuildDefaultPriceList(),
        EngravePricePerMeter: 30,
        SheetPrepPrice: 100,
        MetalMarkupPercent: 10,
        MinimumOrderCost: 0,
        VatPercent: 0);

    private static CuttingPriceRate Rate(string material, double thk, double cut, double pierce, double perKg, double bend)
    {
        double density = ProductionSettings.Default.DensityFor(material);
        double perM2 = Math.Round(perKg * (thk / 1000.0) * density, 0, MidpointRounding.AwayFromZero);
        return new(material, thk, cut, pierce, perKg, perM2, bend);
    }

    private static IReadOnlyList<CuttingPriceRate> BuildDefaultPriceList() => new CuttingPriceRate[]
    {
        // Черная сталь (ориентир: расчет заказа.xlsx + актуальные цены листа ~85–90 ₽/кг)
        Rate("Сталь", 0.5, 38, 3, 90, 20),
        Rate("Сталь", 0.8, 40, 3, 90, 20),
        Rate("Сталь", 1.0, 42, 3, 90, 20),
        Rate("Сталь", 1.2, 44, 3, 90, 25),
        Rate("Сталь", 1.5, 45, 3, 90, 25),
        Rate("Сталь", 2.0, 47, 3, 90, 25),
        Rate("Сталь", 3.0, 60, 3, 90, 30),
        Rate("Сталь", 4.0, 75, 4, 85, 35),
        Rate("Сталь", 5.0, 92, 4, 85, 40),
        Rate("Сталь", 6.0, 110, 4, 85, 50),
        Rate("Сталь", 8.0, 155, 4, 85, 65),
        Rate("Сталь", 10.0, 205, 4, 85, 80),
        Rate("Сталь", 12.0, 255, 6, 85, 100),
        Rate("Сталь", 14.0, 340, 6, 85, 120),
        Rate("Сталь", 16.0, 445, 6, 85, 140),
        Rate("Сталь", 20.0, 550, 10, 85, 180),

        // Оцинкованная сталь
        Rate("Оцинкованная сталь", 0.5, 45, 3, 110, 20),
        Rate("Оцинкованная сталь", 0.8, 48, 3, 110, 20),
        Rate("Оцинкованная сталь", 1.0, 50, 3, 110, 20),
        Rate("Оцинкованная сталь", 1.2, 52, 3, 110, 25),
        Rate("Оцинкованная сталь", 1.5, 55, 3, 110, 25),
        Rate("Оцинкованная сталь", 2.0, 60, 3, 110, 25),
        Rate("Оцинкованная сталь", 3.0, 75, 4, 110, 30),

        // Нержавеющая сталь
        Rate("Нержавеющая сталь", 0.5, 55, 3, 400, 25),
        Rate("Нержавеющая сталь", 0.8, 58, 3, 400, 25),
        Rate("Нержавеющая сталь", 1.0, 65, 3, 400, 25),
        Rate("Нержавеющая сталь", 1.5, 90, 3, 400, 30),
        Rate("Нержавеющая сталь", 2.0, 115, 3, 400, 35),
        Rate("Нержавеющая сталь", 3.0, 155, 3, 400, 40),
        Rate("Нержавеющая сталь", 4.0, 205, 3, 400, 50),
        Rate("Нержавеющая сталь", 5.0, 295, 5, 400, 60),
        Rate("Нержавеющая сталь", 6.0, 390, 5, 400, 70),
        Rate("Нержавеющая сталь", 8.0, 520, 8, 400, 90),
        Rate("Нержавеющая сталь", 10.0, 680, 10, 400, 110),
        Rate("Нержавеющая сталь", 12.0, 850, 15, 400, 130),

        // Алюминий
        Rate("Алюминий", 1.0, 53, 3, 450, 25),
        Rate("Алюминий", 1.5, 88, 3, 450, 25),
        Rate("Алюминий", 2.0, 110, 3, 450, 30),
        Rate("Алюминий", 3.0, 150, 3, 450, 35),
        Rate("Алюминий", 4.0, 200, 3, 450, 45),
        Rate("Алюминий", 5.0, 239, 3, 450, 55),
        Rate("Алюминий", 6.0, 279, 6, 450, 65),
        Rate("Алюминий", 8.0, 580, 6, 450, 85),
        Rate("Алюминий", 10.0, 750, 10, 450, 100),

        // Латунь
        Rate("Латунь", 0.5, 90, 4, 950, 25),
        Rate("Латунь", 1.0, 120, 4, 950, 25),
        Rate("Латунь", 1.5, 150, 5, 950, 30),
        Rate("Латунь", 2.0, 190, 5, 950, 35),
        Rate("Латунь", 3.0, 260, 6, 950, 40),
        Rate("Латунь", 4.0, 350, 8, 950, 50),
        Rate("Латунь", 5.0, 450, 10, 950, 60),
        Rate("Латунь", 6.0, 580, 12, 950, 70),

        // Медь
        Rate("Медь", 0.5, 120, 5, 1200, 25),
        Rate("Медь", 1.0, 160, 5, 1200, 25),
        Rate("Медь", 1.5, 210, 6, 1200, 30),
        Rate("Медь", 2.0, 270, 6, 1200, 35),
        Rate("Медь", 3.0, 380, 8, 1200, 40),
        Rate("Медь", 4.0, 520, 10, 1200, 50),
        Rate("Медь", 5.0, 680, 12, 1200, 60),
        Rate("Медь", 6.0, 880, 15, 1200, 70),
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
    string MatchedRateInfo,
    double EngraveCost = 0,
    double EstimatedCutMinutes = 0,
    double EstimatedPierceMinutes = 0,
    double CutSpeedMmPerMin = 0,
    string AssistGas = "",
    string SvgThumbnail = "");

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
    IReadOnlyList<string> Warnings,
    double EngravePricePerMeter = 0,
    double SheetPrepPrice = 0,
    double MetalMarkupPercent = 0,
    double MinimumOrderCost = 0,
    double VatPercent = 0,
    double EngraveCost = 0,
    double SheetPrepCost = 0,
    double MinimumOrderAdjustment = 0,
    double TotalBeforeVat = 0,
    double VatCost = 0,
    CuttingPricingMode PricingMode = CuttingPricingMode.PriceList,
    double LaserPowerKw = 3.0,
    LaserAssistGas AssistGas = LaserAssistGas.Auto,
    double MachineHourRate = 3500,
    double DynamicsFactor = 1.20,
    double EstimatedCutMinutes = 0,
    double EstimatedPierceMinutes = 0,
    double EstimatedTotalMinutes = 0);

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
        double totalEngraveCost = 0;
        double totalBendCost = 0;
        int totalPartCount = 0;

        double engraveRatePerM = Math.Max(0, double.IsFinite(costSettings.EngravePricePerMeter) ? costSettings.EngravePricePerMeter : 0);
        double sheetPrepPrice = Math.Max(0, double.IsFinite(costSettings.SheetPrepPrice) ? costSettings.SheetPrepPrice : 0);
        double metalMarkupPct = Math.Clamp(double.IsFinite(costSettings.MetalMarkupPercent) ? costSettings.MetalMarkupPercent : 0, -99, 500);
        double metalFactor = 1.0 + metalMarkupPct / 100.0;
        double minOrderCost = Math.Max(0, double.IsFinite(costSettings.MinimumOrderCost) ? costSettings.MinimumOrderCost : 0);
        double vatPct = Math.Clamp(double.IsFinite(costSettings.VatPercent) ? costSettings.VatPercent : 0, 0, 100);
        double dyn = double.IsFinite(costSettings.DynamicsFactor) && costSettings.DynamicsFactor >= 1.0
            ? Math.Clamp(costSettings.DynamicsFactor, 1.0, 3.0) : 1.20;
        double laserKw = double.IsFinite(costSettings.LaserPowerKw) && costSettings.LaserPowerKw > 0
            ? Math.Clamp(costSettings.LaserPowerKw, 0.5, 30.0) : 3.0;
        double hourlyRate = Math.Max(0, double.IsFinite(costSettings.MachineHourRate) ? costSettings.MachineHourRate : 0)
            + Math.Max(0, double.IsFinite(costSettings.GasCostPerHour) ? costSettings.GasCostPerHour : 0);
        double totalCutMin = 0;
        double totalPierceMin = 0;
        double totalEngMin = 0;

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

            var regime = LaserCuttingModes.Resolve(part.Material, part.ThicknessMm, laserKw, costSettings.AssistGas);
            if (!string.IsNullOrEmpty(regime.SourceNote))
                warnings.Add(regime.SourceNote);

            double partCutMin = (cutLenMm * qty / Math.Max(1.0, regime.CutSpeedMmPerMin)) * dyn;
            double partPierceMin = (pierces * qty * regime.PierceSeconds) / 60.0;
            double partEngMin = engLenMm * qty / Math.Max(1.0, prodSettings.EngraveSpeedMmPerMin);
            totalCutMin += partCutMin;
            totalPierceMin += partPierceMin;
            totalEngMin += partEngMin;

            double cutCost = costSettings.PricingMode == CuttingPricingMode.MachineHour
                ? (partCutMin / 60.0) * hourlyRate
                : (rate != null ? (cutLenMm / 1000.0) * rate.CutPricePerMeter * qty : 0);
            double pierceCost = costSettings.PricingMode == CuttingPricingMode.MachineHour
                ? (partPierceMin / 60.0) * hourlyRate
                : (rate != null ? pierces * rate.PiercePrice * qty : 0);
            double engraveCost = engraveRatePerM > 0 ? (engLenMm / 1000.0) * engraveRatePerM * qty : 0;

            int bendsTotal = Math.Max(0, part.BendCount) * qty;
            double bendUnitPrice = rate != null && rate.BendPrice > 0 ? rate.BendPrice : costSettings.DefaultBendPrice;
            double bendCost = costSettings.IncludeBends ? bendsTotal * bendUnitPrice : 0;

            double metalCost = 0;
            if (rate != null)
            {
                switch (costSettings.MetalMode)
                {
                    case MetalCostMode.PartMass:
                        metalCost = ComputeMetalCost(massKg, areaMm2 / 1e6 * qty, rate) * metalFactor;
                        break;
                    case MetalCostMode.BlankMass:
                        metalCost = ComputeMetalCost(blankMassKg, blankAreaMm2 / 1e6 * qty, rate) * metalFactor;
                        break;
                    case MetalCostMode.SheetArea:
                    case MetalCostMode.None:
                        metalCost = 0;
                        break;
                }
            }

            string gasText = LaserCuttingModes.FormatGas(regime.AssistGas);
            string rateInfo = costSettings.PricingMode == CuttingPricingMode.MachineHour
                ? $"{regime.PowerKw:0.#} {CoreLoc.T("кВт", "kW")} {gasText} · {regime.CutSpeedMmPerMin / 1000.0:0.##} {CoreLoc.T("м/мин", "m/min")} · {regime.PierceSeconds:0.##} {CoreLoc.T("с", "s")}"
                : (rate == null
                    ? CoreLoc.T("Тариф не найден", "No rate found")
                    : $"{rate.Material} {rate.ThicknessMm:0.##} {CoreLoc.T("мм", "mm")}");

            double rowTotal = RoundMoney(metalCost + cutCost + pierceCost + engraveCost + bendCost);
            string svgThumb = SheetSvgRenderer.RenderPartThumbnailSvg(part, 64, 48);

            totalCutMm += cutLenMm * qty;
            totalEngMm += engLenMm * qty;
            totalPierces += pierces * qty;
            totalBends += bendsTotal;
            totalPartMassKg += massKg;
            totalBlankMassKg += blankMassKg;
            totalCutCost += cutCost;
            totalPierceCost += pierceCost;
            totalEngraveCost += engraveCost;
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
                rateInfo,
                RoundMoney(engraveCost),
                Math.Round(partCutMin, 3),
                Math.Round(partPierceMin, 3),
                regime.CutSpeedMmPerMin,
                gasText,
                svgThumb));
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
                string gMat = firstPl?.Part.Material ?? "Сталь";
                double gThk = firstPl?.Part.ThicknessMm ?? 0;
                var gRegime = LaserCuttingModes.Resolve(gMat, gThk, laserKw, costSettings.AssistGas);
                double gCutMin = (sheetGraphicsCutMm / Math.Max(1.0, gRegime.CutSpeedMmPerMin)) * dyn;
                double gPierceMin = (sheetGraphicsPierces * gRegime.PierceSeconds) / 60.0;
                totalCutMin += gCutMin;
                totalPierceMin += gPierceMin;
                totalCutMm += sheetGraphicsCutMm;
                totalPierces += sheetGraphicsPierces;

                if (costSettings.PricingMode == CuttingPricingMode.MachineHour)
                {
                    totalCutCost += (gCutMin / 60.0) * hourlyRate;
                    totalPierceCost += (gPierceMin / 60.0) * hourlyRate;
                }
                else
                {
                    var (gRate, _) = FindBestRate(costSettings.PriceList, gMat, gThk);
                    if (gRate != null)
                    {
                        totalCutCost += (sheetGraphicsCutMm / 1000.0) * gRate.CutPricePerMeter;
                        totalPierceCost += sheetGraphicsPierces * gRate.PiercePrice;
                    }
                }
            }

            // Compute sheet-level metal cost if MetalMode == SheetArea, and remnant value estimate
            foreach (var sh in layout.Sheets)
            {
                var so = layout.OptionsFor(sh);
                double sheetAreaM2 = so.SheetWidthMm * so.SheetHeightMm / 1e6;
                var repPart = sh.Placements.Select(p => p.Part).FirstOrDefault() ?? parts.FirstOrDefault();
                if (repPart == null) continue;
                var (sRate, _) = FindBestRate(costSettings.PriceList, repPart.Material, repPart.ThicknessMm);
                if (sRate == null) continue;

                double density = prodSettings.DensityFor(repPart.Material);
                double sheetMassKg = sheetAreaM2 * Math.Max(0, repPart.ThicknessMm) * density / 1e3;
                if (costSettings.MetalMode == MetalCostMode.SheetArea)
                    totalMetalCost += ComputeMetalCost(sheetMassKg, sheetAreaM2, sRate) * metalFactor;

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
        totalEngraveCost = RoundMoney(totalEngraveCost);
        totalBendCost = RoundMoney(totalBendCost);
        double sheetPrepCost = RoundMoney(sheetCount > 0 ? sheetCount * sheetPrepPrice : 0);
        remnantValueEstimate = RoundMoney(remnantValueEstimate);

        double subtotal = RoundMoney(totalMetalCost + totalCutCost + totalPierceCost + totalEngraveCost + totalBendCost + sheetPrepCost);
        double markupPercent = double.IsFinite(costSettings.MarkupPercent) ? costSettings.MarkupPercent : 0;
        double markupCost = RoundMoney(subtotal * (markupPercent / 100.0));
        double afterMarkup = RoundMoney(subtotal + markupCost);
        double minOrderAdj = (minOrderCost > 0 && totalPartCount > 0 && afterMarkup < minOrderCost)
            ? RoundMoney(minOrderCost - afterMarkup)
            : 0;
        double totalBeforeVat = RoundMoney(afterMarkup + minOrderAdj);
        double vatCost = vatPct > 0 ? RoundMoney(totalBeforeVat * (vatPct / 100.0)) : 0;
        double totalCost = RoundMoney(totalBeforeVat + vatCost);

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
            warnings.Distinct().ToArray(),
            engraveRatePerM,
            sheetPrepPrice,
            metalMarkupPct,
            minOrderCost,
            vatPct,
            totalEngraveCost,
            sheetPrepCost,
            minOrderAdj,
            totalBeforeVat,
            vatCost,
            costSettings.PricingMode,
            laserKw,
            costSettings.AssistGas,
            costSettings.MachineHourRate,
            dyn,
            Math.Round(totalCutMin, 2),
            Math.Round(totalPierceMin, 2),
            Math.Round(totalCutMin + totalPierceMin + totalEngMin, 2));
    }

    public static IReadOnlyList<CuttingPriceRate> GeneratePriceListFromMachineHour(
        IReadOnlyList<CuttingPriceRate> existingRates,
        double laserPowerKw,
        LaserAssistGas assistGas,
        double machineHourRate,
        double dynamicsFactor = 1.20,
        double gasCostPerHour = 0)
    {
        var source = (existingRates != null && existingRates.Count > 0)
            ? existingRates
            : CostCalculatorSettings.Default.PriceList;
        double dyn = double.IsFinite(dynamicsFactor) && dynamicsFactor >= 1.0
            ? Math.Clamp(dynamicsFactor, 1.0, 3.0) : 1.20;
        double hourly = Math.Max(0, double.IsFinite(machineHourRate) ? machineHourRate : 0)
            + Math.Max(0, double.IsFinite(gasCostPerHour) ? gasCostPerHour : 0);

        var updated = new List<CuttingPriceRate>(source.Count);
        foreach (var r in source)
        {
            var regime = LaserCuttingModes.Resolve(r.Material, r.ThicknessMm, laserPowerKw, assistGas);
            double minPerMeter = (1000.0 / Math.Max(1.0, regime.CutSpeedMmPerMin)) * dyn;
            double cutPerM = Math.Round((minPerMeter / 60.0) * hourly, 1, MidpointRounding.AwayFromZero);
            double piercePrice = Math.Round((regime.PierceSeconds / 3600.0) * hourly, 2, MidpointRounding.AwayFromZero);
            updated.Add(r with
            {
                CutPricePerMeter = Math.Max(0, cutPerM),
                PiercePrice = Math.Max(0, piercePrice)
            });
        }
        return updated;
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
        string normMat = NormalizeMaterialAlias(mat);
        var matchingMat = priceList
            .Where(r => !string.IsNullOrWhiteSpace(r.Material) &&
                        string.Equals(r.Material.Trim(), mat, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matchingMat.Count == 0 && !string.IsNullOrEmpty(normMat))
        {
            matchingMat = priceList
                .Where(r => !string.IsNullOrWhiteSpace(r.Material) &&
                            string.Equals(NormalizeMaterialAlias(r.Material), normMat, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (matchingMat.Count == 0 && !string.IsNullOrEmpty(mat))
        {
            matchingMat = priceList
                .Where(r => !string.IsNullOrWhiteSpace(r.Material) &&
                            (mat.Contains(r.Material.Trim(), StringComparison.OrdinalIgnoreCase) ||
                             r.Material.Trim().Contains(mat, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        string warn = "";
        if (matchingMat.Count == 0)
        {
            // Fallback: try "Сталь" or any first available material
            matchingMat = priceList
                .Where(r => string.Equals(r.Material.Trim(), "Сталь", StringComparison.OrdinalIgnoreCase) ||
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

    private static string NormalizeMaterialAlias(string material)
    {
        string m = (material ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(m)) return "";
        if (m.Contains("оцинк") || m.Contains("galv") || m.Contains("zn")) return "Оцинкованная сталь";
        if (m.Contains("нерж") || m.Contains("aisi") || m.Contains("12х18") || m.Contains("08х18") || m.Contains("stainless") || m.Contains("inox")) return "Нержавеющая сталь";
        if (m.Contains("алюм") || m.Contains("амг") || m.Contains("амц") || m.Contains("д16") || m.Contains("ад31") || m.Contains("alum")) return "Алюминий";
        if (m.Contains("латун") || m.Contains("л63") || m.Contains("brass")) return "Латунь";
        if (m.Contains("мед") || m.Contains("м1") || m.Contains("copper")) return "Медь";
        if (m.Contains("сталь") || m.Contains("ст3") || m.Contains("09г2с") || m.Contains("х/к") || m.Contains("г/к") || m.Contains("steel") || m.Contains("черн")) return "Сталь";
        return m;
    }

    private static double RoundMoney(double v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
}

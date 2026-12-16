using System.Text.Json;

namespace Consysto.Nesting.Core;

public sealed class NestingSessionOptions
{
    public double SheetWidthMm { get; set; } = 3000;
    public double SheetHeightMm { get; set; } = 1500;
    public double GapMm { get; set; } = 8;
    public double MarginMm { get; set; } = 10;
    public double ReserveRightMm { get; set; } = 0;
    public int RotationStepDegrees { get; set; } = 90;
    public double MinimumRemnantDimensionMm { get; set; } = 100;

    public bool MergeAllDxfLayersToCut { get; set; } = true;
    public bool SoftDxfImport { get; set; } = true;
    public bool MergeIdenticalPartsOnImport { get; set; } = true;
    public bool AutoParseFileNames { get; set; } = true;
    public bool AutoGapMarginByThickness { get; set; } = true;
    public string DefaultMaterial { get; set; } = "Сталь";
    public double ContourStitchToleranceMm { get; set; } = DxfLayerMapping.DefaultMicroGapStitchMm;
    public List<string> FileNameTemplates { get; set; } = FileNameMetadataParser.DefaultTemplates.ToList();
    public string? CurrentProjectPath { get; set; }

    public NestingOptions ToNestingOptions() =>
        new(SheetWidthMm, SheetHeightMm, GapMm, MarginMm);

    public NestingSessionOptions Clone() => new()
    {
        SheetWidthMm = SheetWidthMm,
        SheetHeightMm = SheetHeightMm,
        GapMm = GapMm,
        MarginMm = MarginMm,
        ReserveRightMm = ReserveRightMm,
        RotationStepDegrees = RotationStepDegrees,
        MinimumRemnantDimensionMm = MinimumRemnantDimensionMm,
        MergeAllDxfLayersToCut = MergeAllDxfLayersToCut,
        SoftDxfImport = SoftDxfImport,
        MergeIdenticalPartsOnImport = MergeIdenticalPartsOnImport,
        AutoParseFileNames = AutoParseFileNames,
        AutoGapMarginByThickness = AutoGapMarginByThickness,
        DefaultMaterial = DefaultMaterial,
        ContourStitchToleranceMm = ContourStitchToleranceMm,
        FileNameTemplates = FileNameTemplates.ToList(),
        CurrentProjectPath = CurrentProjectPath
    };
}

public sealed record LoadedUserSettings(
    NestingSessionOptions SessionOptions,
    ProductionSettings Production,
    CostCalculatorSettings Cost,
    bool McpEnabled,
    bool McpAllowDirectControl);

public static class NestingUserSettingsLoader
{
    public static string DefaultSettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Consysto", "Nesting", "ui-settings.json");

    public static LoadedUserSettings Load(string? settingsPath = null)
    {
        var sessionOpts = new NestingSessionOptions();
        var prod = ProductionSettings.Default;
        var cost = CostCalculatorSettings.Default;
        bool mcpEnabled = true;
        bool mcpAllowDirect = false;

        string path = settingsPath ?? DefaultSettingsPath;
        if (!File.Exists(path))
            return new LoadedUserSettings(sessionOpts, prod, cost, mcpEnabled, mcpAllowDirect);

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new LoadedUserSettings(sessionOpts, prod, cost, mcpEnabled, mcpAllowDirect);

            sessionOpts.MergeAllDxfLayersToCut = Bool(root, "MergeAllDxfLayersToCut", sessionOpts.MergeAllDxfLayersToCut);
            sessionOpts.SoftDxfImport = Bool(root, "SoftDxfImport", sessionOpts.SoftDxfImport);
            sessionOpts.MergeIdenticalPartsOnImport = Bool(root, "MergeIdenticalPartsOnImport", sessionOpts.MergeIdenticalPartsOnImport);
            sessionOpts.AutoParseFileNames = Bool(root, "AutoParseFileNames", sessionOpts.AutoParseFileNames);
            sessionOpts.AutoGapMarginByThickness = Bool(root, "AutoGapMarginByThickness", sessionOpts.AutoGapMarginByThickness);
            string defMat = String(root, "DefaultMaterial", sessionOpts.DefaultMaterial);
            if (!string.IsNullOrWhiteSpace(defMat)) sessionOpts.DefaultMaterial = defMat.Trim();
            sessionOpts.ContourStitchToleranceMm = Math.Clamp(Double(root, "ContourStitchToleranceMm", sessionOpts.ContourStitchToleranceMm), 0, 0.5);
            sessionOpts.MinimumRemnantDimensionMm = Math.Clamp(Double(root, "MinimumRemnantDimensionMm", sessionOpts.MinimumRemnantDimensionMm), 0, 10000);

            if (root.TryGetProperty("FileNameTemplates", out var tplEl) && tplEl.ValueKind == JsonValueKind.Array)
            {
                var list = new List<string>();
                foreach (var item in tplEl.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        list.Add(item.GetString()!);
                if (list.Count > 0) sessionOpts.FileNameTemplates = list;
            }

            mcpEnabled = Bool(root, "McpEnabled", true);
            mcpAllowDirect = Bool(root, "McpAllowDirectControl", false);

            var densities = new Dictionary<string, double>(prod.MaterialDensitiesKgM3, StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("MaterialDensitiesKgM3", out var densEl) && densEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in densEl.EnumerateObject())
                    if (prop.Value.TryGetDouble(out double d) && double.IsFinite(d) && d > 0)
                        densities[prop.Name] = d;
            }
            bool useModes = Bool(root, "UseMaterialCuttingModes", prod.UseMaterialCuttingModes);
            double laserKw = Math.Clamp(Double(root, "LaserPowerKw", prod.LaserPowerKw), 0.5, 30.0);
            var assistGas = Int(root, "LaserAssistGas", (int)prod.AssistGas) is int ag && Enum.IsDefined(typeof(LaserAssistGas), ag)
                ? (LaserAssistGas)ag : prod.AssistGas;
            double dynFactor = Math.Clamp(Double(root, "CuttingDynamicsFactor", prod.DynamicsFactor), 1.0, 3.0);

            prod = new ProductionSettings(
                densities,
                Math.Clamp(Double(root, "CutSpeedMmPerMin", prod.CutSpeedMmPerMin), 1, 1_000_000),
                Math.Clamp(Double(root, "EngraveSpeedMmPerMin", prod.EngraveSpeedMmPerMin), 1, 1_000_000),
                Math.Clamp(Double(root, "PierceSeconds", prod.PierceSeconds), 0, 3600),
                Math.Clamp(Double(root, "KerfAllowanceMm", prod.KerfAllowanceMm), 0, 20),
                sessionOpts.MinimumRemnantDimensionMm,
                useModes,
                laserKw,
                assistGas,
                dynFactor);

            var rates = cost.PriceList.ToList();
            if (root.TryGetProperty("CostPriceList", out var ratesEl) && ratesEl.ValueKind == JsonValueKind.Array)
            {
                var parsed = new List<CuttingPriceRate>();
                foreach (var item in ratesEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string mat = String(item, "Material", String(item, "MaterialPattern", "*"));
                    double thick = Double(item, "ThicknessMm", 0);
                    double cutP = Double(item, "CutPricePerMeter", 0);
                    double pierceP = Double(item, "PiercePrice", 0);
                    double metalP = Double(item, "MetalPricePerKg", 0);
                    double metalM2 = Double(item, "MetalPricePerM2", 0);
                    double bendP = Double(item, "BendPrice", 0);
                    parsed.Add(new CuttingPriceRate(mat, thick, cutP, pierceP, metalP, metalM2, bendP));
                }
                if (parsed.Count > 0) rates = parsed;
            }
            string currency = String(root, "CostCurrencySymbol", cost.CurrencySymbol);
            var metalMode = Int(root, "CostMetalMode", (int)cost.MetalMode) is int mm && Enum.IsDefined(typeof(MetalCostMode), mm)
                ? (MetalCostMode)mm : cost.MetalMode;
            var pricingMode = Int(root, "CostPricingMode", (int)cost.PricingMode) is int pm && Enum.IsDefined(typeof(CuttingPricingMode), pm)
                ? (CuttingPricingMode)pm : cost.PricingMode;

            cost = new CostCalculatorSettings(
                string.IsNullOrWhiteSpace(currency) ? "₽" : currency.Trim(),
                metalMode,
                Bool(root, "CostIncludeBends", cost.IncludeBends),
                Math.Clamp(Double(root, "CostDefaultBendPrice", cost.DefaultBendPrice), 0, 1_000_000),
                Math.Clamp(Double(root, "CostMarkupPercent", cost.MarkupPercent), -99, 1000),
                rates.ToArray(),
                Math.Clamp(Double(root, "CostEngravePricePerMeter", cost.EngravePricePerMeter), 0, 1_000_000),
                Math.Clamp(Double(root, "CostSheetPrepPrice", cost.SheetPrepPrice), 0, 1_000_000),
                Math.Clamp(Double(root, "CostMetalMarkupPercent", cost.MetalMarkupPercent), -99, 500),
                Math.Clamp(Double(root, "CostMinimumOrderCost", cost.MinimumOrderCost), 0, 100_000_000),
                Math.Clamp(Double(root, "CostVatPercent", cost.VatPercent), 0, 100),
                pricingMode,
                Math.Clamp(Double(root, "CostMachineHourRate", cost.MachineHourRate), 0, 1_000_000),
                dynFactor,
                laserKw,
                assistGas,
                Math.Clamp(Double(root, "CostGasCostPerHour", cost.GasCostPerHour), 0, 1_000_000));
        }
        catch
        {
            // Fallback to defaults on unreadable/corrupt ui-settings.json.
        }

        return new LoadedUserSettings(sessionOpts, prod, cost, mcpEnabled, mcpAllowDirect);
    }

    private static bool Bool(JsonElement obj, string name, bool fallback) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : fallback;

    private static double Double(JsonElement obj, string name, double fallback) =>
        obj.TryGetProperty(name, out var el) && el.TryGetDouble(out double v) && double.IsFinite(v)
            ? v
            : fallback;

    private static int Int(JsonElement obj, string name, int fallback) =>
        obj.TryGetProperty(name, out var el) && el.TryGetInt32(out int v)
            ? v
            : fallback;

    private static string String(JsonElement obj, string name, string fallback) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? fallback)
            : fallback;
}

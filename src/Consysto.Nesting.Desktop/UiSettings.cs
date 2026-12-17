using System.Text.Json;
using Consysto.Nesting.Core;

namespace Consysto.Nesting.Desktop;

internal sealed record SheetPreset(string Name, double WidthMm, double HeightMm);

internal sealed class UiSettings
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Consysto", "Nesting", "ui-settings.json");

    public List<SheetPreset> SheetPresets { get; set; } = DefaultPresets();
    public string? DefaultPresetName { get; set; } = "1500 × 3000 мм";
    public bool MergeIdenticalPartsOnImport { get; set; } = true;
    public bool MergeAllDxfLayersToCut { get; set; } = true;
    public bool SoftDxfImport { get; set; } = true;
    public bool ColorByPart { get; set; } = false;
    public double ContourStitchToleranceMm { get; set; } = DxfLayerMapping.DefaultMicroGapStitchMm;
    public double DuplicateGeometryToleranceMm { get; set; } = 0.05;
    public PackingCornerPreference DefaultPackingCorner { get; set; } = PackingCornerPreference.Auto;
    public string ThemeMode { get; set; } = "system";
    public string Language { get; set; } = "auto";
    public int LeftPanelWidthPx { get; set; } = 376;
    public int RightPanelWidthPx { get; set; } = 210;
    public string DefaultMaterial { get; set; } = "Сталь";
    public bool AutoGapMarginByThickness { get; set; } = true;
    public bool EngravePartNumbers { get; set; } = false;
    public double EngraveMinSideMm { get; set; } = 15.0;
    public double EngraveTextHeightMm { get; set; } = 7.0;
    public bool LxdsRotateToPortrait { get; set; } = true;
    public int LxdsEngraveChannelPort { get; set; } = 2;
    public Pwj5OriginCorner Pwj5OriginCorner { get; set; } = Pwj5OriginCorner.BottomRight;
    public Dictionary<string, double> MaterialDensitiesKgM3 { get; set; } = ProductionSettings.Default.MaterialDensitiesKgM3.ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
    public double CutSpeedMmPerMin { get; set; } = 3000;
    public double EngraveSpeedMmPerMin { get; set; } = 6000;
    public double PierceSeconds { get; set; } = 0.5;
    public double KerfAllowanceMm { get; set; } = 1;
    public double MinimumRemnantDimensionMm { get; set; } = 100;
    public bool ShowRemnants { get; set; } = true;
    public bool CutRemnants { get; set; } = true;
    public bool ShowGrid { get; set; } = true;
    public int GridMultiple { get; set; } = 5;
    public bool SnapToGrid { get; set; } = true;
    public bool SnapToEdges { get; set; } = true;

    // Kit sheet-fill mode ("standard" or "fillSheets")
    public string NestMode { get; set; } = "standard";
    public int TargetSheetCount { get; set; } = 1;
    public int MaxKitCount { get; set; } = 0;

    // Laser CAM preparation settings (CypCut .lxds)
    public bool CamShowOverlay { get; set; } = false;
    public CamCutSortMode CamSortMode { get; set; } = CamCutSortMode.SmartNestedFirst;
    public bool CamEnableKerf { get; set; } = false;
    public double CamOuterKerfMm { get; set; } = 0.20;
    public double CamInnerKerfMm { get; set; } = 0.15;
    public bool CamEnableLead { get; set; } = false;
    public CamLeadStyle CamLeadStyle { get; set; } = CamLeadStyle.LineAndArc;
    public double CamLeadLengthMm { get; set; } = 3.0;
    public double CamLeadAngleDeg { get; set; } = 90.0;
    public double CamCircleLeadAngleDeg { get; set; } = 45.0;
    public double CamLeadArcRadiusMm { get; set; } = 1.0;
    public double CamLeadOutLengthMm { get; set; } = 0.0;
    public double CamOvercutMm { get; set; } = 0.5;
    public bool CamEnableMicrojoints { get; set; } = false;
    public double CamMicrojointSizeMm { get; set; } = 2.0;
    public int CamMicrojointsPerContour { get; set; } = 1;
    public double CamMicrojointSpacingMm { get; set; } = 0.0;
    public double CamMicrojointMaxPartSizeMm { get; set; } = 0.0;
    public bool CamExportBlocks { get; set; } = true;
    public bool CamMicrojointLeadIn { get; set; } = true;

    // Cutting modes & machine profile
    public bool UseMaterialCuttingModes { get; set; } = true;
    public double LaserPowerKw { get; set; } = 3.0;
    public LaserAssistGas LaserAssistGas { get; set; } = LaserAssistGas.Auto;
    public double CuttingDynamicsFactor { get; set; } = 1.20;

    // Cutting cost calculator & price list
    public string CostCurrencySymbol { get; set; } = "₽";
    public MetalCostMode CostMetalMode { get; set; } = MetalCostMode.PartMass;
    public CuttingPricingMode CostPricingMode { get; set; } = CuttingPricingMode.PriceList;
    public double CostMachineHourRate { get; set; } = 3500.0;
    public double CostGasCostPerHour { get; set; } = 0.0;
    public bool CostIncludeBends { get; set; } = false;
    public double CostDefaultBendPrice { get; set; } = 30.0;
    public double CostMarkupPercent { get; set; } = 0.0;
    public double CostEngravePricePerMeter { get; set; } = 30.0;
    public double CostSheetPrepPrice { get; set; } = 100.0;
    public double CostMetalMarkupPercent { get; set; } = 10.0;
    public double CostMinimumOrderCost { get; set; } = 0.0;
    public double CostVatPercent { get; set; } = 0.0;
    public List<CuttingPriceRate> CostPriceList { get; set; } = CostCalculatorSettings.Default.PriceList.ToList();

    // Report header & company requisites selection
    public string ReportDocumentTitle { get; set; } = "";
    public string ReportDocumentNumber { get; set; } = "";
    public string ReportOrderTitle { get; set; } = "";
    public string ReportNotes { get; set; } = "";
    public string ReportContractorId { get; set; } = "";
    public string ReportCustomerId { get; set; } = "";

    // File name metadata analyzer
    public bool AutoParseFileNames { get; set; } = true;
    public int FileNameTemplatesVersion { get; set; } = 3;
    public List<string> FileNameTemplates { get; set; } = FileNameMetadataParser.DefaultTemplates.ToList();

    // Auto-update preferences
    public bool CheckForUpdatesAutomatically { get; set; } = true;
    public string SkippedUpdateVersion { get; set; } = "";

    // MCP bridge preferences
    public bool McpEnabled { get; set; } = true;
    public bool McpAllowDirectControl { get; set; } = false;

    public PartNumberingOptions ToNumberingOptions() =>
        new(EngravePartNumbers, EngraveMinSideMm, EngraveTextHeightMm);

    public LaserCamOptions ToLaserCamOptions() => new(
        CamEnableKerf,
        Math.Clamp(CamOuterKerfMm, 0, 5),
        Math.Clamp(CamInnerKerfMm, 0, 5),
        CamEnableLead,
        CamLeadStyle,
        Math.Clamp(CamLeadLengthMm, 0.2, 50),
        Math.Clamp(CamLeadAngleDeg, 10, 90),
        Math.Clamp(CamCircleLeadAngleDeg, 10, 90),
        Math.Clamp(CamLeadArcRadiusMm, 0, 25),
        Math.Clamp(CamLeadOutLengthMm, 0, 50),
        Math.Clamp(CamOvercutMm, 0, 10),
        CamEnableMicrojoints,
        Math.Clamp(CamMicrojointSizeMm, 0.2, 20),
        Math.Clamp(CamMicrojointsPerContour, 0, 32),
        Math.Clamp(CamMicrojointSpacingMm, 0, 5000),
        Math.Clamp(CamMicrojointMaxPartSizeMm, 0, 10000),
        CamExportBlocks,
        CamMicrojointLeadIn);

    public LxdsExportOptions ToLxdsOptions() =>
        new(Math.Clamp(LxdsEngraveChannelPort, 1, 15), LxdsRotateToPortrait, ToLaserCamOptions());
    public Pwj5ExportOptions ToPwj5Options() =>
        new(Enum.IsDefined(Pwj5OriginCorner) ? Pwj5OriginCorner : Pwj5OriginCorner.BottomRight);
    public ProductionSettings ToProductionSettings() => new(
        MaterialDensitiesKgM3,
        CutSpeedMmPerMin,
        EngraveSpeedMmPerMin,
        PierceSeconds,
        KerfAllowanceMm,
        MinimumRemnantDimensionMm,
        UseMaterialCuttingModes,
        Math.Clamp(LaserPowerKw, 0.5, 30.0),
        Enum.IsDefined(LaserAssistGas) ? LaserAssistGas : LaserAssistGas.Auto,
        Math.Clamp(CuttingDynamicsFactor, 1.0, 3.0));
    public CostCalculatorSettings ToCostCalculatorSettings() => new(
        string.IsNullOrWhiteSpace(CostCurrencySymbol) ? "₽" : CostCurrencySymbol.Trim(),
        Enum.IsDefined(CostMetalMode) ? CostMetalMode : MetalCostMode.PartMass,
        CostIncludeBends,
        Math.Clamp(CostDefaultBendPrice, 0, 1_000_000),
        Math.Clamp(CostMarkupPercent, -99, 1000),
        (CostPriceList != null && CostPriceList.Count > 0 ? CostPriceList : CostCalculatorSettings.Default.PriceList).ToArray(),
        Math.Clamp(CostEngravePricePerMeter, 0, 1_000_000),
        Math.Clamp(CostSheetPrepPrice, 0, 1_000_000),
        Math.Clamp(CostMetalMarkupPercent, -99, 500),
        Math.Clamp(CostMinimumOrderCost, 0, 100_000_000),
        Math.Clamp(CostVatPercent, 0, 100),
        Enum.IsDefined(CostPricingMode) ? CostPricingMode : CuttingPricingMode.PriceList,
        Math.Clamp(CostMachineHourRate, 0, 1_000_000),
        Math.Clamp(CuttingDynamicsFactor, 1.0, 3.0),
        Math.Clamp(LaserPowerKw, 0.5, 30.0),
        Enum.IsDefined(LaserAssistGas) ? LaserAssistGas : LaserAssistGas.Auto,
        Math.Clamp(CostGasCostPerHour, 0, 1_000_000));
    public RemnantCutOptions ToRemnantCutOptions() => new(ShowRemnants && CutRemnants, KerfAllowanceMm, MinimumRemnantDimensionMm, Math.Max(8.0, EngraveTextHeightMm));

    public static List<SheetPreset> DefaultPresets() => DefaultPresets(false);

    public static List<SheetPreset> DefaultPresets(bool english)
    {
        string u = english ? "mm" : "мм";
        return new()
        {
            new SheetPreset($"1250 × 2500 {u}", 2500, 1250),
            new SheetPreset($"1500 × 3000 {u}", 3000, 1500),
            new SheetPreset($"1500 × 6000 {u}", 6000, 1500),
            new SheetPreset($"2000 × 6000 {u}", 6000, 2000)
        };
    }

    public static UiSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<UiSettings>(json);
                if (loaded != null && loaded.SheetPresets.Count > 0)
                {
                    loaded.ContourStitchToleranceMm = Math.Clamp(loaded.ContourStitchToleranceMm, 0.0, 0.5);
                    loaded.DuplicateGeometryToleranceMm = Math.Clamp(loaded.DuplicateGeometryToleranceMm, 0.0, 2.0);
                    if (!Enum.IsDefined(loaded.DefaultPackingCorner))
                        loaded.DefaultPackingCorner = PackingCornerPreference.Auto;
                    if (loaded.ThemeMode is not ("system" or "light" or "dark"))
                        loaded.ThemeMode = "system";
                    if (loaded.Language is not ("auto" or "ru" or "en"))
                        loaded.Language = "auto";
                    loaded.LeftPanelWidthPx = Math.Clamp(loaded.LeftPanelWidthPx, 310, 620);
                    loaded.RightPanelWidthPx = loaded.RightPanelWidthPx > 0 ? Math.Clamp(loaded.RightPanelWidthPx, 170, 420) : 210;
                    if (string.IsNullOrWhiteSpace(loaded.DefaultMaterial))
                        loaded.DefaultMaterial = "Сталь";
                    loaded.EngraveMinSideMm = Math.Clamp(loaded.EngraveMinSideMm, 0.0, 2000.0);
                    loaded.EngraveTextHeightMm = Math.Clamp(loaded.EngraveTextHeightMm, 3.0, 40.0);
                    loaded.LxdsEngraveChannelPort = Math.Clamp(loaded.LxdsEngraveChannelPort, 1, 15);
                    if (!Enum.IsDefined(loaded.Pwj5OriginCorner))
                        loaded.Pwj5OriginCorner = Pwj5OriginCorner.BottomRight;
                    loaded.MaterialDensitiesKgM3 ??= ProductionSettings.Default.MaterialDensitiesKgM3.ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
                    loaded.MaterialDensitiesKgM3 = new Dictionary<string, double>(loaded.MaterialDensitiesKgM3, StringComparer.OrdinalIgnoreCase);
                    loaded.CutSpeedMmPerMin = Math.Clamp(loaded.CutSpeedMmPerMin, 1, 1000000);
                    loaded.EngraveSpeedMmPerMin = Math.Clamp(loaded.EngraveSpeedMmPerMin, 1, 1000000);
                    loaded.PierceSeconds = Math.Clamp(loaded.PierceSeconds, 0, 3600);
                    loaded.KerfAllowanceMm = Math.Clamp(loaded.KerfAllowanceMm, 0, 20);
                    loaded.MinimumRemnantDimensionMm = Math.Clamp(loaded.MinimumRemnantDimensionMm, 0, 10000);
                    loaded.GridMultiple = Math.Clamp(loaded.GridMultiple, 1, 50);
                    loaded.NestMode = string.Equals(loaded.NestMode, "fillSheets", StringComparison.OrdinalIgnoreCase)
                        ? "fillSheets"
                        : "standard";
                    loaded.TargetSheetCount = Math.Clamp(loaded.TargetSheetCount, 1, 100);
                    loaded.MaxKitCount = Math.Clamp(loaded.MaxKitCount, 0, 1000);
                    loaded.CamOuterKerfMm = Math.Clamp(loaded.CamOuterKerfMm, 0, 5);
                    loaded.CamInnerKerfMm = Math.Clamp(loaded.CamInnerKerfMm, 0, 5);
                    loaded.CamLeadLengthMm = Math.Clamp(loaded.CamLeadLengthMm, 0.2, 50);
                    loaded.CamLeadAngleDeg = Math.Clamp(loaded.CamLeadAngleDeg, 10, 90);
                    loaded.CamCircleLeadAngleDeg = Math.Clamp(loaded.CamCircleLeadAngleDeg, 10, 90);
                    loaded.CamLeadArcRadiusMm = Math.Clamp(loaded.CamLeadArcRadiusMm, 0, 25);
                    loaded.CamLeadOutLengthMm = Math.Clamp(loaded.CamLeadOutLengthMm, 0, 50);
                    loaded.CamOvercutMm = Math.Clamp(loaded.CamOvercutMm, 0, 10);
                    loaded.CamMicrojointSizeMm = Math.Clamp(loaded.CamMicrojointSizeMm, 0.2, 20);
                    loaded.CamMicrojointsPerContour = Math.Clamp(loaded.CamMicrojointsPerContour, 0, 32);
                    loaded.CamMicrojointSpacingMm = Math.Clamp(loaded.CamMicrojointSpacingMm, 0, 5000);
                    loaded.CamMicrojointMaxPartSizeMm = Math.Clamp(loaded.CamMicrojointMaxPartSizeMm, 0, 10000);
                    if (string.IsNullOrWhiteSpace(loaded.CostCurrencySymbol))
                        loaded.CostCurrencySymbol = "₽";
                    if (!Enum.IsDefined(loaded.CostMetalMode))
                        loaded.CostMetalMode = MetalCostMode.PartMass;
                    if (!Enum.IsDefined(loaded.CostPricingMode))
                        loaded.CostPricingMode = CuttingPricingMode.PriceList;
                    if (!Enum.IsDefined(loaded.LaserAssistGas))
                        loaded.LaserAssistGas = LaserAssistGas.Auto;
                    loaded.LaserPowerKw = loaded.LaserPowerKw > 0 ? Math.Clamp(loaded.LaserPowerKw, 0.5, 30.0) : 3.0;
                    loaded.CuttingDynamicsFactor = loaded.CuttingDynamicsFactor >= 1.0 ? Math.Clamp(loaded.CuttingDynamicsFactor, 1.0, 3.0) : 1.20;
                    loaded.CostMachineHourRate = Math.Clamp(loaded.CostMachineHourRate, 0, 1_000_000);
                    loaded.CostGasCostPerHour = Math.Clamp(loaded.CostGasCostPerHour, 0, 1_000_000);
                    loaded.CostDefaultBendPrice = Math.Clamp(loaded.CostDefaultBendPrice, 0, 1_000_000);
                    loaded.CostMarkupPercent = Math.Clamp(loaded.CostMarkupPercent, -99, 1000);
                    if (loaded.CostPriceList == null || loaded.CostPriceList.Count == 0)
                        loaded.CostPriceList = CostCalculatorSettings.Default.PriceList.ToList();
                    if (loaded.FileNameTemplates == null || loaded.FileNameTemplates.Count == 0)
                        loaded.FileNameTemplates = FileNameMetadataParser.DefaultTemplates.ToList();
                    if (loaded.FileNameTemplatesVersion < 3)
                    {
                        var first = FileNameMetadataParser.DefaultTemplates[0];
                        if (!loaded.FileNameTemplates.Contains(first, StringComparer.OrdinalIgnoreCase))
                            loaded.FileNameTemplates.Insert(0, first);
                        foreach (var tpl in FileNameMetadataParser.DefaultTemplates)
                        {
                            if (!loaded.FileNameTemplates.Contains(tpl, StringComparer.OrdinalIgnoreCase))
                                loaded.FileNameTemplates.Add(tpl);
                        }
                        loaded.FileNameTemplatesVersion = 3;
                    }
                    return loaded;
                }
            }
        }
        catch { /* Fallback to defaults on corrupt settings file. */ }
        return new UiSettings();
    }

    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(SettingsPath)!;
            Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch { /* Ignore IO errors when persisting non-critical UI preferences. */ }
    }
}






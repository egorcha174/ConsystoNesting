using System.Globalization;
using Consysto.Nesting.Core;

namespace Consysto.Nesting.Desktop;

/// <summary>
/// Per-(Material x Thickness) stock sheet configuration managed on the "Заготовки" tab.
/// </summary>
internal sealed class StockGroupConfig
{
    public required string Key { get; init; }
    public required string Material { get; init; }
    public double ThicknessMm { get; init; }
    public double WidthMm { get; set; }
    public double HeightMm { get; set; }
    public double GapMm { get; set; }
    public double MarginMm { get; set; }
    public bool AutoGapMargin { get; set; }
    public int RotationStepDeg { get; set; } = 90;
    public PackingCornerPreference Corner { get; set; } = PackingCornerPreference.Auto;

    public static string MakeKey(string? material, double thicknessMm)
    {
        string mat = string.IsNullOrWhiteSpace(material) ? "НЕ УКАЗАН" : material.Trim().ToUpperInvariant();
        double thk = Math.Round(thicknessMm, 3);
        return $"{mat}|{thk.ToString(CultureInfo.InvariantCulture)}";
    }

    public NestingOptions ToNestingOptions() => new(WidthMm, HeightMm, GapMm, MarginMm);
}

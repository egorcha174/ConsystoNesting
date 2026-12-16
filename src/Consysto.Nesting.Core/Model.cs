using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

/// <summary>A deliberately narrow vendor-independent exchange model. All values in mm.</summary>
public sealed record PartDefinition(string SourcePath, string Name, DxfDrawing Geometry,
    Bounds2D Bounds, int Quantity = 1, string Material = "Не указан", double ThicknessMm = 0, bool AllowAutoMirror = false, bool AllowInteriorOpenCuts = false, bool SoftContours = false, bool UsedSoftImport = false, int BendCount = 0);

public readonly record struct Bounds2D(double MinX, double MinY, double MaxX, double MaxY)
{
    public double Width => MaxX - MinX;
    public double Height => MaxY - MinY;
}

public sealed record NestingOptions(double SheetWidthMm, double SheetHeightMm,
    double GapMm, double MarginMm);
public sealed record NestingPlacement(PartDefinition Part, int Instance,
    double OriginX, double OriginY, int SheetIndex, double RotationDegrees = 0, bool Mirrored = false)
{
    /// <summary>Stable identity of this placed instance. Every `with` transform
    /// preserves it, so UI, optimizer and MCP can address the same placement
    /// even after it moves between sheets.</summary>
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid? GroupId { get; init; }
    public PlacementCamSettings? Cam { get; init; }
}
public sealed class NestingSheet
{
    public int Index { get; init; }
    public double ThicknessMm { get; set; }
    public string Material { get; set; } = "";
    public NestingOptions? Options { get; set; }
    public List<NestingPlacement> Placements { get; } = new();
    public List<SheetGraphicItem> Graphics { get; } = new();
}
public sealed class NestingResult
{
    public required NestingOptions Options { get; set; }
    public List<NestingSheet> Sheets { get; } = new();
    public int TotalCount => Sheets.Sum(s => s.Placements.Count);

    public NestingOptions OptionsFor(NestingSheet? sheet) => sheet?.Options ?? Options;
    public NestingOptions OptionsFor(int sheetIndex) =>
        (sheetIndex >= 0 && sheetIndex < Sheets.Count) ? (Sheets[sheetIndex].Options ?? Options) : Options;
}

public interface ICadAdapter
{
    string Vendor { get; }
    IReadOnlyList<string> Extensions { get; }
    // Actual native extraction requires a confirmed supported API and is intentionally separate.
    Task<IReadOnlyList<PartDefinition>> ExtractAsync(string path, CancellationToken cancellationToken);
}


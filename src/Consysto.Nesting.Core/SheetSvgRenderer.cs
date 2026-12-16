using System.Globalization;
using System.Net;
using System.Text;
using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

public sealed record SheetRenderOptions(
    int WidthPx = 1400,
    bool ShowPartNumbers = true,
    bool ShowRemnants = true,
    bool ShowConflicts = true,
    double KerfAllowanceMm = 1.0,
    double MinRemnantMm = 100.0,
    IReadOnlySet<Guid>? HighlightedIds = null,
    string? Title = null);

public sealed record SheetRenderOutput(
    string Svg,
    int WidthPx,
    int HeightPx,
    int SheetIndex,
    int PlacementCount,
    int ConflictCount,
    int RemnantCount);

/// <summary>Pure-Core SVG renderer for a nesting sheet (placements, conflicts,
/// sheet graphics, part numbers, and rectangular remnants).</summary>
public static class SheetSvgRenderer
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static SheetRenderOutput Render(
        NestingResult layout,
        int sheetIndex,
        IReadOnlyList<PartDefinition>? sourceParts = null,
        SheetRenderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (sheetIndex < 0 || sheetIndex >= layout.Sheets.Count)
            throw new ArgumentOutOfRangeException(nameof(sheetIndex), $"Лист {sheetIndex} не найден.");

        options ??= new SheetRenderOptions();
        int widthPx = Math.Clamp(options.WidthPx, 320, 3200);
        var sheet = layout.Sheets[sheetIndex];
        var sheetOpts = layout.OptionsFor(sheet);
        double sheetW = Math.Max(1.0, sheetOpts.SheetWidthMm);
        double sheetH = Math.Max(1.0, sheetOpts.SheetHeightMm);

        const double padX = 24.0;
        const double padTop = 36.0;
        const double padBottom = 30.0;
        double drawW = Math.Max(100.0, widthPx - 2 * padX);
        double scale = drawW / sheetW;
        int heightPx = (int)Math.Ceiling(padTop + sheetH * scale + padBottom);

        double MapX(double x) => padX + x * scale;
        double MapY(double y) => padTop + (sheetH - y) * scale;

        var conflictIndices = new HashSet<int>();
        int conflictCount = 0;
        if (options.ShowConflicts)
        {
            var details = LayoutSafety.InspectDetails(layout);
            foreach (var c in details)
            {
                if (c.SheetIndex != sheetIndex) continue;
                conflictCount++;
                if (c.IndexA >= 0) conflictIndices.Add(c.IndexA);
                if (c.IndexB >= 0) conflictIndices.Add(c.IndexB);
            }
        }

        var remnants = options.ShowRemnants
            ? ProductionAnalysis.FindRectangularRemnants(sheet, sheetOpts, options.KerfAllowanceMm, options.MinRemnantMm)
            : Array.Empty<RemnantRectangle>();

        var partsForNumbers = sourceParts ?? layout.Sheets
            .SelectMany(s => s.Placements)
            .Select(p => p.Part)
            .Distinct(ReferenceEqualityComparer.Instance)
            .Cast<PartDefinition>()
            .ToArray();
        var numberMap = options.ShowPartNumbers
            ? PartNumberEngraver.BuildNumberMap(partsForNumbers, layout)
            : new Dictionary<PartDefinition, int>(ReferenceEqualityComparer.Instance);

        var sb = new StringBuilder(16384);
        sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{widthPx}\" height=\"{heightPx}\" viewBox=\"0 0 {widthPx} {heightPx}\">\n");
        sb.Append($"  <rect x=\"0\" y=\"0\" width=\"{widthPx}\" height=\"{heightPx}\" fill=\"#F8F6F2\"/>\n");

        // Header
        double matArea = sheet.Placements.Sum(p =>
        {
            try { return NestingPolygonGeometry.Build(p.Part, 0, false).MaterialAreaMm2; }
            catch { return 0; }
        });
        double utilPct = matArea / (sheetW * sheetH) * 100.0;
        string header = options.Title ??
            $"Sheet {sheetIndex + 1}/{layout.Sheets.Count} · {sheetW:0.#}×{sheetH:0.#} mm · {sheet.Placements.Count} parts · {utilPct:0.1}% · remnants {remnants.Count} · conflicts {conflictCount}";
        sb.Append($"  <text x=\"{F(padX)}\" y=\"22\" font-family=\"Segoe UI, Arial, sans-serif\" font-size=\"13\" font-weight=\"600\" fill=\"#2B3440\">{WebUtility.HtmlEncode(header)}</text>\n");

        // Sheet background + margin
        sb.Append($"  <rect x=\"{F(padX)}\" y=\"{F(padTop)}\" width=\"{F(sheetW * scale)}\" height=\"{F(sheetH * scale)}\" fill=\"#FFFFFF\" stroke=\"#9E988E\" stroke-width=\"1.5\"/>\n");
        double margin = sheetOpts.MarginMm;
        if (margin > 0 && 2 * margin < Math.Min(sheetW, sheetH))
        {
            double mx = MapX(margin);
            double my = MapY(sheetH - margin);
            double mw = (sheetW - 2 * margin) * scale;
            double mh = (sheetH - 2 * margin) * scale;
            sb.Append($"  <rect x=\"{F(mx)}\" y=\"{F(my)}\" width=\"{F(mw)}\" height=\"{F(mh)}\" fill=\"none\" stroke=\"#CBD5E1\" stroke-width=\"1\" stroke-dasharray=\"5 4\"/>\n");
        }

        // Placements
        for (int i = 0; i < sheet.Placements.Count; i++)
        {
            var pl = sheet.Placements[i];
            bool isConflict = conflictIndices.Contains(i);
            bool isHighlighted = !isConflict && options.HighlightedIds != null && options.HighlightedIds.Contains(pl.Id);

            string fill = isConflict ? "#FDE8E8" : (isHighlighted ? "#FFE8D6" : "#EBF1F6");
            string stroke = isConflict ? "#D9480F" : (isHighlighted ? "#C85A17" : "#2B3440");
            double strokeW = isConflict || isHighlighted ? 1.8 : 1.2;

            var cutElems = new List<DxfElement>();
            var engElems = new List<DxfElement>();
            foreach (var e in PlacementGeometry.OnSheet(pl))
            {
                if (e.Layer == "CUT") cutElems.Add(e);
                else if (e.Layer == "ENGRAVE") engElems.Add(e);
            }

            if (cutElems.Count > 0)
            {
                string cutPath = BuildPath(cutElems, MapX, MapY, scale);
                sb.Append($"  <path d=\"{cutPath}\" fill=\"{fill}\" fill-rule=\"evenodd\" stroke=\"{stroke}\" stroke-width=\"{F(strokeW)}\" stroke-linejoin=\"round\" stroke-linecap=\"round\"/>\n");
            }
            if (engElems.Count > 0)
            {
                string engPath = BuildPath(engElems, MapX, MapY, scale);
                sb.Append($"  <path d=\"{engPath}\" fill=\"none\" stroke=\"#0E7490\" stroke-width=\"1.0\" stroke-linecap=\"round\"/>\n");
            }

            if (options.ShowPartNumbers && numberMap.TryGetValue(pl.Part, out int num) && num > 0)
            {
                var b = PlacementGeometry.PlacedCutBounds(pl);
                double cx = MapX((b.MinX + b.MaxX) / 2.0);
                double cy = MapY((b.MinY + b.MaxY) / 2.0);
                double minDimPx = Math.Min(b.Width, b.Height) * scale;
                if (minDimPx >= 14)
                {
                    double fontSize = Math.Clamp(minDimPx * 0.35, 9, 14);
                    sb.Append($"  <text x=\"{F(cx)}\" y=\"{F(cy + fontSize * 0.35)}\" text-anchor=\"middle\" font-family=\"Segoe UI, Arial, sans-serif\" font-size=\"{F(fontSize)}\" font-weight=\"600\" fill=\"{stroke}\">{num}</text>\n");
                }
            }
        }

        // Sheet graphics
        foreach (var g in sheet.Graphics)
        {
            var elems = SheetGraphicGeometry.ToDxfElements(g);
            if (elems.Count == 0) continue;
            string gPath = BuildPath(elems, MapX, MapY, scale);
            string gColor = g.Layer == "ENGRAVE" ? "#0E7490" : "#1F2937";
            sb.Append($"  <path d=\"{gPath}\" fill=\"none\" stroke=\"{gColor}\" stroke-width=\"1.2\"/>\n");
        }

        // Rectangular remnants
        foreach (var r in remnants)
        {
            double rx = MapX(r.X);
            double ry = MapY(r.Y + r.HeightMm);
            double rw = r.WidthMm * scale;
            double rh = r.HeightMm * scale;
            sb.Append($"  <rect x=\"{F(rx)}\" y=\"{F(ry)}\" width=\"{F(rw)}\" height=\"{F(rh)}\" fill=\"#ECFDF5\" fill-opacity=\"0.35\" stroke=\"#2F855A\" stroke-width=\"1.2\" stroke-dasharray=\"6 4\"/>\n");
            if (rw >= 46 && rh >= 20)
            {
                string label = $"#{r.Number} {Math.Round(r.WidthMm):0}×{Math.Round(r.HeightMm):0}";
                sb.Append($"  <text x=\"{F(rx + rw / 2)}\" y=\"{F(ry + rh / 2 + 4)}\" text-anchor=\"middle\" font-family=\"Segoe UI, Arial, sans-serif\" font-size=\"11\" font-weight=\"600\" fill=\"#276749\">{WebUtility.HtmlEncode(label)}</text>\n");
            }
        }

        // Footer
        sb.Append($"  <text x=\"{F(padX)}\" y=\"{heightPx - 10}\" font-family=\"Segoe UI, Arial, sans-serif\" font-size=\"11\" fill=\"#64748B\">gap {sheetOpts.GapMm:0.##} mm · margin {sheetOpts.MarginMm:0.##} mm</text>\n");
        sb.Append("</svg>\n");

        return new SheetRenderOutput(sb.ToString(), widthPx, heightPx, sheetIndex,
            sheet.Placements.Count, conflictCount, remnants.Count);
    }

    private static string BuildPath(IEnumerable<DxfElement> elements,
        Func<double, double> mapX, Func<double, double> mapY, double scale)
    {
        var sb = new StringBuilder();
        foreach (var e in elements)
        {
            if (e.Kind == ElementKind.Line)
            {
                sb.Append($"M{F(mapX(e.X))} {F(mapY(e.Y))}L{F(mapX(e.X2))} {F(mapY(e.Y2))}");
            }
            else if (e.Kind == ElementKind.Circle)
            {
                double cx = mapX(e.X), cy = mapY(e.Y), r = e.Radius * scale;
                if (r <= 0.01) continue;
                sb.Append($"M{F(cx - r)} {F(cy)}A{F(r)} {F(r)} 0 1 0 {F(cx + r)} {F(cy)}A{F(r)} {F(r)} 0 1 0 {F(cx - r)} {F(cy)}Z");
            }
            else if (e.Kind == ElementKind.Arc)
            {
                double r = e.Radius * scale;
                if (r <= 0.01 || Math.Abs(e.SweepDegrees) < 1e-4) continue;
                double a0 = e.StartDegrees * Math.PI / 180.0;
                double a1 = (e.StartDegrees + e.SweepDegrees) * Math.PI / 180.0;
                double x0 = mapX(e.X + e.Radius * Math.Cos(a0));
                double y0 = mapY(e.Y + e.Radius * Math.Sin(a0));
                double x1 = mapX(e.X + e.Radius * Math.Cos(a1));
                double y1 = mapY(e.Y + e.Radius * Math.Sin(a1));
                int largeArc = Math.Abs(e.SweepDegrees) > 180.0 ? 1 : 0;
                int sweepFlag = e.SweepDegrees > 0 ? 0 : 1; // Y inverted
                sb.Append($"M{F(x0)} {F(y0)}A{F(r)} {F(r)} 0 {largeArc} {sweepFlag} {F(x1)} {F(y1)}");
            }
        }
        return sb.ToString();
    }

    private static string F(double v) => v.ToString("0.##", Inv);

    public static string RenderPartThumbnailSvg(PartDefinition part, int widthPx = 64, int heightPx = 48)
    {
        ArgumentNullException.ThrowIfNull(part);
        int w = Math.Clamp(widthPx, 24, 256);
        int h = Math.Clamp(heightPx, 24, 256);
        var b = part.Bounds;
        double bw = Math.Max(1e-3, b.Width);
        double bh = Math.Max(1e-3, b.Height);
        const double pad = 4.0;
        double scale = Math.Min((w - 2 * pad) / bw, (h - 2 * pad) / bh);
        double ox = (w - bw * scale) * 0.5 - b.MinX * scale;
        double oy = (h - bh * scale) * 0.5 + b.MaxY * scale;

        double MapX(double x) => ox + x * scale;
        double MapY(double y) => oy - y * scale;

        var cutElems = new List<DxfElement>();
        var engElems = new List<DxfElement>();
        foreach (var e in part.Geometry.Elements)
        {
            if (e.Layer.Equals("CUT", StringComparison.OrdinalIgnoreCase)) cutElems.Add(e);
            else if (e.Layer.Equals("ENGRAVE", StringComparison.OrdinalIgnoreCase)) engElems.Add(e);
        }

        var sb = new StringBuilder(512);
        sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{w}\" height=\"{h}\" viewBox=\"0 0 {w} {h}\">");
        if (cutElems.Count > 0)
        {
            string cutPath = BuildPath(cutElems, MapX, MapY, scale);
            sb.Append($"<path d=\"{cutPath}\" fill=\"#EBF1F6\" fill-rule=\"evenodd\" stroke=\"#1E293B\" stroke-width=\"1.2\" stroke-linejoin=\"round\" stroke-linecap=\"round\"/>");
        }
        if (engElems.Count > 0)
        {
            string engPath = BuildPath(engElems, MapX, MapY, scale);
            sb.Append($"<path d=\"{engPath}\" fill=\"none\" stroke=\"#0E7490\" stroke-width=\"0.9\" stroke-linecap=\"round\"/>");
        }
        sb.Append("</svg>");
        return sb.ToString();
    }
}

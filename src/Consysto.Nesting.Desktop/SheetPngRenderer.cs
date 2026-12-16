using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using Consysto.FlatPattern.Geometry;
using Consysto.Nesting.Core;

namespace Consysto.Nesting.Rendering;

public sealed record SheetPngOutput(
    byte[] PngBytes,
    int WidthPx,
    int HeightPx,
    int SheetIndex,
    int PlacementCount,
    int ConflictCount,
    int RemnantCount);

/// <summary>GDI+ PNG renderer shared by Desktop and MCP headless host.</summary>
public static class SheetPngRenderer
{
    public static SheetPngOutput RenderPng(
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

        float MapX(double x) => (float)(padX + x * scale);
        float MapY(double y) => (float)(padTop + (sheetH - y) * scale);

        var conflictIndices = new HashSet<int>();
        int conflictCount = 0;
        if (options.ShowConflicts)
        {
            foreach (var c in LayoutSafety.InspectDetails(layout))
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

        using var bmp = new Bitmap(widthPx, heightPx, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.FromArgb(248, 246, 242));

        // Sheet background & border
        float sx = (float)padX;
        float sy = (float)padTop;
        float sw = (float)(sheetW * scale);
        float sh = (float)(sheetH * scale);
        g.FillRectangle(Brushes.White, sx, sy, sw, sh);
        using (var sheetBorder = new Pen(Color.FromArgb(158, 152, 142), 1.5f))
            g.DrawRectangle(sheetBorder, sx, sy, sw, sh);

        double margin = layout.Options.MarginMm;
        if (margin > 0 && 2 * margin < Math.Min(sheetW, sheetH))
        {
            using var marginPen = new Pen(Color.FromArgb(203, 213, 225), 1f) { DashStyle = DashStyle.Dash };
            g.DrawRectangle(marginPen,
                MapX(margin),
                MapY(sheetH - margin),
                (float)((sheetW - 2 * margin) * scale),
                (float)((sheetH - 2 * margin) * scale));
        }

        // Placements
        using var cutNormalPen = new Pen(Color.FromArgb(43, 52, 64), 1.25f) { LineJoin = LineJoin.Round };
        using var cutHiPen = new Pen(Color.FromArgb(200, 90, 23), 1.9f) { LineJoin = LineJoin.Round };
        using var cutErrPen = new Pen(Color.FromArgb(217, 72, 15), 1.9f) { LineJoin = LineJoin.Round };
        using var engPen = new Pen(Color.FromArgb(14, 116, 144), 1.0f);
        using var normalFill = new SolidBrush(Color.FromArgb(220, 235, 241, 246));
        using var hiFill = new SolidBrush(Color.FromArgb(220, 255, 232, 214));
        using var errFill = new SolidBrush(Color.FromArgb(220, 253, 232, 232));

        for (int i = 0; i < sheet.Placements.Count; i++)
        {
            var pl = sheet.Placements[i];
            bool isConflict = conflictIndices.Contains(i);
            bool isHighlighted = !isConflict && options.HighlightedIds != null && options.HighlightedIds.Contains(pl.Id);

            var pen = isConflict ? cutErrPen : (isHighlighted ? cutHiPen : cutNormalPen);
            var brush = isConflict ? errFill : (isHighlighted ? hiFill : normalFill);

            var b = PlacementGeometry.PlacedCutBounds(pl);
            g.FillRectangle(brush,
                MapX(b.MinX), MapY(b.MaxY),
                Math.Max(1f, (float)(b.Width * scale)),
                Math.Max(1f, (float)(b.Height * scale)));

            foreach (var e in PlacementGeometry.OnSheet(pl))
            {
                var p = e.Layer == "ENGRAVE" ? engPen : (e.Layer == "CUT" ? pen : null);
                if (p == null) continue;
                DrawElement(g, p, e, MapX, MapY, scale);
            }

            if (options.ShowPartNumbers && numberMap.TryGetValue(pl.Part, out int num) && num > 0)
            {
                double minDimPx = Math.Min(b.Width, b.Height) * scale;
                if (minDimPx >= 14)
                {
                    float fontSize = (float)Math.Clamp(minDimPx * 0.35, 9, 14);
                    using var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
                    using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    g.DrawString(num.ToString(), font, pen.Brush,
                        MapX((b.MinX + b.MaxX) / 2.0), MapY((b.MinY + b.MaxY) / 2.0), sf);
                }
            }
        }

        // Sheet graphics
        using var gCutPen = new Pen(Color.FromArgb(31, 41, 55), 1.2f);
        foreach (var item in sheet.Graphics)
        {
            var pen = item.Layer == "ENGRAVE" ? engPen : gCutPen;
            foreach (var e in SheetGraphicGeometry.ToDxfElements(item))
                DrawElement(g, pen, e, MapX, MapY, scale);
        }

        // Remnants
        using var remFill = new SolidBrush(Color.FromArgb(75, 236, 253, 245));
        using var remPen = new Pen(Color.FromArgb(47, 133, 90), 1.2f) { DashStyle = DashStyle.Dash };
        using var remFont = new Font("Segoe UI", 11f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var remTextBrush = new SolidBrush(Color.FromArgb(39, 103, 73));
        using var remSf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        foreach (var r in remnants)
        {
            float rx = MapX(r.X);
            float ry = MapY(r.Y + r.HeightMm);
            float rw = (float)(r.WidthMm * scale);
            float rh = (float)(r.HeightMm * scale);
            g.FillRectangle(remFill, rx, ry, rw, rh);
            g.DrawRectangle(remPen, rx, ry, rw, rh);
            if (rw >= 46 && rh >= 20)
            {
                string lbl = $"#{r.Number} {Math.Round(r.WidthMm):0}×{Math.Round(r.HeightMm):0}";
                g.DrawString(lbl, remFont, remTextBrush, rx + rw / 2f, ry + rh / 2f, remSf);
            }
        }

        // Header & Footer
        double matArea = sheet.Placements.Sum(p =>
        {
            try { return NestingPolygonGeometry.Build(p.Part, 0, false).MaterialAreaMm2; }
            catch { return 0; }
        });
        double utilPct = matArea / (sheetW * sheetH) * 100.0;
        string header = options.Title ??
            $"Sheet {sheetIndex + 1}/{layout.Sheets.Count} · {sheetW:0.#}×{sheetH:0.#} mm · {sheet.Placements.Count} parts · {utilPct:0.1}% · remnants {remnants.Count} · conflicts {conflictCount}";
        using var headerFont = new Font("Segoe UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var headerBrush = new SolidBrush(Color.FromArgb(43, 52, 64));
        g.DrawString(header, headerFont, headerBrush, (float)padX, 10f);

        using var footerFont = new Font("Segoe UI", 11f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var footerBrush = new SolidBrush(Color.FromArgb(100, 116, 139));
        g.DrawString($"gap {layout.Options.GapMm:0.##} mm · margin {layout.Options.MarginMm:0.##} mm",
            footerFont, footerBrush, (float)padX, heightPx - 22f);

        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return new SheetPngOutput(ms.ToArray(), widthPx, heightPx, sheetIndex,
            sheet.Placements.Count, conflictCount, remnants.Count);
    }

    private static void DrawElement(Graphics g, Pen pen, DxfElement e,
        Func<double, float> mapX, Func<double, float> mapY, double scale)
    {
        if (e.Kind == ElementKind.Line)
        {
            g.DrawLine(pen, mapX(e.X), mapY(e.Y), mapX(e.X2), mapY(e.Y2));
        }
        else if (e.Kind == ElementKind.Circle)
        {
            float r = (float)(e.Radius * scale);
            if (r <= 0.1f) return;
            g.DrawEllipse(pen, mapX(e.X) - r, mapY(e.Y) - r, 2 * r, 2 * r);
        }
        else if (e.Kind == ElementKind.Arc)
        {
            float r = (float)(e.Radius * scale);
            if (r <= 0.1f || Math.Abs(e.SweepDegrees) < 1e-4) return;
            g.DrawArc(pen, mapX(e.X) - r, mapY(e.Y) - r, 2 * r, 2 * r,
                (float)(-e.StartDegrees), (float)(-e.SweepDegrees));
        }
    }

    public static byte[] RenderPartThumbnailPng(PartDefinition part, int widthPx = 96, int heightPx = 72)
    {
        ArgumentNullException.ThrowIfNull(part);
        int w = Math.Clamp(widthPx, 32, 320);
        int h = Math.Clamp(heightPx, 32, 320);
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.White);

        var b = part.Bounds;
        double bw = Math.Max(1e-3, b.Width);
        double bh = Math.Max(1e-3, b.Height);
        const double pad = 6.0;
        double scale = Math.Min((w - 2 * pad) / bw, (h - 2 * pad) / bh);
        double ox = (w - bw * scale) * 0.5 - b.MinX * scale;
        double oy = (h - bh * scale) * 0.5 + b.MaxY * scale;

        float MapX(double x) => (float)(ox + x * scale);
        float MapY(double y) => (float)(oy - y * scale);

        using var cutPen = new Pen(Color.FromArgb(30, 41, 59), 1.5f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var engPen = new Pen(Color.FromArgb(14, 116, 144), 1.1f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };

        foreach (var e in part.Geometry.Elements)
        {
            if (e.Layer.Equals("CUT", StringComparison.OrdinalIgnoreCase))
                DrawElement(g, cutPen, e, MapX, MapY, scale);
            else if (e.Layer.Equals("ENGRAVE", StringComparison.OrdinalIgnoreCase))
                DrawElement(g, engPen, e, MapX, MapY, scale);
        }

        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }
}

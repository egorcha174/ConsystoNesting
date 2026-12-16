using System.Drawing.Drawing2D;
using Consysto.Nesting.Core;

namespace Consysto.Nesting.Desktop;

/// <summary>Compact sheet preview card displayed in the right-hand sheets sidebar.</summary>
internal sealed class SheetThumbnailCard : Control
{
    private static readonly Font TitleFont = new("Segoe UI Semibold", 8.5f);
    private static readonly Font MetaFont = new("Segoe UI", 7.8f);

    private Bitmap? cachedSheetBitmap;
    private bool selected;
    private string titleText = string.Empty;
    private string metaText = string.Empty;

    public int SheetIndex { get; private set; }

    public SheetThumbnailCard()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        Size = new Size(144, 102);
        Margin = new Padding(0, 0, 0, 7);
        Cursor = Cursors.Hand;
    }

    public void SetSelected(bool isSelected)
    {
        if (selected == isSelected) return;
        selected = isSelected;
        Invalidate();
    }

    public void SetContent(
        int sheetIndex,
        NestingResult? layout,
        bool isSelected,
        bool colorByPart,
        IReadOnlyList<PartDefinition> sourceParts,
        Dictionary<(PartDefinition Part, long Angle100, bool Mirrored), NestingShape?> shapeCache)
    {
        SheetIndex = sheetIndex;
        selected = isSelected;

        NestingSheet? sheet = layout != null && sheetIndex >= 0 && sheetIndex < layout.Sheets.Count
            ? layout.Sheets[sheetIndex]
            : null;

        int placedCount = sheet?.Placements.Count ?? 0;
        double utilPercent = 0;
        var sheetOpts = layout != null && sheet != null ? layout.OptionsFor(sheet) : layout?.Options;
        if (layout != null && sheet != null && sheetOpts != null && sheetOpts.SheetWidthMm > 0 && sheetOpts.SheetHeightMm > 0)
        {
            double partArea = 0;
            foreach (var pl in sheet.Placements)
            {
                var sh = ResolveShape(pl, shapeCache);
                if (sh != null) partArea += sh.MaterialAreaMm2;
            }
            utilPercent = partArea / (sheetOpts.SheetWidthMm * sheetOpts.SheetHeightMm) * 100.0;
        }

        titleText = AppLoc.T($"Лист {sheetIndex + 1}", $"Sheet {sheetIndex + 1}");
        metaText = sheet != null
            ? AppLoc.T($"{placedCount} дет. · {utilPercent:0}%", $"{placedCount} pcs · {utilPercent:0}%")
            : AppLoc.T("пустой", "empty");

        cachedSheetBitmap?.Dispose();
        cachedSheetBitmap = RenderSheetBitmap(layout, sheet, 132, 72, colorByPart, sourceParts, shapeCache);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var bg = selected ? Color.FromArgb(228, 241, 248) : Color.White;
        var borderColor = selected ? Color.FromArgb(31, 95, 130) : Color.FromArgb(204, 215, 224);
        float borderWidth = selected ? 2f : 1f;

        using (var backBrush = new SolidBrush(bg))
            g.FillRectangle(backBrush, ClientRectangle);

        var titleColor = selected ? Color.FromArgb(20, 70, 100) : Color.FromArgb(40, 56, 70);
        var metaColor = Color.FromArgb(94, 110, 124);
        TextRenderer.DrawText(g, titleText, TitleFont, new Point(6, 4), titleColor);
        var metaSize = TextRenderer.MeasureText(metaText, MetaFont);
        TextRenderer.DrawText(g, metaText, MetaFont, new Point(Math.Max(52, Width - metaSize.Width - 4), 5), metaColor);

        if (cachedSheetBitmap != null)
            g.DrawImageUnscaled(cachedSheetBitmap, 6, 24);

        using var borderPen = new Pen(borderColor, borderWidth);
        float inset = borderWidth * 0.5f;
        g.DrawRectangle(borderPen, inset, inset, Width - borderWidth, Height - borderWidth);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            cachedSheetBitmap?.Dispose();
            cachedSheetBitmap = null;
        }
        base.Dispose(disposing);
    }

    internal const int MaxShapeCacheEntries = 512;

    private static NestingShape? ResolveShape(
        NestingPlacement placement,
        Dictionary<(PartDefinition Part, long Angle100, bool Mirrored), NestingShape?> shapeCache)
    {
        var key = (placement.Part, (long)Math.Round(placement.RotationDegrees * 100), placement.Mirrored);
        if (!shapeCache.TryGetValue(key, out var shape))
        {
            try { shape = NestingPolygonGeometry.Build(placement.Part, placement.RotationDegrees, placement.Mirrored); }
            catch { shape = null; }
            if (shapeCache.Count >= MaxShapeCacheEntries) shapeCache.Clear();
            shapeCache[key] = shape;
        }
        return shape;
    }

    private static Bitmap RenderSheetBitmap(
        NestingResult? layout,
        NestingSheet? sheet,
        int width,
        int height,
        bool colorByPart,
        IReadOnlyList<PartDefinition> sourceParts,
        Dictionary<(PartDefinition Part, long Angle100, bool Mirrored), NestingShape?> shapeCache)
    {
        var bmp = new Bitmap(width, height);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        var sheetOpts = layout != null && sheet != null ? layout.OptionsFor(sheet) : layout?.Options;
        double sheetW = sheetOpts?.SheetWidthMm > 0 ? sheetOpts.SheetWidthMm : 3000;
        double sheetH = sheetOpts?.SheetHeightMm > 0 ? sheetOpts.SheetHeightMm : 1500;
        float pad = 2f;
        float scale = (float)Math.Min((width - 2 * pad) / sheetW, (height - 2 * pad) / sheetH);
        float drawW = (float)(sheetW * scale);
        float drawH = (float)(sheetH * scale);
        float x0 = (width - drawW) * 0.5f;
        float y0 = (height - drawH) * 0.5f;

        using (var sheetBg = new SolidBrush(Color.FromArgb(237, 242, 245)))
            g.FillRectangle(sheetBg, x0, y0, drawW, drawH);

        if (sheet != null && sheet.Placements.Count > 0)
        {
            using var outlinePen = new Pen(Color.FromArgb(30, 87, 120), 0.9f);
            using var defaultBrush = new SolidBrush(Color.FromArgb(52, 70, 125, 158));
            var partBrushes = colorByPart
                ? new Dictionary<PartDefinition, SolidBrush>(ReferenceEqualityComparer.Instance)
                : null;

            try
            {
                foreach (var pl in sheet.Placements)
                {
                    var shape = ResolveShape(pl, shapeCache);
                    if (shape != null && shape.Paths.Count > 0)
                    {
                        SolidBrush fillBrush = defaultBrush;
                        if (partBrushes != null && !partBrushes.TryGetValue(pl.Part, out fillBrush!))
                        {
                            int idx = -1;
                            for (int i = 0; i < sourceParts.Count; i++)
                            {
                                if (ReferenceEquals(sourceParts[i], pl.Part)) { idx = i; break; }
                            }
                            if (idx < 0) idx = Math.Abs(pl.Part.Name.GetHashCode());
                            fillBrush = new SolidBrush(Color.FromArgb(118, PartPalette.ColorForIndex(idx)));
                            partBrushes[pl.Part] = fillBrush;
                        }

                        using var gp = new GraphicsPath(FillMode.Alternate);
                        foreach (var poly in shape.Paths)
                        {
                            if (poly.Count < 3) continue;
                            var pts = new PointF[poly.Count];
                            for (int k = 0; k < poly.Count; k++)
                            {
                                double wx = poly[k].X / NestingPolygonGeometry.Scale + pl.OriginX;
                                double wy = poly[k].Y / NestingPolygonGeometry.Scale + pl.OriginY;
                                pts[k] = new PointF(
                                    x0 + (float)(wx * scale),
                                    y0 + (float)((sheetH - wy) * scale));
                            }
                            gp.AddPolygon(pts);
                        }
                        g.FillPath(fillBrush, gp);
                        g.DrawPath(outlinePen, gp);
                    }
                    else
                    {
                        var b = PlacementGeometry.PlacedCutBounds(pl);
                        var rect = RectangleF.FromLTRB(
                            x0 + (float)(b.MinX * scale),
                            y0 + (float)((sheetH - b.MaxY) * scale),
                            x0 + (float)(b.MaxX * scale),
                            y0 + (float)((sheetH - b.MinY) * scale));
                        g.FillRectangle(defaultBrush, rect);
                        g.DrawRectangle(outlinePen, rect.X, rect.Y, rect.Width, rect.Height);
                    }
                }
            }
            finally
            {
                if (partBrushes != null)
                    foreach (var br in partBrushes.Values) br.Dispose();
            }
        }

        using (var sheetBorder = new Pen(Color.FromArgb(118, 134, 148), 1f))
            g.DrawRectangle(sheetBorder, x0, y0, drawW, drawH);

        return bmp;
    }
}

/// <summary>Circular "+" button placed under the sheet thumbnails to add a new empty sheet.</summary>
internal sealed class CircleAddButton : Control
{
    private bool hovered;
    private bool pressed;

    public CircleAddButton()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
        Size = new Size(34, 34);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        AccessibleName = AppLoc.T("Добавить лист", "Add sheet");
        AccessibleRole = AccessibleRole.PushButton;
        UpdateCircleRegion();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateCircleRegion();
    }

    private void UpdateCircleRegion()
    {
        using var gp = new GraphicsPath();
        gp.AddEllipse(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
        var old = Region;
        Region = new Region(gp);
        old?.Dispose();
    }

    protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hovered = false; pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && Enabled) { pressed = true; Invalidate(); }
        base.OnMouseDown(e);
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (pressed) { pressed = false; Invalidate(); }
        base.OnMouseUp(e);
    }
    protected override void OnEnabledChanged(EventArgs e)
    {
        if (!Enabled) { hovered = false; pressed = false; }
        Cursor = Enabled ? Cursors.Hand : Cursors.Default;
        Invalidate();
        base.OnEnabledChanged(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(1.5f, 1.5f, Width - 3f, Height - 3f);

        Color fill, border, plusColor;
        if (!Enabled)
        {
            fill = Color.FromArgb(245, 247, 249);
            border = Color.FromArgb(196, 206, 214);
            plusColor = Color.FromArgb(165, 176, 186);
        }
        else if (pressed)
        {
            fill = Color.FromArgb(18, 92, 73);
            border = fill;
            plusColor = Color.White;
        }
        else if (hovered)
        {
            fill = Color.FromArgb(25, 117, 94);
            border = fill;
            plusColor = Color.White;
        }
        else
        {
            fill = Color.White;
            border = Color.FromArgb(25, 117, 94);
            plusColor = Color.FromArgb(25, 117, 94);
        }

        using (var br = new SolidBrush(fill))
            g.FillEllipse(br, rect);
        using (var pen = new Pen(border, 1.6f))
            g.DrawEllipse(pen, rect);

        float cx = Width / 2f;
        float cy = Height / 2f;
        float arm = 5.5f;
        using var plusPen = new Pen(plusColor, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(plusPen, cx - arm, cy, cx + arm, cy);
        g.DrawLine(plusPen, cx, cy - arm, cx, cy + arm);
    }
}

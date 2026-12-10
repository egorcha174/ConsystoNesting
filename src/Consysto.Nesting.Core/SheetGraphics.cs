using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

public enum GraphicShapeKind
{
    Line = 0,
    Rectangle = 1,
    Circle = 2,
    Text = 3,
    Arc = 4
}

/// <summary>
/// Editable vector graphic entity placed directly on a nesting sheet (layer CUT or ENGRAVE).
/// Line: (X1,Y1)->(X2,Y2); Rectangle: origin (X1,Y1), size (X2=Width, Y2=Height), CornerRadius;
/// Circle: center (X1,Y1), X2=Radius; Text: center (X1,Y1), X2=HeightMm, Y2=AngleDeg;
/// Arc: center (X1,Y1), X2=Radius, Y2=StartDegrees, ArcSweepDegrees=SweepDegrees.
/// </summary>
public sealed record SheetGraphicItem(
    Guid Id,
    string Layer,
    GraphicShapeKind Kind,
    double X1,
    double Y1,
    double X2,
    double Y2,
    string? Text = null,
    double CornerRadius = 0,
    double ArcSweepDegrees = 0);

public static class SheetGraphicGeometry
{
    public static IReadOnlyList<DxfElement> ToDxfElements(SheetGraphicItem g)
    {
        string layer = g.Layer == "ENGRAVE" ? "ENGRAVE" : "CUT";
        switch (g.Kind)
        {
            case GraphicShapeKind.Line:
            {
                if (Math.Sqrt((g.X2 - g.X1) * (g.X2 - g.X1) + (g.Y2 - g.Y1) * (g.Y2 - g.Y1)) <= 1e-6)
                    return Array.Empty<DxfElement>();
                return new[] { new DxfElement(ElementKind.Line, layer, g.X1, g.Y1, g.X2, g.Y2) };
            }
            case GraphicShapeKind.Circle:
            {
                if (g.X2 <= 1e-4) return Array.Empty<DxfElement>();
                return new[] { new DxfElement(ElementKind.Circle, layer, g.X1, g.Y1, Radius: g.X2) };
            }
            case GraphicShapeKind.Rectangle:
            {
                double w = g.X2, h = g.Y2;
                if (w <= 1e-4 || h <= 1e-4) return Array.Empty<DxfElement>();
                double r = Math.Min(Math.Max(0, g.CornerRadius), Math.Min(w, h) * 0.499);
                double x0 = g.X1, y0 = g.Y1, x1 = x0 + w, y1 = y0 + h;
                if (r <= 1e-3)
                {
                    return new[]
                    {
                        new DxfElement(ElementKind.Line, layer, x0, y0, x1, y0),
                        new DxfElement(ElementKind.Line, layer, x1, y0, x1, y1),
                        new DxfElement(ElementKind.Line, layer, x1, y1, x0, y1),
                        new DxfElement(ElementKind.Line, layer, x0, y1, x0, y0)
                    };
                }
                var list = new List<DxfElement>(8);
                if (w > 2 * r + 1e-4)
                {
                    list.Add(new DxfElement(ElementKind.Line, layer, x0 + r, y0, x1 - r, y0));
                    list.Add(new DxfElement(ElementKind.Line, layer, x1 - r, y1, x0 + r, y1));
                }
                if (h > 2 * r + 1e-4)
                {
                    list.Add(new DxfElement(ElementKind.Line, layer, x1, y0 + r, x1, y1 - r));
                    list.Add(new DxfElement(ElementKind.Line, layer, x0, y1 - r, x0, y0 + r));
                }
                list.Add(new DxfElement(ElementKind.Arc, layer, x1 - r, y0 + r, Radius: r, StartDegrees: 270, SweepDegrees: 90));
                list.Add(new DxfElement(ElementKind.Arc, layer, x1 - r, y1 - r, Radius: r, StartDegrees: 0, SweepDegrees: 90));
                list.Add(new DxfElement(ElementKind.Arc, layer, x0 + r, y1 - r, Radius: r, StartDegrees: 90, SweepDegrees: 90));
                list.Add(new DxfElement(ElementKind.Arc, layer, x0 + r, y0 + r, Radius: r, StartDegrees: 180, SweepDegrees: 90));
                return list;
            }
            case GraphicShapeKind.Arc:
            {
                if (g.X2 <= 1e-4 || Math.Abs(g.ArcSweepDegrees) <= 1e-4)
                    return Array.Empty<DxfElement>();
                return new[] { new DxfElement(ElementKind.Arc, layer, g.X1, g.Y1, Radius: g.X2, StartDegrees: g.Y2, SweepDegrees: g.ArcSweepDegrees) };
            }
            case GraphicShapeKind.Text:
            {
                if (string.IsNullOrWhiteSpace(g.Text) || g.X2 <= 1e-2)
                    return Array.Empty<DxfElement>();
                return VectorTextRenderer.RenderString(g.Text, g.X1, g.Y1, g.X2, g.Y2, layer);
            }
            default:
                return Array.Empty<DxfElement>();
        }
    }

    public static Bounds2D GetBounds(SheetGraphicItem g)
    {
        switch (g.Kind)
        {
            case GraphicShapeKind.Line:
                return new Bounds2D(Math.Min(g.X1, g.X2), Math.Min(g.Y1, g.Y2), Math.Max(g.X1, g.X2), Math.Max(g.Y1, g.Y2));
            case GraphicShapeKind.Rectangle:
                return new Bounds2D(g.X1, g.Y1, g.X1 + Math.Max(0, g.X2), g.Y1 + Math.Max(0, g.Y2));
            case GraphicShapeKind.Circle:
                return new Bounds2D(g.X1 - g.X2, g.Y1 - g.X2, g.X1 + g.X2, g.Y1 + g.X2);
            case GraphicShapeKind.Arc:
            {
                var els = ToDxfElements(g);
                if (els.Count > 0) return GeometryBounds.Of(els);
                return new Bounds2D(g.X1 - g.X2, g.Y1 - g.X2, g.X1 + g.X2, g.Y1 + g.X2);
            }
            case GraphicShapeKind.Text:
            {
                var els = ToDxfElements(g);
                if (els.Count > 0) return GeometryBounds.Of(els);
                double halfW = VectorTextRenderer.MeasureStringWidth(g.Text ?? "", Math.Max(1, g.X2)) * 0.5;
                double halfH = Math.Max(1, g.X2) * 0.5;
                return new Bounds2D(g.X1 - halfW, g.Y1 - halfH, g.X1 + halfW, g.Y1 + halfH);
            }
            default:
                return new Bounds2D(g.X1, g.Y1, g.X1, g.Y1);
        }
    }

    public static SheetGraphicItem Translate(SheetGraphicItem g, double dx, double dy, bool newId = false)
    {
        Guid id = newId ? Guid.NewGuid() : g.Id;
        return g.Kind == GraphicShapeKind.Line
            ? g with { Id = id, X1 = g.X1 + dx, Y1 = g.Y1 + dy, X2 = g.X2 + dx, Y2 = g.Y2 + dy }
            : g with { Id = id, X1 = g.X1 + dx, Y1 = g.Y1 + dy };
    }

    public static SheetGraphicItem RotateAround(SheetGraphicItem g, double cx, double cy, double angleDeg, bool newId = false)
    {
        double rad = angleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        (double X, double Y) RotPt(double x, double y)
        {
            double dx = x - cx, dy = y - cy;
            return (cx + dx * cos - dy * sin, cy + dx * sin + dy * cos);
        }

        Guid id = newId ? Guid.NewGuid() : g.Id;
        switch (g.Kind)
        {
            case GraphicShapeKind.Line:
            {
                var p1 = RotPt(g.X1, g.Y1);
                var p2 = RotPt(g.X2, g.Y2);
                return g with { Id = id, X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y };
            }
            case GraphicShapeKind.Circle:
            {
                var c = RotPt(g.X1, g.Y1);
                return g with { Id = id, X1 = c.X, Y1 = c.Y };
            }
            case GraphicShapeKind.Arc:
            {
                var c = RotPt(g.X1, g.Y1);
                double start = ((g.Y2 + angleDeg) % 360.0 + 360.0) % 360.0;
                return g with { Id = id, X1 = c.X, Y1 = c.Y, Y2 = start };
            }
            case GraphicShapeKind.Text:
            {
                var c = RotPt(g.X1, g.Y1);
                return g with { Id = id, X1 = c.X, Y1 = c.Y, Y2 = g.Y2 + angleDeg };
            }
            case GraphicShapeKind.Rectangle:
            {
                // Keep rectangle center on circle; axis-aligned rectangles translate smoothly
                double rcx = g.X1 + g.X2 * 0.5, rcy = g.Y1 + g.Y2 * 0.5;
                var nc = RotPt(rcx, rcy);
                double norm = ((angleDeg % 360.0) + 360.0) % 360.0;
                bool swap = Math.Abs(norm - 90.0) < 1e-4 || Math.Abs(norm - 270.0) < 1e-4;
                double w = swap ? g.Y2 : g.X2;
                double h = swap ? g.X2 : g.Y2;
                return g with { Id = id, X1 = nc.X - w * 0.5, Y1 = nc.Y - h * 0.5, X2 = w, Y2 = h };
            }
            default:
                return g with { Id = id };
        }
    }

    public static List<SheetGraphicItem> CreateRectangularArray(
        SheetGraphicItem source,
        int cols,
        int rows,
        double stepXMm,
        double stepYMm)
    {
        cols = Math.Clamp(cols, 1, 100);
        rows = Math.Clamp(rows, 1, 100);
        var list = new List<SheetGraphicItem>();
        for (int r = 0; r < rows; r++)
        for (int c = 0; c < cols; c++)
        {
            if (r == 0 && c == 0) continue;
            list.Add(Translate(source, c * stepXMm, r * stepYMm, newId: true));
        }
        return list;
    }

    public static List<SheetGraphicItem> CreateCircularArray(
        SheetGraphicItem source,
        double centerX,
        double centerY,
        int count,
        double totalAngleDeg)
    {
        count = Math.Clamp(count, 2, 180);
        var list = new List<SheetGraphicItem>();
        bool full = Math.Abs(Math.Abs(totalAngleDeg) - 360.0) < 1e-4;
        double step = full ? totalAngleDeg / count : totalAngleDeg / Math.Max(1, count - 1);
        for (int i = 1; i < count; i++)
            list.Add(RotateAround(source, centerX, centerY, step * i, newId: true));
        return list;
    }

    public static PartDefinition BuildPartFromGraphics(
        string name,
        IEnumerable<SheetGraphicItem> items,
        int quantity = 1)
    {
        var allElements = items.SelectMany(ToDxfElements).ToList();
        if (allElements.Count == 0)
            throw new InvalidDataException("Нет графических примитивов для создания детали.");

        var drawing = new DxfDrawing();
        drawing.Elements.AddRange(allElements);
        var bounds = GeometryBounds.Of(drawing.Elements);
        // Normalize geometry to local origin (0,0) for clean placement and polygon building
        var normalized = new DxfDrawing();
        foreach (var e in drawing.Elements)
        {
            normalized.Elements.Add(e with
            {
                X = e.X - bounds.MinX,
                Y = e.Y - bounds.MinY,
                X2 = e.Kind == ElementKind.Line ? e.X2 - bounds.MinX : e.X2,
                Y2 = e.Kind == ElementKind.Line ? e.Y2 - bounds.MinY : e.Y2
            });
        }
        var report = DxfContourValidator.Validate(normalized);
        if (!report.CanExport)
            throw new InvalidDataException("Контур не прошёл проверку для детали: " +
                string.Join("; ", report.Issues.Where(i => i.Severity == ContourSeverity.Error).Take(2).Select(i => i.Message)));

        string safeName = string.IsNullOrWhiteSpace(name) ? "Фигура" : name.Trim();
        return new PartDefinition(
            $"embedded://{Guid.NewGuid():N}",
            safeName,
            normalized,
            GeometryBounds.Of(normalized.Elements),
            Math.Clamp(quantity, 1, 10000));
    }

    public static PartDefinition BuildParametricRectanglePart(string name, double widthMm, double heightMm, double cornerRadiusMm = 0, int quantity = 1) =>
        BuildPartFromGraphics(name, new[] { new SheetGraphicItem(Guid.NewGuid(), "CUT", GraphicShapeKind.Rectangle, 0, 0, widthMm, heightMm, CornerRadius: cornerRadiusMm) }, quantity);

    public static PartDefinition BuildParametricDiscPart(string name, double outerDiameterMm, double innerHoleDiameterMm = 0, int quantity = 1)
    {
        var items = new List<SheetGraphicItem>
        {
            new(Guid.NewGuid(), "CUT", GraphicShapeKind.Circle, outerDiameterMm * 0.5, outerDiameterMm * 0.5, outerDiameterMm * 0.5, 0)
        };
        if (innerHoleDiameterMm > 0.2 && innerHoleDiameterMm < outerDiameterMm - 0.5)
            items.Add(new(Guid.NewGuid(), "CUT", GraphicShapeKind.Circle, outerDiameterMm * 0.5, outerDiameterMm * 0.5, innerHoleDiameterMm * 0.5, 0));
        return BuildPartFromGraphics(name, items, quantity);
    }
}

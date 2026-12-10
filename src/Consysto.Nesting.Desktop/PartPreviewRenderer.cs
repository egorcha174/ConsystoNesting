using System.Drawing.Drawing2D;
using Consysto.FlatPattern.Geometry;
using Consysto.Nesting.Core;

namespace Consysto.Nesting.Desktop;

internal static class PartPreviewRenderer
{
    private static readonly Dictionary<PartDefinition, Bitmap> Cache = new(ReferenceEqualityComparer.Instance);

    public static Bitmap GetThumbnail(PartDefinition part, int size = 44)
    {
        if (Cache.TryGetValue(part, out var cached) && cached.Width == size)
            return cached;

        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.White);

        var b = part.Bounds;
        double bw = Math.Max(0.1, b.Width);
        double bh = Math.Max(0.1, b.Height);
        float pad = 4f;
        float scale = (float)Math.Min((size - 2 * pad) / bw, (size - 2 * pad) / bh);
        float ox = (size - (float)bw * scale) / 2f;
        float oy = (size - (float)bh * scale) / 2f;

        float MapX(double x) => ox + (float)(x - b.MinX) * scale;
        float MapY(double y) => size - oy - (float)(y - b.MinY) * scale;

        using var cutPen = new Pen(Color.FromArgb(30, 68, 96), 1.35f);
        using var engravePen = new Pen(Color.FromArgb(210, 120, 35), 1.0f);
        using var cutBrush = new SolidBrush(Color.FromArgb(30, 68, 96));
        using var engraveBrush = new SolidBrush(Color.FromArgb(210, 120, 35));

        foreach (var el in part.Geometry.Elements)
        {
            var pen = el.Layer == "ENGRAVE" ? engravePen : cutPen;
            var brush = el.Layer == "ENGRAVE" ? engraveBrush : cutBrush;
            switch (el.Kind)
            {
                case ElementKind.Line:
                    g.DrawLine(pen, MapX(el.X), MapY(el.Y), MapX(el.X2), MapY(el.Y2));
                    break;
                case ElementKind.Circle:
                {
                    float r = (float)el.Radius * scale;
                    if (r >= 0.4f)
                        g.DrawEllipse(pen, MapX(el.X) - r, MapY(el.Y) - r, 2 * r, 2 * r);
                    else
                        g.FillRectangle(brush, MapX(el.X) - 0.5f, MapY(el.Y) - 0.5f, 1f, 1f);
                    break;
                }
                case ElementKind.Arc:
                {
                    const int steps = 16;
                    double s = el.StartDegrees * Math.PI / 180.0;
                    double sw = el.SweepDegrees * Math.PI / 180.0;
                    float px = MapX(el.X + el.Radius * Math.Cos(s));
                    float py = MapY(el.Y + el.Radius * Math.Sin(s));
                    for (int i = 1; i <= steps; i++)
                    {
                        double a = s + sw * i / steps;
                        float nx = MapX(el.X + el.Radius * Math.Cos(a));
                        float ny = MapY(el.Y + el.Radius * Math.Sin(a));
                        g.DrawLine(pen, px, py, nx, ny);
                        px = nx;
                        py = ny;
                    }
                    break;
                }
            }
        }

        Cache[part] = bmp;
        return bmp;
    }
}

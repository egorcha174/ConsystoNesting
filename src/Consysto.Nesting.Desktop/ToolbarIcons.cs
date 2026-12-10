using System.Drawing.Drawing2D;

namespace Consysto.Nesting.Desktop;

internal static class ToolbarIcons
{
    private static readonly Color Ink = Color.FromArgb(42, 68, 90);
    private static readonly Color Accent = Color.FromArgb(25, 117, 94);
    private static readonly Color Danger = Color.FromArgb(185, 65, 55);

    public static Bitmap Create(string kind, int size = 22)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var pen = new Pen(Ink, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var accentPen = new Pen(Accent, 1.9f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var accentBrush = new SolidBrush(Accent);
        using var inkBrush = new SolidBrush(Ink);
        using var dangerBrush = new SolidBrush(Danger);

        switch (kind)
        {
            case "newProj":
                g.DrawPolygon(pen, new[] { new PointF(5, 3), new PointF(13, 3), new PointF(17, 7), new PointF(17, 19), new PointF(5, 19) });
                g.DrawLines(pen, new[] { new PointF(13, 3), new PointF(13, 7), new PointF(17, 7) });
                break;
            case "add":
                g.DrawRectangle(pen, 4, 3, 12, 16);
                g.DrawLine(accentPen, 16, 12, 16, 20);
                g.DrawLine(accentPen, 12, 16, 20, 16);
                break;
            case "open":
                g.DrawPolygon(pen, new[] { new PointF(3, 6), new PointF(9, 6), new PointF(11, 8), new PointF(19, 8), new PointF(19, 18), new PointF(3, 18) });
                break;
            case "save":
                g.DrawRectangle(pen, 4, 4, 14, 14);
                g.DrawRectangle(pen, 7, 4, 8, 5);
                g.DrawRectangle(pen, 7, 12, 8, 6);
                break;
            case "layers":
                g.DrawPolygon(pen, new[] { new PointF(11, 3), new PointF(19, 7), new PointF(11, 11), new PointF(3, 7) });
                g.DrawLines(pen, new[] { new PointF(3, 11), new PointF(11, 15), new PointF(19, 11) });
                g.DrawLines(pen, new[] { new PointF(3, 15), new PointF(11, 19), new PointF(19, 15) });
                break;
            case "export":
                g.DrawRectangle(pen, 3, 10, 16, 9);
                g.DrawLine(accentPen, 11, 14, 11, 3);
                g.DrawLines(accentPen, new[] { new PointF(7, 7), new PointF(11, 3), new PointF(15, 7) });
                break;
            case "optimize":
                g.FillPolygon(accentBrush, new[] { new PointF(5, 4), new PointF(18, 11), new PointF(5, 18) });
                break;
            case "stop":
                g.FillRectangle(dangerBrush, 5, 5, 12, 12);
                break;
            case "simple":
                g.DrawRectangle(pen, 4, 4, 6, 6);
                g.DrawRectangle(pen, 12, 4, 6, 6);
                g.DrawRectangle(pen, 4, 12, 6, 6);
                g.DrawRectangle(pen, 12, 12, 6, 6);
                break;
            case "rotLeft":
                g.DrawArc(pen, 4, 5, 14, 14, 210, 250);
                g.DrawLines(pen, new[] { new PointF(5, 4), new PointF(4, 9), new PointF(9, 8) });
                break;
            case "rotRight":
                g.DrawArc(pen, 4, 5, 14, 14, 290, 250);
                g.DrawLines(pen, new[] { new PointF(17, 4), new PointF(18, 9), new PointF(13, 8) });
                break;
            case "rot90":
                g.DrawRectangle(pen, 4, 10, 8, 8);
                g.DrawArc(accentPen, 7, 3, 11, 11, 200, 150);
                g.DrawLines(accentPen, new[] { new PointF(15, 7), new PointF(18, 10), new PointF(14, 11) });
                break;
            case "mirror":
                g.DrawLine(accentPen, 11, 3, 11, 19);
                g.DrawPolygon(pen, new[] { new PointF(3, 7), new PointF(9, 11), new PointF(3, 15) });
                g.DrawPolygon(pen, new[] { new PointF(19, 7), new PointF(13, 11), new PointF(19, 15) });
                break;
            case "selectAll":
                using (var dash = new Pen(Ink, 1.5f) { DashStyle = DashStyle.Dash })
                    g.DrawRectangle(dash, 4, 4, 14, 14);
                g.FillRectangle(inkBrush, 7, 7, 8, 8);
                break;
            case "copy":
                g.DrawRectangle(pen, 7, 3, 11, 13);
                g.DrawRectangle(pen, 4, 7, 11, 12);
                break;
            case "cut":
                g.DrawEllipse(pen, 4, 13, 5, 5);
                g.DrawEllipse(pen, 13, 13, 5, 5);
                g.DrawLine(pen, 8, 14, 15, 4);
                g.DrawLine(pen, 14, 14, 7, 4);
                break;
            case "paste":
                g.DrawRectangle(pen, 5, 5, 12, 14);
                g.DrawRectangle(pen, 8, 3, 6, 3);
                break;
            case "align":
                g.DrawLine(accentPen, 4, 3, 4, 19);
                g.FillRectangle(inkBrush, 7, 5, 11, 4);
                g.FillRectangle(inkBrush, 7, 12, 7, 4);
                break;
            case "dist":
                g.DrawLine(accentPen, 4, 4, 4, 18);
                g.DrawLine(accentPen, 18, 4, 18, 18);
                g.FillRectangle(inkBrush, 9, 6, 4, 10);
                break;
            case "fitSheet":
                g.DrawRectangle(pen, 4, 4, 14, 14);
                g.DrawLine(accentPen, 7, 7, 15, 15);
                g.DrawLine(accentPen, 15, 7, 7, 15);
                break;
            case "fitSel":
                g.DrawCircle(pen, 10, 10, 6);
                g.DrawLine(pen, 14, 14, 19, 19);
                break;
            case "png":
                g.DrawRectangle(pen, 3, 5, 16, 12);
                g.DrawLines(pen, new[] { new PointF(4, 15), new PointF(9, 10), new PointF(13, 14), new PointF(16, 11), new PointF(18, 15) });
                break;
            case "sheetPreset":
                g.DrawRectangle(pen, 3, 5, 16, 12);
                g.DrawLine(accentPen, 6, 8, 12, 8);
                g.DrawLine(accentPen, 6, 8, 6, 13);
                break;
            case "optSheet":
                g.DrawRectangle(pen, 3, 4, 15, 14);
                g.FillPolygon(accentBrush, new[] { new PointF(8, 7), new PointF(15, 11), new PointF(8, 15) });
                break;
            case "color":
                using (var b1 = new SolidBrush(Color.FromArgb(24, 96, 152))) g.FillRectangle(b1, 3, 4, 7, 7);
                using (var b2 = new SolidBrush(Color.FromArgb(26, 132, 92))) g.FillRectangle(b2, 12, 4, 7, 7);
                using (var b3 = new SolidBrush(Color.FromArgb(166, 72, 34))) g.FillRectangle(b3, 3, 13, 7, 7);
                using (var b4 = new SolidBrush(Color.FromArgb(118, 56, 154))) g.FillRectangle(b4, 12, 13, 7, 7);
                break;
            case "settings":
                g.DrawEllipse(pen, 7, 7, 8, 8);
                for (int i = 0; i < 8; i++)
                {
                    double a = i * Math.PI / 4;
                    g.DrawLine(pen,
                        11 + (float)(5.2 * Math.Cos(a)), 11 + (float)(5.2 * Math.Sin(a)),
                        11 + (float)(7.8 * Math.Cos(a)), 11 + (float)(7.8 * Math.Sin(a)));
                }
                break;
        }
        return bmp;
    }

    private static void DrawCircle(this Graphics g, Pen pen, float cx, float cy, float r) =>
        g.DrawEllipse(pen, cx - r, cy - r, 2 * r, 2 * r);
}

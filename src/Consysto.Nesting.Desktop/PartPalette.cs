namespace Consysto.Nesting.Desktop;

internal static class PartPalette
{
    private static readonly Color[] BaseColors =
    {
        Color.FromArgb(24, 96, 152),
        Color.FromArgb(26, 132, 92),
        Color.FromArgb(166, 72, 34),
        Color.FromArgb(118, 56, 154),
        Color.FromArgb(158, 108, 18),
        Color.FromArgb(22, 134, 146),
        Color.FromArgb(168, 44, 98),
        Color.FromArgb(72, 122, 32),
        Color.FromArgb(58, 76, 158),
        Color.FromArgb(132, 68, 54),
        Color.FromArgb(14, 114, 118),
        Color.FromArgb(124, 88, 16)
    };

    public static Color ColorForIndex(int index)
    {
        if (index < 0) index = 0;
        if (index < BaseColors.Length)
            return BaseColors[index];
        double hue = (index * 137.508) % 360.0;
        return HslToRgb(hue, 0.62, 0.38);
    }

    private static Color HslToRgb(double h, double s, double l)
    {
        double c = (1 - Math.Abs(2 * l - 1)) * s;
        double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        double m = l - c / 2;
        double r = 0, g = 0, b = 0;
        if (h < 60) { r = c; g = x; }
        else if (h < 120) { r = x; g = c; }
        else if (h < 180) { g = c; b = x; }
        else if (h < 240) { g = x; b = c; }
        else if (h < 300) { r = x; b = c; }
        else { r = c; b = x; }
        return Color.FromArgb(
            (int)Math.Round((r + m) * 255),
            (int)Math.Round((g + m) * 255),
            (int)Math.Round((b + m) * 255));
    }
}

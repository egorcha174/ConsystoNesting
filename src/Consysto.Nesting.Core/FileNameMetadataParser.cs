using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Consysto.Nesting.Core;

public sealed record FileNameParseResult(
    string? Material,
    double? ThicknessMm,
    int? Quantity,
    int? BendCount,
    double? TotalBendLengthMm,
    string? MatchedTemplate);

/// <summary>Extracts thickness, quantity, material, bend count, and bend lengths from DXF/CAD file names using custom templates and built-in heuristics.</summary>
public static class FileNameMetadataParser
{
    public static IReadOnlyList<string> DefaultTemplates { get; } = new[]
    {
        "({qty}){name}({bends}g{thk})",
        "{name}_{mat}_t{thk}_{qty}шт",
        "{name}-{mat}-s{thk}-{qty}pcs"
    };

    private static readonly (Regex Pattern, string CanonicalMaterial)[] MaterialPatterns =
    {
        (new Regex(@"(?<![\p{L}\d])(?:AISI\s*304|AISI\s*316|AISI\s*430|AISI\s*201|SS\s*304|12[ХX]18[НH]10[ТT]|08[ХX]18[НH]10|Нержавеющ\p{L}*|Нерж\p{L}*|Inox)(?![\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Нержавеющая сталь"),
        (new Regex(@"(?<![\p{L}\d])(?:АМг\d*|АМц\d*|Д16\p{L}*|Алюмин\p{L}*|Алюм\p{L}*|AlMg\d*|AlSi\d*|Al)(?![\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Алюминий"),
        (new Regex(@"(?<![\p{L}\d])(?:Латунь|Л63|ЛС59|Brass)(?![\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Латунь"),
        (new Regex(@"(?<![\p{L}\d])(?:Медь|М1|М2|Copper)(?![\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Медь"),
        (new Regex(@"(?<![\p{L}\d])(?:Оцинк\p{L}*|08пс\s*оц|Galv\p{L}*|Zn)(?![\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Оцинкованная сталь"),
        (new Regex(@"(?<![\p{L}\d])(?:Ст\s*3|St\s*3|Сталь\s*3|09Г2С|08пс|08кп|S235\p{L}*|S355\p{L}*|Ч[её]рн\p{L}*|Сталь|Steel)(?![\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Сталь")
    };

    private static readonly Regex CombinedBendsThicknessRx = new(@"\((\d{1,3})[gг](\d+(?:[.,]\d+)?)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LeadingQtyParensRx = new(@"^\((\d{1,5})\)", RegexOptions.Compiled);
    private static readonly Regex ThicknessPrefixedRx = new(@"(?:^|[\s_\-\(\[\.])(?:t|т|s|thk)\s*[=:]?\s*(\d+(?:[.,]\d+)?)(?:\s*(?:мм|mm))?(?=$|[\s_\-\)\]\.])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ThicknessUnitRx = new(@"(?<![\p{L}\d.])(\d+(?:[.,]\d+)?)\s*(?:мм|mm)(?=$|[\s_\-\)\]\.])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex QtySuffixRx = new(@"(?<![\p{L}\d])(\d{1,5})\s*(?:шт\.?|pcs|pc)(?=$|[\s_\-\)\]\.])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex QtyPrefixRx = new(@"(?:^|[\s_\-\(\[])(?:x|х|\*|qty|q|кол)[=:\s]?(\d{1,5})(?=$|[\s_\-\)\]\.])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BendsRx = new(@"(?<![\p{L}\d])(\d{1,3})\s*(?:гиб(?:а|ов)?|bends?|bend)(?=$|[\s_\-\)\]\.])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BendLengthsRx = new(@"(?:L[gг]|Lg|гиб[ыа]?|bends?)\s*[=:]\s*(\d+(?:[.,]\d+)?(?:\s*\+\s*\d+(?:[.,]\d+)?)*)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static FileNameParseResult Parse(string fileNameOrPath, IReadOnlyList<string>? customTemplates = null)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrPath))
            return new FileNameParseResult(null, null, null, null, null, null);

        string name = Path.GetFileNameWithoutExtension(fileNameOrPath.Trim());
        if (string.IsNullOrEmpty(name))
            return new FileNameParseResult(null, null, null, null, null, null);

        string? mat = null;
        double? thk = null;
        int? qty = null;
        int? bends = null;
        double? bendLen = null;
        string? matchedTpl = null;

        // 1. Try user-defined templates first
        if (customTemplates != null)
        {
            foreach (var tpl in customTemplates)
            {
                if (string.IsNullOrWhiteSpace(tpl)) continue;
                if (TryMatchTemplate(name, tpl.Trim(), out var tMat, out var tThk, out var tQty, out var tBends, out var tBendLen))
                {
                    mat ??= tMat;
                    thk ??= tThk;
                    qty ??= tQty;
                    bends ??= tBends;
                    bendLen ??= tBendLen;
                    matchedTpl = tpl.Trim();
                    break;
                }
            }
        }

        // 2. Built-in heuristics for any fields not yet extracted
        var comb = CombinedBendsThicknessRx.Match(name);
        if (comb.Success)
        {
            if (bends == null && int.TryParse(comb.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cb))
                bends = cb;
            if (thk == null && TryParseNum(comb.Groups[2].Value, out double ct) && ct is >= 0.1 and <= 100.0)
                thk = ct;
        }

        if (qty == null)
        {
            var lq = LeadingQtyParensRx.Match(name);
            if (lq.Success && int.TryParse(lq.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lqv) && lqv is >= 1 and <= 100000)
                qty = lqv;
        }

        if (thk == null)
        {
            var tm = ThicknessPrefixedRx.Match(name);
            if (tm.Success && TryParseNum(tm.Groups[1].Value, out double tv) && tv is >= 0.1 and <= 100.0)
                thk = tv;
            else
            {
                var tum = ThicknessUnitRx.Match(name);
                if (tum.Success && TryParseNum(tum.Groups[1].Value, out double tuv) && tuv is >= 0.1 and <= 100.0)
                    thk = tuv;
            }
        }

        if (qty == null)
        {
            var qm = QtySuffixRx.Match(name);
            if (qm.Success && int.TryParse(qm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int qv) && qv is >= 1 and <= 100000)
                qty = qv;
            else
            {
                var qpm = QtyPrefixRx.Match(name);
                if (qpm.Success && int.TryParse(qpm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int qpv) && qpv is >= 1 and <= 100000)
                    qty = qpv;
            }
        }

        var blm = BendLengthsRx.Match(name);
        if (blm.Success)
        {
            var parts = blm.Groups[1].Value.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            double sum = 0;
            int cnt = 0;
            foreach (var p in parts)
            {
                if (TryParseNum(p, out double lv) && lv > 0)
                {
                    sum += lv;
                    cnt++;
                }
            }
            if (cnt > 0)
            {
                bendLen ??= Math.Round(sum, 2);
                bends ??= cnt;
            }
        }

        if (bends == null)
        {
            var bm = BendsRx.Match(name);
            if (bm.Success && int.TryParse(bm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int bv) && bv is >= 0 and <= 500)
                bends = bv;
        }

        if (mat == null)
        {
            foreach (var (rx, canonical) in MaterialPatterns)
            {
                if (rx.IsMatch(name))
                {
                    mat = canonical;
                    break;
                }
            }
        }

        return new FileNameParseResult(mat, thk, qty, bends, bendLen, matchedTpl);
    }

    public static PartDefinition ApplyTo(
        PartDefinition part,
        string fileNameOrPath,
        IReadOnlyList<string>? customTemplates = null,
        bool overwriteMaterial = false,
        bool overwriteThickness = false)
    {
        var parsed = Parse(fileNameOrPath, customTemplates);
        string material = part.Material;
        if (parsed.Material != null && (overwriteMaterial || string.IsNullOrWhiteSpace(material) || material == "Не указан" || material == "Not specified"))
            material = parsed.Material;

        double thickness = part.ThicknessMm;
        if (parsed.ThicknessMm.HasValue && (overwriteThickness || thickness <= 0))
            thickness = parsed.ThicknessMm.Value;

        int quantity = parsed.Quantity.HasValue && parsed.Quantity.Value > 0 && part.Quantity <= 1
            ? parsed.Quantity.Value
            : part.Quantity;

        int bendCount = parsed.BendCount.HasValue && parsed.BendCount.Value >= 0 && part.BendCount == 0
            ? parsed.BendCount.Value
            : part.BendCount;

        return part with
        {
            Material = material,
            ThicknessMm = thickness,
            Quantity = quantity,
            BendCount = bendCount
        };
    }

    private static bool TryMatchTemplate(
        string name,
        string template,
        out string? mat,
        out double? thk,
        out int? qty,
        out int? bends,
        out double? bendLen)
    {
        mat = null;
        thk = null;
        qty = null;
        bends = null;
        bendLen = null;

        try
        {
            Regex rx;
            if (template.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
            {
                rx = new Regex(template.Substring(6), RegexOptions.IgnoreCase);
            }
            else
            {
                var sb = new StringBuilder("^");
                int i = 0;
                while (i < template.Length)
                {
                    if (template[i] == '{')
                    {
                        int close = template.IndexOf('}', i + 1);
                        if (close > i)
                        {
                            string tok = template.Substring(i + 1, close - i - 1).Trim().ToLowerInvariant();
                            sb.Append(tok switch
                            {
                                "name" => @".*?",
                                "mat" or "material" => @"(?<mat>[^_\-\(\)\[\]]+?)",
                                "thk" or "thickness" => @"(?<thk>\d+(?:[.,]\d+)?)",
                                "qty" or "quantity" => @"(?<qty>\d+)",
                                "bends" => @"(?<bends>\d+)",
                                "bendlen" => @"(?<bendlen>\d+(?:[.,]\d+)?)",
                                _ => @".*?"
                            });
                            i = close + 1;
                            continue;
                        }
                    }
                    sb.Append(Regex.Escape(template[i].ToString()));
                    i++;
                }
                sb.Append("$");
                rx = new Regex(sb.ToString(), RegexOptions.IgnoreCase);
            }

            var m = rx.Match(name);
            if (!m.Success) return false;

            if (m.Groups["mat"].Success)
            {
                string rawMat = m.Groups["mat"].Value.Trim();
                mat = NormalizeMaterial(rawMat);
            }
            if (m.Groups["thk"].Success && TryParseNum(m.Groups["thk"].Value, out double tv) && tv is >= 0.1 and <= 100.0)
                thk = tv;
            if (m.Groups["qty"].Success && int.TryParse(m.Groups["qty"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int qv) && qv is >= 1 and <= 100000)
                qty = qv;
            if (m.Groups["bends"].Success && int.TryParse(m.Groups["bends"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int bv) && bv is >= 0 and <= 500)
                bends = bv;
            if (m.Groups["bendlen"].Success && TryParseNum(m.Groups["bendlen"].Value, out double blv) && blv > 0)
                bendLen = blv;

            return mat != null || thk != null || qty != null || bends != null || bendLen != null;
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeMaterial(string raw)
    {
        foreach (var (rx, canonical) in MaterialPatterns)
        {
            if (rx.IsMatch(raw)) return canonical;
        }
        return raw;
    }

    private static bool TryParseNum(string s, out double val)
    {
        string norm = s.Trim().Replace(',', '.');
        return double.TryParse(norm, NumberStyles.Float, CultureInfo.InvariantCulture, out val);
    }
}

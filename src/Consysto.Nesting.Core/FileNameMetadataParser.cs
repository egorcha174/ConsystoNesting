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

public sealed record FileNameTemplatePreset(
    string Template,
    string DescriptionRu,
    string DescriptionEn,
    string Example);

/// <summary>Extracts thickness, quantity, material, bend count, and bend lengths from DXF/CAD file names using custom templates and built-in heuristics.</summary>
public static class FileNameMetadataParser
{
    public static IReadOnlyList<FileNameTemplatePreset> BuiltInTemplateCatalog { get; } = new FileNameTemplatePreset[]
    {
        new("{thk}мм_{mat}_{qty}шт_{name}",
            "CypCut / общепром: сортировка по толщине и металлу, затем кол-во и имя",
            "CypCut / shop-floor: sort by thickness & material, then qty & name",
            "3мм_Ст3_2шт_Кронштейн.dxf"),
        new("({qty}){name}({bends}g{thk})",
            "Количество в скобках в начале, гибы и толщина в скобках в конце",
            "Leading qty in parens, bends and thickness in trailing parens",
            "(2)ST-DV.001(0g0,5).dxf"),
        new("({thk}){name}_{qty}шт",
            "Толщина в скобках в начале, имя детали и количество (шт)",
            "Leading thickness in parens, part name and qty (pcs)",
            "(3)Кронштейн_10шт.dxf"),
        new("({thk}){name}",
            "Толщина в скобках в начале и имя детали",
            "Leading thickness in parens and part name",
            "(3)Кронштейн.dxf"),
        new("{name}_{mat}_t{thk}_{qty}шт",
            "Имя, материал, толщина с префиксом t и количество (шт) через _",
            "Name, material, t-thickness and qty (pcs) separated by _",
            "Кронштейн_Сталь_t3_10шт.dxf"),
        new("{name}-{mat}-s{thk}-{qty}pcs",
            "Имя, материал, толщина с префиксом s и количество (pcs) через дефис",
            "Name, material, s-thickness and pcs separated by hyphen",
            "Bracket-AISI304-s2-4pcs.dxf"),
        new("{name}_{thk}мм_{qty}шт",
            "Имя, толщина с единицей «мм» и количество «шт»",
            "Name, thickness with mm unit and qty in pcs",
            "Планка_1,5мм_20шт.dxf"),
        new("{name}_{mat}_{thk}мм_{qty}шт",
            "Имя, материал, толщина «мм» и количество «шт»",
            "Name, material, thickness (mm) and qty (pcs)",
            "Кожух_ОЦ_0.8мм_12шт.dxf"),
        new("{qty}шт_{name}_{mat}_{thk}мм",
            "Количество «шт» в начале, затем имя, материал и толщина",
            "Leading qty (pcs), then name, material and thickness",
            "5шт_Уголок_Ст3_4мм.dxf"),
        new("{name} ({qty}шт) {mat} {thk}мм",
            "Пробелы и скобки: количество (шт) в скобках, материал и толщина",
            "Spaces & parens: qty (pcs) in parens, material and thickness",
            "Фланец (8шт) Нержавейка 3мм.dxf"),
        new("{name}_t{thk}_{bends}г_{qty}шт",
            "Имя, толщина t, число гибов (г) и количество (шт)",
            "Name, t-thickness, bend count (г) and qty (pcs)",
            "Швеллер_t2_4г_6шт.dxf"),
        new("{name}_{qty}шт_t{thk}",
            "Имя, количество (шт) и толщина t в конце",
            "Name, qty (pcs) and trailing t-thickness",
            "Заглушка_50шт_t1.5.dxf"),
        new("{mat}_{thk}мм_{name}_x{qty}",
            "Материал и толщина в начале, количество xN в конце",
            "Leading material & thickness, trailing xN qty",
            "АМг6_3мм_Корпус_x4.dxf"),
        new("{name}({qty})",
            "Имя детали и количество в круглых скобках в конце",
            "Part name with trailing qty in parentheses",
            "Шайба(25).dxf"),
        new("({thk}){name}({bends}g{bendlen})_{qty}",
            "Толщина в скобках, имя, гибы (длина опционально) и кол-во через _",
            "Leading thickness in parens, name, bends (optional bendlen) and _qty",
            "(3)ST-DVO-1955.004(1g0,5)_1.dxf")
    };

    public static IReadOnlyList<string> DefaultTemplates { get; } =
        BuiltInTemplateCatalog.Select(x => x.Template).ToArray();

    private static readonly (Regex Pattern, string CanonicalMaterial)[] MaterialPatterns =
    {
        (new Regex(@"(?<![\p{L}\d])(?:AISI[-\s]*304|AISI[-\s]*316|AISI[-\s]*430|AISI[-\s]*201|AISI[-\s]*310|AISI[-\s]*321|SS[-\s]*304|12[ХX]18[НH]10[ТT]|08[ХX]18[НH]10|Нержавеющ\p{L}*|Нерж\p{L}*|Inox)(?![\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Нержавеющая сталь"),
        (new Regex(@"(?<![\p{L}\d])(?:АМг\d*|АМц\d*|АД\d+|Д16\p{L}*|Алюмин\p{L}*|Алюм\p{L}*|AlMg\d*|AlSi\d*|Al[-\s]*5052|Al[-\s]*6061|Al)(?![\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Алюминий"),
        (new Regex(@"(?<![\p{L}\d])(?:Латунь|Л63|ЛС59|Brass)(?![\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Латунь"),
        (new Regex(@"(?<![\p{L}\d])(?:Медь|М1|М2|Copper)(?![\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Медь"),
        (new Regex(@"(?<![\p{L}\d])(?:Оцинк\p{L}*|08пс\s*оц|ОЦ\.?|Galv\p{L}*|Zn)(?![\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Оцинкованная сталь"),
        (new Regex(@"(?<![\p{L}\d])(?:Ст[-\s]*3|St[-\s]*3|Сталь[-\s]*3|09Г2С|08пс|08кп|S235\p{L}*|S355\p{L}*|х/к|хк|г/к|гк|Ч[её]рн\p{L}*|Сталь|Steel)(?![\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.Compiled), "Сталь")
    };

    private static readonly Regex CombinedBendsThicknessRx = new(@"\((\d{1,3})[gг](\d+(?:[.,]\d+)?)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LeadingQtyParensRx = new(@"^\((\d+(?:[.,]\d+)?)\)", RegexOptions.Compiled);
    private static readonly Regex TrailingQtyParensRx = new(@"\((\d{1,4})\)$", RegexOptions.Compiled);
    private static readonly Regex LeadingQtyBareRx = new(@"^([1-9]\d{0,3})[xх](?=[_\s\-]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ThicknessPrefixedRx = new(@"(?:^|[\s_\-\(\[\.,;+/])(?:t|т|s|thk)\s*[=:]?\s*(\d+(?:[.,]\d+)?)(?:\s*(?:мм|mm))?(?=$|[\s_\-\)\]\.,;+/])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ThicknessUnitRx = new(@"(?<![\p{L}\d.,])(\d+(?:[.,]\d+)?)\s*(?:мм|mm)(?=$|[\s_\-\)\]\.,;+/])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex QtySuffixRx = new(@"(?<![\p{L}\d])(\d{1,5})\s*(?:шт\.?|pcs|pc)(?=$|[\s_\-\)\]\.,;+/])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex QtyPrefixRx = new(@"(?:^|[\s_\-\(\[\.,;+/])(?:(?:x|х|\*|qty|кол)[=:\s]?|q[=:])(\d{1,5})(?=$|[\s_\-\)\]\.,;+/])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BendsRx = new(@"(?<![\p{L}\d])(\d{1,3})\s*(?:гиб(?:а|ов|ки|ка)?|bends?|bend|[гg])(?=$|[\s_\-\)\]\.,;+/])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BendsPrefixRx = new(@"(?:^|[\s_\-\(\[\.,;+/])(?:гиб(?:а|ов|ки|ка)?|bends?|bend)\s*[=:\s_-]?\s*(\d{1,3})(?=$|[\s_\-\)\]\.,;+/])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BendLengthsRx = new(@"(?:L[gг]|Lg|гиб[ыа]?|bends?)\s*[=:]\s*(\d+(?:[.,]\d+)?(?:\s*\+\s*\d+(?:[.,]\d+)?)*)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> KnownExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dxf", ".dwg", ".ipt", ".iam", ".stp", ".step", ".igs", ".iges", ".svg", ".cnest", ".lxds", ".nsp", ".pwj5", ".nc", ".pdf", ".txt"
    };

    private static string StripKnownFileExtension(string input)
    {
        string fn = Path.GetFileName(input.Trim());
        if (string.IsNullOrEmpty(fn)) return "";
        string ext = Path.GetExtension(fn);
        if (!string.IsNullOrEmpty(ext) && KnownExtensions.Contains(ext))
            return Path.GetFileNameWithoutExtension(fn);
        return fn;
    }

    public static FileNameParseResult Parse(string fileNameOrPath, IReadOnlyList<string>? customTemplates = null)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrPath))
            return new FileNameParseResult(null, null, null, null, null, null);

        string name = StripKnownFileExtension(fileNameOrPath);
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
        if (thk == null)
        {
            var tum = ThicknessUnitRx.Match(name);
            if (tum.Success && TryParseNum(tum.Groups[1].Value, out double tuv) && tuv is >= 0.1 and <= 100.0)
                thk = tuv;
            else
            {
                var tm = ThicknessPrefixedRx.Match(name);
                if (tm.Success && TryParseNum(tm.Groups[1].Value, out double tv) && tv is >= 0.1 and <= 100.0)
                    thk = tv;
            }
        }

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
            var qm = QtySuffixRx.Match(name);
            if (qm.Success && int.TryParse(qm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int qv) && qv is >= 1 and <= 100000)
                qty = qv;
            else
            {
                var qpm = QtyPrefixRx.Match(name);
                if (qpm.Success && int.TryParse(qpm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int qpv) && qpv is >= 1 and <= 100000)
                    qty = qpv;
                else
                {
                    var tqp = TrailingQtyParensRx.Match(name);
                    if (tqp.Success && int.TryParse(tqp.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int tqv) && tqv is >= 1 and <= 9999 && tqv is < 1990 or > 2099)
                        qty = tqv;
                    else
                    {
                        var lqb = LeadingQtyBareRx.Match(name);
                        if (lqb.Success && int.TryParse(lqb.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lbv) && lbv is >= 1 and <= 9999)
                            qty = lbv;
                    }
                }
            }
        }

        bool templateClaimedLeadingAsThk = matchedTpl != null &&
            matchedTpl.StartsWith("({thk})", StringComparison.OrdinalIgnoreCase);

        var lq = LeadingQtyParensRx.Match(name);
        if (!templateClaimedLeadingAsThk && lq.Success && TryParseNum(lq.Groups[1].Value, out double lNum))
        {
            bool isInteger = Math.Abs(lNum - Math.Round(lNum)) < 1e-6;
            if (!isInteger && thk == null && lNum is >= 0.1 and <= 100.0)
            {
                // Fractional value in leading parens like (1,5) or (0.8) is thickness, not quantity
                thk = lNum;
            }
            else if (qty != null && thk == null && lNum is >= 0.1 and <= 100.0)
            {
                // Explicit quantity already found elsewhere -> leading (3) is thickness
                thk = lNum;
            }
            else if (qty == null && isInteger && lNum is >= 1 and <= 100000 &&
                     (thk == null || Math.Abs(lNum - thk.Value) > 1e-6))
            {
                qty = (int)Math.Round(lNum);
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
            else
            {
                var bpm = BendsPrefixRx.Match(name);
                if (bpm.Success && int.TryParse(bpm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int bpv) && bpv is >= 0 and <= 500)
                    bends = bpv;
            }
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

        // 3. Fallback: inspect parent folder name (1 level up) for material and thickness
        if ((mat == null || thk == null) && (fileNameOrPath.Contains('\\') || fileNameOrPath.Contains('/')))
        {
            string? parentDir = Path.GetFileName(Path.GetDirectoryName(fileNameOrPath.Trim()) ?? "");
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                if (mat == null)
                {
                    foreach (var (rx, canonical) in MaterialPatterns)
                    {
                        if (rx.IsMatch(parentDir)) { mat = canonical; break; }
                    }
                }
                if (thk == null)
                {
                    var tum = ThicknessUnitRx.Match(parentDir);
                    if (tum.Success && TryParseNum(tum.Groups[1].Value, out double ptv) && ptv is >= 0.1 and <= 100.0)
                        thk = ptv;
                    else
                    {
                        var tm = ThicknessPrefixedRx.Match(parentDir);
                        if (tm.Success && TryParseNum(tm.Groups[1].Value, out double pt) && pt is >= 0.1 and <= 100.0)
                            thk = pt;
                    }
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
                bool afterBends = false;
                bool afterBendUnit = false;
                while (i < template.Length)
                {
                    if (template[i] == '{')
                    {
                        int close = template.IndexOf('}', i + 1);
                        if (close > i)
                        {
                            string tok = template.Substring(i + 1, close - i - 1).Trim().ToLowerInvariant();
                            char nextChar = close + 1 < template.Length ? template[close + 1] : '\0';
                            sb.Append(tok switch
                            {
                                "name" => @".*?",
                                "mat" or "material" => nextChar == '-'
                                    ? @"(?<mat>[^_\-\(\)\[\],;]+?)"
                                    : @"(?<mat>[^_\(\)\[\],;]+?)",
                                "thk" or "thickness" => @"(?<thk>\d+(?:[.,]\d+)?)",
                                "qty" or "quantity" => @"(?<qty>\d+)",
                                "bends" => @"(?<bends>\d+)",
                                "bendlen" => afterBendUnit ? @"(?<bendlen>\d+(?:[.,]\d+)?)?" : @"(?<bendlen>\d+(?:[.,]\d+)?)",
                                _ => @".*?"
                            });
                            afterBends = tok == "bends";
                            afterBendUnit = false;
                            i = close + 1;
                            continue;
                        }
                    }
                    if (template[i] == ' ')
                    {
                        sb.Append(@"\s+");
                        afterBends = false;
                        afterBendUnit = false;
                    }
                    else if (afterBends && (template[i] is 'g' or 'G' or 'г' or 'Г'))
                    {
                        sb.Append("[gг]");
                        afterBends = false;
                        afterBendUnit = true;
                    }
                    else
                    {
                        sb.Append(Regex.Escape(template[i].ToString()));
                        afterBends = false;
                        afterBendUnit = false;
                    }
                    i++;
                }
                sb.Append("$");
                rx = new Regex(sb.ToString(), RegexOptions.IgnoreCase);
            }

            var m = rx.Match(name);
            if (!m.Success && !template.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
            {
                string relaxedPattern = rx.ToString().TrimEnd('$') + @"(?:_\d+)?$";
                m = new Regex(relaxedPattern, RegexOptions.IgnoreCase).Match(name);
            }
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

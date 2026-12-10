using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;

namespace Consysto.Nesting.Core;

public sealed record PartNumberTableRow(
    int Number,
    string PartName,
    string SheetLabel,
    int SheetQuantity,
    int TotalQuantity,
    double WidthMm,
    double HeightMm,
    string EngravingStatus);

/// <summary>
/// Builds and exports the numbered parts bill-of-materials table to OpenXML .xlsx
/// without external dependencies.
/// </summary>
public static class PartNumberingTableExporter
{
    public static IReadOnlyList<PartNumberTableRow> BuildRows(
        IReadOnlyList<PartDefinition> parts,
        NestingResult? layout,
        PartNumberingOptions numbering)
    {
        var numbers = PartNumberEngraver.BuildNumberMap(parts, layout);
        var labelCache = layout != null && numbering.Enabled
            ? PartNumberEngraver.BuildLayoutLabelCache(layout, numbering, parts)
            : null;

        var rows = new List<PartNumberTableRow>();
        var seenParts = new HashSet<PartDefinition>(ReferenceEqualityComparer.Instance);

        void AppendPartRows(PartDefinition part, int number)
        {
            if (!seenParts.Add(part)) return;
            double w = Math.Round(part.Bounds.Width, 1);
            double h = Math.Round(part.Bounds.Height, 1);

            if (layout == null || layout.Sheets.Count == 0)
            {
                string st = DescribePartStatus(part, null, number, numbering);
                rows.Add(new PartNumberTableRow(number, part.Name, CoreLoc.T("Не разложена", "Not nested"), 0, part.Quantity, w, h, st));
                return;
            }

            bool anyOnSheet = false;
            foreach (var sheet in layout.Sheets)
            {
                var matching = sheet.Placements.Where(p => ReferenceEquals(p.Part, part)).ToList();
                if (matching.Count == 0) continue;
                anyOnSheet = true;

                string st = DescribeSheetGroupStatus(matching, labelCache, part, number, numbering);
                rows.Add(new PartNumberTableRow(
                    number,
                    part.Name,
                    CoreLoc.T($"Лист {sheet.Index + 1}", $"Sheet {sheet.Index + 1}"),
                    matching.Count,
                    part.Quantity,
                    w,
                    h,
                    st));
            }

            if (!anyOnSheet)
            {
                string st = DescribePartStatus(part, null, number, numbering);
                rows.Add(new PartNumberTableRow(number, part.Name, CoreLoc.T("Не разложена", "Not nested"), 0, part.Quantity, w, h, st));
            }
        }

        foreach (var p in parts)
            AppendPartRows(p, numbers[p]);

        if (layout != null)
        {
            foreach (var sh in layout.Sheets)
            foreach (var pl in sh.Placements)
                AppendPartRows(pl.Part, numbers[pl.Part]);
        }

        return rows
            .OrderBy(r => r.Number)
            .ThenBy(r => r.SheetLabel, StringComparer.CurrentCulture)
            .ToList();
    }

    public static void ExportXlsx(
        string targetPath,
        IReadOnlyList<PartDefinition> parts,
        NestingResult? layout,
        PartNumberingOptions numbering)
    {
        var rows = BuildRows(parts, layout, numbering);
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(targetPath)) File.Delete(targetPath);

        using var fs = new FileStream(targetPath, FileMode.CreateNew, FileAccess.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        WriteEntry(zip, "[Content_Types].xml",
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
            "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
            "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
            "<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
            "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>" +
            "</Types>");

        WriteEntry(zip, "_rels/.rels",
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
            "</Relationships>");

        WriteEntry(zip, "xl/_rels/workbook.xml.rels",
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/>" +
            "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>" +
            "</Relationships>");

        WriteEntry(zip, "xl/workbook.xml",
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
            $"<sheets><sheet name=\"{SecurityElement.Escape(CoreLoc.T("Нумерация деталей", "Part Numbering"))}\" sheetId=\"1\" r:id=\"rId1\"/></sheets>" +
            "</workbook>");

        WriteEntry(zip, "xl/styles.xml",
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
            "<fonts count=\"2\">" +
              "<font><sz val=\"11\"/><name val=\"Segoe UI\"/></font>" +
              "<font><b/><sz val=\"11\"/><name val=\"Segoe UI\"/></font>" +
            "</fonts>" +
            "<fills count=\"3\">" +
              "<fill><patternFill patternType=\"none\"/></fill>" +
              "<fill><patternFill patternType=\"gray125\"/></fill>" +
              "<fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFEFE7DA\"/></patternFill></fill>" +
            "</fills>" +
            "<borders count=\"2\">" +
              "<border><left/><right/><top/><bottom/><diagonal/></border>" +
              "<border><left style=\"thin\"><color rgb=\"FFD9C8B1\"/></left><right style=\"thin\"><color rgb=\"FFD9C8B1\"/></right><top style=\"thin\"><color rgb=\"FFD9C8B1\"/></top><bottom style=\"thin\"><color rgb=\"FFD9C8B1\"/></bottom><diagonal/></border>" +
            "</borders>" +
            "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
            "<cellXfs count=\"3\">" +
              "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>" +
              "<xf numFmtId=\"0\" fontId=\"1\" fillId=\"2\" borderId=\"1\" xfId=\"0\" applyFont=\"1\" applyFill=\"1\" applyBorder=\"1\"/>" +
              "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyBorder=\"1\"/>" +
            "</cellXfs>" +
            "</styleSheet>");

        WriteEntry(zip, "xl/worksheets/sheet1.xml", BuildWorksheetXml(rows));
    }

    private static string DescribeSheetGroupStatus(
        IReadOnlyList<NestingPlacement> matching,
        Dictionary<(PartDefinition Part, long Angle100, bool Mirrored), PlacementEngravingInfo>? cache,
        PartDefinition part,
        int number,
        PartNumberingOptions options)
    {
        if (!options.Enabled) return CoreLoc.T("Отключена", "Disabled");
        if (cache == null) return DescribePartStatus(part, null, number, options);

        int applied = 0;
        double h = 0;
        var lastState = PartEngravingState.SkippedNoSpace;
        foreach (var pl in matching)
        {
            long a100 = (long)Math.Round(PlacementGeometry.Normalize(pl.RotationDegrees) * 100);
            if (cache.TryGetValue((pl.Part, a100, pl.Mirrored), out var info))
            {
                lastState = info.State;
                if (info.State == PartEngravingState.Applied)
                {
                    applied++;
                    h = Math.Max(h, info.AppliedHeightMm);
                }
            }
        }

        if (applied == matching.Count)
            return CoreLoc.T(FormattableString.Invariant($"Да (h {h:0.#} мм)"), FormattableString.Invariant($"Yes (h {h:0.#} mm)"));
        if (applied > 0)
            return CoreLoc.T(FormattableString.Invariant($"Частично ({applied}/{matching.Count}, h {h:0.#} мм)"), FormattableString.Invariant($"Partial ({applied}/{matching.Count}, h {h:0.#} mm)"));
        return FormatNonApplied(lastState, options);
    }

    private static string DescribePartStatus(
        PartDefinition part,
        PlacementEngravingInfo? info,
        int number,
        PartNumberingOptions options)
    {
        if (!options.Enabled) return CoreLoc.T("Отключена", "Disabled");
        info ??= PartNumberEngraver.BuildLocalLabel(part, 0, false, number, options);
        return info.State == PartEngravingState.Applied
            ? CoreLoc.T(FormattableString.Invariant($"Да (h {info.AppliedHeightMm:0.#} мм)"), FormattableString.Invariant($"Yes (h {info.AppliedHeightMm:0.#} mm)"))
            : FormatNonApplied(info.State, options);
    }

    private static string FormatNonApplied(PartEngravingState state, PartNumberingOptions options) => state switch
    {
        PartEngravingState.SkippedTooSmall => CoreLoc.T(FormattableString.Invariant($"Пропущена (< {options.MinSideMm:0.#} мм)"), FormattableString.Invariant($"Skipped (< {options.MinSideMm:0.#} mm)")),
        PartEngravingState.SkippedNoSpace => CoreLoc.T("Нет места внутри контура", "No space inside contour"),
        _ => CoreLoc.T("Отключена", "Disabled")
    };

    private static string BuildWorksheetXml(IReadOnlyList<PartNumberTableRow> rows)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">");
        sb.Append("<cols>");
        sb.Append("<col min=\"1\" max=\"1\" width=\"8\" customWidth=\"1\"/>");
        sb.Append("<col min=\"2\" max=\"2\" width=\"38\" customWidth=\"1\"/>");
        sb.Append("<col min=\"3\" max=\"3\" width=\"16\" customWidth=\"1\"/>");
        sb.Append("<col min=\"4\" max=\"4\" width=\"15\" customWidth=\"1\"/>");
        sb.Append("<col min=\"5\" max=\"5\" width=\"15\" customWidth=\"1\"/>");
        sb.Append("<col min=\"6\" max=\"6\" width=\"18\" customWidth=\"1\"/>");
        sb.Append("<col min=\"7\" max=\"7\" width=\"28\" customWidth=\"1\"/>");
        sb.Append("</cols>");
        sb.Append("<sheetData>");

        AppendHeaderRow(sb, 1, new[]
        {
            CoreLoc.T("№", "#"),
            CoreLoc.T("Обозначение детали", "Part Name"),
            CoreLoc.T("Лист", "Sheet"),
            CoreLoc.T("Шт. на листе", "Qty on Sheet"),
            CoreLoc.T("Всего шт.", "Total Qty"),
            CoreLoc.T("Габариты, мм", "Dimensions, mm"),
            CoreLoc.T("Гравировка", "Engraving")
        });

        for (int i = 0; i < rows.Count; i++)
        {
            int rIdx = i + 2;
            var r = rows[i];
            sb.AppendFormat(CultureInfo.InvariantCulture, "<row r=\"{0}\">", rIdx);
            AppendNumCell(sb, "A" + rIdx, r.Number, style: 2);
            AppendTextCell(sb, "B" + rIdx, r.PartName, style: 2);
            AppendTextCell(sb, "C" + rIdx, r.SheetLabel, style: 2);
            AppendNumCell(sb, "D" + rIdx, r.SheetQuantity, style: 2);
            AppendNumCell(sb, "E" + rIdx, r.TotalQuantity, style: 2);
            AppendTextCell(sb, "F" + rIdx, FormattableString.Invariant($"{r.WidthMm:0.#} × {r.HeightMm:0.#}"), style: 2);
            AppendTextCell(sb, "G" + rIdx, r.EngravingStatus, style: 2);
            sb.Append("</row>");
        }

        sb.Append("</sheetData>");
        sb.AppendFormat(CultureInfo.InvariantCulture, "<autoFilter ref=\"A1:G{0}\"/>", Math.Max(1, rows.Count + 1));
        sb.Append("</worksheet>");
        return sb.ToString();
    }

    private static void AppendHeaderRow(StringBuilder sb, int rowIdx, string[] headers)
    {
        sb.AppendFormat(CultureInfo.InvariantCulture, "<row r=\"{0}\" ht=\"22\" customHeight=\"1\">", rowIdx);
        for (int c = 0; c < headers.Length; c++)
        {
            string cellRef = ((char)('A' + c)).ToString() + rowIdx;
            AppendTextCell(sb, cellRef, headers[c], style: 1);
        }
        sb.Append("</row>");
    }

    private static void AppendTextCell(StringBuilder sb, string cellRef, string text, int style)
    {
        string esc = SecurityElement.Escape(text) ?? "";
        sb.AppendFormat(CultureInfo.InvariantCulture,
            "<c r=\"{0}\" s=\"{1}\" t=\"inlineStr\"><is><t>{2}</t></is></c>", cellRef, style, esc);
    }

    private static void AppendNumCell(StringBuilder sb, string cellRef, int val, int style)
    {
        sb.AppendFormat(CultureInfo.InvariantCulture,
            "<c r=\"{0}\" s=\"{1}\"><v>{2}</v></c>", cellRef, style, val);
    }

    private static void WriteEntry(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var sw = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        sw.Write(content);
    }
}

using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security;
using System.Text;

namespace Consysto.Nesting.Core;

/// <summary>Exports cutting cost estimates to OpenXML (.xlsx) and print-ready A4 HTML for PDF generation.</summary>
public static class CostEstimateExporter
{
    public static void ExportXlsx(string path, CostEstimateReport report, IReadOnlyList<CuttingPriceRate>? priceList = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(report);

        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (dir != null) Directory.CreateDirectory(dir);

        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        bool hasRates = priceList != null && priceList.Count > 0;
        var sheetOverrides = new StringBuilder();
        sheetOverrides.Append("<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
        sheetOverrides.Append("<Override PartName=\"/xl/worksheets/sheet2.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
        if (hasRates)
            sheetOverrides.Append("<Override PartName=\"/xl/worksheets/sheet3.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");

        Put(zip, "[Content_Types].xml",
            $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>{sheetOverrides}</Types>");
        Put(zip, "_rels/.rels",
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");

        var wbSheets = new StringBuilder();
        wbSheets.Append($"<sheet name=\"{SecurityElement.Escape(CoreLoc.T("Смета", "Estimate"))}\" sheetId=\"1\" r:id=\"rId1\"/>");
        wbSheets.Append($"<sheet name=\"{SecurityElement.Escape(CoreLoc.T("Детали", "Parts"))}\" sheetId=\"2\" r:id=\"rId2\"/>");
        if (hasRates)
            wbSheets.Append($"<sheet name=\"{SecurityElement.Escape(CoreLoc.T("Прайс-лист", "Price List"))}\" sheetId=\"3\" r:id=\"rId3\"/>");

        Put(zip, "xl/workbook.xml",
            $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>{wbSheets}</sheets></workbook>");

        var wbRels = new StringBuilder();
        wbRels.Append("<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/>");
        wbRels.Append("<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet2.xml\"/>");
        if (hasRates)
            wbRels.Append("<Relationship Id=\"rId3\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet3.xml\"/>");

        Put(zip, "xl/_rels/workbook.xml.rels",
            $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">{wbRels}</Relationships>");

        string cur = report.CurrencySymbol;
        string pcs = CoreLoc.T("шт.", "pcs");
        string kg = CoreLoc.T("кг", "kg");
        string mUnit = CoreLoc.T("м", "m");

        var summary = new List<object[]>
        {
            new object[] { CoreLoc.T("Показатель", "Metric"), CoreLoc.T("Значение", "Value"), CoreLoc.T("Единица", "Unit") },
            new object[] { CoreLoc.T("Режим учёта металла", "Metal calculation mode"), FormatMetalMode(report.MetalMode), "" },
            new object[] { CoreLoc.T("Листов в раскладке", "Nested sheets"), report.SheetCount, pcs },
            new object[] { CoreLoc.T("Деталей всего", "Total parts"), report.PartCount, pcs },
            new object[] { CoreLoc.T("Длина реза CUT", "CUT length"), Math.Round(report.TotalCutLengthMm / 1000.0, 3), mUnit },
            new object[] { CoreLoc.T("Длина гравировки ENGRAVE", "ENGRAVE length"), Math.Round(report.TotalEngraveLengthMm / 1000.0, 3), mUnit },
            new object[] { CoreLoc.T("Количество врезок", "Pierces"), report.TotalPierces, pcs },
            new object[] { CoreLoc.T("Количество гибов", "Bends"), report.TotalBends, pcs },
            new object[] { CoreLoc.T("Масса деталей (чистая)", "Parts net mass"), Math.Round(report.TotalPartMassKg, 3), kg },
            new object[] { CoreLoc.T("Масса заготовок (по габариту)", "Blanks mass (bounding)"), Math.Round(report.TotalBlankMassKg, 3), kg },
            new object[] { CoreLoc.T("Масса листов раскроя", "Stock sheets mass"), Math.Round(report.TotalStockMassKg, 3), kg },
            new object[] { CoreLoc.T("Масса деловых остатков", "Usable remnants mass"), Math.Round(report.TotalRemnantMassKg, 3), kg },
            new object[] { CoreLoc.T("Стоимость металла", "Metal cost"), report.MetalCost, cur },
            new object[] { CoreLoc.T("Стоимость резки", "Cutting cost"), report.CutCost, cur },
            new object[] { CoreLoc.T("Стоимость врезок", "Piercing cost"), report.PierceCost, cur },
            new object[] { CoreLoc.T("Стоимость гибки", "Bending cost"), report.BendCost, cur },
            new object[] { CoreLoc.T("Подытог", "Subtotal"), report.SubtotalCost, cur },
            new object[] { CoreLoc.T($"Наценка / скидка ({report.MarkupPercent:0.##}%)", $"Markup / discount ({report.MarkupPercent:0.##}%)"), report.MarkupCost, cur },
            new object[] { CoreLoc.T("ИТОГО ПО СМЕТЕ", "TOTAL ESTIMATE"), report.TotalCost, cur },
            new object[] { CoreLoc.T("Справочно: стоимость деловых остатков", "Reference: usable remnants value"), report.RemnantValueEstimate, cur }
        };
        foreach (var w in report.Warnings)
            summary.Add(new object[] { CoreLoc.T("Примечание", "Note"), w, "" });

        WriteSheet(zip, "xl/worksheets/sheet1.xml", summary);

        var parts = new List<object[]>
        {
            new object[]
            {
                CoreLoc.T("Деталь", "Part"),
                CoreLoc.T("Материал", "Material"),
                CoreLoc.T("Толщина, мм", "Thickness, mm"),
                CoreLoc.T("Кол-во", "Qty"),
                CoreLoc.T("Длина реза (1 шт.), м", "Cut length (1 pc), m"),
                CoreLoc.T("Врезки (1 шт.)", "Pierces (1 pc)"),
                CoreLoc.T("Гибы (1 шт.)", "Bends (1 pc)"),
                CoreLoc.T("Масса деталей, кг", "Net mass, kg"),
                CoreLoc.T("Масса заготовок, кг", "Blank mass, kg"),
                CoreLoc.T($"Металл, {cur}", $"Metal, {cur}"),
                CoreLoc.T($"Резка, {cur}", $"Cutting, {cur}"),
                CoreLoc.T($"Врезки, {cur}", $"Pierces, {cur}"),
                CoreLoc.T($"Гибка, {cur}", $"Bending, {cur}"),
                CoreLoc.T($"Итого, {cur}", $"Total, {cur}"),
                CoreLoc.T("Применённый тариф", "Matched rate")
            }
        };

        foreach (var p in report.Parts)
        {
            parts.Add(new object[]
            {
                p.Name,
                p.Material,
                p.ThicknessMm,
                p.Quantity,
                Math.Round(p.CutLengthMm / 1000.0, 3),
                p.PierceCount,
                p.BendCount,
                Math.Round(p.MassKg, 3),
                Math.Round(p.BlankMassKg, 3),
                p.MetalCost,
                p.CutCost,
                p.PierceCost,
                p.BendCost,
                p.TotalCost,
                p.MatchedRateInfo
            });
        }

        WriteSheet(zip, "xl/worksheets/sheet2.xml", parts);

        if (hasRates && priceList != null)
        {
            var rates = new List<object[]>
            {
                new object[]
                {
                    CoreLoc.T("Материал", "Material"),
                    CoreLoc.T("Толщина, мм", "Thickness, mm"),
                    CoreLoc.T($"Рез за 1 м, {cur}", $"Cut per m, {cur}"),
                    CoreLoc.T($"Врезка, {cur}", $"Pierce, {cur}"),
                    CoreLoc.T($"Металл за 1 кг, {cur}", $"Metal per kg, {cur}"),
                    CoreLoc.T($"Металл за 1 м², {cur}", $"Metal per m², {cur}"),
                    CoreLoc.T($"Гиб, {cur}", $"Bend, {cur}")
                }
            };
            foreach (var r in priceList)
            {
                rates.Add(new object[]
                {
                    r.Material,
                    r.ThicknessMm,
                    r.CutPricePerMeter,
                    r.PiercePrice,
                    r.MetalPricePerKg,
                    r.MetalPricePerM2,
                    r.BendPrice
                });
            }
            WriteSheet(zip, "xl/worksheets/sheet3.xml", rates);
        }
    }

    public static string BuildPrintableHtml(CostEstimateReport report, string? projectTitle = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        string cur = WebUtility.HtmlEncode(report.CurrencySymbol);
        string title = CoreLoc.T("Смета на лазерную резку", "Laser Cutting Cost Estimate");
        string sub = string.IsNullOrWhiteSpace(projectTitle)
            ? DateTime.Now.ToString("dd.MM.yyyy HH:mm")
            : $"{WebUtility.HtmlEncode(projectTitle)} · {DateTime.Now:dd.MM.yyyy HH:mm}";

        var rowsHtml = new StringBuilder();
        int idx = 1;
        foreach (var p in report.Parts)
        {
            rowsHtml.Append("<tr>");
            rowsHtml.Append($"<td class=\"num\">{idx++}</td>");
            rowsHtml.Append($"<td>{WebUtility.HtmlEncode(p.Name)}</td>");
            rowsHtml.Append($"<td>{WebUtility.HtmlEncode(p.Material)}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.ThicknessMm:0.##}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.Quantity}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.CutLengthMm / 1000.0:F2}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.PierceCount}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.BendCount}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.MassKg:F2}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.MetalCost:N2}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.CutCost:N2}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.PierceCost:N2}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.BendCost:N2}</td>");
            rowsHtml.Append($"<td class=\"num bold\">{p.TotalCost:N2} {cur}</td>");
            rowsHtml.Append("</tr>");
        }

        var warnHtml = new StringBuilder();
        if (report.Warnings.Count > 0)
        {
            warnHtml.Append("<div class=\"notes\"><b>");
            warnHtml.Append(WebUtility.HtmlEncode(CoreLoc.T("Примечания и допущения:", "Notes & assumptions:")));
            warnHtml.Append("</b><ul>");
            foreach (var w in report.Warnings)
                warnHtml.Append($"<li>{WebUtility.HtmlEncode(w)}</li>");
            warnHtml.Append("</ul></div>");
        }

        string markupRow = Math.Abs(report.MarkupPercent) > 1e-6
            ? $"<tr><td>{WebUtility.HtmlEncode(CoreLoc.T($"Наценка / скидка ({report.MarkupPercent:0.##}%)", $"Markup / discount ({report.MarkupPercent:0.##}%)"))}</td><td class=\"num\">{report.MarkupCost:N2} {cur}</td></tr>"
            : "";

        string bendRow = report.IncludeBends
            ? $"<tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Гибка", "Bending"))} ({report.TotalBends} {WebUtility.HtmlEncode(CoreLoc.T("шт.", "pcs"))})</td><td class=\"num\">{report.BendCost:N2} {cur}</td></tr>"
            : "";

        return $@"<!doctype html>
<html lang=""{CoreLoc.T("ru", "en")}"">
<head>
<meta charset=""utf-8"">
<title>{WebUtility.HtmlEncode(title)}</title>
<style>
@page {{ size: A4 landscape; margin: 12mm; }}
* {{ box-sizing: border-box; }}
body {{ font-family: 'Segoe UI', Arial, sans-serif; color: #1e2430; font-size: 11px; margin: 0; padding: 0; }}
.head {{ display: flex; justify-content: space-between; align-items: flex-end; border-bottom: 2px solid #2b579a; padding-bottom: 8px; margin-bottom: 12px; }}
.head h1 {{ margin: 0; font-size: 18px; color: #1a2233; }}
.head .meta {{ color: #5b6577; font-size: 11px; }}
.summary-grid {{ display: grid; grid-template-columns: 1fr 1fr; gap: 12px; margin-bottom: 14px; }}
.box {{ border: 1px solid #d5dbe5; border-radius: 6px; padding: 8px 10px; background: #f8fafc; }}
.box h2 {{ margin: 0 0 6px 0; font-size: 12px; color: #2b579a; text-transform: uppercase; letter-spacing: .04em; }}
.kv {{ width: 100%; border-collapse: collapse; }}
.kv td {{ padding: 2px 4px; border-bottom: 1px solid #e7ebf2; }}
.kv tr:last-child td {{ border-bottom: none; }}
.kv .total td {{ font-weight: 700; font-size: 13px; color: #1a2233; border-top: 2px solid #2b579a; padding-top: 5px; }}
table.parts {{ width: 100%; border-collapse: collapse; font-size: 10.5px; }}
table.parts th {{ background: #2b579a; color: #fff; text-align: left; padding: 5px 6px; font-weight: 600; }}
table.parts th.num, table.parts td.num {{ text-align: right; font-variant-numeric: tabular-nums; }}
table.parts td {{ padding: 4px 6px; border-bottom: 1px solid #e2e7f0; }}
table.parts tr:nth-child(even) td {{ background: #f8fafc; }}
.bold {{ font-weight: 600; }}
.notes {{ margin-top: 12px; padding: 8px 10px; background: #fffbeb; border: 1px solid #f5d061; border-radius: 6px; font-size: 10px; color: #664d03; }}
.notes ul {{ margin: 4px 0 0 16px; padding: 0; }}
.foot {{ margin-top: 10px; font-size: 9.5px; color: #7b8494; text-align: right; }}
</style>
</head>
<body>
  <div class=""head"">
    <div>
      <h1>{WebUtility.HtmlEncode(title)}</h1>
      <div class=""meta"">{sub}</div>
    </div>
    <div class=""meta"">Consysto Nesting · {WebUtility.HtmlEncode(FormatMetalMode(report.MetalMode))}</div>
  </div>

  <div class=""summary-grid"">
    <div class=""box"">
      <h2>{WebUtility.HtmlEncode(CoreLoc.T("Технические параметры", "Technical Summary"))}</h2>
      <table class=""kv"">
        <tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Листов / деталей", "Sheets / parts"))}</td><td class=""num"">{report.SheetCount} / {report.PartCount} {WebUtility.HtmlEncode(CoreLoc.T("шт.", "pcs"))}</td></tr>
        <tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Общая длина реза", "Total cut length"))}</td><td class=""num"">{report.TotalCutLengthMm / 1000.0:F2} {WebUtility.HtmlEncode(CoreLoc.T("м", "m"))}</td></tr>
        <tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Количество врезок", "Total pierces"))}</td><td class=""num"">{report.TotalPierces} {WebUtility.HtmlEncode(CoreLoc.T("шт.", "pcs"))}</td></tr>
        <tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Масса деталей / заготовок", "Net / blank mass"))}</td><td class=""num"">{report.TotalPartMassKg:F2} / {report.TotalBlankMassKg:F2} {WebUtility.HtmlEncode(CoreLoc.T("кг", "kg"))}</td></tr>
      </table>
    </div>
    <div class=""box"">
      <h2>{WebUtility.HtmlEncode(CoreLoc.T("Расчёт стоимости", "Cost Breakdown"))}</h2>
      <table class=""kv"">
        <tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Металл", "Material"))}</td><td class=""num"">{report.MetalCost:N2} {cur}</td></tr>
        <tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Лазерная резка", "Laser cutting"))}</td><td class=""num"">{report.CutCost:N2} {cur}</td></tr>
        <tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Врезки", "Piercing"))}</td><td class=""num"">{report.PierceCost:N2} {cur}</td></tr>
        {bendRow}
        {markupRow}
        <tr class=""total""><td>{WebUtility.HtmlEncode(CoreLoc.T("ИТОГО", "TOTAL"))}</td><td class=""num"">{report.TotalCost:N2} {cur}</td></tr>
      </table>
    </div>
  </div>

  <table class=""parts"">
    <thead>
      <tr>
        <th class=""num"">№</th>
        <th>{WebUtility.HtmlEncode(CoreLoc.T("Деталь", "Part"))}</th>
        <th>{WebUtility.HtmlEncode(CoreLoc.T("Материал", "Material"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Толщ., мм", "Thk, mm"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Кол-во", "Qty"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Рез, м", "Cut, m"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Врезки", "Pierces"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Гибы", "Bends"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Масса, кг", "Mass, kg"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Металл", "Metal"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Резка", "Cut"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Врезки", "Pierce"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Гибка", "Bend"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Итого", "Total"))}</th>
      </tr>
    </thead>
    <tbody>
      {rowsHtml}
    </tbody>
  </table>

  {warnHtml}
  <div class=""foot"">Consysto Nesting</div>
</body>
</html>";
    }

    private static string FormatMetalMode(MetalCostMode mode) => mode switch
    {
        MetalCostMode.PartMass => CoreLoc.T("По массе деталей", "By net part mass"),
        MetalCostMode.BlankMass => CoreLoc.T("По массе заготовок", "By blank mass"),
        MetalCostMode.SheetArea => CoreLoc.T("По площади листов", "By sheet area"),
        MetalCostMode.None => CoreLoc.T("Без учёта металла", "Cutting only (no metal)"),
        _ => mode.ToString()
    };

    private static void Put(ZipArchive z, string name, string xml)
    {
        var e = z.CreateEntry(name, CompressionLevel.Optimal);
        using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
        w.Write(xml);
    }

    private static void WriteSheet(ZipArchive z, string path, IReadOnlyList<object[]> rows)
    {
        var b = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
        for (int r = 0; r < rows.Count; r++)
        {
            b.Append("<row r=\"").Append(r + 1).Append("\">");
            for (int c = 0; c < rows[r].Length; c++)
            {
                var v = rows[r][c];
                string cell = Column(c) + (r + 1);
                if (v is string s)
                    b.Append("<c r=\"").Append(cell).Append("\" t=\"inlineStr\"><is><t xml:space=\"preserve\">").Append(SecurityElement.Escape(s)).Append("</t></is></c>");
                else
                    b.Append("<c r=\"").Append(cell).Append("\"><v>").Append(Convert.ToString(v, CultureInfo.InvariantCulture)).Append("</v></c>");
            }
            b.Append("</row>");
        }
        b.Append("</sheetData></worksheet>");
        Put(z, path, b.ToString());
    }

    private static string Column(int i)
    {
        string s = "";
        for (i++; i > 0; i = (i - 1) / 26)
            s = (char)('A' + (i - 1) % 26) + s;
        return s;
    }
}

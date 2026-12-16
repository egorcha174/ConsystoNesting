using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security;
using System.Text;

namespace Consysto.Nesting.Core;

/// <summary>Exports cutting cost estimates to OpenXML (.xlsx) and print-ready A4 HTML for PDF generation.</summary>
public static class CostEstimateExporter
{
    public static void ExportXlsx(
        string path,
        CostEstimateReport report,
        IReadOnlyList<CuttingPriceRate>? priceList = null,
        ReportHeaderInfo? header = null,
        IReadOnlyDictionary<string, byte[]>? partThumbnailsPng = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(report);

        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (dir != null) Directory.CreateDirectory(dir);

        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        bool hasRates = priceList != null && priceList.Count > 0;
        var anchors = new List<OpenXmlDrawingHelper.RowImageAnchor>();
        var imgRowIndices = new HashSet<int>();
        if (partThumbnailsPng != null && partThumbnailsPng.Count > 0)
        {
            for (int i = 0; i < report.Parts.Count; i++)
            {
                var p = report.Parts[i];
                if (TryGetPartPng(partThumbnailsPng, p.Name, p.Material, p.ThicknessMm, out var pngBytes) && pngBytes.Length > 0)
                {
                    int rowIdx0 = i + 1;
                    anchors.Add(new OpenXmlDrawingHelper.RowImageAnchor(rowIdx0, pngBytes, p.Name));
                    imgRowIndices.Add(rowIdx0);
                }
            }
        }
        bool hasDrawings = anchors.Count > 0;

        var sheetOverrides = new StringBuilder();
        sheetOverrides.Append("<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
        sheetOverrides.Append("<Override PartName=\"/xl/worksheets/sheet2.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
        if (hasRates)
            sheetOverrides.Append("<Override PartName=\"/xl/worksheets/sheet3.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
        if (hasDrawings)
            sheetOverrides.Append("<Override PartName=\"/xl/drawings/drawing1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.drawing+xml\"/>");

        string pngDefault = hasDrawings ? "<Default Extension=\"png\" ContentType=\"image/png\"/>" : "";
        Put(zip, "[Content_Types].xml",
            $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/>{pngDefault}<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>{sheetOverrides}</Types>");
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
        string minUnit = CoreLoc.T("мин", "min");

        var summary = new List<object[]>();
        AppendHeaderRows(summary, header);
        summary.Add(new object[] { CoreLoc.T("Показатель", "Metric"), CoreLoc.T("Значение", "Value"), CoreLoc.T("Единица", "Unit") });
        summary.Add(new object[] { CoreLoc.T("Режим расчёта резки", "Cutting pricing mode"), report.PricingMode == CuttingPricingMode.MachineHour ? CoreLoc.T($"По машино-часу ({report.MachineHourRate:0.##} {cur}/ч)", $"Machine-hour ({report.MachineHourRate:0.##} {cur}/h)") : CoreLoc.T("По прайсу (₽/м + ₽/врез)", "Price list"), "" });
        summary.Add(new object[] { CoreLoc.T("Профиль лазера", "Laser profile"), $"{report.LaserPowerKw:0.#} {CoreLoc.T("кВт", "kW")} · {LaserCuttingModes.FormatGas(report.AssistGas)} · ×{report.DynamicsFactor:0.00}", "" });
        summary.Add(new object[] { CoreLoc.T("Режим учёта металла", "Metal calculation mode"), FormatMetalMode(report.MetalMode), "" });
        summary.Add(new object[] { CoreLoc.T("Листов в раскладке", "Nested sheets"), report.SheetCount, pcs });
        summary.Add(new object[] { CoreLoc.T("Деталей всего", "Total parts"), report.PartCount, pcs });
        summary.Add(new object[] { CoreLoc.T("Длина реза CUT", "CUT length"), Math.Round(report.TotalCutLengthMm / 1000.0, 3), mUnit });
        summary.Add(new object[] { CoreLoc.T("Длина гравировки ENGRAVE", "ENGRAVE length"), Math.Round(report.TotalEngraveLengthMm / 1000.0, 3), mUnit });
        summary.Add(new object[] { CoreLoc.T("Количество врезок", "Pierces"), report.TotalPierces, pcs });
        summary.Add(new object[] { CoreLoc.T("Количество гибов", "Bends"), report.TotalBends, pcs });
        summary.Add(new object[] { CoreLoc.T("Расчётное время резки", "Estimated cutting time"), Math.Round(report.EstimatedTotalMinutes, 2), minUnit });
        summary.Add(new object[] { CoreLoc.T("Масса деталей (чистая)", "Parts net mass"), Math.Round(report.TotalPartMassKg, 3), kg });
        summary.Add(new object[] { CoreLoc.T("Масса заготовок (по габариту)", "Blanks mass (bounding)"), Math.Round(report.TotalBlankMassKg, 3), kg });
        summary.Add(new object[] { CoreLoc.T("Масса листов раскроя", "Stock sheets mass"), Math.Round(report.TotalStockMassKg, 3), kg });
        summary.Add(new object[] { CoreLoc.T("Масса деловых остатков", "Usable remnants mass"), Math.Round(report.TotalRemnantMassKg, 3), kg });
        summary.Add(new object[] { CoreLoc.T("Стоимость металла", "Metal cost") + (Math.Abs(report.MetalMarkupPercent) > 1e-6 ? $" (+{report.MetalMarkupPercent:0.##}%)" : ""), report.MetalCost, cur });
        summary.Add(new object[] { CoreLoc.T("Стоимость резки", "Cutting cost"), report.CutCost, cur });
        summary.Add(new object[] { CoreLoc.T("Стоимость врезок", "Piercing cost"), report.PierceCost, cur });
        summary.Add(new object[] { CoreLoc.T("Стоимость гравировки", "Engraving cost"), report.EngraveCost, cur });
        summary.Add(new object[] { CoreLoc.T("Стоимость гибки", "Bending cost"), report.BendCost, cur });
        summary.Add(new object[] { CoreLoc.T("Подготовка листов", "Sheet setup"), report.SheetPrepCost, cur });
        summary.Add(new object[] { CoreLoc.T("Подытог", "Subtotal"), report.SubtotalCost, cur });
        summary.Add(new object[] { CoreLoc.T($"Наценка / скидка ({report.MarkupPercent:0.##}%)", $"Markup / discount ({report.MarkupPercent:0.##}%)"), report.MarkupCost, cur });
        summary.Add(new object[] { CoreLoc.T("Доплата до мин. заказа", "Minimum order adjustment"), report.MinimumOrderAdjustment, cur });
        summary.Add(new object[] { CoreLoc.T("Итого без НДС", "Total before VAT"), report.TotalBeforeVat, cur });
        summary.Add(new object[] { CoreLoc.T($"НДС ({report.VatPercent:0.##}%)", $"VAT ({report.VatPercent:0.##}%)"), report.VatCost, cur });
        summary.Add(new object[] { CoreLoc.T("ИТОГО ПО СМЕТЕ", "TOTAL ESTIMATE"), report.TotalCost, cur });
        summary.Add(new object[] { CoreLoc.T("Справочно: стоимость деловых остатков", "Reference: usable remnants value"), report.RemnantValueEstimate, cur });
        foreach (var w in report.Warnings)
            summary.Add(new object[] { CoreLoc.T("Примечание", "Note"), w, "" });

        WriteSheet(zip, "xl/worksheets/sheet1.xml", summary);

        var partHeaders = new List<object>();
        if (hasDrawings) partHeaders.Add(CoreLoc.T("Эскиз", "Sketch"));
        partHeaders.AddRange(new object[]
        {
            CoreLoc.T("Деталь", "Part"),
            CoreLoc.T("Материал", "Material"),
            CoreLoc.T("Толщина, мм", "Thickness, mm"),
            CoreLoc.T("Кол-во", "Qty"),
            CoreLoc.T("Длина реза (1 шт.), м", "Cut length (1 pc), m"),
            CoreLoc.T("Грав. (1 шт.), м", "Engrave (1 pc), m"),
            CoreLoc.T("Врезки (1 шт.)", "Pierces (1 pc)"),
            CoreLoc.T("Гибы (1 шт.)", "Bends (1 pc)"),
            CoreLoc.T("Скорость, м/мин", "Speed, m/min"),
            CoreLoc.T("Время, мин", "Time, min"),
            CoreLoc.T("Масса деталей, кг", "Net mass, kg"),
            CoreLoc.T("Масса заготовок, кг", "Blank mass, kg"),
            CoreLoc.T($"Металл, {cur}", $"Metal, {cur}"),
            CoreLoc.T($"Резка, {cur}", $"Cutting, {cur}"),
            CoreLoc.T($"Врезки, {cur}", $"Pierces, {cur}"),
            CoreLoc.T($"Гравировка, {cur}", $"Engraving, {cur}"),
            CoreLoc.T($"Гибка, {cur}", $"Bending, {cur}"),
            CoreLoc.T($"Итого, {cur}", $"Total, {cur}"),
            CoreLoc.T("Применённый тариф", "Matched rate")
        });
        var parts = new List<object[]> { partHeaders.ToArray() };

        foreach (var p in report.Parts)
        {
            var row = new List<object>();
            if (hasDrawings) row.Add("");
            row.AddRange(new object[]
            {
                p.Name,
                p.Material,
                p.ThicknessMm,
                p.Quantity,
                Math.Round(p.CutLengthMm / 1000.0, 3),
                Math.Round(p.EngraveLengthMm / 1000.0, 3),
                p.PierceCount,
                p.BendCount,
                Math.Round(p.CutSpeedMmPerMin / 1000.0, 2),
                Math.Round(p.EstimatedCutMinutes + p.EstimatedPierceMinutes, 2),
                Math.Round(p.MassKg, 3),
                Math.Round(p.BlankMassKg, 3),
                p.MetalCost,
                p.CutCost,
                p.PierceCost,
                p.EngraveCost,
                p.BendCost,
                p.TotalCost,
                p.MatchedRateInfo
            });
            parts.Add(row.ToArray());
        }

        OpenXmlDrawingHelper.WritePartsSheetWithOptionalDrawings(zip, "xl/worksheets/sheet2.xml", parts, hasDrawings, imgRowIndices);
        if (hasDrawings)
            OpenXmlDrawingHelper.WriteDrawingForSheet2(zip, anchors);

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

    public static string BuildPrintableHtml(CostEstimateReport report, string? projectTitle = null, ReportHeaderInfo? header = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        string cur = WebUtility.HtmlEncode(report.CurrencySymbol);
        string title = !string.IsNullOrWhiteSpace(header?.DocumentTitle)
            ? header.DocumentTitle.Trim()
            : CoreLoc.T("Смета на лазерную резку", "Laser Cutting Cost Estimate");
        if (!string.IsNullOrWhiteSpace(header?.DocumentNumber))
            title += $" № {header.DocumentNumber.Trim()}";

        string dateText = !string.IsNullOrWhiteSpace(header?.DocumentDate)
            ? header.DocumentDate.Trim()
            : DateTime.Now.ToString("dd.MM.yyyy HH:mm");
        string orderText = !string.IsNullOrWhiteSpace(header?.OrderTitle) ? header.OrderTitle.Trim() : (projectTitle ?? "");
        string sub = string.IsNullOrWhiteSpace(orderText)
            ? WebUtility.HtmlEncode(dateText)
            : $"{WebUtility.HtmlEncode(orderText)} · {WebUtility.HtmlEncode(dateText)}";

        var rowsHtml = new StringBuilder();
        int idx = 1;
        foreach (var p in report.Parts)
        {
            string thumbHtml = string.IsNullOrWhiteSpace(p.SvgThumbnail) ? "" : p.SvgThumbnail;
            double partMin = p.EstimatedCutMinutes + p.EstimatedPierceMinutes;
            rowsHtml.Append("<tr>");
            rowsHtml.Append($"<td class=\"num\">{idx++}</td>");
            rowsHtml.Append($"<td class=\"thumb\">{thumbHtml}</td>");
            rowsHtml.Append($"<td>{WebUtility.HtmlEncode(p.Name)}</td>");
            rowsHtml.Append($"<td>{WebUtility.HtmlEncode(p.Material)}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.ThicknessMm:0.##}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.Quantity}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.CutLengthMm / 1000.0:F2}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.PierceCount}</td>");
            rowsHtml.Append($"<td class=\"num\">{partMin:F2}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.BendCount}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.MassKg:F2}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.MetalCost:N2}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.CutCost:N2}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.PierceCost:N2}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.EngraveCost:N2}</td>");
            rowsHtml.Append($"<td class=\"num\">{p.BendCost:N2}</td>");
            rowsHtml.Append($"<td class=\"num bold\">{p.TotalCost:N2} {cur}</td>");
            rowsHtml.Append("</tr>");
        }

        static string BuildPartyBox(string label, CompanyProfile? c)
        {
            if (c == null || string.IsNullOrWhiteSpace(c.Name)) return "";
            var sb = new StringBuilder();
            sb.Append($"<div class=\"box\"><h2>{WebUtility.HtmlEncode(label)}</h2><div class=\"party-name\">{WebUtility.HtmlEncode(c.Name)}</div>");
            void Line(string k, string v)
            {
                if (!string.IsNullOrWhiteSpace(v))
                    sb.Append($"<div class=\"party-line\"><span>{WebUtility.HtmlEncode(k)}:</span> {WebUtility.HtmlEncode(v)}</div>");
            }
            Line(CoreLoc.T("ИНН / КПП", "Tax ID"), c.InnKpp);
            Line(CoreLoc.T("Адрес", "Address"), c.Address);
            Line(CoreLoc.T("Тел.", "Phone"), c.Phone);
            Line("Email", c.Email);
            Line(CoreLoc.T("Контакт", "Contact"), c.ContactPerson);
            Line(CoreLoc.T("Реквизиты", "Bank"), c.BankDetails);
            sb.Append("</div>");
            return sb.ToString();
        }

        string partiesHtml = "";
        string cBox = BuildPartyBox(CoreLoc.T("Исполнитель", "Contractor"), header?.Contractor);
        string zBox = BuildPartyBox(CoreLoc.T("Заказчик", "Customer"), header?.Customer);
        if (!string.IsNullOrEmpty(cBox) || !string.IsNullOrEmpty(zBox))
            partiesHtml = $"<div class=\"summary-grid\">{cBox}{zBox}</div>";
        string headerNoteHtml = !string.IsNullOrWhiteSpace(header?.Notes)
            ? $"<div class=\"header-note\">{WebUtility.HtmlEncode(header.Notes.Trim())}</div>"
            : "";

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

        string engraveRow = report.EngraveCost > 0
            ? $"<tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Гравировка", "Engraving"))} ({report.TotalEngraveLengthMm / 1000.0:F2} {WebUtility.HtmlEncode(CoreLoc.T("м", "m"))})</td><td class=\"num\">{report.EngraveCost:N2} {cur}</td></tr>"
            : "";

        string prepRow = report.SheetPrepCost > 0
            ? $"<tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Подготовка листов", "Sheet setup"))} ({report.SheetCount} {WebUtility.HtmlEncode(CoreLoc.T("шт.", "pcs"))})</td><td class=\"num\">{report.SheetPrepCost:N2} {cur}</td></tr>"
            : "";

        string minOrderRow = report.MinimumOrderAdjustment > 0
            ? $"<tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Доплата до мин. заказа", "Min. order adjustment"))}</td><td class=\"num\">{report.MinimumOrderAdjustment:N2} {cur}</td></tr>"
            : "";

        string vatRow = report.VatPercent > 0
            ? $"<tr><td>{WebUtility.HtmlEncode(CoreLoc.T($"НДС ({report.VatPercent:0.##}%)", $"VAT ({report.VatPercent:0.##}%)"))}</td><td class=\"num\">{report.VatCost:N2} {cur}</td></tr>"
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
table.parts td {{ padding: 4px 6px; border-bottom: 1px solid #e2e7f0; vertical-align: middle; }}
table.parts td.thumb {{ width: 58px; padding: 2px 4px; text-align: center; }}
table.parts td.thumb svg {{ width: 52px; height: 38px; display: block; margin: 0 auto; }}
.party-name {{ font-weight: 700; font-size: 12px; margin-bottom: 3px; color: #1a2233; }}
.party-line {{ font-size: 10px; color: #3d4756; line-height: 1.35; }}
.party-line span {{ color: #6b7280; }}
.header-note {{ margin: 0 0 10px 0; padding: 6px 10px; border-left: 3px solid #2b579a; background: #f3f6fb; font-size: 10.5px; color: #2b3440; }}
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

  {partiesHtml}
  {headerNoteHtml}

  <div class=""summary-grid"">
    <div class=""box"">
      <h2>{WebUtility.HtmlEncode(CoreLoc.T("Технические параметры", "Technical Summary"))}</h2>
      <table class=""kv"">
        <tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Листов / деталей", "Sheets / parts"))}</td><td class=""num"">{report.SheetCount} / {report.PartCount} {WebUtility.HtmlEncode(CoreLoc.T("шт.", "pcs"))}</td></tr>
        <tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Профиль станка", "Laser profile"))}</td><td class=""num"">{report.LaserPowerKw:0.#} {WebUtility.HtmlEncode(CoreLoc.T("кВт", "kW"))} · {WebUtility.HtmlEncode(LaserCuttingModes.FormatGas(report.AssistGas))}</td></tr>
        <tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Общая длина реза", "Total cut length"))}</td><td class=""num"">{report.TotalCutLengthMm / 1000.0:F2} {WebUtility.HtmlEncode(CoreLoc.T("м", "m"))}</td></tr>
        <tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Количество врезок", "Total pierces"))}</td><td class=""num"">{report.TotalPierces} {WebUtility.HtmlEncode(CoreLoc.T("шт.", "pcs"))}</td></tr>
        <tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Расчётное время резки", "Estimated cutting time"))}</td><td class=""num"">{report.EstimatedTotalMinutes:F1} {WebUtility.HtmlEncode(CoreLoc.T("мин", "min"))}</td></tr>
        <tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Масса деталей / заготовок", "Net / blank mass"))}</td><td class=""num"">{report.TotalPartMassKg:F2} / {report.TotalBlankMassKg:F2} {WebUtility.HtmlEncode(CoreLoc.T("кг", "kg"))}</td></tr>
      </table>
    </div>
    <div class=""box"">
      <h2>{WebUtility.HtmlEncode(CoreLoc.T("Расчёт стоимости", "Cost Breakdown"))}</h2>
      <table class=""kv"">
        <tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Металл", "Material") + (Math.Abs(report.MetalMarkupPercent) > 1e-6 ? $" (+{report.MetalMarkupPercent:0.##}%)" : ""))}</td><td class=""num"">{report.MetalCost:N2} {cur}</td></tr>
        <tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Лазерная резка", "Laser cutting"))}</td><td class=""num"">{report.CutCost:N2} {cur}</td></tr>
        <tr><td>{WebUtility.HtmlEncode(CoreLoc.T("Врезки", "Piercing"))}</td><td class=""num"">{report.PierceCost:N2} {cur}</td></tr>
        {engraveRow}
        {bendRow}
        {prepRow}
        {markupRow}
        {minOrderRow}
        {vatRow}
        <tr class=""total""><td>{WebUtility.HtmlEncode(CoreLoc.T("ИТОГО", "TOTAL"))}</td><td class=""num"">{report.TotalCost:N2} {cur}</td></tr>
      </table>
    </div>
  </div>

  <table class=""parts"">
    <thead>
      <tr>
        <th class=""num"">№</th>
        <th>{WebUtility.HtmlEncode(CoreLoc.T("Эскиз", "Sketch"))}</th>
        <th>{WebUtility.HtmlEncode(CoreLoc.T("Деталь", "Part"))}</th>
        <th>{WebUtility.HtmlEncode(CoreLoc.T("Материал", "Material"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Толщ., мм", "Thk, mm"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Кол-во", "Qty"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Рез, м", "Cut, m"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Врезки", "Pierces"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Время, мин", "Time, min"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Гибы", "Bends"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Масса, кг", "Mass, kg"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Металл", "Metal"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Резка", "Cut"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Врезки", "Pierce"))}</th>
        <th class=""num"">{WebUtility.HtmlEncode(CoreLoc.T("Грав.", "Engr."))}</th>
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

    public static void ExportPriceListCsv(string path, IReadOnlyList<CuttingPriceRate> rates)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(rates);
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (dir != null) Directory.CreateDirectory(dir);

        var sb = new StringBuilder();
        sb.AppendLine("Материал;Толщина_мм;Рез_за_1м;Врезка;Металл_за_кг;Металл_за_м2;Гиб");
        foreach (var r in rates)
        {
            string mat = r.Material.Replace(";", ",").Trim();
            sb.AppendLine(string.Join(";",
                mat,
                r.ThicknessMm.ToString("0.###", CultureInfo.InvariantCulture),
                r.CutPricePerMeter.ToString("0.##", CultureInfo.InvariantCulture),
                r.PiercePrice.ToString("0.##", CultureInfo.InvariantCulture),
                r.MetalPricePerKg.ToString("0.##", CultureInfo.InvariantCulture),
                r.MetalPricePerM2.ToString("0.##", CultureInfo.InvariantCulture),
                r.BendPrice.ToString("0.##", CultureInfo.InvariantCulture)));
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    public static void ExportPriceListXlsx(string path, IReadOnlyList<CuttingPriceRate> rates, string currencySymbol = "₽")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(rates);
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (dir != null) Directory.CreateDirectory(dir);

        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        Put(zip, "[Content_Types].xml",
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
        Put(zip, "_rels/.rels",
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
        Put(zip, "xl/workbook.xml",
            $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"{SecurityElement.Escape(CoreLoc.T("Прайс-лист", "Price List"))}\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
        Put(zip, "xl/_rels/workbook.xml.rels",
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");

        string cur = string.IsNullOrWhiteSpace(currencySymbol) ? "₽" : currencySymbol.Trim();
        var rows = new List<object[]>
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
        foreach (var r in rates)
        {
            rows.Add(new object[]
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
        WriteSheet(zip, "xl/worksheets/sheet1.xml", rows);
    }

    public static IReadOnlyList<CuttingPriceRate> ImportPriceList(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
            throw new FileNotFoundException(CoreLoc.T("Файл прайса не найден.", "Price list file not found."), path);

        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".xlsx")
            return ImportPriceListXlsx(path);

        var lines = File.ReadAllLines(path, Encoding.UTF8);
        var result = new List<CuttingPriceRate>();
        foreach (var raw in lines)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            char sep = raw.Contains(';') ? ';' : (raw.Contains('\t') ? '\t' : ',');
            var cols = raw.Split(sep);
            if (cols.Length < 3) continue;
            if (TryParseRateRow(cols, out var rate))
                result.Add(rate);
        }
        if (result.Count == 0)
            throw new InvalidDataException(CoreLoc.T("В файле не найдено ни одной строки тарифа.", "No valid rate rows found in file."));
        return result;
    }

    private static IReadOnlyList<CuttingPriceRate> ImportPriceListXlsx(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var sharedStrings = new List<string>();
        var ssEntry = zip.GetEntry("xl/sharedStrings.xml");
        if (ssEntry != null)
        {
            using var s = ssEntry.Open();
            var doc = System.Xml.Linq.XDocument.Load(s);
            foreach (var si in doc.Descendants().Where(e => e.Name.LocalName == "si"))
                sharedStrings.Add(string.Concat(si.Descendants().Where(e => e.Name.LocalName == "t").Select(t => t.Value)));
        }

        var sheetEntry = zip.GetEntry("xl/worksheets/sheet1.xml")
            ?? zip.Entries.FirstOrDefault(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException(CoreLoc.T("В XLSX не найден лист с данными.", "No worksheet found in XLSX."));

        using var shStream = sheetEntry.Open();
        var shDoc = System.Xml.Linq.XDocument.Load(shStream);
        var result = new List<CuttingPriceRate>();

        foreach (var rowEl in shDoc.Descendants().Where(e => e.Name.LocalName == "row"))
        {
            var cols = new string[7];
            int colPos = 0;
            foreach (var cEl in rowEl.Elements().Where(e => e.Name.LocalName == "c"))
            {
                string? rRef = cEl.Attribute("r")?.Value;
                int idx = !string.IsNullOrEmpty(rRef) ? ParseColumnIndex(rRef) : colPos;
                colPos = idx + 1;
                if (idx < 0 || idx >= 7) continue;

                string type = cEl.Attribute("t")?.Value ?? "";
                string val = "";
                if (type == "inlineStr")
                {
                    val = string.Concat(cEl.Descendants().Where(e => e.Name.LocalName == "t").Select(t => t.Value));
                }
                else
                {
                    var vEl = cEl.Elements().FirstOrDefault(e => e.Name.LocalName == "v");
                    if (vEl != null)
                    {
                        if (type == "s" && int.TryParse(vEl.Value, out int ssIdx) && ssIdx >= 0 && ssIdx < sharedStrings.Count)
                            val = sharedStrings[ssIdx];
                        else
                            val = vEl.Value;
                    }
                }
                cols[idx] = val;
            }
            if (TryParseRateRow(cols, out var rate))
                result.Add(rate);
        }

        if (result.Count == 0)
            throw new InvalidDataException(CoreLoc.T("В XLSX не найдено ни одной строки тарифа.", "No valid rate rows found in XLSX."));
        return result;
    }

    private static int ParseColumnIndex(string cellRef)
    {
        int col = 0;
        foreach (char ch in cellRef)
        {
            if (ch is >= 'A' and <= 'Z') col = col * 26 + (ch - 'A' + 1);
            else if (ch is >= 'a' and <= 'z') col = col * 26 + (ch - 'a' + 1);
            else break;
        }
        return col - 1;
    }

    internal static void AppendHeaderRows(List<object[]> summary, ReportHeaderInfo? header)
    {
        if (header == null) return;
        bool hasAny = !string.IsNullOrWhiteSpace(header.DocumentTitle) ||
                      !string.IsNullOrWhiteSpace(header.DocumentNumber) ||
                      !string.IsNullOrWhiteSpace(header.DocumentDate) ||
                      !string.IsNullOrWhiteSpace(header.OrderTitle) ||
                      !string.IsNullOrWhiteSpace(header.Notes) ||
                      (header.Contractor != null && !string.IsNullOrWhiteSpace(header.Contractor.Name)) ||
                      (header.Customer != null && !string.IsNullOrWhiteSpace(header.Customer.Name));
        if (!hasAny) return;

        string docTitle = string.IsNullOrWhiteSpace(header.DocumentTitle)
            ? CoreLoc.T("Отчёт", "Report")
            : header.DocumentTitle.Trim();
        if (!string.IsNullOrWhiteSpace(header.DocumentNumber))
            docTitle += $" № {header.DocumentNumber.Trim()}";
        summary.Add(new object[] { CoreLoc.T("Документ", "Document"), docTitle, header.DocumentDate?.Trim() ?? "" });
        if (!string.IsNullOrWhiteSpace(header.OrderTitle))
            summary.Add(new object[] { CoreLoc.T("Заказ / проект", "Order / project"), header.OrderTitle.Trim(), "" });
        string cLine = CompanyDirectoryStore.FormatRequisitesLine(header.Contractor);
        if (!string.IsNullOrWhiteSpace(cLine))
            summary.Add(new object[] { CoreLoc.T("Исполнитель", "Contractor"), cLine, "" });
        string zLine = CompanyDirectoryStore.FormatRequisitesLine(header.Customer);
        if (!string.IsNullOrWhiteSpace(zLine))
            summary.Add(new object[] { CoreLoc.T("Заказчик", "Customer"), zLine, "" });
        if (!string.IsNullOrWhiteSpace(header.Notes))
            summary.Add(new object[] { CoreLoc.T("Примечание к шапке", "Header note"), header.Notes.Trim(), "" });
        summary.Add(new object[] { "", "", "" });
    }

    internal static bool TryGetPartPng(
        IReadOnlyDictionary<string, byte[]>? thumbs,
        string name,
        string material,
        double thicknessMm,
        out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (thumbs == null || thumbs.Count == 0) return false;
        string composite = $"{name}|{material}|{thicknessMm:0.###}";
        if (thumbs.TryGetValue(composite, out var found) && found != null)
        {
            bytes = found;
            return true;
        }
        if (thumbs.TryGetValue(name, out found) && found != null)
        {
            bytes = found;
            return true;
        }
        return false;
    }

    private static bool TryParseRateRow(IReadOnlyList<string> cols, out CuttingPriceRate rate)
    {
        rate = default!;
        string mat = (cols[0] ?? "").Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(mat)) return false;
        if (!TryParseFlexDouble(cols[1], out double thk) || thk < 0) return false;
        double cut = cols.Count > 2 && TryParseFlexDouble(cols[2], out var cVal) ? Math.Max(0, cVal) : 0;
        double pierce = cols.Count > 3 && TryParseFlexDouble(cols[3], out var pVal) ? Math.Max(0, pVal) : 0;
        double kg = cols.Count > 4 && TryParseFlexDouble(cols[4], out var kVal) ? Math.Max(0, kVal) : 0;
        double m2 = cols.Count > 5 && TryParseFlexDouble(cols[5], out var mVal) ? Math.Max(0, mVal) : 0;
        double bend = cols.Count > 6 && TryParseFlexDouble(cols[6], out var bVal) ? Math.Max(0, bVal) : 0;
        rate = new CuttingPriceRate(mat, Math.Round(thk, 3), cut, pierce, kg, m2, bend);
        return true;
    }

    private static bool TryParseFlexDouble(string? raw, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim().Trim('"').Replace(" ", "").Replace('\u00A0'.ToString(), "").Replace(',', '.');
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }
}

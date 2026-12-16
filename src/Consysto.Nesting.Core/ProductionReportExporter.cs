using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;

namespace Consysto.Nesting.Core;

/// <summary>Three-sheet OpenXML production report; no Excel runtime or external package required.</summary>
public static class ProductionReportExporter
{
 public static void ExportXlsx(
  string path,
  ProductionReport report,
  ReportHeaderInfo? header=null,
  IReadOnlyDictionary<string,byte[]>? partThumbnailsPng=null)
 {
  ArgumentException.ThrowIfNullOrWhiteSpace(path);ArgumentNullException.ThrowIfNull(report);
  var dir=Path.GetDirectoryName(Path.GetFullPath(path));if(dir!=null)Directory.CreateDirectory(dir);
  using var fs=new FileStream(path,FileMode.Create,FileAccess.ReadWrite,FileShare.None);
  using var zip=new ZipArchive(fs,ZipArchiveMode.Create);

  var anchors=new List<OpenXmlDrawingHelper.RowImageAnchor>();
  var imgRowIndices=new HashSet<int>();
  if(partThumbnailsPng!=null&&partThumbnailsPng.Count>0)
  {
   for(int i=0;i<report.Parts.Count;i++)
   {
    var p=report.Parts[i];
    if(CostEstimateExporter.TryGetPartPng(partThumbnailsPng,p.Name,p.Material,p.ThicknessMm,out var pngBytes)&&pngBytes.Length>0)
    {
     int rowIdx0=i+1;
     anchors.Add(new OpenXmlDrawingHelper.RowImageAnchor(rowIdx0,pngBytes,p.Name));
     imgRowIndices.Add(rowIdx0);
    }
   }
  }
  bool hasDrawings=anchors.Count>0;
  string pngDefault=hasDrawings?"<Default Extension=\"png\" ContentType=\"image/png\"/>":"";
  string drawingOverride=hasDrawings?"<Override PartName=\"/xl/drawings/drawing1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.drawing+xml\"/>":"";

  Put(zip,"[Content_Types].xml",$"<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/>{pngDefault}<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/><Override PartName=\"/xl/worksheets/sheet2.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/><Override PartName=\"/xl/worksheets/sheet3.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>{drawingOverride}</Types>");
  Put(zip,"_rels/.rels","<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
  Put(zip,"xl/workbook.xml",$"<?xml version=\"1.0\" encoding=\"UTF-8\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"{SecurityElement.Escape(CoreLoc.T("Сводка","Summary"))}\" sheetId=\"1\" r:id=\"rId1\"/><sheet name=\"{SecurityElement.Escape(CoreLoc.T("Детали","Parts"))}\" sheetId=\"2\" r:id=\"rId2\"/><sheet name=\"{SecurityElement.Escape(CoreLoc.T("Листы и остатки","Sheets & Remnants"))}\" sheetId=\"3\" r:id=\"rId3\"/></sheets></workbook>");
  Put(zip,"xl/_rels/workbook.xml.rels","<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/><Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet2.xml\"/><Relationship Id=\"rId3\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet3.xml\"/></Relationships>");
  string pcs=CoreLoc.T("шт.","pcs"),m2=CoreLoc.T("м²","m²"),kg=CoreLoc.T("кг","kg"),mUnit=CoreLoc.T("м","m"),minUnit=CoreLoc.T("мин","min");
  var summary=new List<object[]>();
  CostEstimateExporter.AppendHeaderRows(summary,header);
  summary.AddRange(new[]{
   new object[]{CoreLoc.T("Показатель","Metric"),CoreLoc.T("Значение","Value"),CoreLoc.T("Единица","Unit")},
   new object[]{CoreLoc.T("Профиль лазера","Laser profile"),$"{report.LaserPowerKw:0.#} {CoreLoc.T("кВт","kW")} · {report.AssistGas} · ×{report.DynamicsFactor:0.00}",""},
   new object[]{CoreLoc.T("Листов","Sheets"),report.SheetCount,pcs},
   new object[]{CoreLoc.T("Деталей в раскладке","Nested parts"),report.PartCount,pcs},
   new object[]{CoreLoc.T("Площадь исходного материала","Stock sheet area"),report.StockAreaMm2/1e6,m2},
   new object[]{CoreLoc.T("Площадь деталей","Parts area"),report.PartAreaMm2/1e6,m2},
   new object[]{CoreLoc.T("Площадь пригодных прямоугольных остатков","Usable rectangular remnants area"),report.RemnantAreaMm2/1e6,m2},
   new object[]{CoreLoc.T("Площадь отходов (оценка)","Scrap area (est.)"),report.WasteAreaMm2/1e6,m2},
   new object[]{CoreLoc.T("Масса исходного материала","Stock sheet mass"),report.StockMassKg,kg},
   new object[]{CoreLoc.T("Масса деталей","Parts mass"),report.PartMassKg,kg},
   new object[]{CoreLoc.T("Масса остатков","Remnants mass"),report.RemnantMassKg,kg},
   new object[]{CoreLoc.T("Масса отходов (оценка)","Scrap mass (est.)"),report.WasteMassKg,kg},
   new object[]{CoreLoc.T("Длина реза CUT","CUT length"),report.CutLengthMm/1000,mUnit},
   new object[]{CoreLoc.T("Длина гравировки ENGRAVE","ENGRAVE length"),report.EngraveLengthMm/1000,mUnit},
   new object[]{CoreLoc.T("Количество проколов (оценка)","Pierces (est.)"),report.PierceCount,pcs},
   new object[]{CoreLoc.T("Время резки (оценка)","Cutting time (est.)"),report.EstimatedCutMinutes,minUnit},
   new object[]{CoreLoc.T("Время гравировки (оценка)","Engraving time (est.)"),report.EstimatedEngraveMinutes,minUnit},
   new object[]{CoreLoc.T("Время проколов (оценка)","Piercing time (est.)"),report.EstimatedPierceMinutes,minUnit},
   new object[]{CoreLoc.T("Общее машинное время (оценка)","Total machine time (est.)"),report.EstimatedTotalMinutes,minUnit}
  });
  foreach(var warning in report.Warnings) summary.Add(new object[]{CoreLoc.T("ПРЕДУПРЕЖДЕНИЕ","WARNING"),warning,CoreLoc.T("Проверьте исходные параметры","Check source parameters")});
  WriteSheet(zip,"xl/worksheets/sheet1.xml",summary);
  var pHead=new List<object>();
  if(hasDrawings)pHead.Add(CoreLoc.T("Эскиз","Sketch"));
  pHead.AddRange(new object[]{
   CoreLoc.T("Деталь","Part"),CoreLoc.T("Материал","Material"),CoreLoc.T("Толщина, мм","Thickness, mm"),
   CoreLoc.T("Кол-во","Qty"),CoreLoc.T("Площадь, мм²","Area, mm²"),CoreLoc.T("CUT, мм","CUT, mm"),
   CoreLoc.T("ENGRAVE, мм","ENGRAVE, mm"),CoreLoc.T("Проколы, шт.","Pierces, pcs"),
   CoreLoc.T("Скорость, м/мин","Speed, m/min"),CoreLoc.T("Время, мин","Time, min"),
   CoreLoc.T("Плотность, кг/м³","Density, kg/m³"),CoreLoc.T("Масса, кг","Mass, kg")
  });
  var parts=new List<object[]>{pHead.ToArray()};
  foreach(var p in report.Parts)
  {
   var row=new List<object>();
   if(hasDrawings)row.Add("");
   row.AddRange(new object[]{p.Name,p.Material,p.ThicknessMm,p.Quantity,p.AreaMm2,p.CutLengthMm,p.EngraveLengthMm,p.PierceCount,Math.Round(p.CutSpeedMmPerMin/1000.0,2),Math.Round(p.EstimatedCutMinutes+p.EstimatedPierceMinutes,2),p.DensityKgM3,p.MassKg});
   parts.Add(row.ToArray());
  }
  OpenXmlDrawingHelper.WritePartsSheetWithOptionalDrawings(zip,"xl/worksheets/sheet2.xml",parts,hasDrawings,imgRowIndices);
  if(hasDrawings)OpenXmlDrawingHelper.WriteDrawingForSheet2(zip,anchors);
  var sheets=new List<object[]>{new object[]{
   CoreLoc.T("Лист","Sheet"),CoreLoc.T("Деталей","Parts"),CoreLoc.T("Площадь деталей, мм²","Parts area, mm²"),
   CoreLoc.T("CUT, мм","CUT, mm"),CoreLoc.T("ENGRAVE, мм","ENGRAVE, mm"),CoreLoc.T("Проколы","Pierces"),
   CoreLoc.T("Площадь остатков, мм²","Remnants area, mm²"),CoreLoc.T("Масса остатков, кг","Remnants mass, kg"),
   CoreLoc.T("X остатка, мм","Remnant X, mm"),CoreLoc.T("Y остатка, мм","Remnant Y, mm"),
   CoreLoc.T("Ширина, мм","Width, mm"),CoreLoc.T("Высота, мм","Height, mm")
  }};
  foreach(var sh in report.Sheets){if(sh.Remnants.Count==0)sheets.Add(new object[]{sh.SheetIndex+1,sh.PartCount,sh.MaterialAreaMm2,sh.CutLengthMm,sh.EngraveLengthMm,sh.PierceCount,sh.RemnantAreaMm2,sh.RemnantMassKg,"","","",""});else foreach(var rem in sh.Remnants)sheets.Add(new object[]{sh.SheetIndex+1,sh.PartCount,sh.MaterialAreaMm2,sh.CutLengthMm,sh.EngraveLengthMm,sh.PierceCount,sh.RemnantAreaMm2,sh.RemnantMassKg,rem.X,rem.Y,rem.WidthMm,rem.HeightMm});}
  WriteSheet(zip,"xl/worksheets/sheet3.xml",sheets);
 }
 private static void Put(ZipArchive z,string name,string xml){var e=z.CreateEntry(name,CompressionLevel.Optimal);using var w=new StreamWriter(e.Open(),new UTF8Encoding(false));w.Write(xml);}
 private static void WriteSheet(ZipArchive z,string path,IReadOnlyList<object[]> rows)
 {
  var b=new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
  for(int r=0;r<rows.Count;r++){b.Append("<row r=\"").Append(r+1).Append("\">");for(int c=0;c<rows[r].Length;c++){var v=rows[r][c];string cell=Column(c)+(r+1);if(v is string s)b.Append("<c r=\"").Append(cell).Append("\" t=\"inlineStr\"><is><t xml:space=\"preserve\">").Append(SecurityElement.Escape(s)).Append("</t></is></c>");else b.Append("<c r=\"").Append(cell).Append("\"><v>").Append(Convert.ToString(v,CultureInfo.InvariantCulture)).Append("</v></c>");}b.Append("</row>");}b.Append("</sheetData></worksheet>");Put(z,path,b.ToString());
 }
 private static string Column(int i){string s="";for(i++;i>0;i=(i-1)/26)s=(char)('A'+(i-1)%26)+s;return s;}
}

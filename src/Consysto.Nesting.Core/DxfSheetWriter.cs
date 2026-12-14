using Consysto.FlatPattern.Geometry;
using System.Globalization;
using System.Text;

namespace Consysto.Nesting.Core;

/// <summary>Writes CUT and ENGRAVE using exact original line and arc geometry.
/// Strict CreateNew writes; verifies the new document and never alters source DXFs.
/// </summary>
public static class DxfSheetWriter
{
    public static void Export(
        NestingResult result,
        int sheetIndex,
        string target,
        PartNumberingOptions? numbering = null,
        IReadOnlyList<PartDefinition>? sourceParts = null,
        RemnantCutOptions? remnantCut = null)
    {
        var sheet = result.Sheets.Single(s => s.Index == sheetIndex);
        if (sheet.Placements.Count == 0 && sheet.Graphics.Count == 0)
            throw new InvalidOperationException("Пустой лист.");
        if (!LayoutSafety.Validate(result, sheetIndex, out string reason))
            throw new InvalidDataException("Небезопасная раскладка: " + reason);

        var labelCache = numbering?.Enabled == true
            ? PartNumberEngraver.BuildLayoutLabelCache(result, numbering, sourceParts)
            : null;
        var drawing = new DxfDrawing();
        foreach (var placement in sheet.Placements)
        {
            var p = placement.Part;
            if (p.Geometry.Elements.Any(e => e.Layer is not ("CUT" or "ENGRAVE" or "BEND")))
                throw new InvalidDataException("Обнаружен слой без технологического назначения: экспорт остановлен.");
            drawing.Elements.AddRange(PlacementGeometry.OnSheet(placement)
                .Where(e => e.Layer is "CUT" or "ENGRAVE"));
            if (labelCache != null)
            {
                long a100 = (long)Math.Round(PlacementGeometry.Normalize(placement.RotationDegrees) * 100);
                if (labelCache.TryGetValue((p, a100, placement.Mirrored), out var lbl))
                    drawing.Elements.AddRange(PartNumberEngraver.OnSheetElements(placement, lbl));
            }
        }

        var closedCutDrawing = OnlyCut(drawing);
        var openGraphicLines = new List<DxfElement>();
        foreach (var g in sheet.Graphics)
        {
            var gEls = SheetGraphicGeometry.ToDxfElements(g);
            drawing.Elements.AddRange(gEls);
            if (g.Kind == GraphicShapeKind.Line)
                openGraphicLines.AddRange(gEls.Where(e => e.Layer == "CUT"));
            else
                closedCutDrawing.Elements.AddRange(gEls.Where(e => e.Layer == "CUT"));
        }

        if (remnantCut?.Enabled == true)
        {
            var remnants = ProductionAnalysis.FindRectangularRemnants(
                sheet, result.Options, remnantCut.KerfAllowanceMm, remnantCut.MinimumRemnantDimensionMm);
            var remEls = ProductionAnalysis.BuildRemnantCutElements(remnants, remnantCut.TextHeightMm);
            drawing.Elements.AddRange(remEls);
            closedCutDrawing.Elements.AddRange(remEls.Where(e => e.Layer == "CUT"));
        }

        if (drawing.Elements.Count > 100000)
            throw new InvalidDataException("Слишком много элементов на одном листе.");

        bool hasInteriorOpenCuts = sheet.Placements.Any(p => p.Part.AllowInteriorOpenCuts || p.Part.SoftContours);
        bool hasSoftContours = sheet.Placements.Any(p => p.Part.SoftContours);
        var report = closedCutDrawing.Elements.Count > 0 ? DxfContourValidator.Validate(closedCutDrawing, allowInteriorOpenCuts: hasInteriorOpenCuts) : null;
        if (report != null && !report.CanExport && !hasSoftContours)
            throw new InvalidDataException("Объединённый лист не прошёл проверку геометрии: " +
                string.Join("; ", report.Issues.Where(i => i.Severity == ContourSeverity.Error).Take(3).Select(i => i.Message)));

        var sb = new StringBuilder();
        var body = new StringBuilder();
        int nextHandle = 0x100;
        string NextHandle() => (nextHandle++).ToString("X", CultureInfo.InvariantCulture);

        void PairTo(StringBuilder targetSb, int code, string val) => targetSb.Append(code).Append("\r\n").Append(val).Append("\r\n");
        void NumTo(StringBuilder targetSb, int code, double val) => PairTo(targetSb, code, val.ToString("R", CultureInfo.InvariantCulture));
        void PointTo(StringBuilder targetSb, double x, double y, bool end = false)
        {
            NumTo(targetSb, end ? 11 : 10, x);
            NumTo(targetSb, end ? 21 : 20, y);
            NumTo(targetSb, end ? 31 : 30, 0);
        }

        // CLASSES (empty valid section for AC1015)
        PairTo(body, 0, "SECTION"); PairTo(body, 2, "CLASSES"); PairTo(body, 0, "ENDSEC");

        // TABLES (complete AC1015 symbol tables with consistent handles 1..2B)
        PairTo(body, 0, "SECTION"); PairTo(body, 2, "TABLES");

        // VPORT (table=8, record=23)
        PairTo(body, 0, "TABLE"); PairTo(body, 2, "VPORT"); PairTo(body, 5, "8"); PairTo(body, 330, "0");
        PairTo(body, 100, "AcDbSymbolTable"); PairTo(body, 70, "1");
        PairTo(body, 0, "VPORT"); PairTo(body, 5, "23"); PairTo(body, 330, "8");
        PairTo(body, 100, "AcDbSymbolTableRecord"); PairTo(body, 100, "AcDbViewportTableRecord");
        PairTo(body, 2, "*Active"); PairTo(body, 70, "0");
        NumTo(body, 10, 0); NumTo(body, 20, 0); NumTo(body, 11, 1); NumTo(body, 21, 1);
        NumTo(body, 12, result.Options.SheetWidthMm * 0.5); NumTo(body, 22, result.Options.SheetHeightMm * 0.5);
        NumTo(body, 13, 0); NumTo(body, 23, 0); NumTo(body, 14, 10); NumTo(body, 24, 10);
        NumTo(body, 15, 10); NumTo(body, 25, 10);
        NumTo(body, 16, 0); NumTo(body, 26, 0); NumTo(body, 36, 1);
        NumTo(body, 17, 0); NumTo(body, 27, 0); NumTo(body, 37, 0);
        NumTo(body, 40, Math.Max(100, result.Options.SheetHeightMm * 1.1));
        NumTo(body, 41, 1.6); NumTo(body, 42, 50); NumTo(body, 43, 0); NumTo(body, 44, 0);
        NumTo(body, 50, 0); NumTo(body, 51, 0);
        PairTo(body, 71, "0"); PairTo(body, 72, "100"); PairTo(body, 73, "1"); PairTo(body, 74, "3");
        PairTo(body, 75, "0"); PairTo(body, 76, "0"); PairTo(body, 77, "0"); PairTo(body, 78, "0");
        PairTo(body, 281, "0"); PairTo(body, 65, "1");
        NumTo(body, 110, 0); NumTo(body, 120, 0); NumTo(body, 130, 0);
        NumTo(body, 111, 1); NumTo(body, 121, 0); NumTo(body, 131, 0);
        NumTo(body, 112, 0); NumTo(body, 122, 1); NumTo(body, 132, 0);
        PairTo(body, 79, "0"); NumTo(body, 146, 0);
        PairTo(body, 0, "ENDTAB");

        // LTYPE (table=2, records=24..26)
        PairTo(body, 0, "TABLE"); PairTo(body, 2, "LTYPE"); PairTo(body, 5, "2"); PairTo(body, 330, "0");
        PairTo(body, 100, "AcDbSymbolTable"); PairTo(body, 70, "3");
        void WriteLtype(string h, string name, string desc)
        {
            PairTo(body, 0, "LTYPE"); PairTo(body, 5, h); PairTo(body, 330, "2");
            PairTo(body, 100, "AcDbSymbolTableRecord"); PairTo(body, 100, "AcDbLinetypeTableRecord");
            PairTo(body, 2, name); PairTo(body, 70, "0"); PairTo(body, 3, desc);
            PairTo(body, 72, "65"); PairTo(body, 73, "0"); PairTo(body, 40, "0.0");
        }
        WriteLtype("24", "ByBlock", "");
        WriteLtype("25", "ByLayer", "");
        WriteLtype("26", "Continuous", "Solid line");
        PairTo(body, 0, "ENDTAB");

        // LAYER (table=1, records=27..29, plotstyle=13)
        PairTo(body, 0, "TABLE"); PairTo(body, 2, "LAYER"); PairTo(body, 5, "1"); PairTo(body, 330, "0");
        PairTo(body, 100, "AcDbSymbolTable"); PairTo(body, 70, "3");
        void WriteLayer(string h, string layerName, string colorIndex)
        {
            PairTo(body, 0, "LAYER"); PairTo(body, 5, h); PairTo(body, 330, "1");
            PairTo(body, 100, "AcDbSymbolTableRecord"); PairTo(body, 100, "AcDbLayerTableRecord");
            PairTo(body, 2, layerName); PairTo(body, 70, "0"); PairTo(body, 62, colorIndex);
            PairTo(body, 6, "Continuous"); PairTo(body, 290, "1"); PairTo(body, 370, "-3"); PairTo(body, 390, "13");
        }
        WriteLayer("27", "0", "7");
        WriteLayer("28", "CUT", "7");
        WriteLayer("29", "ENGRAVE", "1");
        PairTo(body, 0, "ENDTAB");

        // STYLE (table=5, record=2A)
        PairTo(body, 0, "TABLE"); PairTo(body, 2, "STYLE"); PairTo(body, 5, "5"); PairTo(body, 330, "0");
        PairTo(body, 100, "AcDbSymbolTable"); PairTo(body, 70, "1");
        PairTo(body, 0, "STYLE"); PairTo(body, 5, "2A"); PairTo(body, 330, "5");
        PairTo(body, 100, "AcDbSymbolTableRecord"); PairTo(body, 100, "AcDbTextStyleTableRecord");
        PairTo(body, 2, "Standard"); PairTo(body, 70, "0");
        NumTo(body, 40, 0); NumTo(body, 41, 1); NumTo(body, 50, 0);
        PairTo(body, 71, "0"); NumTo(body, 42, 2.5); PairTo(body, 3, "txt"); PairTo(body, 4, "");
        PairTo(body, 0, "ENDTAB");

        // VIEW (table=7) & UCS (table=6)
        PairTo(body, 0, "TABLE"); PairTo(body, 2, "VIEW"); PairTo(body, 5, "7"); PairTo(body, 330, "0");
        PairTo(body, 100, "AcDbSymbolTable"); PairTo(body, 70, "0"); PairTo(body, 0, "ENDTAB");
        PairTo(body, 0, "TABLE"); PairTo(body, 2, "UCS"); PairTo(body, 5, "6"); PairTo(body, 330, "0");
        PairTo(body, 100, "AcDbSymbolTable"); PairTo(body, 70, "0"); PairTo(body, 0, "ENDTAB");

        // APPID (table=3, record=2B)
        PairTo(body, 0, "TABLE"); PairTo(body, 2, "APPID"); PairTo(body, 5, "3"); PairTo(body, 330, "0");
        PairTo(body, 100, "AcDbSymbolTable"); PairTo(body, 70, "1");
        PairTo(body, 0, "APPID"); PairTo(body, 5, "2B"); PairTo(body, 330, "3");
        PairTo(body, 100, "AcDbSymbolTableRecord"); PairTo(body, 100, "AcDbRegAppTableRecord");
        PairTo(body, 2, "ACAD"); PairTo(body, 70, "0");
        PairTo(body, 0, "ENDTAB");

        // DIMSTYLE (table=4, record=2C using group 105)
        PairTo(body, 0, "TABLE"); PairTo(body, 2, "DIMSTYLE"); PairTo(body, 5, "4"); PairTo(body, 330, "0");
        PairTo(body, 100, "AcDbSymbolTable"); PairTo(body, 70, "1"); PairTo(body, 100, "AcDbDimStyleTable");
        PairTo(body, 0, "DIMSTYLE"); PairTo(body, 105, "2C"); PairTo(body, 330, "4");
        PairTo(body, 100, "AcDbSymbolTableRecord"); PairTo(body, 100, "AcDbDimStyleTableRecord");
        PairTo(body, 2, "Standard"); PairTo(body, 70, "0");
        PairTo(body, 0, "ENDTAB");

        // BLOCK_RECORD (table=9, *Model_Space=17 -> layout 1A, *Paper_Space=1B -> layout 1E)
        PairTo(body, 0, "TABLE"); PairTo(body, 2, "BLOCK_RECORD"); PairTo(body, 5, "9"); PairTo(body, 330, "0");
        PairTo(body, 100, "AcDbSymbolTable"); PairTo(body, 70, "2");
        PairTo(body, 0, "BLOCK_RECORD"); PairTo(body, 5, "17"); PairTo(body, 330, "9");
        PairTo(body, 100, "AcDbSymbolTableRecord"); PairTo(body, 100, "AcDbBlockTableRecord");
        PairTo(body, 2, "*Model_Space"); PairTo(body, 340, "1A");
        PairTo(body, 0, "BLOCK_RECORD"); PairTo(body, 5, "1B"); PairTo(body, 330, "9");
        PairTo(body, 100, "AcDbSymbolTableRecord"); PairTo(body, 100, "AcDbBlockTableRecord");
        PairTo(body, 2, "*Paper_Space"); PairTo(body, 340, "1E");
        PairTo(body, 0, "ENDTAB");

        PairTo(body, 0, "ENDSEC");

        // BLOCKS (*Model_Space and *Paper_Space)
        PairTo(body, 0, "SECTION"); PairTo(body, 2, "BLOCKS");
        void WriteBlock(string hBegin, string hEnd, string hOwner, string name)
        {
            PairTo(body, 0, "BLOCK"); PairTo(body, 5, hBegin); PairTo(body, 330, hOwner);
            PairTo(body, 100, "AcDbEntity"); PairTo(body, 8, "0");
            PairTo(body, 100, "AcDbBlockBegin"); PairTo(body, 2, name); PairTo(body, 70, "0");
            PointTo(body, 0, 0); PairTo(body, 3, name); PairTo(body, 1, "");
            PairTo(body, 0, "ENDBLK"); PairTo(body, 5, hEnd); PairTo(body, 330, hOwner);
            PairTo(body, 100, "AcDbEntity"); PairTo(body, 8, "0"); PairTo(body, 100, "AcDbBlockEnd");
        }
        WriteBlock("18", "19", "17", "*Model_Space");
        WriteBlock("1C", "1D", "1B", "*Paper_Space");
        PairTo(body, 0, "ENDSEC");

        // ENTITIES (owned by *Model_Space BLOCK_RECORD 17, valid AC1015 subclass markers)
        PairTo(body, 0, "SECTION"); PairTo(body, 2, "ENTITIES");
        foreach (var e in drawing.Elements)
        {
            switch (e.Kind)
            {
                case ElementKind.Line:
                    PairTo(body, 0, "LINE"); PairTo(body, 5, NextHandle()); PairTo(body, 330, "17");
                    PairTo(body, 100, "AcDbEntity"); PairTo(body, 8, e.Layer);
                    if (e.Layer == "ENGRAVE") PairTo(body, 62, "1");
                    PairTo(body, 100, "AcDbLine");
                    PointTo(body, e.X, e.Y); PointTo(body, e.X2, e.Y2, true);
                    break;
                case ElementKind.Circle:
                    PairTo(body, 0, "CIRCLE"); PairTo(body, 5, NextHandle()); PairTo(body, 330, "17");
                    PairTo(body, 100, "AcDbEntity"); PairTo(body, 8, e.Layer);
                    if (e.Layer == "ENGRAVE") PairTo(body, 62, "1");
                    PairTo(body, 100, "AcDbCircle");
                    PointTo(body, e.X, e.Y); NumTo(body, 40, e.Radius);
                    break;
                case ElementKind.Arc:
                    PairTo(body, 0, "ARC"); PairTo(body, 5, NextHandle()); PairTo(body, 330, "17");
                    PairTo(body, 100, "AcDbEntity"); PairTo(body, 8, e.Layer);
                    if (e.Layer == "ENGRAVE") PairTo(body, 62, "1");
                    PairTo(body, 100, "AcDbCircle");
                    PointTo(body, e.X, e.Y); NumTo(body, 40, e.Radius);
                    PairTo(body, 100, "AcDbArc");
                    var a = e.SweepDegrees >= 0 ? e.StartDegrees : e.StartDegrees + e.SweepDegrees;
                    var b = e.SweepDegrees >= 0 ? e.StartDegrees + e.SweepDegrees : e.StartDegrees;
                    NumTo(body, 50, Norm(a)); NumTo(body, 51, Norm(b));
                    break;
                default: throw new InvalidDataException("Неподдерживаемый примитив.");
            }
        }
        PairTo(body, 0, "ENDSEC");

        // OBJECTS (root dictionary A, ACAD_GROUP C, ACAD_LAYOUT D, ACAD_PLOTSTYLENAME 12 -> 13, LAYOUT 1A/1E)
        PairTo(body, 0, "SECTION"); PairTo(body, 2, "OBJECTS");
        PairTo(body, 0, "DICTIONARY"); PairTo(body, 5, "A"); PairTo(body, 330, "0");
        PairTo(body, 100, "AcDbDictionary"); PairTo(body, 281, "1");
        PairTo(body, 3, "ACAD_GROUP"); PairTo(body, 350, "C");
        PairTo(body, 3, "ACAD_LAYOUT"); PairTo(body, 350, "D");
        PairTo(body, 3, "ACAD_PLOTSTYLENAME"); PairTo(body, 350, "12");

        PairTo(body, 0, "DICTIONARY"); PairTo(body, 5, "C"); PairTo(body, 330, "A");
        PairTo(body, 100, "AcDbDictionary"); PairTo(body, 281, "1");

        PairTo(body, 0, "DICTIONARY"); PairTo(body, 5, "D"); PairTo(body, 330, "A");
        PairTo(body, 100, "AcDbDictionary"); PairTo(body, 281, "1");
        PairTo(body, 3, "Model"); PairTo(body, 350, "1A");
        PairTo(body, 3, "Layout1"); PairTo(body, 350, "1E");

        PairTo(body, 0, "ACDBDICTIONARYWDFLT"); PairTo(body, 5, "12"); PairTo(body, 330, "A");
        PairTo(body, 100, "AcDbDictionary"); PairTo(body, 281, "1");
        PairTo(body, 3, "Normal"); PairTo(body, 350, "13");
        PairTo(body, 100, "AcDbDictionaryWithDefault"); PairTo(body, 340, "13");

        PairTo(body, 0, "ACDBPLACEHOLDER"); PairTo(body, 5, "13"); PairTo(body, 330, "12");

        void WriteLayout(string h, string layoutName, string blockRecordHandle, string tabOrder)
        {
            PairTo(body, 0, "LAYOUT"); PairTo(body, 5, h); PairTo(body, 330, "D");
            PairTo(body, 100, "AcDbPlotSettings");
            PairTo(body, 1, ""); PairTo(body, 4, "A4"); PairTo(body, 6, "");
            NumTo(body, 40, 7.5); NumTo(body, 41, 20); NumTo(body, 42, 7.5); NumTo(body, 43, 20);
            NumTo(body, 44, 210); NumTo(body, 45, 297);
            NumTo(body, 46, 0); NumTo(body, 47, 0); NumTo(body, 48, 0); NumTo(body, 49, 0);
            NumTo(body, 140, 0); NumTo(body, 141, 0); NumTo(body, 142, 1); NumTo(body, 143, 1);
            PairTo(body, 70, "688"); PairTo(body, 72, "1"); PairTo(body, 73, "0"); PairTo(body, 74, "5");
            PairTo(body, 7, ""); PairTo(body, 75, "16"); PairTo(body, 76, "0"); PairTo(body, 77, "2"); PairTo(body, 78, "300");
            NumTo(body, 147, 1); NumTo(body, 148, 0); NumTo(body, 149, 0);
            PairTo(body, 100, "AcDbLayout");
            PairTo(body, 1, layoutName); PairTo(body, 70, "1"); PairTo(body, 71, tabOrder);
            NumTo(body, 10, 0); NumTo(body, 20, 0);
            NumTo(body, 11, result.Options.SheetWidthMm); NumTo(body, 21, result.Options.SheetHeightMm);
            NumTo(body, 12, 0); NumTo(body, 22, 0); NumTo(body, 32, 0);
            NumTo(body, 14, 0); NumTo(body, 24, 0); NumTo(body, 34, 0);
            NumTo(body, 15, result.Options.SheetWidthMm); NumTo(body, 25, result.Options.SheetHeightMm); NumTo(body, 35, 0);
            NumTo(body, 146, 0);
            NumTo(body, 13, 0); NumTo(body, 23, 0); NumTo(body, 33, 0);
            NumTo(body, 16, 1); NumTo(body, 26, 0); NumTo(body, 36, 0);
            NumTo(body, 17, 0); NumTo(body, 27, 1); NumTo(body, 37, 0);
            PairTo(body, 76, "0"); PairTo(body, 330, blockRecordHandle);
        }
        WriteLayout("1A", "Model", "17", "0");
        WriteLayout("1E", "Layout1", "1B", "1");

        PairTo(body, 0, "ENDSEC"); PairTo(body, 0, "EOF");

        // HEADER (assembled after body so $HANDSEED reflects the exact next handle)
        PairTo(sb, 0, "SECTION"); PairTo(sb, 2, "HEADER");
        PairTo(sb, 9, "$ACADVER"); PairTo(sb, 1, "AC1015");
        PairTo(sb, 9, "$DWGCODEPAGE"); PairTo(sb, 3, "ANSI_1251");
        PairTo(sb, 9, "$INSUNITS"); PairTo(sb, 70, "4");
        PairTo(sb, 9, "$MEASUREMENT"); PairTo(sb, 70, "1");
        PairTo(sb, 9, "$CLAYER"); PairTo(sb, 8, "0");
        PairTo(sb, 9, "$CELTYPE"); PairTo(sb, 6, "ByLayer");
        PairTo(sb, 9, "$CECOLOR"); PairTo(sb, 62, "256");
        PairTo(sb, 9, "$EXTMIN"); PointTo(sb, 0, 0);
        PairTo(sb, 9, "$EXTMAX"); PointTo(sb, result.Options.SheetWidthMm, result.Options.SheetHeightMm);
        PairTo(sb, 9, "$LIMMIN"); NumTo(sb, 10, 0); NumTo(sb, 20, 0);
        PairTo(sb, 9, "$LIMMAX"); NumTo(sb, 10, result.Options.SheetWidthMm); NumTo(sb, 20, result.Options.SheetHeightMm);
        PairTo(sb, 9, "$HANDSEED"); PairTo(sb, 5, NextHandle());
        PairTo(sb, 0, "ENDSEC");
        sb.Append(body);

        bool created = false;
        try
        {
            using (var fs = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                using var w = new StreamWriter(fs, new UTF8Encoding(false));
                w.Write(sb.ToString());
            }
            var verify = DxfParser.Read(target);
            var expectedEngrave = drawing.Elements.Where(e => e.Layer == "ENGRAVE").ToArray();
            var actualEngrave = verify.Elements.Where(e => e.Layer == "ENGRAVE").ToArray();
            if (verify.Warnings.Count > 0 || actualEngrave.Length != expectedEngrave.Length ||
                Math.Abs(actualEngrave.Sum(Length) - expectedEngrave.Sum(Length)) > Math.Max(0.0001, expectedEngrave.Sum(Length) * 1e-9))
                throw new InvalidDataException("Проверка контура гравировки после экспорта не пройдена.");

            var expectedCut = drawing.Elements.Where(e => e.Layer == "CUT").ToArray();
            var actualCut = verify.Elements.Where(e => e.Layer == "CUT").ToArray();
            if (actualCut.Length != expectedCut.Length ||
                Math.Abs(actualCut.Sum(Length) - expectedCut.Sum(Length)) > Math.Max(0.0001, expectedCut.Sum(Length) * 1e-9))
                throw new InvalidDataException("Проверка длины реза после экспорта не пройдена.");

            if (report != null && openGraphicLines.Count == 0 && !hasSoftContours)
            {
                var check = DxfContourValidator.Validate(OnlyCut(verify), allowInteriorOpenCuts: hasInteriorOpenCuts);
                if (!check.CanExport || check.CuttingPrimitives != report.CuttingPrimitives ||
                    check.ClosedContours != report.ClosedContours ||
                    check.OpenInteriorContours != report.OpenInteriorContours ||
                    Math.Abs(check.CuttingLength - report.CuttingLength) > Math.Max(0.0001, report.CuttingLength * 1e-9))
                    throw new InvalidDataException("Контроль DXF после записи не пройден.");
            }
        }
        catch { if (created) try { File.Delete(target); } catch { } throw; }
    }

    private static DxfDrawing OnlyCut(DxfDrawing drawing)
    {
        var result = new DxfDrawing(); result.Warnings.AddRange(drawing.Warnings);
        result.Elements.AddRange(drawing.Elements.Where(e => e.Layer == "CUT")); return result;
    }

    private static double Length(DxfElement e) => e.Kind switch
    {
        ElementKind.Line => Math.Sqrt((e.X2 - e.X) * (e.X2 - e.X) + (e.Y2 - e.Y) * (e.Y2 - e.Y)),
        ElementKind.Circle => 2 * Math.PI * e.Radius,
        ElementKind.Arc => e.Radius * Math.Abs(e.SweepDegrees) * Math.PI / 180,
        _ => 0
    };

    private static double Norm(double d) => (d % 360 + 360) % 360;
}

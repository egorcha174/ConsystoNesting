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
        void Pair(int code, string val) => sb.Append(code).Append("\r\n").Append(val).Append("\r\n");
        void Num(int code, double val) => Pair(code, val.ToString("R", CultureInfo.InvariantCulture));
        void Point(double x, double y, bool end = false) { Num(end ? 11 : 10, x); Num(end ? 21 : 20, y); Num(end ? 31 : 30, 0); }

        Pair(0, "SECTION"); Pair(2, "HEADER"); Pair(9, "$ACADVER"); Pair(1, "AC1018");
        Pair(9, "$INSUNITS"); Pair(70, "4"); Pair(9, "$MEASUREMENT"); Pair(70, "1");
        Pair(0, "ENDSEC"); Pair(0, "SECTION"); Pair(2, "TABLES"); Pair(0, "TABLE"); Pair(2, "LAYER"); Pair(70, "2");
        Pair(0, "LAYER"); Pair(2, "CUT"); Pair(70, "0"); Pair(62, "7"); Pair(6, "CONTINUOUS");
        Pair(0, "LAYER"); Pair(2, "ENGRAVE"); Pair(70, "0"); Pair(62, "1"); Pair(6, "CONTINUOUS");
        Pair(0, "ENDTAB"); Pair(0, "ENDSEC");
        Pair(0, "SECTION"); Pair(2, "ENTITIES");
        foreach (var e in drawing.Elements)
        {
            switch (e.Kind)
            {
                case ElementKind.Line:
                    Pair(0, "LINE"); Pair(8, e.Layer); if (e.Layer == "ENGRAVE") Pair(62, "1"); Point(e.X, e.Y); Point(e.X2, e.Y2, true); break;
                case ElementKind.Circle:
                    Pair(0, "CIRCLE"); Pair(8, e.Layer); if (e.Layer == "ENGRAVE") Pair(62, "1"); Point(e.X, e.Y); Num(40, e.Radius); break;
                case ElementKind.Arc:
                    Pair(0, "ARC"); Pair(8, e.Layer); if (e.Layer == "ENGRAVE") Pair(62, "1"); Point(e.X, e.Y); Num(40, e.Radius);
                    var a = e.SweepDegrees >= 0 ? e.StartDegrees : e.StartDegrees + e.SweepDegrees;
                    var b = e.SweepDegrees >= 0 ? e.StartDegrees + e.SweepDegrees : e.StartDegrees;
                    Num(50, Norm(a)); Num(51, Norm(b)); break;
                default: throw new InvalidDataException("Неподдерживаемый примитив.");
            }
        }
        Pair(0, "ENDSEC"); Pair(0, "EOF");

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

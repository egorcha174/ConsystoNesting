using System.Globalization;
using System.Text;
using System.Xml;
using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

/// <summary>
/// Options controlling RayTools .nsp export (CAM technology, material/thickness metadata).
/// </summary>
public sealed record NspExportOptions(
    LaserCamOptions? Cam = null,
    bool IncludeCamTechnology = true);

/// <summary>
/// Exports a validated nesting sheet to RayTools .nsp XML format
/// (GroupNode -> shapes -> PolylineNode with bulge arcs, O/I outer/inner classification,
/// CUT/ENGRAVE tool layers, optional kerf/lead parameters, part numbering, and remnant cuts).
/// </summary>
public static class NspSheetWriter
{
    public static void Export(
        NestingResult result,
        int sheetIndex,
        string targetPath,
        PartNumberingOptions? numbering = null,
        IReadOnlyList<PartDefinition>? sourceParts = null,
        NspExportOptions? nspOptions = null,
        RemnantCutOptions? remnantCut = null)
    {
        var sheet = result.Sheets.Single(s => s.Index == sheetIndex);
        if (sheet.Placements.Count == 0 && sheet.Graphics.Count == 0)
            throw new InvalidOperationException("Пустой лист.");
        if (!LayoutSafety.Validate(result, sheetIndex, out string reason))
            throw new InvalidDataException("Небезопасная раскладка: " + reason);

        var exportOpts = nspOptions ?? new NspExportOptions();
        var camOpts = exportOpts.IncludeCamTechnology
            ? (exportOpts.Cam ?? LaserCamOptions.Default)
            : new LaserCamOptions { EnableKerf = false, EnableLead = false, EnableMicrojoints = false, ExportBlocks = false };

        var labelCache = numbering?.Enabled == true
            ? PartNumberEngraver.BuildLayoutLabelCache(result, numbering, sourceParts)
            : null;

        var contours = new List<PreparedCamContour>();
        var blocks = LaserCamEngine.PrepareSheetBlocks(sheet, camOpts, labelCache);
        foreach (var block in blocks)
            contours.AddRange(block.Contours);

        double prevX = blocks.Count > 0 ? blocks[^1].ExitX : 0;
        double prevY = blocks.Count > 0 ? blocks[^1].ExitY : 0;
        double sheetMaxDim = Math.Max(result.OptionsFor(sheet).SheetWidthMm, result.OptionsFor(sheet).SheetHeightMm);
        var sheetOpts = result.OptionsFor(sheet);

        if (sheet.Graphics.Count > 0)
        {
            var gEls = new List<DxfElement>();
            foreach (var g in sheet.Graphics)
                gEls.AddRange(SheetGraphicGeometry.ToDxfElements(g));
            if (gEls.Count > 0)
                contours.AddRange(LaserCamEngine.PrepareElementSetContours(
                    gEls, camOpts, null, sheetMaxDim, ref prevX, ref prevY));
        }

        if (remnantCut?.Enabled == true)
        {
            var remnants = ProductionAnalysis.FindRectangularRemnants(
                sheet, sheetOpts, remnantCut.KerfAllowanceMm, remnantCut.MinimumRemnantDimensionMm);
            var remEls = ProductionAnalysis.BuildRemnantCutElements(remnants, remnantCut.TextHeightMm);
            if (remEls.Count > 0)
                contours.AddRange(LaserCamEngine.PrepareElementSetContours(
                    remEls, camOpts, null, sheetMaxDim, ref prevX, ref prevY));
        }

        if (contours.Count == 0)
            throw new InvalidOperationException("На листе нет контуров для экспорта в .nsp.");

        double thicknessMm = ResolveSheetThickness(sheet);
        string material = ResolveSheetMaterial(sheet);

        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            Indent = true,
            IndentChars = "  ",
            NewLineChars = "\r\n",
            NewLineHandling = NewLineHandling.Replace
        };

        bool created = false;
        try
        {
            using (var fs = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                using var xw = XmlWriter.Create(fs, settings);
                WriteNspDocument(xw, sheetOpts.SheetWidthMm, sheetOpts.SheetHeightMm, thicknessMm, material, contours);
                xw.Flush();
            }

            // Self-verify written XML is well-formed and contains all exported PolylineNodes
            var doc = new XmlDocument();
            doc.Load(targetPath);
            var nodes = doc.SelectNodes("//GroupNode/shapes/PolylineNode");
            if (nodes == null || nodes.Count != contours.Count)
                throw new InvalidDataException("Контроль .nsp после записи не пройден.");
        }
        catch
        {
            if (created) try { File.Delete(targetPath); } catch { }
            throw;
        }
    }

    private static void WriteNspDocument(
        XmlWriter xw,
        double sheetWidthMm,
        double sheetHeightMm,
        double thicknessMm,
        string material,
        IReadOnlyList<PreparedCamContour> contours)
    {
        double viewX = sheetWidthMm * 0.5;
        double viewY = sheetHeightMm * 0.5;
        double viewScale = Math.Clamp(600.0 / Math.Max(1.0, Math.Max(sheetWidthMm, sheetHeightMm)), 0.05, 2.0);

        xw.WriteStartDocument(standalone: true);
        xw.WriteStartElement("root");
        xw.WriteAttributeString("project", "0");
        xw.WriteAttributeString("V2", "1.0.0.46232");
        xw.WriteAttributeString("unit", "4");
        xw.WriteAttributeString("ShowModel", "1");
        xw.WriteAttributeString("ShowItemGuid", "00000000-0000-0000-0000-000000000000");
        xw.WriteAttributeString("ViewX", F(viewX));
        xw.WriteAttributeString("ViewY", F(viewY));
        xw.WriteAttributeString("ViewScale", F(viewScale));
        xw.WriteAttributeString("GAinfo", "2DCut");
        xw.WriteAttributeString("NormalThickness", F(thicknessMm));
        xw.WriteAttributeString("NormalMaterial", material);

        xw.WriteStartElement("StopPos");
        xw.WriteAttributeString("StopPosType", "1");
        xw.WriteAttributeString("x", "0");
        xw.WriteAttributeString("y", "0");
        xw.WriteAttributeString("StopPosExcludeUnprocess", "false");
        xw.WriteAttributeString("StopPosExcludeShapeTool", "false");
        xw.WriteAttributeString("StopPosExcludeBoard", "false");
        xw.WriteEndElement();

        WriteDefaultNestParam(xw);

        xw.WriteStartElement("GroupNode");
        xw.WriteStartElement("CommonProperty");
        xw.WriteAttributeString("selected", "false");
        xw.WriteAttributeString("layer", "O");
        xw.WriteAttributeString("tlayer", "1");
        xw.WriteAttributeString("tlayerb", "");
        xw.WriteAttributeString("note", "1");
        xw.WriteAttributeString("cut", "0");
        xw.WriteAttributeString("PartClr", "-1");
        xw.WriteAttributeString("partName", "");
        xw.WriteAttributeString("partNsetInfo", "-1");
        xw.WriteAttributeString("partGuid", "00000000-0000-0000-0000-000000000000");
        xw.WriteAttributeString("partEdgeGuids", "");
        xw.WriteEndElement();

        xw.WriteStartElement("shapes");
        foreach (var c in contours)
            WritePolylineNode(xw, c);
        xw.WriteEndElement(); // shapes

        xw.WriteEndElement(); // GroupNode
        xw.WriteEndElement(); // root
        xw.WriteEndDocument();
    }

    private static void WritePolylineNode(XmlWriter xw, PreparedCamContour c)
    {
        bool isEngrave = string.Equals(c.Layer, "ENGRAVE", StringComparison.OrdinalIgnoreCase);
        string ioLayer = isEngrave ? "I" : (c.IsOuter ? "O" : "I");
        string tlayer = isEngrave ? "8" : "1";
        string tlayerb = isEngrave ? "ENGRAVE" : "CUT";

        double offsetDis = 0.0;
        if (!isEngrave && c.EnableKerf && c.KerfOffsetMm > 0)
            offsetDis = c.IsOuter ? c.KerfOffsetMm : -c.KerfOffsetMm;

        xw.WriteStartElement("PolylineNode");

        xw.WriteStartElement("CommonProperty");
        xw.WriteAttributeString("selected", "false");
        xw.WriteAttributeString("layer", ioLayer);
        xw.WriteAttributeString("tlayer", tlayer);
        xw.WriteAttributeString("tlayerb", tlayerb);
        xw.WriteAttributeString("note", "1");
        xw.WriteAttributeString("cut", "0");
        xw.WriteAttributeString("offsetDis", F(offsetDis));
        xw.WriteAttributeString("offsetType", "0");
        xw.WriteAttributeString("offsetAngleType", isEngrave ? "0" : "1");
        xw.WriteAttributeString("overburnLength", F(c.Lead?.OvercutMm ?? 0.0));
        xw.WriteAttributeString("autoleadin", c.Lead == null || c.Lead.Style == CamLeadStyle.None ? "true" : "false");
        xw.WriteAttributeString("IsEdgeStart", "false");
        xw.WriteEndElement();

        WriteLeadElement(xw, "leadIn", c.Lead, isLeadOut: false, isEngrave: isEngrave);
        WriteLeadElement(xw, "leadOut", c.Lead, isLeadOut: true, isEngrave: isEngrave);

        xw.WriteStartElement("weiLianPoints");
        xw.WriteEndElement();
        xw.WriteStartElement("protectedPoints");
        xw.WriteEndElement();

        xw.WriteStartElement("pListAndBulges");
        if (c.IsCircle)
        {
            double xRight = c.CircleX + c.CircleRadius;
            double xLeft = c.CircleX - c.CircleRadius;
            WriteEndNode(xw, xRight, c.CircleY, 1.0);
            WriteEndNode(xw, xLeft, c.CircleY, 1.0);
            WriteEndNode(xw, xRight, c.CircleY, 0.0);
        }
        else if (c.PolyPoints.Count > 0)
        {
            foreach (var pt in c.PolyPoints)
                WriteEndNode(xw, pt.X, pt.Y, pt.Bulge);

            if (c.IsClosed)
            {
                var first = c.PolyPoints[0];
                var last = c.PolyPoints[^1];
                if (Math.Abs(first.X - last.X) > 1e-6 || Math.Abs(first.Y - last.Y) > 1e-6)
                    WriteEndNode(xw, first.X, first.Y, 0.0);
            }
        }
        xw.WriteEndElement(); // pListAndBulges

        xw.WriteStartElement("originShape");
        xw.WriteEndElement();
        xw.WriteStartElement("offsetme");
        xw.WriteEndElement();

        xw.WriteEndElement(); // PolylineNode
    }

    private static void WriteLeadElement(XmlWriter xw, string tagName, ContourLeadSpec? lead, bool isLeadOut, bool isEngrave)
    {
        xw.WriteStartElement(tagName);
        if (isEngrave || lead == null || lead.Style == CamLeadStyle.None)
        {
            xw.WriteAttributeString("Type", "0");
            xw.WriteAttributeString("Angle", F(Math.PI * 0.5));
            xw.WriteAttributeString("Length", "0");
            xw.WriteAttributeString("R", "0.1");
            xw.WriteAttributeString("LO", "false");
        }
        else
        {
            double len = isLeadOut ? lead.LeadOutLengthMm : lead.LengthMm;
            double ang = isLeadOut ? lead.LeadOutAngleRad : lead.AngleRad;
            string leadType = len <= 1e-6 ? "0" : lead.Style switch
            {
                CamLeadStyle.Line => "1",
                CamLeadStyle.Arc => "2",
                CamLeadStyle.LineAndArc => "3",
                _ => "0"
            };
            xw.WriteAttributeString("Type", leadType);
            xw.WriteAttributeString("Angle", F(ang));
            xw.WriteAttributeString("Length", F(Math.Max(0.0, len)));
            xw.WriteAttributeString("R", F(Math.Max(0.1, lead.ArcRadiusMm)));
            xw.WriteAttributeString("LO", "false");
        }
        xw.WriteEndElement();
    }

    private static void WriteEndNode(XmlWriter xw, double x, double y, double bulge)
    {
        xw.WriteStartElement("endNode");
        xw.WriteAttributeString("x", F(x));
        xw.WriteAttributeString("y", F(y));
        xw.WriteAttributeString("bul", Math.Abs(bulge) < 1e-12 ? "0" : F(bulge));
        xw.WriteEndElement();
    }

    private static void WriteDefaultNestParam(XmlWriter xw)
    {
        xw.WriteStartElement("NestParam");
        xw.WriteAttributeString("nestAngle", "4");
        xw.WriteAttributeString("autoCommonEdge", "false");
        xw.WriteAttributeString("realNest", "true");
        xw.WriteAttributeString("disCountInLeads", "false");
        xw.WriteAttributeString("RealShape", "true");
        xw.WriteAttributeString("mirrorType", "false");
        xw.WriteAttributeString("startCornerType", "0");
        xw.WriteAttributeString("nestDir", "1");
        xw.WriteAttributeString("BestNestDir", "false");
        xw.WriteAttributeString("holeNes", "false");
        xw.WriteAttributeString("preferHoleNest", "false");
        xw.WriteAttributeString("resolution", "10");
        xw.WriteAttributeString("inRotateAngle", "false");
        xw.WriteAttributeString("AutoComb", "false");
        xw.WriteAttributeString("NestCombEdge", "false");
        xw.WriteAttributeString("NestCombEdgeProximity", "0.1");
        xw.WriteAttributeString("NestCombType", "0");
        xw.WriteAttributeString("realNestEngine2", "true");
        xw.WriteAttributeString("showlNestEngine2", "false");
        xw.WriteAttributeString("nestAllCloseShapes", "false");
        xw.WriteAttributeString("nestAllGrid", "false");
        xw.WriteAttributeString("nestNextGen", "false");
        xw.WriteAttributeString("bClearAlreadyNest", "false");
        xw.WriteAttributeString("FlatEndParam", "0");
        xw.WriteAttributeString("NestEngineType", "1");
        xw.WriteAttributeString("NestCombEdgeYT", "false");
        xw.WriteAttributeString("NestAllCombEdgeYT", "false");
        xw.WriteAttributeString("NestMaxCombEdgeNumYT", "3");
        xw.WriteAttributeString("NestCombEdgeSamePartYT", "true");
        xw.WriteAttributeString("NestEnableTimeYT", "true");
        xw.WriteAttributeString("NestTimeYT", "5");
        xw.WriteAttributeString("nestDis", "1");
        xw.WriteAttributeString("nestDisBoard", "1");
        xw.WriteAttributeString("EnableMinComnEdgeLen", "false");
        xw.WriteAttributeString("MinComnEdgeLen", "10");
        xw.WriteEndElement();
    }

    private static double ResolveSheetThickness(NestingSheet sheet)
    {
        if (sheet.ThicknessMm > 0) return sheet.ThicknessMm;
        var pt = sheet.Placements.FirstOrDefault(p => p.Part.ThicknessMm > 0)?.Part.ThicknessMm ?? 0;
        return pt > 0 ? pt : 1.0;
    }

    private static string ResolveSheetMaterial(NestingSheet sheet)
    {
        var raw = !string.IsNullOrWhiteSpace(sheet.Material)
            ? sheet.Material
            : sheet.Placements.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Part.Material) && p.Part.Material != "Не указан")?.Part.Material;
        return string.IsNullOrWhiteSpace(raw) ? "SS" : raw.Trim();
    }

    private static string F(double v) => v.ToString("R", CultureInfo.InvariantCulture);
}

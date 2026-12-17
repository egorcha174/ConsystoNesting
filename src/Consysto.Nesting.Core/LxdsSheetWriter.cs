using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

/// <summary>
/// Options controlling CypCut .lxds project export (engraving channel port, sheet orientation, and CAM technology).
/// </summary>
public sealed record LxdsExportOptions(
    int EngraveChannelPort = 2,
    bool RotateLandscapeToPortrait = true,
    LaserCamOptions? Cam = null);

/// <summary>
/// Exports a validated nesting layout to CypCut/BoChu .lxds project archive
/// (ZIP container with XML metadata and BCMP binary Geometry2D/Shapes2D streams,
/// including Blocks/Inserts for combined parts, LeadParam lead-ins/outs, Curve kerf, and MicroConnects).
/// </summary>
public static class LxdsSheetWriter
{
    private const int HeaderSize = 4096;

    public static void Export(
        NestingResult layout,
        string targetPath,
        PartNumberingOptions? numbering = null,
        IReadOnlyList<PartDefinition>? sourceParts = null,
        LxdsExportOptions? lxdsOptions = null,
        RemnantCutOptions? remnantCut = null)
    {
        if (layout.Sheets.Count == 0)
            throw new InvalidOperationException("Нет листов для экспорта.");
        if (!LayoutSafety.ValidateAll(layout, out var reason))
            throw new InvalidOperationException("Нельзя экспортировать небезопасную раскладку: " + reason);

        var exportOpts = lxdsOptions ?? new LxdsExportOptions();
        int engraveChannel = Math.Clamp(exportOpts.EngraveChannelPort, 1, 15);
        var camOpts = exportOpts.Cam;
        bool hasAnyPlacementOverrides = layout.Sheets.Any(s => s.Placements.Any(p => p.GroupId != null || p.Cam != null));
        // Every part is exported as a single CypCut object (Block + Insert) with all its inner and outer contours,
        // exactly like CypCut stores parts; ExportBlocks=false keeps the legacy flat contour list.
        camOpts ??= LaserCamOptions.Default;
        bool useCamPipeline = camOpts.ExportBlocks || camOpts.EnableKerf || camOpts.EnableLead || camOpts.EnableMicrojoints || hasAnyPlacementOverrides;

        var labelCache = numbering?.Enabled == true
            ? PartNumberEngraver.BuildLayoutLabelCache(layout, numbering, sourceParts)
            : null;

        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(targetPath)) File.Delete(targetPath);

        using var shapesMem = new MemoryStream();
        using var geomMem = new MemoryStream();
        shapesMem.Write(new byte[HeaderSize]);
        geomMem.Write(new byte[HeaderSize]);

        var shapesXml = new StringBuilder();
        shapesXml.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        shapesXml.AppendLine("<Shapes2D>");

        var blocksXml = new StringBuilder();
        blocksXml.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        bool anyBlocksEmitted = false;
        var blockEntries = new StringBuilder();

        int handleSeed = 1001;
        int NextHandle() => handleSeed++;

        // Plate definition (rotate +90 deg CCW when exporting landscape sheet to portrait CypCut bed)
        int plateHandle = NextHandle();
        int platePolyHandle = NextHandle();
        var basePlateOpts = layout.OptionsFor(0);
        double baseSrcW = basePlateOpts.SheetWidthMm;
        double baseSrcH = basePlateOpts.SheetHeightMm;
        bool baseRotate90 = exportOpts.RotateLandscapeToPortrait && baseSrcW > baseSrcH;
        double sw = baseRotate90 ? baseSrcH : baseSrcW;
        double sh = baseRotate90 ? baseSrcW : baseSrcH;

        var platePts = new List<(double X, double Y, double Bulge)>
        {
            (0, 0, 0), (sw, 0, 0), (sw, sh, 0), (0, sh, 0)
        };

        var resultIds = new List<string>();
        var resultEntries = new List<(int Index, string Id, int PartCount, double Util, double Sw, double Sh, string Xml)>();
        int usedNamesCounter = 1;

        for (int sIdx = 0; sIdx < layout.Sheets.Count; sIdx++)
        {
            var sheet = layout.Sheets[sIdx];
            var sheetOpts = layout.OptionsFor(sheet);
            double srcW = sheetOpts.SheetWidthMm;
            double srcH = sheetOpts.SheetHeightMm;
            bool rotate90 = exportOpts.RotateLandscapeToPortrait && srcW > srcH;
            double curSw = rotate90 ? srcH : srcW;
            double curSh = rotate90 ? srcW : srcH;
            (double X, double Y) MapPoint(double x, double y) => rotate90 ? (srcH - y, x) : (x, y);
            var curPlatePts = new List<(double X, double Y, double Bulge)>
            {
                (0, 0, 0), (curSw, 0, 0), (curSw, curSh, 0), (0, curSh, 0)
            };

            string resId = "{" + Guid.NewGuid().ToString().ToUpperInvariant() + "}";
            resultIds.Add(resId);
            int resHandle = NextHandle();

            // Sheet border LwPolyline (for NestResult at origin 0,0)
            int borderHandle = NextHandle();
            WriteLwPolyline(shapesMem, geomMem, shapesXml, borderHandle, null, 0, true, curPlatePts,
                isOuter: true, kerfOn: false, kerfOffset: 0, lead: null, microjoints: null);

            var resXml = new StringBuilder();
            resXml.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
            double util = curSw * curSh > 0
                ? sheet.Placements.Sum(p =>
                {
                    try { return NestingPolygonGeometry.Build(p.Part, p.RotationDegrees, p.Mirrored).MaterialAreaMm2; }
                    catch { return 0; }
                }) / (curSw * curSh) * 100.0
                : 0;

            resXml.AppendLine(FormattableString.Invariant(
                $"<NestResult Handle=\"{resHandle}\" Name=\"Sheet {sIdx + 1}\" ID=\"{resId}\" PlateAmount=\"1\" Utilization=\"{util:0.######}\" MaterialName=\"Sheet\">"));
            resXml.AppendLine("\t<ExtMin/>");
            resXml.AppendLine(FormattableString.Invariant($"\t<ExtMax X=\"{curSw:0.###}\" Y=\"{curSh:0.###}\"/>"));
            resXml.AppendLine("\t<HomeRef RefType=\"515\"/>");
            resXml.AppendLine("\t<Shapes>");
            resXml.AppendLine($"\t\t<Shape Class=\"LwPolyline\" Handle=\"{borderHandle}\" NestPlate=\"{plateHandle}\"/>");

            int EmitPreparedContour(PreparedCamContour c)
            {
                bool isEngrave = c.Layer == "ENGRAVE";
                string layerName = isEngrave ? "ENGRAVE" : "0";
                int channel = isEngrave ? engraveChannel : 1;

                if (c.IsCircle)
                {
                    if (!double.IsFinite(c.CircleX) || !double.IsFinite(c.CircleY) ||
                        !double.IsFinite(c.CircleRadius) || c.CircleRadius <= 1e-5)
                        return -1;
                    int h = NextHandle();
                    var (cx, cy) = MapPoint(c.CircleX, c.CircleY);
                    var mappedLead = c.Lead == null ? null : MapCircleLead(c.Lead, rotate90);
                    var mappedMjs = c.Microjoints.Count == 0 ? null : c.Microjoints.Select(m => MapCircleMj(m, rotate90)).ToList();
                    WriteCircle(shapesMem, geomMem, shapesXml, h, layerName, channel, cx, cy, c.CircleRadius,
                        c.IsOuter, c.EnableKerf, c.KerfOffsetMm, mappedLead, mappedMjs);
                    return h;
                }
                else
                {
                    if (c.PolyPoints.Count < 2) return -1;
                    // Rotate90 (+90 deg CCW) preserves orientation and bulge sign!
                    var mappedPts = new List<(double X, double Y, double Bulge)>(c.PolyPoints.Count);
                    foreach (var pt in c.PolyPoints)
                    {
                        var (mx, my) = MapPoint(pt.X, pt.Y);
                        if (!double.IsFinite(mx) || !double.IsFinite(my) || !double.IsFinite(pt.Bulge))
                            return -1;
                        mappedPts.Add((mx, my, pt.Bulge));
                    }
                    int h = NextHandle();
                    if (!WriteLwPolyline(shapesMem, geomMem, shapesXml, h, layerName, channel, c.IsClosed, mappedPts,
                        c.IsOuter, c.EnableKerf, c.KerfOffsetMm, c.Lead, c.Microjoints, c.Coedge))
                        return -1;
                    return h;
                }
            }

            void EmitRawElements(IEnumerable<DxfElement> elems)
            {
                var list = elems.Where(e => e.Layer is "CUT" or "ENGRAVE").ToList();
                foreach (var circle in list.Where(e => e.Kind == ElementKind.Circle))
                {
                    if (!double.IsFinite(circle.X) || !double.IsFinite(circle.Y) ||
                        !double.IsFinite(circle.Radius) || circle.Radius <= 1e-5)
                        continue;
                    int ch = NextHandle();
                    bool isEngrave = circle.Layer == "ENGRAVE";
                    string layerName = isEngrave ? "ENGRAVE" : "0";
                    int channel = isEngrave ? engraveChannel : 1;
                    var (cx, cy) = MapPoint(circle.X, circle.Y);
                    WriteCircle(shapesMem, geomMem, shapesXml, ch, layerName, channel, cx, cy, circle.Radius,
                        isOuter: true, kerfOn: false, kerfOffset: 0, lead: null, microjoints: null);
                    resXml.AppendLine($"\t\t<Shape Class=\"Circle\" Handle=\"{ch}\"/>");
                }

                var openOrClosed = list.Where(e => e.Kind is ElementKind.Line or ElementKind.Arc).ToList();
                var chains = LaserCamEngine.BuildChains(openOrClosed);
                foreach (var chain in chains)
                {
                    if (chain.Points.Count < 2) continue;
                    var mapped = new List<(double X, double Y, double Bulge)>(chain.Points.Count);
                    bool finite = true;
                    foreach (var pt in chain.Points)
                    {
                        var (mx, my) = MapPoint(pt.X, pt.Y);
                        if (!double.IsFinite(mx) || !double.IsFinite(my) || !double.IsFinite(pt.Bulge))
                        {
                            finite = false;
                            break;
                        }
                        mapped.Add((mx, my, pt.Bulge));
                    }
                    if (!finite || mapped.Count < 2) continue;
                    int ph = NextHandle();
                    bool isEngrave = chain.Layer == "ENGRAVE";
                    string layerName = isEngrave ? "ENGRAVE" : "0";
                    int channel = isEngrave ? engraveChannel : 1;
                    if (WriteLwPolyline(shapesMem, geomMem, shapesXml, ph, layerName, channel, chain.Closed, mapped,
                        isOuter: true, kerfOn: false, kerfOffset: 0, lead: null, microjoints: null))
                        resXml.AppendLine($"\t\t<Shape Class=\"LwPolyline\" Handle=\"{ph}\"/>");
                }
            }

            if (useCamPipeline)
            {
                var blocks = LaserCamEngine.PrepareSheetBlocks(sheet, camOpts, labelCache);
                foreach (var blk in blocks)
                {
                    bool emitAsBlock = blk.GroupId.HasValue || camOpts.ExportBlocks;
                    if (emitAsBlock)
                    {
                        int outlineId = -1;
                        var childShapesXml = new StringBuilder();

                        foreach (var c in blk.Contours)
                        {
                            int ch = EmitPreparedContour(c);
                            if (ch < 0) continue;
                            string clsName = c.IsCircle ? "Circle" : "LwPolyline";
                            childShapesXml.AppendLine($"\t\t\t<Shape Class=\"{clsName}\" Handle=\"{ch}\"/>");
                            if (c.Layer == "CUT" && c.IsOuter && (c.IsClosed || c.Coedge == CoedgeRole.Primary) && outlineId < 0) outlineId = ch;
                        }

                        if (childShapesXml.Length == 0) continue;
                        anyBlocksEmitted = true;
                        int blockHandle = NextHandle();
                        int blockShapesHandle = NextHandle();
                        string uniqueBlockName = $"{blk.Name}_{usedNamesCounter++}";

                        string outlineAttr = outlineId > 0 ? $" OutlineID=\"{outlineId}\"" : "";
                        blockEntries.AppendLine($"\t<Block Handle=\"{blockHandle}\" Name=\"{EscapeXml(uniqueBlockName)}\"{outlineAttr}>");
                        blockEntries.AppendLine("\t\t<BasePoint/>");
                        blockEntries.AppendLine($"\t\t<Shapes Handle=\"{blockShapesHandle}\">");
                        blockEntries.Append(childShapesXml);
                        blockEntries.AppendLine("\t\t</Shapes>");
                        blockEntries.AppendLine("\t</Block>");

                        int insHandle = NextHandle();
                        resXml.AppendLine($"\t\t<Shape Class=\"Insert\" Handle=\"{insHandle}\" ChannelPort=\"1\">");
                        resXml.AppendLine("\t\t\t<InsertPoint X=\"0\" Y=\"0\"/>");
                        resXml.AppendLine($"\t\t\t<BlockName>{EscapeXml(uniqueBlockName)}</BlockName>");
                        resXml.AppendLine("\t\t\t<XScale>1</XScale>");
                        resXml.AppendLine("\t\t\t<YScale>1</YScale>");
                        resXml.AppendLine("\t\t</Shape>");
                    }
                    else
                    {
                        foreach (var c in blk.Contours)
                        {
                            int ch = EmitPreparedContour(c);
                            if (ch < 0) continue;
                            string clsName = c.IsCircle ? "Circle" : "LwPolyline";
                            resXml.AppendLine($"\t\t<Shape Class=\"{clsName}\" Handle=\"{ch}\"/>");
                        }
                    }
                }
            }
            else
            {
                foreach (var placement in sheet.Placements)
                {
                    var elements = PlacementGeometry.OnSheet(placement)
                        .Where(e => e.Layer is "CUT" or "ENGRAVE")
                        .ToList();
                    if (labelCache != null)
                    {
                        long a100 = (long)Math.Round(PlacementGeometry.Normalize(placement.RotationDegrees) * 100);
                        if (labelCache.TryGetValue((placement.Part, a100, placement.Mirrored), out var lbl))
                            elements.AddRange(PartNumberEngraver.OnSheetElements(placement, lbl));
                    }
                    EmitRawElements(elements);
                }
            }

            if (sheet.Graphics.Count > 0)
                EmitRawElements(sheet.Graphics.SelectMany(SheetGraphicGeometry.ToDxfElements));

            if (remnantCut?.Enabled == true)
            {
                var remnants = ProductionAnalysis.FindRectangularRemnants(
                    sheet, layout.OptionsFor(sheet), remnantCut.KerfAllowanceMm, remnantCut.MinimumRemnantDimensionMm);
                var remEls = ProductionAnalysis.BuildRemnantCutElements(remnants, remnantCut.TextHeightMm);
                if (remEls.Count > 0) EmitRawElements(remEls);
            }

            resXml.AppendLine("\t</Shapes>");
            resXml.AppendLine("</NestResult>");
            resultEntries.Add((sIdx + 1, resId, sheet.Placements.Count, util, curSw, curSh, resXml.ToString()));
        }

        // CypCut always writes NestPlate's polyline into Shapes2D/Geometry2D too
        WriteLwPolyline(shapesMem, geomMem, shapesXml, platePolyHandle, null, 0, true, platePts,
            isOuter: true, kerfOn: false, kerfOffset: 0, lead: null, microjoints: null);
        int vportHandle = NextHandle();

        // Finalize BCMP headers and compute MD5
        byte[] shapesBytes = FinalizeBcmp(shapesMem);
        byte[] geomBytes = FinalizeBcmp(geomMem);
        string shapesMd5 = ComputeMd5Hex(shapesBytes);
        string geomMd5 = ComputeMd5Hex(geomBytes);

        shapesXml.AppendLine($"\t<MD5>{shapesMd5}</MD5>");
        shapesXml.AppendLine("</Shapes2D>");

        if (anyBlocksEmitted)
        {
            blocksXml.AppendLine("<Blocks>");
            blocksXml.Append(blockEntries);
            blocksXml.AppendLine("</Blocks>");
        }
        else
        {
            blocksXml.AppendLine("<Blocks Handle=\"4\"/>");
        }

        string docId = "{" + Guid.NewGuid().ToString().ToUpperInvariant() + "}";
        string activeModelId = resultIds[0];
        string plateGuid = "{" + Guid.NewGuid().ToString().ToUpperInvariant() + "}";
        string nowIso = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        using var fs = new FileStream(targetPath, FileMode.CreateNew, FileAccess.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        WriteText(zip, "info.xml",
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<PackData>\r\n\t<DocVersion Major=\"1\"/>\r\n\t<Application AppName=\"CypCut\" AppVer=\"6.3.907.5\"/>\r\n\t<SavedBy User=\"Consysto\" UserLangID=\"1049\" Computer=\"CONSYSTO\" SysLangID=\"1049\" SaveTime=\"{nowIso}\"/>\r\n</PackData>\r\n");

        WriteText(zip, "content.xml",
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<PackData DocType=\"Model2D\">\r\n\t<Header DefaultChannel=\"1\" HandleSeed=\"{handleSeed}\" ID=\"{docId}\" Version=\"419963393\">\r\n\t\t<InsertBase/>\r\n\t</Header>\r\n\t<Technical Handle=\"2\"/>\r\n\t<Viewports Handle=\"3\"/>\r\n\t<Layers Handle=\"5\"/>\r\n\t<TextStyles Handle=\"6\"/>\r\n\t<Blocks Handle=\"4\"/>\r\n\t<Portions Handle=\"12\" ActiveModelID=\"{activeModelId}\"/>\r\n</PackData>\r\n");

        WriteDir(zip, "Layers/");
        WriteText(zip, "Layers/content.xml", "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Layers Handle=\"5\"/>\r\n");
        WriteDir(zip, "TextStyles/");
        WriteText(zip, "TextStyles/content.xml", "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<TextStyles Handle=\"6\"/>\r\n");
        if (anyBlocksEmitted)
        {
            WriteDir(zip, "Blocks/");
            WriteText(zip, "Blocks/content.xml", blocksXml.ToString());
        }
        WriteDir(zip, "Viewports/");
        WriteText(zip, "Viewports/content.xml",
            FormattableString.Invariant($"<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Viewports Handle=\"3\" Active=\"1\">\r\n\t<VPort Handle=\"{vportHandle}\" Name=\"1\">\r\n\t\t<ViewCenter/>\r\n\t\t<ZoomCoeff>1</ZoomCoeff>\r\n\t\t<ViewHeight>{sh:0.###}</ViewHeight>\r\n\t\t<AspectRatio>1</AspectRatio>\r\n\t\t<DisplayRect>\r\n\t\t\t<Right>1024</Right>\r\n\t\t\t<Bottom>768</Bottom>\r\n\t\t</DisplayRect>\r\n\t</VPort>\r\n</Viewports>\r\n"));
        WriteDir(zip, "Technical/");
        WriteText(zip, "Technical/content.xml",
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Technical Handle=\"2\">\r\n\t<Channels>\r\n\t\t<Channel ParamFlag=\"256\"/>\r\n\t\t<Channel ChannelPort=\"1\" ParamFlag=\"768\" DefPwmFreqFunc=\"true\" DefPwmRatioFunc=\"true\">\r\n\t\t\t<CamParams CutGap=\"0,2\" MicroLen=\"0,2\" DelayBeforeLaserOff=\"0\" LiftHeight=\"10\" SlowEndSpeed=\"3\" SlowEndLength=\"2\" SlowLeadSpeed=\"3\" SlowLeadLength=\"2\" FlashCutPierceH=\"5\" FlashCutPierctT=\"0\" FlashCutFollowMs=\"30\" FlashCutPierceFocus=\"0\" FlashCutLaserPwmRatio=\"1\" FlashCutLaserPwmFreq=\"5000\" FlashCutLaserCurrent=\"100\" CheckSensitiveLv=\"6\" ShakeResLv=\"1\" ShaleResMs=\"10\" ScanGap=\"0\" Version=\"19031813\" WorkSpeed=\"100\" PierceFlags=\"131072\">\r\n\t\t\t\t<LeadLineParam PwmFreq=\"5000\" PwmRatio=\".5\" CurveSpd=\"10\" LeadDecLen=\"3\" LeadCutH=\"5\" LeadDecSpd=\"10\" LeadHoleSpd=\"10\"/>\r\n\t\t\t\t<LayerCutParams ArcTolerance=\".05\" CornerTolerance=\".1\" WorkAcc=\"2000\" FirFreq=\"4\"/>\r\n\t\t\t\t<CornerParams PwmFreq=\"10\" PwmRatio=\".1\" Current=\"100\" Speed=\"5\" CornerLen=\"5\" Angle=\"100\"/>\r\n\t\t\t\t<SuperCut PierceH=\"5\" PierceFocus=\"-5\"/>\r\n\t\t\t\t<SlopeCutParams/>\r\n\t\t\t\t<Cut LaserCurrent=\"100\" PeakPower=\"1000\" LaserMode=\"0\" PwmFreq=\"1000\" PwmRatio=\"0\" BlowGasPressure=\"5\" FreqStart=\"5000\" FreqEnd=\"3700\" RatioStart=\"0\" RatioEnd=\"0\" CycleTime=\"30\"/>\r\n\t\t\t\t<SlowEndExt Freq=\"1000\" Ratio=\"1\" Height=\"1\" GasPressure=\"1\"/>\r\n\t\t\t\t<SlowLeadExt Freq=\"1000\" Ratio=\"1\"/>\r\n\t\t\t\t<Pierce1 LaserCurrent=\"100\" PeakPower=\"1000\" LaserMode=\"0\" PwmFreq=\"5000\" PwmRatio=\"0\" BlowGasPressure=\"5\" FreqStart=\"5000\" FreqEnd=\"3700\" RatioStart=\"0\" RatioEnd=\"0\" CycleTime=\"30\"/>\r\n\t\t\t\t<Pierce2 Height=\"5\" LaserCurrent=\"100\" PeakPower=\"1000\" LaserMode=\"0\" PwmFreq=\"100\" PwmRatio=\"0\" BlowGasPressure=\"5\" FreqStart=\"5000\" FreqEnd=\"3700\" RatioStart=\"0\" RatioEnd=\"0\" CycleTime=\"30\"/>\r\n\t\t\t\t<Pierce3 Height=\"15\" LaserCurrent=\"100\" PeakPower=\"1000\" LaserMode=\"0\" PwmFreq=\"5000\" PwmRatio=\"0\" BlowGasPressure=\"5\" FreqStart=\"5000\" FreqEnd=\"3700\" RatioStart=\"0\" RatioEnd=\"0\" CycleTime=\"30\"/>\r\n\t\t\t\t<Pierce4 LaserCurrent=\"100\" PeakPower=\"1000\" LaserMode=\"0\" PwmFreq=\"5000\" PwmRatio=\"0\" BlowGasPressure=\"5\" FreqStart=\"5000\" FreqEnd=\"3700\" RatioStart=\"0\" RatioEnd=\"0\" CycleTime=\"30\"/>\r\n\t\t\t\t<Pierce5 LaserCurrent=\"100\" PeakPower=\"1000\" LaserMode=\"0\" PwmFreq=\"5000\" PwmRatio=\"0\" BlowGasPressure=\"5\" FreqStart=\"5000\" FreqEnd=\"3700\" RatioStart=\"0\" RatioEnd=\"0\" CycleTime=\"30\"/>\r\n\t\t\t\t<Pierce6 LaserCurrent=\"100\" PeakPower=\"1000\" LaserMode=\"0\" PwmFreq=\"5000\" PwmRatio=\"0\" BlowGasPressure=\"5\" FreqStart=\"5000\" FreqEnd=\"3700\" RatioStart=\"0\" RatioEnd=\"0\" CycleTime=\"30\"/>\r\n\t\t\t\t<Pierce7 LaserCurrent=\"100\" PeakPower=\"1000\" LaserMode=\"0\" PwmFreq=\"5000\" PwmRatio=\"0\" BlowGasPressure=\"5\" FreqStart=\"5000\" FreqEnd=\"3700\" RatioStart=\"0\" RatioEnd=\"0\" CycleTime=\"30\"/>\r\n\t\t\t\t<Pierce8 LaserCurrent=\"100\" PeakPower=\"1000\" LaserMode=\"0\" PwmFreq=\"5000\" PwmRatio=\"0\" BlowGasPressure=\"5\" FreqStart=\"5000\" FreqEnd=\"3700\" RatioStart=\"0\" RatioEnd=\"0\" CycleTime=\"30\"/>\r\n\t\t\t\t<Pierce9 LaserCurrent=\"100\" PeakPower=\"1000\" LaserMode=\"0\" PwmFreq=\"5000\" PwmRatio=\"0\" BlowGasPressure=\"5\" FreqStart=\"5000\" FreqEnd=\"3700\" RatioStart=\"0\" RatioEnd=\"0\" CycleTime=\"30\"/>\r\n\t\t\t</CamParams>\r\n\t\t\t<PwmFreqFunc/>\r\n\t\t\t<PwmRatioFunc/>\r\n\t\t\t<MaterialParams/>\r\n\t\t</Channel>\r\n\t\t<Channel ChannelPort=\"2\"/>\r\n\t\t<Channel ChannelPort=\"3\"/>\r\n\t\t<Channel ChannelPort=\"4\"/>\r\n\t\t<Channel ChannelPort=\"5\"/>\r\n\t\t<Channel ChannelPort=\"6\"/>\r\n\t\t<Channel ChannelPort=\"7\"/>\r\n\t\t<Channel ChannelPort=\"8\"/>\r\n\t\t<Channel ChannelPort=\"9\"/>\r\n\t\t<Channel ChannelPort=\"10\"/>\r\n\t\t<Channel ChannelPort=\"11\"/>\r\n\t\t<Channel ChannelPort=\"12\"/>\r\n\t\t<Channel ChannelPort=\"13\"/>\r\n\t\t<Channel ChannelPort=\"14\"/>\r\n\t\t<Channel ChannelPort=\"15\"/>\r\n\t</Channels>\r\n</Technical>\r\n");

        WriteDir(zip, "Nest2D/");
        WriteText(zip, "Nest2D/content.xml",
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<NestInfo>\r\n\t<Parts Count=\"0\"/>\r\n\t<NestGroups/>\r\n\t<Plates Count=\"1\"/>\r\n\t<Results Count=\"{layout.Sheets.Count}\"/>\r\n</NestInfo>\r\n");
        WriteDir(zip, "Nest2D/Parts/");
        WriteText(zip, "Nest2D/Parts/content.xml", "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Parts/>\r\n");
        WriteDir(zip, "Nest2D/Plates/");
        WriteText(zip, "Nest2D/Plates/content.xml",
            FormattableString.Invariant($"<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Plates>\r\n\t<NestPlate Handle=\"{plateHandle}\" Name=\"Rectangle\" Amount=\"{layout.Sheets.Count}\" AmountUsed=\"{layout.Sheets.Count}\" GUID=\"{plateGuid}\" ShapeCls=\"LwPolyline\">\r\n\t\t<LwPolyline Handle=\"{platePolyHandle}\" NestPlate=\"{plateHandle}\" LeadInOptimizeFlag=\"6\" PointCount=\"4\" PolyFlag=\"1\">\r\n\t\t\t<ToolCompensation/>\r\n\t\t\t<Point/>\r\n\t\t\t<Point X=\"{sw:0.###}\"/>\r\n\t\t\t<Point X=\"{sw:0.###}\" Y=\"{sh:0.###}\"/>\r\n\t\t\t<Point Y=\"{sh:0.###}\"/>\r\n\t\t</LwPolyline>\r\n\t\t<Shape Class=\"LwPolyline\" Handle=\"{platePolyHandle}\" NestPlate=\"{plateHandle}\"/>\r\n\t\t<ExtShapes/>\r\n\t</NestPlate>\r\n</Plates>\r\n"));

        WriteDir(zip, "Nest2D/Results/");
        var resultsSummary = new StringBuilder();
        resultsSummary.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        resultsSummary.AppendLine("<NestResults>");
        foreach (var r in resultEntries)
        {
            resultsSummary.AppendLine(FormattableString.Invariant(
                $"\t<NestResult Index=\"{r.Index}\" Name=\"Sheet {r.Index}\" PartCount=\"{r.PartCount}\" Utilization=\"{r.Util:0.######}\" PlanCount=\"1\" SizeX=\"{r.Sw:0.###}\" SizeY=\"{r.Sh:0.###}\" ID=\"{r.Id}\"/>"));
            WriteDir(zip, $"Nest2D/Results/{r.Index}/");
            WriteText(zip, $"Nest2D/Results/{r.Index}/content.xml", r.Xml);
        }
        resultsSummary.AppendLine("</NestResults>");
        WriteText(zip, "Nest2D/Results/content.xml", resultsSummary.ToString());

        WriteDir(zip, "Shapes2D/");
        WriteBytes(zip, "Shapes2D/data.bin", shapesBytes);
        WriteText(zip, "Shapes2D/content.xml", shapesXml.ToString());
        WriteDir(zip, "Geometry2D/");
        WriteBytes(zip, "Geometry2D/data.bin", geomBytes);
        WriteText(zip, "Geometry2D/content.xml", $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Geometry2D>\r\n\t<MD5>{geomMd5}</MD5>\r\n</Geometry2D>\r\n");
    }

    private static ContourLeadSpec MapCircleLead(ContourLeadSpec l, bool rotate90)
    {
        if (!rotate90) return l;
        double newPos = (l.PosParam + Math.PI * 0.5) % (2 * Math.PI);
        return l with { PosParam = newPos };
    }

    private static ContourMicrojointSpec MapCircleMj(ContourMicrojointSpec m, bool rotate90)
    {
        if (!rotate90) return m;
        return m with { PosParam = (m.PosParam + Math.PI * 0.5) % (2 * Math.PI) };
    }

    private static bool WriteLwPolyline(
        MemoryStream shapes,
        MemoryStream geom,
        StringBuilder shapesXml,
        int handle,
        string? layerName,
        int channelPort,
        bool closed,
        IReadOnlyList<(double X, double Y, double Bulge)> points,
        bool isOuter,
        bool kerfOn,
        double kerfOffset,
        ContourLeadSpec? lead,
        IReadOnlyList<ContourMicrojointSpec>? microjoints,
        CoedgeRole coedge = CoedgeRole.None)
    {
        if (points.Count < 2) return false;
        long dataAddr = shapes.Position;
        long geoAddr = geom.Position;
        string layerAttr = layerName != null ? $" LayerName=\"{layerName}\"" : "";
        AppendShapeXmlElement(shapesXml, "LwPolyline", handle, layerAttr, dataAddr, geoAddr, microjoints);

        bool isPlateFrame = layerName == null;
        uint binChannel = isPlateFrame ? 0u : (uint)Math.Clamp(channelPort, 1, 15);
        WriteShapeRecord(shapes, "TGksLwPolyline", 24, 252u, handle, binChannel, isPlateFrame ? false : closed,
            isOuter, kerfOn, kerfOffset, lead, coedge);

        double startPos = lead?.PosParam ?? 0.0;
        using var bw = new BinaryWriter(geom, Encoding.ASCII, leaveOpen: true);
        uint secLen = (uint)(56 + points.Count * 32);
        uint objLen = secLen + 44;
        bw.Write(0xD1D1D1D1u);
        bw.Write(0u);
        bw.Write(objLen);
        bw.Write(0u);
        WriteTagName(bw, "TGksLwPolyline", 24);

        bw.Write(0xC1C1C1C1u);
        bw.Write(1u);
        bw.Write(secLen);
        bw.Write(0u);
        WriteTagName(bw, "LwPolyline", 16);
        bw.Write(startPos);
        // CypCut polyline flags: 1 = closed loop, 4 = open common-edge path (see reference Test_1.lxds)
        bw.Write((coedge is CoedgeRole.Partial or CoedgeRole.Separation) ? 4u : coedge == CoedgeRole.Primary ? 1u : closed ? 1u : 0u);
        bw.Write((uint)points.Count);

        for (int i = 0; i < points.Count; i++)
        {
            bw.Write((uint)(i + 1));
            bw.Write(points[i].X);
            bw.Write(points[i].Y);
            bw.Write(points[i].Bulge);
            bw.Write(0u);
        }
        bw.Write(0u);
        bw.Write(0xC0C0C0C0u);
        bw.Write(0xD0D0D0D0u);
        bw.Write(0u);
        return true;
    }

    private static void WriteCircle(
        MemoryStream shapes,
        MemoryStream geom,
        StringBuilder shapesXml,
        int handle,
        string layerName,
        int channelPort,
        double cx,
        double cy,
        double r,
        bool isOuter,
        bool kerfOn,
        double kerfOffset,
        ContourLeadSpec? lead,
        IReadOnlyList<ContourMicrojointSpec>? microjoints)
    {
        long dataAddr = shapes.Position;
        long geoAddr = geom.Position;
        AppendShapeXmlElement(shapesXml, "Circle", handle, $" LayerName=\"{layerName}\"", dataAddr, geoAddr, microjoints);

        WriteShapeRecord(shapes, "TGksCircle", 16, 244u, handle, (uint)Math.Clamp(channelPort, 1, 15), closed: true,
            isOuter, kerfOn, kerfOffset, lead);

        double startAng = lead?.PosParam ?? 0.0;
        using var bw = new BinaryWriter(geom, Encoding.ASCII, leaveOpen: true);
        bw.Write(0xD1D1D1D1u);
        bw.Write(0u);
        bw.Write(120u);
        bw.Write(0u);
        WriteTagName(bw, "TGksCircle", 16);

        bw.Write(0xC1C1C1C1u);
        bw.Write(1u);
        bw.Write(84u);
        bw.Write(0u);
        WriteTagName(bw, "Circle", 16);
        bw.Write(0x00020010u);
        bw.Write(cx);
        bw.Write(cy);
        bw.Write(r);
        bw.Write(0u);
        bw.Write(Math.PI / 4.0);
        bw.Write(startAng); // 8-byte double lead entry angle (0.0 when no lead)
        bw.Write(0xC0C0C0C0u);
        bw.Write(0xD0D0D0D0u);
    }

    private static void AppendShapeXmlElement(
        StringBuilder shapesXml,
        string tag,
        int handle,
        string layerAttr,
        long dataAddr,
        long geoAddr,
        IReadOnlyList<ContourMicrojointSpec>? microjoints)
    {
        if (microjoints == null || microjoints.Count == 0)
        {
            shapesXml.AppendLine($"\t<{tag} Handle=\"{handle}\"{layerAttr} DataAddr=\"{dataAddr}\" GeoAddr=\"{geoAddr}\"/>");
            return;
        }
        shapesXml.AppendLine($"\t<{tag} Handle=\"{handle}\"{layerAttr} DataAddr=\"{dataAddr}\" GeoAddr=\"{geoAddr}\">");
        shapesXml.AppendLine("\t\t<MicroConnects>");
        foreach (var mj in microjoints)
        {
            if (mj.AtLeadIn)
            {
                shapesXml.AppendLine(FormattableString.Invariant($"\t\t\t<MicroConnect Pos=\"{mj.PosParam:0.########}\" Size=\"{mj.SizeMm:0.###}\">"));
                shapesXml.AppendLine("\t\t\t\t<LeadIn/>");
                shapesXml.AppendLine("\t\t\t</MicroConnect>");
            }
            else
            {
                shapesXml.AppendLine(FormattableString.Invariant($"\t\t\t<MicroConnect Pos=\"{mj.PosParam:0.########}\" Size=\"{mj.SizeMm:0.###}\"/>"));
            }
        }
        shapesXml.AppendLine("\t\t</MicroConnects>");
        shapesXml.AppendLine($"\t</{tag}>");
    }

    private static void WriteShapeRecord(
        MemoryStream shapes,
        string gksClassName,
        int tagFieldBytes,
        uint baseBlockSize,
        int handle,
        uint channelPort,
        bool closed,
        bool isOuter,
        bool kerfOn,
        double kerfOffset,
        ContourLeadSpec? lead,
        CoedgeRole coedge = CoedgeRole.None)
    {
        bool hasLeadIn = lead != null && lead.Style != CamLeadStyle.None;
        bool hasLeadOut = hasLeadIn && lead!.LeadOutLengthMm > 1e-4;
        // A 92-byte LeadOut section breaks 8-byte payload alignment, so CypCut shortens the Curve tag field to 12 bytes (-4).
        uint extraBytes = (hasLeadIn ? 96u : 0u) + (hasLeadOut ? 88u : 0u);
        uint blockSize = baseBlockSize + extraBytes;

        using var bw = new BinaryWriter(shapes, Encoding.ASCII, leaveOpen: true);
        bw.Write(0xD1D1D1D1u);
        bw.Write(0u);
        bw.Write(blockSize);
        bw.Write(0u);
        WriteTagName(bw, gksClassName, tagFieldBytes);

        // Object section (40 bytes)
        bw.Write(0xC1C1C1C1u);
        bw.Write(1u);
        bw.Write(40u);
        bw.Write(0u);
        WriteTagName(bw, "Object", 16);
        bw.Write((uint)handle);
        bw.Write(0xC0C0C0C0u);

        // Shape section (secLen = 88)
        bw.Write(0xC1C1C1C1u);
        bw.Write(6u);
        bw.Write(88u);
        bw.Write(0u);
        WriteTagName(bw, "Shape", 16);
        bw.Write(channelPort);
        bw.Write(new byte[16]);
        bw.Write(coedge is CoedgeRole.Partial or CoedgeRole.Separation ? 1u : 0u); // open common-edge path
        bw.Write(new byte[8]);
        bw.Write((!hasLeadIn && closed && coedge == CoedgeRole.None) ? 1u : 0u);
        bw.Write(new byte[16]);
        bw.Write(0xC0C0C0C0u);

        // LeadIn flag + optional LeadParam section (96 bytes)
        if (hasLeadIn)
        {
            bw.Write(1u); // hasLeadIn = 1
            bw.Write(0xC1C1C1C1u);
            bw.Write(1u);
            bw.Write(96u);
            bw.Write(0u);
            WriteTagName(bw, "LeadParam", 16);
            bw.Write(0u); // side = 0 (LeadIn)
            uint cypLeadType = lead!.Style switch
            {
                CamLeadStyle.Line => 0u,
                CamLeadStyle.LineAndArc => 1u,
                CamLeadStyle.Arc => 2u,
                _ => 1u
            };
            bw.Write(cypLeadType);
            bw.Write(new byte[12]);
            bw.Write(lead.PosParam);
            bw.Write(lead.AngleRad);
            bw.Write(lead.LengthMm);
            bw.Write(lead.ArcRadiusMm);
            bw.Write(lead.OvercutMm);
            bw.Write(0xC0C0C0C0u);
        }
        else
        {
            bw.Write(0u); // hasLeadIn = 0
        }

        // LeadOut flag + optional LeadParam section (92 bytes)
        if (hasLeadOut)
        {
            bw.Write(1u); // hasLeadOut = 1
            bw.Write(0xC1C1C1C1u);
            bw.Write(1u);
            bw.Write(92u);
            bw.Write(0u);
            WriteTagName(bw, "LeadParam", 16);
            bw.Write(1u); // side = 1 (LeadOut)
            bw.Write(0u); // line lead-out
            bw.Write(new byte[16]);
            bw.Write(lead!.LeadOutAngleRad * 180.0 / Math.PI);
            bw.Write(lead.LeadOutLengthMm);
            bw.Write(new byte[16]);
            bw.Write(0xC0C0C0C0u);
        }
        else
        {
            bw.Write(0u); // hasLeadOut = 0
        }

        // Curve section (72 bytes + 0xD0D0D0D0 + 0u)
        bool isCoedge = coedge != CoedgeRole.None;
        bool effKerf = !isCoedge && kerfOn && kerfOffset > 1e-5 && closed;
        bw.Write(0xC1C1C1C1u);
        bw.Write(2u);
        bw.Write(hasLeadOut ? 68u : 72u);
        bw.Write(0u);
        WriteTagName(bw, "Curve", hasLeadOut ? 12 : 16);
        bw.Write(((closed || isCoedge) && isOuter) ? 1u : 0u);
        bw.Write(0u);
        bw.Write((closed || isCoedge) ? 1u : 0u);
        bw.Write(effKerf ? 1u : 0u);
        bw.Write(effKerf ? kerfOffset : 0.0);
        bw.Write(effKerf ? 1u : 0u);
        bw.Write(0u);
        bw.Write(6u);
        bw.Write(0xC0C0C0C0u);
        bw.Write(0xD0D0D0D0u);
        bw.Write(0u);
    }

    private static void WriteTagName(BinaryWriter bw, string name, int totalFieldBytes)
    {
        bw.Write((ushort)'S');
        bw.Write((ushort)name.Length);
        var ascii = Encoding.ASCII.GetBytes(name);
        bw.Write(ascii);
        int pad = totalFieldBytes - 4 - ascii.Length;
        if (pad > 0) bw.Write(new byte[pad]);
    }

    private static string EscapeXml(string s) =>
        s.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static byte[] FinalizeBcmp(MemoryStream ms)
    {
        byte[] bytes = ms.ToArray();
        bytes[0] = (byte)'B'; bytes[1] = (byte)'C'; bytes[2] = (byte)'M'; bytes[3] = (byte)'P';
        BitConverter.GetBytes((uint)bytes.Length).CopyTo(bytes, 4);
        BitConverter.GetBytes(1u).CopyTo(bytes, 8);
        return bytes;
    }

    private static string ComputeMd5Hex(byte[] data) =>
        Convert.ToHexString(MD5.HashData(data));

    private static void WriteDir(ZipArchive zip, string dirName) =>
        zip.CreateEntry(dirName, CompressionLevel.NoCompression);

    private static void WriteText(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.NoCompression);
        using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        w.Write(content);
    }

    private static void WriteBytes(ZipArchive zip, string entryName, byte[] bytes)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.NoCompression);
        using var s = entry.Open();
        s.Write(bytes);
    }
}

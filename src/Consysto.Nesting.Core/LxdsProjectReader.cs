using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

public sealed record LoadedLxdsProject(
    LoadedNestingProject Project,
    LaserCamOptions CamOptions,
    int CombinedGroupCount,
    int LeadInCount,
    int KerfContourCount,
    int MicrojointCount);

/// <summary>
/// Reads CypCut / BoChu .lxds project archives (both multi-sheet Nest2D layouts and Model2D block documents
/// with Insert blocks, LeadParam lead-ins/outs, Curve kerf compensation, and MicroConnects).
/// </summary>
public static class LxdsProjectReader
{
    private const uint MagicRecord = 0xD1D1D1D1u;
    private const uint MagicSection = 0xC1C1C1C1u;
    private const uint MagicSecEnd = 0xC0C0C0C0u;

    private sealed record ShapeBinMeta(
        int Handle,
        uint ChannelPort,
        bool Closed,
        bool IsOuter,
        bool KerfEnabled,
        double KerfOffsetMm,
        bool HasLeadIn,
        uint LeadType,
        double LeadPosParam,
        double LeadAngleRad,
        double LeadLengthMm,
        double LeadArcRadiusMm,
        double OvercutMm,
        bool HasLeadOut,
        double LeadOutLengthMm);

    private sealed record DecodedShape(
        int Handle,
        string ClassName,
        string? XmlLayerName,
        ShapeBinMeta Meta,
        IReadOnlyList<DxfElement> Elements,
        IReadOnlyList<(double Pos, double Size)> MicroConnects);

    private sealed record BlockDef(int Handle, string Name, List<int> ShapeHandles);

    public static LoadedLxdsProject Load(string path, bool restoreLandscapeSheets = true)
    {
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("Файл .lxds не найден.", fullPath);

        using var zip = ZipFile.OpenRead(fullPath);

        // 1) Read optional material & thickness from Technical/content.xml
        string material = "Сталь";
        double thicknessMm = 0;
        var techEntry = FindEntry(zip, "Technical/content.xml");
        if (techEntry != null)
        {
            var techDoc = LoadXml(techEntry);
            var matEl = techDoc.Descendants("MaterialParams").FirstOrDefault();
            if (matEl != null)
            {
                string? mName = (string?)matEl.Attribute("MaterialName");
                if (!string.IsNullOrWhiteSpace(mName)) material = mName.Trim();
                thicknessMm = ParseDouble((string?)matEl.Attribute("Thickness"), 0);
            }
        }

        // 2) Read Shapes2D/content.xml + Shapes2D/data.bin + Geometry2D/data.bin
        var shapesXmlEntry = FindEntry(zip, "Shapes2D/content.xml")
            ?? throw new InvalidDataException("В архиве .lxds отсутствует Shapes2D/content.xml.");
        var shapesBinEntry = FindEntry(zip, "Shapes2D/data.bin")
            ?? throw new InvalidDataException("В архиве .lxds отсутствует Shapes2D/data.bin.");
        var geomBinEntry = FindEntry(zip, "Geometry2D/data.bin")
            ?? throw new InvalidDataException("В архиве .lxds отсутствует Geometry2D/data.bin.");

        byte[] shapesBin = ReadEntryBytes(shapesBinEntry);
        byte[] geomBin = ReadEntryBytes(geomBinEntry);
        var shapesDoc = LoadXml(shapesXmlEntry);

        var decodedShapes = new Dictionary<int, DecodedShape>();
        int totalLeadIns = 0, totalKerfs = 0, totalMicrojoints = 0;
        double sumOuterKerf = 0, sumInnerKerf = 0;
        int outerKerfN = 0, innerKerfN = 0;
        double sumLeadLen = 0, sumLeadArcR = 0, sumMjSize = 0;
        int leadSampleN = 0, mjSampleN = 0;

        foreach (var el in shapesDoc.Root?.Elements() ?? Enumerable.Empty<XElement>())
        {
            string cls = el.Name.LocalName;
            if (cls == "MD5") continue;
            int handle = ParseInt((string?)el.Attribute("Handle"), -1);
            long dataAddr = ParseLong((string?)el.Attribute("DataAddr"), -1);
            long geoAddr = ParseLong((string?)el.Attribute("GeoAddr"), -1);
            if (handle < 0 || dataAddr < 0 || geoAddr < 0) continue;

            string? xmlLayer = (string?)el.Attribute("LayerName");
            var meta = ParseShapeRecord(shapesBin, (int)dataAddr, handle);
            string dxfLayer = MapChannelToLayer(meta.ChannelPort, xmlLayer);

            var microList = new List<(double Pos, double Size)>();
            var mcParent = el.Element("MicroConnects");
            if (mcParent != null)
            {
                foreach (var mc in mcParent.Elements("MicroConnect"))
                {
                    double pos = ParseDouble((string?)mc.Attribute("Pos"), 0);
                    double sz = ParseDouble((string?)mc.Attribute("Size"), 2.0);
                    microList.Add((pos, sz));
                    totalMicrojoints++;
                    sumMjSize += sz;
                    mjSampleN++;
                }
            }

            if (meta.HasLeadIn)
            {
                totalLeadIns++;
                if (meta.LeadLengthMm > 0) { sumLeadLen += meta.LeadLengthMm; sumLeadArcR += meta.LeadArcRadiusMm; leadSampleN++; }
            }
            if (meta.KerfEnabled && meta.KerfOffsetMm > 0)
            {
                totalKerfs++;
                if (meta.IsOuter) { sumOuterKerf += meta.KerfOffsetMm; outerKerfN++; }
                else { sumInnerKerf += meta.KerfOffsetMm; innerKerfN++; }
            }

            var elems = DecodeGeometryRecord(geomBin, (int)geoAddr, cls, dxfLayer, meta.Closed);
            decodedShapes[handle] = new DecodedShape(handle, cls, xmlLayer, meta, elems, microList);
        }

        // 3) Read Blocks/content.xml if present
        var blocksByName = new Dictionary<string, BlockDef>(StringComparer.OrdinalIgnoreCase);
        var blocksEntry = FindEntry(zip, "Blocks/content.xml");
        if (blocksEntry != null)
        {
            var blocksDoc = LoadXml(blocksEntry);
            foreach (var bEl in blocksDoc.Root?.Elements("Block") ?? Enumerable.Empty<XElement>())
            {
                int bh = ParseInt((string?)bEl.Attribute("Handle"), 0);
                string bName = (string?)bEl.Attribute("Name") ?? $"Block_{bh}";
                var shHandles = new List<int>();
                var shapesContainer = bEl.Element("Shapes");
                if (shapesContainer != null)
                {
                    foreach (var sRef in shapesContainer.Elements("Shape"))
                    {
                        int sh = ParseInt((string?)sRef.Attribute("Handle"), -1);
                        if (sh >= 0) shHandles.Add(sh);
                    }
                }
                blocksByName[bName] = new BlockDef(bh, bName, shHandles);
            }
        }

        var detectedCam = new LaserCamOptions(
            EnableKerf: totalKerfs > 0,
            OuterKerfMm: outerKerfN > 0 ? Math.Round(sumOuterKerf / outerKerfN, 3) : 0.20,
            InnerKerfMm: innerKerfN > 0 ? Math.Round(sumInnerKerf / innerKerfN, 3) : (outerKerfN > 0 ? Math.Round(sumOuterKerf / outerKerfN, 3) : 0.15),
            EnableLead: totalLeadIns > 0,
            LeadStyle: leadSampleN > 0 && (sumLeadArcR / leadSampleN) > 0.05 ? CamLeadStyle.LineAndArc : CamLeadStyle.Line,
            LeadInLengthMm: leadSampleN > 0 ? Math.Round(sumLeadLen / leadSampleN, 2) : 3.0,
            LeadInAngleDeg: 90.0,
            CircleLeadAngleDeg: 45.0,
            LeadArcRadiusMm: leadSampleN > 0 ? Math.Round(sumLeadArcR / leadSampleN, 2) : 1.0,
            LeadOutLengthMm: 0.0,
            OvercutMm: 0.5,
            EnableMicrojoints: totalMicrojoints > 0,
            MicrojointSizeMm: mjSampleN > 0 ? Math.Round(sumMjSize / mjSampleN, 2) : 2.0,
            MicrojointsPerContour: 1,
            ExportBlocks: true);

        // 4) Determine whether archive has Nest2D multi-sheet results or a Model2D scene
        var nestResultsEntry = FindEntry(zip, "Nest2D/Results/content.xml");
        var nestResultNodes = nestResultsEntry != null
            ? LoadXml(nestResultsEntry).Root?.Elements("NestResult").ToList() ?? new List<XElement>()
            : new List<XElement>();

        var rawSheets = new List<(double WidthMm, double HeightMm, List<RawPlacedGroup> Groups, List<DxfElement> LooseElements)>();

        if (nestResultNodes.Count > 0)
        {
            foreach (var nr in nestResultNodes)
            {
                int idx = ParseInt((string?)nr.Attribute("Index"), 1);
                double sx = ParseDouble((string?)nr.Attribute("SizeX"), 1500);
                double sy = ParseDouble((string?)nr.Attribute("SizeY"), 3000);
                var sheetXmlEntry = FindEntry(zip, $"Nest2D/Results/{idx}/content.xml");
                if (sheetXmlEntry == null) continue;
                var sDoc = LoadXml(sheetXmlEntry);
                var shapesEl = sDoc.Root?.Element("Shapes");
                var (groups, loose) = ExtractSceneShapes(shapesEl, blocksByName, decodedShapes);

                // If CypCut sheet is portrait (sx < sy) and restoreLandscapeSheets is requested, rotate 90 deg CW:
                // Forward portrait mapping was: (px, py) = (srcH - y, x) where sw = srcH, sh = srcW.
                // Inverse mapping back to landscape (srcW = sy, srcH = sx): x = py, y = sx - px!
                if (restoreLandscapeSheets && sx < sy)
                {
                    double origW = sy, origH = sx;
                    groups = groups.Select(g => new RawPlacedGroup(
                        g.Name,
                        g.Elements.Select(e => InversePortraitTransform(e, sx)).ToList(),
                        g.ExplicitBlock)).ToList();
                    loose = loose.Select(e => InversePortraitTransform(e, sx)).ToList();
                    rawSheets.Add((origW, origH, groups, loose));
                }
                else
                {
                    rawSheets.Add((sx, sy, groups, loose));
                }
            }
        }
        else
        {
            var modelEntry = FindEntry(zip, "Model2D/content.xml")
                ?? throw new InvalidDataException("В архиве .lxds нет ни Nest2D/Results, ни Model2D/content.xml.");
            var mDoc = LoadXml(modelEntry);
            var shapesEl = mDoc.Root?.Element("Shapes");
            var (groups, loose) = ExtractSceneShapes(shapesEl, blocksByName, decodedShapes);

            // Normalize arbitrary Model2D world coordinates onto a sheet starting near (margin, margin)
            var allEls = groups.SelectMany(g => g.Elements).Concat(loose).ToList();
            double margin = 10.0;
            double shiftX = 0, shiftY = 0;
            double sheetW = 3000, sheetH = 1500;
            if (allEls.Count > 0)
            {
                var b = GeometryBounds.Of(allEls);
                if (b.MinX < margin || b.MinY < margin || b.MaxX > sheetW - margin || b.MaxY > sheetH - margin)
                {
                    shiftX = margin + 10.0 - b.MinX;
                    shiftY = margin + 10.0 - b.MinY;
                }
                double reqW = (b.Width + 2 * (margin + 10.0));
                double reqH = (b.Height + 2 * (margin + 10.0));
                if (reqW > sheetW) sheetW = Math.Ceiling(reqW / 100.0) * 100.0;
                if (reqH > sheetH) sheetH = Math.Ceiling(reqH / 100.0) * 100.0;
            }

            if (Math.Abs(shiftX) > 1e-6 || Math.Abs(shiftY) > 1e-6)
            {
                groups = groups.Select(g => new RawPlacedGroup(
                    g.Name,
                    g.Elements.Select(e => TranslateElement(e, shiftX, shiftY)).ToList(),
                    g.ExplicitBlock)).ToList();
                loose = loose.Select(e => TranslateElement(e, shiftX, shiftY)).ToList();
            }
            rawSheets.Add((sheetW, sheetH, groups, loose));
        }

        // 5) Reconstruct PartDefinitions (deduplicating identical part geometries), NestingPlacements, and combined GroupIds
        double finalW = rawSheets.Count > 0 ? rawSheets[0].WidthMm : 3000;
        double finalH = rawSheets.Count > 0 ? rawSheets[0].HeightMm : 1500;
        var options = new NestingOptions(finalW, finalH, 8.0, 10.0);
        var layout = new NestingResult { Options = options };

        var partDefs = new List<PartDefinition>();
        var partCounts = new List<int>();
        int combinedGroupsCount = 0;
        int autoPartSeq = 1;

        int RegisterOrMatchPart(string preferredName, IReadOnlyList<DxfElement> localNormalizedElements, Bounds2D localBounds, out double matchedAngle)
        {
            matchedAngle = 0;
            // Match against existing parts by dimensions + element count + cut area/length within 0.05 mm
            double candCutLen = localNormalizedElements.Where(e => e.Layer == "CUT").Sum(ElementLen);
            double candEngLen = localNormalizedElements.Where(e => e.Layer == "ENGRAVE").Sum(ElementLen);

            for (int i = 0; i < partDefs.Count; i++)
            {
                var ex = partDefs[i];
                if (ex.Geometry.Elements.Count != localNormalizedElements.Count) continue;
                double exCutLen = ex.Geometry.Elements.Where(e => e.Layer == "CUT").Sum(ElementLen);
                double exEngLen = ex.Geometry.Elements.Where(e => e.Layer == "ENGRAVE").Sum(ElementLen);
                if (Math.Abs(exCutLen - candCutLen) > 0.2 || Math.Abs(exEngLen - candEngLen) > 0.2) continue;

                foreach (double ang in new[] { 0.0, 90.0, 180.0, 270.0 })
                {
                    var rb = PlacementGeometry.RotatedCutBounds(ex, ang, false);
                    if (Math.Abs(rb.Width - localBounds.Width) <= 0.1 && Math.Abs(rb.Height - localBounds.Height) <= 0.1 &&
                        GeometriesMatchAtAngle(ex, ang, localNormalizedElements))
                    {
                        matchedAngle = ang;
                        partCounts[i]++;
                        return i;
                    }
                }
            }

            var drawing = new DxfDrawing();
            drawing.Elements.AddRange(localNormalizedElements);
            string cleanName = string.IsNullOrWhiteSpace(preferredName) ? $"LXDS_Деталь_{autoPartSeq++}" : preferredName;
            // Ensure unique display name
            if (partDefs.Any(p => p.Name.Equals(cleanName, StringComparison.OrdinalIgnoreCase)))
                cleanName = $"{cleanName}_{autoPartSeq++}";

            var created = new PartDefinition(
                $"embedded://lxds/{Guid.NewGuid():N}",
                cleanName,
                drawing,
                localBounds,
                1,
                material,
                thicknessMm);
            partDefs.Add(created);
            partCounts.Add(1);
            return partDefs.Count - 1;
        }

        // Temporary placement records before finalizing PartDefinition.Quantity
        var sheetTempPlacements = new List<List<(int PartIdx, int Instance, double Ox, double Oy, double Angle, Guid? GroupId)>>();
        var sheetGraphicsList = new List<List<SheetGraphicItem>>();

        for (int sIdx = 0; sIdx < rawSheets.Count; sIdx++)
        {
            var (_, _, groups, loose) = rawSheets[sIdx];
            var tempPls = new List<(int PartIdx, int Instance, double Ox, double Oy, double Angle, Guid? GroupId)>();
            var graphics = new List<SheetGraphicItem>();

            // Convert loose elements into islands (closed parts) + open sheet graphics
            if (loose.Count > 0)
            {
                PartitionLooseElements(loose, out var looseIslands, out var openLoose);
                foreach (var isl in looseIslands)
                    groups.Add(new RawPlacedGroup($"Деталь_{autoPartSeq}", isl, ExplicitBlock: false));
                foreach (var oe in openLoose)
                {
                    var gi = CadGeometryOps.FromDxfToGraphic(oe);
                    if (gi != null) graphics.Add(gi);
                }
            }

            foreach (var grp in groups)
            {
                PartitionLooseElements(grp.Elements, out var islands, out var leftoverOpen);
                foreach (var oe in leftoverOpen)
                {
                    var gi = CadGeometryOps.FromDxfToGraphic(oe);
                    if (gi != null) graphics.Add(gi);
                }
                if (islands.Count == 0) continue;

                Guid? sharedGroupId = (grp.ExplicitBlock && islands.Count >= 2) ? Guid.NewGuid() : null;
                if (sharedGroupId.HasValue) combinedGroupsCount++;

                for (int k = 0; k < islands.Count; k++)
                {
                    var isl = islands[k];
                    var cutEls = isl.Where(e => e.Layer == "CUT").ToList();
                    if (cutEls.Count == 0) continue;
                    var worldCutBounds = GeometryBounds.Of(cutEls);
                    double ox = worldCutBounds.MinX, oy = worldCutBounds.MinY;
                    var localEls = isl.Select(e => TranslateElement(e, -ox, -oy)).ToList();
                    var localBounds = GeometryBounds.Of(localEls.Where(e => e.Layer == "CUT"));
                    string pName = islands.Count > 1 ? $"{grp.Name}_{k + 1}" : grp.Name;
                    int pIdx = RegisterOrMatchPart(pName, localEls, localBounds, out double matchedAng);
                    tempPls.Add((pIdx, partCounts[pIdx], ox, oy, matchedAng, sharedGroupId));
                }
            }

            sheetTempPlacements.Add(tempPls);
            sheetGraphicsList.Add(graphics);
        }

        // Finalize PartDefinition quantities and build NestingSheets
        var finalizedParts = new List<PartDefinition>(partDefs.Count);
        var layerMaps = new List<Dictionary<string, LayerOperation>>(partDefs.Count);
        for (int i = 0; i < partDefs.Count; i++)
        {
            var fp = partDefs[i] with { Quantity = Math.Max(1, partCounts[i]) };
            finalizedParts.Add(fp);
            var map = new Dictionary<string, LayerOperation>(StringComparer.OrdinalIgnoreCase) { ["CUT"] = LayerOperation.Cut };
            if (fp.Geometry.Elements.Any(e => e.Layer == "ENGRAVE"))
                map["ENGRAVE"] = LayerOperation.Engrave;
            layerMaps.Add(map);
        }

        for (int sIdx = 0; sIdx < rawSheets.Count; sIdx++)
        {
            var sh = new NestingSheet { Index = sIdx };
            foreach (var tp in sheetTempPlacements[sIdx])
            {
                sh.Placements.Add(new NestingPlacement(
                    finalizedParts[tp.PartIdx],
                    tp.Instance,
                    tp.Ox,
                    tp.Oy,
                    sIdx,
                    tp.Angle,
                    false)
                {
                    GroupId = tp.GroupId
                });
            }
            sh.Graphics.AddRange(sheetGraphicsList[sIdx]);
            layout.Sheets.Add(sh);
        }

        if (layout.Sheets.Count == 0)
            layout.Sheets.Add(new NestingSheet { Index = 0 });

        var project = new LoadedNestingProject(finalizedParts, layerMaps, layout);
        return new LoadedLxdsProject(project, detectedCam, combinedGroupsCount, totalLeadIns, totalKerfs, totalMicrojoints);
    }

    private sealed record RawPlacedGroup(string Name, List<DxfElement> Elements, bool ExplicitBlock);

    private static (List<RawPlacedGroup> Groups, List<DxfElement> Loose) ExtractSceneShapes(
        XElement? shapesEl,
        Dictionary<string, BlockDef> blocksByName,
        Dictionary<int, DecodedShape> decodedShapes)
    {
        var groups = new List<RawPlacedGroup>();
        var loose = new List<DxfElement>();
        if (shapesEl == null) return (groups, loose);

        foreach (var sEl in shapesEl.Elements("Shape"))
        {
            if (sEl.Attribute("NestPlate") != null) continue; // skip sheet border polyline
            string cls = (string?)sEl.Attribute("Class") ?? "";
            if (cls.Equals("Insert", StringComparison.OrdinalIgnoreCase))
            {
                string blockName = (string?)sEl.Element("BlockName") ?? "";
                var insPt = sEl.Element("InsertPoint");
                double ix = ParseDouble((string?)insPt?.Attribute("X"), 0);
                double iy = ParseDouble((string?)insPt?.Attribute("Y"), 0);
                double sx = ParseDouble((string?)sEl.Element("XScale"), 1.0);
                double sy = ParseDouble((string?)sEl.Element("YScale"), 1.0);
                double angRad = ParseDouble((string?)sEl.Element("Angle"), 0.0);

                if (blocksByName.TryGetValue(blockName, out var bDef))
                {
                    var transformed = new List<DxfElement>();
                    foreach (int shHandle in bDef.ShapeHandles)
                    {
                        if (!decodedShapes.TryGetValue(shHandle, out var dec)) continue;
                        if (dec.Meta.ChannelPort == 0) continue;
                        foreach (var e in dec.Elements)
                            transformed.Add(TransformInsertElement(e, ix, iy, sx, sy, angRad));
                    }
                    if (transformed.Count > 0)
                        groups.Add(new RawPlacedGroup(blockName, transformed, ExplicitBlock: true));
                }
            }
            else
            {
                int handle = ParseInt((string?)sEl.Attribute("Handle"), -1);
                if (handle >= 0 && decodedShapes.TryGetValue(handle, out var dec) && dec.Meta.ChannelPort != 0)
                    loose.AddRange(dec.Elements);
            }
        }
        return (groups, loose);
    }

    private static void PartitionLooseElements(
        IReadOnlyList<DxfElement> elements,
        out List<List<DxfElement>> closedIslands,
        out List<DxfElement> openLeftovers)
    {
        closedIslands = new List<List<DxfElement>>();
        openLeftovers = new List<DxfElement>();

        var cutCandidates = new List<DxfElement>();
        var engraves = new List<DxfElement>();

        foreach (var e in elements)
        {
            if (e.Layer == "ENGRAVE") engraves.Add(e);
            else if (e.Layer == "CUT") cutCandidates.Add(e);
        }

        // Separate closed CUT loops from open CUT lines/arcs
        var closedCutEls = new List<DxfElement>();
        foreach (var c in cutCandidates.Where(e => e.Kind == ElementKind.Circle))
            closedCutEls.Add(c);

        var chains = LaserCamEngine.BuildChains(cutCandidates.Where(e => e.Kind is ElementKind.Line or ElementKind.Arc).ToList());
        foreach (var ch in chains)
        {
            var chainEls = PolyPointsToDxfElements(ch.Points, ch.Closed, "CUT");
            if (ch.Closed) closedCutEls.AddRange(chainEls);
            else openLeftovers.AddRange(chainEls);
        }

        if (closedCutEls.Count == 0)
        {
            openLeftovers.AddRange(engraves);
            return;
        }

        var combined = new List<DxfElement>(closedCutEls.Count + engraves.Count);
        combined.AddRange(closedCutEls);
        combined.AddRange(engraves);

        var islands = CadGeometryOps.SplitDisconnectedIslands(combined);
        if (islands.Count > 0)
        {
            closedIslands.AddRange(islands);
            // Any engrave that wasn't inside an island goes to openLeftovers
            var usedEng = new HashSet<DxfElement>(islands.SelectMany(x => x.Where(e => e.Layer == "ENGRAVE")));
            foreach (var eg in engraves)
                if (!usedEng.Contains(eg)) openLeftovers.Add(eg);
        }
        else
        {
            closedIslands.Add(combined);
        }
    }

    private static ShapeBinMeta ParseShapeRecord(byte[] data, int offset, int expectedHandle)
    {
        if (offset < 0 || offset + 24 > data.Length || BitConverter.ToUInt32(data, offset) != MagicRecord)
            throw new InvalidDataException($"Повреждённая запись Shapes2D по адресу {offset}.");

        // Find end of this record (next MagicRecord or EOF)
        int recEnd = data.Length;
        for (int p = offset + 24; p + 4 <= data.Length; p += 4)
        {
            if (BitConverter.ToUInt32(data, p) == MagicRecord) { recEnd = p; break; }
        }

        int handle = expectedHandle;
        uint channel = 1;
        bool closed = true, isOuter = true, kerfEnabled = false;
        double kerfOffset = 0;
        bool hasLeadIn = false, hasLeadOut = false;
        uint leadType = 0;
        double leadPos = 0, leadAngle = 0, leadLen = 0, leadArcR = 0, overcut = 0, leadOutLen = 0;

        for (int s = offset + 16; s + 20 <= recEnd; s += 4)
        {
            if (BitConverter.ToUInt32(data, s) != MagicSection) continue;
            if ((ushort)BitConverter.ToUInt16(data, s + 16) != (ushort)'S') continue;
            int nameLen = BitConverter.ToUInt16(data, s + 18);
            if (nameLen <= 0 || nameLen > 32 || s + 20 + nameLen > recEnd) continue;
            string secName = Encoding.ASCII.GetString(data, s + 20, nameLen);
            int secLen = (int)BitConverter.ToUInt32(data, s + 8);
            int secEnd = recEnd;
            int eStart = ((s + 20 + nameLen + 3) / 4) * 4;
            for (int e = eStart; e + 4 <= recEnd; e += 4)
            {
                if (BitConverter.ToUInt32(data, e) == MagicSecEnd) { secEnd = e; break; }
            }
            int tagPadded = ((nameLen + 4 + 7) / 8) * 8;
            // CypCut packs Curve with a 12-byte tag (4-byte aligned, secLen=68) right after a 92-byte LeadOut section
            if (secName == "Curve" && secLen == 68 && secEnd - (s + 16 + 12) == 36)
                tagPadded = 12;
            int payload = s + 16 + tagPadded;
            int pLen = secEnd - payload;

            if (secName == "Object" && pLen >= 4)
            {
                handle = (int)BitConverter.ToUInt32(data, payload);
            }
            else if (secName == "Shape" && pLen >= 36)
            {
                channel = BitConverter.ToUInt32(data, payload);
                closed = BitConverter.ToUInt32(data, payload + 32) != 0;
            }
            else if (secName == "LeadParam" && pLen >= 52)
            {
                uint side = BitConverter.ToUInt32(data, payload);
                if (side == 0)
                {
                    hasLeadIn = true;
                    leadType = BitConverter.ToUInt32(data, payload + 4);
                    leadPos = BitConverter.ToDouble(data, payload + 20);
                    leadAngle = BitConverter.ToDouble(data, payload + 28);
                    leadLen = BitConverter.ToDouble(data, payload + 36);
                    if (pLen >= 52) leadArcR = BitConverter.ToDouble(data, payload + 44);
                    if (pLen >= 60) overcut = BitConverter.ToDouble(data, payload + 52);
                }
                else if (side == 1)
                {
                    hasLeadOut = true;
                    if (pLen >= 44) leadOutLen = BitConverter.ToDouble(data, payload + 36);
                }
            }
            else if (secName == "Curve" && pLen >= 28)
            {
                isOuter = BitConverter.ToUInt32(data, payload) != 0;
                uint curveClosed = BitConverter.ToUInt32(data, payload + 8);
                closed = curveClosed != 0;
                if (pLen >= 36)
                {
                    kerfEnabled = BitConverter.ToUInt32(data, payload + 12) != 0;
                    kerfOffset = BitConverter.ToDouble(data, payload + 16);
                }
            }
        }

        return new ShapeBinMeta(
            handle, channel, closed, isOuter, kerfEnabled, kerfOffset,
            hasLeadIn, leadType, leadPos, leadAngle, leadLen, leadArcR, overcut,
            hasLeadOut, leadOutLen);
    }

    private static IReadOnlyList<DxfElement> DecodeGeometryRecord(
        byte[] data, int offset, string xmlClass, string layer, bool metaClosed)
    {
        if (offset < 0 || offset + 24 > data.Length || BitConverter.ToUInt32(data, offset) != MagicRecord)
            throw new InvalidDataException($"Повреждённая запись Geometry2D по адресу {offset}.");

        int recEnd = data.Length;
        for (int p = offset + 24; p + 4 <= data.Length; p += 4)
        {
            if (BitConverter.ToUInt32(data, p) == MagicRecord) { recEnd = p; break; }
        }

        for (int s = offset + 16; s + 20 <= recEnd; s += 4)
        {
            if (BitConverter.ToUInt32(data, s) != MagicSection) continue;
            if ((ushort)BitConverter.ToUInt16(data, s + 16) != (ushort)'S') continue;
            int nameLen = BitConverter.ToUInt16(data, s + 18);
            if (nameLen <= 0 || nameLen > 32 || s + 20 + nameLen > recEnd) continue;
            string secName = Encoding.ASCII.GetString(data, s + 20, nameLen);
            int tagPadded = ((nameLen + 4 + 7) / 8) * 8;
            int payload = s + 16 + tagPadded;

            if (secName == "Circle" && payload + 28 <= recEnd)
            {
                double cx = BitConverter.ToDouble(data, payload + 4);
                double cy = BitConverter.ToDouble(data, payload + 12);
                double r = Math.Abs(BitConverter.ToDouble(data, payload + 20));
                if (r > 1e-5)
                    return new[] { new DxfElement(ElementKind.Circle, layer, cx, cy, Radius: r) };
                return Array.Empty<DxfElement>();
            }

            if (secName == "LwPolyline" && payload + 16 <= recEnd)
            {
                uint polyFlags = BitConverter.ToUInt32(data, payload + 8);
                uint count = BitConverter.ToUInt32(data, payload + 12);
                if (count < 2 || count > 100000) return Array.Empty<DxfElement>();
                var pts = new List<(double X, double Y, double Bulge)>((int)count);
                int cur = payload + 16;
                for (uint i = 0; i < count && cur + 32 <= recEnd; i++)
                {
                    double x = BitConverter.ToDouble(data, cur + 4);
                    double y = BitConverter.ToDouble(data, cur + 12);
                    double bulge = BitConverter.ToDouble(data, cur + 20);
                    pts.Add((x, y, bulge));
                    cur += 32;
                }
                bool isClosed = metaClosed || (polyFlags != 0);
                return PolyPointsToDxfElements(pts, isClosed, layer);
            }
        }

        _ = xmlClass;
        return Array.Empty<DxfElement>();
    }

    internal static List<DxfElement> PolyPointsToDxfElements(
        IReadOnlyList<(double X, double Y, double Bulge)> pts, bool closed, string layer)
    {
        var list = new List<DxfElement>();
        if (pts.Count < 2) return list;
        int segCount = closed ? pts.Count : pts.Count - 1;
        for (int i = 0; i < segCount; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double chord = Math.Sqrt(dx * dx + dy * dy);
            if (chord <= 1e-6) continue;

            if (Math.Abs(a.Bulge) <= 1e-6)
            {
                list.Add(new DxfElement(ElementKind.Line, layer, a.X, a.Y, b.X, b.Y));
            }
            else
            {
                double sweepRad = 4.0 * Math.Atan(a.Bulge);
                double radius = chord / (2.0 * Math.Sin(Math.Abs(sweepRad) * 0.5));
                double mx = (a.X + b.X) * 0.5, my = (a.Y + b.Y) * 0.5;
                double nx = -dy / chord, ny = dx / chord;
                double distToCenter = (chord * 0.5) * (1.0 - a.Bulge * a.Bulge) / (2.0 * a.Bulge);
                double cx = mx + nx * distToCenter, cy = my + ny * distToCenter;
                double startDeg = Math.Atan2(a.Y - cy, a.X - cx) * 180.0 / Math.PI;
                if (startDeg < 0) startDeg += 360.0;
                double sweepDeg = sweepRad * 180.0 / Math.PI;
                list.Add(new DxfElement(ElementKind.Arc, layer, cx, cy, Radius: radius, StartDegrees: startDeg, SweepDegrees: sweepDeg));
            }
        }
        return list;
    }

    private static DxfElement TransformInsertElement(DxfElement e, double ix, double iy, double sx, double sy, double angRad)
    {
        double cos = Math.Cos(angRad), sin = Math.Sin(angRad);
        (double X, double Y) Map(double lx, double ly)
        {
            double x1 = lx * sx, y1 = ly * sy;
            double xr = x1 * cos - y1 * sin;
            double yr = x1 * sin + y1 * cos;
            return (ix + xr, iy + yr);
        }

        double scaleAbs = Math.Abs(sx);
        bool mirrored = (sx * sy) < 0;
        double angDeg = angRad * 180.0 / Math.PI;

        if (e.Kind == ElementKind.Line)
        {
            var a = Map(e.X, e.Y);
            var b = Map(e.X2, e.Y2);
            return e with { X = a.X, Y = a.Y, X2 = b.X, Y2 = b.Y };
        }
        if (e.Kind == ElementKind.Circle)
        {
            var c = Map(e.X, e.Y);
            return e with { X = c.X, Y = c.Y, Radius = e.Radius * scaleAbs };
        }
        var ac = Map(e.X, e.Y);
        double start = mirrored ? (180.0 - e.StartDegrees + angDeg) : (e.StartDegrees + angDeg);
        double sweep = mirrored ? -e.SweepDegrees : e.SweepDegrees;
        start = ((start % 360.0) + 360.0) % 360.0;
        return e with { X = ac.X, Y = ac.Y, Radius = e.Radius * scaleAbs, StartDegrees = start, SweepDegrees = sweep };
    }

    private static DxfElement InversePortraitTransform(DxfElement e, double portraitWidthSrcH)
    {
        // Forward portrait transform was: (px, py) = (srcH - y, x) [90 deg CCW + shift].
        // Inverse transform back to landscape: x = py, y = srcH - px (-90 deg CW)!
        (double X, double Y) Inv(double px, double py) => (py, portraitWidthSrcH - px);
        if (e.Kind == ElementKind.Line)
        {
            var a = Inv(e.X, e.Y);
            var b = Inv(e.X2, e.Y2);
            return e with { X = a.X, Y = a.Y, X2 = b.X, Y2 = b.Y };
        }
        if (e.Kind == ElementKind.Circle)
        {
            var c = Inv(e.X, e.Y);
            return e with { X = c.X, Y = c.Y };
        }
        var ac = Inv(e.X, e.Y);
        double start = ((e.StartDegrees - 90.0) % 360.0 + 360.0) % 360.0;
        return e with { X = ac.X, Y = ac.Y, StartDegrees = start };
    }

    private static DxfElement TranslateElement(DxfElement e, double dx, double dy) =>
        e.Kind == ElementKind.Line
            ? e with { X = e.X + dx, Y = e.Y + dy, X2 = e.X2 + dx, Y2 = e.Y2 + dy }
            : e with { X = e.X + dx, Y = e.Y + dy };

    private static bool GeometriesMatchAtAngle(PartDefinition candidate, double angleDeg, IReadOnlyList<DxfElement> targetLocal)
    {
        var rotBounds = PlacementGeometry.RotatedCutBounds(candidate, angleDeg, false);
        var trans = candidate.Geometry.Elements
            .Select(e => PlacementGeometry.Transform(e, angleDeg, false))
            .Select(e => TranslateElement(e, -rotBounds.MinX, -rotBounds.MinY))
            .ToList();
        if (trans.Count != targetLocal.Count) return false;
        var used = new bool[targetLocal.Count];
        foreach (var a in trans)
        {
            bool matched = false;
            for (int j = 0; j < targetLocal.Count; j++)
            {
                if (used[j] || targetLocal[j].Kind != a.Kind || targetLocal[j].Layer != a.Layer) continue;
                if (ElementsEquivalent(a, targetLocal[j])) { used[j] = true; matched = true; break; }
            }
            if (!matched) return false;
        }
        return true;
    }

    private static bool ElementsEquivalent(DxfElement a, DxfElement b)
    {
        const double tol = 0.08;
        if (a.Kind == ElementKind.Line)
        {
            bool direct = Math.Abs(a.X - b.X) <= tol && Math.Abs(a.Y - b.Y) <= tol && Math.Abs(a.X2 - b.X2) <= tol && Math.Abs(a.Y2 - b.Y2) <= tol;
            bool rev = Math.Abs(a.X - b.X2) <= tol && Math.Abs(a.Y - b.Y2) <= tol && Math.Abs(a.X2 - b.X) <= tol && Math.Abs(a.Y2 - b.Y) <= tol;
            return direct || rev;
        }
        if (a.Kind == ElementKind.Circle)
            return Math.Abs(a.X - b.X) <= tol && Math.Abs(a.Y - b.Y) <= tol && Math.Abs(a.Radius - b.Radius) <= tol;
        return Math.Abs(a.X - b.X) <= tol && Math.Abs(a.Y - b.Y) <= tol && Math.Abs(a.Radius - b.Radius) <= tol &&
               Math.Abs(Math.Abs(a.SweepDegrees) - Math.Abs(b.SweepDegrees)) <= 0.5;
    }

    private static double ElementLen(DxfElement e) => e.Kind switch
    {
        ElementKind.Line => Math.Sqrt((e.X2 - e.X) * (e.X2 - e.X) + (e.Y2 - e.Y) * (e.Y2 - e.Y)),
        ElementKind.Circle => 2 * Math.PI * Math.Abs(e.Radius),
        ElementKind.Arc => Math.Abs(e.Radius * e.SweepDegrees * Math.PI / 180.0),
        _ => 0
    };

    private static string MapChannelToLayer(uint channel, string? xmlLayer)
    {
        if (!string.IsNullOrWhiteSpace(xmlLayer) && xmlLayer.Equals("ENGRAVE", StringComparison.OrdinalIgnoreCase))
            return "ENGRAVE";
        if (channel >= 2 && channel <= 15)
            return "ENGRAVE";
        return "CUT";
    }

    private static ZipArchiveEntry? FindEntry(ZipArchive zip, string relativePath)
    {
        string norm = relativePath.Replace('\\', '/');
        return zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').Equals(norm, StringComparison.OrdinalIgnoreCase));
    }

    private static XDocument LoadXml(ZipArchiveEntry entry)
    {
        using var s = entry.Open();
        return XDocument.Load(s);
    }

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        using var s = entry.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static int ParseInt(string? s, int def) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : def;

    private static long ParseLong(string? s, long def) =>
        long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : def;

    private static double ParseDouble(string? s, double def)
    {
        if (string.IsNullOrWhiteSpace(s)) return def;
        return double.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : def;
    }
}

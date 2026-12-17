using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Consysto.FlatPattern.Geometry;
using Consysto.Nesting.Core;
using Consysto.Shared;

namespace Consysto.Nesting.Desktop;

internal sealed record KitFillUiSnapshot(
    string Mode,
    int TargetSheets,
    int MaxKits,
    int AppliedKits,
    int? RequestedMaxKits,
    int AppliedBaseTotalQty,
    IReadOnlyDictionary<PartDefinition, int> BaseQuantities)
{
    public static KitFillUiSnapshot Default { get; } = new(
        "standard", 1, 0, 0, null, 0,
        new Dictionary<PartDefinition, int>(ReferenceEqualityComparer.Instance));
}

internal sealed record McpUiSnapshot(
    bool Enabled,
    bool AllowDirectControl,
    bool Running,
    string PipeName,
    string ServerPath,
    bool ServerFound);

/// <summary>
/// Builds cached vector SVG paths and JSON snapshots for the Caramel WebView2 workspace.
/// Geometry math stays strictly anchored to PlacementGeometry so canvas coordinates match C# validation 1:1.
/// </summary>
internal sealed class NestingWebState
{
    public KitFillUiSnapshot KitFillState { get; set; } = KitFillUiSnapshot.Default;
    public McpUiSnapshot McpState { get; set; } = new(true, false, false, "", "", false);
    public bool ViewingProposal { get; set; }
    public bool AutoGapMarginManual { get; set; }
    public IReadOnlyDictionary<string, StockGroupConfig>? StockConfigs { get; set; }
    public const int MaxVariantsPerPart = 64;
    public const int MaxLabelsPerPart = 64;
    public const int MaxSentVariantKeys = 512;

    public sealed record VariantPaths(string Key, string CutPath, string CutFillPath, string EngPath, string NumPath, double WidthMm, double HeightMm);
    private sealed record PartSvgCache(string ViewBox, string CutSvgPath, string EngSvgPath, double MaterialAreaMm2);

    private sealed class BoundedEntryCache<TKey, TValue> where TKey : notnull
    {
        private readonly int capacity;
        private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> map;
        private readonly LinkedList<(TKey Key, TValue Value)> order = new();

        public BoundedEntryCache(int capacity)
        {
            this.capacity = Math.Max(1, capacity);
            map = new Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>>();
        }

        public int Count => map.Count;

        public bool TryGet(TKey key, out TValue value)
        {
            if (map.TryGetValue(key, out var node))
            {
                if (!ReferenceEquals(node, order.First))
                {
                    order.Remove(node);
                    order.AddFirst(node);
                }
                value = node.Value.Value;
                return true;
            }
            value = default!;
            return false;
        }

        public void Set(TKey key, TValue value, out bool evicted, out TValue evictedValue)
        {
            evicted = false;
            evictedValue = default!;

            if (map.TryGetValue(key, out var existing))
            {
                existing.Value = (key, value);
                if (!ReferenceEquals(existing, order.First))
                {
                    order.Remove(existing);
                    order.AddFirst(existing);
                }
                return;
            }

            if (map.Count >= capacity && order.Last != null)
            {
                var lru = order.Last;
                order.RemoveLast();
                map.Remove(lru.Value.Key);
                evicted = true;
                evictedValue = lru.Value.Value;
            }

            var node = new LinkedListNode<(TKey Key, TValue Value)>((key, value));
            order.AddFirst(node);
            map[key] = node;
        }

        public void Clear()
        {
            map.Clear();
            order.Clear();
        }
    }

    private readonly ConditionalWeakTable<PartDefinition, PartSvgCache> partSvgCache = new();
    private readonly ConditionalWeakTable<PartDefinition, BoundedEntryCache<(long Angle100, bool Mirrored), VariantPaths>> variantCache = new();
    private readonly ConditionalWeakTable<PartDefinition, BoundedEntryCache<(long Angle100, bool Mirrored, int Num, long Min10, long H10), (PlacementEngravingInfo Info, string Path)>> labelSvgCache = new();
    private readonly HashSet<string> sentVariantKeys = new(StringComparer.Ordinal);
    private bool clearVariantsPending = true;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public void ResetSentVariants()
    {
        sentVariantKeys.Clear();
        clearVariantsPending = true;
    }

    public void ClearPartCaches(PartDefinition part)
    {
        partSvgCache.Remove(part);
        variantCache.Remove(part);
        labelSvgCache.Remove(part);
        string prefix = $"{RuntimeHelpers.GetHashCode(part)}_";
        sentVariantKeys.RemoveWhere(k => k.StartsWith(prefix, StringComparison.Ordinal));
    }

    public void ClearAllCaches()
    {
        partSvgCache.Clear();
        variantCache.Clear();
        labelSvgCache.Clear();
        ResetSentVariants();
    }

    internal (int Variants, int Labels) GetCacheCountsForPart(PartDefinition part)
    {
        int variants = variantCache.TryGetValue(part, out var vc) ? vc.Count : 0;
        int labels = labelSvgCache.TryGetValue(part, out var lc) ? lc.Count : 0;
        return (variants, labels);
    }

    internal int SentVariantKeyCount => sentVariantKeys.Count;

    public object BuildStatePayload(
        LayoutSession session,
        LayoutWorkspace workspace,
        LayoutEditorView editor,
        UiSettings uiSettings,
        IReadOnlyList<PartDefinition> parts,
        IReadOnlyList<Dictionary<string, LayerOperation>> layerMaps,
        NestingResult? shownLayout,
        int activeSheet,
        NestingOptions currentOptions,
        int rotationStepDeg,
        int effortIndex,
        bool busy,
        bool isSingleSheetBusy,
        string statusText,
        string progressStage,
        string progressElapsed,
        string progressLimit,
        bool fitRequest,
        bool fitSelectionRequest)
    {
        var partRefMap = new Dictionary<PartDefinition, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < parts.Count; i++) partRefMap[parts[i]] = i;

        var sheetCountsByPart = new Dictionary<int, List<string>>();
        if (shownLayout != null)
        {
            for (int si = 0; si < shownLayout.Sheets.Count; si++)
            {
                var groups = shownLayout.Sheets[si].Placements
                    .Select((p, _) => partRefMap.TryGetValue(p.Part, out int idx) ? idx : -1)
                    .Where(idx => idx >= 0)
                    .GroupBy(idx => idx);
                foreach (var g in groups)
                {
                    if (!sheetCountsByPart.TryGetValue(g.Key, out var list))
                    {
                        list = new List<string>();
                        sheetCountsByPart[g.Key] = list;
                    }
                    list.Add(AppLoc.T($"Л{si + 1}: {g.Count()}", $"S{si + 1}: {g.Count()}"));
                }
            }
        }

        var numOpts = uiSettings.ToNumberingOptions();
        var numberMap = PartNumberEngraver.BuildNumberMap(parts, shownLayout);

        var partsDto = new object[parts.Count];
        for (int i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            var svg = GetOrBuildPartSvg(p);
            var col = PartPalette.ColorForIndex(i);
            sheetCountsByPart.TryGetValue(i, out var placedSummary);
            bool hasMultiLayer = i < layerMaps.Count && layerMaps[i].Count > 1;
            int num = numberMap[p];
            string engState = "disabled";
            if (numOpts.Enabled)
            {
                var lbl = GetOrBuildLabelSvg(p, 0, false, num, numOpts).Info;
                engState = lbl.State switch
                {
                    PartEngravingState.Applied => "applied",
                    PartEngravingState.SkippedTooSmall => "tooSmall",
                    PartEngravingState.SkippedNoSpace => "noSpace",
                    _ => "disabled"
                };
            }
            partsDto[i] = new
            {
                index = i,
                number = num,
                engraveStatus = engState,
                name = p.Name,
                width = Math.Round(p.Bounds.Width, 2),
                height = Math.Round(p.Bounds.Height, 2),
                qty = p.Quantity,
                kitBaseQty = KitFillState.AppliedKits > 0 && KitFillState.BaseQuantities.TryGetValue(p, out int bq) ? bq : p.Quantity,
                allowMirror = p.AllowAutoMirror,
                material = p.Material,
                thickness = Math.Round(p.ThicknessMm, 3),
                bendCount = p.BendCount,
                hasEngrave = !string.IsNullOrEmpty(svg.EngSvgPath),
                hasMultiLayer,
                svgViewBox = svg.ViewBox,
                cutSvgPath = svg.CutSvgPath,
                engSvgPath = svg.EngSvgPath,
                color = $"rgb({col.R},{col.G},{col.B})",
                fillColor = $"rgba({col.R},{col.G},{col.B},0.22)",
                onSheets = placedSummary != null ? string.Join(", ", placedSummary) : ""
            };
        }

        int safeActiveSheet = shownLayout != null && shownLayout.Sheets.Count > 0
            ? Math.Clamp(activeSheet, 0, shownLayout.Sheets.Count - 1)
            : 0;

        var usedVariants = new Dictionary<string, VariantPaths>();
        var sheetsDto = new List<object>();
        double totalMatArea = 0;
        double largestRemnantMm2 = 0;
        double longestEdgeMm = 0;
        string occupiedFootprint = "";

        var pending = workspace.Pending;
        var changedSet = pending != null
            ? LayoutWorkspace.ChangedIds(session.Layout, pending.Layout).ToHashSet()
            : new HashSet<Guid>();
        bool viewingProposal = ViewingProposal && pending != null;

        var problemSet = viewingProposal ? new HashSet<int>() : editor.ProblemIndices.ToHashSet();
        var conflictSet = viewingProposal ? new HashSet<int>() : editor.ConflictIndices.ToHashSet();
        var selectedSet = viewingProposal ? new HashSet<int>() : editor.SelectedIndices.ToHashSet();
        bool allSheetsValid = true;

        if (shownLayout != null)
        {
            largestRemnantMm2 = 0;
            longestEdgeMm = 0;
            double sheetArea = Math.Max(1.0, shownLayout.OptionsFor(0).SheetWidthMm * shownLayout.OptionsFor(0).SheetHeightMm);

            var footprints = new List<string>();
            for (int si = 0; si < shownLayout.Sheets.Count; si++)
            {
                var sh = shownLayout.Sheets[si];
                var shOpts = shownLayout.OptionsFor(sh);
                double shArea = Math.Max(1.0, shOpts.SheetWidthMm * shOpts.SheetHeightMm);
                double shMat = 0;
                double highX = 0, highY = 0;
                var plDtos = new List<object>(sh.Placements.Count);

                for (int pi = 0; pi < sh.Placements.Count; pi++)
                {
                    var pl = sh.Placements[pi];
                    var baseVariant = GetOrBuildVariant(pl.Part, pl.RotationDegrees, pl.Mirrored);
                    int pNum = numberMap.TryGetValue(pl.Part, out int pn) ? pn : 0;
                    string numPath = "";
                    string variantKey = baseVariant.Key;
                    if (numOpts.Enabled && pNum > 0)
                    {
                        var lblEntry = GetOrBuildLabelSvg(pl.Part, pl.RotationDegrees, pl.Mirrored, pNum, numOpts);
                        numPath = lblEntry.Path;
                        variantKey = $"{baseVariant.Key}_n{pNum}_{(long)Math.Round(numOpts.MinSideMm * 10)}_{(long)Math.Round(numOpts.TextHeightMm * 10)}";
                    }
                    usedVariants[variantKey] = baseVariant with { Key = variantKey, NumPath = numPath };

                    var pCache = GetOrBuildPartSvg(pl.Part);
                    shMat += pCache.MaterialAreaMm2;
                    totalMatArea += pCache.MaterialAreaMm2;

                    var b = PlacementGeometry.PlacedCutBounds(pl);
                    if (b.MaxX > highX) highX = b.MaxX;
                    if (b.MaxY > highY) highY = b.MaxY;

                    bool isActiveSheet = si == safeActiveSheet;
                    int pIdx = partRefMap.TryGetValue(pl.Part, out int foundIdx) ? foundIdx : -1;
                    plDtos.Add(new
                    {
                        index = pi,
                        cutOrder = pi + 1,
                        groupId = pl.GroupId?.ToString("D") ?? "",
                        partIndex = pIdx,
                        instance = pl.Instance,
                        name = pl.Part.Name,
                        x = Math.Round(pl.OriginX, 4),
                        y = Math.Round(pl.OriginY, 4),
                        rot = Math.Round(pl.RotationDegrees, 2),
                        mirrored = pl.Mirrored,
                        variant = variantKey,
                        minX = Math.Round(b.MinX, 3),
                        minY = Math.Round(b.MinY, 3),
                        maxX = Math.Round(b.MaxX, 3),
                        maxY = Math.Round(b.MaxY, 3),
                        selected = isActiveSheet && selectedSet.Contains(pi),
                        problem = isActiveSheet && problemSet.Contains(pi),
                        conflict = isActiveSheet && conflictSet.Contains(pi),
                        proposalChanged = viewingProposal && changedSet.Contains(pl.Id)
                    });
                }

                if (sh.Placements.Count > 0)
                    footprints.Add($"{highX:0.#}×{highY:0.#}");
                var remnantRects = ProductionAnalysis.FindRectangularRemnants(sh, shOpts, uiSettings.KerfAllowanceMm, uiSettings.MinimumRemnantDimensionMm);
                double shCleanMm2 = remnantRects.Sum(x => x.AreaMm2);
                if (remnantRects.Count > 0)
                {
                    largestRemnantMm2 = Math.Max(largestRemnantMm2, remnantRects.Max(x => x.AreaMm2));
                    longestEdgeMm = Math.Max(longestEdgeMm, remnantRects.Max(x => Math.Max(x.WidthMm, x.HeightMm)));
                }

                double sheetH = shOpts.SheetHeightMm;
                var graphicsDto = sh.Graphics.Select(g =>
                {
                    var b = SheetGraphicGeometry.GetBounds(g);
                    string path = BuildSvgPath(
                        SheetGraphicGeometry.ToDxfElements(g),
                        x => x,
                        y => sheetH - y,
                        chainForFill: g.Kind is GraphicShapeKind.Rectangle or GraphicShapeKind.Circle);
                    return new
                    {
                        id = g.Id.ToString("D"),
                        kind = g.Kind.ToString(),
                        layer = g.Layer,
                        x1 = Math.Round(g.X1, 3),
                        y1 = Math.Round(g.Y1, 3),
                        x2 = Math.Round(g.X2, 3),
                        y2 = Math.Round(g.Y2, 3),
                        text = g.Text ?? "",
                        cornerRadius = Math.Round(g.CornerRadius, 3),
                        arcSweep = Math.Round(g.ArcSweepDegrees, 3),
                        minX = Math.Round(b.MinX, 3),
                        minY = Math.Round(b.MinY, 3),
                        maxX = Math.Round(b.MaxX, 3),
                        maxY = Math.Round(b.MaxY, 3),
                        svgPath = path
                    };
                }).ToArray();

                bool shValid = LayoutSafety.Validate(shownLayout, si, out var shErr);
                allSheetsValid &= shValid;
                sheetsDto.Add(new
                {
                    index = si,
                    count = sh.Placements.Count,
                    graphicsCount = sh.Graphics.Count,
                    thicknessMm = Math.Round(sh.ThicknessMm, 3),
                    material = sh.Material ?? "",
                    sheetWidth = shOpts.SheetWidthMm,
                    sheetHeight = shOpts.SheetHeightMm,
                    sheetGap = shOpts.GapMm,
                    sheetMargin = shOpts.MarginMm,
                    utilization = Math.Round(shMat / shArea * 100.0, 1),
                    valid = shValid,
                    error = shValid ? "" : (shErr ?? AppLoc.T("Наложение или выход за край", "Overlap or out of sheet bounds")),
                    occupiedW = Math.Round(highX, 0),
                    occupiedH = Math.Round(highY, 0),
                    cleanRemnantMm2 = Math.Round(shCleanMm2, 0),
                    remnantRightMm = 0,
                    remnantTopMm = 0,
                    remnants = remnantRects.Select(x => new { number = x.Number, x = Math.Round(x.X, 2), y = Math.Round(x.Y, 2), width = Math.Round(x.WidthMm, 2), height = Math.Round(x.HeightMm, 2), area = Math.Round(x.AreaMm2, 0), label = AppLoc.T($"№{x.Number} · {Math.Round(x.WidthMm):0} × {Math.Round(x.HeightMm):0}", $"#{x.Number} · {Math.Round(x.WidthMm):0} × {Math.Round(x.HeightMm):0}") }).ToArray(),
                    placements = plDtos,
                    graphics = graphicsDto
                });
            }
            occupiedFootprint = string.Join("; ", footprints);
        }

        int totalQty = parts.Sum(p => p.Quantity);
        int nonEmptySheets = shownLayout?.Sheets.Count(s => s.Placements.Count > 0) ?? 0;
        double denomArea = shownLayout != null && nonEmptySheets > 0
            ? shownLayout.Sheets.Where(s => s.Placements.Count > 0).Sum(s =>
            {
                var so = shownLayout.OptionsFor(s);
                return so.SheetWidthMm * so.SheetHeightMm;
            })
            : Math.Max(1.0, currentOptions.SheetWidthMm * currentOptions.SheetHeightMm);
        double totalUtil = shownLayout != null ? Math.Round(totalMatArea / Math.Max(1.0, denomArea) * 100.0, 1) : 0.0;

        bool canExport = !busy && shownLayout != null && !editor.HasPendingCut &&
            shownLayout.TotalCount == totalQty &&
            shownLayout.Sheets.Any(s => s.Placements.Count > 0 || s.Graphics.Count > 0) &&
            allSheetsValid;

        bool collectEdges = !busy && shownLayout != null && safeActiveSheet >= 0 && safeActiveSheet < shownLayout.Sheets.Count;
        var outerCutEdgeKeys = new HashSet<(int PlacementIndex, long X1, long Y1, long X2, long Y2)>();
        var camPreviewDto = BuildActiveCamPreview(shownLayout, safeActiveSheet, uiSettings, outerCutEdgeKeys);
        int rawActiveElems = collectEdges
            ? shownLayout!.Sheets[safeActiveSheet].Placements.Sum(p => p.Part.Geometry.Elements.Count)
            : 0;
        var activeEdgesDto = collectEdges
            ? CadGeometryOps.CollectSheetEdges(shownLayout!.Sheets[safeActiveSheet])
                .Where(e => rawActiveElems <= 15000 || e.Kind != ElementKind.Line ||
                    ((e.X2 - e.X1) * (e.X2 - e.X1) + (e.Y2 - e.Y1) * (e.Y2 - e.Y1)) >= 1.0)
                .Take(12000)
                .Select(e => new
                {
                    isG = e.Target.IsGraphic,
                    gid = e.Target.IsGraphic ? e.Target.GraphicId.ToString("D") : "",
                    pi = e.Target.PlacementIndex,
                    ei = e.Target.ElementIndex,
                    si = e.Target.SubIndex,
                    k = e.Kind == ElementKind.Line ? "L" : (e.Kind == ElementKind.Circle ? "C" : "A"),
                    layer = e.Layer,
                    outer = e.Kind == ElementKind.Line && e.Layer == "CUT" && e.Target.PlacementIndex >= 0 &&
                        outerCutEdgeKeys.Contains(MakeOuterCutEdgeKey(e.Target.PlacementIndex, e.X1, e.Y1, e.X2, e.Y2)),
                    x1 = Math.Round(e.X1, 4),
                    y1 = Math.Round(e.Y1, 4),
                    x2 = Math.Round(e.X2, 4),
                    y2 = Math.Round(e.Y2, 4),
                    r = Math.Round(e.Radius, 4),
                    s = Math.Round(e.StartDegrees, 4),
                    sw = Math.Round(e.SweepDegrees, 4)
                })
                .ToArray()
            : Array.Empty<object>();

        object? proposalDto = null;
        if (pending != null)
        {
            var shownProp = LayoutSnapshot.Proposal(pending);
            var curEval = LayoutSnapshot.Evaluate(session);
            proposalDto = new
            {
                sheets = pending.Layout.Sheets.Count,
                currentSheets = session.Layout?.Sheets.Count ?? 0,
                parts = pending.Layout.TotalCount,
                utilization = Math.Round(shownProp.Evaluation?.UtilizationPercent ?? 0, 2),
                currentUtilization = Math.Round(curEval?.UtilizationPercent ?? 0, 2),
                remnantMm2 = Math.Round(shownProp.Evaluation?.LargestCleanEdgeRemnantMm2 ?? 0, 0),
                currentRemnantMm2 = Math.Round(curEval?.LargestCleanEdgeRemnantMm2 ?? 0, 0),
                changedCount = changedSet.Count,
                note = pending.Note ?? "",
                viewingProposal = viewingProposal
            };
        }

        var cadList = CadDiscovery.Scan().Select(c => new
        {
            vendor = c.Vendor,
            status = c.Status,
            products = c.InstalledProducts
        }).ToArray();

        if (sentVariantKeys.Count + usedVariants.Count > MaxSentVariantKeys)
            ResetSentVariants();

        bool clearVariantsFlag = clearVariantsPending;
        clearVariantsPending = false;
        var deltaVariants = new List<object>(usedVariants.Count);
        foreach (var v in usedVariants.Values)
        {
            if (!sentVariantKeys.Add(v.Key)) continue;
            deltaVariants.Add(new
            {
                key = v.Key,
                cut = v.CutPath,
                cutFill = v.CutFillPath,
                eng = v.EngPath,
                num = v.NumPath,
                w = Math.Round(v.WidthMm, 3),
                h = Math.Round(v.HeightMm, 3)
            });
        }

        var activeSheetOpts = shownLayout != null
            ? shownLayout.OptionsFor(safeActiveSheet)
            : currentOptions;

        var unresolvedDto = parts
            .Select((p, idx) => (Part: p, Index: idx))
            .Where(x => MainForm.IsUnspecifiedMaterial(x.Part.Material) || x.Part.ThicknessMm <= 0)
            .Select(x =>
            {
                var svg = GetOrBuildPartSvg(x.Part);
                return new
                {
                    index = x.Index,
                    name = x.Part.Name,
                    width = Math.Round(x.Part.Bounds.Width, 2),
                    height = Math.Round(x.Part.Bounds.Height, 2),
                    qty = x.Part.Quantity,
                    material = MainForm.IsUnspecifiedMaterial(x.Part.Material) ? "" : x.Part.Material,
                    thickness = Math.Round(x.Part.ThicknessMm, 3),
                    missingMaterial = MainForm.IsUnspecifiedMaterial(x.Part.Material),
                    missingThickness = x.Part.ThicknessMm <= 0,
                    svgViewBox = svg.ViewBox,
                    cutSvgPath = svg.CutSvgPath
                };
            })
            .ToArray();

        var stockGroupsDto = parts
            .Where(p => !MainForm.IsUnspecifiedMaterial(p.Material) && p.ThicknessMm > 0)
            .GroupBy(p => StockGroupConfig.MakeKey(p.Material, p.ThicknessMm), StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var first = g.First();
                StockGroupConfig? cfg = null;
                StockConfigs?.TryGetValue(g.Key, out cfg);
                var (recGap, recMargin) = LaserGapMarginRecommendations.Recommend(first.ThicknessMm);
                return new
                {
                    key = g.Key,
                    material = cfg?.Material ?? first.Material,
                    thicknessMm = Math.Round(first.ThicknessMm, 3),
                    partCount = g.Count(),
                    totalQty = g.Sum(x => x.Quantity),
                    width = cfg?.WidthMm ?? currentOptions.SheetWidthMm,
                    height = cfg?.HeightMm ?? currentOptions.SheetHeightMm,
                    gap = cfg?.GapMm ?? (uiSettings.AutoGapMarginByThickness ? recGap : currentOptions.GapMm),
                    margin = cfg?.MarginMm ?? (uiSettings.AutoGapMarginByThickness ? recMargin : currentOptions.MarginMm),
                    autoGapMargin = cfg?.AutoGapMargin ?? uiSettings.AutoGapMarginByThickness,
                    rotationStep = cfg?.RotationStepDeg ?? rotationStepDeg,
                    corner = (cfg?.Corner ?? uiSettings.DefaultPackingCorner).ToString()
                };
            })
            .OrderBy(x => x.thicknessMm)
            .ThenBy(x => x.material, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new
        {
            type = "state",
            version = typeof(NestingWebState).Assembly.GetName().Version?.ToString(3) ?? "0.1.57",
            busy,
            isSingleSheetBusy,
            statusText,
            progress = new { stage = progressStage, elapsed = progressElapsed, limit = progressLimit },
            fitRequest,
            fitSelectionRequest,
            parts = partsDto,
            unresolvedParts = unresolvedDto,
            stockGroups = stockGroupsDto,
            totalPartsCount = parts.Count,
            totalQty,
            options = new
            {
                width = currentOptions.SheetWidthMm,
                height = currentOptions.SheetHeightMm,
                gap = currentOptions.GapMm,
                margin = currentOptions.MarginMm,
                rotationStep = rotationStepDeg,
                effortIndex,
                colorByPart = uiSettings.ColorByPart,
                cornerPreference = uiSettings.DefaultPackingCorner.ToString(),
                themeMode = uiSettings.ThemeMode,
                language = uiSettings.Language,
                resolvedLang = AppLoc.ResolvedCode,
                palette = CaramelUi.Palette,
                mergeOnImport = uiSettings.MergeIdenticalPartsOnImport,
                mergeAllLayers = uiSettings.MergeAllDxfLayersToCut,
                softDxfImport = uiSettings.SoftDxfImport,
                autoParseFileNames = uiSettings.AutoParseFileNames,
                fileNameTemplates = uiSettings.FileNameTemplates,
                fileNameTemplateCatalog = FileNameMetadataParser.BuiltInTemplateCatalog.Select(x => new
                {
                    template = x.Template,
                    descRu = x.DescriptionRu,
                    descEn = x.DescriptionEn,
                    example = x.Example
                }).ToArray(),
                stitchTol = uiSettings.ContourStitchToleranceMm,
                dupTol = uiSettings.DuplicateGeometryToleranceMm,
                leftPanelWidthPx = uiSettings.LeftPanelWidthPx,
                rightPanelWidthPx = uiSettings.RightPanelWidthPx,
                defaultMaterial = uiSettings.DefaultMaterial,
                materialOptions = BuildMaterialOptions(uiSettings),
                autoGapMargin = uiSettings.AutoGapMarginByThickness,
                autoGapMarginManual = AutoGapMarginManual,
                detectedThicknessMm = Math.Round(LaserGapMarginRecommendations.ResolveDominantThicknessMm(parts, shownLayout, safeActiveSheet), 3),
                autoGapMarginRules = LaserGapMarginRecommendations.Rules.Select(r => new
                {
                    maxThickness = double.IsInfinity(r.MaxThicknessMm) ? 9999.0 : r.MaxThicknessMm,
                    gap = r.GapMm,
                    margin = r.MarginMm,
                    rangeRu = r.RangeLabelRu,
                    rangeEn = r.RangeLabelEn
                }).ToArray(),
                engraveEnabled = uiSettings.EngravePartNumbers,
                engraveMinSideMm = uiSettings.EngraveMinSideMm,
                engraveTextHeightMm = uiSettings.EngraveTextHeightMm,
                lxdsRotateToPortrait = uiSettings.LxdsRotateToPortrait,
                lxdsEngraveChannelPort = uiSettings.LxdsEngraveChannelPort,
                pwj5OriginCorner = (int)uiSettings.Pwj5OriginCorner,
                showRemnants = uiSettings.ShowRemnants,
                cutRemnants = uiSettings.CutRemnants,
                minRemnantDim = uiSettings.MinimumRemnantDimensionMm,
                showGrid = uiSettings.ShowGrid,
                gridMultiple = uiSettings.GridMultiple,
                snapToGrid = uiSettings.SnapToGrid,
                snapToEdges = uiSettings.SnapToEdges,
                laserPowerKw = uiSettings.LaserPowerKw,
                assistGas = (int)uiSettings.LaserAssistGas,
                dynamicsFactor = uiSettings.CuttingDynamicsFactor,
                kitFill = new
                {
                    mode = KitFillState.Mode,
                    targetSheets = KitFillState.TargetSheets,
                    maxKits = KitFillState.MaxKits,
                    appliedKits = KitFillState.AppliedKits,
                    requestedMaxKits = KitFillState.RequestedMaxKits ?? 0,
                    appliedBaseTotalQty = KitFillState.AppliedBaseTotalQty
                },
                cam = new
                {
                    showOverlay = uiSettings.CamShowOverlay,
                    sortMode = uiSettings.CamSortMode.ToString(),
                    enableKerf = uiSettings.CamEnableKerf,
                    outerKerfMm = uiSettings.CamOuterKerfMm,
                    innerKerfMm = uiSettings.CamInnerKerfMm,
                    enableLead = uiSettings.CamEnableLead,
                    leadStyle = uiSettings.CamLeadStyle.ToString(),
                    leadLengthMm = uiSettings.CamLeadLengthMm,
                    leadAngleDeg = uiSettings.CamLeadAngleDeg,
                    circleLeadAngleDeg = uiSettings.CamCircleLeadAngleDeg,
                    leadArcRadiusMm = uiSettings.CamLeadArcRadiusMm,
                    leadOutLengthMm = uiSettings.CamLeadOutLengthMm,
                    overcutMm = uiSettings.CamOvercutMm,
                    enableMicrojoints = uiSettings.CamEnableMicrojoints,
                    microjointSizeMm = uiSettings.CamMicrojointSizeMm,
                    microjointsPerContour = uiSettings.CamMicrojointsPerContour,
                    microjointSpacingMm = uiSettings.CamMicrojointSpacingMm,
                    microjointMaxPartSizeMm = uiSettings.CamMicrojointMaxPartSizeMm,
                    exportBlocks = uiSettings.CamExportBlocks,
                    microjointLeadIn = uiSettings.CamMicrojointLeadIn
                },
                presets = uiSettings.SheetPresets.Select(p => new { name = p.Name, width = p.WidthMm, height = p.HeightMm }).ToArray()
            },
            layout = new
            {
                hasLayout = shownLayout != null,
                activeSheet = safeActiveSheet,
                sheetCount = shownLayout?.Sheets.Count ?? 0,
                placedCount = shownLayout?.TotalCount ?? 0,
                utilization = totalUtil,
                largestRemnantMm2 = Math.Round(largestRemnantMm2, 0),
                longestEdgeMm = Math.Round(longestEdgeMm, 0),
                occupiedFootprint,
                canExport,
                currentValid = editor.CurrentValid,
                reviewMode = editor.ReviewMode,
                canUndo = editor.CanUndo,
                hasClipboard = editor.HasClipboard,
                selectedCount = editor.SelectionCount,
                sheetWidth = activeSheetOpts.SheetWidthMm,
                sheetHeight = activeSheetOpts.SheetHeightMm,
                sheetGap = activeSheetOpts.GapMm,
                sheetMargin = activeSheetOpts.MarginMm
            },
            sheets = sheetsDto,
            activeEdges = activeEdgesDto,
            camPreview = camPreviewDto,
            clearVariants = clearVariantsFlag,
            variants = deltaVariants.ToArray(),
            proposal = proposalDto,
            mcp = new
            {
                enabled = McpState.Enabled,
                allowDirectControl = McpState.AllowDirectControl,
                running = McpState.Running,
                pipeName = McpState.PipeName,
                serverPath = McpState.ServerPath,
                serverFound = McpState.ServerFound
            },
            cad = cadList,
            license = new
            {
                unlocked = LicenseManager.Unlocked,
                canStartTrial = LicenseManager.CanStartTrial,
                canRelease = LicenseManager.CanRelease,
                isTrial = LicenseManager.Check.IsTrial,
                daysLeft = LicenseManager.Check.DaysLeft(DateTimeOffset.UtcNow),
                status = LicenseManager.Status.ToString(),
                badge = LicenseManager.ShortBadgeText(),
                description = LicenseManager.Describe(),
                machineId = LicenseManager.MachineId,
                owner = LicenseManager.Check.Document?.Owner ?? "",
                kind = LicenseManager.Check.Document?.Kind.ToString() ?? ""
            },
            update = new
            {
                currentVersion = AppUpdateService.CurrentVersionDisplay,
                available = AppUpdateService.LatestRelease is { } rel &&
                            rel.Version > AppUpdateService.CurrentVersion &&
                            !string.Equals(AppUpdateService.FormatVersion(rel.Version), uiSettings.SkippedUpdateVersion, StringComparison.OrdinalIgnoreCase),
                hasNewer = AppUpdateService.LatestRelease is { } rel2 && rel2.Version > AppUpdateService.CurrentVersion,
                latestVersion = AppUpdateService.LatestRelease is { } l ? AppUpdateService.FormatVersion(l.Version) : "",
                canInstall = AppUpdateService.IsInstalledCopy && AppUpdateService.LatestRelease?.Installer is not null,
                isInstalledCopy = AppUpdateService.IsInstalledCopy,
                isUpdating = AppUpdateService.IsUpdating,
                progress = AppUpdateService.UpdateProgress,
                autoCheck = uiSettings.CheckForUpdatesAutomatically,
                skippedVersion = uiSettings.SkippedUpdateVersion,
                downloadPage = AppUpdateService.LatestRelease?.Page.ToString() ?? "https://consysto.pro/downloads.html?product=nesting"
            }
        };
    }

    private static (int PlacementIndex, long X1, long Y1, long X2, long Y2) MakeOuterCutEdgeKey(
        int placementIndex, double x1, double y1, double x2, double y2)
    {
        long ax = (long)Math.Round(x1 * 10000), ay = (long)Math.Round(y1 * 10000);
        long bx = (long)Math.Round(x2 * 10000), by = (long)Math.Round(y2 * 10000);
        if (ax > bx || (ax == bx && ay > by))
        {
            (ax, bx) = (bx, ax);
            (ay, by) = (by, ay);
        }
        return (placementIndex, ax, ay, bx, by);
    }

    private static object? BuildActiveCamPreview(
        NestingResult? shownLayout, int safeActiveSheet, UiSettings uiSettings,
        HashSet<(int PlacementIndex, long X1, long Y1, long X2, long Y2)>? outerCutEdgeKeys = null)
    {
        if (shownLayout == null || safeActiveSheet < 0 || safeActiveSheet >= shownLayout.Sheets.Count)
            return null;
        var sh = shownLayout.Sheets[safeActiveSheet];
        bool anyCustomMj = sh.Placements.Any(p => p.Cam?.CustomMicrojoints is { Count: > 0 });
        if (!uiSettings.CamShowOverlay && !anyCustomMj && sh.Placements.Count == 0)
            return null;

        try
        {
            var camOpts = uiSettings.ToLaserCamOptions();
            var blocks = LaserCamEngine.PrepareSheetBlocks(sh, camOpts);
            var rapid = new List<object> { new { x = 0.0, y = 0.0 } };
            var leads = new List<object>();
            var microjoints = new List<object>();
            var paths = new List<object>();
            var kerfPaths = new List<object>();
            var coedgePlacementIndices = new HashSet<int>();

            foreach (var blk in blocks)
            {
                if (blk.Contours.Any(c => c.Layer == "CUT" && c.Coedge != CoedgeRole.None))
                {
                    foreach (int pi in blk.PlacementIndices) coedgePlacementIndices.Add(pi);
                }
                rapid.Add(new { x = Math.Round(blk.EntryX, 2), y = Math.Round(blk.EntryY, 2) });
                foreach (var c in blk.Contours)
                {
                    AppendContourPreview(c, blk.Name);
                }
            }

            if (uiSettings.ShowRemnants)
            {
                var remnants = ProductionAnalysis.FindRectangularRemnants(
                    sh, shownLayout.Options, uiSettings.KerfAllowanceMm, uiSettings.MinimumRemnantDimensionMm);
                if (remnants.Count > 0)
                {
                    double remCurX = blocks.Count > 0 ? blocks[^1].ExitX : 0;
                    double remCurY = blocks.Count > 0 ? blocks[^1].ExitY : 0;
                    var remCamOpts = camOpts with { EnableLead = false, EnableMicrojoints = false, EnableKerf = false };
                    double textH = Math.Max(8.0, uiSettings.EngraveTextHeightMm);
                    foreach (var rem in remnants)
                    {
                        var remEls = ProductionAnalysis.BuildRemnantCutElements(new[] { rem }, textH);
                        var remContours = LaserCamEngine.PrepareElementSetContours(remEls, remCamOpts, null, Math.Max(rem.WidthMm, rem.HeightMm), ref remCurX, ref remCurY);
                        if (remContours.Count == 0) continue;
                        string remLabel = AppLoc.T($"Остаток №{rem.Number}", $"Remnant #{rem.Number}");
                        var firstPts = LaserCamEngine.SampleContourPath(remContours[0]);
                        if (firstPts.Count > 0)
                            rapid.Add(new { x = Math.Round(firstPts[0].X, 2), y = Math.Round(firstPts[0].Y, 2) });
                        foreach (var rc in remContours)
                            AppendContourPreview(rc, remLabel);
                    }
                }
            }
            return new { rapid, leads, microjoints, paths, kerfPaths, coedgePlacementIndices = coedgePlacementIndices.OrderBy(i => i).ToArray() };

            void AppendContourPreview(PreparedCamContour c, string blockLabel)
            {
                object? leadObj = null;
                if (c.Lead != null && c.Lead.Style != CamLeadStyle.None)
                {
                    leadObj = new
                    {
                        px = Math.Round(c.Lead.PierceX, 2),
                        py = Math.Round(c.Lead.PierceY, 2),
                        ex = Math.Round(c.Lead.EntryX, 2),
                        ey = Math.Round(c.Lead.EntryY, 2),
                        outer = c.IsOuter,
                        pi = c.PlacementIndex,
                        ci = c.ContourIndex
                    };
                    leads.Add(leadObj);
                }
                if (c.Layer == "CUT" && c.Coedge != CoedgeRole.None && c.PlacementIndex >= 0)
                    coedgePlacementIndices.Add(c.PlacementIndex);
                if (outerCutEdgeKeys != null && c.Layer == "CUT" && c.IsClosed && c.IsOuter &&
                    c.Coedge == CoedgeRole.None && !c.IsCircle && c.PlacementIndex >= 0)
                {
                    var outerPoints = c.PolyPoints;
                    for (int oi = 0; oi < outerPoints.Count; oi++)
                    {
                        var a = outerPoints[oi];
                        var b = outerPoints[(oi + 1) % outerPoints.Count];
                        if (Math.Abs(a.Bulge) < 1e-9 &&
                            (Math.Abs(a.X - b.X) > 1e-6 || Math.Abs(a.Y - b.Y) > 1e-6))
                            outerCutEdgeKeys.Add(MakeOuterCutEdgeKey(c.PlacementIndex, a.X, a.Y, b.X, b.Y));
                    }
                }
                foreach (var mj in c.Microjoints)
                {
                    microjoints.Add(new
                    {
                        x = Math.Round(mj.WorldX, 2),
                        y = Math.Round(mj.WorldY, 2),
                        size = Math.Round(mj.SizeMm, 2)
                    });
                }
                if (c.Layer == "CUT" && c.IsClosed && c.EnableKerf && c.KerfOffsetMm > 1e-6)
                {
                    PreparedCamContour compensated;
                    if (c.IsCircle)
                    {
                        double radius = c.CircleRadius + (c.IsOuter ? c.KerfOffsetMm : -c.KerfOffsetMm);
                        compensated = c with { CircleRadius = radius, Lead = null, Microjoints = Array.Empty<ContourMicrojointSpec>() };
                    }
                    else
                    {
                        var cw = LaserCamEngine.EnsureClockwise(c.PolyPoints);
                        double signedOffset = c.IsOuter ? c.KerfOffsetMm : -c.KerfOffsetMm;
                        var offset = CoedgeCam.OffsetClosedCw(cw, signedOffset);
                        if (offset == null || offset.Count < 3) offset = cw;
                        compensated = c with { PolyPoints = offset, Lead = null, Microjoints = Array.Empty<ContourMicrojointSpec>() };
                    }
                    var compensatedPoints = LaserCamEngine.SampleContourPath(compensated);
                    if (compensatedPoints.Count >= 2)
                    {
                        var kerfFlat = new List<double>(compensatedPoints.Count * 2);
                        foreach (var pt in compensatedPoints)
                        {
                            kerfFlat.Add(Math.Round(pt.X, 2));
                            kerfFlat.Add(Math.Round(pt.Y, 2));
                        }
                        kerfPaths.Add(new { outer = c.IsOuter, closed = true, coedge = false, pts = kerfFlat });
                    }
                }

                var sampled = LaserCamEngine.SampleContourPath(c);
                if (sampled.Count >= 2)
                {
                    var flatPts = new List<double>(sampled.Count * 2);
                    foreach (var pt in sampled)
                    {
                        flatPts.Add(Math.Round(pt.X, 2));
                        flatPts.Add(Math.Round(pt.Y, 2));
                    }
                    paths.Add(new
                    {
                        kind = c.Layer == "ENGRAVE" ? "engrave" : (c.Coedge != CoedgeRole.None ? "coedge" : "cut"),
                        outer = c.IsOuter,
                        closed = c.IsClosed,
                        pi = c.PlacementIndex,
                        ci = c.ContourIndex,
                        overridden = c.IsTypeOverridden,
                        block = blockLabel,
                        pts = flatPts,
                        lead = leadObj
                    });
                }
            }
        }
        catch
        {
            return null;
        }
    }

    public object BuildLayerInspectionPayload(
        string requestId,
        DxfLayerInspection inspection,
        IReadOnlyDictionary<string, LayerOperation>? initial,
        bool isSingleFileEdit)
    {
        var bounds = GeometryBounds.Of(inspection.Source.Elements);
        double w = Math.Max(1.0, bounds.Width), h = Math.Max(1.0, bounds.Height);
        double pad = Math.Max(w, h) * 0.06;
        string viewBox = string.Format(Inv, "{0:0.###} {1:0.###} {2:0.###} {3:0.###}",
            bounds.MinX - pad, -(bounds.MaxY + pad), w + 2 * pad, h + 2 * pad);

        var layerPaths = inspection.Layers.Select(l =>
        {
            var op = initial != null && initial.TryGetValue(l.Name, out var prev) ? prev : l.Suggested;
            var els = inspection.Source.Elements
                .Where(el => string.Equals(el.Layer, l.Name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            string svgD = els.Count > 2000
                ? BuildVisualCutSvgPath(
                    els,
                    x => x,
                    y => -y,
                    Math.Clamp(Math.Max(w, h) / 2500.0, 0.08, 0.4),
                    circleGridCellMm: 0.0,
                    compactCircleBoxes: els.Count(e => e.Kind == ElementKind.Circle) > 12000)
                : BuildSvgPath(els, x => x, y => -y, chainForFill: false);
            return new
            {
                name = l.Name,
                count = l.ElementCount,
                operation = (int)op,
                svgD
            };
        }).ToArray();

        return new
        {
            type = "layerModal",
            requestId,
            fileName = Path.GetFileName(inspection.Path),
            viewBox,
            isSingleFileEdit,
            layers = layerPaths
        };
    }

    private PartSvgCache GetOrBuildPartSvg(PartDefinition part)
    {
        if (partSvgCache.TryGetValue(part, out var cached)) return cached;

        var b = part.Bounds;
        double w = Math.Max(1.0, b.Width), h = Math.Max(1.0, b.Height);
        double pad = Math.Max(w, h) * 0.08;
        string viewBox = string.Format(Inv, "{0:0.###} {1:0.###} {2:0.###} {3:0.###}",
            -pad, -h - pad, w + 2 * pad, h + 2 * pad);

        string cutPath = "";
        double matArea = 0;
        try
        {
            var sh = NestingPolygonGeometry.Build(part, 0, false);
            matArea = sh.MaterialAreaMm2;
        }
        catch { matArea = b.Width * b.Height; }

        var cutEls = part.Geometry.Elements.Where(e => e.Layer == "CUT").ToList();
        if (cutEls.Count <= 600)
        {
            cutPath = BuildSvgPath(cutEls, x => x - b.MinX, y => -(y - b.MinY), chainForFill: false);
        }
        else
        {
            double maxDim = Math.Max(w, h);
            int circleCount = cutEls.Count(e => e.Kind == ElementKind.Circle);
            cutPath = BuildVisualCutSvgPath(
                cutEls,
                x => x - b.MinX,
                y => -(y - b.MinY),
                lineSimplifyTolMm: Math.Max(0.25, maxDim / 350.0),
                circleGridCellMm: circleCount > 400 ? maxDim / 72.0 : 0.0,
                compactCircleBoxes: circleCount > 400);
        }

        var engEls = part.Geometry.Elements.Where(e => e.Layer == "ENGRAVE").Take(240);
        string engPath = BuildSvgPath(engEls, x => x - b.MinX, y => -(y - b.MinY), chainForFill: false);

        cached = new PartSvgCache(viewBox, cutPath, engPath, matArea);
        partSvgCache.Add(part, cached);
        return cached;
    }

    internal VariantPaths GetOrBuildVariant(PartDefinition part, double rotDeg, bool mirrored)
    {
        double normRot = PlacementGeometry.Normalize(rotDeg);
        long angle100 = (long)Math.Round(normRot * 100);
        var keyTuple = (angle100, mirrored);
        var perPart = variantCache.GetValue(part, static _ => new BoundedEntryCache<(long Angle100, bool Mirrored), VariantPaths>(MaxVariantsPerPart));
        if (perPart.TryGet(keyTuple, out var cached)) return cached;

        var bounds = PlacementGeometry.RotatedCutBounds(part, normRot, mirrored);
        double ox = -bounds.MinX, oy = -bounds.MinY;
        var transformed = part.Geometry.Elements.Select(el =>
        {
            var t = PlacementGeometry.Transform(el, normRot, mirrored);
            return t with
            {
                X = t.X + ox,
                Y = t.Y + oy,
                X2 = t.Kind == ElementKind.Line ? t.X2 + ox : t.X2,
                Y2 = t.Kind == ElementKind.Line ? t.Y2 + oy : t.Y2
            };
        }).ToArray();

        var cutEls = transformed.Where(e => e.Layer == "CUT").ToArray();
        double maxDim = Math.Max(bounds.Width, bounds.Height);
        string cutPath;
        if (cutEls.Length <= 2000)
        {
            cutPath = BuildSvgPath(cutEls, x => x, y => -y, chainForFill: false);
        }
        else
        {
            int circleCount = cutEls.Count(e => e.Kind == ElementKind.Circle);
            double visTol = Math.Clamp(maxDim / 3500.0, 0.05, 0.35);
            cutPath = BuildVisualCutSvgPath(
                cutEls,
                x => x,
                y => -y,
                visTol,
                circleGridCellMm: 0.0,
                compactCircleBoxes: circleCount > 25000);
        }

        string cutFillPath;
        if (cutEls.Length <= 4000)
        {
            cutFillPath = BuildSvgPath(cutEls, x => x, y => -y, chainForFill: true, onlyClosedForFill: true);
        }
        else
        {
            try
            {
                var fillProxy = NestingPolygonGeometry.BuildNfpProxy(
                    part, normRot, mirrored, maxVerts: 1400, outwardGuardMm: 0.0, minHoleAreaMm2: 12.0);
                cutFillPath = BuildProxySvgPath(fillProxy);
            }
            catch
            {
                cutFillPath = cutPath;
            }
        }
        string engPath = BuildSvgPath(transformed.Where(e => e.Layer == "ENGRAVE"), x => x, y => -y, chainForFill: false);
        string key = $"{RuntimeHelpers.GetHashCode(part)}_{angle100}_{(mirrored ? 1 : 0)}";

        cached = new VariantPaths(key, cutPath, cutFillPath, engPath, "", bounds.Width, bounds.Height);
        perPart.Set(keyTuple, cached, out bool evicted, out var evictedVariant);
        if (evicted && evictedVariant != null)
        {
            sentVariantKeys.Remove(evictedVariant.Key);
            string numberedPrefix = evictedVariant.Key + "_n";
            sentVariantKeys.RemoveWhere(k => k.StartsWith(numberedPrefix, StringComparison.Ordinal));
        }
        return cached;
    }

    private static string BuildProxySvgPath(Clipper2Lib.Paths64 paths)
    {
        if (paths.Count == 0) return string.Empty;
        double scale = NestingPolygonGeometry.Scale;
        var sb = new StringBuilder(paths.Sum(p => p.Count) * 14);
        foreach (var path in paths)
        {
            if (path.Count < 3) continue;
            sb.AppendFormat(Inv, "M{0:0.##} {1:0.##}", path[0].X / scale, -(path[0].Y / scale));
            for (int i = 1; i < path.Count; i++)
                sb.AppendFormat(Inv, "L{0:0.##} {1:0.##}", path[i].X / scale, -(path[i].Y / scale));
            sb.Append('Z');
        }
        return sb.ToString();
    }

    internal (PlacementEngravingInfo Info, string Path) GetOrBuildLabelSvg(
        PartDefinition part,
        double rotDeg,
        bool mirrored,
        int partNumber,
        PartNumberingOptions opts)
    {
        double normRot = PlacementGeometry.Normalize(rotDeg);
        long angle100 = (long)Math.Round(normRot * 100);
        long min10 = (long)Math.Round(opts.MinSideMm * 10);
        long h10 = (long)Math.Round(opts.TextHeightMm * 10);
        var key = (angle100, mirrored, partNumber, min10, h10);
        var perPart = labelSvgCache.GetValue(part, static _ => new BoundedEntryCache<(long Angle100, bool Mirrored, int Num, long Min10, long H10), (PlacementEngravingInfo Info, string Path)>(MaxLabelsPerPart));
        if (perPart.TryGet(key, out var cached)) return cached;

        var info = PartNumberEngraver.BuildLocalLabel(part, normRot, mirrored, partNumber, opts);
        string path = info.State == PartEngravingState.Applied
            ? BuildSvgPath(info.LocalElements, x => x, y => -y, chainForFill: false)
            : string.Empty;
        cached = (info, path);
        perPart.Set(key, cached, out _, out _);
        return cached;
    }

    /// <summary>
    /// Converts DXF primitives into an SVG path string. When chainForFill is true,
    /// connected lines/arcs are stitched into closed subpaths so Canvas fill('evenodd')
    /// leaves internal cutout holes open.
    /// </summary>
    private static string BuildSvgPath(
        IEnumerable<DxfElement> elements,
        Func<double, double> mapX,
        Func<double, double> mapY,
        bool chainForFill,
        bool onlyClosedForFill = false)
    {
        var list = elements as IList<DxfElement> ?? elements.ToList();
        if (list.Count == 0) return string.Empty;

        var sb = new StringBuilder(list.Count * 28);
        var segments = new List<(DxfElement El, double Sx, double Sy, double Ex, double Ey)>(list.Count);

        foreach (var el in list)
        {
            if (el.Kind == ElementKind.Circle)
            {
                if (el.Radius <= 1e-4) continue;
                double cx = mapX(el.X), cy = mapY(el.Y), r = el.Radius;
                sb.AppendFormat(Inv, "M{0:0.###} {1:0.###}A{2:0.###} {2:0.###} 0 1 0 {3:0.###} {1:0.###}A{2:0.###} {2:0.###} 0 1 0 {0:0.###} {1:0.###}Z",
                    cx - r, cy, r, cx + r);
                continue;
            }

            if (el.Kind == ElementKind.Line)
            {
                segments.Add((el, el.X, el.Y, el.X2, el.Y2));
                continue;
            }

            if (el.Kind == ElementKind.Arc && el.Radius > 1e-4)
            {
                double sRad = el.StartDegrees * Math.PI / 180.0;
                double swRad = el.SweepDegrees * Math.PI / 180.0;
                double sx = el.X + el.Radius * Math.Cos(sRad);
                double sy = el.Y + el.Radius * Math.Sin(sRad);
                double ex = el.X + el.Radius * Math.Cos(sRad + swRad);
                double ey = el.Y + el.Radius * Math.Sin(sRad + swRad);
                segments.Add((el, sx, sy, ex, ey));
            }
        }

        if (!chainForFill || segments.Count == 0)
        {
            foreach (var seg in segments)
                AppendSingleSegment(sb, seg.El, seg.Sx, seg.Sy, seg.Ex, seg.Ey, reversed: false, moveTo: true, mapX, mapY);
            return sb.ToString();
        }

        var used = new bool[segments.Count];
        const double stitchEps = 0.08;
        var grid = BuildSegmentGrid(segments.Count, i => (segments[i].Sx, segments[i].Sy, segments[i].Ex, segments[i].Ey), stitchEps);

        for (int startIdx = 0; startIdx < segments.Count; startIdx++)
        {
            if (used[startIdx]) continue;
            used[startIdx] = true;
            var first = segments[startIdx];
            double loopStartX = first.Sx, loopStartY = first.Sy;
            double curX = first.Ex, curY = first.Ey;
            var loopSb = new StringBuilder();
            AppendSingleSegment(loopSb, first.El, first.Sx, first.Sy, first.Ex, first.Ey, reversed: false, moveTo: true, mapX, mapY);

            while (Dist2(curX, curY, loopStartX, loopStartY) > stitchEps * stitchEps)
            {
                int nextIdx = FindNearestUnusedSegment(
                    curX, curY, stitchEps, grid, used,
                    i => (segments[i].Sx, segments[i].Sy, segments[i].Ex, segments[i].Ey),
                    out bool reverse);

                if (nextIdx < 0) break;
                used[nextIdx] = true;
                var nextSeg = segments[nextIdx];
                if (!reverse)
                {
                    AppendSingleSegment(loopSb, nextSeg.El, nextSeg.Sx, nextSeg.Sy, nextSeg.Ex, nextSeg.Ey, reversed: false, moveTo: false, mapX, mapY);
                    curX = nextSeg.Ex; curY = nextSeg.Ey;
                }
                else
                {
                    AppendSingleSegment(loopSb, nextSeg.El, nextSeg.Sx, nextSeg.Sy, nextSeg.Ex, nextSeg.Ey, reversed: true, moveTo: false, mapX, mapY);
                    curX = nextSeg.Sx; curY = nextSeg.Sy;
                }
            }

            bool isClosed = Dist2(curX, curY, loopStartX, loopStartY) <= stitchEps * stitchEps;
            if (isClosed)
            {
                loopSb.Append('Z');
                sb.Append(loopSb);
            }
            else if (!onlyClosedForFill)
            {
                sb.Append(loopSb);
            }
        }

        return sb.ToString();
    }

    private static double Dist2(double x1, double y1, double x2, double y2) => (x1 - x2) * (x1 - x2) + (y1 - y2) * (y1 - y2);

    private static Dictionary<(long, long), List<int>> BuildSegmentGrid(
        int count,
        Func<int, (double Sx, double Sy, double Ex, double Ey)> getSeg,
        double cellSize)
    {
        var grid = new Dictionary<(long, long), List<int>>(count * 2);
        void AddCell(double x, double y, int idx)
        {
            var key = ((long)Math.Floor(x / cellSize), (long)Math.Floor(y / cellSize));
            if (!grid.TryGetValue(key, out var list))
                grid[key] = list = new List<int>(4);
            list.Add(idx);
        }
        for (int i = 0; i < count; i++)
        {
            var (sx, sy, ex, ey) = getSeg(i);
            AddCell(sx, sy, i);
            AddCell(ex, ey, i);
        }
        return grid;
    }

    private static int FindNearestUnusedSegment(
        double cx,
        double cy,
        double eps,
        Dictionary<(long, long), List<int>> grid,
        bool[] used,
        Func<int, (double Sx, double Sy, double Ex, double Ey)> getSeg,
        out bool reverse)
    {
        long gx = (long)Math.Floor(cx / eps);
        long gy = (long)Math.Floor(cy / eps);
        int bestIdx = -1;
        reverse = false;
        double bestD2 = eps * eps;

        for (long dx = -1; dx <= 1; dx++)
        {
            for (long dy = -1; dy <= 1; dy++)
            {
                if (!grid.TryGetValue((gx + dx, gy + dy), out var bucket)) continue;
                foreach (int j in bucket)
                {
                    if (used[j]) continue;
                    var (sx, sy, ex, ey) = getSeg(j);
                    double dStart = Dist2(cx, cy, sx, sy);
                    if (dStart < bestD2)
                    {
                        bestD2 = dStart;
                        bestIdx = j;
                        reverse = false;
                    }
                    double dEnd = Dist2(cx, cy, ex, ey);
                    if (dEnd < bestD2)
                    {
                        bestD2 = dEnd;
                        bestIdx = j;
                        reverse = true;
                    }
                }
            }
        }
        return bestIdx;
    }

    private static string BuildVisualCutSvgPath(
        IEnumerable<DxfElement> elements,
        Func<double, double> mapX,
        Func<double, double> mapY,
        double lineSimplifyTolMm,
        double circleGridCellMm,
        bool compactCircleBoxes)
    {
        var lines = new List<DxfElement>();
        var arcs = new List<DxfElement>();
        var circles = new List<DxfElement>();
        foreach (var el in elements)
        {
            switch (el.Kind)
            {
                case ElementKind.Line:
                    lines.Add(el);
                    break;
                case ElementKind.Arc when el.Radius > 1e-4:
                    arcs.Add(el);
                    break;
                case ElementKind.Circle when el.Radius > 1e-4:
                    circles.Add(el);
                    break;
            }
        }

        var sb = new StringBuilder(Math.Max(256, lines.Count * 8 + arcs.Count * 28 + circles.Count * 36));

        if (lines.Count > 0)
        {
            const double eps = 0.05;
            var grid = BuildSegmentGrid(lines.Count, i => (lines[i].X, lines[i].Y, lines[i].X2, lines[i].Y2), eps);
            var used = new bool[lines.Count];

            for (int i = 0; i < lines.Count; i++)
            {
                if (used[i]) continue;
                used[i] = true;
                var first = lines[i];

                var fwd = new List<(double X, double Y)> { (first.X, first.Y), (first.X2, first.Y2) };
                double cx = first.X2, cy = first.Y2;
                while (true)
                {
                    int nj = FindNearestUnusedSegment(cx, cy, eps, grid, used, idx => (lines[idx].X, lines[idx].Y, lines[idx].X2, lines[idx].Y2), out bool rev);
                    if (nj < 0) break;
                    used[nj] = true;
                    var nl = lines[nj];
                    double nx = rev ? nl.X : nl.X2;
                    double ny = rev ? nl.Y : nl.Y2;
                    fwd.Add((nx, ny));
                    cx = nx;
                    cy = ny;
                }

                var bwd = new List<(double X, double Y)>();
                cx = first.X;
                cy = first.Y;
                while (true)
                {
                    int nj = FindNearestUnusedSegment(cx, cy, eps, grid, used, idx => (lines[idx].X, lines[idx].Y, lines[idx].X2, lines[idx].Y2), out bool rev);
                    if (nj < 0) break;
                    used[nj] = true;
                    var nl = lines[nj];
                    double nx = rev ? nl.X : nl.X2;
                    double ny = rev ? nl.Y : nl.Y2;
                    bwd.Add((nx, ny));
                    cx = nx;
                    cy = ny;
                }

                var full = new List<(double X, double Y)>(bwd.Count + fwd.Count);
                for (int k = bwd.Count - 1; k >= 0; k--)
                    full.Add(bwd[k]);
                full.AddRange(fwd);

                var pStart = full[0];
                var pEnd = full[^1];
                bool isClosed = full.Count >= 4 && Dist2(pStart.X, pStart.Y, pEnd.X, pEnd.Y) <= eps * eps;
                var simp = SimplifyPolyline(full, isClosed, lineSimplifyTolMm);

                sb.AppendFormat(Inv, "M{0:0.##} {1:0.##}", mapX(simp[0].X), mapY(simp[0].Y));
                int last = isClosed ? simp.Length - 2 : simp.Length - 1;
                for (int k = 1; k <= last; k++)
                    sb.AppendFormat(Inv, "L{0:0.##} {1:0.##}", mapX(simp[k].X), mapY(simp[k].Y));
                if (isClosed)
                    sb.Append('Z');
            }
        }

        foreach (var el in arcs)
        {
            double sRad = el.StartDegrees * Math.PI / 180.0;
            double swRad = el.SweepDegrees * Math.PI / 180.0;
            double sx = el.X + el.Radius * Math.Cos(sRad);
            double sy = el.Y + el.Radius * Math.Sin(sRad);
            double ex = el.X + el.Radius * Math.Cos(sRad + swRad);
            double ey = el.Y + el.Radius * Math.Sin(sRad + swRad);
            AppendSingleSegment(sb, el, sx, sy, ex, ey, reversed: false, moveTo: true, mapX, mapY);
        }

        if (circles.Count > 0)
        {
            HashSet<(long, long)>? seenCells = circleGridCellMm > 0.0 ? new HashSet<(long, long)>() : null;
            foreach (var c in circles)
            {
                double cx = mapX(c.X);
                double cy = mapY(c.Y);
                if (seenCells != null)
                {
                    var cell = ((long)Math.Floor(cx / circleGridCellMm), (long)Math.Floor(cy / circleGridCellMm));
                    if (!seenCells.Add(cell)) continue;
                }
                double r = c.Radius;
                if (compactCircleBoxes)
                {
                    double d = Math.Max(0.1, 2.0 * r);
                    double negD = -d;
                    sb.AppendFormat(Inv, "M{0:0.#} {1:0.#}h{2:0.#}v{2:0.#}h{3:0.#}z", cx - r, cy - r, d, negD);
                }
                else
                {
                    double d = 2.0 * r;
                    double negD = -d;
                    sb.AppendFormat(Inv, "M{0:0.##} {1:0.##}a{2:0.##} {2:0.##} 0 1 0 {3:0.##} 0a{2:0.##} {2:0.##} 0 1 0 {4:0.##} 0z",
                        cx - r, cy, r, d, negD);
                }
            }
        }

        return sb.ToString();
    }

    private static (double X, double Y)[] SimplifyPolyline(List<(double X, double Y)> pts, bool isClosed, double tolMm)
    {
        int minKeep = isClosed ? 4 : 2;
        if (tolMm <= 0.0 || pts.Count <= minKeep)
            return pts.ToArray();

        var arr = pts.ToArray();
        var keep = new bool[arr.Length];
        keep[0] = true;
        keep[^1] = true;
        double tolSq = tolMm * tolMm;

        if (isClosed && arr.Length > 3)
        {
            // Split at vertex farthest from start so a closed loop never collapses below 3 vertices.
            var p0 = arr[0];
            int farIdx = arr.Length / 2;
            double farD2 = -1.0;
            for (int i = 1; i < arr.Length - 1; i++)
            {
                double d2 = Dist2(arr[i].X, arr[i].Y, p0.X, p0.Y);
                if (d2 > farD2)
                {
                    farD2 = d2;
                    farIdx = i;
                }
            }
            keep[farIdx] = true;
            DouglasPeuckerMark(arr, 0, farIdx, tolSq, keep);
            DouglasPeuckerMark(arr, farIdx, arr.Length - 1, tolSq, keep);
        }
        else
        {
            DouglasPeuckerMark(arr, 0, arr.Length - 1, tolSq, keep);
        }

        var res = new List<(double X, double Y)>(arr.Length);
        for (int i = 0; i < arr.Length; i++)
        {
            if (keep[i]) res.Add(arr[i]);
        }

        if (isClosed && res.Count < 4 && arr.Length >= 4)
            return new[] { arr[0], arr[arr.Length / 3], arr[2 * arr.Length / 3], arr[^1] };

        return res.ToArray();
    }

    private static void DouglasPeuckerMark((double X, double Y)[] pts, int i0, int i1, double tolSq, bool[] keep)
    {
        if (i1 <= i0 + 1) return;
        var stack = new Stack<(int Start, int End)>();
        stack.Push((i0, i1));

        while (stack.Count > 0)
        {
            var (s, e) = stack.Pop();
            if (e <= s + 1) continue;

            double x0 = pts[s].X, y0 = pts[s].Y;
            double dx = pts[e].X - x0, dy = pts[e].Y - y0;
            double lenSq = dx * dx + dy * dy;
            double maxD2 = -1.0;
            int best = -1;

            for (int i = s + 1; i < e; i++)
            {
                double px = pts[i].X, py = pts[i].Y;
                double d2;
                if (lenSq <= 1e-12)
                {
                    d2 = (px - x0) * (px - x0) + (py - y0) * (py - y0);
                }
                else
                {
                    double t = Math.Clamp(((px - x0) * dx + (py - y0) * dy) / lenSq, 0.0, 1.0);
                    double qx = x0 + t * dx, qy = y0 + t * dy;
                    d2 = (px - qx) * (px - qx) + (py - qy) * (py - qy);
                }
                if (d2 > maxD2)
                {
                    maxD2 = d2;
                    best = i;
                }
            }

            if (best > 0 && maxD2 > tolSq)
            {
                keep[best] = true;
                stack.Push((s, best));
                stack.Push((best, e));
            }
        }
    }

    private static void AppendSingleSegment(
        StringBuilder sb,
        DxfElement el,
        double sx,
        double sy,
        double ex,
        double ey,
        bool reversed,
        bool moveTo,
        Func<double, double> mapX,
        Func<double, double> mapY)
    {
        double ax = reversed ? ex : sx;
        double ay = reversed ? ey : sy;
        double bx = reversed ? sx : ex;
        double by = reversed ? sy : ey;

        if (moveTo)
            sb.AppendFormat(Inv, "M{0:0.###} {1:0.###}", mapX(ax), mapY(ay));

        if (el.Kind == ElementKind.Line)
        {
            sb.AppendFormat(Inv, "L{0:0.###} {1:0.###}", mapX(bx), mapY(by));
            return;
        }

        double sweep = reversed ? -el.SweepDegrees : el.SweepDegrees;
        if (Math.Abs(sweep) >= 359.5)
        {
            double midRad = (el.StartDegrees + sweep * 0.5) * Math.PI / 180.0;
            double mx = el.X + el.Radius * Math.Cos(midRad);
            double my = el.Y + el.Radius * Math.Sin(midRad);
            int sf = sweep > 0 ? 0 : 1;
            sb.AppendFormat(Inv, "A{0:0.###} {0:0.###} 0 0 {1} {2:0.###} {3:0.###}A{0:0.###} {0:0.###} 0 0 {1} {4:0.###} {5:0.###}",
                el.Radius, sf, mapX(mx), mapY(my), mapX(bx), mapY(by));
            return;
        }

        int large = Math.Abs(sweep) > 180.0 ? 1 : 0;
        int sweepFlag = sweep > 0 ? 0 : 1;
        sb.AppendFormat(Inv, "A{0:0.###} {0:0.###} 0 {1} {2} {3:0.###} {4:0.###}",
            el.Radius, large, sweepFlag, mapX(bx), mapY(by));
    }

    private static string[] BuildMaterialOptions(UiSettings uiSettings)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        void Add(string? m)
        {
            string s = (m ?? "").Trim();
            if (!string.IsNullOrEmpty(s) && seen.Add(s))
                list.Add(s);
        }
        foreach (string core in new[] { "Сталь", "Оцинкованная сталь", "Нержавеющая сталь", "Алюминий", "Латунь", "Медь", "Титан" })
            Add(core);
        if (uiSettings.CostPriceList != null)
            foreach (var r in uiSettings.CostPriceList) Add(r.Material);
        if (uiSettings.MaterialDensitiesKgM3 != null)
            foreach (var k in uiSettings.MaterialDensitiesKgM3.Keys) Add(k);
        Add(uiSettings.DefaultMaterial);
        return list.ToArray();
    }
}











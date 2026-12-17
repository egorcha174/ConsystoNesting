using System.ComponentModel;
using System.Text.Json;
using Consysto.Nesting.Ipc;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Consysto.Nesting.Mcp;

/// <summary>MCP tools v2 for Consysto Nesting (hybrid Desktop + Headless).</summary>
[McpServerToolType]
public sealed class NestingTools(HybridNestingTransport transport)
{
    // ── Status & Mode ───────────────────────────────────────────────────────

    [McpServerTool(Name = "get_status"), Description(
        "Return Consysto Nesting MCP status: configuredMode (auto/desktop/headless), " +
        "activeTarget, desktopAvailable, license status, busy flag, direct-control flag, " +
        "current revision, part/placement counts, and sheet options. Read-only.")]
    public Task<string> GetStatus(CancellationToken cancellationToken) =>
        WrapAsync(() => transport.GetStatusJsonAsync(cancellationToken), "status");

    [McpServerTool(Name = "set_mode"), Description(
        "Switch MCP target mode: 'auto' (use open Desktop window if available, else headless), " +
        "'desktop' (require open Desktop window), or 'headless' (run isolated in-process session).")]
    public Task<string> SetMode(
        [Description("Target mode: auto, desktop, or headless")] string mode,
        CancellationToken cancellationToken) =>
        WrapAsync(async () =>
        {
            transport.SetMode(mode);
            return await transport.GetStatusJsonAsync(cancellationToken).ConfigureAwait(false);
        }, "set-mode");

    // ── Projects, Import & Parameters ──────────────────────────────────────

    [McpServerTool(Name = "open_project"), Description(
        "Open a .cnest, .lxds, .nsp, or .pwj5 nesting project file into the active session.")]
    public Task<string> OpenProject(
        [Description("Path to .cnest, .lxds, .nsp, or .pwj5 file")] string path,
        CancellationToken cancellationToken) =>
        Execute(NestingOperations.OpenProject, new { path }, cancellationToken);

    [McpServerTool(Name = "save_project"), Description(
        "Save the current session layout to a .cnest project file.")]
    public Task<string> SaveProject(
        [Description("Destination .cnest file path")] string path,
        [Description("Overwrite existing file if true")] bool overwrite = false,
        [Description("Allow saving a draft layout with geometry conflicts")] bool allowDraft = false,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.SaveProject, new { path, overwrite, allowDraft }, cancellationToken);

    [McpServerTool(Name = "import_parts"), Description(
        "Import DXF files, folders of DXF/IPT files, or sheet-metal Inventor .ipt files. " +
        "In Desktop mode requires direct control enabled; in headless mode runs immediately.")]
    public Task<string> ImportParts(
        [Description("List of .dxf/.ipt file paths or folder paths")] string[] paths,
        [Description("Scan subfolders recursively when a folder is given")] bool recursive = false,
        [Description("Merge identical parts by summing quantities (null = user setting)")] bool? mergeIdentical = null,
        [Description("Map all DXF layers to CUT automatically (null = user setting)")] bool? mergeAllLayersToCut = null,
        [Description("Parse quantity/material/thickness/bends from file names (null = user setting)")] bool? parseFileNames = null,
        [Description("Fallback material name if not detected")] string? defaultMaterial = null,
        [Description("Fallback thickness in mm if not detected")] double? defaultThicknessMm = null,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.ImportParts, new
        {
            paths,
            recursive,
            mergeIdentical,
            mergeAllLayersToCut,
            parseFileNames,
            defaultMaterial,
            defaultThicknessMm
        }, cancellationToken);

    [McpServerTool(Name = "update_part"), Description(
        "Update part metadata (quantity, material, thicknessMm, allowAutoMirror, bendCount) " +
        "for one partIndex or all=true. Changing quantity clears any existing layout.")]
    public Task<string> UpdatePart(
        [Description("Part index; omit when all=true")] int? partIndex = null,
        [Description("Apply to all parts in the list")] bool all = false,
        [Description("New quantity (1..10000)")] int? quantity = null,
        [Description("Material name")] string? material = null,
        [Description("Thickness in mm")] double? thicknessMm = null,
        [Description("Allow auto-mirroring for this part")] bool? allowAutoMirror = null,
        [Description("Bend count (0..1000)")] int? bendCount = null,
        CancellationToken cancellationToken = default)
    {
        if (all && partIndex != null)
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                ok = false,
                operation = NestingOperations.UpdatePart,
                error = "Укажите либо all=true, либо partIndex."
            }, NestingProtocol.Json));
        return Execute(NestingOperations.UpdatePart, new
        {
            partIndex,
            all,
            quantity,
            material,
            thicknessMm,
            allowAutoMirror,
            bendCount
        }, cancellationToken);
    }

    [McpServerTool(Name = "remove_parts"), Description(
        "Remove parts by indices or clear the entire session with clearAll=true.")]
    public Task<string> RemoveParts(
        [Description("0-based part indices to remove; omit when clearAll=true")] int[]? partIndices = null,
        [Description("Clear all parts, layer maps, and layout")] bool clearAll = false,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.RemoveParts, new { partIndices, clearAll }, cancellationToken);

    [McpServerTool(Name = "set_sheet_options"), Description(
        "Update sheet dimensions (widthMm, heightMm), gapMm, marginMm, reserveRightMm, " +
        "rotationStepDeg (90/45/30/15/1), or minRemnantMm. Changing sheet geometry clears the current layout.")]
    public Task<string> SetSheetOptions(
        [Description("Sheet width in mm")] double? widthMm = null,
        [Description("Sheet height in mm")] double? heightMm = null,
        [Description("Minimum gap between parts in mm")] double? gapMm = null,
        [Description("Sheet edge margin in mm")] double? marginMm = null,
        [Description("Clean reusable right-edge strip reserve in mm (0 disables)")] double? reserveRightMm = null,
        [Description("Allowed rotation step in degrees: 90, 45, 30, 15, or 1")] int? rotationStepDeg = null,
        [Description("Minimum reusable remnant dimension in mm")] double? minRemnantMm = null,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.SetSheetOptions, new
        {
            widthMm,
            heightMm,
            gapMm,
            marginMm,
            reserveRightMm,
            rotationStepDeg,
            minRemnantMm
        }, cancellationToken);

    // ── Nesting & Optimization ──────────────────────────────────────────────

    [McpServerTool(Name = "run_nesting"), Description(
        "Run nesting on the loaded parts: 'optimize' (irregular NFP/GA/ALNS), 'fast' (shelf), " +
        "or 'kit_fill' (maximum complete kits into targetSheets). In Desktop mode without direct " +
        "control, replacing an existing layout creates a proposal for operator approval.")]
    public Task<string> RunNesting(
        [Description("Nesting mode: optimize, fast, or kit_fill")] string mode = "optimize",
        [Description("Optimization time budget in seconds (3..300)")] int budgetSeconds = 15,
        [Description("Target sheet count for kit_fill mode (1..100)")] int targetSheets = 1,
        [Description("Optional max kit cap for kit_fill mode")] int? maxKits = null,
        [Description("Force submitting result as an operator proposal in Desktop mode")] bool? asProposal = null,
        [Description("Optional note for the operator when submitted as proposal")] string? note = null,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.RunNesting, new
        {
            mode,
            budgetSeconds,
            targetSheets,
            maxKits,
            asProposal,
            note
        }, cancellationToken);

    [McpServerTool(Name = "cancel_nesting"), Description(
        "Cancel an in-progress run_nesting operation.")]
    public Task<string> CancelNesting(CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.CancelNesting, null, cancellationToken);

    [McpServerTool(Name = "reset_kit_quantities"), Description(
        "Restore part quantities back to 1 kit after a kit_fill run.")]
    public Task<string> ResetKitQuantities(CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.ResetKitQuantities, null, cancellationToken);

    // ── Read-Only Inspection ────────────────────────────────────────────────

    [McpServerTool(Name = "get_session"), Description(
        "Read the current Consysto Nesting session: revision id, sheet options, " +
        "parts, placements with stable ids, sheet summaries, validation result, " +
        "conflicts, evaluation and any proposal awaiting the operator's decision. " +
        "All lengths are millimetres. Read-only.")]
    public Task<string> GetSession(CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.Session, null, cancellationToken);

    [McpServerTool(Name = "get_geometry"), Description(
        "Read exact part contours sampled to polylines plus placement transforms. " +
        "Coordinates are part-local; apply each placement X, Y, angle and mirror. " +
        "Sampling is for inspection only, not for manufacturing. Read-only.")]
    public Task<string> GetGeometry(
        [Description("Optional part index to limit the result")] int? partIndex = null,
        [Description("Maximum chord deviation in millimetres, 0.001..20")] double toleranceMm = 0.5,
        [Description("Point cap per contour, 8..20000")] int maxPointsPerContour = 400,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.Geometry, new { partIndex, toleranceMm, maxPointsPerContour }, cancellationToken);

    [McpServerTool(Name = "get_conflicts"), Description(
        "List every geometry conflict of the live layout: overlap, gap below the " +
        "requested clearance, outside the usable sheet, unverifiable or invalid " +
        "options. Read-only.")]
    public Task<string> GetConflicts(CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.Conflicts, null, cancellationToken);

    [McpServerTool(Name = "get_history"), Description(
        "Read the operation journal: finished moves, rotations, mirrors, group " +
        "edits, imports, optimizer attempts, applied or rejected proposals and " +
        "undo, with revisions, metrics before and after, and acceptance. Read-only.")]
    public Task<string> GetHistory(
        [Description("Newest entries to return, 1..2000")] int limit = 50,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.History, new { limit }, cancellationToken);

    [McpServerTool(Name = "evaluate_layout"), Description(
        "Evaluate the current layout: sheets, material area, utilization, " +
        "occupied envelope, largest clean edge remnant, clear strips and total " +
        "cut length. Read-only.")]
    public Task<string> EvaluateLayout(CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.Evaluate, null, cancellationToken);

    [McpServerTool(Name = "render_sheet"), Description(
        "Render a nesting sheet to PNG (returned as an image block + metadata) or SVG " +
        "from live layout, pending AI proposal, or a private experiment copy. Optionally " +
        "save to outputPath. Read-only.")]
    public async Task<CallToolResult> RenderSheet(
        [Description("0-based sheet index")] int sheetIndex = 0,
        [Description("Output format: png or svg")] string format = "png",
        [Description("Layout source: live, proposal, or experiment")] string source = "live",
        [Description("Experiment id when source=experiment")] string? experimentId = null,
        [Description("Target image width in pixels (320..3200)")] int widthPx = 1400,
        [Description("Draw part numbers inside parts")] bool showPartNumbers = true,
        [Description("Draw detected rectangular remnants")] bool showRemnants = true,
        [Description("Highlight geometry conflicts")] bool showConflicts = true,
        [Description("Optional file path to save the rendered PNG/SVG")] string? outputPath = null,
        [Description("Overwrite existing outputPath if true")] bool overwrite = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            string raw = await transport.CallRawAsync(NestingOperations.RenderSheet, new
            {
                sheetIndex,
                format,
                source,
                experimentId,
                widthPx,
                showPartNumbers,
                showRemnants,
                showConflicts,
                outputPath,
                overwrite
            }, cancellationToken).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("format", out var fmtEl) &&
                string.Equals(fmtEl.GetString(), "png", StringComparison.OrdinalIgnoreCase) &&
                root.TryGetProperty("base64", out var b64El) &&
                b64El.ValueKind == JsonValueKind.String)
            {
                byte[] pngBytes = Convert.FromBase64String(b64El.GetString()!);
                var meta = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Name == "base64") continue;
                    meta[prop.Name] = prop.Value.Clone();
                }
                string metaJson = JsonSerializer.Serialize(meta, NestingProtocol.Json);
                return new CallToolResult
                {
                    Content =
                    [
                        new TextContentBlock { Text = metaJson },
                        ImageContentBlock.FromBytes(pngBytes, "image/png")
                    ]
                };
            }

            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = raw }]
            };
        }
        catch (Exception ex)
        {
            string errJson = JsonSerializer.Serialize(new
            {
                ok = false,
                operation = NestingOperations.RenderSheet,
                error = ex.Message
            }, NestingProtocol.Json);
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = errJson }]
            };
        }
    }

    // ── Production, Cost, Export & Quote ────────────────────────────────────

    [McpServerTool(Name = "get_production_report"), Description(
        "Build production metrics report for the current layout: stock/part/remnant/waste " +
        "areas and masses, rectangular remnants, CUT/ENGRAVE lengths, pierce counts, and " +
        "estimated machine time. Read-only.")]
    public Task<string> GetProductionReport(
        [Description("Optional 0-based sheet index to filter sheet rows")] int? sheetIndex = null,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.ProductionReport, new { sheetIndex }, cancellationToken);

    [McpServerTool(Name = "calculate_cost"), Description(
        "Calculate cutting and material cost estimate using user price-list settings or machine-hour rate " +
        "with averaged laser cutting modes (markup, VAT, metal mode, laser power/gas, custom rates). Read-only.")]
    public Task<string> CalculateCost(
        [Description("Optional currency symbol override")] string? currency = null,
        [Description("Metal cost mode: part_mass, blank_mass, sheet_area, or none")] string? metalCostMode = null,
        [Description("Cutting pricing mode: price_list or machine_hour")] string? pricingMode = null,
        [Description("Machine hour rate when pricingMode=machine_hour")] double? machineHourRate = null,
        [Description("Laser power in kW (1..30, e.g. 3)")] double? laserPowerKw = null,
        [Description("Assist gas: auto, o2, air, or n2")] string? assistGas = null,
        [Description("Cutting dynamics & rapid moves factor (1.0..3.0, default 1.2)")] double? dynamicsFactor = null,
        [Description("Include bend cost")] bool? includeBends = null,
        [Description("Default price per bend")] double? defaultBendPrice = null,
        [Description("Markup percentage (-99..1000)")] double? markupPercent = null,
        [Description("Metal markup percentage (-99..500)")] double? metalMarkupPercent = null,
        [Description("Engraving price per meter")] double? engravePricePerMeter = null,
        [Description("Sheet preparation price")] double? sheetPrepPrice = null,
        [Description("Minimum order cost")] double? minimumOrderCost = null,
        [Description("VAT percentage (0..100)")] double? vatPercent = null,
        [Description("Optional custom price rates overriding the user price list")] CustomPriceRateInput[]? customRates = null,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.CalculateCost, new
        {
            currency,
            metalCostMode,
            pricingMode,
            machineHourRate,
            laserPowerKw,
            assistGas,
            dynamicsFactor,
            includeBends,
            defaultBendPrice,
            markupPercent,
            metalMarkupPercent,
            engravePricePerMeter,
            sheetPrepPrice,
            minimumOrderCost,
            vatPercent,
            customRates
        }, cancellationToken);

    [McpServerTool(Name = "export_files"), Description(
        "Export layout or reports to outputDir: 'dxf', 'lxds', 'nsp', 'pwj5', 'xlsx_production', " +
        "'xlsx_cost', 'xlsx_numbering', 'png', or 'svg'. Manufacturing exports (dxf/lxds/nsp/pwj5) " +
        "are blocked on geometry conflicts. Never overwrites existing files without overwrite=true.")]
    public Task<string> ExportFiles(
        [Description("Export format: dxf, lxds, nsp, pwj5, xlsx_production, xlsx_cost, xlsx_numbering, png, svg")] string format,
        [Description("Destination folder path")] string outputDir,
        [Description("Output file name prefix")] string fileNamePrefix = "nesting",
        [Description("Optional 0-based sheet indices (defaults to all sheets)")] int[]? sheetIndices = null,
        [Description("Include remnant cut/engrave lines when supported")] bool includeRemnantCuts = true,
        [Description("Include part number engraving (null = user setting)")] bool? includePartNumbers = null,
        [Description("Overwrite existing output files if true")] bool overwrite = false,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.ExportFiles, new
        {
            format,
            outputDir,
            fileNamePrefix,
            sheetIndices,
            includeRemnantCuts,
            includePartNumbers,
            overwrite
        }, cancellationToken);

    [McpServerTool(Name = "estimate_folder_quote"), Description(
        "Run an isolated batch nesting + production + cost quote on a folder of DXF/IPT files " +
        "(grouped by material x thickness) without modifying the active session. Optionally exports " +
        "quote.cnest, XLSX reports, and sheet previews to exportDir.")]
    public Task<string> EstimateFolderQuote(
        [Description("Folder containing DXF/IPT files")] string folderPath,
        [Description("Sheet width in mm")] double sheetWidthMm = 3000,
        [Description("Sheet height in mm")] double sheetHeightMm = 1500,
        [Description("Gap between parts in mm")] double gapMm = 8,
        [Description("Sheet edge margin in mm")] double marginMm = 10,
        [Description("Clean right-edge strip reserve in mm")] double reserveRightMm = 0,
        [Description("Allowed rotation step: 90, 45, 30, 15, or 1")] int rotationStepDeg = 90,
        [Description("Optimization budget in seconds (3..180)")] int budgetSeconds = 15,
        [Description("Scan subfolders recursively")] bool recursive = false,
        [Description("Fallback material name")] string? defaultMaterial = null,
        [Description("Fallback thickness in mm")] double? defaultThicknessMm = null,
        [Description("Optional folder to write quote.cnest, XLSX reports, and PNG previews")] string? exportDir = null,
        [Description("Overwrite existing files in exportDir if true")] bool overwrite = false,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.EstimateFolderQuote, new
        {
            folderPath,
            sheetWidthMm,
            sheetHeightMm,
            gapMm,
            marginMm,
            reserveRightMm,
            rotationStepDeg,
            budgetSeconds,
            recursive,
            defaultMaterial,
            defaultThicknessMm,
            exportDir,
            overwrite
        }, cancellationToken);

    // ── Experiments & Proposals ─────────────────────────────────────────────

    [McpServerTool(Name = "experiment_create"), Description(
        "Create a private copy of the current layout for experiments. The live " +
        "layout keeps working as before. Copy lives 30 minutes; up to 8 copies " +
        "at once. Returns the copy with placement ids identical to the live ones.")]
    public Task<string> ExperimentCreate(CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.ExperimentCreate, null, cancellationToken);

    [McpServerTool(Name = "experiment_move"), Description(
        "Move placements inside a private experiment copy by a delta in mm. " +
        "Draft positions are allowed in the copy; the proposal will still be " +
        "validated before the operator sees it.")]
    public Task<string> ExperimentMove(
        [Description("Experiment id from experiment_create")] string experimentId,
        [Description("Placement ids from get_session or get_geometry")] string[] placementIds,
        [Description("Delta X in millimetres")] double dx,
        [Description("Delta Y in millimetres")] double dy,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.ExperimentMove, Arguments(experimentId, placementIds, new { dx, dy }), cancellationToken);

    [McpServerTool(Name = "experiment_rotate"), Description(
        "Rotate placements inside a private experiment copy, degrees clockwise.")]
    public Task<string> ExperimentRotate(
        [Description("Experiment id from experiment_create")] string experimentId,
        [Description("Placement ids from get_session or get_geometry")] string[] placementIds,
        [Description("Rotation in degrees, clockwise positive")] double degrees,
        [Description("Rotate each placement around its own center instead of the group center")] bool individually = false,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.ExperimentRotate, Arguments(experimentId, placementIds, new { degrees, individually }), cancellationToken);

    [McpServerTool(Name = "experiment_mirror"), Description(
        "Mirror placements inside a private experiment copy. Only allowed for " +
        "parts whose operator enabled mirroring.")]
    public Task<string> ExperimentMirror(
        [Description("Experiment id from experiment_create")] string experimentId,
        [Description("Placement ids from get_session or get_geometry")] string[] placementIds,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.ExperimentMirror, Arguments(experimentId, placementIds, null), cancellationToken);

    [McpServerTool(Name = "experiment_set_placement"), Description(
        "Place one instance inside a private experiment copy: absolute X, Y in " +
        "millimetres, angle in degrees clockwise, optional mirror flag (only for " +
        "parts with mirroring enabled), and optional target 0-based sheetIndex.")]
    public Task<string> ExperimentSetPlacement(
        [Description("Experiment id from experiment_create")] string experimentId,
        [Description("Placement id from get_session or get_geometry")] string placementId,
        [Description("Absolute X in millimetres")] double x,
        [Description("Absolute Y in millimetres")] double y,
        [Description("Rotation in degrees, clockwise positive")] double angle = 0,
        [Description("Mirror the part; requires operator permission on this part")] bool mirrored = false,
        [Description("Optional target 0-based sheet index; omit to keep current sheet")] int? sheetIndex = null,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.ExperimentSet, new { experimentId, placementId, x, y, angle, mirrored, sheetIndex }, cancellationToken);

    [McpServerTool(Name = "experiment_batch_set"), Description(
        "Atomically apply multiple placement updates (including sheet transfers) inside " +
        "a private experiment copy with a single final evaluation. If any item fails, " +
        "all changes in the batch are rolled back.")]
    public Task<string> ExperimentBatchSet(
        [Description("Experiment id from experiment_create")] string experimentId,
        [Description("Non-empty list of placement updates")] BatchPlacementInput[] placements,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.ExperimentBatchSet, new { experimentId, placements }, cancellationToken);

    [McpServerTool(Name = "experiment_add_sheet"), Description(
        "Add an empty sheet to a private experiment copy and return its 0-based index.")]
    public Task<string> ExperimentAddSheet(
        [Description("Experiment id from experiment_create")] string experimentId,
        [Description("Optional material name; defaults to the first sheet or part material")] string? material = null,
        [Description("Optional thickness in mm; defaults to the first sheet or part thickness")] double? thicknessMm = null,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.ExperimentAddSheet, new { experimentId, material, thicknessMm }, cancellationToken);

    [McpServerTool(Name = "experiment_remove_empty_sheets"), Description(
        "Remove empty sheets from a private experiment copy (always keeping at least " +
        "one sheet) and reindex remaining sheets.")]
    public Task<string> ExperimentRemoveEmptySheets(
        [Description("Experiment id from experiment_create")] string experimentId,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.ExperimentRemoveEmptySheets, new { experimentId }, cancellationToken);

    [McpServerTool(Name = "experiment_evaluate"), Description(
        "Evaluate a private experiment copy: conflicts, validation, utilization, " +
        "cut length. Compare with evaluate_layout on the live layout.")]
    public Task<string> ExperimentEvaluate(
        [Description("Experiment id from experiment_create")] string experimentId,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.ExperimentEvaluate, new { experimentId }, cancellationToken);

    [McpServerTool(Name = "experiment_discard"), Description(
        "Delete a private experiment copy you no longer need.")]
    public Task<string> ExperimentDiscard(
        [Description("Experiment id from experiment_create")] string experimentId,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.ExperimentDiscard, new { experimentId }, cancellationToken);

    [McpServerTool(Name = "propose_experiment"), Description(
        "Submit a validated experiment to the operator. Requires the revision id " +
        "you based the experiment on; it must still match the live layout. The " +
        "proposal appears in the Consysto Nesting window and the layout changes " +
        "only after the operator presses Apply. You cannot apply it yourself.")]
    public Task<string> ProposeExperiment(
        [Description("Experiment id from experiment_create")] string experimentId,
        [Description("Revision id the experiment was computed on, from get_session")] string expectedRevision,
        [Description("Short note for the operator, what this proposal improves")] string? note = null,
        CancellationToken cancellationToken = default) =>
        Execute(NestingOperations.ExperimentPropose, new { experimentId, expectedRevision, note }, cancellationToken);

    [McpServerTool(Name = "set_mirror_permission"), Description(
        "Set the operator's mirror permission in part metadata. With all=true it " +
        "applies to every part. This changes what the optimizer and experiments " +
        "may mirror; it never moves a placement. The revision changes because " +
        "part metadata is part of it.")]
    public Task<string> SetMirrorPermission(
        [Description("Part index; omit when all=true")] int? partIndex = null,
        [Description("Apply to every part in the list")] bool all = false,
        [Description("true=allow mirroring, false=forbid")] bool allowed = true,
        CancellationToken cancellationToken = default)
    {
        if (all && partIndex != null)
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                ok = false,
                operation = NestingOperations.PartPermission,
                error = "Укажите либо all=true, либо partIndex."
            }, NestingProtocol.Json));
        return Execute(NestingOperations.PartPermission, new { partIndex, all, allowed }, cancellationToken);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static Dictionary<string, object?> Arguments(string experimentId,
        string[]? placementIds, object? extra)
    {
        var arguments = new Dictionary<string, object?> { ["experimentId"] = experimentId };
        if (placementIds != null) arguments["placementIds"] = placementIds;
        if (extra != null)
            foreach (var property in extra.GetType().GetProperties())
                arguments[property.Name] = property.GetValue(extra);
        return arguments;
    }

    private Task<string> Execute(string operation, object? arguments = null,
        CancellationToken cancellationToken = default) =>
        WrapAsync(() => transport.CallRawAsync(operation, arguments, cancellationToken), operation);

    private async Task<string> WrapAsync(Func<Task<string>> action, string operation)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (NestingIpcException ex)
        {
            return JsonSerializer.Serialize(new { ok = false, operation, error = ex.Message },
                NestingProtocol.Json);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new
            {
                ok = false,
                operation,
                error = "Consysto Nesting недоступен: " + ex.Message,
                hint = "Откройте Consysto Nesting или переключите режим на headless через set_mode(\"headless\").",
                pipe = transport.PipeName
            }, NestingProtocol.Json);
        }
    }
}

public sealed record BatchPlacementInput(
    [property: Description("Placement id from get_session or get_geometry")] string PlacementId,
    [property: Description("Absolute X in millimetres")] double X,
    [property: Description("Absolute Y in millimetres")] double Y,
    [property: Description("Rotation in degrees, clockwise positive")] double Angle = 0,
    [property: Description("Mirror the part; requires operator permission on this part")] bool Mirrored = false,
    [property: Description("Optional target 0-based sheet index; omit to keep current sheet")] int? SheetIndex = null);

public sealed record CustomPriceRateInput(
    [property: Description("Material name or wildcard, e.g. '*' or 'Ст3'")] string Material = "*",
    [property: Description("Thickness in mm (0 = any)")] double ThicknessMm = 0,
    [property: Description("Cutting price per meter")] double CutPricePerMeter = 0,
    [property: Description("Price per pierce")] double PiercePrice = 0,
    [property: Description("Metal price per kg")] double MetalPricePerKg = 0,
    [property: Description("Metal price per m2")] double MetalPricePerM2 = 0,
    [property: Description("Bend price")] double BendPrice = 0);

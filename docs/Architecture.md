# Architecture and project map — Consysto Nesting

Updated: 2026-12-03. Current test baseline: Preview 0.1.58.

## Product workflow

`DXF / sheet-metal IPT → normalize and inspect → assign CUT/ENGRAVE/BEND semantics → PartDefinition + material/thickness → LayoutSession → optimizer / manual editing → independent safety validation → DXF or LXDS / XLSX report`.

Desktop is the operator-facing application. Core owns domain state and geometry. CAD automation is isolated in bridge processes. MCP can inspect and propose experiments but cannot silently mutate the operator's active layout.

## Solution projects

| Project | Responsibility | Important boundaries |
|---|---|---|
| `Consysto.Nesting.Core` | Part/sheet model, DXF parser and layer mapping, geometry, optimizer, safety validation, layout session, project persistence, sheet graphics, production analysis/report export | Independent of installed CAD applications and UI |
| `Consysto.Nesting.Desktop` | WinForms shell, WebView2 workspace, dialogs, file import, manual editing, settings, visual state, exports | UI delegates layout mutations to Core/session; geometry rules do not belong in JS |
| `Consysto.Nesting.InventorBridge` | Isolated COM worker: probe and sheet-metal IPT flat-pattern export | Never modify source IPT; only close/quit process/document owned by worker |
| `Consysto.Nesting.Ipc` | Local protocol and named-pipe transport | Versioned messages; validate revisions and command payloads |
| `Consysto.Nesting.Mcp` | MCP server for session/geometry/conflicts/history, evaluation and private experiments | Proposal requires operator approval in Desktop; no direct apply tool |
| `Consysto.Nesting.Smoke` | Core, geometry, persistence, export and production checks | No CAD UI dependency for core checks |
| `Consysto.Nesting.UiSmoke` | WinForms/WebView2 workflow and interaction tests | Requires valid DXF fixture and Windows desktop runtime |

## Core domain/data flow

1. `DxfParser` reads supported DXF entities while preserving analytic source geometry where possible.
2. `DxfLayerMapping` inspects layers and maps them explicitly to CUT, ENGRAVE, BEND or IGNORE. A single-layer import path defaults to CUT; ambiguous multi-layer files require operator mapping.
3. `PartDefinition` stores normalized geometry and metadata: name, material, thickness, quantity and mirror permission.
4. `LayoutSession` is the authoritative mutable layout owner. Commands create stable placement IDs, revision tracking, operation history and Undo/Redo.
5. Optimizers generate candidates; independent safety checks remain the final authority for sheet bounds, collisions and required gaps.
6. `NestingProjectStore` persists `.cnest` state, including embedded geometry and sheet graphics where supported.
7. Exporters write DXF/LXDS; production analysis computes estimates and `ProductionReportExporter` writes XLSX.

## Geometry and search modules

The codebase contains contour-aware optimization, not only rectangle packing. Relevant modules include:

- `IrregularNestingOptimizer`, `GlobalNestingSearch`, `AdaptiveAlnsSearch` — candidate generation, global ordering/search and adaptive destroy/repair.
- `ContourGroupSearch`, `ContourPocketRefiner`, `RemnantOrientationRefiner`, `SkeletonContourPacker`, `SparrowSeparationSolver` — contour groups, pockets/recesses, orientation and separation refinement.
- `MacroNestingEngine`, `PairCompositeBuilder`, `PairSeed`, `SheetRebalancer` — composite candidates, macro placement and sheet balancing.
- `LayoutSafety`, `DxfContourValidator`, `DxfIntersections` — independent geometry validation and diagnostics.

Do not infer production reliability from algorithm names or unit tests alone. Benchmark difficult real-world DXFs and retain independent validation.

## Desktop workspace

- `MainForm.cs` — WinForms lifecycle, import dialog, drag/drop, list and primary commands.
- `MainForm.WebView.cs` — WebView2 event bridge and asynchronous import/layer mapping.
- `NestingWebState.cs` — serializes session, geometry, graphics, remnants and production state for UI.
- `Ui/Workspace.html`, `Ui/workspace.css`, `Ui/workspace.js` — ribbon/workspace markup, styling and interaction logic.
- `LayoutEditorView.cs` — desktop-side editing façade and commands.
- `SettingsForm.cs`, `UiSettings.cs`, `PartMaterialForm.cs` — application and production settings/material metadata.

The document-level page must not scroll the entire window; scrolling belongs to internal panels. The CSS overflow/height fix has been made in the layout-fix work, but final visual confirmation in the user's environment remains outstanding.

## Inventor import flow (Preview 0.1.58)

1. Desktop accepts `.ipt` through the same interactive file-import flow as DXF.
2. `InventorImportService` locates the published bridge and requests flat-pattern export.
3. Bridge checks whether a separate Inventor process can be safely owned, copies the source IPT to a temporary directory, opens the copy, calls `Unfold()` if needed and exports R12 DXF using DataIO.
4. Bridge writes JSON metadata (material, thickness, source filename, source unchanged) and checks SHA-256 integrity.
5. Desktop inspects DXF layers, maps a single layer to CUT by default (or requests mapping for multiple layers), then creates a normal `PartDefinition` with original IPT filename, material and thickness.

Verified on a real sheet-metal IPT (`Лестница приставная.001.ipt`): material Ст3сп, thickness approximately 3 mm, DXF output 106427 bytes, `SourceUnchanged=true`. Bridge probe and export pass. The complete interactive IPT→part list→nesting workflow still needs a dedicated end-to-end UI test. IAM and non-sheet-metal IPT are not supported.

## MCP safety boundary

MCP communicates over a per-user named pipe. Read operations expose session and geometry. Experiment operations work on a private copy. `propose_experiment` submits a revision-bound proposal; Desktop enters review mode and the operator explicitly applies or rejects it. A stale proposal must be refused. See [MCP-BRIDGE.md](MCP-BRIDGE.md).

## Build and verification

```powershell
dotnet build ConsystoNesting.sln -c Release --no-restore -v:q
dotnet run --project tests/Consysto.Nesting.Smoke -c Release
dotnet run --project tests/Consysto.Nesting.UiSmoke -c Release -- <path-to-dxf>
.\tools\smoke-startup.ps1 -Exe .\build\preview-0.1.58\Consysto.Nesting.Desktop.exe
git diff --check
```

Last recorded verification (2026-12-03): Release build 0 errors; Core Smoke 674/674; UI Smoke PASS with valid DXF fixture; Inventor `--probe` PASS; real IPT export PASS with source integrity preserved; Preview 0.1.58 startup PASS; no PDB files in published preview.

## Roadmap — execution order

1. **Finish IPT import:** automate UI→bridge→part metadata→nesting; test cancellation, bridge errors, temp-file cleanup and coexistence with a user Inventor session.
2. **IAM import:** traverse assembly occurrences, respect suppression/visibility and model states, aggregate identical parts and quantity, initially extract supported sheet-metal components only.
3. **Nesting quality:** regression corpus of difficult customer DXFs, benchmark sheet count/utilization/runtime, improve cascade pocket rearrangement while retaining strict safety checks.
4. **Manufacturing fidelity:** improve remnant geometry, kerf/process metadata and CAM handoff; do not label estimated time as machine-accurate.
5. **Additional CAD adapters:** SolidWorks and KOMPAS only after a real API extraction test, not merely COM registration.
6. **Productization:** installer, licensing, onboarding and release process after core workflows are stable.

## Related documents

- [Project index](PROJECT-INDEX.md)
- [Work summary 2026-12-03](WORK-SUMMARY-2026-12-03.md)
- [Inventor adapter](INVENTOR-ADAPTER.md)
- [MCP bridge](MCP-BRIDGE.md)
- [Release 0.1.58](RELEASE-v0.1.58.md)
- [Release 0.1.57](RELEASE-v0.1.57.md)

# Consysto Nesting — isolated technical prototype 0.1

Independent Windows desktop application for sheet nesting. Separate repository from `D:\PROJECTS\ConsystoFlatPattern`; the existing Inventor add-in and its installation are not modified.

## Current prototype

- Windows Forms desktop executable (.NET 8), drag-and-drop or dialog-based DXF import.
- Strict DXF validation using **copied and independently built** `DxfParser`, `DxfContourValidator`, and `DxfIntersections` from the existing Consysto FlatPattern Geometry codebase. Copies are in `src/Consysto.Nesting.Core/Geometry` and must be synchronised deliberately, never overwritten automatically.
- Only explicit millimetre DXF (`$INSUNITS=4`) and supported closed 2D cutting contours on `CUT`, `CUTTING`, `IV_OUTER_PROFILE(S)` and `IV_INTERIOR_PROFILE(S)` layers are accepted. Unknown entities, critical contour defects and MARK/ETCH are blocked. No silent guesses about units or layers.
- Quantity per part and adjustable sheet dimensions/gap/margin.
- **Baseline rectangle shelf packing** without rotations; safe separations by bounding boxes. NOT an optimized irregular polygon nesting engine.
- Exact supported LINE, ARC and CIRCLE cutting primitives preserved on the exported sheet DXF. The preview uses sampled curves only for display; exported geometry remains exact. Reparse and validate output; existing files are never overwritten.
- Read-only CAD installation discovery using COM ProgID registration and Windows uninstall metadata: Autodesk Inventor, SolidWorks, KOMPAS-3D. This does NOT activate CAD or claim native import readiness.

## Not available yet

- Actual extraction from IAM/IPT, SLDASM/SLDPRT, A3D/M3D/CDW (adapters are interface-only).
- SVG, CDR, DWG import.
- Irregular-polygon nesting, rotations, part-in-hole placement, common-line cutting, remnant sheets, manual moves.
- Materials/thickness grouping, grain direction, tool kerf compensation, lead-in/out, CAM postprocessors.
- Subscriptions, billing, installer, Caramel theme integration.

**Do not use this prototype as a final manufacturing CAM solution.** Operators must verify units, contours, process constraints, cutting sequence and toolpath in their CAM software.

## Build and check

```powershell
dotnet build .\src\Consysto.Nesting.Desktop\Consysto.Nesting.Desktop.csproj -c Release
dotnet run --project .\tests\Consysto.Nesting.Smoke\Consysto.Nesting.Smoke.csproj -c Release
```

To test the full import/export flow against diagnostic DXF data:

```powershell
dotnet run --project .\tests\Consysto.Nesting.Smoke\Consysto.Nesting.Smoke.csproj -c Release -- 'D:\PROJECTS\ConsystoFlatPattern\artifacts\diag-20261119'
```

Double-click `build\preview\Consysto.Nesting.Desktop.exe` (requires the .NET 8 Windows Desktop Runtime). Source code is in `src`, tests are in `tests`.

## Startup fix (2026-11-19)

- Fixed WinForms `NumericUpDown` initialization: minimum and maximum are assigned **before** the initial value (otherwise the default Max=100 throws for a 3000-mm sheet).
- Fixed `SplitContainer` initialization: `PanelMinSize` and `SplitterDistance` are set **after** the form is shown and has actual layout dimensions, not when its default size is 150 pixels.
- Added `%LOCALAPPDATA%\Consysto\Nesting\startup-errors.log` on fatal startup exceptions.
- `tools\smoke-startup.ps1` launches the published executable and requires a non-zero Win32 main-window handle and the expected window title. Merely seeing a live process is not enough.

## DXF layer assignment (0.1.1)

1. `Добавить DXF` or drag the file onto the main window.
2. The layer dialog lists source layer names, object counts and actual geometry. Choose `Рез`, `Гравировка`, `Линия гиба`, or `Игнорировать` for **each** layer; `Не назначено` is blocking. Layer `0` defaults to `Не назначено`.
3. `Применить и импортировать` verifies the chosen cutting contours are closed. Open engraving lines are allowed.
4. With a selected imported part, `Слои...` reopens its mapping and revalidates its geometry.
5. If adding several files, an unchecked-by-default checkbox may explicitly reuse mappings **only for files with identical sets of layer names in the same import operation**.
6. Exported DXF has separate `CUT` (cutting) and `ENGRAVE` (marking) layers; `BEND` and `Игнорировать` are not exported in 0.1.1. All original DXF files remain unchanged.

The working test file `(2)ST-DV.02022026.001(0g0,5)_1.dxf` has 16 `LINE` entities on layer `0`, forming four rectangular loops. Mapping `0` to `Рез` yields the expected 843 x 638 mm bounding size; it passes contour verification and DXF roundtrip export. This result does **not** establish full CAM or cut-order readiness.

The fixed preview is published in **both** `build/preview/` and `build/preview-0.1.1/`. The versioned folder is retained for rollback/isolation. Run `tools/smoke-startup.ps1` to verify the actual main window, and `tests/Consysto.Nesting.UiSmoke` to verify the layer dialog on the test DXF.

## Manual nesting v0.1.2 (2026-11-19)

Interactive placements work **on the DXF layout canvas** and are exported into rotated/moved exact CUT and ENGRAVE DXF paths.

- Left-click a part to select; keep pressed and drag to reposition. A red outline indicates a forbidden intermediate position. On release, a forbidden drag is rolled back.
- Mouse wheel: rotate selected part in 15-degree increments. `Shift + wheel`: 1-degree increments. Toolbar buttons: ±15 degrees and clockwise 90 degrees.
- Keyboard while canvas is focused: `Q` / `E` rotate ±15 degrees (`Shift`: ±1 degree), arrow keys move by 1 mm (`Shift`: 0.1 mm), `Ctrl+Z` undoes the last successful move or rotation.
- `Ctrl + wheel`: zoom around mouse cursor. Hold middle mouse button to pan. Double-click empty canvas to fit the whole sheet.
- `PNG` exports a snapshot of the currently visible layout (useful for showing a manual rearrangement).
- Bounding boxes may overlap if **real cut contours** do not intersect. A small part can be placed inside a sufficiently large interior cutout. The interactive verifier uses chord approximations to test collision/clearance (max chord deviation 0.01 mm and 0.03 mm safety guard). Exported arcs, lines and circles retain exact source primitives, and safety is rechecked before writing.
- The initial automatic placement is still basic shelf/bounding-box packing: this release adds manual optimization, not an advanced auto nesting solver. For safety, overly complex geometry is rejected rather than approximated too coarsely. Separate cut-inside-hole/gap tests are included.

**Important:** This is still a technical preview, not a CAM-certified production tool. Material/thickness/grain grouping, tool compensation, cut order, and engraving placement relative to complex hole boundaries are not yet production-validated. Use the output only after a separate CAM check.

The standalone build is published in `build/preview-0.1.2/`; the older 0.1.1 instance was not stopped or overwritten while it remained running.

## Multiple selection and alignment v0.1.3 (2026-11-20)

- Drag a frame **left to right** across empty sheet space: only parts *fully enclosed* by the rectangle are selected (blue, solid-line frame).
- Drag a frame **right to left** across empty sheet space: parts *touched by* the rectangle are selected (green, dashed frame). The crossing test uses real CUT contours, including holes, not only bounding boxes.
- Ctrl-click / Shift-click a part to add/remove it from the selection. Ctrl+A selects all parts on the current sheet. Clicking blank space clears selection unless Ctrl/Shift is held.
- Drag any selected part to **move the whole selected group**. Mouse wheel rotates the whole group around its overall center by 15 degrees (Shift: 1 degree). Toolbar "Каждую 90°" rotates all selected objects individually around their own centers. Q/E, arrows, Shift fine-moves, Ctrl+Z work on the selected group.
- **Выровнять ▾** aligns chosen left/right/top/bottom/center X/center Y to the *last selected (active) part*, which remains stationary. **Интервалы ▾** distributes three or more objects with equal edge-to-edge gaps along X/Y.
- Commands are atomic: any overlap, insufficient requested gap or exceeding sheet margin rejects and fully restores the group. Drag previews are red when invalid; releasing the mouse rolls them back.
- **Вписать лист** resets pan/zoom; **К выделенному** zooms to the selected group.
- **Проект ▾** opens/saves .cnest project files: part paths relative to project, SHA256 of source DXFs, layer assignments, material/thickness metadata, sheet settings, every placement and angle. Opening revalidates sources and fails if a DXF changed. Does not embed source DXF bytes.
- DXF export retains exact line, arc and circle source geometry after transformations; geometry is checked before writing. PNG snapshots remain available.

This remains a technical preview, not CAM-certified nesting. Automatic irregular-polygon optimization, grain, material/thickness grouping, machine kerf, cut order and advanced collision cases require further development. User-arranged results must still be inspected in the target CAM application.

v0.1.3 preview is published separately to build/preview-0.1.3, keeping 0.1.2 unchanged.

## Irregular polygon nesting v0.1.4 (2026-11-20)

The new **Оптимизировать** button uses actual CUT geometry rather than the
part bounding rectangles. The previous **Простая** mode remains available as
a fallback and comparison.

- Clipper2 2.0.0 (Boost Software License 1.0) is a pinned .NET dependency.
  Approximate closed polygons are built from the DXF's LINE/ARC/CIRCLE
  primitives (35-micron maximum arc chord error), then normalized with
  even-odd handling for holes. The original DXF geometry is never replaced.
- The optimizer builds No-Fit-Polygon contact candidates using Clipper2
  Minkowski sums, sheet skyline contact candidates, and vertex alignment
  proposals. Candidate placement undergoes a Clipper2 material intersection
  precheck (including interior holes) and the original independent
  LayoutSafety gap, overlap and sheet-boundary validation.
- Several deterministic ordering trials and allowed rotations (90, 45,
  30, 15 degree increments) are evaluated. The best result is kept; safe
  shelf placement is used as fallback if it remains better. Results are
  optimized for fewest sheets and the smallest occupied rectangular envelope.
- Search runs on a background worker. Users can choose 15, 30 or 90 seconds,
  see progress and press **Стоп**. The previous layout is left untouched
  when canceled, when the optimizer fails, or when a proposed layout is no
  better. Existing manually arranged layouts prompt a reminder to save.
- The final status shows the number of sheets, material utilization
  (material area divided by total used sheet area), elapsed time and
  bounding footprints. The graphical layout is fully editable afterward,
  with every operation supported by .cnest save and exact DXF export.
- The current solver supports 1–1000 individual part instances from
  DXF and requires a single material/thickness group. Mixed material
  batches are explicitly blocked. Other CAD adapters and full production
  CAM verification are not part of this release.

### Reproducible QA results

- Complementary polygon test: L-shaped part and nested rectangular
  part: 2 sheets with bounding-box packing, 1 sheet using NFP.
- Circular hole test: 100 mm OD annular part with 60 mm ID and
  a 20 mm square: 2 sheets with the shelf mode, 1 sheet with NFP.
- Real FlatPattern diagnostics: 16 accepted DXFs and 3 blocked as
  geometrically invalid. For a 1000 × 800 mm sheet, 8 mm separation and
  10 mm edge margins: 3 sheets with the simple mode; 2 sheets with NFP.
  On a 3000 × 1500 mm sheet, both need 1 sheet, but the occupied bounding
  rectangle decreases from about 2928 × 781 mm to 1253 × 781 mm.
  The particular 3-trial benchmark was approximately 4–6 seconds.
  Improvements may vary with input order and cut geometry.
- Independent post-placement verification and exported DXF roundtrip checks
  are included. Original diagnostic input DXFs are never modified.

CAUTION: This is a genuine irregular geometric nesting prototype,
but not a production-certified CAM engine. Kerf compensation,
grain directions, material grouping, automatic cut ordering, reusable stock
inventory, and further large-scale reliability work are outstanding.
Always validate output in target CAM before cutting.

## Consysto Nesting v0.1.5

Added draft-friendly free placement (temporary overlap remains editable),
red errors and export lock, undoable group mirroring with explicit operator
opt-in, copy/cut/paste between sheets with quantity accounting, adding
sheets, and reversible cross-sheet moves. CNEST can reopen invalid drafts
but production DXF export still requires a completely valid layout.

The optimizer first tries 120 fast MaxRects global ordering/rotation
variants. For the real 43-file April 2026 Platinum door set it finds
one 3000 x 1500 mm sheet (gap 8 mm, margin 10 mm), whereas both the
old shelf and old NFP required two sheets. Real DXF and editable CNEST
example are in build/demo-v015. More advanced GA/ALNS repair and
automatic mirroring are not yet included.

See docs/RELEASE-v0.1.5.md.

## Consysto Nesting 0.1.6: global search

The nesting core now combines deterministic MaxRects, order-preserving
genetic permutation search and large-neighborhood destroy/reinsert repair
of the part sequence. The independent geometry validator remains the
final gate. User-edited valid layouts are protected as optimization
incumbents. Objective: fewest sheets, then biggest useful rectangular
stock-edge remnant (at least 100 mm width), then compactness.

Part-level opt-in to mirrored irregular NFP proposals is stored with
each original .cnest source. Unauthorized parts remain unmirrored; no
default automatic reflection. See docs/RELEASE-v0.1.6.md.

## Consysto Nesting 0.1.7 — ALNS and conflict visuals

- Active drag: red CUT contour, never a filled error rectangle.
- Released overlap: both or all involved CUT contours stay orange
  when the selection is cleared; they revert when the error is fixed.
- Independent per-sheet issue inspection uses the same required-gap
  broad phase as export validation, eliminating false orange warnings
  for parts exactly 8 mm apart.
- The optimizer now performs true fixed-layout partial repair with
  adaptive operator selection: six destroy methods, five repair
  methods, simulated-annealing acceptance of temporary worse valid
  states, and a protected global best. Full rebuilds and the existing
  genetic/NFP search remain available.
- See docs/RELEASE-v0.1.7.md for behavior, tests and limitations.

## Consysto Nesting v0.1.8

Fixes a regression where a part already involved in an intersection
could be dragged in the draft editor but could not be rotated.
The manual draft rotation, alignment and distribution operations now
forward the allowDraft permission to their common geometry transform.
Exact overlap diagnostics, Undo and DXF export protection remain.
See docs/RELEASE-v0.1.8.md.

## Consysto Nesting v0.1.9 — actual in-hole/in-recess nesting

After the fast MaxRects seed, the optimizer now tries placing
smaller parts inside real CUT-defined holes of larger parts and
interlocking pieces within open concave recesses. A second contour
refinement follows GA/ALNS. Original analytic DXF entities remain
unchanged; all nested proposals must pass exact gap/boundary
validation. See docs/RELEASE-v0.1.9.md.

## Consysto Nesting 0.1.10

Additional contour-aware LARGE NEIGHBORHOOD reconstruction: destroy
a set of placed parts, including occupants of a hole, then insert
the set in alternative orders and orientations, including
right/upward moves. Unlike v0.1.9's one-way pocket filling, the
new repair stage can shift an entire frame and insert a previously
blocking part into its opening. Strict geometry validation and
per-part mirror permissions remain mandatory. See
docs/RELEASE-v0.1.10.md for tests and current limits.

## 0.1.11 (work in progress) — command layer and read-only MCP bridge

The editable layout now has a single owner, `LayoutSession` in
`Consysto.Nesting.Core`: domain commands, stable placement ids, a
deterministic `RevisionId` and an operation journal with quality
metrics before and after each finished action. The desktop canvas
delegates every move, rotation, mirror, alignment, distribution,
sheet transfer, cut/paste and undo to it; the optimizer records
accepted and rejected attempts.

A separate `Consysto.Nesting.Mcp` process exposes the live layout to
an MCP client over a per-user named pipe: `get_session`,
`get_geometry`, `get_conflicts`, `get_history`, `evaluate_layout`.
It is strictly read-only and never drives the user interface;
`get_conflicts` distinguishes real material overlap from a gap below
the requested clearance.

Experiments run on a private copy inside the window: `experiment_create`,
`experiment_move/rotate/mirror/set_placement`, `experiment_evaluate`,
`experiment_discard`, then `propose_experiment` with the revision the
experiment was computed on. While a proposal waits, the canvas is
locked in review mode and shows a yellow bar; the layout changes only
when the operator presses «Применить». The apply is refused as stale if
the operator edited the layout after the proposal arrived. There is no
bridge operation to apply a proposal — only the window can. See
docs/MCP-BRIDGE.md.

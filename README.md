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

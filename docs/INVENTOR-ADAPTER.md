# Inventor adapter — Preview 0.1.58

`Consysto.Nesting.InventorBridge` is an isolated Windows worker used by Desktop to extract a sheet-metal flat pattern from an Inventor IPT file. The integration is connected to the normal interactive import flow (file dialog and drag-and-drop).

## Commands

- `--probe` checks whether `Inventor.Application` is registered. It does not activate Inventor.
- `--export <input.ipt> <output.dxf>` exports a flat pattern and writes `<output.dxf>.json` with material, thickness, source filename and source-integrity status.

## Import flow

1. `InventorImportService` invokes the companion bridge published with Desktop.
2. Bridge creates a unique temporary working copy of the IPT.
3. It starts/owns a separate Inventor COM process; if COM resolves to a process that existed before activation, it aborts rather than reusing or closing the user's session.
4. It opens the copied IPT, calls `Unfold()` when no flat pattern exists, reads material and thickness and writes R12 DXF using Inventor DataIO.
5. It checks SHA-256 of the original file and returns metadata.
6. Desktop inspects the generated DXF, maps its single layer to CUT by default (or requests layer mapping for multiple layers), and creates a normal `PartDefinition` with original IPT filename, material and thickness.

## Safety boundaries

- Original IPT is never opened for editing; all Inventor operations are performed on a temporary copy.
- Original source SHA-256 is checked before and after extraction.
- Only the process created and owned by the bridge is quit; the copied document is closed by the bridge.
- Output DXF is not overwritten.
- Temporary work files are removed by the bridge cleanup path.

## Verified test

On 2026-12-03 the published bridge successfully exported `Лестница приставная.001.ipt` from the Consysto demonstration project:

- Material: `Ст3сп`.
- Thickness: approximately `3.0 mm`.
- DXF output: `106427` bytes.
- Metadata: `Ok=true`, `SourceUnchanged=true`.
- `--probe`: PASS.
- Published Desktop startup smoke: PASS.

Core Smoke (674/674) and UI Smoke (PASS) also pass. These are separate checks; the complete IPT selection → imported part → calculated nesting path is not yet covered by a dedicated end-to-end UI test.

## Current limitations

- Sheet-metal IPT only.
- IAM assembly traversal, occurrence quantity aggregation and model-state selection are not implemented.
- Ordinary non-sheet-metal IPT is not imported as a 2D nesting part.
- A successful export from one real IPT does not guarantee every Inventor version, sheet-metal feature history or flat-pattern setting.
- The workflow is not a substitute for checking contours and manufacturing operations in the target CAM system.

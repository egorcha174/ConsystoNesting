# Architecture plan (2026-11-19)

## Separation of concerns

1. **Standalone Nesting.Core**: vendor-independent parts, 2D geometry, sheet definitions, placement, validation and exact DXF cut export. It must build without a CAD installation.
2. **Desktop**: lightweight Windows shell with a single workflow: input → quantity → material and sheet → nesting → validation → DXF. The current UI is a minimal WinForms prototype; the approved Consysto Caramel visual system can be integrated after the core stabilizes.
3. **CAD discovery**: read-only inventory, independent of native geometry extraction. Detection distinguishes 'installed' and 'COM registered' from 'tested and ready'. No native bridge is marked ready until an actual export can be verified.
4. **Future CAD bridges**: separate processes for Inventor, SolidWorks and KOMPAS. Use the installed vendor API; probe supported version, license capabilities and real flat-pattern extraction on a temporary copy, then communicate normalized part contours and metadata over a versioned local IPC protocol. No CAD should be launched at app startup.
5. **Future nesting optimizer**: swappable algorithm interface. Validate open-source licenses and performance. Use polygon approximations only inside the optimizer; retain original arcs and exact geometries in manufacturing DXF. Independent collision, gap and bounds validation required after optimizer output.
6. **Command layer and agent access**: the editable layout has one owner (`LayoutSession` in Core) with stable placement ids, a deterministic revision and an operation journal. UI, optimizer and external agents call the same domain commands. A separate MCP process reads the live session over a per-user named pipe; it never drives the user interface. Experiments run on a private copy; a proposal reaches the operator as a pending bar in the window, and the layout changes only after the operator presses Apply — the apply is re-checked against the revision and refused when the layout has changed since.

## Safety rules

- Never modify the original CAD file or source DXF.
- Failed unit identification, ambiguous cut layers, open geometry or unsupported entity: block export, show a clear reason.
- Separate source bounding geometry from placement geometry and from process compensation.
- No unsupported kerf or shared-edge transformations in the basic layout.
- No activation of the CAD COM server during discovery; keep native COM extraction in an isolated adapter process.
- Group by material and thickness **before** combining parts on a sheet (not implemented in 0.1, so the preview must not be used for production).
- Deliver the 199 RUB monthly subscription only after a stable standalone product and payment economics are validated.

## Roadmap

- 0.2: DXF layer/unit mapping UI; add SVG; metadata and material/thickness groups; improve import diagnostics.
- 0.3: true polygon nesting with NFP/Clipper2, rotations, holes, optimizer comparison and deterministic geometry tests.
- 0.4: production-grade output QA, source/cut equivalence, continuous integration of real customer DXFs.
- 0.5: actual Inventor bridge using existing FlatPattern export services; native COM helpers in isolated process.
- 0.6: SolidWorks and KOMPAS bridge on tested installed versions; direct CAD assembly scanning.
- 1.0: polished UI/installer/license/payment only after validation and pilot user feedback.

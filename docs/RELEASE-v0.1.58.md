# Preview 0.1.58 — Inventor IPT import

- Added IPT to the normal import dialog and drag-and-drop workflow.
- Inventor sheet-metal IPT files are copied to a temporary working file, unfolded in a separate Inventor process, and exported to DXF.
- The imported part keeps its source name, Inventor material, and sheet thickness.
- Generated DXF files are stored under the current user's LocalAppData so the imported geometry remains available to the project.
- Existing user Inventor sessions are not reused or closed; if COM resolves to an already-running process, the import is rejected safely.
- Original IPT integrity is checked with SHA-256 before and after export.

Limitations: IAM assemblies and ordinary non-sheet-metal IPT files are not supported by this first import path. A real export was verified on `Лестница приставная.001.ipt` (Ст3сп, approximately 3 mm, DXF 106427 bytes, `SourceUnchanged=true`). The complete interactive IPT-to-nesting workflow still needs a dedicated end-to-end UI test.


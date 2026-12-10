# Consysto Nesting 0.1.57 — production metrics and report

Prepared: 2026-12-03

## Production workflow

- Rectangular reusable remnants are detected on each sheet and displayed in the workspace. The search uses disjoint regions and treats part cutting envelopes and additional sheet CUT graphics as obstacles.
- Part material and thickness can be edited from the parts-list context menu.
- Production settings include material densities, cutting speed, engraving speed, pierce time, kerf allowance and minimum remnant dimensions.
- The production XLSX export contains three worksheets: summary, parts and sheets/remnants.
- The report includes net part area and mass, stock mass, rectangular remnant area/mass, estimated waste, CUT and ENGRAVE lengths, pierce count and estimated machine time.
- The companion MCP server is published under `mcp/` and shares version 0.1.57.0.

## Verification

- Release build: 0 errors.
- Core Smoke: 674/674 PASS.
- UI Smoke: PASS, including production settings controls, per-part material command, remnant data in WebView state and the production export entry.
- Published executable startup smoke: PASS; visible main window confirmed.
- Published assemblies: version 0.1.57.0; PDB files omitted.
- `node --check` and `git diff --check`: PASS.

## Calculation limits

- Rectangular remnants are conservative: obstacles use the axis-aligned bounds of each placed part and CUT graphic. Internal holes, concave pockets and other irregular offcuts are not yet classified as reusable rectangles.
- Machine time is an estimate from path length, configured speeds and estimated pierces. It does not simulate acceleration, rapid moves, lead-ins/lead-outs or machine-specific pauses; use CAM simulation for the production value.
- Unknown material names use 7850 kg/m³ as a fallback and are explicitly listed in the report warnings. Assign the actual density in production settings for reliable mass estimates.
- This is a technical preview, not a certified CAM system.

## Published folder

`build/preview-0.1.57/`

The previous folder was retained as `build/preview-0.1.57.pre-v3-20261203/` for rollback. No commit was created.

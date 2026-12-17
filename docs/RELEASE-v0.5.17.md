# Consysto Nesting 0.5.17

## Accessible, responsive workstation interface

- Increased the visual scale of commands, icons, labels, fields, and touch targets in both landscape and portrait orientations.
- Added adaptive ribbon overflow. Lower-priority command groups collapse into a **More** menu when the available width is insufficient. Original command controls are moved, not cloned, so their handlers and state are preserved.
- Moved the overflow popup to the page-level overlay and position it against the viewport, preventing it from being clipped behind the canvas or workspace panels.
- Ribbon layout responds to the actual available width and window resizing rather than relying only on screen orientation.
- Retained a usable portrait workstation canvas and edge-mounted Details and Sheets drawers.
- Grouped Cost Estimate, Export, and Reports on a dedicated **Cost & Reports** ribbon tab.
- Replaced the update action's corrupted text glyph with a stable refresh symbol.

## Additional capabilities and fixes

- Added RayTools `.nsp` project reading and writing with round-trip coverage for contours, layers, arcs, circles, kerf, and lead settings.
- Improved sheet layout handling, frame-hole packing, and multi-sheet optimization in the Core project.
- Kept kit-fill workflows, CAM controls, and the WebView2 command bridge covered by UI regression tests.

## Compatibility

- Windows 10/11, x64.
- Self-contained desktop installer; no separate .NET runtime installation is required.

## Validation

- Release build and installer packaging.
- Core smoke suite: 922/922.
- UI workflow smoke suite, including adaptive ribbon overflow, resize restoration, portrait workspace, dialogs, CAM, and settings.
- Startup smoke suite.

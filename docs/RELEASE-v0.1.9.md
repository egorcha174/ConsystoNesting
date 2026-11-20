# Consysto Nesting 0.1.9 — nesting in internal CUT openings

Release prepared on 2026-11-20.
Branch: feature/v019-contour-packing.

## Root cause addressed

Previously, finding any valid one-sheet layout through MaxRects caused
the optimizer to return without trying further irregular NFP placements.
The GA and ALNS loops worked mainly through rectangular positioning,
leaving even very large windows in G-, C-, and P-shaped sheet-metal
parts empty.

A real DXF from the 43-piece Platinum door set contains a frame
approximately 700 x 1297 mm with a genuine internal opening about
550 x 1167 mm. Earlier automatic layouts did not use this opening.

## Contour-pocket post-optimizer

- Derives holes from normalized CUT polygon rings (Clipper2 even/odd
  fill; true negative-area interior rings), not from bounding rectangles.
- Also proposes placements in the empty corners of large concave
  open contours such as C shapes, using exact geometric checking.
- For small pieces, proposes candidate positions along hole boundaries,
  at grid locations, and next to already inserted pieces.
- Tries permitted 90-degree rotations and, only for individually
  explicitly approved parts, optional mirrored candidates.
- Validates each candidate against all other parts using the full
  independent LayoutSafety cutting-edge and required-gap verifier;
  rejects boundary violations and unsafe clearance.
- Protects the source layout and all original DXF files; never
  changes the requested quantity of parts or source geometry.
- A contour pass runs after initial MaxRects, followed by GA/ALNS,
  then a final pass in any remaining time budget. Existing
  15/30/90-second limits and Stop cancellation remain active.
- Accepts only fully valid arrangements with better nesting quality.
  The preview can still be manually edited afterward.

## Test data

Input: real 43-DXF Platinum door batch from April 2026, sheet
3000 x 1500 mm, 8 mm required spacing, 10 mm outer margins.

- Previous 0.1.8: valid one-sheet but little nested geometry;
  user screenshot largest clean edge rectangle about 0.318 m².
- On the earlier one-sheet test artifact (0.336 m² clean edge stock),
  a dedicated contour pass placed NINE other parts into internal
  openings, producing a validated one-sheet layout and a roughly
  0.811 m² clean rectangular edge remnant in 4 seconds.
- On a later one-sheet integrated output, a second dedicated
  contour pass increased the remnant from about 0.533 to 0.905 m²
  in a 5-second experiment.
- These are test measurements, not guaranteed savings on other
  orders; automatic optimization remains heuristic.
- Synthetic core tests include a true internal rectangular
  aperture, a C-shaped open cavity, no source mutation, quantity
  preservation, exact DXF output roundtrip, and the previously
  premature return from the first one-sheet MaxRects solution.
- Independent production DXF validation remains mandatory.

## Limitations

- Not a certified CAM kernel; no kerf compensation or cut-order
  logic. Lead-ins, grain direction, bend orientation, front face,
  coatings and inter-part material/thickness compatibility require
  technological confirmation.
- Closed-hole and concavity pocket candidate generation is
  deliberately bounded to keep interactive optimization responsive.
- The heuristic does not guarantee a global optimum.
- Old 0.1.8 preview remains independently available for rollback.

## Verified integrated high-effort run (20 Nov 2026)
The full integrated 60-second solver budget on all 43 real DXFs returned
one sheet and a 0.905 m² clean rectangular edge remnant. Occupied
width: 2378.6 mm; raw material area 2.1005 m² (46.68% of one sheet).
Measured end-to-end solver time: ~58.87 seconds; exported and roundtrip
validated DXF: build/demo-v019-high/Platinum43_20261120_194453.dxf.
Editable source-backed layout: build/demo-v019-high/Platinum43_20261120_194453.cnest.
The previous user-visible 0.1.8 screenshot reported 0.318 m².
Clean edge stock is a rectangular strip, NOT the entire irregular
reusable scrap inventory. CAM checks and technological suitability
remain mandatory.

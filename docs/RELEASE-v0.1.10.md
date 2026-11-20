# Consysto Nesting 0.1.10 — group-aware contour reconstruction

20 November 2026

## Problem and engineering change

Version 0.1.9 put some parts into CUT-defined holes and concave
recesses, but it was primarily a one-part, left-only greedy method.
It could not exchange an already nested part with a bigger one when
moving the surrounding frame or the existing occupants was necessary.

The new ContourGroupSearch is a distinct large-neighborhood
reconstruction stage after the initial pocket pass, GA, adaptive
ALNS, and a second pocket pass. It operates on complete placements.

* Destroys groups of 2–7 parts selected by stock exposure, spatial
  proximity, size, random sampling, or targeted internal-opening
  occupancy (including rightmost candidates to reflow into holes).
* Rebuilds groups in different large-first, small-first, spatial and
  randomized orders; can move frames and occupants left, right,
  up or down, with 90° or the configured rotation increment.
* Proposes coordinates based on real CUT-ring holes, concave
  recesses, stock boundaries and neighboring placed shapes.
* Does not accept the first viable position unconditionally:
  checks alternative orientations and locations and ranks them.
* Preserves unmodified fallback positions for other group members
  in most reconstruction attempts; some attempts deliberately allow
  temporarily displaced old locations to enable real swaps.
* Keeps a current candidate for exploration and an independent best
  complete layout; simulated annealing can accept worse but still
  safe intermediate maps, never export overlapping contours.
* Only uses mirrored variants when the corresponding part grants
  AllowAutoMirror. Existing manual reflected placements are retained.
* Checks 8 mm spacing, sheet boundaries, original quantities and
  source-geometry invariants with LayoutSafety before accepting
  every reconstructed group. Cancellation and time budgets apply.

This complements—not replaces—the previous adaptive ALNS.
It remains a heuristic and cannot prove global optimality.

## Confirmed group-only regression

Synthetic fixture: an outer frame with a large internal opening
is initially to the RIGHT, while a 180 x 150 mm panel is to its
LEFT. The old one-way ContourPocketRefiner cannot improve the
layout because the frame must move left and the panel must move
right into the frame opening.

New group reconstruction moves both, inserts the panel inside
the actual frame opening, improves the nesting objective, and
preserves the part count and every manufacturing gap.

The test checks that:
- the old greedy stage does not improve this fixture;
- the group stage does improve it;
- the frame moves left and the panel is geometrically inside;
- no unauthorized mirroring occurs;
- the input project remains unchanged;
- cancellation respects the user's request.

## Real production DXF benchmark

Control batch: 43 sheet-metal DXFs for the April 2026 Platinum door,
sheet 3000 x 1500 mm, clearance 8 mm, margin 10 mm.

* All 43 files imported, 0 blocked; preserved on ONE sheet.
* The 60-second integrated run found a clean rectangular stock-edge
  offcut of approximately 0.905 m², unchanged from v0.1.9.
* This does NOT mean the new group search improved that specific
  highly packed set. It protects the best incumbent while exploring
  additional feasible neighborhood swaps.
* Saved CNEST and exported DXF were independently read back.
* A separate 25-second standalone group run on the already optimized
  0.1.9 layout completed 82 group reconstructions without a further
  reduction in the objective.
* Compare remaining usable irregular stock and planned cut sequences
  in the CAM before real manufacturing.

Existing v0.1.9 remains intact for rollback. ConsystoFlatPattern
and the 43 original source DXFs are not modified.

## Limitations

- Automatic nesting is still not globally optimal on the user's
  example; its arrangement is not yet as good as an experienced
  technologist's manual nesting.
- NestingQuality currently prioritizes full-height/full-width
  clean rectangular edge remnants, not arbitrarily shaped remnants.
- Manufacturing kerf, cut order, heat distortion, rolling direction,
  coated face and bend constraints must be verified independently.

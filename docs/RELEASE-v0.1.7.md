# Consysto Nesting 0.1.7 — contour-only diagnostics and adaptive ALNS

Release date: 20 November 2026
Branch: feature/v017-alns-conflict-visuals

## Manual editing visuals

The three-frame user-reported regression has been addressed.

- During an active mouse drag, **only the selected CUT outline is red**.
  There is no translucent red fill or rectangular error box.
- On mouse release, ALL parts whose real cutting contours intersect or
  violate the minimum clearance remain **orange along the CUT contours**,
  including after the selection is cleared. Selected valid outlines are
  purple; ordinary cutting contours are blue.
- Revalidation after translate, rotate, mirror, paste, undo and switching
  sheets refreshes the conflict highlights. The inspector analyzes the
  whole current sheet and collects ALL conflicting parts, instead of
  returning only the first invalid pair.
- Exact minimum clearances (e.g. 8.00 mm) are valid; the diagnostics
  use the same geometric broad phase as the authoritative LayoutSafety
  validator. Interior cutouts remain eligible for properly spaced parts.
- Outside-sheet parts and geometrically unverifiable components are
  treated as draft errors. Export remains blocked until the whole layout
  is valid, independently of the colors.

## Adaptive ALNS search

New AdaptiveAlnsSearch runs on actual editable sheet placements, not
only a permutation chromosome. Each iteration removes a selected
subset, keeps the other placements fixed, and reinserts the subset.
A full-repacking repair operator is also available.

Six destroy operators:
1. Uniform random removal
2. Spatial neighborhood
3. Largest parts
4. Exposed stock-edge parts
5. Similar-sized parts
6. Targeted sheet evacuation

Five repair operators:
1. Greedy compact placement
2. Bottom-left placement
3. Regret-2 insertion
4. Preserve-existing-position repair
5. Full MaxRects repacking

- Separate roulette-wheel probabilities for destroy/repair.
- Adapt weights every 35 attempts, using success-based operator rewards;
  no successful operator becomes permanently dominant.
- Simulated-annealing acceptance permits temporary non-improving but
  fully geometrically valid states, while the globally best verified
  layout is never overwritten by a worse one.
- Every candidate respects allowed orientations, existing individually
  approved mirror permissions, exact cutting contours and margins.
- Rebuild attempts have individual ~220 ms limits so one difficult
  candidate cannot consume the whole optimization budget.
- The global search is integrated after the existing genetic stage;
  irregular polygon NFP remains the fallback for difficult batches.
- The user-selected total optimization horizon (15/30/90 seconds)
  is respected by each phase. The Stop button cancels the computation.

This is a practical ALNS with adaptive operators, simulated annealing,
fixed-placement partial repair and full reconstruction. It does not
guarantee the global optimum for every production nesting problem.

## Regression and benchmark

- 120/120 automatic core assertions passed, including synthetic tight
  fit, circular holes, mirror permissions, adaptive weighting,
  simulated-annealing acceptance, safety and cancellation.
- WinForms UI smoke verifies drag-red-only-contour, no filled area,
  persistent orange pairwise outlines after mouse release/deselection,
  and clearing the highlights by Undo.
- Real saved one-sheet project with 43 DXF sources, 3000×1500 mm stock,
  8 mm clearance: deliberate duplicate-cut conflict highlights exactly
  two parts (one pair), rather than mistakenly highlighting all 44
  due to an 8 mm broad-phase discrepancy.
- Real 43-part automatic benchmark retains one sheet and reopens
  the resulting .cnest with the exact number of part instances.
- The full solver still requires final validation by CAM. No
  kerf compensation, grain optimization or cut-order control is implied.

## Rollback

- v0.1.6 remains in build/preview-0.1.6, unmodified.
- v0.1.7 is published separately in build/preview-0.1.7.
- Original DXFs and the unrelated ConsystoFlatPattern sources are not
  modified by the development and benchmark processes.

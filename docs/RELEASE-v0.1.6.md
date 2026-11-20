# Consysto Nesting 0.1.6 — global search and mirror permissions
2026-11-20

## Global optimization

- Retains the fast, proven MaxRects and irregular Clipper2/NFP solvers.
- Adds a deterministic genetic search over part permutations and the 0°/90°
  orientation bit. Includes order-preserving recombination, diverse placement
  policies, local swaps and large-neighborhood removal/reinsertion followed
  by a full deterministic repack.
- This is GA with ALNS-like large-neighborhood reconstruction, **not** a
  full adaptive ALNS implementation with learnt operator weights.
- The optimizer uses the user's valid current layout as a protected incumbent.
  A proposed layout is accepted only if it reduces the objective and passes
  independent LayoutSafety checking.
- Minimize sheet count first; among equally many sheets prefer a larger
  rectangular offcut along the right/top stock edge (minimum usable
  band width 100 mm), then reduce occupied envelope.
- Global search also operates on multi-sheet layouts to attempt consolidation.
  Search respects user-selected time limits and supports cancellation.

## Mirroring permissions

- For each source part separately, choose the new checkbox
  «Зеркало разрешено для этой детали в авторасчёте».
- Defaults to **off**, including all existing .cnest projects; permission is
  stored in new .cnest manifests and restored when reopened.
- When NFP is needed, both regular and mirrored polygon candidates are built
  only for authorized parts. The original DXF's exact arcs and contour
  geometry are preserved by the existing mirror-aware DXF export.
- The fast rectangular GA uses rotations but **does not itself select mirror
  genes**: mirroring is explored in the deeper irregular NFP stage. The
  additional mirror option is not a promise that it will always be selected.
- In production, mirroring may change the required part. Users must confirm
  face orientation, grain, bending, markings and coating independently.

## Benchmark: user's real 43-DXF Platinum set

Source: D:\РАБОТА\В РАБОТУ\30.04.2026\
Дверка Стовер Платинум левая угловая 800 (Солнечногорск)\DXF

Stock: 3000 x 1500 mm, 8 mm gap, 10 mm margins.

* All 43 original DXF files accepted in the independent diagnostic run.
* Baseline v0.1.4: two sheets; v0.1.5: one sheet.
* 0.1.5 clean edge rectangle: approximately 0.280 m².
* Extended diagnostic search reached approximately 0.336 m² in the longer test
  while keeping all 43 parts on one sheet; occupied bounding width
  no more than approximately 2776.6 mm in the intermediate run.
* Source DXFs remain unchanged. Diagnostic DXF is written and independently
  read back; the editable CNEST is reopened and checked.

The material/thickness metadata of source DXFs must be verified before
a combined production cut. This is not CAM certification. Kerf, grain,
cut order, part constraints and stock-remnant inventory remain future work.

## Rollback

* 0.1.5 remains untouched in build/preview-0.1.5.
* 0.1.6 is published separately in build/preview-0.1.6.
* No source code or files in ConsystoFlatPattern are modified.

In the final 2026-11-20 extended benchmark: after a ~7.5 s built-in GA phase,
 an additional 8-second GA/reinsertion phase yielded 0.336 m²
 clean edge offcut; the final DXF and CNEST project are in build/demo-v016.
Numbers vary with evaluation budgets and hardware; no optimality is claimed.

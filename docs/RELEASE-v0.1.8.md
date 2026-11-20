# Consysto Nesting 0.1.8 — unrestricted draft rotation

Release 20 Nov 2026.

## User-reported defect

In 0.1.7, manual drag could leave intersecting CUT contours in the
editable draft, and all conflicts were highlighted correctly. However,
rotating the selected part by 15 or 90 degrees from the toolbar failed
whenever the resulting layout remained invalid.

Root cause: LayoutEditorView.RotateSelected already passed
allowDraft: true into LayoutGroupCommands.Rotate, but its call to
TryTransform did not forward that flag; the low-level helper defaulted
to allowDraft: false and rejected the otherwise valid editor action.

The same forwarding omission existed in Align and Distribute.

## Fix

- Forward allowDraft from Rotate, Align and Distribute to TryTransform.
- In draft UI mode permit 15/90-degree rotations even when the
  original or transformed placement overlaps other parts, violates
  the gap, or lies partly outside the sheet.
- Strict low-level API calls without explicit allowDraft remain strict:
  geometry errors are rejected and transformed objects are rolled back.
- Preserve per-part and common-center group rotations, Undo, part
  selection, the persistent orange CUT-contour conflict highlighting,
  and the fully independent manufacturing DXF export lock.

## Tests

- Core regression test starts with two overlapping parts and another
  unaffected third part. Strict rotation is rejected; 90 and 15-degree
  draft rotations both succeed. A two-step Undo restores the exact
  starting state. Group draft rotation, draft alignment and export
  safety are also tested.
- Full WinForms UI test simulates a left mouse drag into another part,
  releases the mouse, then invokes 90 and 15-degree rotation. Both
  succeed, after which Undo restores the original intersecting layout.
  The two participating contours stay orange even when deselected.
- The real 43-DXF saved project is tested by adding a duplicate
  overlapping placement, rotating it 90 and 15 degrees, and undoing.
  The test then verifies that the original project is unchanged.
- No changes to GA or adaptive ALNS heuristics.
- Previous preview 0.1.7 retained separately for rollback.

Production DXF export still requires a fully valid layout and CAM review.

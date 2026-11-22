# Command layer and local MCP bridge (unreleased, 0.1.11 work)

Date: 22 November 2026

This document describes the domain command layer and the read-only local MCP
bridge. It is the foundation for AI-assisted nesting: an external agent must
see the same layout the operator sees, and must call the same domain operations
instead of clicking buttons.

## Why

Before this change the editable layout existed only inside the WinForms
control: `MainForm` held `parts`/`result`, `LayoutEditorView` mutated
placements directly and kept a private `Stack<EditSnapshot>` for Undo. There was
no revision, no stable identity for a placed instance and no record of what the
operator actually did. An external agent could not reliably address a placement
or tell whether the layout it saw was still the layout on screen.

## Layers

```
Consysto.Nesting.Desktop   WinForms shell, selection, rendering, Undo UX
        |  commands (Move, Rotate, Mirror, Align, Distribute, Transfer, ...)
        v
Consysto.Nesting.Core      LayoutSession: single state owner, RevisionId, journal
        |  read models (SessionSnapshot: Session/Geometry/Conflicts/History/Evaluate)
        v
Consysto.Nesting.Ipc       one request per named-pipe connection, newline JSON
        |
        v
Consysto.Nesting.Mcp       stdio MCP server, read-only tools
```

`Consysto.Nesting.Ipc` has no commands of its own: the desktop window supplies
the only handler, and that handler reads the live session on the UI thread.

### Stable identity

`NestingPlacement` has an `init` `Guid Id`. Every `with` transform (move,
rotate, mirror, sheet transfer) preserves it, so UI, optimizer and MCP address
the same instance. `.cnest` stores the id when present and rejects duplicates on
load; older projects without ids receive fresh ones. There is no format version
bump: the field is optional.

### Revision

`LayoutSession.RevisionId` is a SHA-256 prefix over sheet options, source part
metadata (quantity, material, thickness, mirror permission) and every
placement (id, part index, instance, origin, angle, mirror) in sheet order. It
is deterministic: returning to the same coordinates restores the same
revision. A revision therefore identifies a layout state, not a moment in time.

This is what a later apply step will compare against: an experiment computed on
one revision must be rejected if the operator has changed the layout since.

### Journal

Every completed operation is appended to `LayoutSession.Journal`:

* `kind` (`move`, `rotate`, `mirror`, `align`, `distribute`, `transfer`,
  `sheet-add`, `drag`, `cut`, `paste`, `undo`, `import`, `optimize`,
  `shelf`, `project-open`, `mirror-permission`, ...),
* human description in Russian,
* the stable ids of the affected placements,
* revision before and after,
* quality metrics before and after,
* whether the layout was valid afterwards and whether the operator accepted it.

Mouse movement is not journaled; only finished actions. A rejected command
changes neither the revision nor the journal. Failed optimizer runs are
recorded with `accepted=false` so an agent can see what was already tried.

The journal is in-memory (last 5000 entries); it is not yet written into
`.cnest`. Persisting it is a later step, once the record format is settled.

### Conflict classification

`LayoutSafety.InspectDetails` returns pair-level conflicts instead of a single
message:

| kind | meaning |
|---|---|
| `overlap` | real material intersection of CUT contours |
| `gap` | no intersection, but the clearance is below the requested gap |
| `outside` | the part leaves the usable sheet area (margin applied) |
| `unverifiable` | geometry too complex or invalid to verify |
| `options` | sheet parameters are not usable |

`LayoutSafety.Validate`/`ValidateAll` remain the export gate and are unchanged
in behaviour.

## MCP tools (read-only)

| tool | arguments | result |
|---|---|---|
| `get_session` | — | revision, options, parts, placements with ids, sheet summaries, validation, conflicts, evaluation, pending proposal |
| `get_geometry` | `partIndex?`, `toleranceMm` 0.001..20, `maxPointsPerContour` 8..20000 | sampled part contours and placement transforms |
| `get_conflicts` | — | every conflict with kind, sheet, indices and reason |
| `get_history` | `limit` 1..2000 | journal entries with revisions and metrics |
| `evaluate_layout` | — | sheets, material area, utilization, envelope, largest clean edge remnant, clear strips, total cut length |

All lengths are millimetres. Geometry sampling is for inspection only: the
manufacturing DXF is still written from the original analytic LINE/ARC/CIRCLE
entities.

## Experiments and the operator's decision

An agent cannot change the live layout. The flow is:

1. `experiment_create` — a private deep copy of the current layout (up to 8 at
   once, 30 minutes lifetime). The copy starts at the live revision and keeps
   the same stable placement ids.
2. Work only in the copy: `experiment_move` (delta), `experiment_rotate`,
   `experiment_mirror` (only for parts where the operator allowed mirroring),
   `experiment_set_placement` (absolute X, Y, angle, mirror in one step),
   `experiment_evaluate` (conflicts, validation, utilization, cut length),
   `experiment_discard`. Draft positions are allowed inside the copy.
3. `propose_experiment` — requires the `expectedRevision` the experiment was
   computed on. The workspace refuses the proposal when the live layout has
   changed since (stale revision), when part quantities or sheet options do not
   match, or when the copy still contains conflicts (overlap, gap, outside).
4. While a proposal is pending, the window shows a yellow bar with the offered
   utilization versus the current one, and the canvas switches to review mode:
   every editing command (drag, rotate, mirror, align, distribute, cut/paste,
   undo, new sheets) is refused until the operator decides.
5. The operator presses **Применить** or **Отклонить** in the window. Applying
   re-checks the revision once more: if the operator changed anything after the
   proposal arrived, the apply is refused as stale and journaled
   (`experiment-stale`) without changing the layout. A successful apply is
   journaled as `experiment-apply` with the ids of all changed placements.

There is deliberately no bridge operation and no MCP tool that applies a
proposal: only the window can do that.

## Running it

1. Start `Consysto.Nesting.Desktop.exe` and load or create a layout. The window
   hosts the pipe while it is open; closing the window stops the bridge.
2. Register the MCP server in the client, for example:

```json
{
  "mcpServers": {
    "consysto-nesting": {
      "command": "D:\\PROJECTS\\ConsystoNesting\\build\\preview-0.1.11\\mcp\\Consysto.Nesting.Mcp.exe"
    }
  }
}
```

Optional argument: `--pipe <name>` to talk to a non-default pipe (used by
tests and by a second instance).

If the desktop window is not running, every tool returns a JSON object with
`ok=false`, an `error` and a hint instead of failing the MCP session.

## Security and limits

* Pipe name `Consysto.Nesting.Session.<Windows session id>`, created with
  `PipeOptions.CurrentUserOnly`: only the same Windows user can connect.
* One request per connection, newline-framed JSON, 4 MB message cap.
* The MCP process never starts, closes or drives the desktop application and
  cannot change a layout.
* Measured on the real 43-part Platinum sheet (3000 x 1500, gap 8, margin 10):
  `get_session` 38 KB / ~1.4 s, `get_conflicts` ~0.05 s,
  `get_geometry` for one part ~0.2 s, `evaluate_layout` ~0.03 s.
  `get_session` cost is dominated by full geometry validation, not by
  serialization.

## Not implemented yet (next step)

* Journal persistence in `.cnest` and long-term operator strategy records.
* Any automatic decision by the agent: the operator still accepts every change.

## Verification performed

* `dotnet build ConsystoNesting.sln -c Release` — 0 errors.
* `tests/Consysto.Nesting.Smoke` — 198/198 (23 checks for ids, revision,
  journal, conflict classification, transfer and snapshots; 25 more for the
  experiment copy, revision-checked proposal, operator reject/apply and the
  stale-apply guard).
* `tests/Consysto.Nesting.UiSmoke` — full WinForms workflow still passes on the
  real DXF with the canvas delegating to `LayoutSession`.
* MCP over stdio, window closed: tools listed, calls answered with `ok=false`.
* MCP over stdio against a live host with the real 43-part project: session,
  conflicts (0), history, evaluation (46.678 % utilization, 904865 mm² edge
  remnant, 611.395 mm edge) and geometry all returned consistently.
* Full agent loop on the real 43-part project: `experiment_create`
  (base revision = live revision), `experiment_set_placement` of the smallest
  part into the free right strip (2965, 1443 mm), `experiment_evaluate` —
  valid, 0 conflicts; `propose_experiment` with a wrong revision refused, with
  the correct revision the proposal reached the host and appeared in
  `get_session` while the live placement stayed untouched; after the operator's
  apply the revision changed, the placement moved exactly as proposed, the
  history gained `experiment-apply` with 1 placement id, and there is no bridge
  operation an agent could use to apply a proposal itself.

# Retained Pattern grid presentation (UI3, #158)

This step changes presentation work, not the UI2 presentation authority,
recording/input chronology, or the PCM scheduler. Historical
[UI1 measurements](pattern-editor-responsiveness-baseline.md) and
[UI2 containment](playback-presentation-reconciliation.md) are unchanged.

## Invalidation and realized controls

The editor retains a presentation baseline of cursor address/field, expanded
effect selection and address, rectangular selection, grid focus and effective
palette inputs, alongside the last painted set of displayed playback rows.
It is not a second cursor, playback position, or recording authority.
Ordinary navigation contributes old/new addresses (one for a field change);
playback contributes the symmetric difference of old/new displayed row
memberships and corresponding headers. Selection adds up to four nonoverlapping
bands of each rectangle outside the intersection; playback shading takes
precedence. Focus affects cursor and selected addresses, not every cell.
Equivalent inputs and membership skip cell/header work. The original
volume-preview and effect-hint reconciliation still runs.

Actual displayed addresses are looked up in the existing control maps; there
is no search of every realized cell to locate a local change. Ragged unavailable
cells retain their reduced opacity and row shading, including playback shading;
they do not acquire cursor/selection or edit handlers. The underlying authored
row supplies major/minor shading. Row/selection/playback brushes are reused
within the owning editor, and assignments compare the effective property
value before writing. The independent source-tint and warning layers remain.

Initial grid realization, replacement and prefix rekeying invalidate the
baseline. After rekeying all controls and row addresses, reinitialize visible
presentation against current mappings. Local content repaint explicitly
reconciles that address's visual properties (including lifecycle Note/Octave)
and strip state; row mutation still touches only its affected cell suffix
and all displayed aliases. Existing global annotation/source/mapping analyses
are not speculative UI3 optimizations.

Strip state distinguishes geometry from normalized effective decoration.
Inactive fields/index/focus do not invalidate tabs. Cursor outlines update the
existing Borders/segments; inactive segments have no visible stroke. Empty
cursor placeholders are retained while applicable. Expansion/collapse, scroll
and changed sticker content may rebuild geometry; equal immutable effect
values and all view-model fields preserve tabs, and even equal-valued replacement
instances retire stale menu/drag targets without reconstructing identical tabs.
Ordinary refresh does not cancel drag or scroll, including playback shading.

## Menu lifecycle

Each placement target owns a lightweight ContextMenu shell. Avalonia's
normal context request invokes Opening; build that target's actual menu then
(26 choices for empty, 52 for populated, with original ordering/swatches/actions).
The explicit programmatic Open route is also supported. There is no retained
full tree of dormant command choices. Closing invalidates the session, and
deferred cleanup releases the items after routed event unwinding. Each
invocation checks the session, strip generation, placement/control identity,
current displayed occurrence and the immutable effect instance sequence
(important for adjacent identical-valued effects). Prefix rekey, grid
replacement, retirement, detached strip and stack changes invalidate old
actions. Clipboard/native modal continuations revalidate the original
displayed target after awaiting. On a right-click of a sticker the outer
cell's left-click navigation no longer destroys the target before the
context request; right-click does not need to move the keyboard cursor.
Keyboard context request on a focused effect field routes to the selected
expanded effect, otherwise first stack effect (the existing keyboard stack
command default), or empty strip. Actual popup/keyboard and native platform
behavior needs owner qualification.

## Diagnostics (schema 3)

Keep the same opt-in HERESY_UI1_CSV journal, capacity, duration/drop reporting
and clock. Schema 2 position, ownership, source age, handler/Stop and apply
event fields are unchanged. For historical files use their original schema.

- RefreshBegin a/b remain context row / realized **editable** border totals.
- RefreshEnd a–j remain elapsed ticks, row/realized editable-border totals,
  actual visited cells, SetVisualState calls, Rebuild calls, constructed tabs,
  populated menus, command choices, Rebuild ticks. Visits now count actual
  editable and ragged unavailable cells painted by the refresh, not the
  entire grid size; new ghost visits are possible in ragged contexts.
  Menu counts now include actual *empty* menu materializations as well as
  populated targets (previous empty menu construction was not counted).
- VisualWork with the matching refresh ID: a = actual visited headers,
  b = changed background/border/extent property assignments on retained
  controls, c = equivalent normalized strip-state calls, d = lightweight
  menu shells constructed. These property counts deliberately do not count
  initial control initializer writes or ancillary content/tooltip writes.
- HeadersBegin a = total realized headers (as before); HeadersEnd a =
  elapsed ticks, b = actual visited headers. Headers now participate in
  the common refresh scope, so its elapsed time includes them.
- MenuOpenBegin/End measure lazy menu-tree population: End a = elapsed
  ticks, b = materialized trees, c = command choices. This is not deferred
  popup layout or physical input-to-visible latency.

Headless work-count tests observe the actual operation sites without files,
timestamps or a timing assertion. No diagnostics were added to PCM paths.

## Owner native qualification: UI3-T7

Use the exact published UI3 implementation revision, and the same settings
as the UI1/UI2 runbooks (Ubuntu KDE X11; 1920x1128 client, 48 kHz stereo,
SDL3 native push/elastic target 60 ms, no audio overrides). Record any
differences. Keep private song, variants, CSVs outside the checkout.
Use fresh paths; never publish owner files.

```sh
git rev-parse HEAD
git submodule update --init --recursive
sha256sum /path/to/Heresy_Q1_RowMutation.hm.json
# expected fe63a0063a06377bb586711d98efba9a113c748822a3d9dbf7f92d16b124b4c4
python3 tools/ui1_fixture_variants.py /path/to/Heresy_Q1_RowMutation.hm.json /private/fresh-ui3-variants
dotnet build Heresy/Heresy.csproj -c Release
exe=$(dotnet msbuild Heresy/Heresy.csproj -p:Configuration=Release -getProperty:TargetPath)
exe=${exe%.dll}
HERESY_UI1_CSV="$HOME/ui3-a-cursor.csv" "$exe"
```

Use new CSV files and a fresh launch for each group; warm editor before
measurements. Wait for journal export to flush after each trial (tail -5;
reserved=flushed and zero drops expected). Return CSVs privately with test
labels and the exact git SHA. Do not hold an unresponsive workload for a
prolonged interval.

- **T7a dense A ordinary:** open standalone A on the original, Follow off,
  ordinary idle Note-field cursor near row 32, channel away from boundaries.
  At least 20 alternating Up/Down, 20 alternating within-cell Left/Right
  (e.g. Note/Octave), 20 Alt+Left/Right cross-channel motions. Keep selection
  empty; then try short arrow repeat. Observe field borders and focus. Return
  one trace if convenient, with the order and actual counts. Measure
  CursorBegin/End, RefreshEnd and VisualWork, not capture-frame delay.
- **T7b controls/scale:** repeat ordinary motion on dense-no-effects at
  identical dimensions, then the scaled-occurrences fixture's root A/B/A/B/A
  projection (400 rows x 8); note actual realized cells vs authored data.
  Record cold opening separately if visibly slow. No-effect and scaled
  traces should use separate CSV paths.
- **T7c interactions:** in disposable dense copy: grow/shrink rectangular
  selection via Shift arrows/Alt+B/E, clear Alt+U, click outside grid and
  back; ensure selection focus grays correctly, playback shading wins.
  Hover multi-effect, expand/collapse with Enter, select tracker fields,
  scroll overflowing stack, drag/reorder and capture-loss; verify outline
  continues during playback. Right-click an inactive cell, open real
  populated tracker/native/blank slot menus, select Before/After commands,
  insert blank slot/native, copy/paste, delete and edit native; use empty
  strip paste/insert, keyboard context-menu request (platform binding).
  Confirm actual targeted occurrence/index and stale menu dismiss/reopen.
  Test aliases, undo/redo, note/source/volume entry including provisional
  volume, 4/8 audition and Skip. Report visible feedback and any remaining
  cost separately (menu opening, content edit, scrolling/layout).
- **T7d/e dense A stop:** fresh launch each of Follow off and Follow on.
  F6, observe 5–10 seconds, F8 once. Observe prompt admission and successful
  Stop/current clear; report subjective audio continuity and warnings.
  Allow a brief recovery interval, terminate externally if necessary.
  Return both CSVs. Measure valid pass service, source observation age,
  actual visits/headers/rebuilds/menus/choices, outstanding obligation,
  F8 handler to Stop API entry and Stop API entry to return separately.
  UI2 measured 1381/1200 ms pre-entry (1380/1199 refresh alone) and
  125/87 ms Stop-only; target elimination of pre-Stop construction, not
  a claim that the transport or DAC has sub-frame latency.
- **T7f no-effect A/B/A and compatibility:** repeat UI2 no-effect
  occurrence/Follow/F7 tests, short F6/F8 stop and restart, both in-view
  and out-of-view F7 reveal, verify no stale highlights. Short moving
  recording/ordinary handoff and expanded/pending-volume Stop interaction
  in safe disposable song. Repeat simple usage with diagnostics unset
  (`env -u HERESY_UI1_CSV "$exe"`). Native Windows/macOS integrated parity
  and longer sustained operation belong to UI5 unless a UI3-specific menu
  issue requires immediate platform qualification.

Prior comparable ordinary cursor handler median/p95: 1036.72/1245.49 ms
dense A, 5.84/18.81 ms no effects, 3570.57/5587.76 ms scaled A/B/A/B/A.
Dense UI2 valid playback service median 904/989 ms. Target ordinary
stationary p95 ~16 ms or better and F8 pre-Stop UI work no longer
dominant (aspire <50 ms, no routine >100). Report actual failures and
causes, not timing assertions. Native T7 results **pending**. Localized
work-count predictions are not measured native performance.

## Qualification status

Owner-independent static checks and Python fixture/analyzer tests passed.
The implementation environment lacks a .NET SDK, so Debug compile, Release
tests (including new deterministic headless and existing UI2/row mutation
regressions), and platform CI must be verified on the published code.
No manual acceptance or physical input, layout, device cessation or
underrun claim is made. Do not broaden into UI4/UI5 without Arc Direction.

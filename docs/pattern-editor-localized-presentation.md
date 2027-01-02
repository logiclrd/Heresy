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
causes, not timing assertions. See the native qualification results below.

## Qualification status and native results (2026-12-29)

Implementation revision `8d012b127ab8902f259ca9a743c6438016940f20`,
parent `492cdba5f6f22041f1efcd0e9cebd5e10792c68c`.
Owner confirms all UI3-T7 tests passed using a Release build of that exact
implementation revision, with the same Linux/KDE X11 viewport and audio
configuration as UI2 (the reference settings in the runbook above).
Revision and settings are owner-confirmed, not embedded in the traces. All seven supplied schema-3
journals (9,877 records) have contiguous indices, final reserved = flushed,
and zero drops. Private source fixture/variants and raw traces are not published.

Owner-independent static checks and Python fixture/analyzer tests (3 + 5)
passed. No local .NET SDK was available; exact-implementation
[CI #2550](https://github.com/logiclrd/Heresy/actions/runs/52637747280)
passed all six jobs, including Debug solution compilation, Release test
suite, desktop host/versioned release checks, ARM64 shared codecs and
Windows/macOS MIDI smoke. Headless tests cover realized-grid local counts,
control identities, selection/focus/alias state, normalized decorations,
real deferred menu opens/reopen/target validity and drag outline retention,
together with existing regressions. Physical Windows/macOS desktop/menu
parity remains a later UI5 qualification.

### T7a/b: warm cursor service and work

Same Up/Down cohort definition as UI1, nearest-rank p95, paired handler
and nested refresh on the UI thread; includes discrete and repeated keys.

| Workload | Realized editable borders | Up/Down n | UI1 handler median/p95/max ms | UI3 handler median/p95/max ms | UI3 refresh median/p95/max ms |
|---|---:|---:|---:|---:|---:|
| Original A | 1,024 | 61 | 1036.72 / 1245.49 / 1247.40 | 0.575 / 3.875 / 24.724 | 0.052 / 0.091 / 0.105 |
| Dense no effects | 1,024 | 76 | 5.84 / 18.81 / 30.50 | 0.283 / 0.860 / 14.696 | 0.104 / 0.439 / 0.565 |
| Scaled A/B/A/B/A | 3,200 | 79 | 3570.57 / 5587.76 / 5587.76 | 0.585 / 6.690 / 24.549 | 0.059 / 0.104 / 0.151 |

All arrow cohorts (not just Up/Down): 163 / 204 / 199 handlers and one
refresh each, visit histograms 0/1/2 cells: 1/58/104, 0/79/125,
0/72/127. Every vertical movement visits two cells. Total 566 handlers,
921 actual cell/strip-state visits, zero header visits, strip geometry
rebuilds, tabs, lazy menu trees, choices or new shells. Owner reports
responsive navigation, key repeat, Follow and no visual discrepancy.
Six isolated arrow handlers in original/scaled traces exceeded 16 ms,
but each nested refresh was below 0.08 ms, with the cost before it.
No causal or calibrated ingress/render claim. All comparable p95 targets met.

### T7c: interaction

Owner reports selection/focus, playback precedence, hover/expand/scroll,
tracker/native drag (correct reorder), actual context-menu targeting and
actions, alias/edit/undo/redo, auditions and Skip passed. No perceived
delays. No CSV captured for this qualitative test, so no independent
menu-open/content-edit cost distribution. Existing usability candidates
for separate scope: Alt+Shift+arrows extend selection consistent with
whole-channel/ordinary row movement; cycle Alt+D/L at maximum; automatically
reveal selected expanded effect; drop destination marker; distinguish native
drag outline from its solid focused outline; keep expanded strip visible
during own context popup/Delete. User confirms Delete targets correctly even
if hover distance collapses the strip, and native drag actually reorders.
Prior source already lacked auto-reveal and destination marker; the same
white dashed overlay shares native selected border bounds in both versions
(likely masking, not a baseline physical reproduction). Hover collapse
predates UI3. No new UX behaviour was added to this step.

### T7d/e: dense playback and Stop

Same valid-route scope definitions as UI2. Owner reports continuous sound,
immediate F8 and no visual anomalies or warnings.

| Metric | UI2 off | UI3 off | UI2 on | UI3 on |
|---|---:|---:|---:|---:|
| Valid routes | 10 | 41 | 11 | 46 |
| Valid pass median ms | 904.317 | 0.178 | 989.082 | 0.180 |
| Valid pass max ms | 1208.246 | 3.135 | 1305.159 | 2.759 |
| Post-to-begin median/max ms | 76.283 / 188.064 | 0.036 / 0.104 | 83.499 / 116.576 | 0.038 / 38.744 |
| Source observation age median/max ms | 103.444 / 230.761 | 0.054 / 0.173 | 144.591 / 238.056 | 0.055 / 38.755 |
| F8 handler → Stop transport entry ms | 1381.426 | 1.296 | 1199.802 | 1.311 |
| Refresh inside Stop ms | 1380.373 | 0.078117 | 1198.765 | 0.077715 |
| Stop transport entry → return ms | 125.293 | 5.221 | 86.772 | 5.171 |
| F8 handler → transport return ms | 1506.718 | 6.517 | 1286.573 | 6.482 |
| Transport return → final null route ms | 1.783 | 0.648 | 1.745 | 0.352 |

UI3 valid service p95 0.565 / 0.370 ms, refresh median 0.139 /
0.135 ms. Exact contiguous row ranges 0–40 / 0–45 over first valid route
to F8 intervals 9.751 / 10.811 s. First highlight visits 9/8 cells
and one header (one additional independently affected cell in off trial);
every subsequent valid transition visits exactly 16 cells and two headers.
All valid playback refreshes construct no strip geometry, tabs, menu trees,
choices or shells. Stop refresh visits 8 cells and 1 header, makes 9
effective property writes and 8 equivalent strip-state calls, no construction.
Synchronous clear before Stop API entry; compatible null route during
await; latest final null after return. No valid row presented thereafter.

| UI3 journal | Invalidate / post / begin / end | Idle acquisitions / releases / successor | Last gate version routed |
|---|---:|---:|---:|
| T7d | 49 / 47 / 47 / 47 | 47 / 47 / 0 | 49 null |
| T7e | 54 / 51 / 51 / 51 | 51 / 51 / 0 | 54 null |
| T7f-1 | 320 / 304 / 304 / 304 | 304 / 304 / 0 | 320 null |
| T7f-2 | 61 / 51 / 51 / 51 | 51 / 51 / 0 | 61 null |

High-water queued/running/combined 1/1/1 for each; final counts all zero.
No historical replay or missed dense rows in captured intervals. One
Follow-on row-2 route was queued ~38.744 ms before entry; source age
~38.755 ms, not a long visual service. Actual F6 handler scopes
519.736/527.927 ms include start await and are not isolated opening,
compilation, transport-start or layout measurements.

### T7f: compatibility and diagnostics disabled

Owner reports all three subtests passed, including in/out-of-view F7,
Follow, recording to ordinary handoff, F8 with expanded/pending-volume
state, disabled-diagnostic ordinary operation.

- T7f-1 captures Sequence 6 A(occurrence 0) rows 0–127, B(1) 0–7,
  A(2) 0–94 before intentional Stop, then restart/F7: no alias confusion.
  Further F6/F7 routes include 0–17, repeat 17–21 after null, 35–46 and
  77–101. 291 valid routes, median/p95/max service
  0.122 / 0.234 / 11.451 ms; all visit 8/16 cells and 1/2 headers.
  All four Stop APIs returned, F8 handler→return 0.463–6.865 ms.
- T7f-2 (disposable 64×8 editor): 37 valid routes, 31 distinct source
  position/timeline observations; 6 snapshot updates in the same lifetime
  at row 37 and position version 6, snapshot generations 5,6,7,9,10,11.
  Their source timestamp ages reach 444.191 ms while retaining current
  row (not a historical callback backlog). Across distinct sources age
  median/max 0.055/0.147 ms. All valid service median/p95/max
  0.117 / 0.216 / 0.288 ms. Six valid routes cause no visual refresh,
  seven refreshes visit zero cells, remaining visit 8/16 cells. Three Stop
  APIs returned; F8 handler→return 0.458–9.576 ms. All last routes null;
  no full-menu trees or strip rebuilding during scoped refreshes.

### T8 evidence review: next-step candidate, not an implementation

Warm cursor and presentation costs are no longer the dominant problem;
no further speculative optimization of those paths justified. Owner
observes perceptible cold editor opening, especially concerns whole long
Sequences. Full broad initial reconciliation costs 7.57/8.48/19.70 ms
for original/no-effect/scaled in T7a/b. These scopes start *after*
the grid's creation, so not end-to-end opening measurements.
`RefreshGrid` first performs whole-projection warning/range/tint
analyses, then eagerly instantiates rows/cells/tabs and menu shells,
including hidden prefix records, attaches the Grid and paints. Layout,
render, focus and host effects outside refresh are not separately timed.
No established sole cause or extrapolated long-Sequence memory limit.
UI4 candidate: measure phase timings (context projection/analysis,
control construction, attachment/initial layout/render, focus/scroll),
scale dimensions/occurrences and realized visual-tree/retained memory,
then decide whether localized opening optimizations or viewport-bounded
realization are warranted. Preserve display-address/alias identity,
focus/cursor/drag/menu lifetimes, prefix reveal and recording semantics
and UI2 authority; architectural changes require Arc Direction approval.
No virtualization or unrelated annotation change implemented in UI3.
Residual F6 startup, menu open, scrolling/layout and content/history
costs only as evidence warrants; no owner-perceived warm interaction
delay. UI5 still owns sustained overload/response, physical desktop
parity, calibrated input/render/audio latency, and integrated acceptance.

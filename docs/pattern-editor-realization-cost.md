# Pattern editor realization cost (UI4a, #158)

## State and scope

Opening baseline: `32301528c45b55d162c0dc0382686dede5a1db29`, tree
`028698f872cc6d406b23911dcd8d1716a965d38a`, exact specified head of open draft
#159. CI #2552 succeeded at that head. UI3's reference 128×8 original
ordinary arrow median/p95 0.575/3.875 ms vs UI1 1036.72/1245.49 ms;
UI3 400×8 repeated projection 0.585/6.690 ms. Initial UI3 broad refresh
7.57/8.48/19.70 ms (original/no effects/400) begins only **after** grid
construction. Neither those times nor the ~520 ms inclusive F6 scopes
are cold-open measurements.

This step diagnoses; it changes no realization strategy, musical data,
playback/recording authority, scheduling, editor layout or menu policy.
The local environment could not verify the clone TLS certificate (not
bypassed) and lacks a .NET SDK. Source inspection/editing uses exact
GitHub blobs at the specified base; native owner measurements and CI
are needed. No owner fixture, derived song, or trace is in the repo.

## Source phase map before measurement

| Boundary | Actual path and dependency |
| --- | --- |
| Module loading | Document load, tree refresh and compilation warmup are not a Pattern open. Start editor-only trials with loaded module and compilation/progress idle; no loading of assets during each measurement. |
| Selection / admission | MainWindow.ShowPatternEditor (tree Data Pattern) or ShowSequencePattern (Data Sequence order). Script orders open Script editor instead. ForPattern/ForSequence constructs context **before** the common ShowPatternEditor request, optional audio buffer reservation/prefill/pause. Protection can await and revalidate request/epoch/document/content/selection; no synchronous phase held across await. |
| Logical projection | PatternEditorContext.BuildRows populates Rows and Segments; distinct display-row IDs reference live authored rows plus exact order, not copies. Missing/script orders retain zero-row status segments. StartRow omits the prefix from logical rows until exact occurrence reveal. MaxChannelCount derives from segments. Refresh and RevealPrefix rebuild context, not necessarily grid. |
| Constructor | Toolbars, Source catalogue and selection, cursor, history/event seams, status, ScrollViewer and content. MainWindow's outer construction includes field initializers; constructor-body phase starts later. |
| RefreshGrid retirement | Collapse/retire prior menus and clear row/cell maps, baseline, preview, prefix maps and script display map. Only on genuine rebuild, not ordinary cursor movement. |
| Analysis | FlattenedSourceEffectWarnings, ReplayRequiredSeekWarnings, FlattenedSourceRangeProjection, PatternSourceTintResolver + conflict tints, playback mapping. These depend on projected order and may inherit earlier Sources across aliases; cannot substitute viewport-only analysis blindly. |
| Realize | Grid columns and headers, segment/script headers, AddRealizedRow, BuildCell/BuildUnavailableCell. PatternCellViewModel descriptors built at each editable address. Each includes multiple borders/text/overlay/strip controls; effect tabs and empty/populated placement-menu shells are made, but no full tree until menu population. Narrower patterns have ghost Borders. AddPrefixAndSuffix creates real prefix rows at negative display keys even when its container is invisible/height zero; suffix remains in visible logical order. |
| Grid attachment/baseline | ScrollViewer.Content = grid, script recording display and toolbar reconciliation, invalidate and RefreshCursorVisuals, focus and Follow request. Attachment here is to the editor ScrollViewer, not necessarily to the window. |
| Host admission | TrySetEditorContent preflights pending editing, possible deferred Script prompt or recording drain, checkpoint/history ending, MIDI target and presentation binding, sets main content, reconciles current playback and updates undo. Existing exact Control instance can be passed again: no construction/replacement. Normal tree/order navigation constructs new editor. |
| Layout/focus | AttachedToVisualTree retries focus, requests Follow; Loaded-priority callback conditionally refocuses and refreshes; editor MeasureOverride/ArrangeOverride are inclusive Avalonia measure/arrange calls. First positive viewport LayoutUpdated and Loaded callback are distinct proxies. Actual scroll extent includes segment headers, hidden prefix layout state and fixed 28 DIP rows. No compositor or physical latency fence. |
| Departure | TrySetEditorContent ends history/retire menus and changes host; OnDetachedFromVisualTree retires recording, commits pending volume, ends history idempotently and releases subscriptions/preview. A detached editor may remain referenced until pending dispatcher/async work or GC; host detachment is **not** proof of immediate reclamation. |

Warm interaction paths: OnCellKeyDownAsync uses UI3 CursorBegin/End
(4/8 may await audition), localized PaintCellVisual and focus/reveal.
ScrollChanged follows layout, handles resize anchoring, not raw scrollbar
ingress. RefreshUnderlyingCell finds all logical aliases and RefreshCell
only those addresses, followed by global RefreshFlattenedIndications and
RefreshFlattenedRanges (also RefreshSourceTints); even an ordinary edit may
recompute broad model analysis and visit many realized controls. HistoryEdit
includes history capture/session edit/mutation and synchronous publication
initiation; history ReplayHistory may rebuild projection/grid for layout
edits or repaint changed addresses in place. ApplyRowMutation retains
controls and updates affected suffixes and annotations; pre-existing
PatternRowMutationTiming remains. Prefix reveal rekeys control maps and
retains geometry; logical rebuild precedes rekey, updates previously hidden
rows and takes actual layout. MenuOpenBegin/End time only lazy tree
population, not placement/render. UI2 stream and UI3 visual work unchanged.

## Journal schema 4

Same opt-in `HERESY_UI1_CSV`, fixed 32,768 entries, one append-only journal,
200 ms background flush, 180 s limit, same header and prior event meanings
(schema 1–3 unchanged in historical files; schema 4 only appends event kinds).
No PCM instrumentation added. Every synchronous new phase is a scope
(struct), with a unique span ID; begin/end thread and owner must match.
Context, request and editor IDs are distinct and are linked explicitly.
No scope is held across awaits. Elapsed ticks are Stopwatch, microanalysis
is inclusive; subtract only demonstrably nested synchronous child durations,
not asynchronous milestones or overlapping scopes. Context starts after live
object validation; request starts after projection. Initial constructor
field initialization is included in HostConstruct but not Construct.
All samples are wall-clock on UI calling thread, not exclusive CPU.

- **EditorLife**: id = context/request/editor owner; a = enum (below),
  b = related ID or grid revision; c,d = details. Context(1) c = sequence
  flag; Request(2) b=context, c=existing navigation request number;
  Constructing(16) editor b=context; Constructed(3) editor b=context or
  request b=editor, as identified by prior owner event. Installed(4)
  editor is successful host install, request b=editor is successful
  core return after title/status; NotInstalled(5) request b=editor
  means initial host attempt refused or deferred (later Installed on that
  editor possible); Cancelled(6) before construction or c=1 after installed
  protection wait; Failed(7) core threw; Reused(8) exact existing instance;
  HistoryEnded(9), Detached(10), Attached(11), Loaded(12), FirstLayout(13),
  ProtectionComplete(14) c=prefilled,d=recovered, GridReplacement(15)
  b=old revision,c=old editable cells,d=old row headers; HostDetached(17)
  after host change; ProtectionFailed(18) caught protected path exception
  (may follow core Failed). A failure before actual request/context
  admission is not observable here. No physical event ingress implied.
- **EditorPhaseBegin** id=span, a=owner, b=phase (enum below).
  **EditorPhaseEnd** same id/owner/phase; c=elapsed ticks,
  d=current UI thread allocated bytes delta, e/f/g=process Gen0/1/2
  collection count deltas, h=successful RefreshCell repaint operations,
  i/j=actual constructed tabs/shells. End timestamps after collecting
  counters; use c for elapsed scope. **EditorPhaseWork** id=span,
  a=cell visits, b=header visits, c=strip rebuilds, d=full menus, e=choices,
  f=editor cell view-model creations at observed sites, g=indication
  applications, h=range layer population calls, i=changed tint assignments
  in RefreshSourceTints. These are actual aggregate operation counts,
  not full analysis loop counts. Child scopes are inclusive in parents.
- Phase IDs: 1 Projection; 2 Construct; 3 Grid; 4 RetireGrid; 5 Warnings;
  6 Seek; 7 Ranges; 8 Tints; 9 Realize; 10 GridAttach; 11 InitialPresentation;
  12 InitialFocus; 13 Host; 14 Attached; 15 LoadedFocus; 16 Scroll;
  17 UnderlyingEdit; 18 IndicationsRefresh; 19 RangesRefresh; 20 HistoryEdit;
  21 HistoryReplay; 22 RowMutation; 23 PrefixReveal; 24 Focus; 25 CursorReveal;
  26 HistoryClose; 27 HostConstruct; 28 Inventory (observer overhead);
  29 Measure; 30 Arrange. Initial logical remapping and minor overhead not
  separately scoped is the Grid remainder. Measure/Arrange only cover
  the editor override itself, not all parent/compositor/native work. Edit
  range/tint passes are combined in RangesRefresh; finer analysis may be
  needed only if they prove material.
- **EditorProjection** id=context, a=logical row count,b=all segments,
  c=max channels,d=editable nonempty occurrence segments,e=initial row.
- **EditorControls** id=editor, a=grid revision (starts 1; replacement
  increments, prefix reveal retains), b=logical rows,c=realized width,
  d=actual row-address map size,e=negative/hidden entries,f=editable cell
  borders,g=ghost borders,h=row headers,i=effect strips,j=top grid direct
  child count including header/segment/container controls.
  **EditorStrips** same id/revision, b=actual tab placement controls
  with ContextMenu,c=shell list counts,d=currently populated shells with
  ItemsSource. These are representative actual subtype counts, not
  total transitive Avalonia visual descendants, nor authored effects.
  Snapshot traverses maps/strips once after realization or prefix reveal,
  timed separately as Inventory (included in Grid). No per-cell events.
- **EditorViewport** id=editor, a=revision,b/c=viewport width/height,
  d/e=extent width/height,f/g=offset x/y (all milli-DIPs, -1 nonfinite),
  h=grid has keyboard focus,i/j=logical cursor row/channel. Recorded on
  relevant scroll changes, first positive viewport LayoutUpdated, Loaded.
  These represent geometry, not exact count of fully visible rows
  (segment heights and partial rows vary), not physical visibility.
- **EditorMemory** id=context/editor, a=EditorLife boundary, b=current
  managed estimate GC.GetTotalMemory(false), c=last GC HeapSizeBytes,
  d=last GC TotalCommittedBytes, e=process WorkingSet, f/g/h=process
  GC counts, i=process total allocated bytes (approximate). No forced
  collection. Context before projection, Loaded/FirstLayout proxies,
  Detached and HostDetached immediately after respective operations.
  Sample after quiet settling externally as well: immediate detach still
  includes prior editor locals and pending callbacks. Memory sampling
  itself may perturb; values not comparable to exact retained control
  bytes and memory from unrelated compiler/cache/native/JIT activity
  remains included. No per-phase native allocation attribution.

Run `python3 tools/ui4_analyze.py TRACE.csv > summary.json` locally/private;
it accepts historical schemas without inventing UI4 samples, preserves
raw phase values/owner IDs and event rows, reports n/min/median/max per
owner/phase, and flags unfinished scopes/drops. It cannot certify physical
completeness merely from a balanced flush (a process may be killed after a
flush); record owner outcome. Prior UI1/UI2/UI3 summaries remain valid.

## Native runbook — UI4a-T3/T4/T5 (owner)

**Safety first.** Start at 128 rows; never open a larger tier if the previous
opening went multi-second, RSS/private increase approaches 1 GiB over
module-loaded baseline, available RAM materially falls, GC/time rises
sharply or close/input does not respond. Stop sooner if desired.
Never try to reproduce a hang. Use disposable process, no unsaved work,
no playback for opens, and quiet module load before each editor open.
Have a separate terminal available, with process PID; use external
termination if close blocks, not F8. Use fresh trial files. A stopped
trial is useful censored data: label last successful tier and why stopped.

Reference settings: Ubuntu 26.04/KDE X11, 1920×1128 client, stereo 48 kHz
SDL3 native push/elastic 60 ms target, no audio overrides (including
HERESY_SDL_EDITOR_FORCE_PAUSE and HERESY_SDL_EDITOR_GC_GENERATION).
Confirm exact SHA/settings and changes. Build from published UI4a head:

```sh
git rev-parse HEAD
git submodule update --init --recursive
dotnet build Heresy/Heresy.csproj -c Release
exe=$(dotnet msbuild Heresy/Heresy.csproj -p:Configuration=Release -getProperty:TargetPath)
exe=${exe%.dll}
dir=$(mktemp -d "$HOME/ui4a.XXXXXXXX")
sha256sum /path/to/Heresy_Q1_RowMutation.hm.json
# expected fe63a0063a06377bb586711d98efba9a113c748822a3d9dbf7f92d16b124b4c4
python3 tools/ui1_fixture_variants.py /path/to/Heresy_Q1_RowMutation.hm.json "$dir/variants"
cp /path/to/Heresy_Q1_RowMutation.hm.json "$dir/original.hm.json"
```

Fresh process for each trial (example label `a1`). The timeout keeps
the trial shorter than journal expiry; normal exit well before timeout,
wait at least 1 s after final action for flush. Do not save any edits.
A separate terminal can monitor `watch -n 1 free -h` and kill PID if
needed. This sample loop tracks process RSS, peak RSS and coarse available
memory independently of UI. All times epoch UTC seconds, not calibrated
to Stopwatch. The PID is the executable, not timeout wrapper.

```sh
label=a1
HERESY_UI1_CSV="$dir/$label.csv" "$exe" >"$dir/$label.stdout" 2>&1 &
pid=$!
echo "Heresy PID: $pid"
( for ((i=0;i<170;i++)); do
    [[ -r /proc/$pid/status ]] || exit
    printf '%s ' "$(date +%s.%N)"
    awk '/^Vm(RSS|HWM):/{printf "%s%s KiB ",$1,$2}' /proc/$pid/status
    awk '/^MemAvailable:/{printf "%s%s KiB\n",$1,$2}' /proc/meminfo
    sleep 1
  done
  if kill -0 "$pid" 2>/dev/null; then
    echo "170 s budget reached; terminating trial"
    kill -TERM "$pid" 2>/dev/null || true
    sleep 5
    kill -KILL "$pid" 2>/dev/null || true
  fi
) >"$dir/$label.rss.txt" &
monitor=$!
# Perform the UI actions below; close normally before trial budget expires.
# To abort from this shell: kill -TERM "$pid"; if still blocked after 5s,
# kill -KILL "$pid". Do not open a higher tier after aborting.
wait "$pid"; wait "$monitor"
tail -5 "$dir/$label.csv"
```

### T3 reference

Three fresh launches per reference, if comfortably within budget: original
standalone A (128×8), `variants/dense-no-effects.hm.json` standalone A,
`variants/scaled-occurrences.hm.json` root Sequence open first A order
(400×8). In each: load module without Pattern open, wait for progress idle
and ~2 seconds quiet RSS baseline, note wall time or label module-loaded
sample. Open the indicated Pattern once; wait ~3 seconds after usable
control, record time/visible focus/row number/extent and RSS. Back to
Document or Sequence, wait 3 seconds, note RSS. Reopen exactly that target,
wait 3 seconds, close, wait 3 seconds; normal close process. First open
after module load and genuine reopens are separate samples. If same editor
reuse is not reachable through normal UI, mark not exercised physically;
do not label a new instance as reuse. Mark any unexpectedly active compiler
or different settings; if open hangs, preserve flushed prefix/RSS and stop.
For one additional manageable matched original A run omit HERESY_UI1_CSV
(`env -u HERESY_UI1_CSV "$exe"`) and perform same gestures, record
qualitative opening and focus/scroll parity and RSS if practical.

### T4 bounded original synthetic scale

Generate only the intended trial, one tier at a time, using
`python3 tools/ui4_fixture.py "$dir/sparse-1.hm.json" --repeats 1 --width 8 --density sparse`;
record stdout digest/inventory. Open **root first order** (one 128-row A
for tier 1, repeated same authored A for tiers 3,8,32 → 384,1024,4096
projected rows). At each safe tier consider both sparse and dense using
`--density dense`; dense one effect and note per address, sparse one
diagonal note per row no effects. Width comparison at same safe repeats
(e.g. width 4 versus 8 or 16, same density). Do NOT automatically progress:
check cutoff between trials. 4096 is an upper experimental cap, not a target
or supported max. Prefer 3 samples per safe comparable condition, fewer
when time/safety dictates. Use same T3 open/back/reopen sequence. If practical
at a manageable tier, shrink native viewport without changing the fixture
and repeat, record both viewport dimensions. A separate finite
`--prefix-ghost` at repeats=1,width=8 includes A start 16/B 16×4/A:
256 logical rows, 272 realized row addresses expected from source (16
hidden), 64 ghost borders expected, verify actual counts, correctly
clipped prefix, alias identity and row labels. No Script is executed.
Verify actual scroll extent, cursor navigation from first to last order
and return, no stale selection/light or editor state. If prefix reveal
through recording is not already safe/familiar, leave hidden case only.

Repeat open/back 3–5 more at a manageable tier in one process with no
mutation; state actual count, settled RSS before each action. Do not force
GC during opening or treat RSS growth as proof of leak. If it appears
material, a separate diagnostic retention profile (after close, quiet
and outside timed open) may be appropriate. No forced GC required by this
runbook.

### T5 representative residuals

Use separate fresh trace on warmed reference and largest safe projection,
disposable fixture; no exhaustive playback suite. Follow off, move cursor
20 alternating Up/Down and a few cross-channel/field moves; do 3 scroll-bar
sweeps and Page Up/Down across orders, resize once, then observe focus,
selection clearing and alias mapping. Record gesture order. Note any
perceptible delay/outliers; compare CursorBegin/End with nested
RefreshEnd/VisualWork, new Focus/CursorReveal/Scroll/Measure/Arrange.
Scrollbar-only no keyboard input is distinct. On a manageable safe fixture:
type one Note, one Source change, one Volume commit; 4 and 8 audition once
each; one Undo and Redo; row Insert/Delete at a safe location of repeated
A, then undo; actual populated and empty effect menus open/close (not
merely right-click on unrelated cell). Verify alias refresh and affected
identity. Capture Edit/History/UnderlyingEdit and annotation phase work,
not just cursor refresh; if an interaction takes unexpectedly long do not
repeat it on larger scale. Optional brief F6/Follow and F8 once, only if
desired and safe; if F6 still perceived slow report that separately with
existing playback scopes. No calibrated visible/render/audio endpoints.

Return privately: exact HEAD, settings/differences, fixture digest/inventory,
trial labels/actions/outcomes, CSV and RSS files, last safe tier and any
aborts, diagnostic-disabled observations. No raw evidence committed.
A CPU/alloc profile via prior UI1 dotnet-trace runbook is a separate trial,
only if a material ambiguous phase warrants it; do not add profiling to
every timed sample.

## Qualification and decision (pending owner native evidence)

Python fixture/analyzer regressions local, native load and full .NET CI
not yet verified. Deterministic headless tests assert logical/realized
counts, hidden/ghost aliases, actual grid identity change, same-instance
host reuse, lifecycle/correlation and disabled semantics; no timing
assertions. Complete T3–T5 before recommending UI4b. Potential mutually
separable costs: projection/analysis (semantically global), visual
creation/retention (currently obviously eager from source), layout/
attachment, and edit history/annotation publication. Which is dominant
is not established by reading. If visual creation/retention is material,
a subsequent row-bounded realization decision must preserve logical
extent and occurrence identities/logical cursor/selection, hidden prefix
reveal, scroll geometry, F7/Follow and editing/offscreen aliases, menu
target/capture/drag and deferred continuation validity. No specific
control or custom renderer is selected. If history or global analyses
dominate, pursue a separate narrow boundary, not automatic virtualization.
UI5 remains necessary regardless.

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

## Qualification and decision — UI4a native evidence

Native evidence is from the owner's explicit Release build of
`f338591cfa1403ec38ec6b51b2f27f54ab3c37e8`, Ubuntu 26.04/KDE X11,
baseline stereo 48 kHz SDL3 native push / 60 ms elastic target and default
audio settings (prior forgotten speaker filter removed). Baseline viewport
1920×904 DIP inside 1920×1128 client. The owner adapted the runbook to
resolve the Release apphost via MSBuild, build explicitly, sample RSS
independently at ~1 Hz and retain the 170 s termination safeguard.
All journal timings use the documented Stopwatch and synchronous UI thread
scope definitions; no physical input, composited frame, DAC, or audio
timestamps. Diagnostics-disabled original A smoke was indistinguishable
to the owner, not a measurement of zero observer overhead. No private
fixture bytes, raw traces, or launch script are published.

### T3/T4 opening data

Time columns are ms, first/new-instance warm reconstruction in the same
process (not same-instance reuse); all opening scopes and lifecycle events
complete in these trials. P→I/Lay/Load are time from Projection entry
to host install, FirstLayout and Loaded respectively. M+A sums the
editor's initial Measure/Arrange scopes, not all native/compositor work.
Principal allocation is disjoint Projection + HostConstruct (includes
Realize and analyses) + install Host + initial Measure/Arrange +
LoadedFocus; not total process or retained bytes. Small n (one pair per
condition unless stated) warrants individual samples, not percentiles
or a fitted scaling law.

| Condition | Rows×width | Editable borders / tabs / shells | P→I | P→Lay | P→Load | Realize | M+A | Principal UI MiB |
|---|---|---|---|---|---|---|---|---|
| T3a original A | 128×8 | 1024 / 897 / 1025 | 659.826/338.389 | 1327.440/754.043 | 1523.405/881.028 | 365.272/210.357 | 663.659/413.286 | 201.778/195.273 |
| T3b no effects | 128×8 | 1024 / 0 / 1024 | 598.515/368.822 | 1254.785/739.259 | 1447.130/873.010 | 318.390/290.808 | 651.098/367.259 | 163.472/157.175 |
| T3c A/B/A/B/A | 400×8 | 3200 / 2819 / 3203 | 1485.012/1337.024 | 3219.345/2708.958 | 3745.350/3240.761 | 990.295/982.959 | 1730.701/1369.575 | 627.665/603.411 |
| T4a sparse | 128×8 | 1024 / 0 / 1024 | 424.928/319.365 | 893.434/658.495 | 1025.118/783.298 | 246.300/237.461 | 463.477/336.645 | 160.924/154.622 |
| T4b dense | 128×8 | 1024 / 1024 / 1024 | 538.984/395.826 | 1103.543/793.597 | 1258.510/1007.422 | 315.024/265.116 | 542.611/395.456 | 212.915/206.172 |
| T4c dense narrow grid | 128×4 | 512 / 512 / 512 | 334.011/225.161 | 661.479/462.399 | 742.797/534.585 | 183.258/132.900 | 324.874/236.231 | 110.095/106.020 |
| T4d dense narrow viewport | 128×8 | 1024 / 1024 / 1024 | 528.128/383.972 | 1042.031/777.967 | 1212.274/904.368 | 315.174/263.233 | 510.535/392.357 | 213.117/206.410 |

Strips equal editable borders; row headers equal rows in these conditions;
none has ghost/hidden rows or materialized full menus at opening.
T3a/b standalone extent 2518×3612 DIP; T3c 2518×11378; T4a/b/d
2518×3642; T4c 1920×3642. T4d viewport 960×904; otherwise 1920×904.
Synthetic T4a/b/c manifests byte-identical to generator (128 sparse notes,
or 1024/512 note+effect cells respectively); T4d same dense fixture.
T3 original/variant workloads use existing owner Q1 fixture. All Loaded
events report grid focus. Physical owner observations: expected appearance,
density-dependent opening and navigation; no diagnostic-disabled difference
noticeable. All T3/T4a–d journals have zero drops, matched scopes, normal
history end and detach on both opens (243/242/245/244/243/252/246 records).

| Condition | Projection ms | Warnings+Seek+Ranges+Tints ms | InitialPresentation ms | Realize allocated MiB | Q: Gen0/1/2 context→Loaded | External HWM MiB |
|---|---|---|---|---|---|---|
| T3a | 0.850/0.012 | 16.488/5.280 | 8.745/3.360 | 95.723/95.524 | 32/22/4; 29/20/2 | 500.60 |
| T3b | 0.751/0.013 | 13.976/1.665 | 8.986/3.913 | 77.480/77.270 | 25/15/3; 25/16/4 | 394.88 |
| T3c | 1.518/0.055 | 19.696/10.011 | 18.843/10.919 | 297.513/296.850 | 89/63/5; 88/61/5 | 858.13 |
| T4a | 1.399/0.038 | 9.934/0.365 | 10.262/3.716 | 76.401/76.211 | 25/16/3; 24/14/3 | 416.70 |
| T4b | 1.689/0.039 | 10.903/1.500 | 8.668/3.925 | 98.908/98.755 | 32/23/4; 30/20/2 | 510.80 |
| T4c | 1.394/0.034 | 10.485/1.086 | 8.293/3.372 | 49.899/49.734 | 18/13/3; 16/11/2 | 375.57 |
| T4d | 1.427/0.020 | 11.243/1.343 | 8.794/3.859 | 98.912/98.755 | 33/24/4; 30/20/2 | 507.38 |

GC is process-wide and may include concurrent work. These are phase
wall times, not exclusive CPU attribution; host construction includes
realization, host install separate; unscoped host, deferred layout/render
and scheduling gaps are not attributed to GC or rendering. UI3 initial
reconciliation was already fast; it starts after grid creation. A
single T4d LoadedFocus 37.114 ms versus 0.236 ms warm is not a proven
repeated focus bottleneck.

| Condition | Managed estimate at first/warm Loaded MiB | Process WSet at first context / first Loaded / warm Loaded / last HostDetached MiB |
|---|---|---|
| T3a | 174.75/179.53 | 226.68/399.01/450.89/456.55 |
| T3b | 141.33/144.61 | 217.58/361.15/378.07/394.53 |
| T3c | 526.38/532.78 | 228.59/774.67/816.85/852.58 |
| T4a | 140.14/142.26 | 219.72/358.13/368.72/387.43 |
| T4b | 181.68/186.21 | 227.94/406.45/458.51/464.50 |
| T4c | 98.03/100.11 | 221.53/311.03/347.52/351.97 |
| T4d | 181.54/186.17 | 228.14/410.90/454.58/463.21 |

T3c relative to T3a at 3.125× editable cell count and fixed viewport:
principal UI allocation 3.11×/3.09×; Loaded elapsed 2.46×/3.68×;
Realize+Measure+Arrange ~72.6% of total milestone interval. T4b vs a
increasing density increases principal allocation from 161/155 to
213/206 MiB even with fixed cell count. T4c vs b halving channel count
reduces principal allocations 48.3%/48.6%, opening time 41.0%/46.9%.
T4d vs b halving viewport width leaves *identical* realized counts,
allocations within 0.12%, comparable layout/realization time. These
comparisons establish full-grid realization as a material factor;
do not prove an asymptotic law. Logical projection and annotation analysis
at these sizes are small; this does not establish their cost at arbitrary
logical sizes. No independent CPU/alloc sampler needed to distinguish
construction/layout dominance from projection; exact framework-internal
CPU/GC causal shares remain unmeasured.

### T4e lifecycle and T4f special geometry

Five fresh editor instances in one T4e process (595/595 journal
records, no drops/unfinished scopes). Context sequence flag 0: standalone
dense synthetic A, not a same-condition repeat of T4b's Sequence view.
No mutation; all identical counts, grid focus and 1920×904 viewport,
2518×3612 extent. Results (MiB unless ms):

| Open | P→Loaded ms | Principal UI alloc | Managed estimate Loaded / HostDetached | WSet Context / Loaded / HostDetached |
|---:|---:|---:|---|---|
| 1 | 1523.258 | 208.264 | 179.94/203.70 | 224.34/411.48/447.59 |
| 2 | 918.131 | 201.557 | 184.52/202.93 | 450.46/441.17/458.81 |
| 3 | 843.657 | 200.843 | 184.52/201.54 | 459.14/429.54/450.34 |
| 4 | 846.701 | 200.826 | 184.83/200.99 | 450.46/429.48/450.15 |
| 5 | 846.109 | 200.824 | 184.98/200.44 | 450.21/446.07/448.75 |

Independent RSS sampling HWM 512.81 MiB, final plateau ~451.6 MiB;
later post-close plateaus roughly 450–459 MiB. No calibrated clock
mapping from sample to phase. Repeated openings show convergence,
not accumulation of complete old grids; no proof of no leak or exact
retained size, no forced collection. Same-instance reuse and replacement
tested headlessly; native opens here were reconstructions.

T4f generated dense prefix/ghost fixture matched byte-for-byte, 2491/2491
records no drops/unfinished scopes, three fresh editor instances; 256
nonnegative logical rows, 272 realized row addresses including 16 hidden,
2112 editable borders/strips/tabs/shells, 64 ghosts, 272 headers, 0 full
menus. Expected navigation, row labels, clipping, ghost presentation,
close/reopen and focused initial rows 0/0/128 confirmed. Extent
2518×7286 DIP. Projection→Loaded 2642.993/1883.264/1855.856 ms; Realize
640.686/599.887/622.542 ms; Measure+Arrange 1170.879/775.282/735.034 ms;
projection analyses 13.169/2.923/5.492 ms; principal UI allocations
422.163/409.482/408.756 MiB. WSet at Loaded 595.21/662.82/637.31 MiB,
managed estimate 353.37/363.10/362.43 MiB, HWM 837.39 MiB, final
plateau ~674 MiB. Later initial occurrence had scroll offset 2826 DIP
at Loaded. Prefix reveal itself not physically exercised in these trials.

**Safe bound:** 400 rows × 8 with existing workload is last tested upper
reference, already multi-second, despite no abort or memory approach to
the +1 GiB limit. 1024/4096 tiers intentionally unexecuted; not proven
product limits. No deliberate hang/OOM or forced GC. Do not escalate.

### T5 representative warmed interaction residuals

Owner passed specified note/source/volume, audition 4/8, history, real
populated/empty menus, navigation/scroll/resize and aliased note/row
insert/delete restoration. T5a original standalone A, T5b 400×8 Sequence,
T5c 256-row prefix/ghost repeated A. P→Loaded opening proxies
1541.232/3100.699/2352.412 ms, external HWM 515.83/857.75/755.89 MiB.
All observed warm CursorBegin/End pairs complete. T5a/c fully flushed
3397/3655 records with zero drops/no incomplete scopes; T5b flushed
2678/2678 no drops, final HistoryClose Begin has no End/Work in captured
prefix (app exit/flush boundary cause not established). Exclude that
scope; none of these terminal-exit traces has complete departure
inventory, so close memory evidence comes from T3/T4. Owner reports
successful tests; no added failing lifecycle claim, no need to repeat
the largest open just for terminal scope.

| Warm observation | T5a 128×8 | T5b 400×8 |
|---|---|---|
| Up/Down n, min/median/max handler ms | 37; 0.143/0.220/1.369 | 45; 0.173/0.370/3.448 |
| Enclosed refresh min/median/max ms | 0.033/0.073/0.178 | 0.034/0.072/0.141 |
| Actual arrow cell visits / header visits / rebuilds / tabs / populated menus / choices / shells | 74/0/0/0/0/0/0 | 90/0/0/0/0/0/0 |
| All cursor n/median/max ms | 128/0.200/407.061 | 96/0.424/29.422 |
| Scroll scope n/median/max ms | 345/0.001/0.609 | 362/0.001/0.984 |
| CursorReveal n/median/max ms | 14/0.005/0.090 | 51/0.005/0.083 |
| Focus n/median/max ms | 151/0.015/0.236 | 98/0.212/3.316 |
| Measure n/median/max ms | 47/0.880/15.389 | 3/0.860/1.123 |
| Arrange n/median/max ms | 47/0.541/2.140 | 3/0.544/3.904 |

Arrow work remains local and scale-resistant at these dimensions; neither
set has >16 ms Up/Down. Real lazy menu population in T5a: 2.365 ms/52
choices, 0.838 ms/26 choices, one materialized tree each (does not include
popup placement or render). HistoryEdit n=25, median/max 0.715/37.785 ms
in T5a; n=51, 0.272/29.211 in T5b. Three isolated navigation-handler
outliers (37.845, 29.422, 27.923 ms) have enclosing HistoryEdit scopes
37.785, 29.211, 27.883 ms; this locates the observed elapsed time in that
boundary, does not prove its internal cause/GC attribution. No repeated
slow simple arrow refresh. T5a note/edit-containing handler key enum 140
407.061 ms, T5c key 67 404.960 ms; measured underlying edit/history/
annotation phases are only tens of ms, remainder unassigned (cursor scope
can contain awaited audition/deferred continuation, no audio latency
claim). Owner did not report materially delayed behavior. No new F6 or
playback/Follow/F8 measurement; prior UI3 inclusive F6 startup ~0.52 s
remains unexplained; UI2/UI3 compatibility already qualified and current
step only adds diagnostics. UI5 remains required.

T5a five UnderlyingEdit spans 4.647–15.616 ms (median 7.073), up to
1.202 MiB UI allocation, each visits one cell for underlying edit but
1025 descriptor/indication applications (including broad nested work);
IndicationsRefresh n=17 median/max 0.460/15.084 ms, RangesRefresh
0.539/11.250 ms. HistoryReplay 21 spans 0.136–29.473 ms, max 5.612 MiB;
some near-no-op scopes, not counts of actual undo changes. T5c one
UnderlyingEdit 16.022 ms, 2 repaints, 1986 descriptor/indication
applications, 2.380 MiB; HistoryReplay 22 spans 0.123–28.757 ms, max
7.100 MiB; three RowMutation spans 19.598/30.465/33.904 ms, actual
66/528/512 visited cells, 2/16/16 strip rebuilds, 7.103/7.652/7.749 MiB,
nested broad analysis/presentation work. T5c IndicationsRefresh n=24
median/max 0.516/24.283 ms; RangesRefresh 0.783/10.057 ms; warnings
0.270/17.446 ms. Some no-op/repeated history actions: scope counts not
equal to requested user gestures. This measures residual broader edit
and history work; no broad rewrite justified now. Preserve logical
annotation dependencies independent of realized presentation, then
remeasure and optimize narrowly if material at larger logical extent.

Owner observed (1) initial entry into middle occurrence minimally
reveals target near viewport bottom; prefer opening alignment ~2.5
preceding rows below top, clamped, without changing ordinary cursor
reveal; (2) undo editing first occurrence focuses last corresponding
occurrence; (3) final undo of deletion did not navigate to either restored
row occurrence. Data/alias restoration passed; these are existing UX
cursor-placement polishing observations, not changed by diagnostic code,
not causal diagnoses or performance blockers. Preserve for Arc Direction
as distinct follow-on behavior and qualify separately; no UI4a changes
to cursor/history semantics. Prior ownership and occurrence identity must
survive downstream view changes.

### Recommendation to Arc Direction (UI4a-D)

**Proceed with UI4b for viewport-bounded visual realization**, not a
logical projection, transport, or general warm-navigation rewrite.
Evidence: construction+layout accounts for ~68–73% of reference opens;
3.125× logical cells at fixed viewport gives ~3.1× allocation; same
128×8 workload at half-width viewport yields identical visual counts,
near-identical allocation and comparable timings. Small logical analyses
and UI3 visual refresh are not the opening bottleneck. Narrow optimization
of projection or annotations alone cannot address the dominant measured
work; mere deferment of eager realization only moves it. Repeated close
convergence does not identify a leak to fix. No large-unit extrapolation
or guaranteed speedup.

- First isolate authoritative logical projection, occurrence/alias, cursor,
  selection, effect focus/identity, source/warning/seek/filter/range/tint
  annotations, row mutation and recording/playback visits from their view.
  Keep whole logical extent and scroll geometry computable independent of
  visual materialization (including start-row hidden prefix and ragged
  unavailable channels). Formulaic geometry can avoid measuring each cell.
  Preserve UI2 gate/current-state authority, UI3 local redraw/lazy menu
  targeting and no audio thread dependency or allocation.
- Row-bounded realization is the initial supported target: realize only
  visible rows plus bounded overscan/pinned interactive elements. Verify
  actual work/counts invariant with growing logical row extent at fixed
  viewport, correct scrolling and focus across discontinuities, prefix
  reveal and scroll clamp, offscreen edits and recording apply to logical
  occurrence before visual reentry. Recycle or release visual lifetimes
  safely; distinguish immutable authored identity vs occurrence address;
  reject stale menu/drag/capture/await target generations, close transient
  UI on retirement; preserve keyboard navigation and reveal even for
  unrealized rows. Preserve logical source/effect content and cursor
  history occurrence rather than storing authoritative state in view.
- Consider a retained, specialized virtual visual hierarchy inside one
  custom Avalonia surface (owner proposal) alongside Avalonia row
  virtualization/recycling. Formulaic geometry, clipped local painting,
  consolidated grid-wide highlights/borders, explicit hit testing,
  focus/input routing, transient real controls/popups where appropriate
  can avoid per-cell Avalonia measure/arrange/object overhead while keeping
  encapsulation. But a custom renderer alone retaining the full node tree
  would leave logical-scale allocation risk; it is not yet proven necessary
  or faster than a bounded Avalonia-control implementation. A separate
  prototype/decision should measure comparison on identical safe fixtures,
  font/DPI/theme/focus/IME/accessibility/keyboard/context-menu/drag/capture
  and clipping behavior. Avoid duplicating logical editor state or
  recreating general-purpose framework beyond needed grid semantics.
- Horizontal viewport reduction leaves current realized counts unchanged,
  while halving logical channels saves ~48% allocation: width matters
  independently of rows. This supports considering 2D bounded realization
  or batching; does not establish row-bounding alone insufficient at
  tested widths. Measure row-bounded residual cost and horizontal scaling
  at safe widths before expanding scope or choosing a custom drawing
  implementation. Do not choose a renderer/control architecture in UI4a.
- Stage qualification with deterministic counts/identity and geometry
  correctness at multiple logical sizes and viewport dimensions,
  same native release references (new allocation/time/HWM and warmed
  editor service compared to these), platform rendering/input compatibility,
  stale transient lifetimes and recording/alias/history invariants;
  subsequent UI5 integrated overload/calibrated endpoint checks on physical
  platforms still necessary. Broad analyses/history are separate candidate
  improvements only if residual measurable after realization work.
  Arc Direction owns exact choice, scope and UX decisions.

### Automated qualification and outstanding evidence

Exact implementation Release build/tests and Debug compile passed in CI
#2553 (all six new UI4 .NET cases; 6,959 tests listed across projects);
Linux ARM64, Windows x64/ARM64 and macOS x64 package smoke passed.
Overall CI failed solely with cancelled macOS ARM64 job; that package
qualification remains outstanding rather than a demonstrated code failure.
Previous UI1–UI3 CI #2552 green. Python fixture/analyzer suite 9/9 local.
Headless tests verify observed logical/realized counts, hidden/ghost aliases,
grid identity change, same-instance reuse, lifecycle and disabled semantics;
no timing assertions. Local executor lacked usable .NET SDK and direct
clone had certificate verification failure; no weakened verification,
published via authorized connector and validated parent/tree/ref.
Native measurements are limited to owner's Linux Release configuration,
finite samples and the safe upper reference; no exact retained object
profile, CPU sampling, physical input/render/audio endpoints, native
same-instance reuse, complete native close scopes in T5, or broader
cross-platform physical UI qualification. Phase and external memory
evidence sufficient for the bounded decision, not an unrestricted
performance claim. No production optimization/new architecture implemented.

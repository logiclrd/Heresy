# Pattern editor responsiveness — UI1 investigation (#158)

**Status:** investigation in progress; no measurements from the new reference
desktop run yet. Neither the suspended Q1 of #156 nor UI2 is being implemented
here. Keep the supplied song and raw owner traces private.

## Reference and first measurement pass

Use an untouched Release application from
`c828857c2af1461e1c6184d1acd873cb2280ff05` (same source tree as main
`ac7ddefa221b6f75116a7cf04db379eca8f102f9`). Projects target .NET 10 and
reference Avalonia 12.1.5; record the actual SDK and runtime on the reference
machine. Avoid changing audio preferences or switching X11/Wayland for this
pass. Record the renderer/backend, environment overrides, device/layout/rate,
queue mode/target, desktop and display scale, window size, number of visible
tracker rows/channels, theme, Follow state, other visible panels and whether
the compositor or recording setup is running. Use the same setup for
comparisons. Configuration files may contain private data; report relevant
settings rather than uploading an entire configuration directory.

The original asset-free Q1 fixture was specified as 477,413 bytes,
SHA-256 `fe63a0063a06377bb586711d98efba9a113c748822a3d9dbf7f92d16b124b4c4`.
A: 128×8, 1,024 populated cells, 1,020 note starts, 897 effects;
B: 8×8, 64 starts and 64 effects; root sequence A/B/A, 264 display
rows before any prefix realization. Step Implementation materialized the saved original privately and verified
these byte, hash and authored-cell counts, including 264 projected rows /
2,112 nominal cell addresses. Actual desktop realization and viewport remain
to be measured. Confirm the file digest again on the owner host. Never save edits to the original.

### Build / launch / isolation (Linux, Bash)

In the owner's existing repository, create a separate detached worktree (pick
a fresh directory if the example path already exists):

```sh
git fetch origin arc-158-pattern-editor-responsiveness
git worktree add --detach ../Heresy-UI1-baseline c828857c2af1461e1c6184d1acd873cb2280ff05
cd ../Heresy-UI1-baseline
git submodule update --init --recursive
git rev-parse HEAD
git status --short
dotnet build Heresy/Heresy.csproj -c Release
target=$(dotnet msbuild Heresy/Heresy.csproj -p:Configuration=Release -getProperty:TargetPath)
app="${target%.dll}"
test -x "$app"
runs="$HOME/heresy-ui1-runs"
mkdir -p "$runs"
dotnet --info
uname -a
lscpu
printf '%s\n' "$XDG_SESSION_TYPE $XDG_CURRENT_DESKTOP"
env | grep -E '^(HERESY_|SDL_AUDIO|DOTNET_EnableDiagnostics)' | sort
```

Review the environment output locally before returning any values. For each
trial, use a freshly named run directory; copy the original fixture there
after checking its digest and size. Use the same shell from the build above
for the following commands (set `original` to the full path of the actual
original file):

```sh
original='/absolute/path/to/Heresy_Q1_RowMutation.hm.json'
wc -c "$original"
sha256sum "$original"
run=$(mktemp -d "$runs/baseline.XXXXXX")
cp -- "$original" "$run/trial.hm.json"
env -u HERESY_SDL_PUSH_CSV -u HERESY_C5_AUDIO_CSV "$app" >"$run/app.log" 2>&1 &
pid=$!
printf 'pid=%s\nrun=%s\napp=%s\n' "$pid" "$run" "$app"
ps -p "$pid" -o pid,comm,args
```

Open the trial copy through File > Open. Do not save edits. Only one
measurement instance should be running; make sure any existing Heresy window
is a different process. A fresh launch is needed if the prior case did not
recover. Preserve configuration and dimensions between cases.

**Recovery:** keep this terminal available. For a particular hung trial,
first stop any external trace/recording (independent of the app). Verify the
PID is still the launched process with `ps -p "$pid" -o pid,comm,args`. If
normal close is not possible, use `kill -TERM "$pid"`, wait a few seconds and
only if it is the same still-running process use `kill -KILL "$pid"`. This
will discard unsaved changes to the disposable copy. Never use a global
`killall`. Mark the trial externally terminated; do not mistake termination
for successful F8 or trace flush. Do not continue generating input into a
known backed-up dispatcher.

### Pilot baseline — UI1-T5, UI1-T6 (uninstrumented)

No profiler attached, diagnostic CSVs disabled. Use the normal desktop, not
a headless editor. Record observations with a stopwatch or a short
screen recording with independently visible input events if available (state
its frame rate, input-marker source and any unknown timing error). Plain
screen-only video cannot establish precise key ingress-to-visible latency.

1. Open standalone A, note cold time to visible/editable grid, wait until
   compilation/progress indicator disappears and allow a warm idle period.
   Confirm Pause/P, no scheduled musical head, no selection, Note field,
   mouse not over an effect strip. Record visible viewport and offsets.
   Observe idle for 5 s.
2. Drag the vertical scrollbar thumb slowly down and back up, then several
   short faster trips, without clicking any grid cells. Record smoothness,
   lag and whether content tracks the thumb. Restore the original viewport;
   focus a Note cell near the center. Separate this from cursor movement.
3. Warm discrete moves: 20 alternating Up/Down within the visible area,
   then 20 alternating Left/Right within a cell (starting at Note), then
   20 cross-channel moves (Tab/Shift+Tab, from a middle channel). Wait for
   each new cursor to become visible before the next gesture; if delay is
   roughly 1 s, allow ~2 s. Note unexpected focus, expansion or scrolling,
   individual delays if possible, and number of successful gestures. Avoid
   auto-repeat here. Do one separate **short** arrow-key repeat (about
   0.5 s; stop immediately if falling behind); observe time to settle.
   If a cohort would hang, document a smaller completed count and stop.
4. With the Note field focused, Pause/P, perform a cold physical 4 once
   and observe sound/row advance. Repeat 4 at least five times after
   warmup, one at a time, only after visible and audible response. Repeat
   for physical 8 (whole row). Both advance one row. Note separate time to
   audible response and cursor response, approximate if needed. After each
   cohort stop using F8 and allow it to complete. On a fresh disposable
   copy, same setup, enter several distinct piano pitches (e.g. Z, X, C
   on a standard QWERTY layout) in Note, one at a time; record configured
   Skip and whether the expected notes were actually authored. If isolated
   gestures recover promptly, try one three-note burst or half-second
   repeat, document how many were applied and audible. No save.
5. Separate fresh runs for F6 Follow unchecked and checked. Open standalone
   A, focus a Note cell at first visible row, no recording/selection.
   Confirm Follow state in the toolbar. Start with F6, allow **at most 3 s**
   of audible playback for the first attempt, press F8 once, then observe
   for at most 10 s. Record elapsed time to audio start, displayed rows
   approximately 1/2/3 s after audible start, whether Follow reveals/scrolls,
   cursor and sound at F8, time to audible cessation and time to UI
   acknowledgement/clear, visible catch-up after stop, underrun indicator
   or audible discontinuity/fault. If it recovers and is safe, one repeat
   may extend to ~5 s. Do not keep feeding F8 or other input as the backlog
   grows. Use external recovery above if needed. A run where F8 never
   reaches the application is not a direct measurement of transport stop
   latency. No five-minute overload attempt in UI1.

Use reported individual observations as raw data where possible; mark
estimates and timeouts rather than converting them to precise p95s. Record
baseline trial ID, exact commit, file hash, dimensions, mode, Follow,
viewport, start condition, sample count, observer tooling, outcome and
whether the application needed termination. Record any competing desktop load.
The initial pass need not cover every scale variant or repeated occurrence;
later passes will isolate density, size, and the A/B/A projection.

### Profiling tool preflight

From the same reference host:

```sh
dotnet --info
command -v dotnet-trace perf xdotool xinput xev
dotnet tool list -g
```

If `dotnet-trace` is installed, also return `dotnet-trace --version` and
`dotnet-trace collect --help`. CPU sampling and detailed allocations will
use separate, named, bounded trials; first establish collector availability
and suitable profiles. Start/stop the collector externally, not through
a GUI command. Avoid combining high-overhead capture with uninstrumented
baseline results. Record actual EventPipe settings, trace paths, timestamps
and symbols before interpreting samples. No claim about native layout time
or physical input delays from managed CPU sampling alone.

## First profiling pass (after the untouched baseline)

Owner preflight reports Ubuntu 26.04 x64, SDK 11.0.100 (10.0.116 also
installed), Microsoft.NETCore.App 10.0.16 and 11.0.0, KDE with
`XDG_SESSION_TYPE=tty` (verify actual DISPLAY/Wayland and application
backend rather than interpreting tty as headless), dotnet-trace 10.0.750501,
perf and xev available; xdotool not reported. No install needed for the
initial profile. Record actual loaded runtime and UI backend; target 10.0
does not imply a specific roll-forward override.

Use a fresh baseline launch as above for each case. Open standalone A,
warm and focus the grid before attaching. For each profile, start the
collector from the launch terminal, then focus Heresy and execute a **single**
action cohort. Do not mix separate measurements into one trace. The sampled
thread-time profile collects managed stacks; use OS thread CPU deltas to
identify runnable/hot threads rather than treating all thread-time sample
weights as on-CPU time.

```sh
trace="$HOME/.dotnet/tools/dotnet-trace"
"$trace" --version
ps -p "$pid" -o pid,comm,args
# Run once per separate trial. Change label to scroll, follow-off, follow-on.
label=cursor
date -Ins >"$run/$label-start.txt"
top -H -b -d 1 -n 21 -p "$pid" >"$run/$label-threads.txt" &
top_pid=$!
"$trace" collect --process-id "$pid" --profile dotnet-common,dotnet-sampled-thread-time \
  --duration 00:00:00:20 --output "$run/$label.nettrace"
date -Ins >"$run/$label-end.txt"
wait "$top_pid"
"$trace" convert "$run/$label.nettrace" --format Speedscope
```

The collector's duration starts on collection, not app start. Once its
console reports collection, begin the cohort (record the approximate
offset). For cursor, alternate Up/Down with enough spacing for completed
moves; 10–20 seconds of actual actions, fewer if slow. For scroll, drag the
thumb repeatedly throughout the capture. For F6 Follow off/on, use the
same 3–5 s limit and press F8 once; capture the backlog for the remainder.
**If the UI hangs, let the 20 s trace close (or press Enter in the collector
terminal to stop collection early), then recover the app externally.**
Do not kill the app before the trace finalizes unless necessary. Preserve
raw nettrace and converter output, plus thread data/observations. If
collector errors, record exact error; if collection itself fails to stop,
interrupt the collector externally. A missing/truncated trace is incomplete.
The first top sample is not an interval measurement; subsequent samples
provide approximate thread CPU%, not UI service times. CPU capture with
screen recording/other tooling is a distinct observer-overhead trial.

Detailed allocation/GC run (separate fresh launch and same cursor cohort;
later repeat scroll and F6 if needed):

```sh
"$trace" collect --process-id "$pid" --profile gc-verbose \
  --duration 00:00:00:20 --output "$run/cursor-gc.nettrace"
```

Return the raw GC trace (a sampled allocation stream, not exact per-object
allocation counts); Speedscope is suitable for sampled stacks, not as the
sole GC export. If the managed trace lacks native layout/render stacks, use
perf with permitted user-space sampling and symbols in a subsequent trial.
Do not relax host security settings merely to run perf. Additional targeted
stage and presentation-stream measurements follow the first profiles; the
untouched code has no new instrumentation yet.

Reference for the installed generation of collector and profile syntax:
[dotnet-trace CLI documentation](https://learn.microsoft.com/dotnet/core/diagnostics/dotnet-trace).
If an option differs on the installed version, return its help/error rather
than silently using a different profile.

## Private workload controls (UI1-T8)

Run from the implementation branch checkout (not the detached baseline
worktree) with the original fixture outside that worktree:

```sh
python3 tools/ui1_fixture_variants.py "$original" "$runs/variants"
```

The output directory must not exist and must be outside the repository.
Keep that directory private. Use the resulting songs with the baseline
Release app. The script validates exact input bytes, does not change the
input, writes deterministic private copies and emits byte/hash/authored
inventory in `manifest.json`. No supplied or generated song bytes are
committed. The original remains the dense/effects control. Start the
first density comparisons with **idle cursor only**, same dimensions,
cursor path, viewport and warmed condition; removing effects also changes
actual sequencing/tempo and is not a controlled playback-schedule comparison.

| Standalone A | Rows × channels | Authored cell entries | Note starts | Effect entries |
|---|---:|---:|---:|---:|
| Original | 128×8 | 1024 | 1020 | 897 |
| Dense, no effects | 128×8 | 1024 | 1020 | 0 |
| Sparse, no effects | 128×8 | 128 | 128 | 0 |

In the original and both density variants, root remains A/B/A, nominal
264×8 (2,112 cell addresses). The scaled-occurrences variant preserves
all authored Patterns and extends the root to A/B/A/B/A, nominal 400×8
(3,200 cell addresses). Test the original and scaled **projection**, not
the standalone A, for the occurrence comparison: open root Sequence,
then enter the Pattern editor from its first A order. Record actual
visible dimensions, header/segment rows, and any prefix realization.
B is also sparsified/stripped in the two density controls; the nested
two-row Pattern stays intact. Generated files are intermediate private
copies; do not upload them to the public PR. Exact file identity and
inventory should be reported from the manifest.

Step Implementation executed the generator twice on the verified owner
fixture and compared all files byte-for-byte, confirmed the original
digest unchanged and ran three structural Python regression tests. The
generated songs still require actual Heresy load/desktop qualification;
no .NET SDK is available in the implementation executor.

## Static observation (not causal qualification)

- `RefreshCursorVisuals` loops over all realized nonnegative cell addresses,
  assigns row backgrounds and cursor borders and calls
  `RefreshCellEffectState` for each. `SetVisualState` always invokes
  `Rebuild`; even the empty-effects branch first clears Canvas children,
  then optionally adds the empty cursor placeholder. A populated strip
  creates a layout array, tabs, their contents, context menus and handlers.
  Other cell properties and row-highlight brushes are also reassigned.
  Measure the inclusive time and allocating stacks; distinguish child
  reconstruction from deferred layout/render and from other property costs.
- `SetPlaybackPosition` skips equal positions and suppresses ordinary
  presentation when the editor has a moving recording handle; otherwise
  it remaps rows, refreshes cursors and all playback row headers before
  `RequestPlaybackFollow`. That latter method has a coalesced Loaded-priority
  scroll post, not an upstream position gate.
- `SongPlaybackTransport.PollPlaybackPosition` uses the transport timer and
  may use the source-frame presentation lookup; position publication is
  serialized under its position gate and suppresses equal values.
  Start/stop paths can also publish there. The main-window subscriber posts
  one closure per published position and checks compatible snapshot on
  consumption before routing to the active editor. Trace the main-window
  stream, not an assumed count of PCM producer visits or the entire
  dispatcher. Aliases require sequence and exact entry identity.
- Other UI posts (snapshot, activity, health, document changes) and moving
  recording's 16-ms dispatcher timer need separate accounting if material;
  do not assume their load before sampling. The position source need not be
  the PCM thread. Existing SDL native push diagnostics can measure queue
  observations, not hardware underrun counts or DAC position.
- No optimization or timing/priority/transport change authorized in UI1.
  UI2's invalidation/reconciliation semantics and UI3's localized refresh
  proposal remain architectural decisions, not implementations in this step.

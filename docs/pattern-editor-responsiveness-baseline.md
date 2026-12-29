# Pattern editor responsiveness — UI1 investigation (#158)

**Status:** investigation in progress; UI1-T5/T6 reference-desktop video
measurements establish severe responsiveness failures with or without
Follow; profiling and further qualification remain outstanding. Neither the suspended Q1 of #156 nor UI2 is being implemented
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

## Reference desktop and UI1-T5 video evidence

Owner reports native X11 via startx (tty login, no display manager), AMDGPU,
KDE Plasma with KWin compositing active, Ryzen 7 7840HS and approximately
30.65 GiB RAM (previously recorded hardware). Virtual desktop 4480×1600;
eDP primary 2560×1600 at 165 Hz; DisplayPort-8 Heresy display 1920×1200
at 59.95 Hz, scale 1 / 96 DPI. The measured client window is 1920×1128.
Desktop recording uses screenkeys. The visible standalone A viewport
includes rows 00–1E and six complete channels plus part of channel 7;
A has 128×8 authored addresses, not necessarily the measured realized
cell count. Follow checked, P/Pause, Skip 1, channel-velocity mode;
no continuous song playback in the navigation cohort.

Owner's original Q1 observations used a locally built Release
`arc-156-outstanding-qualification` checkout at
`0da7923734f990d2ed51ab070718b87a26f9360b` (no modified tracked files,
SDK 11.0.100, target net10.0). Owner explicitly confirmed the UI1-T5 recording used the exact same
`0da7923734f990d2ed51ab070718b87a26f9360b` Release build and the
original, unaltered Q1 fixture. GitHub comparison of the UI1 opening
commit and this Q1 commit reports zero changed files (each is one
commit off the same main parent), so the application source is identical.
Owner confirmation establishes fixture provenance; the reference file
hash was independently validated in the implementation workspace, not
recomputed on the owner host. PipeWire 1.6.2
with PulseAudio compatibility, SDL3 apparently using native PipeWire
(loaded library/node evidence), onboard analogue stereo, float32
48 kHz stereo stream, requested PipeWire node latency 1024/48000
(21.33 ms, not hardware/DAC latency). No HERESY_/SDL_ environment
overrides: native push, elastic base target 60 ms; protected editor
target 200 ms; retirement fade 20 ms; SDL-negotiated period. Original
Q1 had a front-left OnePole LowPass cutoff 1000 Hz and unfiltered
front-right; owner removed the incidental filter before further
measurements (confirm video settings). This is application output
configuration, not per-song stored topology.

### Video measurement — navigation, scroll, audition and entry

Private owner video (not checked into repository): 1920×1128, 4,470
frames at 24000/1001 fps, duration 186.436 s, stereo AAC soundtrack
48 kHz. Source frames numbered zero-based, PTS = frame × 1001/24000 s.
Measurements use first high-contrast appearance/update of the screenkeys
glyphs (excluding transient fade/underline changes) and first stable
matching cursor state (cyan cell/field border position); visual samples
were checked against the matching timestamps. Frame interval 41.71 ms,
plus unknown screenkeys/desktop capture path delay and A/V sync error.
These are overlay-to-visible estimates, not physical ingress, UI handler
service, dispatch delay alone, or actual device latency. Screen recording
is itself an observer, without Heresy/EventPipe diagnostics reported.
P95 uses the nearest-rank empirical method.

| Navigation cohort | n | Min (s) | Median (s) | P95 (s) | Max (s) |
|---|---:|---:|---:|---:|---:|
| Up/Down | 20 | 0.876 | 1.105 | 1.376 | 1.376 |
| Left/Right within the Note cell | 20 | 0.918 | 1.168 | 1.335 | 1.376 |
| Tab/Shift+Tab (channels 1 and 2) | 22 | 0.918 | 1.251 | 1.376 | 1.627 |

Matched (overlay frame -> cursor frame) data, in operation order:

- Vertical: 674→697, 705→726, 733→764, 768→797, 803→824,
  834→858, 866→895, 901→922, 932→965, 970→1000, 1004→1026,
  1035→1058, 1067→1098, 1100→1121, 1133→1164, 1168→1198,
  1206→1229, 1238→1267, 1274→1295, 1303→1336.
- Within-cell: 1333→1364, 1374→1398, 1410→1442, 1450→1479,
  1490→1514, 1523→1553, 1561→1583, 1592→1624, 1631→1659,
  1667→1689, 1698→1725, 1732→1754, 1763→1795, 1800→1828,
  1835→1858, 1865→1888, 1897→1927, 1931→1955, 1963→1996,
  2002→2032.
- Cross-channel: 2246→2285, 2305→2330, 2345→2378, 2384→2416,
  2423→2446, 2455→2485, 2492→2514, 2523→2556, 2559→2581,
  2591→2621, 2628→2658, 2668→2690, 2707→2732, 2750→2781,
  2789→2811, 2844→2875, 2883→2905, 2918→2950, 2958→2980,
  2993→3025, 3032→3062, 3078→3100.
  Some subsequent gestures start just before the preceding visible
  result. No claim of strictly serialized no-queue handler times.

Scrollbar-only visual movement: first visible row 00 at 22.523 s,
2B at 23.000 s, 60 at 23.500 s (bottom row 7F visible), 2D at
24.000 s, 00 at 24.500 s. No timed independent pointer ingress;
this is a qualitative responsive-control comparison, not cursor-like
per-input latency. Grid at rest before gestures.

Discrete 4 and 8 each advance eight rows; the overlay eventually
compresses repeated key glyphs into a count. Matched individual
glyph/count changes and visible row changes (approximate to a frame):

| Audition | n | Min (s) | Median (s) | Max (s) |
|---|---:|---:|---:|---:|
| 4 (current channel) | 8 | 0.834 | 1.147 | 1.460 |
| 8 (current row) | 8 | 0.834 | 1.147 | 1.585 |

- 4: 3122→3157, 3176→3206, 3211→3234, 3241→3266,
  3270→3304, 3310→3330, 3338→3369, 3378→3399.
- 8: 3480→3518, 3534→3554, 3564→3598, 3604→3626,
  3640→3665, 3684→3714, 3722→3743, 3754→3786.

The audio track is numerically measurable but was not listened to by
the analyzing model. Decoded 10 ms stereo RMS above 0.002 full-scale
after silence (same onset at multiple thresholds): first 4 overlay
130.213 s, cursor 131.673 s, recorded signal onset 131.88 s
(~1.67 s overlay-to-recorded-audio); first 8 overlay 145.145 s,
cursor 146.730 s, recorded signal onset 146.77 s (~1.63 s).
The active signal remained above threshold until F8: 141.95 and
158.78 s respectively, vs F8 overlay 141.850 and 158.700 s.
Do not infer hardware underrun counts, precise hardware latency,
or continuous stop behaviour under F6 backlog from this video.

Note entry (physical mapping independent of key text; overlay
semicolon/q/j/k/x, observed C4/D4/E4/F4/G4 in first channel).
Initial isolated-ish sequence of five (first after PgUp burst):
3856→3932, 3930→3961, 3958→3984, 3993→4024, 4045→4067;
min 0.918 s, median 1.293 s, max 3.170 s. The first gesture
was not a clean independent cold-note latency trial because preceding
navigation may still have been pending. First recorded signal onset
164.01 s, approximate pitch changes agree with the entered sequence.
The second five-note burst:

| Overlay (s) | Cursor advance (s) | Delay (s) |
|---:|---:|---:|
| 174.883 | 176.176 | 1.293 |
| 174.966 | 177.177 | 2.211 |
| 175.008 | 178.011 | 3.003 |
| 175.050 | 179.513 | 4.463 |
| 175.217 | 180.514 | 5.297 |

Five entries arrive within 0.334 s by overlay; five row advances
complete, last ~5.30 s after last marker. Recorded signal starts
176.17 s; dominant pitch progresses through the expected notes,
including the last near 180.46 s. This demonstrates queued ordinary
input lag without F6, not direct proof of where the queue lives.
No continuous F6 playback in this trial. No need to repeat all 62
moves; explicit short arrow-repeat (not clearly captured) and any
subjective audible continuity observations remain to confirm.
The trace must separate dispatch, inclusive handler, deferred layout,
and producer admission/apply. Do not claim a particular root cause
from video timing alone.

## UI1-T6 continuous playback — owner video evidence

Second private recording, 1920×1128, 24000/1001 fps, duration
110.6105 s, audio present. Two separate launches of standalone A are
visible, Follow first unchecked then checked; the first process is
externally terminated before the second launch. Same reference
configuration and unchanged fixture/build presumed from the preceding
owner-confirmed pilot unless the owner reports otherwise; the recording
itself does not establish a hash or exact commit. No profiler was reported.
The first high-contrast F6/F8 screenkeys appearances and green playback
row changes were located using per-frame pixel measures and visually
corroborated. First/last audio signal use decoded stereo RMS over 10 ms
blocks; onset/cessation agree across thresholds of 0.0001, 0.001 and
0.01 full scale. These are recording-time estimates, not physical key
ingress, transport handler entry, render clocks, or DAC latency; frame
granularity 41.71 ms plus uncalibrated overlay/capture/A-V offsets.

| Event (seconds from recording start) | T6a Follow off | T6b Follow on |
|---|---:|---:|
| F6 overlay | 22.981 | 76.076 |
| Recorded audio first onset | 23.64 | 77.35 |
| First green playback row 00 | 24.858 | 78.745 |
| F8 overlay | 29.154 | 83.000 |
| Green row 0F | 41.917 | 96.221 |
| Last recorded signal (external termination) | 55.09 | 108.46 |
| F6 overlay → recorded audio (approx. s) | 0.66 | 1.27 |
| F6 overlay → first green row (approx. s) | 1.88 | 2.67 |
| Audio onset → F8 (approx. s) | 5.51 | 5.65 |
| F8 → external termination/audio cessation (approx. s) | 25.94 | 25.46 |
| Mean presented rows/s (00→0F) | 0.88 | 0.86 |

At ~1/2/3 s after audio onset, both trials show respectively no green
row, green 00 and green 01. At F8, both show row 03 while playback
continues. Row 0F appears 18.28/18.87 s after audio onset.
At ~54/108 s in the recording the displayed rows are 17/19 hex,
respectively. With Follow off, the top visible row remains 00; with
Follow on the viewport eventually moves to keep the presented head
visible (top visible row 09 at ~108 s). Both sessions are still
visually updating slowly and playing immediately before the externally
issued kill command; neither reaches a visible stopped state. Audio
continues above the RMS threshold until termination (first onset has a
brief ~30 ms drop; no such drop in the second). Both show a Warnings (1)
badge during the backlog; warning text is not inspected, so this does
not establish an underrun or its cause. Numeric audio analysis does not
establish subjective audible continuity, true producer position,
hardware underruns, or exact actual audio output latency.

First attempt was longer than the proposed 3 s before F8 and 10 s
observation after F8. Nevertheless both demonstrate non-recovery during
those limits and beyond, with no successful F8 service/acknowledgement
observed. Treat these as right-censored end-to-end stop response
observations, not 25-second measured transport stop latencies.
Do not repeat a lengthy overload run. Follow-independent sluggish
presentation and stop failure are established; the optional scroll
path is not necessary for the failure, but this pair alone cannot
quantify the cost of Follow or establish dispatcher/producer timing.
T5 already demonstrated expensive ordinary input without any playback
pressure. T7 should now measure CPU, allocations, discrete and deferred
visual work, position publication/admission/application and stop
handler ingress rather than assume the source of the backlog.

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

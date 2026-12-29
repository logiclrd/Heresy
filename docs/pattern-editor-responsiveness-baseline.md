# Pattern editor responsiveness — UI1 investigation (#158)

**Status:** investigation in progress; UI1-T5/T6 reference-desktop video
measurements establish severe responsiveness failures with or without
Follow; T7 live CPU and allocation traces identify the dominant cost;
stage/queue instrumentation and scale qualification remain outstanding. Neither the suspended Q1 of #156 nor UI2 is being implemented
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

## UI1-T7 — first live EventPipe profiling results (2026-12-29)

Owner delivered five complete 20-second EventPipe v4/5 FastSerialization
traces, five corresponding 21-sample `top -H` logs, archived privately as
`traces.tar.xz` (21,053,272 bytes, SHA-256
`87fbd7fb7a3fc8addd8368fe39a48cdcd1671b487d5cef255a4668f71d1488dc`).
No raw trace, owner file path or song is committed. Separate runs of
the requested CPU cursor, scrollbar, Follow-off, Follow-on and
gc-verbose cursor profiles. Owner added a local stderr diagnostic to
retrieve the inaccessible warning; owner confirms all five profiles
were captured after this local stderr output was added, not with the
untouched source of T5/T6. No other change was reported. Do not equate
these observed-profile times with T5/T6 uninstrumented stopwatch/video
times. Owner additionally reports F8 immediately after audio onset
still had not stopped playback after a whole A iteration; repeated
F8/Stop-button actions for ~30 s in another run also did not recover.
These are qualitative extra overload observations, not timed handler
service measurements; do not repeat such prolonged input flooding.

Warning confirmed by owner with stderr diagnostic:
`HRSEQ003` ignored incompatible voice-specific
`ApplyPitchSlideDownCommand` on flattened source logical channel at row 9;
applicable source-volume operations remain active. This is a sequencing
diagnostic, not evidence of audio starvation. Subjective listening
and hardware underrun observations remain separate.

### Method / trace integrity

The implementation host has no .NET SDK or dotnet-trace. A private
purpose-specific reader decoded the v4/5 FastSerialization framing,
compressed event headers, metadata IDs, stack definitions scoped by
sequence points, and CLR MethodLoadVerbose/MethodDCStopVerbose
address ranges (including rundown) from the actual files. Object end
markers, block lengths, timestamps and stack references were checked;
all files reached end marker with no missing referenced stacks, and
no detected adjacent capture-thread sequence gaps. This is not a
complete TraceEvent-compatible parser or a guarantee of no loss at
session boundaries. Resolved all main-thread samples to at least one
managed frame. No native frames/symbols or precise on-CPU timing;
sample counts are thread-time samples (including blocked/external
states; variable realized sampling frequency), with distinct per-trace
denominators rather than treating counts as milliseconds. Method
intervals from rundown do not cover all native or inlined functions.
Use standard dotnet-trace/TraceEvent for independent cross-check if
needed. Format reference:
[PerfView NetTrace v4/v5 format](https://github.com/microsoft/perfview/blob/main/src/TraceEvent/EventPipe/NetTraceFormat_v5.md).

| CPU profile | Actual non-rundown event span (s) | UI-thread samples | Process main TID | Mean main-thread CPU | Render-loop CPU | Background GC CPU | Buffered producer CPU |
|---|---:|---:|---:|---:|---:|---:|---:|
| cursor | 20.035 | 9705 | 3624890 | 67.10% | 2.85% | 23.04% | idle |
| scroll | 20.040 | 18427 | 3625766 | 3.80% | 29.35% | not prominent | idle |
| follow-off | 20.033 | 8539 | 3626537 | 75.68% | 2.80% | 28.04% | 6.18% |
| follow-on | 20.035 | 8433 | 3627310 | 77.33% | 2.90% | 27.06% | 5.50% |

CPU figures are simple arithmetic means of 20 one-second `top -H`
intervals excluding initial sample, per logical core. Main thread
identified by PID == TID and Avalonia main-loop stacks; render loop
identified by `Avalonia.Rendering.SleepLoopRenderTimer.LoopProc`,
producer by `BufferedAudioOutputSource.Produce` and background GC
by native thread label. The compositor was active in the scroll
control (substantial render-thread CPU); this is not a generic
inability to paint the grid. Producer threads consume small fractions
of a core during overload and have many wait samples; no direct
queue-depth, underrun, or producer-deadline inference. Host had about
4 GiB available RAM and nearly full swap at initial top sample;
the controlled comparison is on that host, not proof of swap I/O
causing the UI failure.

### Main thread inclusive managed stack sample counts

| Method/group (nested, non-additive) | Cursor / 9705 | Scroll / 18427 | Follow off / 8539 | Follow on / 8433 |
|---|---:|---:|---:|---:|
| OnCellKeyDownAsync | 5704 (58.77%) | 0 | 0 not asserted | 0 not asserted |
| SetPlaybackPosition / MainWindow posted callback | 0 | 0 | 7030 (82.33%) | 7043 (83.52%) |
| RefreshCursorVisuals | 5687 (58.60%) | 0 | 7025 (82.27%) | 7035 (83.42%) |
| PatternEffectStripControl.Rebuild | 5574 (57.43%) | 0 | 6920 (81.04%) | 6922 (82.08%) |
| BuildTab | 4768 (49.13%) | 0 | 5965 (69.86%) | 5949 (70.54%) |
| BuildContextMenu | 4401 (45.35%) | 0 | 5505 (64.47%) | 5510 (65.34%) |
| BuildPopulatedTrackerPicker | 4069 (41.93%) | 0 | 5106 (59.80%) | 5139 (60.94%) |
| BuildTrackerCommandChoice | 3928 (40.47%) | 0 | 4942 (57.88%) | 4930 (58.46%) |
| MediaContext.Render | 790 (8.14%) | 313 (1.70%) | 853 (9.99%) | 878 (10.41%) |
| any LayoutManager frame | 448 (4.62%) | 222 (1.20%) | 519 (6.08%) | 533 (6.32%) |
| Monitor.Enter_Slowpath | 2875 (29.62%) | 184 (1.00%) | 3176 (37.19%) | 3407 (40.40%) |

CPU samples are inclusive stacks, not exclusive CPU or stopwatch
durations. Do not add ancestry percentages or attribute Monitor
samples to a specific lock or claim contention is independently
causal (thread-time may include suspension/wait). Layout is often
a descendant of rendering. No samples of RequestPlaybackFollow in off,
7 in on (may also inline); no sampled StopPlayback/StopAll path.
Sampling absence does not prove lack of a short handler invocation.
The repeated playback callback is sampled executing on the actual
UI thread, not an inferred producer call tree. In both Follow
states synchronous reconstruction dominates, even before deferred
layout/render. Cursor's comparable static path is live-confirmed.

### GC/allocating stack evidence

CPU-profile GCStart events (not sampler-induced suspensions):
cursor 726 (gen0 14/gen1 702/gen2 10); scroll 4 (2/2/0);
follow-off 819 (19/788/12); follow-on 829 (20/798/11).
Generation is condemned depth, not mutually exclusive heaps collected.
The separate cursor-gc trial spans 20.045 s, 677 starts
(12/655/10). Paired GC-related execution-engine SuspendBegin to
RestartEnd intervals (reason 1 or 6 only; excludes reason 0
sample-profiler suspends) account for ~9.17 s cursor, ~0.036 s
scroll, ~10.30 s off, ~10.40 s on, ~9.55 s cursor-gc. These are
approximate matched suspension windows including suspension acquisition
and restart, not GC CPU or exact all-thread stop time; unmatched
boundaries excluded, some pairing anomalies amid sampler suspensions
in CPU profiles. Do not sum concurrent GCStart→GCEnd durations.
Approximate GC-related suspension burden corroborates native BGC
thread CPU and substantial allocations, without claiming causality
from suspension counts alone.

cursor-gc decoded 52,339 GCAllocationTick V4 events, weighted by
AllocationAmount64 (sampled interval bytes; not exact object-level
counts or retained heap size); total 5,575,696,304 B (~278 MB/s),
main thread 52,073 events and 5,547,345,232 B (99.49%).
Main-thread inclusive allocation weights:

| Method | Bytes | % of UI sampled bytes |
|---|---:|---:|
| OnCellKeyDownAsync | 5,372,371,752 | 96.85 |
| RefreshCursorVisuals | 5,368,740,696 | 96.78 |
| PatternEffectStripControl.Rebuild | 5,366,396,792 | 96.74 |
| BuildTab | 5,118,161,328 | 92.26 |
| BuildContextMenu | 4,852,030,616 | 87.47 |
| BuildPopulatedTrackerPicker | 4,505,382,776 | 81.22 |
| BuildTrackerCommandChoice | 4,371,674,376 | 78.81 |
| MediaContext.Render | 169,861,544 | 3.06 |
| any LayoutManager frame | 111,833,000 | 2.02 |

Sample-attributed type weights include ~575 MB MenuItem, ~396 MB
Border, ~252 MB NotifyCollectionChangedEventHandler, ~202 MB
EffectiveValue dictionary entry arrays; these identify allocation
sites/types, not precise bytes per object type. GC tick assigns
the allocation interval to the sampled object/stack; overhead
and sampling bias remain. No claim of 5.6 GB permanently retained.
The separate allocation trial's UI CPU mean 70.18%, BGC 25.82%;
profile overhead differs from ordinary video baseline.

The specific amplification mechanism is now live-confirmed:
every changed presentation invokes a full-grid cursor refresh;
for each affected realized effect strip, unconditional Rebuild
clears/re-creates tab controls and attaches a fresh context menu.
For each populated tab the context menu eagerly builds two complete
26-command tracker menus ("Before selected"/"After selected"), i.e.
52 choice MenuItems plus icons/handlers per tab, in addition to
other menu controls. All this happens for ordinary cursor or
playhead changes even though the menus are never opened. With
hundreds of populated tabs the per-pass construction count is
potentially tens of thousands. Pattern A contains 897 authored effect
entries; if all 897 are realized as populated tabs in a pass, that is
897 context menus and 46,644 command choice MenuItems alone (52 per
tab, before other menu items, icons and handlers). These are conditional
static counts, not yet measured live construction counts; actual realized
count and calls/durations still require stage measurement. Hence the measured hot
path is not simply "Avalonia is slow" or "Follow scrolls too much".
Preserve UI2 invalidate/reconcile and UI3 localized refresh scope;
prioritize avoiding wholesale unchanged strip rebuild and eager
context-menu recreation, including lazy construction and appropriate
reuse of immutable menu descriptors or safe ownership-aware menu instances.
Preserve clicked-tab and effect-index semantics; do not assume that sharing
one mutable Avalonia control across owners is safe (not a fix authorized
in UI1). The traces
do NOT establish exact notification rate, pending depth, enqueue age,
exact input handler/transport timing or true audio device position.

### Next evidence required

T7 sampled CPU/allocating stacks completed; retain targeted diagnostic
stage/dispatcher timing and identity/count instrumentation as outstanding
before UI1 closeout. No further long baseline overload or broad trace
matrix needed yet. T8 first perform uninstrumented idle cursor comparisons
on deterministic variants (see below): original A, dense/no-effects A,
sparse/no-effects A, original A/B/A projection and scaled A/B/A/B/A
projection. Confirm actual editor load and compare the same warm
vertical cursor cohort; rate or visible-video marker delay, quality
of viewport/scroll, and fixture dimensions. Use the existing T5
original A cohort as reference unless repeating is needed for build
comparability. This will distinguish effect-menu density from generic
whole-grid visit costs. Subsequent bounded diagnostics should count
per-refresh cell/strip/tab/menu visits and measure refresh and
position-stream posting-to-handler service age and backlog with
entry/ack for F8, using off-UI collection and no realtime instrumentation.
No production fix in this commit.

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

### Owner effect-removal control (UI1-T8a, qualitative)

Owner used `jq` to empty all `effects` arrays in a copy of the original
fixture, preserving the remaining authored data by report. The owner reports
that the previously severe performance issue is nonexistent on the resulting
copy. This is a particularly discriminating intervention consistent with the
sampled synchronous effect-menu reconstruction and allocation amplification.
It is a user-created equivalent density control, not the exact generator
output; exact variant hash, actual gesture latencies, realization count and
separate playback/scroll observations were not supplied. Treat the result as
strong qualitative evidence for the dominant cause of the observed severe
responsiveness loss, not as proof that all other costs are zero or that
presentation notification overload can never arise from other work. Stripping
effects changes the playback schedule as well as UI density; idle cursor
comparison is the cleanest control. T8b sparse and T8c/d occurrence controls,
plus bounded T7 stage/queue measurements, remain outstanding. No fix applied.

### Owner generator-controlled workload comparisons (UI1-T8a–d)

Owner now reports running all T8 scenarios with the deterministic
generator. Both dense and sparse no-effect versions perform well,
consistent with the earlier independent jq experiment. The original
A/B/A projection is commensurately slower than standalone A; expanded
A/B/A/B/A is slower still, with screenkeys overlay often fading before
the UI visibly reflects a cursor movement. Exact timing, number of
recorded gestures, frame data and realized grid counts not supplied;
do not assign a numerical speedup or linear scaling exponent. This
confirms a native load/workload comparison in addition to structural
generator tests. T8 qualitative density and repeated-occurrence
comparisons complete. Independent baseline evidence and sampled stacks
support effect-dependent synchronous reconstruction as dominant severe
cost, while outstanding T7 stage/count and presentation notification
queue measurements must establish actual work counts and backlog
growth. Avoid further prolonged overload runs.

## Targeted UI1 stage and presentation-stream diagnostics

The diagnostic-only instrumentation was added after the T5–T8 baseline
evidence; no cursor/strip/transport/dispatcher behavior or priorities
changed. The app must be freshly built from the implementation branch for
these trials. `HERESY_UI1_CSV` opt-in must be supplied before application
startup; unset for normal behavior. Use a new file per process. The static
initializer runs from MainWindow before subscribing to playback position
notifications. The transport's position subscriber is on the existing
position timer/control paths (not the PCM/audio callback). Notification
measurement reserves/publishes a value-type record in a preallocated fixed
array with an atomic index and ready flag; no lock, wait, formatting, file
operations or allocation in the writer. UI measurement is coarse per
operation and thread-local count deltas, not one event per control. No new
diagnostics in the realtime producer/callback. The disabled path skips
storage, thread creation, timestamps and counts (some guards/scope overhead
remains; compare disabled baseline). No sharing of mutable control instances.

Journal holds 32,768 records and stops accepting at 180 seconds. A dedicated
background writer drains committed slots sequentially and flushes every
~200 ms; no periodic UI action needed. It creates the file exclusively;
failure reports to stderr and disables measurement. No overwrite/wrap:
reserves beyond capacity counted as dropped. The latest comment reports
reserved/dropped/flushed; an uncommitted reservation delays the drain,
partial tail can be lost on external termination or deadline, and OS
buffer flush is not power-loss durability. Do not treat missing records
as a negative event if capacity/tail checks fail. This journal is not a
dispatcher queue and its reservation depth not presentation backlog.

### CSV interpretation

Columns are `index,ticks,thread,kind,id,a,b,c,d,e,f,g,h,i,j`.
The first comment gives Stopwatch frequency. Timestamps are monotonic
Stopwatch ticks; thread is managed thread ID, not OS TID. IDs used for
correlation are journal-local, not transport session IDs; do not compare
between captures. Position identity fields a–e are pattern ID, pattern row,
sequence ID (0 absent), sequence-entry index (-1 absent), editor callsite
session (0 absent). Pattern ID 0/row -1 means clear. PositionPost records
the subscriber immediately before the existing post (attempt, not native
dispatch ingress or proof of successful Post); PositionBegin, PositionRoute
(after compatibility check), PositionEnd use same ID. At known successful
posts calculate pending-not-started = posts minus begins; outstanding
including service = posts minus ends. Calculate posting-to-entry age,
arrival/entry/completion rates, and callback service intervals (matching
IDs); label incomplete ends as censored. Order by ticks and index with
awareness of concurrent reservations. ApplyBegin/ApplyEnd are separate
per-application scopes; ApplyChanged indicates a changed position passed
the editor gates. Align these nested synchronous scopes by thread/time,
not invented shared ID. Compare applied identity to the latest observed
post; do not infer true DAC/audio producer position, or whole-dispatcher
queue depth. This instrumentation doesn't track every dispatcher stream.

CursorBegin records key enum, display row and channel; CursorEnd scope
duration includes any async await and possible deferred scheduling, not
physical input time. PlaybackKeyBegin/End record the UI playback-key
entry/exit; StopBegin/End and StopTransportBegin/Return distinguish the
stop method from successful transport API return. StopEnd is scope exit,
not necessarily successful stop. No physical F8 ingress unless independently
observed. HeadersBegin.a is realized header dictionary count, not number
of actual changed headers; HeadersEnd.a is scope duration. RefreshBegin.a/b
are context rows and realized cell-border dictionary count.
RefreshEnd columns:

- a: elapsed ticks; b: context rows; c: border dictionary count;
- d: actual nonnegative cell visits; e: SetVisualState calls;
  f: strip Rebuild calls; g: tab builds; h: populated context-menu builds;
  i: tracker command choice builds; j: inclusive cumulative Rebuild ticks.

These counter deltas are scoped to RefreshCursorVisuals and include nested
synchronous work, so don't double-count if scopes nest. `Menu` counts
populated tab menus, not the empty-menu construction in SetEffects.
Row-header counts do not include actual property differences. Timing scopes
record entry and exit, not actual physical presentation, and don't directly
measure deferred Avalonia layout/render; use CPU sampling evidence alongside.
No additional diagnostic writes from realtime/audio producer.

### Owner capture

Use a separate worktree to retain the earlier local stderr patch and
unchanged baseline. Fetch branch, add detached worktree at its head and
initialize submodules, then build using the usual `run` script in that
worktree. Optional disabled-path brief comparison before enabling:
launch without environment variable and check earlier ordinary behavior is
unchanged. If .NET build fails, return complete error; Step Implementation
has no SDK to compile locally. Run `dotnet test Heresy.Tests.UserInterface/
Heresy.Tests.UserInterface.csproj -c Release --filter
FullyQualifiedName~Ui1DiagnosticsTests` (single shell line) for targeted
capacity/publication regressions when convenient. No assertion of passing
tests before execution.

Four short fresh launches (all within 180 s from process start, no editing
or saving):
1. dense original A, 10–20 alternating isolated Up/Down movements; wait
   for each response. Scope the steady state after opening/compilation.
2. dense no-effects A, 20 alternating Up/Down movements; same viewport.
3. scaled A/B/A/B/A projection (first A order/Pattern editor from root),
   ~3–5 isolated moves; stop if backlog grows.
4. original A Follow off, warm, F6, after ~3 s audible playback press F8
   once; observe up to 10 s, then if unrecovered stop externally. No
   repeated F8. Allow background export to flush (e.g. tail last CSV
   lines from terminal). The existing T6 Follow-on CPU evidence is
   sufficient to select one queue measurement initially.

For each launch:

```sh
# use new paths, absolute recommended; avoid existing files
HERESY_UI1_CSV="$HOME/ui1-dense-cursor.csv" ./run
# Wait until the timed trial ends, then verify trace appended/flushed:
tail -5 "$HOME/ui1-dense-cursor.csv"
```

Use different filenames for each trial. Return four CSVs, actual commit,
build/test results, rough timing of opening/action cohort, and whether F8
was observed/read by app or externally killed. No raw traces committed.
If possible record screenkeys for the short F6 trial only; not required
for counts. The prior T5/T6 video is the independent input/visible
baseline. Keep measured profiled vs enabled/disabled costs separate.
No need to repeat extended overload runs. Production remediation remains
out of scope.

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

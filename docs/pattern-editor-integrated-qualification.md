# UI5 integrated qualification (#158 / draft #159)

## Preflight and qualification boundaries

Observed assigned base `31d2c83292de270d00721d5245ef3031094f2b4a`,
same as specified; no intervening commits. Prior executable
`d375fed0cd313fc3c0e548010d22f54e10dbdc46` passed CI 53271744057
(6974 pass / 23 skip / 0 fail). Exact base CI 53272884888: all six
jobs successful, including Debug build, Release suite and native package
smoke. This step adds only opt-in diagnostics and tooling initially.
#160/#161 independent UX, #162 three accepted upstream exceptions and
suspended Q1 (#156/#157) remain out of scope. No renderer/transport changes.

Source audit: UI2 `PlaybackPresentationReconcilerTests` exercises
bursts, acquisition-before-post, concurrent release, invalidation during
apply, close/rejection and actual dispatcher fairness. UI3
`PatternVisualRefreshTests` verifies local descriptor/state work;
UI4b `PatternGridSurfaceTests`, `PatternGridSurfaceInputTests`,
`Ui4EditorDiagnosticsTests` cover two-axis actual furniture/cell
collection, measured geometry and retirement, source/effect anchors,
capture, focus, logical reveal and reuse. `PatternEditorContextTests` and
`PatternEditorHistoryTests` cover shared alias targets, obsolete cell
input and history. `PatternMovingRecordingTests` includes held
presentation versus ordered gestures, actual prefix reveal and exact
script occurrence; `PatternPlaybackFollowTests` covers repeat mapping,
F7 reveal and resize. `RecordingVisitHistoryTests`,
`RecordingHeadTransportTests`, `RecordingTargetDecisionTests`,
`RevisionEventHandoffTests`, `PlaybackSnapshotStateTests`,
`BackgroundPlaybackControllerTests`, `CommittedQueuedPlaybackTests`
and playback/render suites cover actual visit, snapshot, PCM and
transport ownership. Existing tests are in the full Release solution
suite; do not substitute these for physical acceptance. Prior exact-head
CI remains evidence for unchanged production paths. New capture-profile
tests and complete final Debug/Release/package CI pending at publication.
No .NET installation available in implementation scratch; connector
source access and remote CI used instead of provisioning ~1.1 GiB to
compile a diagnostic-only change. No local C# pass claimed.

Original private fixture verified locally: 477413 bytes,
SHA-256 `fe63a0063a06377bb586711d98efba9a113c748822a3d9dbf7f92d16b124b4c4`.
Variant generator ran on exact bytes outside repo. No owner fixtures or
raw evidence published. Existing Python tools plus new summary tests:
14/14 local pass; Bash syntax checked. Native pilot pending.

## Linux preparation (once, from repository root)

Use the published UI5 capture revision (not prior UI4b apphost). Close any
other Heresy process first. Preserve normal audio and device settings.
Record exact head, SDK, OS/window system, theme/font/DPI and actual
window/viewport sizes. Reference Ubuntu 26.04 KDE X11, 1920×1128 client,
1920×904 DIP grid, 48 kHz stereo SDL native push elastic nominal 60 ms,
default speaker processing, no forced GC or tracing. Expected source
target approximately 2880 frames; negotiated device period/rate may differ.
Do not override buffering or device period to get better results.

```bash
git status --short
git rev-parse HEAD
git submodule update --init --recursive
dotnet --info
dotnet build Heresy/Heresy.csproj -c Release
exe=$(dotnet msbuild Heresy/Heresy.csproj -p:Configuration=Release -getProperty:TargetPath)
exe=${exe%.dll}
test -x "$exe"
dir=$(mktemp -d "$HOME/heresy-ui5.XXXXXXXX")
original=/absolute/path/to/Heresy_Q1_RowMutation.hm.json
wc -c "$original"
sha256sum "$original"
# MUST match exact size/digest above; stop if mismatched.
cp -- "$original" "$dir/original.hm.json"
python3 tools/ui1_fixture_variants.py "$dir/original.hm.json" "$dir/variants" >"$dir/variant-manifest.json"
python3 tools/ui4_fixture.py "$dir/sparse.hm.json" --width 8 --repeats 1 --density sparse
printf 'exe=%s\ndir=%s\n' "$exe" "$dir"
```

Keep the same shell (or restore those variables) and fresh label for each
case. All edits on disposable copies (Save As separately for T5 only).
No forced collection, bulk stress or trace profiler. Launch:
`bash tools/ui5_capture.sh LABEL off|short|sustained "$exe" "$dir"`
with one actual mode (not literal alternatives). Off mode clears UI and
audio CSV switches, short mode writes schema 5 and native SDL CSV.
Sustained mode adds `HERESY_UI1_SUSTAINED=1` to the same schema: 262144
fixed slots (~30 MiB reserved journal storage), 600 seconds from writer
start; default 32768/180 unchanged. No per-event allocation or IO added.
Footer has reserved/dropped/flushed and expired flag. It records a
flushed prefix, not a guaranteed graceful-exit marker: wait 2 seconds
quiet before closing normally, inspect last footer; if final departure
is censored, do not claim the unseen suffix. Stop the five-minute trial
well before expiration. Audio CSV samples native source queues every
250 ms and includes start/stop records when disposed normally; *not*
hardware underrun counter or DAC playhead.

The monitor emits external epoch/RSS/HWM/MemAvailable once/sec, terminates
after 170 s short/off or 660 s sustained, or at RSS >=2 GiB / available
memory <1 GiB. Check values against module baseline; abort manually if
RSS grows by ~1 GiB, interaction becomes unusable, sustained lag/faults,
or audio fails. F8 once; if unresponsive Ctrl-C in launch terminal
(TERM then KILL only that app PID). Do not continue feeding input.
If interrupted by watchdog or capture expires before the trial endpoint,
mark censored; no invented pass. Use monitor's stderr/log + exit status.
No process-wide kill. Use fresh output paths and do not append across
sessions. Inspect stdout for SDL device format, warnings/faults;
on failure report, don't blindly repeat.

### UI5-T1 — short pilot (report before further trials)

```bash
bash tools/ui5_capture.sh t1 short "$exe" "$dir"
```

1. File > Open `original.hm.json`; wait for module compile/progress to
   finish, leave Pattern editor closed 2 s. Open the standalone song-tree
   Pattern A (128×8, *not* Root sequence). Note actual viewport, status
   and timing to usable display. Rest Pause/P, Note field, no selection.
2. In visible middle rows perform ten isolated alternating Up/Down
   presses (not autorepeat), then scroll vertical and horizontal thumb
   away and back; navigate one row to reveal cursor. Follow checked.
3. Press F6 (standalone repeat from row 0); once audible let run ~8–10 s.
   Press F8 once. Verify status stopped, no highlight/catch-up and audible
   cessation. Wait 2 s, reopen/play briefly only if desired to verify
   repeatable capture (not required). Close normally within 120 s launch.
4. Return `t1.ui.csv`, `t1.audio.csv`, `t1.rss.txt`,
   `t1.stdout` and `t1.summary.json` privately (or summary plus CSVs).
   Verify header schema=5, frequency positive, cap=32768 duration=180,
   footer reserved=flushed=records and dropped=0, expired=0;
   analyzer should see paired cursor, draw, Stop/transport and PositionRoute,
   a clear/current null, at most one recorded pending-or-running,
   zero at end, native push `observed_queued_frames`, device rate/channels
   and no faults. If footer missing, unreadable or not fully flushed,
   send actual results, no repeated long test. This is a pilot, not the
   main benchmark. Report exact SHA/settings and observed behavior.

### UI5-T3 — reference (after pilot review)

One short diagnostics-disabled counterpart `t3-off` on original A:
same open/navigation/scroll, Pause/P, 4 current-channel / 8 whole-row
audition (both advance row), 5 s F6 Follow checked, single F8. No journal;
compare perceived responsiveness and sound. Then:

- `t3-a` short, original A standalone: wait idle, open/close via back,
  reopen same target in same process, noting usable display and first
  collection. At visible row ~16, Note column, Pause/P, mouse off effect
  stacks; perform >=30 isolated Up/Down alternations (wait each change),
  separate short autorepeat, scroll both axes independently, resize half
  width and restore, scroll cursor outside view then navigate to reveal.
  Test 4/8 in Note field with Hold (release physical key), a few distinct
  note entries at Skip=1 on disposable copy, undo/redo, open populated
  effect menu and Escape, toolbar focus and return to cursor. Check
  no unwanted edits on scrolling. F6 Follow unchecked ~8 s, F8 once and
  wait for clear; F6 Follow checked ~8 s, F8 once. Close normally. If time
  tight split independent `t3-a-nav` and `t3-a-play` rather than censor.
- `t3-aba` short, original Root Sequence, open first A order (A/B/A,
  264×8). Warm reopen; >=30 isolated Up/Down at visible Note field,
  scroll to B then later A, edit first A cell and inspect later A alias,
  undo/redo and inspect values (known #161 cursor placement not new
  failure). F7 at later A local row ~16, verify correct order; F8.
  F6 on Sequence is one-shot, not repeat; F5 root traversal. Report
  exact occurrence/row; do not count a Sequence natural end as F8.
- `t3-control` short, `variants/dense-no-effects.hm.json` A standalone,
  same warmed stationary >=30 Up/Down and matched viewport as t3-a.
  No exhaustive replay. This density control changes musical effects;
  not a matched musical timing comparator.
- `t3-expanded` short, only after reference safe and reviewed,
  `variants/scaled-occurrences.hm.json`, first A in Root (A/B/A/B/A,
  400×8). Warm reopen, 30 Up/Down, scrollbar trips and visible comparison,
  no extra large native test. Report actual viewport/offset and same
  instance reuse only if EditorLife/Reused or identical editor ID.

Reference comparisons: UI1 dense cursor median/p95 1036.72/1245.49 ms
(n=20), 76 awaiting service by ~21 s, F8 handler not reached. UI3 dense
0.575/3.875 ms, single outstanding, F8 handler to Stop API ~1.3 ms,
Stop-only ~5.2 ms. UI4b matched first Projection-to-Loaded 299/306/272
ms original/no-effect/expanded versus UI4a 1523/1447/3745;
principal allocations 6.44/6.34/12.81 MiB vs 201.78/163.47/627.67;
first actual draw 35.14/21.36/37.88 ms, separately counted. No need to
repeat entire UI4b matrix; scopes and physical endpoints kept distinct.

### UI5-T4 — sustained trial (only after T3 safe)

`bash tools/ui5_capture.sh t4 sustained "$exe" "$dir"`. Open original A
standalone, wait compile quiet. Confirm Pause/P, Follow on. Press F6
(standalone playback repeats A from row zero); start a stopwatch at
actual audible playback, record UTC wall-time annotation (for audio CSV
context only). Verify row wrap and continued audible playback.
At least **five uninterrupted minutes**; no restarting. About once per
minute do a brief navigation burst, horizontal scrollbar trip,
selection/reveal and resize/restore while audio plays, leaving quiet
intervals between gestures. With Follow off briefly scroll away from
playback, then re-enable, verify current position rather than catch-up;
mark timing and expected behavior. No recording admission or authored
edits needed during this sustained trial. Return Follow on. At >=300 s
of continuous audio press F8 exactly once; mark wall time, observe
sound cessation, latest null, no stale highlight, lag or backlog; remain
idle 5 s then close. Prefer finish <500 s after launch. Capture native
audio/log, all files and actual active duration, approximate gestures,
any interruption or warnings. If muted, natural end, stopped/restarted
or trace censored before stop, report rather than count uninterrupted.

Separate `t4-life` short original Root one-shot F5/F6/F7, F7 later A,
stop/restart, Follow off/on, Back to Sequence/list and reopen later A
while playing, switch to standalone B (or another disposable document
where allowed) and F8 after replacement; verify current exact
occurrence, no stale updates, then natural end with audible tails
versus F8 panic (use sparse/simple song if timing permits). Avoid
reproducing dispatcher stalls physically; deterministic tests cover them.

### UI5-T5–T7 — later batches after reference

T5: use disposable sparse fixture and separate prefix/ghost generated
fixture (`tools/ui4_fixture.py ... --prefix-ghost --density sparse`).
Exercise moving PlayRecord/Record, P repeat vs S one-shot, F5/F6/F7,
actual Note On/Off and real EK490+ MIDI, focus/scroll, accepted note
gestures and actual authored data, velocity selection/bend and repeated
Note On, preview held release and F8. Save a disposable result privately;
exact test rows/admission and input sequence supplied after reference.
Do not redo all MIDI arc checks. T6: ordinary sparse plus agreed modest
scale, no larger native grid without reviewing 400×8 and owner assent.
Reuse UI4b exact fixed-slice deterministic evidence; compare visible
width/rows and retained inventory, not whole document linearity.
T7: targeted Windows/macOS exact-head Release short playback/Follow/F8,
later occurrence, scroll/edit/preview/release/popup/focus plus short
moving record/MIDI if practical. Record OS, physical/VM/remote route,
input, audio, viewport. No repeat of accepted #162 upstream issues.
Each separate reportable batch; further instructions before execution.

## Interpretation

`python3 tools/ui5_analyze.py LABEL.ui.csv --audio LABEL.audio.csv`
produces compact counts, finite distributions (nearest-rank p95 only
at n>=20), observed stream high-water of scheduled-not-begun/running
and combined from Post/Begin/End records (Close retires pending);
gate version is authoritative, logging cross-thread reservations are
observations, not atomic inspection. Release logged after release CAS
may be reordered relative to new acquisition. A dropped or incomplete
prefix cannot certify later convergence. Compare final non-null routes
and null route, start/revision/session/occurrence and release; stream
span/row wraps are candidates for repeats, not actual musical history
or proof of uninterrupted audio. Route timestamp age is same-process
Stopwatch source-to-route proxy, not physical input/presentation.
StopBegin→StopTransportBegin/Return, StopEnd and candidate subsequent
null route are separate boundaries; the return is API acknowledgement
(not exact internal authority linearization), candidate null needs
identity/order verification against raw records; no DAC inference.
Cursor keys 24/26 = Up/Down, scopes are managed handler work, may
include awaited operations for nonordinary keys; no ingress claim.
DrawCollection is UI-thread collection and allocation, not pixel
presentation; EditorSurface and EditorDraw/Primitives actual counts
include generation-cumulative creation counters; compare per editor,
revision, viewport and density, not exact bytes of compositor objects.
Minute bucket summaries are proxies for sustained trends. Use existing
`ui4_analyze.py` for detailed correlated phases and lifecycle as needed
(on short traces); full raw journals kept privately, not committed.

Primary goals: ordinary stationary p95 comfortably within ~16 ms
handler work; input-to-handled/visible and F8 service around 50 ms
where genuinely measured, no routine >100 ms saturated service. Use
Screenkey/recorded display and captured audio on common stream if
agreed with owner; report frame rate, overlay marker to first visible
change and captured audio cessation with frame uncertainty and unknown
overlay/capture latency. Screenkey is asynchronously presented, **not
physical actuation or OS ingress**, screen/audio capture not DAC.
No subtraction across unrelated clocks. Report unmeasured endpoints
explicitly; no implied hard hardware underrun count.

Audio native CSV per-device sessions running queue depth (source frames)
and min/empty observations, submitted/consumed frames, producer
budget/fault and device period. Classify time with owner start/stop
markers and session records to distinguish active vs paused/idle/faded;
running sample alone need not mean musical attachment. The analyzer
does not automatically classify those intervals. Audio counters may be
non-atomic snapshots and native empty observations exclude intentional
unprotected idle; observe actual listening/capture. No hardware-
underrun count. Compare coarse external RSS separately from allocation
and live cache counts. No extrapolated maximum song guarantee.

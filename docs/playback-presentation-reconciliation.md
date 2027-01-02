# Bounded playback presentation (UI2, #158)

UI1's original measurements and schema-1 interpretation remain in
[the baseline/runbook](pattern-editor-responsiveness-baseline.md). The
expensive full tracker refresh and effect-strip rebuild intentionally
remain in this step. The presentation queue fix is independent of UI3.

## Authority and lifetime

The transport's position timer retains the most recently published position.
No musical schedule, presentation clock, audio producer, buffering,
recording visit history or input admission is replaced by a UI clock.
`IPlaybackPositionTransport.CurrentPlaybackPresentation` reads position,
source-document reference, snapshot generation/automatic compatibility,
timeline lifetime ID, explicit cursor-start ID, trace-session availability,
position version and publication timestamp together under `_positionGate`.
The lazy facade forwards the read and subscriptions without constructing
audio. No separate position and snapshot getter pair is used by MainWindow.
The snapshot generation can advance within a timeline as a catalog
publishes or voice currency changes; it is not the timeline's identity.

The normal request path stops previous position tracking before publishing
the successful new document snapshot and installing its timeline. A stop,
incompatible automatic revision, failure, or natural timeline completion
retires tracking and its cursor-start/trace identity, including when the
previous position was already null. A presentation-clock miss is just a
null position of the *same* timeline. The timer uses the automatic owner
captured when installing that timeline; if the automatic owner has been
replaced before position tracking is stopped, the timer does not combine
that replacement owner's clock/rate with the old request. Existing
snapshot/fault/diagnostic/health events are not conflated. Automatic
snapshot updates and compatibility changes invalidate the visual stream,
even without a row event. The legacy position value event remains for
non-visual consumers. Position invalidation has no captured row payload.

Other transport implementations providing positions must supply coherent
state and notify invalidation on position/lifetime/trace changes;
snapshot-only changes must notify via the independent snapshot event or
the invalidation itself. No unsafe historical-event or split-getter
fallback. A transport without the optional cursor-start identity interface
can play F7 normally but cannot grant the special provenance-dependent
initial reveal. The production transport and lazy facade support it.

## Handoff and dispatcher

One `PlaybackPresentationReconciler` per MainWindow holds an atomic word
containing a monotonic invalidation version, ownership bit and closed bit.
Publication MUST precede invalidation. A successful compare/exchange
increments the version and acquires ownership iff previously idle. The
acquirer posts one cached callback; later invalidators only increment the
version. No observer reads the lazy transport (or any GUI state) under the
position lock. Avalonia Post is non-inline.

The callback samples the owned word **before** reading coherent source
state, selects the current compatible editor/document, and applies that
observation on the UI thread without a shared lock. Its tail CAS clears
ownership only if the word still matches. Publication racing that CAS either
increments the owned version (the owner must post a successor) or observes
idle and becomes the new owner. In the failure case the owner remains held
and the successor represents the *same* obligation. A publication between
sampling the word and reading the authority may be seen by the first pass,
but its invalidation is conservatively not acknowledged: one redundant
pass is preferable to a lost wakeup. Versions are not row numbers or
musical visits. There is no synchronous apply loop and no periodic UI timer.

Every successor is posted at Avalonia Background priority, below Input,
Normal, and Loaded, not only yielding to F8. The real-dispatcher regression
posts ordinary/Input actions during each successive service, tests that
they execute before the next pass and checks eventual service under finite
ordinary work. This is not a hard guarantee about native OS ingress or an
individual expensive refresh. Sustained higher-priority non-presentation
work can delay Background in the usual dispatcher fashion.

Completion is in a finally: even on exception, a clean observation releases
or a newer invalidation rearms; no retry of the same failed version.
A rejected scheduler retires the stream. Close atomically fences ownership
before unsubscribe and transport disposal; a racing poster may enqueue a
no-op callback, but it cannot read disposed authority or mutate retired
controls. Only the UI thread applies or closes the actual window. The
MainWindow additionally checks the installed editor's document reference.
Editor open immediately adopts the same coherent read (not a queued
historical state); a pending reconciliation retains its obligation, and
always targets the current editor. Editor departure ends deferred Follow
work and matching Script trace provenance. Snapshot indicators/recording
synchronization keep their separately ordered notification callbacks.

## One-shot intent versus visual state

F7 is armed before the asynchronous command with a unique request ID
passed to `IPlaybackCursorStartTransport.PlayFromCursorAsync`. The ID
belongs to the installed timeline, not to row equality or a clear event.
Policy A (owner approved 2026-12-29): if the initial row was superseded,
the first current mapped row of that exact request receives the existing
minimum-distance reveal; later rows use ordinary Follow. There is no
historical highlight or scroll target. A temporary null of that request
does not consume the one-shot. A superseded request, failure, retired
timeline, incompatible mapping, newer F7, F5/F6/F8, explicit Follow
disable or departing editor cannot rearm it. A valid position outside the
editor consumes no future alias exception. If layout is not yet available,
the matching intent remains armed and targets current geometry; deferred
layout callbacks validate the source version and lifetime before applying
the one-shot. Re-enabling Follow with an existing mapped row still uses
the pre-existing minimum-distance rule, independently of F7.

Pattern recording projection is separate: ordinary reconciliation still
calls SynchronizeOrdinaryPlayback but cannot override the actual moving
recording head. EndMovingSession invalidates ordinary presentation after
relinquishing that head, including a handoff in which the last row event
was previously ignored. F8's stop acknowledgement/adoption fence is
unchanged. No new queue or dropping policy for accepted Note On/Off,
recorded gestures or actual visits. Sequence highlighting uses exact
order; Script uses captured source identity and the active editor trace
session; historical callsite membership has no UI delivery obligation.

## Bounded diagnostics, schema 2

Same opt-in `HERESY_UI1_CSV`, fixed 32,768-entry append-only journal,
off-UI writer, 180 s limit. Default disabled; no per-invalidation journal
allocation, I/O or producer lock. UI1 stage/refresh/key/Stop scopes and
their payloads are retained. Schema-1 CSVs retain the old definitions.
Schema-2 starts with `# schema=2,frequency=...,capacity=...,` (the actual
header includes durationLimitSeconds). The position-stream event ID is now
the MainWindow stream ID, not a unique per-position message ID. Versions
are monotone *within each stream*. New meanings:

| kind | a | b | c | d | e | f / g / h / i / j |
| --- | --- | --- | --- | --- | --- | --- |
| PositionInvalidate | gate version | 1 if acquired from idle, 0 if already owned | reason (1 position/lifetime/trace; 2 snapshot; 3 editor/command lifecycle) | | | |
| PositionPost | gate version at post | 1 successor, 0 fresh acquisition | | | | |
| PositionBegin | scheduled version | gate version sampled before read | | | | |
| PositionRoute | Pattern ID (0 absent) | row (-1 absent) | Sequence ID | entry (-1 absent) | trace-session ID | gate sampled version / timeline ID / snapshot generation / source position version / source position timestamp |
| PositionEnd | service ticks | | | | | |
| PositionRelease | acknowledged gate version | | | | | |
| PositionClose | last gate version (retired) | | | | | |

Route is the compatible observation offered to the current editor; actual
Pattern mutation is indicated by ApplyChanged within the pass (ordinary
state may be suppressed by recording). No route if no current compatible
editor lifetime. Opening an editor can apply a synchronous coherent state
outside these dispatcher scopes. Post and begin are paired by stream and
scheduled version; end by consecutive begin/end on the UI thread. Divide
tick deltas by frequency. For observation age use Route.ticks - Route.j
when j is positive (timestamp of last changed position/lifetime/trace,
not time of every snapshot change or DAC). The number of skipped gate
versions between serviced observations measures superseded invalidations,
not necessarily distinct musical rows. Derive queued callbacks from actual
posts minus begins; in-flight from begins minus ends; ownership from
idle acquisitions and releases/close (successor posts transfer the same
obligation). Do not treat invalidations as queued work. In a concurrent
journal an acquisition/release log can be written after a higher-version
event; use logical version order for ownership, not raw CSV row order.
Posts during close can be no-op delegates, with no Begin. Report drops,
reserved/unflushed tails and incomplete service explicitly before making
claims. No new raw song/trace assets checked in.

## Qualification and native comparison

Automated regression inventory:
- `PlaybackPresentationReconcilerTests`: 10,000+ held invalidations,
  clear, equal coordinates/distinct lifetimes, pre-post and in-service
  invalidation, simultaneous publishers racing atomic acknowledgement,
  exception/close/rejected dispatch, actual Avalonia priority ordering.
- `PlaybackPositionTimelineTests`: lazy/real coherent snapshot, explicit
  cursor-start timeline identity and stop/restart with equal coordinates.
- `DataSequencePlaybackShortcutsTests`: current-editor adoption, held burst
  A/B/A, snapshot incompatibility/recovery without row event, other-document
  alias, window close, exact F7 and skipped-start reveal/ordinary advance,
  temporary null, unrelated equal coordinate, layout/resize and Follow.
- `ScriptSequencePlayHighlightTests`: current source/session provenance,
  held green activation burst and blue-only active tail, current null.
- `PatternMovingRecordingTests`: accepted gesture/visit independence during
  held presentation and handoff without fresh row notification; existing
  F5/F6/F7/F8 and stop-acknowledgement tests remain.

Run Debug build and Release suite through CI or owner SDK. The step
implementation host does not have a .NET SDK; no local compile or NUnit
pass is claimed.

Native UI2-T8: use the private original Q1 fixture (477,413 bytes,
SHA-256 fe63a0063a06377bb586711d98efba9a113c748822a3d9dbf7f92d16b124b4c4).
Keep the original and derivatives outside the checkout. From a fresh
worktree of the exact UI2 commit:
```sh
git rev-parse HEAD
git submodule update --init --recursive
sha256sum /path/to/Heresy_Q1_RowMutation.hm.json
python3 tools/ui1_fixture_variants.py /path/to/Heresy_Q1_RowMutation.hm.json /private/fresh-ui2-variants
dotnet build Heresy/Heresy.csproj -c Release
exe=$(dotnet msbuild Heresy/Heresy.csproj -p:Configuration=Release -getProperty:TargetPath)
exe=${exe%.dll}
HERESY_UI1_CSV="$HOME/ui2-dense-off.csv" "$exe"
```
Use new CSV paths. Fresh launch each dense A trial, warm the editor, set
Follow off/on respectively. F6, observe 5–10 seconds of playback, attempt
F8 once, allow a short recovery interval; if not responsive, terminate
externally. Do not repeat the prolonged broken-baseline trial. Keep a
terminal available. Capture the two CSVs (off/on); record whether F8 was
admitted and playback stopped/acknowledged, subjective audio continuity,
any warning or residual starvation. Let the background exporter flush
before closing and inspect `tail -5` for reserved/flushed/drop counts.

Launch the dense/no-effect control with a third fresh trace path and
verify ordinary Follow off/on, stop/restart, F7 from a visible and
out-of-view row, exact A/B/A order from the Sequence. Optionally inspect a
small Script trace; no need for full Windows/macOS native parity until
UI5. Repeat short ordinary usage with `env -u HERESY_UI1_CSV "$exe"`;
no diagnostics file required. Return exact head, CSVs privately, observed
control results and any caveats. Compare with UI1's 95 post attempts /
19 begins / 18 ends in 20.922 s (77 outstanding incl. running), last
posting age 15.714 s; schema-2 invalidation counts are not directly
equivalent to queued delegates. Per-pass cost can remain near one second.
No claims yet about calibrated input ingress, DAC, native render timing,
underrun or UI3/UI5 latency targets.

## UI2-T8/T9 native results (2026-12-29)

Owner confirmed Release desktop qualification on exact implementation
commit `4b076bc2cf446b3392354a232dfa572271dc01bf` (original private Q1
fixture and its dense/no-effect control, reference Linux machine).
T8a–T8e all passed, including diagnostics-disabled ordinary operation
and F7/Follow behavior. Owner reports F8 still takes about 1–2 s to
be recognized under heavy UI load, but the UI is now recoverable in a
reasonable time. All four schema-2 journals have contiguous indices,
zero drops, and final reserved = flushed; no private raw evidence
published. Final recorded counts are 243, 249, 4,220 and 3,510 entries.
A fully flushed *recorded* tail is not proof that the exporter recorded
every event until process exit (only T8c records PositionClose).

### Presentation containment

| Metric (whole recorded journal) | T8a A, Follow off | T8b A, Follow on | T8c no effects | T8d no effects A/B/A |
| --- | ---: | ---: | ---: | ---: |
| Invalidation attempts | 63 | 63 | 346 | 272 |
| Actual scheduled callbacks | 15 | 16 | 318 | 270 |
| Begins / ends | 15 / 15 | 16 / 16 | 318 / 318 | 270 / 270 |
| Idle acquisitions / successor posts | 5 / 10 | 4 / 12 | 318 / 0 | 269 / 1 |
| Ownership releases | 5 | 4 | 318 | 269 |
| High-water queued / running / combined | 1 / 1 / 1 | 1 / 1 / 1 | 1 / 1 / 1 | 1 / 1 / 1 |
| Final queued / running / owned | 0 / 0 / 0 | 0 / 0 / 0 | 0 / 0 / 0 | 0 / 0 / 0 |
| Valid routes | 10 | 11 | 303 | 264 |
| Valid pass service median (ms) | 904.317 | 989.082 | 4.377 | 8.720 |
| Valid pass service max (ms) | 1,208.246 | 1,305.159 | 18.895 | 24.391 |
| Valid scheduled-to-begin median / max (ms) | 76.283 / 188.064 | 83.499 / 116.576 | 0.027 / 7.919 | 0.025 / 0.060 |
| Valid source observation age median / max (ms) | 103.444 / 230.761 | 144.591 / 238.056 | 0.033 / 7.923 | 0.033 / 0.190 |

Counts are actual recorded posts/begins/ends; ownership was reconstructed
from version-ordered acquisitions/releases, with no negative counts,
overlap or stranded owner. The last observation versions match the final
invalidations (63, 63, 346, 272); each last route is null.

In dense A, the first valid route to F8 handler interval is 10.168 /
11.814 s. The valid row sequences are 0,3,6,11,17,21,24,29,34,38
and 0,4,8,13,18,22,27,32,35,41,45: superseded rows are omitted instead
of queued and subsequently replayed. The final scheduled delegate in each
trial had been pending 1,573.226 / 1,373.491 ms, **while the F8 handler
and Stop ran first**; it then observed current null (version 63, not
its scheduled version 54). Its null-source age was only 126.179 /
87.797 ms, and no obsolete valid row was presented after it. This is
different from stale historical-event posting age: UI1's 95 post
attempts / 19 begins / 18 ends in 20.922 s, 77 outstanding including
running and last enqueue age 15.714 s. Trial durations and schemas differ;
no rate-normalized throughput or equivalent-code speedup claim. Native
UI2 confirms bounded outstanding work even with per-pass service still
near one second. Valid source age is at Route, not after visual apply,
layout, render or at the DAC.

### Stop now reaches its authority; significant residual pre-Stop cost

| Timing (ms; same Stopwatch clock) | T8a | T8b |
| --- | ---: | ---: |
| Prior position pass ends to F8 handler entry | 64.731 | 85.179 |
| F8 handler entry to Stop transport entry | 1,381.426 | 1,199.802 |
| Refresh inside Stop before transport entry | 1,380.373 | 1,198.765 |
| Stop transport entry to successful return | 125.293 | 86.772 |
| F8 handler entry to transport return | 1,506.718 | 1,286.573 |
| Transport return to current null route | 1.783 | 1.745 |

The dense refresh inside Stop still visits/rebuilds 1,024 cells,
897 populated effect menus and 46,644 command choices. This accounts
for almost all of the observed *post-handler-entry, pre-transport*
delay. F8 was admitted between passes, ahead of the already scheduled
successor, not behind an accumulating historical position FIFO.
Transport return and clear convergence are observed; actual physical
keypress-to-handler latency and audio-device cessation are uncalibrated.
The owner-reported 1–2 s delay is qualitative and not an ingress
measurement. The residual synchronous Stop-path refresh is particularly
relevant to UI3: optimize it as part of common visual refresh, then
remeasure F8 and separately consider transport-return time if needed.
No change to panic/input/stop authority in UI2; no separate emergency
control mechanism justified by these results.

T8c: six distinct timeline lifetimes (two F6 and four F7) with
303 valid routes; contiguous row spans 0–101, 0–113, 0–18, 0–43,
32–36, 50–68, each followed by current null on stop. All six F8
handlers reached Stop and returned; handler-to-transport-return
5.146–13.526 ms (transport-only 0.732–6.188 ms). T8d: exact
Sequence 6 occurrence 0/1/2 of A/B/A, 128/8/128 contiguous
rows (0–127, 0–7, 0–127); natural-completion null then explicit F8
after cessation, not a loaded-active stop timing comparison.
No-effect median/p95 valid service is 4.377/8.781 ms for A and
8.720/15.538 ms for expanded A/B/A. This is consistent with the UI1
effect-dependent reconstruction bottleneck; the control changes musical
schedule as well as visual workload and is not an identical-timing
audio comparator.

T8e ordinary diagnostics-disabled check passed by owner report.
No separately paired observer-overhead measurement. No physical
Windows/macOS UI parity, calibrated ingress, native deferred-render,
audio-device cessation or underrun proof; retain these qualifications
for UI5. No new demonstrated high-rate dispatcher accumulation in
these journals, which instrument only this presentation stream and
related scopes, not every dispatcher producer. UI3 remains the
appropriate next step; no localized refresh optimization in UI2.

### Automated qualification

Exact implementation head `4b076bc2cf446b3392354a232dfa572271dc01bf`
[CI #2548](https://github.com/logiclrd/Heresy/actions/runs/52586264500)
completed **success** across all six jobs, including Debug solution
compilation, Release test suite, IL comparison, native-runtime/bundle
checks, Linux ARM64 and four Windows/macOS MIDI native smoke jobs.
Local Python fixture-generator 3/3 and C5 analyzer 5/5 passed; no local
.NET SDK. The documentation-only follow-up records the measured result;
its own exact-head CI is tracked separately.

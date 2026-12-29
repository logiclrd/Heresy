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

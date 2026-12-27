# Continuous Pattern audition (#89)

M5c update: ordinary realtime F5/F6/F7 and moving recording share the
revision-aware automatic root. Historical frozen-ordinary-playback
restrictions in the implementation log below do not apply to compatible
prospective Data Pattern row publication in M5c. Offline/export and
recursive birth pins remain frozen. While the automatic root schedules
rows, 4/8 are no-ops including cursor movement; they resume their usual
manual behavior when parked/stopped. See [recording-head.md](recording-head.md).


## Current contract (after #89 and #94)

The chronological design log below retains superseded proposals for
historical context. The implemented contract is: 8 delivers the whole
row; 4 delivers the selected cell including effects; note entry delivers
the edited cell; chord entry delivers the entered channels atomically.
All share one manual musical context within a direct Data Pattern or
Data Sequence, across arbitrary occurrence navigation and width changes.
Manual input captures authored data and the exact logical song revision
at gesture time. Compatible Data Pattern edits and local history replay
do not reset this context. New recursive invocations see the captured
revision; existing invocations keep their original complete logical view,
including future descendants and Sequence orders. Private mixdown and
Instrument-selected recursive sources retain the view through seek/replay.
Expression preparation precedes PCM delivery. See
[revision publication](recursive-pattern-generation-publication.md)
for the implementation scope, lifetime and qualification record.
Row effects expire naturally or at early delivery; parked roots do not
stop sounding voices or recursive producers. F8, incompatible owner or
preparation changes, and faults retire the session. Held virtual preview
and ordinary automatic playback retain their separate paths.

## Goal and reference

Pressing 8 at the correct row cadence must produce the same musical
output as F6 on the equivalent Data Pattern. Preserve audio state
between manual steps, including NNA, active and displaced voices,
envelope/filter state, channel and effect memory, nested producers,
tempo/speed and delayed operations. 4 should keep appropriate note and
channel context, while retaining its existing note-only (no cell effects)
meaning unless the owner changes that contract. Ordinary note entry and
held preview are separate paths; do not remove their explicit monophonic
Off/Cut policy as part of #89.

The merged starting point is 299858555524 (PR #91). The compilation
caches, warmup/progress, serialized controller and persistent SDL device
from #84/#88 remain in place. Issue #89 is not solved by reusing a
physical audio device: it needs to retain the *musical source*.

## S1 — characterize the current path and establish a PCM oracle

PatternEditorControl.AuditionCurrentAsync selects CompileNote or
CompileRow, then awaits the ad-hoc callback and advances the display
cursor down one row in finally. PatternAuditionCompiler creates a
one-row Data Pattern slice, primes sequencing state with earlier rows
processed into a discard receiver, then returns a standalone NoteSchedule.
This preserves some source/effect memory but not actual rendered voice
state, recursive child producers, renderer-derived note volume or tails.
MainWindow passes that schedule to SongPlaybackTransport.PlayAdHocAsync.
The controller replaces the musical source for every request, even when
the device is retained.

The existing F6 engine uses PatternPlaybackRequest, the frozen
PreparedIncrementalPlaybackFactory plan, IncrementalRecursiveTimeline /
IncrementalPatternTimeline, PreparedIncrementalAudioSource, and one
PlaybackSession. DataPatternDefinition emits deferred raw commands:
source lookup, timing, effects and flattened children are resolved at
their actual shared-clock deadlines. The incremental timeline owns
row-entry, tracker timing arbitration, row completion and flow decisions.
PreparedIncrementalAudioSource owns PCM frame boundaries and bounded
lookahead (one pending/deferred step); it must not render beyond a
blocked manual-row boundary with a stale prefetched event.

The new S1 test characterizes a four-row Data Pattern with a long Sample
on channel 0, a blank row, another start on channel 1, then a blank row.
At 125 tempo / speed 6 (120 ms per row), rendering ordinary F6 in a
single buffer and in exact row-sized buffers must yield identical PCM.
The isolated historical row-1 ad-hoc path instead renders silence. This
is a baseline/oracle, not yet a test of a new step API. No production
behavior changes in S1.

## Proposed design for review

Use a persistent manually controlled recursive playback plan, not a
sequence of separately compiled NoteSchedules. Preserve existing
sequencing/renderer behavior; add a root row-entry permit to the
ordinary timeline so only the requested root row proceeds, with
ordinary effects, delayed operations, flow and nested invocations.
Gate *before* root row timing arbitration/BeginRow, not after RowBegan:
the latter is too late to stop timing/effect state from advancing.
An explicit blocked state is not timeline completion; it must not
trigger EndInput, scope retirement, a new F6 repeat root, natural
device detach, or artificial release/cut. The root gate must not
block already-running child patterns, independent nested mixdowns,
delayed events or envelope/filter tails.

The root musical clock and physical render clock must be reconciled
when waiting beyond a row boundary. Do not merely freeze the whole PCM
source (which would freeze tails and children), nor let the timeline
look ahead past an unpermitted row. Investigate a bounded advance to
the actual frame deadline and rebasing a parked root cursor into the
shared clock on resume. Same-deadline tempo arbitration with children
and the one-step lookahead need explicit tests. Do not create a parallel
tracker effect engine or duplicate the F6 timing implementation.

Manual timing policies are proposals, not settled requirements:
- At exact cadence, issue the next row at its normal musical deadline;
  match the F6 PCM oracle, including cumulative frame rounding.
- For an early press, choose explicitly between granting the next row
  at its earliest normal boundary (queueing early permits) or shortening
  the preceding row. The former retains scheduled tick operations; the
  latter gives direct control over cadence but needs interruption rules.
- For a late press, keep sounding voices and ongoing nested sources
  progressing in real time while no additional root row begins. Resume
  the root at a well-defined shared-clock boundary, not in the past.
- Nonconsecutive navigation, revisiting a row, flow-control versus
  editor Down navigation, different Pattern/Sequence occurrences,
  and edits during an audition need an explicit policy. The conservative
  first implementation can restart from the selected row on a new
  context, with the same priming semantics as F6 start-row; do not
  silently treat a jump as consecutive continuation.
- 4 is a selected-channel note-only operation; empty cells do not cut
  other channels. Decide how to transition between 4 and 8 without
  losing state or incorrectly applying masked row effects.
- F8, document replacement and incompatible playback requests cancel
  step permits and retire the session using existing transport lifecycle.
  Preserve ordinary live preview/entry behavior and the #84 cold input
  epoch. Reuse compilation holders and report preparation using #88.

## Slices and qualification

S1: audit, design, passing baseline PCM characterization. No new UI.
S2: implement root row gate / explicit parked state and clock contract in
the existing incremental timeline and renderer; test exact deadlines,
blocked row, child continuation and flow/arbitration. Do not wire keyboard
until there is a tested production-compatible source.
S3: persistent manual-step request and control transport, bounded ordered
permits and reset/cancellation policy; compare deterministic PCM with F6
under exact cadence, non-default speed/tempo, delayed notes, volume/pitch
slides and effect memory, NNA/release, flatten/mixdown, and varied render
block boundaries. Verify early and late semantics agreed with owner.
S4: route 8 through continuous step path; retain existing editor cursor,
focus and error behavior. Distinguish display rows from Pattern IDs and
local rows in flattened Sequence editor contexts. Qualify on desktop.
S5: extend 4 and transitions with an explicitly agreed note-only policy.
S6: hardening, desktop and CI qualification, update docs/TODO, merge only
with owner approval.

No local build or physical audio test in S1. Existing tests and the new
oracle must pass CI before proceeding; the exact cadence comparison
must ultimately exercise the new manual-step API, not just separate
Render calls as the S1 baseline does.


## Owner clarification: row delivery, not automatic-row gating

The owner resolved the early-press policy: accept each 4/8 row at the
earliest practicable render-buffer boundary after the input arrives.
Do not queue it until the normal speed/tempo-derived next-row deadline.
If a row arrives early, terminate the previous row as if its boundary
occurred at that instant. Row-scoped pending operations (retrigger,
delayed notes, cut, and related tick work) are cancelled/retired using
the normal row transition semantics. Already rendered PCM cannot be
retroactively changed; do not globally modify tempo/speed or time-stretch
a sounding voice to force the delivered boundary.

Architectural objective: one song-state processor with two row sources.
Ordinary playback pulls rows according to speed/tempo, sequence/order
flow, repetition and pattern jumps. Manual playback receives authored
rows from explicit input, with no autonomous next-root-row selection.
Both use the same command interpretation, sequencing memory, renderer
session, timing/effect handling, recursive children and cleanup logic.
The ordinary transport keeps driving PCM between manual deliveries.
Manual root row scheduling must not freeze existing voices or child
producers. A new row ends previous row-scoped activity, not the entire
logical channel or song. A row delivery is not an implicit NoteOff/Cut.
Use producer-owned command processing at the next available render
boundary; no UI-thread mutation, locking or allocation in SDL callbacks.
The scheduling distinction applies to 4 as well as 8; the exact
selected-channel projection and navigation/edit continuity policy remain
to be finalized. In particular the new row's identity comes from the
editor's actual supplied row, not an automatic advance through a Pattern.

S2a: extract explicit Data Pattern row acquisition, with the original
full-range enumeration and single-row enumeration sharing the existing
translation loop. EnumerateRawRow reads only the requested row and ends
with an authored-coordinate Advance marker, including empty rows. It
does not consume any earlier source selection or future cells. No
additional per-row iterator allocation on ordinary enumeration, and
the existing 100-row cooperation markers remain unchanged. Tests verify
isolated row acquisition, command ordering, selected source memory, and
equivalent full versus delivered-row translation in both immediate and
deferred source-resolution modes. This is a foundation, not the manual
state processor itself.

S2b must separate row lifecycle/cleanup from natural row scheduling,
including how an externally delivered row replaces the active row's
pending work and how the shared clock advances independently of a root
row source. In particular the existing timeline's row-specific
wall-deadline filter currently assumes the nominal RowEndTick;
renderer lookahead must not commit future row state before delivery.
The late-delivery policy is now settled: row-scoped activity expires
at its normal row end (including ordinary speed/tempo and row-delay
semantics), or at an earlier manual delivery, whichever comes first.
Manual delivery never extends row-scoped activity beyond that endpoint.
Finite delayed/cut operations must never execute twice.
Children retain their ordinary schedules. Preserve actual F6 reference
behavior and same-deadline ordering. Do not implement a separate
effect interpreter or pretend the acquisition refactor implements
manual delivery already.

S1 exact-head CI #46565295870 passed. S2a changes only row acquisition,
not transport or keyboard behavior. No desktop acceptance needed yet.

## Owner clarification: natural effect expiry during manual audition

Separate row delivery from row lifetime. Speed and tempo remain live
song-state inputs in both automatic and manual modes, including timing
changes, fine delay and pattern delay according to the ordinary engine.
They determine the nominal row end even though manual mode does not
use that end to schedule the next root row. The actual end of the
row-scoped work is the earlier of natural row expiry and the next
manual 4/8 delivery. Early delivery truncates pending row-scoped work;
late delivery does not extend retriggers, slides or other row-scoped
operations indefinitely. Execute normal row-end cleanup exactly once
at the applicable boundary, and park only the root row acquisition
when the natural endpoint arrives without another delivered row.

While waiting, preserve channel/effect memory, active/displaced voices,
release tails, ongoing non-row-scoped effects and independent nested
producers; continue rendering and tracking the shared musical clock.
A later delivery begins a fresh row at the actual producer boundary,
with the current song-state timing inputs. Do not confuse expiry of
row-scoped effects with termination of the playback source, scope,
notes or transport, or apply row-end cleanup a second time on delivery.
Automatic playback retains its ordinary next-row scheduling, including
flow/repetition. This supersedes the earlier open question about
retriggers extending across a late manual delivery.

S2b qualification must compare early, exactly on-time, and late
manual delivery: early retriggers/delayed cuts are truncated at the
actual boundary; natural expiry stops row-scoped effects even if no
further input arrives; waiting preserves sounding voices and nested
sources; a subsequent row uses the current speed/tempo and starts
without duplicate cleanup. Include speed/tempo changes and row delays,
with unchanged automatic F6 PCM reference behavior.

S2a exact-head CI #46566601723 passed. This clarification is design-only.


## S2b1 — bounded shared clock and natural manual-row expiry

The owner's latest clarification is authoritative: manual row cadence does
not govern natural row-effect duration. Retain live tempo/speed and
ordinary fine/pattern delay semantics; terminate row-scoped work at the
earlier of the next manual delivery or natural expiry. Cleanup exactly
once; wait without terminating voices, memory or independent children.

The first lifecycle sub-slice introduces an inclusive bounded timeline
step (TryStepThrough). It returns at most one existing due operation;
false means all work through the deadline has been serviced, NOT that the
timeline has ended. It advances the shared tick/wall clock to the limit
without interpreting future commands, including when nothing is active.
Existing unbounded automatic TryStep uses the same scheduler unchanged.
Bounded stepping is not yet used by the PCM renderer; its lookahead must
be updated before exposing manual delivery to the transport. Test normal
cadence PCM against F6 once that integration exists.

A persistent Data Pattern manual cursor begins parked, receives one
authored row at the current shared tick, processes it through the same
BeginRow, timing/effect resolution, delayed operations and natural
cleanup path, then parks instead of autonomously acquiring the next row.
Its identity and context survive even the last authored row. Manual
acquisition, not SBx/Bxx/Cxx flow, chooses the next authored row; normal
automatic flow is unchanged. Other cursors continue while it waits.
A parked cursor is not complete; bounded callers must not treat an
empty step result as arrangement completion. Cancel is still explicit.

S2b1 deliberately accepts delivery only when parked, including at natural
expiry. Early delivery is NOT yet implemented: the next sub-slice must
truncate outstanding row work, retire cleanup at the actual boundary,
and reconcile Txx ramp ownership and equal-deadline ordering before
renderer/transport integration. No 4/8 behavior change or local build.
Tests cover no future command commitment, live clock advancement,
natural retrigger expiry at changed speed/tempo, arbitrary next row
within one Data Pattern, remembered source, and independent child cursor
continuation. S2a CI #46566601723 passed.

## S2b2 — early manual row transition

S2b1 exact-head CI #46567656639 passed. DeliverManualRow now also accepts
a row while the previous one is active, after the producer has drained
operations through the current boundary. It shortens that cursor's
row endpoint, discards pending tick work and tracker-row-bounded wall
deadlines, and runs the existing cleanup emission and FinishRowWork
before starting the supplied row at the same shared tick. Does not
cut existing notes, re-prime memory, or cancel independent cursors.
Natural expiry followed by late delivery does not repeat cleanup.
Ordinary fixed wall-time events retain their existing separate lifetime.

Early Txx interruption originally preserved instantaneous reached tempo.
Owner refinement (S2b2a) supersedes that policy: commit the outgoing
row's intended tempo endpoint before interpreting the incoming row.
Emit SetTempo at the transition to replace the old renderer trajectory.
When only outgoing contributors remain, use the actual projected final
endpoint including clamps and all SEy spans. When independent contributors
also remain, add only the outgoing slides' remaining analytic contribution
to the reached shared tempo, clamp to [32,255], then reproject surviving
contributors through the existing cross-tempo machinery. This is an
explicit policy for the otherwise nonunique target of overlapping slides:
do not complete a child's future tempo work early. Mixed opposing slides
near clamps need further integration qualification. Existing automatic-only
arithmetic is unchanged. No other pending tick operations are accelerated;
they still cancel normally. This exception applies to early row delivery,
not F8 or transport cancellation.
Manual transport cancellation, mixed-source same-deadline arbitration,
bounded recursive/PCM integration and exact frame-clock rounding remain
qualification work. The inclusive TryStepThrough contract means operations
already processed at the delivery boundary are not retroactively undone;
producer integration must define priority for still-unprocessed coincident
operations before wiring the keyboard. A row must be started/drained
before another delivery replaces it.

Added core tests for early Qxx/SCx/SDx cancellation, cleanup before
incoming note, reached-tempo freeze, and on-time/late single cleanup.
No keyboard changes, local build or desktop verification.

S2b2 exact-head CI #46571188075 passed. S2b2a tests cover upward,
downward and clamped tempo destinations, full delayed-row destination
and T00 recall in the next row, and continued concurrent child slope.
No keyboard/renderer wiring or local build yet.


## S2c1 — recursive and PCM integration

The manual root is now an ordinary recursive invocation frame with a
manual Data Pattern cursor rather than an automatic enumerator.
AddManualRoot and DeliverManualRow preserve the same ownership maps,
scope handling, source transformation and recursive child behavior.
Bounded recursive stepping uses the common event-processing path;
no due work through a deadline is distinct from completion.

The manual PCM plan is opt-in (manualPattern on the existing prepared
factory), so normal F6, export and private child rendering retain the
existing lookahead path. The manual source discovers the next scheduler
deadline without executing it, renders to its ceiling frame, then
processes only work due at the current frame. No per-sample polling.
Rendering leaves the musical clock at the last processed deadline to
avoid cumulative rounding at arbitrary buffer boundaries. Explicit
delivery advances the shared clock to the actual producer frame,
processes previous work due through that inclusive boundary, delivers
the new authored row, and applies its due operations before rendering
another sample. Owner thread only. This first boundary policy deliberately
does not undo coincident operations already due; exact-deadline arbitration
with independent children and fractional-frame cadence need further tests.

Tests compare actual manual-source PCM against ordinary Pattern playback
at integral row-frame cadence (1000 and 44100 Hz, changed speed/tempo,
retrigger, empty row, delayed note, irregular render chunks), and verify
that early delivery cancels a scheduled cut while a late wait retains
the sounding sample and never ends input. S2c1 is not transport/keyboard
integration. Additional flattened/mixdown, fractional frame and cancellation
qualification is next. Also added a focused nested Pattern/Sequence,
flattened/mixdown test in which the first child note starts after the
manual root naturally expires, and survives a later blank row delivery.
S2b2a exact-head CI #46571926310 passed. No local build.


## S2c2 — natural boundary delivery at fractional frames

S2c1 CI #46572546185: all seven new PCM tests passed, five existing
reflection-driven cancellation tests failed with parameter count mismatch.
Restore the original private FindNextEvent(long) entry point as a
forwarder, keeping the existing test contract and automatic behavior.

A manual delivery at the ceiling frame of the outgoing row's natural
endpoint should use the exact natural musical timestamp, rather than
rounding every new row's origin up to the PCM frame. Offer the explicit
row to its cursor for the current frame's (previous frame start,
current frame start] wall interval before draining due operations.
Accept the offer only during actual natural row-end processing, after
cleanup, using the existing tick and wall clock. No prediction through
pending tempo changes, no future row prefetch. The newly delivered row
participates in ordinary same-tick sequencing order, including other
cursors. If no natural end falls within the interval, withdraw the
offer and use the previous actual-frame delivery path. This retains
the inclusive policy for early input and the independently progressing
clock for late input. The offer is producer-owned and synchronous.

Regression tests capture real automatic root row timestamps, deliver
manual rows at the corresponding ceiling frames, and compare both
musical row timestamps and PCM, at 11025 and 44100 Hz, including a
flattened child with simultaneous tracker tempo effects. The input
schedule is derived from the reference rather than rounding an
individual row duration repeatedly. No transport/keyboard change or
local build. Further cancellation and more complex effects remain
qualification work.


## S2c3 — core parity and cancellation qualification

S2c2 exact-head CI #46573442227 passed, including the restored
reflection cancellation tests and all four fractional-frame tests.
This slice adds tests only; no production change. Compare manual
delivery against automatic timestamps and full PCM for Script Instrument
NNA Continue/Off/Fade/Cut, a Script Envelope release, past-note Cut,
remembered source selection, recalled volume slide, vibrato, tone
portamento and pitch slide, combined fine/pattern delay. Use a
nonconstant sample for pitch-effect comparison. Verify explicit manual
root cancellation before and after natural row expiry, for flattened
and mixed-down child sources with pending future notes; reject further
delivery and check audible retirement and scoped memory. Verify that
external cancellation is observed while parked, even without new
delivery. The final acceptance target remains transport/keyboard
behavior; CI pending and no local/desktop run. The rare mixed opposing
Txx clamp edge case remains an acknowledged limitation of early
contributor completion, rather than claiming exhaustive parity.


## S3a — realtime manual request and ordered producer delivery

S2c3 exact-head CI #46575873619 passed. ManualPatternPlaybackRequest
captures the detached Data Pattern and initial row (optional monotonic
input timing). The existing realtime factory creates the manual prepared
plan, queues the initial row before attaching the source, and suppresses
automatic playback-position following. Manual input is open-ended, not
eligible for natural source detachment. Use the existing preparation
progress, diagnostics, PCM worker and device lifecycle.

IManualPatternAudioOutputSource.EnqueueManualRow adds an immutable
row action to the existing producer FIFO. No sequencing mutation on
the UI/control thread or native callback. Validate row range against
the prepared snapshot. Untimed input is immediate; optional timing
uses the existing cold-input cohort clock and cancellation checks,
including a pending action across render blocks. Distinct queued
timestamped inputs retain their spacing instead of collapsing.
No new queue policy beyond the existing live FIFO; transport-level
input ownership and epoch invalidation are next. The source's manual
capability is validated by the request and row-count guard.

BackgroundPlaybackController.SendManualRowAsync targets the exact
installed ManualPatternPlaybackRequest reference, not Pattern ID or
value equality. The serialized control worker ignores stale/replaced
or cancelled commands, then forwards to the producer FIFO. A row
does not construct a new source or replace/reopen the device. The
first row belongs to the initial request to avoid an attached silent
source racing its first command.

Tests cover initial row, frozen authoring isolation, early/late
delivery, noncompletion, range validation, cold timestamp replay,
cancelled input, and exact-request controller routing across stop
and replacement with a persistent backend. S3b will establish
SongPlaybackTransport ownership, compatibility/revision and navigation
policy, epoch invalidation and lazy transport forwarding. No 4/8
keyboard wiring, local build, or desktop testing yet.


## S3b — SongPlaybackTransport ownership and lazy forwarding

Introduce optional IManualPatternPlaybackTransport.AuditionPatternRowAsync
rather than imposing a new required method on every ISongPlaybackTransport
implementation. The lazy facade forwards the full request including
optional sequence ID and entry index, without silently falling back to
automatic playback. The desktop integration in S4 can opt in.

Conservative first compatibility rule (implementation decision pending
owner desktop feedback): consecutive local authored rows, same authoring
document identity, Pattern ID, sequence occurrence (or direct Pattern),
unchanged full AudioRevision, healthy active device, same input epoch.
Layout-only changes do not invalidate. A jump/revisit, Pattern or
occurrence change, audio edit, different document, fault, or transition
to another playback mode starts a new context. No earlier rows are
primed or played on a fresh context: first delivered row uses fresh
song-state defaults. Crossing Pattern/Sequence occurrence boundaries
does not yet retain state; that policy can be extended separately if
needed. A queued delivery whose captured audio revision is superseded
before processing is dropped rather than interpreted against the wrong
revision. Snapshot capture for a new manual context follows the existing
live audition command-gate convention, not a new authoring lock.

Reuse the live-input cancellation epoch captured before awaiting the
command gate, and create a linked per-manual-session token. Reset
cancels only the previous session token, so queued compatible cold
inputs can continue. Stop and explicit Play invalidate the parent
epoch immediately, including the initial row queued in a cold request.
After preparation, skip publication of a cancelled owner. Transition
to ordinary live audition cancels the manual owner before replacement.
Monitor diagnostics/health and the frozen snapshot without automatic
editor playback-follow; no new backend or source when continuing.
Tests cover layout/revision changes, jumps, repeated occurrences,
document and mode transitions, stop during cold preparation, ordered
cold deliveries and timestamps, and lazy forwarding. No keyboard wiring
or local/desktop run. S3a CI was still in progress at start of slice;
verify both exact-head runs before S4.


## S4 — desktop 8-key integration

MainWindow opts into the manual transport when supported, cancels
speculative compilation warmup as for other playback commands, and
forwards actual local Pattern row, sequence identity/entry index and
the timestamp captured at physical keydown. The existing optional
ad-hoc callback remains available for 4 and older hosts. Manual 8
does not invoke PatternAuditionCompiler or perform playback-follow.
The existing Note-field/physical-key/modifier rules still apply.

Advance the editor cursor one display row synchronously before awaiting
manual audio, independent of note-entry Skip; mark KeyDown handled and
suppress its trailing TextInput before navigation. Cold input bursts
must capture distinct rows while the first preparation is pending.
Late acknowledgements never move the cursor or restore focus. On a
playback error the cursor remains advanced once and the existing
audition error message is shown. The 4 path is unchanged musically.

Headless tests cover pending input, timestamps, old-row trailing text,
one-row advance with Skip 3, failure, 4 fallback, and MainWindow
forwarding across a repeated sequence occurrence. Owner S4 feedback
supersedes S3b's initial restriction on jumps/revisits: arbitrary rows
within the same occurrence retain state. Revision and occurrence
changes still reset; no previous-row priming or cross-pattern continuity.

Desktop acceptance (S4):
A. Start a long Sample on row 0, leave rows 1 and 2 empty, start a
different note/channel on row 3. F8, focus row 0 Note, press 8 four
times with pauses. The original Sample must continue through blank
rows and independent channels; cursor moves one row per key.
B. Compare F6 and 8 at approximate normal cadence on a Script
Instrument with NNA Continue/Fade (long sources, repeated note
starts). The displaced voices should behave alike. F8 between runs.
C. Use Qxx retrigger, delayed cut/entry and a Txx slide. Wait longer
than the natural row: transient work expires; next row does not start.
Repeat with a faster 8 before the delayed operation: pending work is
cancelled, tempo reaches target; existing unrelated notes continue.
D. Nested Pattern/Sequence with a delayed later note; audition the
parent row only. Child continues after the parent row expires, in
flattened and mixed-down modes.
E. Cold script-heavy document: rapidly press 8 across distinct rows
before compilation completes. Cursor advances immediately, queued
notes sound in order; F8 during another cold burst prevents old
rows sounding afterwards. Warmup/progress still work.
F. Navigate backward or forward and revisit rows: retain playback as
if the delivered rows had been authored adjacently, with no skipped
row processing. Repeated 8 on the final row behaves as repeated copies
of that row. Edit an audio field, switch occurrence, or change playback
mode: fresh context. Ordinary 4, note entry, F6/F7 and held preview
remain usable. Last row stays selected. F8 stops.
No local build/desktop testing by assistant; verify CI and owner
acceptance before proceeding to S5.

## S4a — arbitrary row delivery continuity (owner refinement)

Owner verified S4-A and S4-B. Owner explicitly rejected the earlier
consecutive-row restriction: audition selected rows in any order, even
repeatedly, as if authored adjacently in the pattern. Navigation is
input selection, not seek/reconstruction or session replacement.
Remove LastRow and its compatibility check; the core cursor already
supports arbitrary authored-row delivery. No implicit skipped rows,
no re-priming, no voice reset. Retain document, Pattern occurrence,
audio revision, health and epoch checks. Cross-occurrence continuity
is unchanged and remains a separate policy decision.

Tests verify exact request/epoch reuse for forward/backward jumps,
repeated rows and repeated final row. PCM test compares deliveries
0,4,4,1,2 with an equivalent authored consecutive pattern: remembered
source, NNA Continue, blank row, past-note Cut and skipped Cut trap.
S4 exact-head CI #46577603277 passed, including S3b tests (the separate
S3b run was cancelled). Desktop refinement: repeat S4-F navigation
and listen for preserved notes, effect memory and NNA on repeated rows.

## S4a follow-up — Qxy direct Sample playhead

Owner reported Q22 on a bell Sample did not audibly retrigger in
either F6 or 8. Default A06/T125 should produce attacks at 0, 40,
80 ms and volume 64, 62, 60 for an initial full-volume note.
Source inspection showed the shared timeline schedules Qxy and
PlaybackVoice.Retrigger clears offsets and restarts the playback
origin, but SampleSound ignored the new origin in its integrated
pitch coordinate. The same problem affected natural-end projection
and relative seeking. This defect predates manual row delivery.

Capture the integrated pitch position once in SampleSoundState at
RestartPlaybackAt; use it as the default pitch anchor for Render,
GetEndFrameExclusive and SeekCore. Explicit seek anchors still
override it; legacy offsets remain relative to the playback origin.
Do not reset the note's pitch trajectory, envelopes, NNA or voice
identity. No per-sample work or allocation added by this change.

Extend PlaybackSampleOffsetTests to assert terminal PCM, extended
natural end and relative seek after Qxy, not only state fields.
Add independent attack/tail PCM and volume assertions for actual
automatic and manual requests at 1000/44100 Hz, with different
render partitions and a late wait past natural row expiry. Parity
alone cannot catch a shared renderer defect. No local build or
physical test; exact-head CI and owner retest required before S5.

## S4b — Qxy volume ownership and owner reference cases

Previous Sample-origin fix 787e7cecde21 passed exact-head CI
#46767334686, but owner still did not hear the attack restart on
the actual bell sample. Further investigation needs the actual
module/PCM or an equivalent reproduction; do not claim desktop
attack acceptance. Owner identified independent volume leakage
when repeatedly auditioning a note-start row.

Qxy transforms the current voice's base note volume, not the
remembered initialization volume or overall channel volume. A new
start without explicit volume restores the remembered value (64
by default; an explicit 32 continues to initialize later notes at
32). Q-only rows act on the current voice, including across blank
rows and arbitrary manual delivery order. Whole-byte Q00 memory
and the existing countdown rules are unchanged.

Owner independent attack tick:volume references (A06/T125):
1. start Q22: 0:64 2:62 4:60.
2. start; Q22: 0:64 6:62 8:60 10:58.
3. start Q22; blank; Q00: 0:64 2:62 4:60 12:58 14:56 16:54.
4. start; uninitialized Q00: 0:64 6:64 7:64 8:64 9:64 10:64 11:64.
5. start; blank; Q23; blank; Q91: 0:64 12:62 15:60 24:61
   25:62 26:63 27:64 28:64 29:64.
6. start volume 32; blank; Q22; blank; Q93: 0:32 12:30 14:28
   16:26 24:27 27:28.
7. start Q71; start: 0:64 1:32 2:16 3:8 4:4 5:2 6:64.
8. start volume 32 QB2; start: 0:32 2:36 4:40 6:32.

Voice retains a separate initialization baseline only after Qxy.
Explicit absolute note volume reunifies the bases; independent
persistent volume deltas and committed slides advance both
independently, retaining the existing recall contract for other
volume effects. This latter mixed-effect policy is an implementation
decision, not a Schism equivalence claim. Row-end slide cleanup
captures memory without resetting the local voice. Both physical
start and flattened-source remembered-volume reads use the new
accessor. Existing Qxy cancellation of a current tracker volume
slide remains. No per-sample allocation. Updated old test which
required transformed channel memory; assert both local and recalled
volume and next start instead. Production request PCM tests cover
all eight cases plus repeat same start row, at 1k/44.1k Hz;
manual authored rows reverse order with skipped Cut traps, and
every tick is independently checked for attack/absence and tail.
No local build or desktop test; CI and owner qualification pending.

### S4b follow-up — confirmed Sample attack and continuous Q phase

Owner identified approximately 66 ms of leading silence in the original
bell Sample. Q22 at A06/T125 restarts at 40 ms and 80 ms, so its first two
attempts never reach the attack. After trimming the leading silence in
Audacity, owner confirmed actual retriggering is happening as expected.
This resolves the outstanding audible-attack reproduction, not the separate
desktop qualification of the new initialization-volume correction.
Exact-head CI for edcb62650de0 (#46770997184) passed.

Owner additionally specified continuous phase across adjacent Qxy rows
where the interval does not divide the row duration. Existing countdown
logic already provides this. Case 10: A06, a new note with Q05 followed by
four Q05-only rows, attacks at 0:64 5:64 10:64 15:64 20:64 25:64.
Added to the production PCM oracle at both rates and both delivery modes
(including reverse authored order and skipped Cut rows). No production
countdown change needed. Added independent Sample Editor TODO for
selection deletion, crop-to-selection and possible Select Silence.

### S4b follow-up — variable Qxy interval carries phase, not countdown

Owner Case 11: A0A; start Q04; Q05; Q06; Q07; Q08.
Expected attacks (all volume 64): 10, 14, 18, 23, 28, 34, 40, 47, 55.
Next-row phases after Q04/Q05/Q06/Q07/Q08 are 2/2/0/3/5.
Previous remaining-countdown model kept the old interval until the next
attack, which fails this case. Both eager and incremental sequencers
now share the same phase transition in SequencingChannelState:
zero means due now, or trigger if phase >= current interval. Advance
once per eligible tick and wrap at the current interval. A genuine start
with Q initializes phase for the subsequent tick. Zero carries due-now
across adjacent boundaries, even if the next interval is longer.
The initial blank-row freeze assumption was superseded by Case 12 below. A shortened interval that
is already reached triggers at its first eligible tick; this is the
natural extension of the phase model, not an additional owner example.
No changes to Q00 memory, renderer or manual delivery architecture.
Case 11 added to eager timestamp and production PCM regressions at both
rates/delivery modes, including reversed manual rows and skipped Cut traps.
CI and desktop qualification pending; no local build.

### S4b follow-up — inactive rows reset Qxy phase

Owner Case 12: A06; start Q05; blank; Q05; Q05; Q05; blank;
Q05; Q05; Q05. Attacks 0, 5, 12, 17, 22, 27, 36, 41, 46, 51
(all volume 64). Only consecutive eligible Q rows carry phase;
a completed row without active Q resets phase to zero, but retains
whole-byte Q00 parameter memory and the sounding voice's base volume.
A fresh Q group without a new note attacks immediately. Derived
Case 13 replaces every subsequent Q05 with Q00 and expects the same
attacks. Eager two-channel regression additionally proves a Q-active
neighbor does not prevent another channel from resetting phase.

Actual row retirement in both sequencers resets inactive logical
channels using existing sparse state, with no new per-tick allocation.
Incremental single-event eager resolution explicitly bypasses actual
row retirement; otherwise unrelated events would spuriously break
the group. Manual parked time is not an authored/delivered blank row.
Only processed rows count; skipped authored Cut/blank rows are ignored.
For suppressed/delayed Q that never executes any eligible phase tick
or note-start initialization, the row is considered inactive; this
is an implementation choice pending any further owner specification.
No renderer changes. Case 11 exact-head CI #46772413150 passed.
Case 12/13 CI and desktop acceptance pending.

## S4 acceptance and S5a — selected-channel row acquisition

Owner reports all S4 desktop tests passed as specified, slowing tempo
for audible tick discrimination where necessary. Exact-head CI
#46775432366 passed on 86f5eb163483. S4 (including S4a/b) is accepted.

Proposed S5 note-only projection preserves the old CompileNote contract:
selected channel only; Note (including Off/Cut), Source and explicit
Volume, without any cell effects. Suppress effects before translation
so a note with Gxx/SDx becomes an immediate start, and Axx/Txx or
commands on another channel do not execute. A selected cell without
a Note is a blank delivered row, even if it contains Source, Volume
or effects; it advances the cursor and ends the outgoing row's scoped
work without cutting voices. This latter boundary behavior is the
continuous delivery interpretation of the old no-note no-audio result.
Use the live remembered Source/volume, not a scan of earlier authored
rows, exactly as for 8. Both projections share the existing context;
neither resets the device, renderer or song-state. A projected note row
does not carry Q phase across the absent effect, but retains Q00 memory.
The keyboard/mode transitions are not wired in this slice; refine if
owner wants a different projection contract.

S5a adds selected-channel acquisition to the existing Data Pattern
translation loop and carries its nullable channel through the core
cursor's parked, early and natural-boundary delivery paths. Existing
full-row entry points remain. Tests exercise masking before translation,
both source resolution modes, blank/source-only cell, invalid channel,
and 8-like -> note-only -> full-row transitions at early, exact and late
cadences, including masked global timing and retained Q00/source memory.
No changes to prepared source, controller, transport, UI or live entry.
No local build or desktop run; exact-head CI pending. Next S5b carries
the projection through recursive/PCM/request FIFO with independent
audio parity; S5c transport and keyboard, then desktop qualification.

### S5a refinement — complete selected-channel cells and Sequence continuity

Owner explicitly chose 4 = 8 restricted to the cursor channel, with
full effect parity. This supersedes the note-only proposal above.
Selected cells retain Note/Source/Volume and every effect, including
effect-only, Source-only and Volume-only cells. Global effects retain
their normal scope. Unselected cells are absent, not muted audio.
No separate raw-note shortcut requested. Existing held/entry preview
paths remain untouched. Channel acquisition now calls the same
translation loop without any effect mask. Renamed the projection
parameter to selectedChannel; core tests compare exact raw events with
a physically filtered reference and verify selected delay/global timing,
unselected Cut suppression and early/exact/late mixed delivery.
Previous S5a exact-head CI #47004055510 passed before refinement.

Owner also asked about wider/narrower Pattern boundaries in the Sequence
editor. Inspection: normal automatic Sequence EnterNextOrder passes
the same sequence.Context into each Pattern invocation, and renderer
channels are keyed by (owner, host) in a sparse map, independent of
Pattern.ChannelCount. Narrower orders issue no commands on absent
channels, not a cut or state deletion; row-scoped effects expire as
usual. Root owner zero remains live. Current manual transport instead
requires same PatternId AND SequenceEntryIndex; crossing an occurrence
replaces the musical source even when widths agree. Current manual root
cursor also binds one detached Data Pattern. This is a real gap.

Proposed follow-up S5d (before final desktop qualification): allow manual
deliveries from any displayed occurrence in the same Sequence and
document/revision/epoch, with identity carried per row. Keep one prepared
renderer, sequencing context and shared clock; acquire each requested
frozen Pattern/row, including arbitrary navigation. A narrow Pattern
must not resize the musical channel-state map; absent channels act
like blank cells, preserving voices, memory, children and ongoing
non-row-scoped state. Row-scoped effects end normally and Q phase
resets on absent cells. Widening restores control of the same channels
and recalled sources/volume. Different Sequence or direct Pattern editor
remains a context reset unless owner requests otherwise. Test wide ->
narrow -> wide against equivalent padded automatic PCM, mixed 4/8,
same Pattern repeated occurrence, skipped rows, cold input, and nested
voices. This cross-occurrence change is not implemented in S5a refinement.
No local build or desktop run. Next S5b recursive/PCM and FIFO projection;
S5c transport/UI, S5d cross-occurrence continuity, then desktop tests.

### S5b — selected-channel projection through the prepared source

S5a refinement exact-head CI #47005356700 passed. Carry the optional
selected channel per delivery through the recursive timeline's direct
and natural-boundary offer paths, PreparedIncrementalAudioSource,
initial ManualPatternPlaybackRequest, immutable producer RowAction,
and serialized BackgroundPlaybackController command. Null continues
to mean a full row; channel zero is a valid projection, not a sentinel.
Validate against the frozen Pattern dimensions before queueing. The
initial request factory also rejects an invalid selected channel.
Existing callers default to full row; no change to clock/cancellation
policy, plan or device ownership. No channel changes in SDL callback.
Transport/UI still send full rows until S5c.

Production PCM oracle compares mixed selected/full deliveries to
automatic playback of a physically filtered Pattern at 1000/44100 Hz,
with selected delayed start, unselected start/Cut traps, selected Q22
without Note, selected volume-only cell, full-row cut and independent
amplitude checkpoints. Different render partitions exercise natural
boundary offers. Initial and queued channel range validation, cold
timestamp replay with wrong-channel traps and cancelled row, and
controller exact-request selected channel forwarding are covered.
No local build or desktop test. Next S5c transport and keyboard;
S5d Sequence occurrence continuity remains outstanding.

### S5c — common continuous 4/8 keyboard and transport path

S5b exact-head CI #47006146997 passed. Add optional selectedChannel to
IManualPatternPlaybackTransport and lazy forwarding. Validate channel
before acquiring the command gate, forward through the initial request
and subsequent controller deliveries; do not include channel or key
in the compatibility/ownership check. Existing revision, occurrence,
health and epoch rules remain. Cold input captures each row/channel
and timestamp independently; cancellation stays shared.

MainWindow's manual callback and PatternEditorControl route both 4
and 8 into the same continuous path. Capture selected channel from
the physical keydown before moving the editor cursor, preserve the
one-row advance irrespective of Skip and suppress trailing TextInput.
4 sends selected channel, 8 sends null. Full effects including
Source/Volume-only and effect-only cells use S5a/b. No re-prime or
extra note cut. Held/entered notes and the legacy ad-hoc fallback for
hosts without manual capability are unchanged (fallback still uses
historical isolated note audition, not a second continuous path).

Tests cover mixed cold keydowns with different channels before
acknowledgement, trailing text suppression, MainWindow sequence
occurrence/local row/channel forwarding, lazy forwarding, mixed
transport requests without generation/epoch/source replacement,
invalid channel rejection and cold FIFO timing. No local build.
S5d remains: cross-occurrence continuity in Sequence editor, including
different Pattern widths. Until S5d, switching occurrence still resets
the musical session. Final full desktop qualification is S5e; focused
within-Pattern 4/8 checks can now be performed after CI.

### S5c follow-up — retrigger note-local envelopes

S5c exact-head CI #47007114397 passed. Owner observed Instrument
Volume Envelope attack does not recur on Qxy; confirmed shared
PlaybackVoice.Retrigger only reset source origin and filter history.
Owner approved rearticulation of the existing note: reset local Volume,
Pitch, Panning, Filter and note-filter parameter envelope phases;
cancel local release/fade; preserve voice identity, tone selection,
base pitch/effect trajectory, channel memory and Q volume semantics.
Set Sample Offset remains a seek and does not restart envelopes.
Preserve explicit envelope pause state; reset its phase even while
paused. Keep release history in envelope timeline segments so past
pitch integrations remain stable. Recompose pitch at the new boundary
before capturing source restart anchor. No change to enclosing envelope
or host controller clocks. Already consumed one-shot note-filter
completion actions are not rearmed; active bindings retain their actions.
This slice addresses PlaybackVoice-owned envelopes, not arbitrary
internal FM graph/source state or resurrection of retired voices.
Added historical release/pause and local voice regression, plus actual
Instrument PCM regression for automatic/manual and seek contrast.
No local build; CI/desktop pending. S5d remains next after qualification.

S5c focused mixed 4/8 desktop acceptance and envelope R1/R2 passed
as reported by owner. R3 clarification: tracker Oxx without a new note
updates effect memory only (existing EffectOnlyOxxUpdatesMemoryWithoutSeekingCurrentVoice
regression). Use the native Playback offset effect (Alt+N in effect field,
seconds) on an effect-only row instead. It changes source playback offset
without resetting the envelope; a nonconstant looping waveform makes the
position change audible. R3 pending. CI #47009622889 failed only the new
released-voice renderer test: it rendered to frame 40 exclusive, then
asserted that the event at 40 had already executed. Render through frame
40 and through the second Off at frame 70 before checking state. No
production change in this correction.

### S5c follow-up — native Playback offset absolute seek

Owner R3 found the native Playback offset effect still uses the legacy
additive onset offset. Route SetPlaybackOffsetCommand through existing
event-deadline SeekTime(relative: false) for physical and virtual voices.
Uses instantaneous pitch rate for Samples and native child clock for
private mixdown, as Script Seek does. Repeated offsets revisit the same
position; zero seeks to the beginning. No envelope or note lifetime reset.
Oxx memory and raw SoundState onset-offset properties unchanged.
Non-seekable sound types retain legacy behavior pending a dedicated
capability. Renderer regression exercises a looping ramp at two pitches,
repeated seeks and zero. Instrument PCM regression checks held-envelope
gain and repeated absolute positions, automatic vs selected/full manual.
No local build; CI and R3 desktop recheck pending.

### S5c follow-up — Qxy after the previous voice has ended (design)

Owner observed Schism Tracker rearticulates the last note even after
natural completion, CUT or OFF; wants that behavior in Heresy.
Current RetriggerCurrentVoiceCommand only acts on CurrentVoice, so
detachment loses the target. Treat last-note memory separately from
the lifetime of a DSP voice. Keep bounded per-logical-channel restart
information rather than retaining retired DSP objects or resurrecting
displaced NNA voices. No previous successful note means no sound;
new authored note replaces the memory; empty rows and lifecycle
commands do not erase it. Reset on actual context/owner retirement.
Suggested policy: the retrigger-local base volume survives EOF/CUT/OFF
and receives Q's transform once per attack, independently of remembered
initialization volume; do not revert to the original volume every time
a short note ends. Recreate the last note's articulation at zero when
there is no current voice; live retrigger stays in-place. Preserve the
previous resolved source/selected tone rather than following a later
Source-only cell. Resolve exact persistent pitch/volume updates and
recursive producer ownership before implementation; never replay a
retired parent scope or accidentally recall an unrelated earlier leaf.
This is a proposed design, not implemented. Tests should include short
sample shorter than Q interval, completed CUT/OFF, Q-only before any
note, successive Q transforms across silent periods, new note volume
restoration, independent channels and displaced NNA voices, and
automatic/manual parity across irregular delivery.

Offset correction CI #47011800569 reported a stale assertion in
VirtualSpatialFilterMemoryAndSeekStayWithCurrentGenerationNotPastVoice:
it checked the legacy additive PlaybackOffset field instead of the
absolute seek anchor. Update test to assert zero legacy offset, target
200 native frames at invocation frame zero, and no seek anchor on
the older displaced voice. No production change. Exact-head CI pending.

### S5c follow-up — terminal voice recall after completion

Preceding seek CI #47014888715 passed. Implement bounded last-note
recall for physical logical channels with a reusable terminal sound
definition (including an Instrument's already selected terminal tone).
Store immutable onset/configuration data and scalar pitch/base volume,
not retired DSP. A new authored start (including a failed start) or a
new flattened producer supersedes recall. CUT and natural/Off completion
capture the persistent pitch and note-local volume at the actual end
boundary. Recalled voices start fresh at the remembered pitch with the
same resolved tone and apply Q transform exactly once; independent
initialization volume remains intact. Explicit volume assignment while
silent updates the remembered base; displaced voices are not targets.
Canceling an originating cursor clears its recall; missing/cut enclosing
scopes and retired physical owners cannot be resurrected. Existing live
retrigger path unchanged. No per-sample allocation added; a new voice
does require normal onset allocation.

Scope: recall is for reusable terminal sound definitions. A retired
recursive mixdown/flattened Pattern or Sequence requires a separate
sequencer-side restart contract; do not revive its disposed producer.
New retired voice restarts its captured tone configuration; transient
note-local filter assignments/one-shot effects are not reconstructed.
Tests cover EOF/CUT/OFF, no prior note, cumulative volume, ordinary
new-note reset, short-sample automatic vs mixed manual PCM at both rates.
No local build; exact-head CI and desktop qualification pending.

### S5c follow-up — Synth internal graph rearticulation

Owner reports R4/R5/R6 pass for Sample; Synth with internal fade to
zero under 120 ms fails at various Q intervals with A30. Prior
finished-note recall CI #47015654329 passed. Diagnosis: FmSynthSound
does not consume PlaybackOriginFrame, and graph Envelope, oscillator
and child histories remain on the original invocation clock. Also
FmSynthSound implements IStreamingFiniteSound, so the previous
terminal recall guard accidentally excludes reusable Synths.
At the Q boundary reset the graph using existing replay history
machinery, rebuild nested source/Multi states when required, retain
the voice's monotonic pitch trajectory and map graph frames to it
with the new playback origin. Map graph release times and finite
end projection accordingly. Allow reusable FmSynthSound terminal
recall; still exclude recursive mixdown producers. No change to
natural-end inference for graphs without Sources. Simple graph
reset reuses state; nested graph restart constructs fresh child
invocations at the original bound pitch (nested selector may run
again; preserving arbitrary nested live-edited child selection is
not proven). No change to Sample seek or tracker effect memory.
Add automatic/manual PCM tests for A30, Q22/Q28, direct/nested
graph envelope, exact attack volumes, silence, and Q after CUT.
No local build or desktop run; CI and Synth qualification pending.

### S5d1 — acquire rows of different Patterns in one manual cursor

Owner reports all latest desktop tests passed (including Synth
retrigger). Exact-head Synth CI #47018434825 passed. Begin S5d with
the scheduler boundary: keep the existing manual cursor, sequencing
context and logical channel map. Each delivered row can supply a
different DataPatternDefinition; early pending delivery and exact
boundary offer retain that specific Pattern along with row/channel.
Validate incoming dimensions before mutating outgoing work; update
RowCount only after outgoing cleanup, before acquiring the new row.
Default delivery still uses the initial Pattern, so existing direct
Pattern callers are unchanged. No new audio command or channel
resize on width change. Tests cover wide -> narrow -> wider with
different row counts at early/exact/late deadlines, invalid row/channel
rejection, Q phase reset/parameter recall and remembered high-channel
Source, arbitrary backward delivery. No local build/desktop run.
This is core-only: recursive owner metadata and frozen Sequence
occurrence validation, prepared source and FIFO, transport
compatibility and PCM acceptance remain next. Do not expose cross-
Pattern delivery through the UI until the whole path is integrated.

### S5d2 — frozen Sequence occurrence identity and prepared PCM

S5d1 exact-head CI #47019579438 passed. A manual Data Sequence is
one persistent parked root cursor with the Sequence as stable recursive
owner. Initialize from a specified occurrence but do not enter or prime
automatic orders. Each delivery carries Pattern ID and actual order;
resolve against the frozen Data Sequence, validate membership,
StartRow, incoming row and channel before interrupting or advancing.
Direct Pattern callers still default to the original Pattern. Carry
order metadata through pending early/boundary delivery, publish the
acquired (Pattern, row, Sequence, order) at RowBegan, never the
offered-but-unconsumed occurrence. Preserve cursor identity, shared
context and descendant ownership; recursive cycle detection also
checks the current manual Pattern. Factory accepts an explicit manual
Sequence initial order; existing direct Pattern requests unchanged.
PCM oracle compares wide/narrow/wide and repeated occurrence with
StartRow against automatic Sequence at 1000/44100 Hz, including
continuing high-channel voice, selected-channel volume and Cut,
backward revisit, exact row positions and invalid deliveries.
No local build. S5d3 still needs request/FIFO and transport wiring;
UI behavior unchanged. Script Sequence not enabled for manual rows.

### S5d3 — request FIFO and Sequence-compatible transport

S5d2 exact-head CI #47023136752 passed. Manual request carries
Sequence ID and initial occurrence; row actions carry Pattern ID,
local row, channel, occurrence and timestamp independently. Factory
selects prepared manual Sequence root; enqueue validates against the
detached catalog without reading the live cursor. Controller still
routes only the exact active request and uncanceled input. Transport
validates authored membership/StartRow before entering its gate; same
document, Sequence identity, audio revision, healthy request and epoch
reuse one owner irrespective of occurrence, Pattern ID or width.
Direct Pattern editors retain Pattern-specific ownership. Switching
Sequence, direct/Sequence mode, document or audio revision resets.
MainWindow already supplies occurrence identity; no keyboard changes.
Tests cover cold mixed deliveries across widths, backward/repeated
occurrences, invalid identity, revision reset, controller forwarding,
frozen PCM with canceled occurrence and actual playback-time spacing.
No local build; exact-head CI and S5e desktop qualification pending.

### S5d follow-up — editing must not replace manual playback (design and row capture)

Owner observed note entry stops the whole session; asks for exactly
the musical semantics of 4 on the newly edited cell, and for Pattern
edits generally not to reset the next audition. Current entry compiler
uses the legacy ad-hoc live event transport, which resets manual
ownership and injects Off/Cut. Simply routing entry to manual row
delivery is insufficient: full AudioRevision equality rejects edits,
and existing rows are read from the frozen preparation catalog.

Separate prepared sound/script assets from authored row input. Capture
the edited cell(s) at each keypress, on the authoring thread before any
async gate. Queue immutable payload with original Pattern/row/width,
occurrence, selection and gesture timestamp. Do not resolve Source,
effect memory, speed or NNA during capture; use the normal row
translator on the existing producer. Subsequent edits (including rapid
entry, undo/redo, effect edits, row insertion/deletion and resizing)
must not mutate already queued/active rows; only the next delivery
sees the new authored data. Row duration, early cleanup, global effects
and voice ownership follow ordinary 4. Note entry uses existing Skip
navigation, not an extra MoveDown. No synthetic Off/Cut; NNA as for 4.
Chord entry needs one atomic delivery masking exactly the entered
channels, not a chain of separate rows at the same timestamp.

This first slice adds bounded captured-row acquisition to Core,
reusing normal raw translation with no full-grid copy and no
stateful interpretation at capture. Tests cover edit/resize isolation,
full/selected channel masking and deferred-to-delivery Source recall.
Transport, cursor payload delivery, revision policy and note-entry
routing remain next. Need classify Data Pattern edits separately
from preparation-changing asset/script edits; existing
AuditionPreparationRevision only exempts note/source/volume fields,
not all Pattern edits, and recursive Pattern sources still use frozen
definitions. Specify how edits to a Pattern used as a sounding
recursive Source affect future invocations vs already running ones;
do not silently extend snapshot mutation to ordinary playback.
Keep F8, distinct document/editor owners and fault recovery reset.
No change yet to editor-visible behavior.

S5d3 CI #47034594728 failed one new cold occurrence PCM test:
cancellation resets LiveEventFrameClock's cohort; a subsequent
gesture in the queue can therefore apply immediately. Test incorrectly
expected its old delayed deadline. Correct test to check canceled
Cut has no effect, then issue a new untimed Cut at frame 300. No
production timing change. No local build; exact-head CI pending.

### S5f2 — captured-row payload through the manual producer

Carry optional CapturedRow through initial request, exact-request
controller and PCM FIFO, prepared source boundary offer, recursive
occurrence resolution, and pending early/exact manual cursor delivery.
Capture identity must match the supplied Pattern/local row/channel.
For captured input, its validated dimensions supersede frozen Pattern
dimensions; frozen Pattern identity, Sequence membership and StartRow
still apply. Legacy callers without a capture retain frozen row input.
Acquisition uses the capture's shared raw translator after outgoing
cleanup. No mutable authoring grid on the producer and no additional
per-tick work. Added controller payload forwarding and PCM coverage
at early/exact/parked boundaries, two versions of one edited cell,
expanded dimensions beyond prepared bounds, subsequent shrink, invalid
capture identity, continued unrelated channel audio and volume edit.
No transport compatibility or UI change yet. Next S5f3 must capture
before the async gate, classify Pattern edits and handle recursive
definition refresh separately. S5f1 CI was in progress when starting
this slice; exact-head CI and local build not yet verified.

### S5f3 — preserve manual ownership through authored Data Pattern edits

S5f2 CI #47037017765 passed. Introduce ManualPreparationRevision,
distinct from full AudioRevision and legacy AuditionPreparationRevision.
Existing Data Pattern note/source/volume, effect stack, row shift,
dimension, clipboard and local history edits retain manual preparation
compatibility while preserving ordinary audio revision/legacy behavior.
Unclassified edits, object addition/removal, Sequence changes and
sound/script edits still invalidate. Snapshot records revision;
transaction rollback restores it. Transport captures every selected/full
row before async gate and checks manual preparation revision both for
stale input and reuse. Each accepted gesture carries independent row
data even if edits happen during cold preparation; subsequent resize
can deliver beyond frozen bounds. Published snapshot remains the actual
prepared revision, not a claim that all definitions are current.
Tests cover rapid same-cell edits, Q effect capture, resize, retained
generation/device and subsequent incompatible edit, plus editor revision
classification. Existing editor 4/8 now use captured rows; note entry
still legacy until S5f4. Recursive Pattern source definitions remain
frozen for this slice; future invocation refresh requires an ordered
catalog publication contract (not mutation of running enumerators).
Song-level undo replacing the document remains a reset, unlike local
Pattern Undo/Redo. No local build or desktop run; exact-head CI pending.

### S5f4 — note and atomic chord entry in the manual session

S5f3 CI #47236445389 passed. Note entry invokes the same manual
delivery callback as 4, after the edit, with original occurrence,
channel, timestamp and a captured edited cell. Retain existing
synchronous Skip/focus/text-input suppression. No extra MoveDown,
legacy injected Off/Cut, or separate source memory resolution.
Chord entry captures precisely the entered channels in one row;
unselected cells absent, global effects from selected cells retained,
same normal row processing as 4/8. Empty chord selection sends no
delivery. Correct missed chord edit classification from S5f3.
Optional capture forwarded through MainWindow/lazy/manual transport;
ordinary 4/8 capture as before. Legacy host without manual callback
retains its existing preview path; held virtual-note preview unchanged.
Tests exercise cold callback and occurrence identity across note/chord,
full effect inclusion, no unintended Cut, revision, lazy forwarding,
and simultaneous selected-channel PCM while unrelated voice survives.
No local build; exact-head CI and combined desktop acceptance pending.
Recursive Pattern source refresh remains separate, as previously
recorded. No merge.

### S5e — partial desktop qualification

S5f4 exact-head CI #47244227768 passed. Owner reports E1–E7
passed, covering cross-occurrence/width continuity, mixed 4/8,
arbitrary navigation, cold FIFO/cancellation, note entry/NNA,
effects on entry, and editing without session reset. E8 chord
entry and E9 cold same-cell note entry remain unqualified.
Provided chord keyboard reminder (Ctrl+Alt+Z selects Major,
ordinary piano key enters chord, Ctrl+Alt+Esc exited under the old binding).
K3 later superseded the exit chord with primary+Alt+physical 0 and
adapted the entire chord family to Command on macOS.
Owner separately requests initial current Source from first
note event in first occupied row when opening a Pattern Editor;
recorded in docs/todo.md, no implementation in this slice.

### S6a — acceptance and failure retirement

Owner confirms E8 and E9 passed; E1–E9 all desktop-qualified.
S5f4 production CI #47244227768 passed. Review of exact-request
controller and transport found a rejected manual delivery could leave
the underlying source attached after the transport discarded ownership.
Retire input epoch, preparation status and source on that exception
path, poll health, clear snapshot, preserve original exception; stop
cleanup failure is logged. Regression verifies source disposal, token
cancellation and fresh recovery after a rejected delivery. No changes
to normal row semantics or native callback.

Outstanding recursive Pattern definition refresh: captured root rows
already see edits; subsequent recursive starts still resolve the
prepared catalog. A correct future publication must retain the old
definition generation for running private mixdowns, including their
replay factory, and preserve running flattened enumerators. Do not
mutate prepared definitions in place. Separate design/TODO recorded;
owner decision on whether to include it before merge remains open.
Retired recursive producers are also outside terminal Q recall.
No local build, exact-head CI pending, no merge authorization.

### #94 D0 — generation publication design

Owner confirmed the cross-editor stale Child reproduction and explicitly
approved simultaneous old/new invocations. See [generation publication
design](recursive-pattern-generation-publication.md) for proposed transitive
pinning, exact row-boundary publication, private replay ownership and
qualification slices. Design only; no runtime behavior changed.

### #94 — implementation and desktop qualification

The D0 proposal above is implemented through D5. Compatible Data Pattern
publication now retains old/new concurrent recursive invocations, as
specified in the current contract. Owner passed D5-B1–B5 and the native
parametric dialog refinements. Retired recursive Q recall remains separate;
see the revision publication log and TODO. Final exact-head CI and merge
approval remain pending at this reconciliation commit.

### M5c — stationary explicit row audition

The 4/8 commands retain their existing continuous manual behavior only while
the automatic musical head is not scheduling rows. During any moving
ordinary or recording head, both keys are consumed before cursor advancement
or row delivery; no independent stationary preview scheduler is introduced.
The scheduling observation is producer-published, independent of Follow,
presentation compatibility, backing audibility and audible voice tails.
It is read for the controller's exact currently attached playback request,
not a prepared or detached source retained by a persistent audio device.
A paused/parked head is eligible for the existing stationary path even if
the last acquired row is still finishing. The transport rechecks under its
command gate to protect against a concurrent automatic start.

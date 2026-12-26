# Musical-time recording head (M5a)

This is the engine/transport foundation of the MIDI keyboard input and live
recording arc (issue #145). M5a does not install Record controls, mutate song
notes from input, or implement the M5b collision/supplantation policy.

## One producer and one musical clock

The prepared manual Pattern/Sequence source is an open-ended arrangement
on the normal incremental recursive scheduler and renderer. Starting the
head in a compatible editor scope parks the manual row (finishing its
ordinary row work where the boundary permits) and acquires the selected
authored row via that same scheduler. The renderer, sample/oscillator
positions, voices, retained/displaced tails, channel-memory namespace,
shared clock and previously acquired child invocations remain in place.
A cold start creates a parked revision-aware manual source with independent
Hold but does not deliver its initial captured row before recording. A
different document/root scope, incompatible base or geometry, or failed
device establishes a new context rather than inheriting old state.

P and S are acquisition policies independent of gain. In P, a natural end
repeats the same Pattern occurrence starting at its actual configured
StartRow (zero for standalone); an internal row or same-Sequence-index
jump remains in scope. An order jump in standalone, or a different Sequence
index in P, terminates with the trigger visit, flow and resolved foreign
destination if any, even if both indices reference the same Pattern ID.
S follows the actual Sequence order/jumps to natural termination. Explicit
valid rows before an occurrence's StartRow can be acquired; StartRow
remains the normal entry point, not a restriction on authored addressing.
Script orders are real root visits with actual row count and timing, not
editable rows. Descendant Patterns and Sequences are sound production,
not root cursor positions.

Both backing variants fully evaluate/render the identical arrangement.
The prepared backing source applies its own gain before the independent
Hold lane is mixed in. Cold silent starts contribute zero backing PCM, even after prefill from
the parked source. Changes on an existing sounding source use a five-ms linear ramp at the producer
delivery frontier; already submitted PCM cannot change. The head clock,
voices and Source/Volume state do not restart. A paused/finished head
retains its last backing gain; deliberate later manual row delivery returns
to ordinary audible audition. Independent Hold can remain sounding.

## Transport ownership and pause

`IRecordingHeadTransport` is exposed by the real and lazy song transport.
Only Start requires lazy initialization. Start, pause, gain, invalidation
and publication use the serialized transport/control path, the exact
committed `ManualPatternPlaybackRequest`, and a producer mailbox with a
value acknowledgement. The PCM owner never executes an asynchronous
continuation. A `RecordingHeadHandle` contains unique installed-context
and producer-generation IDs plus the initial root invocation ID (the root
can change during P wrap). Stale handles cannot control later heads.
Same-context commands do not reopen the device.

Normal pause is acquired at a PCM producer boundary **before** draining
into a successor. The currently acquired root visit is returned in
`RecordingPause`, regardless of the displayed/editor or presented row.
The editor must park at the beginning of precisely that visit. If the
producer has already acquired N+1, it returns N+1; otherwise N. The
automatic head disarms immediately, the acquired row's ordinary effects
and scoped operations finish at its real end, and no additional automatic
row is acquired. Existing notes and children maintain their usual
lifetimes; a normal pause is not F8. The returned visit's end may initially
be unknown; history is updated when the actual boundary is known.

If the selected occurrence/row and compatible retained context match that
pause when restarted, a fresh head generation runs an interval equal to
the **actual full duration** of the paused row, retaining its original
visit ordinal (`IsCatchUp`). No row acquisition/start/effect is replayed;
the previous row continues to its ordinary end if not yet done, and voices
and children advance continuously. At the catch-up deadline, the scheduler
joins the original row's actual flow successor under the newly selected
traversal policy. Repeated pause during catch-up refers to the same
original row, not a fictional new note onset. A different deliberate
record/manual row waits for the interrupted row's real endpoint and
discards the latch. Merely navigating away and back does not issue such a
command. F8 and regular playback replace/invalidate the manual context;
editor exit can use generation-checked `InvalidateRecordingAsync` to
discard the latch and timestamp history even after normal pause.

## Producer state, presentation and note assignment

`RootRowVisit` is a value containing the actual root/cursor, globally
monotonic visit ordinal within this timeline, Pattern, exact Sequence
occurrence, row/count/StartRow, Data/Script flag, exact scheduler time
and pinned revision. `RecordingVisitHistory` retains 1,024 recent visits
for the current generation in a preallocated ring with single-writer
sequence-lock publication. Readers have a finite retry budget, never
block the producer, and get an explicit pending or unavailable result
instead of a guessed row. A new generation replaces this bounded
recording history. `GetRecordingHeadSnapshot` is producer status, not
the currently presented cursor. Its terminal value specifies the reason,
trigger and destination and does not mean all voice tails are complete.

`LookupRecordingPosition` returns the containing presentation visit and
the rational source-frame position for display/progress (if the real end
is not yet known, the end is absent). `LookupRecordingTarget` instead
returns the nearest actual row start from the physical input's Stopwatch
ingress timestamp. Before the actual interval midpoint the current visit
is the target; at the midpoint or later the actual successor is selected.
The interval end and next visit come from scheduler acquisition, not
tempo/speed arithmetic at the UI. A natural/foreign terminal editable row
clamps its latter half to the current visit, classified backward/current.
The successor of an editable row can be noneditable; a Script row itself
is audition-only. No crossing a terminal boundary or fabricating a
successor. Pending means retry the same timestamp/handle after the
producer publishes evidence.

Mapping timestamps uses the committed output source, not the renderer's
lookahead, the UI's position poll stopwatch, or the MIDI callback's
dispatch time. The native queue path tracks successful submitted frames
and observes queue depth; their difference is the consumed frontier.
A bounded 4,096-observation producer ledger pins source frame zero to the
real successful attachment frontier, including queued old PCM and fading
predecessors. Rational interpolation between observed monotonic
consumption frontiers avoids independently rounded midpoint comparisons.
The pull path observes actually copied frames; discarded/underrun regions
do not manufacture logical source progress. An attachment mismatch,
evicted history, pause/resume, uncertain queue depletion and observation
gap over 250 ms are unavailable; absence of a later observation is
pending. Exact valid observation timestamps are used directly.
This estimates **logical presentation at the output queue**; native
driver/device/converter/speaker latency is not measured. No physical
loopback claim follows from deterministic fake queue qualification.

Admission also requires the current exact context/generation, timestamp
at or after its start intent, and strictly before normal-pause ingress.
Already admitted historical timestamps can be resolved until replacement,
subject to retained evidence and source-time termination. Invalidation,
panic, replacement, faults and stale handles fence lookups. A pending
input must not be carried over to a new generation. Preparation does not
make a pre-start timestamp valid: the visit and output evidence must
actually contain it. A new head generation cannot inherit a prior
generation's unresolved assignment.

## Revision fence and future onset reconciliation

The authoring thread captures a complete immutable manual song revision
before an async gate; expression/sound preparation takes place off the PCM
producer. Producer commands pin complete prepared catalogs, ordered by
generation and publication ID. At an ordinary root row preparation/
acquisition boundary, the scheduler chooses the latest coherent ready
revision. Later compatible changes affect future acquisitions, not
previously committed or rendered events. A changed raw payload discards
unacquired raw lookahead and starts its enumerator at that next actual row,
never at row zero or by replaying prior effects. Existing deferred events
and children keep their own original pins, while new onsets use the new
catalog. Incompatible geometry or preparation base retires the head; fresh
start needs a valid context. Unprepared/failed publication is not partly
applied: last coherent content remains the actual musical source until
successful publication or invalidation. The caller must report preparation
failure rather than silently implying unprepared authored content played.

Each root event carries `RootRowEmission`: root, Pattern cursor,
acquisition ordinal and per-timeline emission order. The normal scheduler
pins the acquisition ordinal with a deferred wall note, even if its real
onset is in a subsequent visit. Nested sound emissions cannot masquerade
as root emissions. Provenance is available before recursive instantiation
(`RootRowEventEmitting`) and after actual frame delivery
(`RootRowEventApplied`, with transformed note/flattened begin commands).
M5b must key same-visit supplantation on this actual acquisition identity,
not the authored row, physical channel, pitch or time of callback. For
future forward-onset suppression, reconcile the start at the root
pre-instantiation boundary before spawning recursive children and preserve
the other authored effects/channel-memory work. A later already-started
onset must be reconciled against actual renderer-owned voice/scope
identity, not by re-executing its row. The two producer hooks provide
provenance only; no filtering, new note mutation, or voice reconciliation
is performed by M5a. Do not store an unbounded onset journal or dispatch
UI callbacks from these boundaries.

## Deferred M5b presentation and entry

When playback/recording enters pre-StartRow authored rows of a visible
Sequence occurrence, reveal them immediately and show StartRow by a
two-pixel-tall dashed line across the Pattern width. Realize both sides in
separate containers at their normal child row heights; clip the pre-start
container to height zero until revealed. Changing the container height
rather than recreating controls or changing every row's height is the
agreed candidate. Qualify the worst case (StartRow at the last row of the
Pattern), including layout overhead and audio underruns; no result is
claimed for an unimplemented UI. Ordinary M4 manual delivery still rejects
pre-StartRow input; M5b must enable deliberate manual audition/entry in the
now-revealed prefix without changing natural occurrence start semantics.
Script orders get the agreed four-row
noneditable status projection, with actual root visit/progress.

Record entry ignores Skip and uses the shared PC/MIDI edit mask and nearest
target. Play+Record state changes use the same handle/gain; M5b owns
the Note column lock, cursor, remembered Stop/Pause, P/S selector, undo
and same-visit Cut vs ordinary NNA; forward-snapped note starts are not
played a second time at their authored destination. Forward-collision
correction atomically shifts only a contiguous eligible same-session
forward-snapped block back into a reachable empty cell; shifted notes
cease being eligible. M5b decides remaining editing/interaction details
and performs manual hardware/UI qualification.

### M5b shared gesture target and live traversal foundation

The recording target is an immutable decision for one ingress timestamp and
exact recording generation. Create it through `AdmitRecordingTarget`.
The editor attempts the shared lookup immediately, without awaiting preparation
or a PCM acknowledgement. Pending decisions enter the source's bounded producer
FIFO and are retried on the producer at render entry and actual root visit
begin/end/terminal boundaries, after history publication. The two single-writer
flows publish the first conclusive result atomically into preallocated slots.
No source-factory lock is acquired by a retry; the history, output ledger and
admission fence were captured against the exact installed source on admission.
A published result does not bypass generation/transport retirement.

`SetRecordingTraversalAsync` changes the active generation's traversal policy
at its next undecided boundary, preserving the existing root and channel state.
The sequence's current exact occurrence is the repeat scope when P is
selected. An already committed standalone repeat is not retroactively revoked.
Neither operation mutates a pinned revision or already committed PCM.

This is the timing/traversal foundation, not yet the authored articulation
reservation, correction or Record/Play+Record mixing implementation. The
agreed pending-onset policy is ordinary provisional Note Off, escalating to
Cut where the resolved exact visit and correction transaction prove
supplantation. Before any potentially conflicting scheduled onset is consumed,
the performed gesture must resolve through the same shared target decision
and claim the authored onset, independently of prepared revision publication.
If presentation evidence remains pending at that frontier, do not guess a
visit, reconstruct prior PCM, or claim the performed note can be resurrected.

The recursive coordinator exposes `ClaimRecordingRootStart` on the actual
root Start-command path, before any old flattened source is displaced or a new
child instantiated. An exact claim removes only the onset and its
onset-specific attributes; other commands still run through the ordinary path.
The callback is scoped to physical Data Pattern roots of the active recording
run and receives the actual emission's visit and channel. It cannot claim an
unrelated Script/descendant start, or suppress a retrigger command. The
recording articulation owner must still supply exact, visit-scoped claims;
this primitive alone does not implement forward-snap ownership.

`RequestRecordingJumpAsync` accepts a validated editable destination in the
same recording generation, with exact Sequence occurrence and authored row
(including before StartRow). The producer uses the automatic cursor's natural
row park operation, without entering the editor's resting mode: row cleanup
and the real row duration complete normally, then only the unacquired suffix
is retired. The same shared timeline keeps existing voices and descendants.
For a Sequence the existing root takes the chosen occurrence as its next
order, which becomes P repeat scope; for standalone playback a new Pattern
invocation starts at the boundary on the same context. The newest uncommitted
request wins, and explicit pause supersedes it. If a preceding boundary has
already been acquired, the request parks at the next committed row's end.
Catch-up navigation uses the catch-up deadline without replaying the retained
row. A destination visit is marked `IsNavigationDestination` to fence
backward correction even if authored coordinates happen to be adjacent.
The command result acknowledges acceptance; presentation is still observed
from the real output clock and must not be advanced optimistically.

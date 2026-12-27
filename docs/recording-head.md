# Unified realtime musical head (M5a–M5c)

This describes the engine/transport foundation of the MIDI keyboard input
and live recording arc (issue #145). M5a established the recording head,
M5b added interactive correction and P/S controls, and M5c extends the
same automatic scheduler to ordinary realtime playback. The M5c section
below supersedes older mode and transport-ownership descriptions.

## M5c — ordinary playback and recording on the same head

Revision-aware Pattern and Sequence requests use the same actual automatic
root scheduler, output attachment, presentation ledger and acquired visit
history as recording. Immutable prepared catalog publication is prospective:
the producer acquires rows of compatible new revisions at its legitimate
frontier; already-acquired work and recursive invocations pinned at birth
do not change. Structural incompatibility fences ordinary publication and
the editor's presentation mapping while retaining the old valid playback.
Recording additionally fences admission and invalidates incompatible takes.
Offline/export and legacy frozen plans still use their original contract.

There are separately identified head and recording admission generations.
On compatible adoption the actual represented occurrence takes precedence
over the editor cursor; otherwise a selected matching Pattern may migrate
to its explicitly selected alias even before StartRow. A parked manual
lane is allocated when needed for manual audition or Pause, not as an
automatic second head. A new recording generation reuses the same
acquired row, cursor, clock, voices, pending effects and descendant
invocations. A generated arrangement is never speculatively executed to
guess a mapping. A failed mapping requires the explicit fresh-start policy.

Disengagement stops admission at the ingress cutoff; accepted pending
gestures may settle in the old bounded history until its ownership is
retired. Exact claimed visits and performed press controls survive valid
handoffs. Ordinary prospective revisions and recording revisions share
one monotonically increasing publication sequence. Independent nonauthoring
Hold continues in its separate, lazily prepared audition lane and does
not overwrite ordinary root channel selection or volume.

F5 continues in the root song where the actual occurrence is known or
a first eligible declared occurrence includes the current row; otherwise
it deliberately restarts from the top. F7 while recording disarms into
ordinary one-shot traversal without replay. F6, Shift+F6 and Ctrl/Cmd+F5
are explicit restarts. Leaving PlayRecord P promotes the current Pattern
to standalone repeat (subsequent wraps from row zero); leaving S continues
its actual arrangement one-shot, including a non-root Sequence. Record-only
exit parks/retires without enabling audible backing. Ordinary Pause can park
a compatible actual root without enabling admission; the qualified catch-up
rules remain available on a subsequent compatible Record.

PlayOnly uses remembered Stop/Pause note-entry policy, not quantization:
authored entries change the selected editor cell and immediately perform
ordinary NNA on an eligible actual live root channel. The subsequent score
visit is not claimed and can play normally. Exact MIDI Off and supported
bend address their owned press even across mode boundaries; neither may
affect a later unrelated channel onset. Explicit 4/8 do nothing, including
no cursor motion, while automatic rows are being scheduled. Normal
stationary 4/8 and independent nonauthoring Hold are unchanged.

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
committed revision-aware `PlaybackRequest`, and a producer mailbox with a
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
command. F8 and explicit restart replace/invalidate the context; editor exit from
a parked recording can use generation-checked `InvalidateRecordingAsync`
to discard the latch and timestamp history even after normal pause.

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
quantizes the physical input's Stopwatch ingress timestamp within its
actual containing visit. Once the scheduler has resolved initial timing
and drained due initial operations (including already-started recursive
sources), it publishes an immutable projected row-end reference before
the first PCM segment. The shared clock's captured tick span, current
tempo and already-planned tempo ramps supply this reference. Before its
midpoint the current visit is the target; at the midpoint or later the
actual successor is selected. The real ends and actual successors still
come from scheduler traversal, not the projection or UI arithmetic.
A later tempo change can lengthen/shorten the containing interval but
does not retroactively change its locked midpoint. The projection is
separate from the actual end in status/presentation. A catch-up projects
its already-retained row duration (actual when known, otherwise the
original visit's initial projection). A visit that ends before any PCM
segment uses the actual boundary. A completed PCM prefix certifies that
a timestamp belongs to a still-open visit; thus ordinary first-half
inputs resolve in the editor before the row end. A racing publication,
missing output evidence or not-yet-acquired successor can remain pending. A natural/foreign terminal editable row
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

## M5b interactive presentation and entry

The Pattern editor exposes Stop, Pause, Record and Play+Record, with Pause
and P initially selected irrespective of MIDI availability. Moving variants
use the same generation, selecting only the audibility of scheduled backing.
Shift+Escape returns to remembered rest or toggles Stop/Pause while resting;
plain Escape retains ordinary editor exit semantics.

The displayed position follows actual output presentation, not the producer's
ahead-of-output acquisition. A click on another editable row requests a
producer-owned natural-boundary jump; a same-row click changes channel only.
The moving cursor stays on the presented editable row and the Note field.
Skip is remembered but ignored for moving input. Undo/Redo and field clearing
must not reposition the moving cursor. Mask indicators remain clickable,
and Source navigation remains available.

For pre-StartRow execution in a Sequence occurrence, pre-realized prefix
rows are revealed for that exact occurrence only, with a two-DIP dashed
separator. Re-key existing row and cell controls; do not recreate them on
reveal. The configured StartRow is unchanged, including on the next natural
P wrap. Manual delivery and editing of the revealed prefix are valid.
Script orders use a four-row noneditable status projection showing actual
root Script progress and its exact occurrence in both moving variants.

Correction is an authoring-thread transaction over a bounded chain of
eligible forward-snapped cells in the same session. Move owned Note,
Source and Volume fields, restoring vacated values when masks differ;
do not move effects. Stop at empty Note, a barrier, or the bounded limit.
If no free cell is reachable, replace only the incoming target. A successful
shift changes the performed articulation's visit association, not its time
or pitch. No correction ownership crosses a new recording generation.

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

### Authored articulation and lifecycle ownership

The performed onset uses the real recursive root, not an independent
permanent Hold preview. Scheduled backing and performed articulations share
channel state, ordinary NNA, tempo, effects, recursive ownership and output.
In Record only, backing voices and their tails contribute zero monitoring
gain (with a short transition ramp); performed notes remain audible.
Shared host/master DSP receives the audible mix, not a second simulated
shadow filter graph. Silent voices still advance their own note/voice state.

If the decision is pending but exact ingress presentation evidence is
pinned, perform promptly. Treat genuinely ambiguous same-visit replacement
provisionally as ordinary NNA (for an Off NNA, start the release rather
than destructively Cut). Once exact provenance and correction resolve,
Cut only the supplanted articulation. If the producer is about to consume
a potentially conflicting scheduled onset, it can resolve through the same
first-conclusive decision. Never reconstruct prior PCM.

`ClaimRecordingRootNote` intercepts the authored physical Data-root
Note-column operation before recursive source displacement or instantiation.
It claims only an exact acquired visit/channel, irrespective of whether
the revision at the frontier contains the old Start/Off/Cut or the new
entry. Other fields and effects, independent SCx and intentional SEy
repeats, and later visits remain ordinary playback. A scheduled onset
already delivered is reconciled against its actual renderer-owned
articulation, never arbitrary pitch/channel equality.

Explicit PC Note Off and Cut in moving modes use the same immediate
performance versus quantized-score policy as Note On. They act once on
the currently attached root articulation and their authored visit is
claimed against duplicate delivery. They are not MIDI key releases and do
not turn Off into a pitched supplantation Cut. Physical MIDI release and
supported bend address the exact owned press, including displaced or
released tails; they do not author tracker lifecycle events. Continuous
recorded bend automation and generalized nested-source retune are excluded.

A moving performance's runtime-only authored association follows the
resolved visit and any successful one-row correction on the actual
voice/scope. In Pause a new authored start replacing that stationary cell
can Cut the exact previous articulation, while distinct cells use ordinary
NNA. On a compatible catch-up visit a new-generation performance can
supplant an earlier-generation performance of that same retained visit;
same-session collisions still require the correction decision. No global
same-row suppression or retained lookup of dead voices is used.

An acknowledged pause or compatible terminal event parks the editor
immediately. An admitted pending input from that generation can still
settle against real evidence while resting; a fresh recording session waits
only for exceptional outstanding admission. F8, unavailable ownership or a
newer independent score edit retires unsettled inputs conservatively.
Already committed output is immutable. Bounded pending input, reservations
and exact press ownership do not imply retrospective sample-accurate audio
or physical MIDI-to-speaker latency guarantees.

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

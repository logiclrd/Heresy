# #94 — Recursive Data Pattern definition publication

Status: D0 design proposal, 2026-12-05. Base main c13128484201
(PR #98 merged). Owner approved concurrent generations on #94.
No runtime changes in D0. Decisions below define the proposed
contract; implementation slices qualify them before wider use.

## Reproduction and acceptance objective

Owner reproduced with Synth/default Envelope, Child arpeggiated
triad (OFF on all three channels at row 9), Parent starting Child
at base pitch row 0 and up a fourth row 12, plus a held independent
Parent channel 4 note. After auditioning row 0, leave Parent, edit
Child's middle note Volume to 00 without starting Child audition,
return to Parent and audition row 12. Current session plays old
triad; F8 and fresh audition plays root/fifth. Parent editor departure
does not stop manual playback. Ordinary child note entry may start a
new manual context and mask this problem. Owner explicitly wants
old and new invocations sounding concurrently, not session reset.

## D0 source audit

- MainWindow.TrySetEditorContent / PatternEditorControl.OnDetachedFromVisualTree:
  commit editor history and release held keyboard previews, not manual
  row playback. SongPlaybackTransport.AuditionPatternRowAsync reuses the
  request by document identity, Pattern/Sequence identity, manual preparation
  revision, input token and health. Pattern edits exempt that revision.
- SongDocument.MarkPatternNoteFieldsChanged / MarkDataPatternChanged
  currently identify a class of edit, not which Pattern changed.
  PatternGrid only tracks note bounds; PatternCell.SourceId, Volume and
  mutable Effects list lack complete dirty notifications. Do not treat
  NoteChanged or NoteEventBounds as an audio-content revision.
- DataPatternDefinition.CapturedRow already deep-copies selected cells;
  note/effect records are immutable authored values. Raw translation
  resolves memory only at delivery. Preserve this contract.
- PreparedRoslynIncrementalScriptSources privately clones the snapshot,
  precompiles Script Pattern/Sequence factories and requires exact prepared
  script object identity. It implements both invocation resolver and compiler.
  IncrementalRecursiveTimeline holds one resolver; AddInvocation captures
  a raw generator, EnterNextOrder resolves each future order, and TryStep
  resolves flattened StartNote through that shared resolver. A mutable
  overlay alone would leave old cursors with new descendants.
- PreparedIncrementalAudioSource carries one prefetched Emit/PendingEvent
  and possibly deferred step. Transform occurs at PCM event application,
  not necessarily generation. Its owner is Pattern cursor ID, not
  invocation frame ID; cancellation/retirement can remove owner before
  transform. DeliverManualRow offers an exact natural boundary before
  applying coincident events, otherwise drains due work then delivers
  early/parked row. Never reorder this arbitration for publication.
- PreparedIncrementalPlaybackFactory.CreatePrivateMixdownAwareSource
  Transform resolves direct private Pattern/Sequence and Instrument-selected
  recursive tone chains; CreatePrivateSound closes over scripts.CreateTimeline
  and AddRoot, with same factory retained for seek/replay. It must capture
  generation, not a mutable "latest" resolver. Prepared sound resolver has
  separate frozen object graph and caches; do not replace it wholesale.
- PlaybackSnapshotSoundResolver.PrepareDirectSourcesCore precompiles all
  Data Pattern parametric expressions. GetParametricEvaluator throws for
  an unprepared expression; newly edited expressions are a preexisting
  root capture hazard as well as a publication dependency. Never compile
  on PCM producer. FmSoundSourceReferences.Validate currently restricts
  Synth Source graphs to directly invocable Synth/Instrument/Sample leaves;
  do not add unsupported Pattern/Sequence-as-Synth-Source behavior in #94.
- LiveRecursiveSource.RowAction carries timing, occurrence and CapturedRow;
  FIFO spacing/cancellation precedes DeliverManualRow. Initial row also
  follows this route. BackgroundPlaybackController and lazy transport
  forward exact request identity.

## Semantic contract (proposed D0)

A generation is an immutable view of Data Pattern definitions within one
compatible prepared session, **not** a new PlaybackSession, voice generation,
ObjectId, scope, virtual-channel identity or script compilation generation.
The immutable prepared base contains all other object definitions and
cached sound/script resources. Only Data Pattern musical content changes
are published here; incompatible edits keep existing reset rules.

1. Each accepted manual root gesture captures its authored row AND the
   corresponding complete recursive definition view on the authoring
   side, before the asynchronous command gate. All recursive starts
   authored by that gesture (including Source recall, generated
   Instrument tone and Q starts using existing supported semantics)
   resolve in that view. The manual root itself is a persistent mutable
   musical cursor, not an ordinary pinned invocation; its next row
   can use a newer view. Root Sequence occurrence identity and frozen
   order list continue as today. No playback follow changes.
2. Every ordinary flattened or private invocation pins a view at birth.
   Its raw generator, future notes, future nested Sequence orders,
   descendants started later and private seek/replay factories all
   use that same view. Example: G1 Child later invokes Grandchild
   after G2 Grandchild edit; G1 Child still gets G1 Grandchild.
   G2 Child gets G2 Grandchild even if Child itself was not edited.
   A Sequence launched at G1 keeps G1 Pattern definitions for ALL
   future orders, repeated orders and order jumps. This transitive
   pinning avoids mixed versions inside one authored performance.
   This is a D0 design decision extending owner-approved same-Child
   concurrency; it may be reviewed before implementation.
3. Preserve old and new invocation scopes independently; shared
   musical clock, channel/effect memory, NNA, Off/Cut, global effects
   and flattening versus private PCM ownership remain exactly as
   existing semantics. "Frozen definition" does not freeze tempo
   or live enclosing Volume/Pitch/filter controls. No generation
   identifiers leak into saved songs or Source column.
4. Ordinary F6/Sequence/offline and legacy ad-hoc audition retain
   current snapshot contract. No publication on arbitrary editor
   mutation or into unrelated running playback. Root row/chord entry,
   early/exact/parked deliveries all use one payload.
5. Retired recursive-producer Q resurrection is out of scope. Existing
   recalled prepared PCM voices retain their own replay factory;
   do not re-resolve old replay from latest view. Cycle detection
   still keys ObjectId ancestry, not generation (cannot escape cycle
   detection by publishing a new generation of the same object).

## Representation and publication

Use a detached immutable Data Pattern content object, initially reusing
existing raw translator on private copied definition or captured row
storage (no public mutable PatternCell escape). Include dimensions,
note/source/volume, effect order and complete effect payload. Copy
only changed Pattern contents, share immutable values. Use a shallow
immutable mapping from ObjectId to detached definition for each distinct
catalog generation (base + replacements, no unbounded parent chain).
Unchanged generations/definitions share references. No cloning whole
SongDocument, recompiling unrelated scripts, decoding samples or
rebuilding FmSynthSound on a gesture. No per-frame lookup or generation
allocation; lookups at invocation/row/event boundaries only.

Track changed IDs / content versions at classified authoring edits,
not merely global AudioRevision. D1 must inventory all callers of
MarkPatternNoteFieldsChanged/MarkDataPatternChanged including paste,
resize, row shift, local Undo/Redo and direct API edits; preserve
conservative fallback for unclassified callers. No reliance on only
note-change notifications. Transaction rollback/document replacement
must not publish stale identities. Capture row and view from the same
authoring state before awaiting; rapid G1/G2/G3 gestures are distinct
even during cold preparation. Reuse cached detached definitions when
unchanged; a changed pattern may initially cost a bounded grid copy.
Avoid copying a standalone manual root grid just to deliver its
edited row if proven unreachable as recursive descendant under existing
cycle rules; do not assume this optimization for manual Sequence or
dynamic script references. Measure root edit cost; if necessary
introduce row-level structural sharing, not a whole-song clone.
No unbounded revision-history cache. No requirement to publish purely
visual metadata; no preparation reset on ordinary Data Pattern edits.

Parametric effects: prepare any newly referenced expression off producer
using immutable delegates keyed by expression text, retain old prepared
evaluators and diagnostics policy. Carry validated evaluator mapping
with the view/row (or equivalent immutable shared prepared cache), never
mutate producer-owned dictionary from authoring thread. Reuse existing
compiled delegates for unchanged text. Compile failures must not
partially publish a view or deliver stale row; preserve existing failure
reporting/cancellation contract. Root row expressions require this too.
D1/D2 design review must settle cache ownership and failure cases before
production publication, including cold request preparation.

Publish the view as part of the existing exact-request RowAction (not
a separate untimed "latest" command). At actual accepted delivery,
attach it to the root row's offer/delivery payload and pin to root-row
emissions. No mutable global resolver swapping around a call that may
also process coincident older child events. Keep old view on outgoing
row cleanup / pending event; exact boundary offer withdrawal must
not install the next row's view early. At invocation creation propagate
view explicitly; at emitted event carry view through deferred step and
PendingEvent so private Transform does not consult latest catalog or
retired owner table. Immutable view reference can be carried in event
metadata separate from persisted NoteCommand. Legacy APIs default to
frozen base; avoid widening all event structures unnecessarily until
implementation audit. Reject cross-request/epoch publications.
No independent generation ID reuse hazard; reference identity or
monotonic diagnostic counter scoped to session is sufficient.

Private factory receives pinned view when creating a recursive leaf,
captures it in CreateChildPlayback closure, creates child timeline with
same view and shared frozen script compiler. Each nested private
Transform receives event view; recursive tone selection uses existing
prepared Instrument definition and pitch selection but binds recursive
leaf to event view. Keep original ancestry/cycle semantics and shared
immutable assets. Do not cache private invocation state by object ID.
Fresh root row views apply equally to explicit mixdown and inferred
generated-virtual private recursion.

Lifetime: latest author-side view, queued row/offer/deferred/pending
event, active invocation, private voice and replay factory are the
only necessary reference owners. Retire as their existing owners
retire; no permanent generation registry, history list or per-frame
refcount scans. Cancellation/F8 and document replacement release queued
references and detach old session; do not reuse view across incompatible
preparation. Scope IDs remain as today. Track retained view counts in
tests using weak-reference or explicit ownership probes, not timing/GC
sensitive assertions about exact collection moment.

## Implementation slices and gates

D1 — authoring capture and preparation: detached content equivalence
and mutation isolation; edit identity/version tracking, cached changed
definitions, row+view pairing, expression compilation/failure contract.
Tests across edit classes, resize, Undo/Redo, script cache sharing,
unchanged capture identity and bounded copy counts. No new user behavior.

D2 — Core timeline generation propagation: pinned invocation views and
manual row/offer generation, future nested orders, old/new concurrently,
deferred event metadata and cancellation. Deterministic event traces;
ordinary frozen timeline unchanged. Include transitive Grandchild and
Sequence-order cases, rapid same-frame input and outgoing row cleanup.

D3 — private PCM and Instrument integration: carry exact view into
Transform, selected Data/Script Instrument recursive tone, explicit
mixdown and generated virtual recursion. Seek/replay old voice after
publication must match original reference PCM, block partitions and
retirement. Preserve #93 Off/Fade/Cut and private clock rules.

D4 — transport/editor publication: exact request FIFO, initial cold
snapshot, timestamp spacing/cancellation, incompatible revision reset,
rapid edits during preparation, F8 and document replacement. Production
factory and controller end-to-end tests; no full-song clone per gesture.
Compare independent untouched channel PCM, generation/voice lifetime,
Q supported paths, global effects and root Sequence occurrence behavior.

D5 — allocation and desktop qualification: preserve #98 zero steady-state
fixture, add quiet warmed manual and active recursive path checks where
existing paths permit; do not claim all eventful recursion is already
allocation free. Profile before/after unchanged input and edited pattern
capture, no new per-frame heap work. CI green on exact head before
physical acceptance and merge. No timing thresholds on shared CI.

Desktop acceptance matrix:
- Repeat owner's confirmed Parent/Child triad mute; independent channel 4
  sustains continuously, new Child omits middle third without F8.
- Lengthen Child so future audible notes occur after editor transition;
  start Child G1 in Parent ch1, edit future note(s) in Child, return
  and start same Child G2 in Parent ch2. Distinguish by pitch/pan and
  listen to both; G1 plays original future notes, G2 revised future notes.
  Avoid child note entry/audition during edit; use Volume/effect edits.
- Nested Sequence with a later Child occurrence: running old Sequence
  must use old definition in later order, new Sequence uses edited one.
- Instrument-bound private Child, repeat simultaneous old/new and
  seek/replay using deterministic test oracle; F8 removes both.
- Root note entry/chord, 4/8 effect memory, early/exact row timing and
  other channels remain continuous; ordinary frozen F6/offline unchanged.

D0 explicitly leaves implementation open: concrete detached representation,
revision API migration and prepared evaluator ownership need D1 review.
Do not merge design alone; issue #94 remains open until qualified.

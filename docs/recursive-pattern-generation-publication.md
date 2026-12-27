# #94 — Recursive Data Pattern definition publication

Status: D0–D5 implementation and owner desktop qualification complete.
PR #99 remains draft; final exact-head CI and explicit merge approval
are required. The chronological log below records implementation slices
and superseded proposals. See playback-snapshots.md and
continuous-pattern-audition.md for the current contract. M5c supersedes
this historical arc's restriction on ordinary realtime F6/Sequence
publication: ordinary automatic roots and recording now acquire future
rows from the latest eligible complete compatible prepared catalog.
Offline/export and transitive birth revision pins remain frozen.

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

A generation is a complete logical immutable **song revision**, not
a per-Pattern dependency closure, a new PlaybackSession, voice generation,
ObjectId, scope, virtual-channel identity or script compilation generation.
Every definition lookup originating from an invocation is relative to its
pinned revision. The authoring side has a current HEAD; an edit commits a
new logical revision while earlier revisions remain available to their
owners. No dependency/reachability analysis or pre-resolution of possible
recursive references is required, including dynamic Script selections.

The initial publication scope of #94 remains Data Pattern musical content
within one compatible prepared session. Other object definitions and
prepared resources are shared unchanged from that session's frozen base.
The representation must admit broader song revisions later without
requiring a dependency graph, but #94 does not make arbitrary edits
publication-compatible. Existing incompatible-edit reset policy, ordinary
frozen playback, and explicit Synth live-parameter semantics remain intact.
Authoring history and document revisions are separate from live playback
revision ownership; visual-only edits need not create a playback revision.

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

Use copy-on-edit object revisions and song catalog revisions. An
object owns a strong, initially-null, forward Superseder reference;
editing creates a new detached immutable value and commits a successor
on the authoring thread. A song revision owns a complete catalog of
pinned object revision references and immutable song-level metadata.
The song itself has a forward Superseder. Authoring requests HEAD with
songHead = songHead.AdvanceToHead(): follow existing song successors,
scan current catalog members for their object HEADs, and only if any
changed, shallow-copy the map once and publish a new song successor.
An unchanged advance returns the same reference without allocating.
Taking a snapshot of already-current HEAD requires only a reference
assignment. Membership/metadata edits explicitly supersede the song;
add/remove cannot be inferred from object links. No dependency analysis,
whole-song serialization/deserialization, script recompile or PCM copy
on unchanged snapshots. A definition lookup reads its pinned value
directly and never follows superseders.

Only authoring code may mutate the superseder links or advance HEAD,
between completed transactions. Stale edit attempts must not fork a
chain; Undo/Redo creates new forward revisions, not reversed links.
Capture row and revision from one authoring state before awaiting;
rapid gestures keep their exact revisions. Actual authoring migration
must ensure complete immutability of nested grids/cells/effect lists,
tree metadata and every object payload; do not wrap mutable SongObject
instances and claim they are immutable. Fine-grained Pattern copy-on-write
may be needed for frequent note entry, qualify cost independently.
D1b audits classified edits, transaction/rollback, current mutable
snapshot consumers and revision metadata. No root reachability shortcuts.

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

## Revision ownership and reclamation

Owner clarification: references from playback into song data are
one-way. SongObject references to other song objects remain ObjectIds
resolved against the pinned catalog, not ownership links from data
back into playback. A song may contain recursive Source relationships;
these do not create revision-owner reference cycles. Existing musical
cycle/depth checks still apply independently.

Use ordinary managed references, not explicit reference counts.
HEAD, queued gestures/offers, pending events, running invocations and
private replay factories own references for their actual lifetimes.
Forward superseder chains intentionally retain intermediate values
while an old root remains reachable. No backward links, registry or
history list. Ordinary editor history must not accidentally pin an
unbounded chain; persistent manual sessions can outlive audible notes.
Immutable Sample PCM/resources are shared across parameter-only edits.
Accept temporary intermediate retention as a deliberate simplicity
trade-off; revisit if measured workloads demonstrate a problem.

Opportunistic path halving on authoring HEAD traversal: if a visited
node's successor has a successor, replace its link with that successor
and continue. This does not change pinned content or introduce backward
links. Dormant playback snapshots are not traversed or compressed.
No work in render/lookup loops, no separate maintenance scan, no
reference-count manipulation. Explicitly test forward links, no stale
fork, old catalog lookup, sharing and unchanged-path allocation.

## Implementation slices and gates

D1a — standalone revision/catalog primitives, forward supersession,
path halving and deterministic Core tests. D1b — authoring capture and preparation: detached content equivalence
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

D1a establishes ObjectRevision<T> and SongRevision<TDefinition,TMetadata>.
Payload immutability is a contract, not enforced by generic wrappers.
D1b must establish concrete immutable production payloads, migrate edits
and settle prepared evaluator ownership. Existing SongDocumentSnapshot
remains unchanged; D1a does not yet fix #94.
Do not merge design alone; issue #94 remains open until qualified.

### D1a qualification

Tests cover unchanged HEAD identity and zero allocations, multiple object
edits before song advance, shared unchanged definitions, one-link path
halving on both levels, exact old lookup, membership/metadata edits,
rejected stale forks and invalid membership without partial publication.
Core code only; no desktop acceptance test yet. D0 CI #47592030430 passed.
D1a exact-head CI pending; no local build performed.

### D1b1 — detached Data Pattern content and row-level sharing

FrozenContent is a nested immutable payload of DataPatternDefinition,
with complete ID/name/colour/dimensions/highlights and private sparse
rows of detached cells (built-in note/effect records are immutable).
CaptureFrozenContent(previous) is a transitional author-side adapter:
compare live grid values, allocate changed cells/rows and reference
array only when necessary, share unchanged rows and cells, return same
payload for equal content. Width changes rebuild rows; height changes
preserve overlapping rows where equal. WithCell is true copy-on-edit
of one row and the row-reference array, without scanning the grid;
its caller-supplied mutable cell is copied, and equal edits return this.
FrozenContent implements replayable raw generator via existing
translator, not a materialized mutable Pattern or per-cell copying
on producer. Existing mutable translation/captured row paths unchanged.
D1b1 tests compare exact raw event order, command values and silent
cooperation for immediate/deferred Source modes, mutation isolation,
resize, metadata, object revision integration and unchanged-capture
allocations. No production editor/transport use yet. Transitional
capture compares the full grid: O(rows*channels), zero allocations when
unchanged; do not confuse it with O(1) snapshot pinning once HEAD is
current. Next D1b2 audit editor commit points and build author-side
publication, avoid full-grid comparison for single cell edits where
possible; other object types and song metadata still need immutable
representations or bounded prepared-base bridge. D1a CI was running
at start; D1b1 exact-head CI pending, no local build/desktop test.

### D1b2a — real authoring commit points and lazy per-object revision HEAD

SongDocument.CaptureDataPatternRevision validates attachment and captures
an immutable Pattern revision on the authoring thread, outside transactions.
Each mutable DataPatternDefinition caches only its latest revision;
frozen values never reference the mutable editor object. Unchanged
captures are constant-time (document ID lookup, cached reference) with
no allocation. MarkPatternNoteFieldsChanged / MarkDataPatternChanged
overloads record precise single-cell or whole-Pattern changes while
preserving existing document/audio/preparation revision semantics.
PatternDocumentEditor routes note, Source, Volume, masked entry and
clear-note/effect edits through precise markers; row shift and layout
through whole-Pattern markers. Legacy unspecified markers (including
effect/clipboard operations, local history replay, imports, metadata)
invalidate already-captured Patterns conservatively, even for visual-only
changes. No work is done to capture until the authoring caller asks.

Multiple committed edits of one cell coalesce until a revision is needed.
One dirty address uses WithCell without a grid scan; multiple addresses
or broader edits compare the affected grid once and share unchanged
contents. Generic markers may refresh all cached Patterns; no cache
exists in new documents until first capture. The mutable editor remains
the source of truth during migration. Direct API mutations must still
issue the existing document change notification; capturing inside
Changed callbacks / incomplete transactions is not supported.
Grid membership counts detect mutable cells shared across addresses
or Patterns; precise editor operations fall back to broad invalidation
when mutating an aliased cell. No change to NoteChanged bounds behavior.
Undo replay captures a new forward revision, never rewinds a link.

Tests exercise real editor operations, unchanged-capture allocation,
coalesced precise/multi-cell edits, generic effect changes, layout and
history restore, metadata and removal, cross-Pattern mutable aliasing.
D1b1 CI was still running at start; D1b2a exact-head CI pending.
No local build, no desktop-visible behavior and no renderer integration.
Next D1b2b: connect these object HEADs into a complete logical song
revision (initial prepared base for non-Pattern types), with atomic
capture of row + view and expression preparation, then D2 timeline.

### D1b2b — compatible song HEAD and atomic row capture

D1b2a CI #47594839032 passed. SongDocument owns an author-side
ManualCatalog HEAD (SongRevision<FrozenContent, ManualSongRevisionBase>)
and an author-only membership identity map. The complete logical
playback view is every pinned Data Pattern plus one private detached
non-Pattern base. No dependency closure or live SongObject references.
The base offers an independent cold-preparation copy only; its Data
Pattern contents are not authoritative. This is a migration bridge,
not general immutable SongDocument replacement. Non-Pattern audio
edits, membership/identity changes and root Sequence changes start
a separate compatibility base, not a cross-epoch superseder.
Visual metadata outside Data Patterns still uses the frozen base.

CaptureManualSongRevision synchronously captures object HEADs and
advances the song once. Unchanged compatible capture scans object
references, returns the same root, allocates nothing. Changed
compatible capture never serializes/clones the whole song.
CaptureManualPatternRow pairs the exact revision with a row from
its frozen content. Supplied chord captures preserve their mask
and must match every included frozen cell and dimensions. Sequence
occurrence validation uses the pinned base. D4 will capture the pair
before the transport async gate; no queue changes yet.

PreparedManualSongRevision builds immutable expression maps off
producer. Same revision returns same prepared object; compatible
previous view shares unchanged Pattern inventories and delegates by
expression text. Failure produces no prepared view; old remains usable.
No permanent compilation registry; removed expressions are kept only
by views needing them. D3/D4 must integrate these delegates, avoid
redundant cold compilation, report failure and enforce ordered
cancellation. Existing producer/factory paths unchanged.

Tests cover old/new row and catalog consistency, exact chord masks
and rejection of stale captures, incompatible membership/Sequence
edits, independent cold copies, unchanged-capture allocations and
expression reuse/failure isolation. Exact-head CI pending; no local
build or desktop test. Next D2: pinned flattened invocation ownership
and pending event metadata.

### D2a — pinned ordinary recursive invocation frames

D1b2b CI #47595744875 passed. IncrementalRecursiveTimeline.AddRoot
now optionally accepts an exact ManualCatalog. Its Invocation frames
own that revision; ordinary flattened children and future Sequence
orders inherit it. Object kind/identity and Script compilation still
use the prepared resolver from the compatible base; Data Pattern
raw generation and row count use pinned FrozenContent. No authoring
HEAD traversal or new per-frame work. Different base epochs are
rejected on one timeline. Caller must supply a resolver/compiler
prepared from the corresponding base. Legacy roots retain prior
semantics (null revision). The emitted event carries the revision
reference even if the invocation later retires.

Deterministic tests exercise overlapping roots whose Child invokes
Grandchild only after an edit, future Sequence orders (including
changed Pattern dimensions), old/new event revision identity, and
subtree cancellation. This slice is an opt-in Core entry point;
manual root delivery, exact boundary offers/outgoing cleanup,
deferred/pending event transfer and private PCM are not yet wired.
Next D2b: associate revision with the accepted manual row rather than
globally modifying the root frame before coincident work. D2a
exact-head CI pending; no local build or desktop qualification.

### D2b1 — revision-aware manual row scheduling

Opt-in AddManualRoot/AddManualSequenceRoot accept the compatible revision;
the manual frame itself does not retain an invocation-wide content pin.
Manual row validation/delivery/offer take the exact CapturedRow and
revision together, validate pinned cell contents/dimensions and base
identity, reject mixed legacy/version-aware input. The cursor owns
incoming revision in the early-replacement or natural-boundary offer
tuple, not the currently executing row. DeliverRow installs it only
after prior cleanup; FinishRow clears the active row pin when parked.
Withdrawal discards only the offer. Emitted raw, timing, retrigger,
repeat and cleanup events retain active row revision. Deferred wall
notes capture revision when queued, not when delivered; queued timing
events capture the active cursor revision when created. Recursive
coordinator uses event revision (ordinary frames fall back to their
pinned view), passes it explicitly to newly started children. Existing
children are unchanged. Legacy null revision path stays supported.
No changes yet to PreparedIncrementalAudioSource event transfer or
factory/transport. Timing-only synthesized cross-tempo commands can
have no row revision when owner already parked; these do not initiate
recursive starts. Tests exercise early/natural boundary, coincident old
child output, withdrawn offer, mismatched captured row and cancellation.
D2a CI still running at start; D2b1 CI pending, no local build or
desktop qualification. Next audit pending/deferred playback event
transfer and private replay preparation.

### D2b2 — revision transfer across renderer lookahead

PreparedIncrementalAudioSource now forwards revision on manual row
validation, natural-boundary offer and fallback delivery. The deferred
timeline step already owns its revision; PendingEvent now retains that
pin when converting the Emit to a frame deadline. An optional
revision-aware event transform receives the exact pin at application
rather than consulting the current song or invocation. Legacy transforms
retain their existing signature; specifying both is rejected. Direct
live events have no authored row revision. Cancellation/stop paths
discard pending/deferred events as before; Dispose clears both slots.
No new per-sample work; one reference in the existing pending record.

Tests cover ordinary lookahead, editor boundary deferral/resumption,
cancellation and manual row delivery at the source boundary. Tests
observe transform inputs, not actual recursive PCM; private mixdown
creation/replay and expression evaluator integration are D3. Production
factory remains on legacy transform until D3; controller/transport
remain unchanged. D2a CI canceled by superseding commit; D2b1 CI running
at start. Exact-head CI pending, no local build or desktop qualification.

### D3a — private recursive voice and replay revision binding

PreparedIncrementalPlaybackFactory now offers opt-in CreateRevisionAware
for manual Pattern/Sequence plans built from the matching privately
detached compatible base. Existing Create/CreateAdHoc semantics are
unchanged. The production recursive transform receives the event pin.
CreatePrivateSound closes over that revision in CreateChildPlayback,
which passes it to AddRoot for both initial and reconstructed private
timelines. ResolveTone carries the pin through selected nested
Instrument/Script Instrument branches into the private leaf. The
existing cycle checks, private clock/pitch, lifecycle tracking and
bound voice/replay factory remain unchanged. Every subsequently emitted
private descendant event inherits its own pinned revision.

Tests exercise simultaneous old/new private sources, direct mixdown and
Instrument-selected tone, future notes and backward source seek using
deterministic PCM. New expression-map selection is deliberately not
wired yet: D3b must supply the exact prepared map, avoid compiling
obsolete base Pattern expressions, and qualify changed expression
PCM. Do not activate the revision-aware entry point in transport
until that work is complete. D2b2 CI still running at start; D3a
exact-head CI pending; no local build or desktop qualification.

### D3b — immutable evaluator publication and revision-aware binding

D3a CI #47597133000 built and ran the suites. Two new private replay
cases failed only at the rewind assertion: SetSourceFrameOffset(0)
does not reset elapsed playhead time. Correct the fixture to use
IPlaybackSeekableSound.SeekFrame(..., absolute zero); do not change
production seek semantics. Earlier overlap assertions passed.

SongRevision now owns one optional write-once derived preparation
resource (typed access, volatile read, compare-exchange publication).
PreparedManualSongRevision attaches only a fully prepared immutable
map; failed preparation leaves its slot empty. Successors start with
an empty slot. No registry, predecessor reference, or map mutation
during playback; the pin itself keeps its resources alive. Repeated
preparation of the same revision returns the published resource.
Compatible new preparation reuses unchanged inventories and delegates
by text, with optional expression progress notification during compile.

CreateRevisionAware prepares the initial revision on its caller and
skips the legacy detached-base Pattern expression scan. Transform
selects the exact event revision's prepared evaluator, including
inside private child/replay timelines. A missing revision preparation
is an error, never a fallback to base or HEAD. Legacy unversioned
plans retain their current expression preparation behavior. D4 must
prepare each captured revision before enqueueing, in gesture order,
without blocking the PCM worker or consulting authoring state after
the capture. Transport is not switched yet.

Tests extend direct/Instrument overlapping PCM and absolute replay
to revised expression text; verify stale invalid expressions in the
base do not prevent valid current revision playback; assert published
preparation reuse and failure isolation. Exact-head CI pending; no
local build or desktop qualification.

### D4a — production manual transport publication

D3b CI #47601540788 passed, including corrected rewind and expression
PCM tests. SongPlaybackTransport now captures ManualPatternRowCapture
(row, exact revision, occurrence/mask) synchronously before its gate.
Initial request is created from the captured detached base, not the
live document after awaiting. Revision-aware request and output interface
carry the exact gesture through controller request identity and FIFO
RowAction. The initial row uses the same enqueue path before device
attachment. Old low-level unversioned APIs remain for legacy callers.
No separate revision publication message, no producer preparation.

Compatible existing owner requires same base identity and old request
compatibility checks. Later revisions prepare on a background task
inside the serialized transport gate; reuse last prepared map, publish
progress through the existing reporter, skip already prepared maps.
Recheck cancellation and incompatible revision after preparation.
Enqueue rejects missing preparation, wrong epoch/root/occurrence and
unversioned rows in a version-aware request. Failure preserves existing
session retirement/cancellation policy, no stale fallback row. Initial
cold preparation uses revision-aware factory and its existing progress
callbacks. Snapshot counters describe the detached base; the immutable
Pattern catalog is authoritative for each gesture. The exact installed
request retains its initial gesture for session identity/diagnostics;
this can retain its forward chain until the session retires. Review
retention in D5. No full song cloning per compatible gesture.

Tests extend cold gated edits to check nested Pattern pins, expression
failure retirement, and actual request FIFO PCM for both flattened and
private Child, rejecting unprepared delivery and ignoring later unqueued
edits. Existing controller/legacy request paths unchanged. Production
4/8 and note/chord audition now use revision-aware transport. D4a
exact-head CI pending; no local build or desktop qualification.
Next verify CI and qualify actual editor paths/diagnostics, then D5
allocation and desktop regression tests.

### D4b — editor callback qualification

D4a exact-head CI #47694582737 passed (Release build/test and Linux
ARM64 codec validation). Audited PatternEditorControl 4/8 and entered
note/chord paths: each callback runs synchronously before its first
await, after the authored edit completes. Cursor/Skip/focus changes
precede the acknowledgement; MainWindow invokes the manual transport
directly, and LazySongPlaybackTransport forwards synchronously.
Pattern editor leaving commits pending volume/title and flushes
history; no explicit stop is part of switching editors. Local Undo
and Redo restore via existing change notification and do not rewind
the revision chain. No production editor changes required by this audit.

Extended existing headless Avalonia keydown tests to capture exact
ManualPatternRowCapture at the same callback boundary as production:
4/8 with a changed Child while both acknowledgements are pending;
note entry and chord masks in a repeated Sequence occurrence, comparing
pre-entry/first/second immutable views. The focused keyboard Undo/Redo
test captures each revision and checks forward supersession, unchanged
pinned events and compatibility base identity. Transport and renderer
are independently covered by D4a, not instantiated by these editor tests.

D4b exact-head CI pending; no local desktop or hardware audio result.
Next D5a: measure revision capture/preparation and steady producer
allocation; audit initial-request retention and cold-base lifetime.
Then D5b physical acceptance, including Issue #94 original repro,
old/new overlapping flattened and private sources, future child notes,
F8, seek/retrigger, chord masks, Undo/Redo and preparation failures.
Do not mark issue closed or PR ready until qualification is complete.

### D5a1 — revision lifetime and measurement fixtures

D4b CI was still running at start. Lifetime audit found two unnecessary
roots: the factory diagnostics map retained the disposed manual request
and live source until another request was created, and the authoring
base/membership cache retained obsolete objects until the next capture.
Manual source Dispose now removes its exact map entry and clears its
queued/pending actions; obsolete disposal cannot remove a replacement.
No change to ordinary F6 natural-completion diagnostics. Incompatible
authoring changes drop the base and membership references at change
notification, even when no further gesture occurs. Existing playback
pins remain valid. Tests check the actual ownership slots and factory
lookup, without depending on GC scheduling or WeakReference timing.
During active manual playback the installed initial request still
intentionally retains its first gesture and forward chain. This is
the accepted forward-link tradeoff, not an unbounded global registry;
the complete authoring model remains a future migration. Cold base
snapshot clones are still present during initial preparation only.

Measurement fixtures: 32 Patterns x 64/1024 rows x 8 channels, sparse
notes and one unchanged parametric expression, 64 warmed single-cell
edit/capture/prepare iterations. Report capture and preparation bytes
and time separately; no timing assertion. Require same delegate/base
and zero allocations for 1024 warmed unchanged HEAD + prepared-map
acquisitions. This does not include UI history or controller Task
overhead. Producer profile: 48 kHz mono 256-frame blocks, 256 warmup,
32 measured, parked manual idle/direct/private sustained sample.
Report allocation and timing, assert finite non-silent held PCM and
zero warmed idle/direct allocation; private retirement paths are
measurement-only (known existing allocation sites). No device
latency claim. CI is the first execution; no local .NET or hardware
measurements. Use Release and normal verbosity test logger:
dotnet test Heresy.Tests.Playback -c Release --filter
"FullyQualifiedName~ProfileCompatibleRevisionCaptureAndPreparation|FullyQualifiedName~ProfileRevisionAwareManualProducer"
--logger "console;verbosity=normal"
(on one command line). D5a1 exact-head CI pending. Next examine
actual measurements and failures, then physical acceptance.

### D5a1 fixture correction

CI #47762018708 failed only ProfileRevisionAwareManualProducer("private"),
as did the user's local run. The fixture used AddPatternWithNote, which
creates a one-row private Pattern. Its natural EndInput releases the
bare Sample at 120 ms, long before the 65,536-frame (1.365 s) warmup.
Extend the private Pattern to 64 rows (7.68 s at default timing);
the 8 s Sample and Pattern both outlast the full 73,728-frame (1.536 s)
warmup/measurement interval. Require nonzero peak in EVERY measured
held block, not merely one block. No production playback change or
relaxation of the allocation/silence assertions.

Initial CI measurements (not device or user hardware measurements):
idle 0 B/32 blocks, median 0.002 ms; direct 0 B/32 blocks, median
0.020 ms. Discard silent private data. Authoring 32 Patterns x 8
channels: 64 rows capture 2272 B/gesture, 5.20 us; preparation 3264
B/gesture, 8.51 us; 1024 rows capture 9952 B/gesture, 6.52 us;
preparation 3264 B/gesture, 19.04 us. Both unchanged HEAD + preparation
acquisition runs allocated zero bytes across 1024 repetitions
(3.51 / 3.25 us per acquisition respectively). Timing observations
only, no device or UI-history performance claim. Corrected private
fixture CI pending.

### D5a qualification result (2026-12-07)

Corrected fixture commit 17d84885c5f8 passed exact-head CI
#47762638655, including both Release and Linux ARM64 jobs.
User independently ran the filtered Release profile: all five
tests passed. Duplicate logger lines counted once.

User workstation, 32 Patterns x 8 channels, unchanged expression:
| Rows | Capture B/gesture | Capture us | Prepare B/gesture | Prepare us | Unchanged B/1024 | Unchanged us |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 64 | 2272 | 9.01 | 3264 | 8.05 | 0 | 6.99 |
| 1024 | 9952 | 8.19 | 3264 | 13.75 | 0 | 8.33 |

User producer, 48 kHz mono, 256 frames, 256 warmup, 32 measured:
| Shape | Total B | B/block | Median ms | Max ms | Peak / min block peak |
| --- | ---: | ---: | ---: | ---: | --- |
| Idle | 0 | 0 | .010 | .017 | 0 / 0 |
| Direct | 0 | 0 | .076 | .117 | .25 / .25 |
| Private | 12624 | 394.5 | .242 | .259 | .25 / .25 |

Corrected CI independently measured exactly the same allocations,
and nonzero held PCM in every direct/private block. CI medians
idle .001 ms, direct .015 ms, private .077 ms. Capture/preparation
5.44/6.52 us (64 rows), 6.02/13.66 us (1024 rows);
unchanged HEAD 3.74/3.54 us. No real-time threshold assertions.

Authoring allocations scale as expected for the row reference array
(960 additional rows * 8 bytes = 7680 bytes); the measured combined
capture/preparation time is 17.06/21.94 us on the user's workstation.
These are not whole-editor or hardware audio latency measurements.
Private allocation ~74 kB/s at this block size is a follow-up profiling
target, not attributed to revision propagation without a comparative
baseline. No reason to replace the current data structure based on
these measurements. D5a passed; desktop qualification remains.

### D5b desktop acceptance

Use Release, existing audio configuration, no F8 or audition of a
different root between the specified old/new gestures. Stop between
independent cases. Save a disposable test song if convenient.

D5-B1: original #94 repro. Child arpeggiates a triad on three
channels; explicit OFF on all at row 9. Parent invokes Child at
row 0 and a fourth higher at row 12; an unrelated long sustained
note in another Parent channel keeps the audition active.
8 on Parent row 0; switch to Child and change middle note volume
to 00 without auditioning Child; return to Parent and 8 row 12.
Hear root/fifth only for the new Child, with unrelated audio
uninterrupted. F8 and repeat row 12: same edited triad.

D5-B2: overlapping flattened invocations. Use slow tempo and a
long Child with a clearly audible later note (e.g. a delayed third
or distinct pitch) far enough in the future for editor switching.
Parent channel A starts Child, edit future Child note before it
sounds, return and start Child on B using 4 or 8. Existing A
plays its original future note, B plays the edited note; neither
restarts the unrelated sustained voice. Prefer distinct parent
pitches to distinguish A/B. Repeat with a Child invoking a
Grandchild later, editing the Grandchild instead of the Child.

D5-B3: repeat B2 with explicit private mixdown and then with a
Data/Script Instrument tone selecting the Child. Old and new
private voices retain their respective revisions. If using a seek
or retrigger effect, rewind the original private voice without
starting a fresh authored note: old contents replay; newer voice
unaffected. Actual source seek/replay already covered by D3 PCM
tests; report if desktop controls make this impractical.

D5-B4: edit a Child, audition from Parent, Undo/Redo in Child
(without auditioning there), return to Parent for each new start.
Use Child editor's local history without closing/reopening between
the edit and Undo where necessary; alternatively use a self-contained
Parent edit and audition between Undo/Redo. Old invocation remains
unchanged; new starts reflect latest committed state. Verify note
entry and chord masks, 4 vs 8 and Skip, including repeated Sequence
occurrence if available.

D5-B5: use a valid parametric effect in a Child, change the
expression while old Child runs; next Parent start uses new
expression and old voice retains original one. Invalid expression
if editor permits committing it: report error and retire session,
not deliver stale row; correct it and resume. F8 during cold
preparation must prevent queued input from reviving playback.
Ordinary F6/offline playback uses newly authored song; check
incompatible sound/Sequence edit still follows existing reset policy.
No new underruns or UI lag in normal rapid note entry (Release).
Desktop results pending, do not merge until user approval.

Desktop qualification log (2026-12-07):

- D5-B1: PASS (user reported original #94 reproduction passed).
- D5-B2a: PASS (user reported overlapping flattened Child invocations
  passed as specified: edit the delayed middle note's Volume to 00
  before it sounds, then start a second Child an octave higher on a
  nonoverlapping channel span, without F8. Acceptance covers old/new
  future notes and concurrent invocation continuity). No additional
  listening observations were reported.
- D5-B2b: PASS (2026-12-08, user reported all specified tests passed).
  Child unchanged; Grandchild edited before either invocation began.
  The older Child subsequently played the original Grandchild's E-4,
  the newer Child's E-5 was silent, both G notes played, invocations
  completed normally, and fresh audition after F8 used the revised
  definition. The user confirmed all seven acceptance checklist items.
  This is the desktop counterpart of the D2a future-descendant test.
- D5-B3a–c: PASS (owner reported all six explicit mixdown, Data
  Instrument and Script Instrument direct/transitive revision tests
  passed as specified).
- D5-B3d: retained private voice replay PASS within #94 scope, based
  on owner's report that all tests passed except Q01 resurrection
  after expiration. Owner observed Q01 retriggers while the private
  voice is still playing, but cannot resurrect it after either
  natural completion or CUT. The desktop checklist marked this
  broader case FAIL; distinguish the live retained replay acceptance
  from the explicitly excluded retired-producer resurrection.
  The clock glyph on Q01 is the expected ReplayRequired seek advisory.
  Retired recursive producer recall was explicitly excluded in the
  S5c terminal recall contract (continuous-pattern-audition.md) and
  this issue's revision design. Treat the observed limitation as
  separate follow-up work, not a demonstrated #94 regression.
  A future restart contract must retain bounded immutable onset
  information and appropriate revision ownership without reviving
  disposed producers. No production change for this observation.
- D5-B4a–f: PASS (owner explicitly confirmed all six desktop cases):
  Undo, Redo, 4/8 revision acquisition and channel masks, note
  entry and Skip, atomic chord entry, and repeated Data Sequence
  occurrences. No additional observations reported.
- D5-B5a–g: owner reports all tests passed following the dialog layout
  correction. Release responsiveness qualification has a caveat:
  occasional minor audible stuttering/scratchiness under CPU-intensive
  work (e.g. opening a new Pattern editor during playback), without an
  increase in the detected underrun counter. No attribution to revision
  publication, SDL or a specific scheduling layer is established.
  Track separately as an audio continuity investigation in docs/todo.md.
  Additional dialog polish requested; final CI and review still pending.

### D5-B5 preflight — parametric dialog layout correction

Owner reported that the native Parametric expression insertion dialog
clips its inputs at the right edge, blocking B5a–d. The long expression
guidance was in the shared Auto-sized label column. Place that guidance
and its input on separate full-width rows, keep short scalar fields in
two columns, stretch parametric inputs, provide modest additional dialog
space and wrap diagnostic text. Applies to creation and editing; other
effect form dimensions and effect semantics are unchanged. Added headless
layout coverage at configured client size for both modes and switching
types. No physical retest or local build yet; CI and owner validation
remain pending. D5-B5 qualification remains open.

### D5-B5 follow-up — duration formatting and code font

Owner confirmed the corrected layout permits all B5 tests, and requested
shorter Wall duration text (default G17 displayed 0.10000000000000001)
and a monospace expression editor. Use the existing Script Envelope
seconds-field shortest-round-trip R format in the current editor culture,
without changing parsing or persisted duration semantics. Apply the
shared ScriptEditorFonts policy only to the parametric expression input.
Add culture/default and fractional-tick round-trip regressions and
assert the expression font follows the shared policy in both modes.
Layout CI #48189769700 failed to compile the new test because it lacked
Heresy.Core.Sequencing for ParametricEffectParameter; add that import.
No playback changes in this slice. Exact-head CI pending; owner UI
polish retest and final review remain. No claim of artifact-free audio
under CPU contention; investigate separately from #94.

### Final desktop acceptance and CI fixture correction

Owner confirmed Wall duration formatting and expression font pass.
All D5 desktop cases are accepted within scope. CI #48193571276 failed
only the new dialog font assertion: headless font discovery found no
usable fixed-width family, and the fixture compared a detached default
TextBox with an attached themed TextBox. Compare to the actual selected
family if available, otherwise the attached duration input's theme font.
Geometry assertions and formatting/tick tests are unchanged. This is a
test-only correction, not a production font-policy change.

Owner additionally clarified that the audible scratchiness is believed
pre-existing, noticed during the unusually frequent editor transitions
with sustained notes. OBS captured the interruptions; Audacity waveform
screenshot shows short coincident dips/gaps in both stereo channels.
Owner estimates a few milliseconds per interruption; no audio file or
sample/time scale was supplied for independent measurement. Separate
continuous AAC high-frequency artifacts on the supersaw were also heard.
Do not conflate compression distortion with the short interruptions or
infer a proven backend/SDL/producer cause. No counter increase reported.
Record as separate follow-up; see TODO. No further playback changes.

Final reconciliation: remove completed #94 and #97 TODO entries, retain
retired recursive Q recall and audio continuity as separate actionable
work, update the snapshot and continuous-audition current contracts and
index. Final exact-head CI pending. No merge authorization yet.

### Final CI layout fixture correction

CI #48195420529 passed the font fallback comparison but failed the
geometry assertion on the second Parametric creation selection: the
form retained its previous width, yet all four newly created controls
still reported zero width/height. The direct same-size Measure/Arrange
of the already-attached root was not sufficient to flush queued layout
invalidation after replacing children. Drain the UI dispatcher, invalidate
form/root layout, and use the window's UpdateLayout with actual client
size. Preserve every geometry, font, mode-switch and field-size assertion.
No production changes; physical qualification remains valid. Exact-head
CI pending; no merge authorization.

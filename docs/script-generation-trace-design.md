# Script Pattern generation trace — discovery and design (#68)

Status: design slice, not implemented. Owner UI/instrumentation decisions in
[issue #68](https://github.com/logiclrd/Heresy/issues/68) are authoritative.
Source audit at main `1224757b9ffaf88bca9dafa382aaba886aeb686f` (merged #74;
4,803 pre-merge tests). Implementation choices below are proposals to be
verified by focused prototypes; do not weaken the owner contracts to make a
prototype pass.

## 1. Purpose and non-goals

Explicit Generation Trace action in Script Pattern editor runs a diagnostic
invocation of the current authored Pattern, without playing anything. Inspect
emitted commands in execution order, sorted row order, or grouped channel order;
show partial emissions even if generation fails. Relaxed playback remains
transactional; diagnostic traces are never published to playback, even on
success. Do not trace recursive expansion, wall-clock scheduling, PCM, child
Pattern invocations, or ongoing F6 playback in this first feature. The trace
describes this Pattern's raw generation, not the eventual song schedule.
Support strict and relaxed modes, with their actual compiler restrictions.

Three compilation variants: ordinary, existing F6 callsite, and new diagnostic.
No additional generated instructions, runtime trace checks, bookkeeping fields
requiring initialization, allocations, or event metadata on ordinary or F6
paths. No tracing state on NoteEvent, PlaybackSession or device/PCM threads.
No new public authored APIs. Keep trace-specific generated code and cache
identity separate, including any prepared-program cache; don't globally
enable diagnostics or route normal preparation through a trace receiver.

## 2. Verified source touchpoints

- `Heresy.Scripting/Compilation/ScriptCompiler.cs`: CompileIncrementalPattern
  (L299ff) analyzes order directive, lowers group using scopes, audits original
  authoring and binds exact emitter/transfer symbols before rewriting. Relaxed
  builds ExecuteScript; strict builds EnumerateScript with per-helper drains.
  InstrumentRelaxedPatternCallsites uses source-span projection, delegate
  adapters and trusted fallback scopes. Its ambiguity rule deliberately
  preserves method-group delegate equality. StrictPatternEmitterRewriter
  handles statements, single local initializers and direct group += allocation.
  LoopCheckpointRewriter adds budget/cooperation checkpoints and excludes
  trusted fanout drains. Do not instrument those drains as authored loops.
- CompiledRelaxedPatternGenerator.Collect (L2450ff) calls ExecuteRelaxed,
  freezes NoteScheduleBuilder, sorts by RowOffset then EmissionOrder, checks
  cancellation, and publishes only on success. RelaxedVirtualChannelReplay
  is subsequent scheduling housekeeping, not authored emissions.
  CompiledIncrementalPatternGenerator.Enumerate (L2390ff) drains RawPatternStep,
  drops earlier rows with diagnostic, publishes lease releases after boundary
  event, advances rowCount on completion. Strict filtering happens *after*
  the helper emitted its raw event. Diagnostic must not lose rejected events.
- `Heresy.Scripting/Runtime/ScriptProgramRuntime.cs`: PatternScriptProgram
  owns budget, context, INoteReceiver, virtual allocator, pending fanout,
  and editor callsite. Append validates wall offset, checkpoints and emits
  NoteEvent with one command. Normal helper behavior is shared. Strict
  IncrementalPatternEventReceiver is sealed and HasPendingEvent performs
  group fanout lazily, one member per drain. Swapping in a generic collecting
  INoteReceiver would change semantics! Keep that concrete receiver in
  diagnostic strict execution. ExecuteRelaxed/Enumerate finally clean leases.
- `Runtime/VirtualNote.cs` and `Runtime/NoteGroup.cs`: sealed handle types,
  not subclassable. NoteGroup owns a list of generation-qualified leases;
  += validates transfer then invalidates source wrapper without releasing
  lease. Dispose releases ownership only. ControlVirtualGroup dispatches
  synchronously in relaxed mode and retains a fanout cursor in strict.
  NewNoteGroup does not emit a musical event. First NoteVirtual emits the
  start before returning the wrapper. No group channel exists.
- `Heresy.Core/Sequencing/NoteScheduleBuilder.cs`: receiver assigns increasing
  EmissionOrder and enforces 1,000,000 generated note cap. ScriptExecutionBudget
  also bounds synchronous units and checks 10-second runaway budget every
  1024 units. Strict CPU-only cooperation can continue indefinitely; diagnostic
  collection needs its own finite stopping policy. ChannelTargetKind covers
  Global, Physical, Virtual, AllVirtualInScope and AllVirtual. Full virtual
  identity is Slot + Generation within invocation, never just Slot.
- `Compilation/PreparedRoslynIncrementalScriptSources.cs` and
  `RoslynIncrementalScriptSourceCompiler.cs`: ordinary bridge and opt-in
  editor callsite selection by object. Keep trace compilation outside these
  normal preparation entrypoints.
- `Heresy.UserInterface/Views/ScriptEditorControl.cs`: single AvaloniaEdit
  TextEditor for source, reference element generator, syntax colorizer,
  diagnostic/F6 background renderers, text-change and dirty-state routing.
  Source offsets use the underlying canonical text, not token display width.
  Existing F6 stale-source guard compares exact source snapshots. Reuse
  source-map/rendering infrastructure, not the live playback session state.

## 3. Diagnostic-only implementation route

Prefer a new explicit CompilePatternGenerationTrace entrypoint returning a
diagnostic program factory (not IIncrementalRawPatternNoteGenerator to be
published by playback). Keep production wrappers unchanged. Reuse the canonical
authored semantic audit and lowered source/offset map. Produce trusted
diagnostic wrapper with its own trace sink and scope operations. Verify
untrusted source *before* injection against exactly the ordinary symbol
contract; do not blanket-allow generated host types or names. Generated
diagnostic code must have explicit provenance and narrow allowed signatures.
No trace capability is accessible through user-written calls, delegates,
casts, constructors, fields or reflection. Reuse F6 span resolution and
delegate adapter rules where semantically applicable, not UI F6 playback.

Capture actual NoteEvent data, not reconstructed strings or guessed commands.
For relaxed execution, a diagnostic receiver delegates validation and ordinal
assignment to the normal schedule-builder semantics (share existing limits;
avoid double retention where possible). Capture at Append, while the dynamic
call scope is live, and keep retained prefix on exception. Never send this
receiver to the timeline. For strict, retain IncrementalPatternEventReceiver
and collect at the existing trusted drain/yield boundary, before chronology
filtering. Instrument the entire authored operation plus its drain as a
diagnostic scope, across suspension. Include raw releases/advance/cooperate
only as internal bookkeeping where necessary, not musical ListBox entries.
Compare accepted/dropped status against the real strict chronology rule.
Do not force strict scripts to run synchronously as relaxed ones.

Use diagnostic-only wrappers around semantically resolved helper calls,
preserving argument evaluation order, named/optional arguments, return
values, short circuiting, receiver evaluation once, exception behavior,
using lifetime and method-group equality. Never blindly replace every
call with a lambda capturing variables (ref/out, mutation, and evaluation
timing can differ). Prototype typed adapters and scope placement first;
trusted generated try/finally is appropriate where valid in an iterator.
For strict, retain declaration scope (do not wrap a using declaration in
a block that disposes it early). For relaxed callbacks, distinguish actual
emitter execution from enclosing delegate invocation; preserve existing
ambiguous method-group fallback rules and report unknown provenance
rather than invent a callsite. Evaluate callback expressions only once.
F6 adapters already address some of these constraints.

For sealed NoteGroup/VirtualNote, prefer diagnostic wrapper/adapters taking
the real instance and forwarding exactly once to its existing method/operator.
No parallel lease allocator or duplicate command validators. Investigate
diagnostic-only internal inspection accessors for existing ownership state
(e.g. lease identity or membership after successful transfer), invoked only
by the trusted diagnostic adapter. No extra fields/checks on normal objects.
Map group object reference to a trace-local creation ID; record NoteVirtual
allocation by its actual first emitted target identity and origin span;
record transfer only if real operator succeeded, not merely because += was
attempted. Scope group control invocation across strict drain to associate
all members with one dynamic ID. Record actual member emissions even if
operation fails or execution stops partway through. Empty/invalid operations
may have diagnostics but do not fabricate musical events.
A group member may retain origin after wrapper disposal/transfer; no
number exposed as a stable user channel ID. If an adapter approach cannot
preserve actual semantics and the no-production-cost requirement, stop and
review alternatives (e.g. separately generated trusted helper binding) before
changing any shared hot path.

## 4. Trace data and execution structure

Immutable result owned by diagnostic view, tagged with exact source snapshot,
Pattern ID/row/channel configuration, order mode, deterministic invocation
seed/context and trace session ID. No changes to song serialization. Data
records: source spans (canonical UTF-16 offset/length); occurrence ID / stable
emission ordinal; actual event target/command/row/time offset; disposition
(raw, accepted, strict dropped); dynamic invocation ID and static callsite;
allocation origin; group creation ID and membership/transfer provenance at
the time of command; parent operation; loop/iteration path; failure or
truncation information. Separate structural records for loop enter/exit,
iteration begin/end, group operation and ownership actions. IDs are trace
local, not persistent object IDs, not virtual channel numbers.

Use a balanced diagnostic scope around authored for/foreach/while/do loops,
and separate iteration scope around the original body. Enter/exit includes
zero-iteration loops; iteration ordinal is execution count, not an inferred
loop variable. Ensure scope cleanup on break/continue/return, condition or
increment failures, foreach enumerator disposal, exception, cancellation
and iterator disposal. Preserve budget/cooperation checkpoints in the
same execution positions. Generated fanout drains/adapter scaffolding are
not authored loops. Approved synchronous LINQ/lambda callbacks use actual
callsite context; do not pretend LINQ internals are visible authored loops.
Capture failure with best available trustworthy source span and active
context before unwinding; if not recoverable show last known context clearly
labeled, not a false exact failure location.

Run asynchronously on a worker owned by the editor, not on PCM or UI thread;
fresh isolated invocation context and deterministic RNG, no mutation of live
song, no automatic source commit. User can trace unsaved editor text.
Cancel/close/new trace invalidates prior result; never let stale worker
publish to a replacement editor. Display compilation diagnostics without
execution if canonical compilation fails. Runtime failure retains prefix and
diagnostics; cancellation/truncation visibly marked incomplete, never
described as completed playback.

Proposed initial diagnostic retention cap: 100,000 total retained records
(events, structural markers and metadata), plus bounded source/message data
and nesting; stop collection cooperatively at limit, retain prefix with one
explicit truncation status outside cap. Proposed independent 10-second
execution budget and cancellation checks at diagnostic loop/cooperation and
event boundaries, including CPU-only strict loops and synchronous callbacks.
Compilation time separate; existing author execution limits still apply.
Limits are diagnostic policy, not changes to musical script limits. Refine
exact accounting and bounds in prototype; no unbounded loop markers even
without notes, no unbounded per-event text, no automatic repeated runs.
Record status distinctly for completed, failed, canceled and truncated.
No promise of preempting an arbitrary blocking approved framework call.

## 5. UI projection and source navigation

Pattern-only explicit Generation Trace action/tab; return to ordinary source
without losing buffer/caret/undo/dirty status. Left virtualized ListBox and
drop-down, right read-only AvaloniaEdit view of captured canonical source
with line numbers, syntax colorization, reference projections, and exact
selected-event span overlays. Selection identity not index, row, callsite,
or text. Extended selection proposed; switching modes restores all selected
occurrences and scrolls primary item into view; no re-execution.

Three projections:
- Original order (default): raw emission order interspersed with loop and
  iteration markers and group-operation headers. Header for a single
  authored group control, children are actual individual emitted commands;
  repeated calls distinct even on same line. Group header selection may
  select/highlight all child events (prototype).
- Playback order: flat raw events sorted by row and then emission ordinal
  using production relaxed comparator (not timeOffsetSeconds or channel).
  Strict accepted events are already chronological; dropped events remain
  visible with explicit "Dropped in strict mode" status, not represented as
  played. Incomplete/failed relaxed traces explicitly say no playback was
  published; the sort is a preview of retained emissions, not a claim that
  the engine would play the partial schedule.
- Playback order by channel: partition same sorted projection by full logical
  target; maintain within-group relative ordering. Physical headers use
  authored channel numbering, virtual headers "Virtual channel – line 42"
  (allocation callsite, not retrigger). Distinguish same-line occurrences
  by iteration context and column when needed; if still ambiguous use a
  trace-local occurrence suffix rather than a runtime slot number. Group
  provenance "Note group – line 42" is context, not another playback channel.
  Header for Global controls and distinct scope-wide/all-virtual broadcasts;
  do not fabricate member fanout for broadcasts actually resolved later.
  Order physical channels numerically, virtual allocations by first emission,
  special groups consistently (proposal). Structural loop rows omitted
  from both sorted projections; retain original context metadata.

Read-only source reflects exact trace snapshot. On selection highlight full
source invocation, including multiline span; scroll to primary selection
without moving editable caret. Multiple events with same source span
deduplicate overlays, not identities. Double-click source anywhere returns
to editable view: prefer a captured event's mapped operation if the clicked
position falls inside it, otherwise select the smallest enclosing authored
invocation or assignment expression, otherwise place the caret at the canonical
clicked offset. List selection still highlights event provenance.
Use underlying document offset hit-testing with visual token mappings.
If source changed since capture, mark result stale; never apply old offsets
to different text. Return to live editor without stale selection and offer
rerun; no automatic overwrite of edited source. No Save/commit side effect.
Test keyboard navigation, pointer hit on token edges, multiline, CRLF,
scroll/focus and no editor history contamination.

## 6. Bounded implementation slices and gates

1. Discovery (this document). No production code modified.
2. Compiler/collector proof: explicit diagnostic variant, canonical audit,
   raw strict and relaxed capture, failure prefix, stable ordinals, limit and
   cancellation. Prove generated normal/F6 source or IL unchanged (normalize
   generated class names and nondeterministic assembly IDs; compare resolved
   calls, not merely grep "Trace"). Real command/target/time/row/order parity
   under identical deterministic seeds; strict accepted/dropped and relaxed
   transactional behavior. No playback or GUI work.
3. Execution structure and provenance: loop scopes, nested control flow,
   callback/direct/delegate callsites, allocations/transfer/group fanout;
   strict suspension, cleanup and partial operation failure. Prove same
   command output, ownership warnings and return/evaluation semantics.
   Negative canonical-symbol tests for spoofed trace helpers and generated
   locals, delegate/cast/field accesses. Any production-path changes require
   separate review; zero trace instructions is a gate.
4. Projection and headless UI model: one immutable trace, exact three modes,
   stable event/multiselection, source map and labels, partial/dropped statuses.
5. Editor UI/worker integration: snapshot dirty source, explicit run/cancel,
   read-only pane, virtualized list, navigation and no stale worker publication.
6. Acceptance and hardening: Linux/Windows desktop, large/failed/canceled
   trace, F6/normal playback and export regression, inspect generated code/IL
   and ensure no trace allocations/branches in production hot paths. Update
   editor help and durable documentation. Exact-head CI and owner approval
   before merge.

Concrete regression matrix: repeated equal-row emission; strict backward
rows; relaxed callback sort; invalid row/argument after several events;
cancellation before and during generation; infinite CPU-only loop;
for/foreach/while/do zero/one/multiple iterations; nested break/continue/
return and implicit framework exceptions; nested/combined delegates and
delegate equality; explicit typed and inferred VirtualNote/NoteGroup,
using/+= lowering, repeated allocation same line/recycled slot, invalid
transfer/disposal, group with multiple members and same-line repeated calls,
empty group, scope-wide broadcast; group control suspended mid-drain;
source mapping with directives, lowering, multiline, `_O()` tokens and
CRLF; stable selection over all projections; no document/PCM changes.

Open proof obligations: exact adapter syntax for strict declaration scopes
and group transfer, delegate ambiguity without semantic changes, reliable
failure-span capture, retention accounting and worker lifecycle. These are
engineering discovery/prototype questions, not permission to add tracing
checks to production. If any cannot be met, report the specific blocker
before adopting an alternative.


## Slice 3a implementation: loop and iteration structure

Slice 2 is verified green (4,823/4,823 at `5addcaf312eb`,
[CI #46080448332](https://github.com/logiclrd/Heresy/actions/runs/46080448332)).
Slice 3a extends only diagnostic compilation and capture:

- Annotate authored for/foreach/while/do syntax with canonical original
  spans before emitter rewrites. Preserve annotations through diagnostic
  delegate receiver adaptation; generated fanout drains remain excluded.
  Wrap the loop and its iteration body in trusted generated disposable
  scopes. The original checkpoint/cooperation placement remains intact,
  including strict lambda synchronous checkpoints. Do not lower authored
  return in strict mode (existing iterator compiler restriction).
- Every dynamic loop/iteration scope uses its opening trace ordinal as ID;
  parent IDs preserve nesting. Iteration index is zero-based execution
  count, not the value of a user variable. Events retain a stable emission
  ordinal separately from the unified trace ordinal and enclosing scope.
- Reserve capacity for opening and closing markers together. Scope disposal
  appends its already-reserved close without a new cancellation or budget
  check, including exception, stop, break, continue, return or truncated
  strict iterator disposal. A close denotes unwinding, not successful
  execution. A limit may leave unused capacity when a new scope needs two
  records. The 100,000 record limit now includes events and loop markers;
  CPU-only loops can hit record retention before the time/cancellation
  limit. Dynamic call/group metadata accounting follows in Slice 3b.
- Twelve new cases exercise nested spans and IDs, zero iterations,
  foreach/while/do, break/continue/relaxed return, failure, balanced bounded
  prefix, group fanout, relaxed callbacks, cancellation unwind, and
  rejection of authored diagnostic scope calls. The existing generated IL
  test now checks both new scope calls in addition to diagnostic checkpoint
  isolation. Full baseline IL equivalence remains a later gate.

This is not yet a full provenance implementation. Dynamic helper call
identity, allocation/group creation and membership transfers, group-call
scope across strict drain, and failure location beyond the last known
context remain open. No changes to shared musical helpers or playback
runtime. Exact-head Slice 3a CI must pass before the next code slice.


## Slice 3b/3c: dynamic invocation, ownership and source provenance

Typed diagnostic-only adapters forward the actual helpers exactly once, with
the original argument names, order and defaults. Strict emitters retain an
active invocation across their existing trusted fanout drain; relaxed emitters
use disposable synchronous scopes. Group creation and successful/unsuccessful
transfers are recorded using actual NoteGroup identity and the existing lease
count, not a second ownership implementation. All captured metadata contributes
to the retention budget. Invocation/group/transfer records use AtTraceOrdinal
as their position relative to the marker/event timeline; their own IDs identify
occurrences independently.

For relaxed delegates, retain the existing typed receiver-first adapter
structure. Diagnostic method groups at multiple authored reference sites use
one shared unbound adapter per method, or the existing bound-target delegate
cache. This preserves equality/combination/removal while allowing each
multicast member's actual group and dynamic invocation to be distinguished.
An ambiguous reference has a zero-length source span (unknown); never assign
one arbitrary reference site to all invocations. A single reference site
provides a fallback anchor, explicitly flagged IsReferenceFallback, not
necessarily the invocation that executed it. Explicit delegate calls retain
their authored spans and parent/child invocation links. Group factories through
relaxed method groups register the real returned group; prefer an explicit
delegate invocation source span over a method-reference anchor.

Virtual origins are projected from the first retained raw event per full
generation-qualified channel identity, not playback sort or subsequent note
retrigger. Prefer the actual allocation callsite, falling back to an available
reference anchor with explicit provenance, or unknown if unavailable. No
separate allocator or extra production channel bookkeeping. Repeated allocations
at one source line remain distinct through identity and enclosing scope.

A helper failure captured before its diagnostic adapter unwinds retains the
failing invocation (not necessarily the exact subexpression). Other failures
carry only the last known authored context; cancellation/truncation never
claim an exact failing invocation. Successful captures have no failure context.

Remaining boundaries: strict non-emitting group factory method references
have not yet been separately instrumented; a group first encountered by a
later operation can have unknown creation source. A bound method group whose
delegate type cannot be named is not adapted; preserve its ordinary semantics
and do not invent attribution. Exact source mapping for arbitrary expressions
throwing outside a diagnostic invocation is not claimed. These cases must be
tested or explicitly represented as unknown before the UI promises an exact
origin. The new code does not inject diagnostics into ordinary/F6 wrappers or
add trace checks to their shared runtime methods. Full generated-code comparison
and CI remain gates.

Slice 3b run #46084210783 passed all 534 scripting tests, Core, File, Render,
Playback and ARM64; Release was superseded during the UI test phase. Slice 3c
adds seven regression cases covering first allocation versus retrigger, slot
reuse, exact-vs-last-known failure, multicast equality/removal and per-group
attribution, and relaxed allocation/group factory method groups. Exact-head
full CI remains pending.


## Slice 4: headless presentation model

`Heresy.UserInterface/Views/PatternGenerationTracePresentation.cs` owns
snapshot-local projection and selection state, with no Avalonia controls or
playback dependencies beyond the captured command vocabulary. Its three
lazily cached read-only row lists share event occurrence IDs. Original order
shows loop markers, group creation/transfer records, and group-operation
headers with indented member events. Sorted modes omit structural markers
but retain event metadata. Playback order sorts row then emission ordinal,
not wall-clock offset. Playback order by channel partitions that ordering
by complete ChannelTarget, including generation-qualified virtual identity,
global controls and distinct broadcast groups. Physical headers use zero-based
authored numbers; virtual headers use allocation line or an explicitly
labeled reference fallback, with column/iteration/trace-local occurrence
suffix only when needed. Unknown origin remains unknown. Group labels use
the same scheme; no virtual slot numbers appear in labels.

Group-operation header selection expands to its member occurrence IDs.
Selection and primary occurrence persist across mode switches. Selected
events provide deduplicated canonical source spans; structural rows and
virtual headers carry their own source anchor. Only failed, canceled and truncated captures need status rows; successful
captures show just the event count beneath the list. Strict
dropped events remain in every projection with an explicit dropped label.
For a strict direct += NoteVirtual call, the collector observes transfer
before the pending start is drained. The Original order presentation
positions the matching successful transfer after that start; it does not
change the captured event or transfer identity. Other metadata records are
positioned at their recorded trace boundaries.

Source navigation uses retained events' canonical mapped spans, not arbitrary
invocation syntax. Innermost mapped span wins when spans overlap; outside a
mapped span the result is a zero-length caret selection. An exact text comparison rejects stale
navigation. UI conversion from projected AvalonEdit coordinates to canonical
offsets, scroll/focus restoration, header click behavior, worker lifecycle
and actual control integration belong to Slice 5.

Nine model regression cases cover sort ties, all projections, stable
multiselection, group operation selection, same-source recycled identities,
strict dropped/failed status, direct transfer display, global and broadcast
headers, source anchors, unexecuted and nested invocation navigation,
CRLF and stale/invalid selection. Slice 3c scripting passed 541/541
(#46084603761); Core/File/Render and ARM64 passed, Release superseded before
full completion. Exact-head full CI including the new model tests is pending.


## Slice 5: editor integration

The Script Pattern editor has an explicit Generation Trace action alongside
its restricted-C# source heading. The Script Sequence editor does not get
this action. The existing editable pane remains instantiated and its
TextDocument, undo stack, applied source, save state, and F6 highlighting
remain independent of the diagnostic view. The trace view is a separate
full-height pane: order selector and virtualized ListBox on the left,
resizable divider, read-only source TextEditor on the right. It reuses
the canonical reference-token generator, syntax colorizer, and source-span
background renderer in independent instances. Selection changes scroll to
the first highlighted source span without modifying the live source.

The editor copies the current draft and applied row/channel layout into
an isolated ScriptPatternDefinition; it does not apply pending layout text
or save the source. A per-view cancellable worker compiles, captures, and
precomputes all three projections. Compilation itself is not preemptible;
a cancellation requested during compilation is observed at capture entry.
Cancel retains the captured prefix; Back to Source or detachment invalidates
the worker's publication identity, clears the old trace, and requests stop.
A replacement run is independent; stale completion cannot replace it.
No transport calls or implicit commits occur. Exact source comparison
prevents navigation into a changed draft. Double-click uses the read-only
TextEditor's canonical GetPositionFromPoint/Document.GetOffset mapping;
the model chooses the innermost event-mapped invocation or a caret offset.
If compilation failed or capture is still running, use caret-only navigation. Whitespace without a text hit returns to the source with no new
caret target. The editable pane is not reconstructed.

Four new headless UI tests cover draft capture without save/audition,
read-only independent document, order selection, navigation and undo,
stale source, compiler failure, sequence exclusion, cancellation and
superseded worker publication. The existing Save placement test now
inspects the editable pane within the two-view host. Slice 4's run
#46084891808 passed all 4,855 tests (UI 1,595, scripting 541) and ARM64;
the Release workflow itself was superseded after the tests. Full
Slice 5 exact-head CI and actual Linux/Windows pointer/scroll/token
navigation and visual acceptance remain outstanding.

## Owner desktop refinement (2026-11-28)

Owner confirmed the editor looked good, and requested removal of redundant
successful completion rows and footer text, retaining the event count alone.
Double-click selects only source spans mapped to actual captured musical events,
not arbitrary invocation syntax. Failure/cancellation/truncation status remains.
Tests revised for unexecuted calls, standalone helpers, nested object references,
zero/single/multiple event counts and caret-only return with no capture mapping.
The preceding ListBox compatibility fix at `1a69fc52aa87` passed all 4,859 tests
and both CI jobs (#46103528240). Four additional cases accompany this refinement;
exact-head CI and owner recheck remain outstanding.

## Owner pitch display refinement (2026-11-28)

Trace note starts use nearest 12-TET pitch names with C4 = multiplier 1,
sharp spellings and lower-note midpoint ties. Within 0.1 cent of the nearest
chromatic pitch, display the note alone. Otherwise display e.g.
`pitch ~G#2 (×0.39624)`. Prefer four fractional digits, but use significant
digits when needed to keep the displayed ratio within 0.1 cent of its actual
value; very small/large ratios can use exponent notation. Preserve the exact
captured multiplier and all musical semantics. Thirteen regression cases cover
chromatic examples, microtonal and midpoint examples, tolerance, all projections,
exact command retention and extreme-ratio precision. Previous refinement passed
4,863 tests and both CI jobs at `2ffee43a613d` (#46156206100).


## Slice 6: owner manual acceptance (in progress)

Pitch refinement exact-head CI #46157143542 passed all 4,876 tests
(1,616 UI, 541 scripting) and both jobs at `cbd972ffda72`.

Owner reported the latest version looked good and smoke-tested the
following 60-row, six-channel relaxed pattern:

```csharp
#order relaxed

Enumerable.Range(2, 6).ToList().ForEach(divisor =>
    Enumerable.Range(0, 60)
        .Where(row => row % divisor == 0)
        .ToList()
        .ForEach(row =>
            Note(
                row,
                divisor - 2,
                _O(10),
                pitchMultiplier: Math.Log2(divisor) / 4)));
```

This produces 96 events (30, 20, 15, 12, 10, 9 respectively) across
six channels in divisor-major generation order. Record provisional
owner acceptance of relaxed collection, basic desktop view and revised
pitch display. The single authored Note call does not independently
test distinguishing multiple source sites or loop markers.

### Manual test A — multiple source sites, nested loops and strict ordering

Set applied layout to 16 rows, at least two channels. Use object 10 from
the smoke test or substitute an existing audible source consistently.

```csharp
#order relaxed

double pitch = Semitone(7);

for (int i = 0; i < 2; i++)
{
    for (int j = 0; j < 3; j++)
    {
        if (j == 1) continue;
        Note(i * 6 + j, 0, _O(10), pitch);
        Note(
            i * 6 + j,
            1,
            _O(10),
            pitchMultiplier: Semitone(12 + i));
    }
    Off(i * 6 + 4, 0);
    Off(i * 6 + 4, 1);
}
Cut(1, 0, timeOffsetSeconds: 0.25);
```

Expected: 13 events, no completion row; Original order shows the outer
loop twice iterated, each inner loop three times iterated (middle
iteration emits nothing), then final Cut at row 1. Playback order
shows rows 0,0,1,2,2,4,4,6,6,8,8,10,10; equal-row ordering retains
emission order. Channel grouping shows 7 events on channel 0 and 6 on
channel 1. Pitch G4 on channel 0, C5 then C#5 on channel 1.
Select events from different Note/Off sites, verify separate exact
source overlays, then switch all three modes and retain the same
selected occurrences. Multiline Note selection includes its complete
argument list. Double-click inside a mapped object token selects its
containing Note; standalone Semitone(7) and continue are caret-only.
Reopen the trace for each navigation check. Remove #order relaxed and
repeat: the final Cut is retained but marked dropped in all modes.
Generation never plays audio or saves the draft; verify ordinary F6
audition after returning separately if desired.

Owner reported Test A passed on the desktop, with one focus defect:
double-click correctly navigated and selected or positioned the caret, but
keyboard focus remained outside the main TextArea until Tab. Fix: focus the
editable inner TextArea immediately on return and repeat at Loaded priority
after the input/layout handoff. Invalidate queued focus on detachment or
starting another trace. Regression covers mapped, unmapped, and Back
navigation in an attached window. Owner focus recheck and CI pending.

### Manual test B — group ownership and virtual channel identity

Keep the 16-row layout and object 10 (or another valid source).

```csharp
for (int i = 0; i < 2; i++)
{
    using var group = NewNoteGroup();
    group += NoteVirtual(i * 6, _O(10));
    group += NoteVirtual(i * 6, _O(10), Semitone(7));
    group.Volume(i * 6 + 2, 0.5);
    group.Off(i * 6 + 4);
}
```

Expected: 12 events, two group creations, four successful transfers,
and four group-operation headers (Volume and Off for each group), each
with two member events. In Original order, transfer follows its start;
no extra loop markers from the internal fanout drain. Select the first
Volume header, then change to Playback order and Playback order by
channel: the selected member occurrences remain those two row-2 events.
They highlight the same Volume invocation, not two different calls.
Four virtual channel headers, three events per header, distinguish
allocations in each iteration even though runtime slots may recycle.
Group and virtual labels use source origins, not allocator slot numbers.
Repeat with #order relaxed and compare emitted events, origin labels
(adjusted for the directive's added line) and source highlighting.
Before starting, recheck that double-click return immediately accepts
keyboard input in the editable source without Tab. Result pending.

### Remaining manual acceptance

- B: group ownership and fanout; recycled virtual identities, per-call
  header selection and per-channel projections; strict and relaxed.
- C: failure prefix (both modes), failing invocation vs last-known
  context; compilation failure; cancellation and bounded large trace.
- D: editable draft/undo, source token/multiline pointer navigation,
  resizing, scrolling, replacement/close and ordinary F6 audition;
  repeat relevant checks on Linux and Windows.
- Final engineering gate: normalized production/F6 generated code/IL
  equivalence, security and playback/export regression; exact-head CI,
  explicit owner approval before merge.

## Owner navigation refinement (2026-11-28)

Owner reconsidered the event-only navigation restriction. The final rule is
syntax-based double-click selection of any authored invocation expression
or assignment expression (including simple and compound assignments, such
as +=), whether or not executed or even semantically resolved. Choose the
smallest enclosing eligible span, excluding trailing semicolon and unrelated
statement syntax; otherwise caret-only. Thus clicking += selects the whole
transfer expression, clicking the nested NoteVirtual selects that invocation,
and clicking _O or Cent selects that inner call. NewNoteGroup, Dispose,
Random, LINQ and future user-defined calls are covered without a helper-name
allow-list or additional runtime instrumentation. This is an editing rule,
not a change to trace-list event highlighting, sandbox policy or playback.
Works even when compilation fails or capture is pending; stale-source guard
and restored editable keyboard focus remain. Ordinary declarations and
control-flow keywords outside eligible expressions remain caret-only.

This supersedes the earlier event-only navigation refinement and the relevant
Test A expectations: standalone Semitone now selects its invocation, nested
_O selects its own invocation, and continue still places the caret only.
For Test B also check NewNoteGroup, +=, nested NoteVirtual and explicit
Dispose. Twelve additional regression cases, revised existing navigation
and focus tests. Prior focus CI #46158039831 built successfully but failed
one headless test in its setup (read-only TextArea did not take focus);
ARM64 passed. The revised test starts outside the editable area and asserts
actual editable keyboard focus after the handoff. Exact-head CI and owner
recheck remain pending.

## Owner navigation precedence clarification (2026-11-28)

A captured musical event's source span is atomic for double-click navigation:
clicking a nested utility or object reference inside it selects the mapped
operation rather than that nested call. Among multiple matching event spans,
prefer the smallest mapped span. Outside event spans the general syntax rule
from the preceding refinement still applies (smallest enclosing invocation or
assignment). For example, Note(..., pitchMultiplier: Octave(2)) selects Note
when Octave is clicked, whereas standalone Cent(Octave(2) + Semitone(3))
selects Cent or either inner call depending on the hit. Clicking += outside a
NoteVirtual span selects the whole assignment, while clicking within the
captured NoteVirtual selects that call. Pending/failed compilation without a
capture still uses syntax alone. No runtime or trace-list changes.

Five additional cases plus revised existing navigation assertions. Prior CI
#46160564204 passed 4,888 of 4,889 tests and ARM64; only the editable focus
assertion failed. The shared headless test host lacks the AvaloniaEdit Fluent
style include (desktop registers it), so the inner TextArea has no attached
editor template. Load the actual editor style in the attached-window focus
regression; retain the keyboard-focus assertion. Verification pending.


### Slice 6 — final owner acceptance and baseline isolation

Owner manual B and C passed (strict/relaxed group parity, failure and cancellation
handling, 30,000-event successful capture). The larger 20,000-iteration
attempt retained 33,332 events at the combined 100,000-record limit, as
expected once invocation and loop metadata are included. Owner accepted D
(editor isolation, navigation, playback and focus), except that manually
abandoning an in-flight capture was inconclusive: measured click release to
initial view 42 ms, to populated trace 126 ms. The existing replacement race
test covers explicit abandonment; the new attached-window detach/reattach
test covers the other lifecycle path. Independent object-list rename focus
and Enter activation are tracked in issue #76.

Abnormal status headings no longer repeat the retained-prefix/no-audio
suffix. Detail, event count and failure context remain. Desktop focus was
confirmed by the owner; application-level registration of the actual desktop
styles resolved the headless TextArea attachment failure without changing
production focus behavior.

Exact head `46387f1cfc569987eb37cd680acaec0365d6db63`, CI
[#46166947564](https://github.com/logiclrd/Heresy/actions/runs/46166947564):
4,897/4,897 tests passed, release and ARM64 jobs green. The baseline IL
comparison against `1224757b9ffaf88bca9dafa382aaba886aeb686f` also passed
all 26 strict/relaxed ordinary/F6 probe cases. Run independently with
`bash build/compare-generation-trace-il.sh`. This compares resolved IL,
type/member shape, constructors, nested types, locals and exception
regions, not timing; it is representative regression evidence, not a
universal proof for arbitrary scripts.

Security review: the diagnostic factory calls the same canonical authored
analysis with the ordinary Pattern base before trusted adapters are inserted;
the generated wrapper is then checked for structure. Authored helper calls,
method groups, field access, construction and generated-only callsite
overloads remain denied. Generated adapter prefixes avoid authored identifiers.
Add explicit cross-mode denial and local-name collision regression coverage.

Lifecycle review: worker publication, cancellation and disposal are owned
by the UI continuation, with run-identity checks before publication or
cleanup; editor detachment calls Abandon, clears the snapshot and invalidates
pending focus. No audio or document mutations. Cancellation is cooperative;
compilation and projection construction are not preempted, and obsolete
results cannot publish. The existing compiler uses Assembly.Load(byte[])
for emitted assemblies; trace compilation shares that noncollectible
assembly-loading strategy. Repeated new compilations can therefore retain
generated assemblies for the process lifetime, as in the pre-existing
compiler. This slice does not change assembly lifetime or claim a bound on
all process memory. Owner merge approval was received. Exact head `d44d7b2751fd48572b5a4d1bdda0fcbe0eed2c06`, CI
[#46167336243](https://github.com/logiclrd/Heresy/actions/runs/46167336243):
4,908/4,908 tests passed, including the eleven additional security/lifecycle
cases; all 26 historical IL probes and release/ARM64 checks passed. PR #75
merged as `b35e644422d25ed89dc5681d2dbf201244287692` and issue #68 closed.
No further acceptance is required for this feature.

## Shared M4 Pattern and Trace pitch notation refinement

The Pattern Editor and Generation Trace now share one display-only chromatic
classifier. A deviation at or within 0.1 cent produces the unmarked named
pitch; a larger deviation at or within 5 cents produces the name followed by
a superscript `⁺` or `⁻` (e.g. `G#2⁻`). The Trace retains the ratio next to
such annotated names, e.g. `G#2⁻ (×0.39624)`, and the existing `~name (×ratio)`
presentation outside 5 cents. Ratio formatting remains accurate to 0.1 cent
and the captured binary64 multiplier is not changed.

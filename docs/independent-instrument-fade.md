# Independent Instrument Fade — issue #93

Status: **R5e — implementation and qualification complete; final
documentation commit awaits exact-head CI and owner merge approval**.
Base: merged PR #95, `259ad8066265031ff5d9eca2546ef8ecf85b819f`.
The chronological R0–R5d entries below retain historical findings,
provisional decisions, and superseded failures; the current contract
and closing ledger are authoritative.

Owner contract: [issue #93](https://github.com/logiclrd/Heresy/issues/93)
and [NNA Fade clarification](https://github.com/logiclrd/Heresy/issues/93#issuecomment-7313613810).

## Accepted behavior

- Fade duration and label always visible, before/above NNA action, in both
  Data and Script Instrument editors and their tone controls.
- Explicit Note Off and NNA Off enter normal release. No volume envelope:
  fade immediately. Volume envelope: allow release to finish; if terminal
  value is nonzero, apply a secondary fade from that value without a jump.
  A completed zero envelope requires no extra fade.
- NNA Fade displaces the voice without sending Note Off. Varying/looping
  sustain continues normally, multiplied by an immediately decreasing
  independent gain. Cut remains a cut, Continue remains Continue.
- One shared playback path for normal playback, offline export,
  continuous 4/8/note/chord audition and applicable previews.

## R0 implementation audit (historical baseline, before #93)

| Location | Current behavior / implication |
|---|---|
| `InstrumentNnaSetting` | Only Fade action may hold a duration, and it must be strictly positive. Other tone settings cannot currently retain an independently edited value. |
| `InstrumentDefinition`, `ScriptInstrumentDefinition` | Persist a positive `NnaFadeDuration` (default 100 ms); resolver attaches it only to a blanket/script Fade action. Tone inheritance and explicit action resolution are separate layers. |
| `SongDocumentJson` | Existing top-level `nnaFadeDuration` field, legacy default 100 ms, tone NNA record. Keep old keys readable, and audit copy/import/history/snapshot equality before changing model. |
| `InstrumentNnaEditorValues`, both editor controls | Tone parser ignores numeric input for non-Fade action; Data Instrument top and tone controls hide Fade conditionally, Script Instrument tone input hides conditionally. Editor commit/history and draft source-less row semantics must stay intact. |
| `InstrumentSound.CreateInvocation` | Resolves tone/child first, overlays envelopes, then resolves NNA at incoming pitch. Selected Fade duration currently participates only in new-note displacement; explicit past-note fade inherits child `NoteFadeDuration`. `FrozenToneMap` equality includes NNA data. |
| `NoteConfigurationSnapshot` | Already has two distinct optional durations: `NoteFadeDuration` (past-note fade) and `NewNoteFadeDuration` (S76 override/displacement). Neither is an automatic Note Off release property. Preserve their separate meanings while adding an independent release binding. |
| `PlaybackVoice.ApplyNoteOff` | One-shot Off updates source state and all envelope clocks. Indefinite source Off is selected only for active local sustain release. Retrigger resets Off and fade clocks, restarts note-local envelopes. |
| `SampleSound.GetEndFrameExclusive` | Definite Off is an immediate end; a gain ramp by itself cannot extend this source's audio. Indefinite Off permits continued source PCM, subject to natural EOF. |
| `PlaybackSession.GetEffectiveVoiceEndFrameExclusive` | Combines natural EOF, filter tails, child release, latest local sustain completion, fade deadline and permanent-zero volume completion. Currently a nonzero local release endpoint can retire the voice before a proposed secondary fade. |
| `NodeEnvelopeCurve` / `EnvelopePlaybackState` | Completion is sample-addressable, with exclusive end including the terminal node sample; pause/resume uses active time. Nonzero node endpoints hold their final value. |
| `ScriptEnvelopeCurve` | Finite declared release duration enforces zero, not an inferred nonzero endpoint. Unbounded scripts have no provable completion; cannot infer it by observing an instantaneous zero. |
| `PlaybackSession.DisplaceCurrentVoice` | NNA Fade already invokes the immediate fade ramp without sending Off; Off invokes ApplyNoteOff. S72/past Fade and S76/new-note Fade intentionally select different duration slots. |
| `PreparedRecursiveMixdownSound` | Inherited Off and Fade stop future producer work, retain separate elapsed ages and ordering during seek/reconstruction. Do not restart clocks or accidentally double-fade descendants. |
| `FlattenedSourceVolume`, displaced flattened-scope routes | Lifecycle is scoped to the instigating logical note rather than only the current physical host. Must check outer Instrument configuration, controller and descendant ownership before claiming recursive parity. |

R0 adds renderer-level baseline PCM tests for both a PingPong node envelope
and a scripted envelope with an observably different release expression.
A displaced Fade voice must continue varying its sustain, not freeze or
release; its separate fade reaches zero and retires at the exact boundary.
These are preservation tests, not proof of the new Off behavior or both
Instrument authoring paths.

## R1a — independent binding (provisional hierarchy)

The existing v1 `nnaFadeDuration` instrument property and nullable
`Nna.FadeDuration` tone field remain the stored values. A positive tone
duration is now valid with every NNA action; null delegates to the
Instrument default (100 ms for legacy missing top-level fields). The
selected tone's explicit duration takes priority for the independent
release binding regardless of action; otherwise the outer Instrument's
default wins. A generic InstrumentSound adapter without a default uses
the selected tone duration or inherits the child's release configuration.
Bare sources remain unchanged. Zero remains invalid, not a hidden
disable setting. This is a provisional hierarchy, not a new owner decision.

`NoteConfigurationSnapshot.ReleaseFadeDuration` captures that result in
both ordinary and recursive Instrument binding; changes to it cannot
qualify as a gain-only compatible FM child replacement. The existing
NNA policy and S72/S76 durations are intentionally unchanged in R1a
(including historical blanket Fade precedence). Resolve their interaction
with the independent duration in R3; do not silently change displacement
behavior in a binding-only slice. Editor exposure and preservation of the
duration while changing NNA selection are still R4 work. No new persistence
keys or migration required; the existing tone NNA record is copied through
snapshot/history/import/duplication. Tests cover positive non-Fade values,
roundtrip, both Instrument types, legacy null/default, and frozen binding.
Actual Note Off release behavior is deferred to R2.

## R2a — shared terminal voice release

The ordinary PlaybackVoice now owns an independent Note Off gain ramp,
separate from the explicit/NNA fade. Note Off selects Indefinite source
disposition when an Instrument release duration is bound so looping Samples
and unsustained oscillators can continue; natural EOF and terminal
sound-internal release remain authoritative. The old local-sustain retirement
cap is bypassed for these voices; permanent zero envelope, source end,
explicit fade and independent fade deadlines compose as earliest bounds.
Bare sources preserve legacy behavior.

The ramp starts at Off without a volume envelope, or at the exclusive
volume release completion frame when the endpoint is not permanently zero.
A pure active-clock projection preserves elapsed reconstruction and responds
to pause/resume before the ramp begins. A begun ramp is not restarted by
envelope controls or repeated Off; retrigger clears it. Unbounded scripts
and paused unfinished releases do not acquire an invented deadline; existing
EndInput/virtual finite-lifetime policies remain in force. No per-frame
allocation. The gain multiplies the existing explicit fade; explicit Fade
interactions, nested Synth child bindings, recursive ownership and seek
parity still require R3 qualification.

R2a tests exercise actual looping Sample PCM with no envelope, finite zero
and nonzero endpoints, repeated Off, one-frame and whole-block rendering,
and exact retirement. More edge cases and end-to-end audible qualification
remain; this is not completion of R2/R3.

## R2b — clock edge cases and terminal qualification

A non-sustaining volume curve which reached its finite natural endpoint
while held has no remaining Release traversal. Its secondary fade starts
at the Off boundary itself (including elapsed reconstruction), rather
than adding a redundant final-node frame. This leaves the ordinary
envelope completion API unchanged.

The old pitch-only Instrument test expected no audible release when the
pitch envelope was not sustaining. R2a intentionally changes that: with
no volume envelope, the configured independent Fade determines the
audible lifetime regardless of pitch sustain. The test now checks
decreasing gain and retirement for Forward, PingPong and None.

Additional PCM tests cover pausing/resuming a finite volume release,
pausing after the independent fade starts, reconstruction already partway
through the immediate or secondary fade, completed non-sustaining
envelopes, indefinite script release (no guessed completion), natural
Sample EOF and retrigger. Owner's basic Synth-source listening acceptance
does not qualify Instrument sources inside Synth graphs. Those and
recursive producer control remain separate R3 work.

## R3a — NNA displacement and independent duration

The resolved independent duration now supplies both automatic release
and new-note Fade (including S76), regardless of the selected action.
An explicit selected tone duration takes precedence over the Instrument
default even for a blanket or scripted Fade action. Inherited NNA action
can come from the child while the outer Instrument supplies the duration.
The legacy action resolver still returns an action; its explicit Fade
result now uses the same duration hierarchy. Source types without an
Instrument release binding retain their old policy.

NNA Off still sends one Note Off and waits for the volume release before
the secondary fade; NNA Fade and S76 immediately attenuate the displaced
voice without entering Release. The existing separate S72/past-note fade
duration is deliberately not changed pending a specific contract. A later
explicit ramp and automatic release ramp multiply; repeated explicit
fade-request behavior has not yet been redesigned.

Six new PCM cases exercise Data Instrument and Script Instrument
selector-adapter binding, with NNA Off, NNA Fade, and S76 override of
Continue. A varying PingPong volume curve distinguishes continuing
sustain from Release. The selected tone has a 4 ms duration while the
Instrument default is 40 ms; each variant verifies the effective duration,
the note-off marker and exact retirement. Real compiled script/recursive
producer parity and Synth-internal Instrument source handling remain R3
follow-ups. The R2b retrigger oracle now includes the existing outgoing
waveform anti-click tail without altering retrigger production behavior.

## R3b — Instrument as a Synth Source

The FM graph's SourceVoice does not use PlaybackVoice. Its bound
Instrument release duration now participates in the graph's release
lifetime, forwarding Indefinite Off to the underlying source and
applying independent fade gain after tone Filters and the existing
Volume curve. The post-gain silence bound caps the branch even if
other Instrument envelope clocks remain active; natural source EOF
still wins. A child with no volume curve fades immediately, a
nonzero finite release fades after the exclusive completion frame,
and a permanent-zero endpoint retains the existing retirement path.
An unbounded release gets no invented deadline. Projection uses
the local child envelope offset and inherited elapsed release age,
without shifting the native Sample or oscillator readhead.

Tests compare the direct Instrument and a single Source-node Synth
wrapping that Instrument, using compiled Data/Script configurations,
with/without a nonzero release envelope, and partitioned renders.
Live volume-edit transition overlap, nested Multi replay, recursive
Pattern/Sequence producer ownership, and seek parity remain to be
qualified. No claim of complete recursive release parity yet.

## R3c — private recursive producer NNA ownership

The private Pattern/Sequence producer and the renderer previously
could disagree about the bound Instrument's authored NNA. The producer
tracker initialized to Cut, while the rendered invocation used the
selected Instrument policy. At recursive Instrument binding, the
tracker now adopts the actual immutable resolved NNA action for the
matching private sound (physical or scoped virtual). Subsequent S76
overrides continue to update the tracker as before.

Preserve the established private-source release intersection contract
(documented in recursive-sounds.md): the outer Instrument applies its
own release envelope and independent fade to the private mix; Off
stops child event production and releases each already-active child
according to that child's own policy. A bare Sample still stops on
its own Off. Natural child exhaustion or completed child release may
therefore end the outer note earlier than its envelope/fade deadline.
This is not the same as a transparent Instrument-to-Sample tone chain.

The existing NNA Off/pause/resume intersection test now also exercises
authored Off without S7x. Additional tests exercise authored Continue
and the exact product of the outer nonzero release, outer secondary
fade and child release, partitioned vs whole render, including the
terminal direct comparison. No change to private Fade propagation in
this slice; the simultaneous outer and descendant explicit fade
clocks, their intended interaction, and seek/retrigger restoration
remain to be qualified separately.

## R3d — revised owner contract: events versus PCM

The owner clarified that a Pattern or Sequence used as a PCM source
has no intrinsic Note Off or Release phase. This supersedes R3c's
private release intersection behavior, not the flattened event-source
contract. A containing Instrument forwards Note Off through the sound
contract, but a private Pattern/Sequence ignores it. Fade is an
amplitude operation owned by the containing voice, never a command
to the private producer or its descendants. Internal authored events,
including later note onsets, internal Off and natural input completion,
proceed normally until the consumer retires or the source naturally
ends. Cut and cancellation still retire the consumed sound.

The private mixdown no longer implements inherited release/fade
propagation or reconstructs artificial inherited events during seek.
It replays its ordinary internal timeline, while the containing voice
keeps its envelope/fade clocks. A passive Note Off source is exempt
from the live virtual indefinite-Off fallback cut. The renderer
continues to own actual voice lifetime and the existing transient
sound disposal barrier. Producer-side Cut tracking is retained for
this slice, with Off/Fade paths inert; cleanup of the obsolete
generic inherited-lifecycle API and Cut-tracker redundancy is
follow-up work after qualification.

Revised regressions now check private/direct Instrument release
parity, an outer fade spanning a later authored child note, flattened
control stopping at the PCM boundary, virtual past Off, and seek
reconstruction with the release/fade clock on the outer Instrument.
Direct PCM Off and NNA Off have no intrinsic release effect. A
direct PCM source without an authored explicit Fade duration has no
newly invented fade duration. Existing direct Sample/Synth Off
behavior and flattened event-source propagation are unchanged.

## R3d qualification follow-up

CI 47467960740 compiled and ran the suite. Three failures remained:
two strict/relaxed variants of the deferred flattened past-Off test
and the pre-existing authored Continue overlap test.

The flattened fixture contains a direct private Pattern voice with no
Instrument release configuration. After the flattened past-Off at
300 ms, its enclosing flattened event producer is stopped, but the
private PCM producer must still emit its own row-3 event at outer
frame 480 and reach its natural input completion at frame 840.
Its registration and displaced scope remain live at frame 780, then
must be reclaimed. Cut retains the previous immediate retirement
expectation. Updated the intermediate and terminal ownership/PCM
assertions, keeping strict/relaxed and block-size equivalence.

The authored Continue test also failed before the R3d semantic change.
The CI failure truncated the actual PCM sequence, so its first
incorrect frame is not yet established. Preserve the exact numerical
expectation and original [7,19,1] partition; additionally compare a
whole block and single-frame render, checking every frame with
explicit diagnostic values. Do not relax this test or attribute the
failure to an obsolete contract until the failing frame is identified.
No production code changes in this diagnostic follow-up. Desktop
acceptance remains on hold until exact-head CI is green.

## R3d qualification — intermittent Continue investigation

The diagnostic follow-up (a62106415652, CI 47471648706) passed
all tests, including AuthoredContinueKeepsOldPrivateProducerAndVoiceAlive.
No production code or numerical PCM expectation changed, so the two
previous failures cannot yet be called fixed. The owner requested
investigation before desktop testing.

Restore the original LINQ collection assertions and check them before
any additional rendering. Independently check every PCM value using
finite-value and absolute-error arithmetic, then NUnit scalar checks.
Collection-only failure after the independent checks is explicitly
distinguished from a sample mismatch; report the complete offending
slice. A synthetic exact waveform exercises the same constraint and
iterator types without production rendering.

Stress cases repeat 24 iterations each with reused and freshly built
song/schedule fixtures. Each iteration interleaves an unrelated
private/terminal release render, then tests five block partitions
(including the original [7,19,1], whole block and single frame).
Deliberately dirty the caller's output span and multiple shared
ArrayPool<float> size buckets using alternating NaN and finite
sentinels. This gives 240 stressed Continue renders, plus 48
predecessor renders and the original three. Pool rentals are not
guaranteed to reuse a particular buffer. Static audit confirms the
parent and child PlaybackSession.Render clear their destination spans,
and RenderSegment clears reused channel/displaced voice scratch
before use. That does not establish the absence of other defects.

No production behavior changes or weakened numerical assertions.
Exact-head CI pending; a passing stress run increases confidence
but does not explain the earlier failures. Desktop qualification
remains deferred while reviewing the investigation evidence.

## R3d qualification — assertion false positive isolated

CI 47473097890 failed exactly four cases, all in the same NUnit
collection assertion. The synthetic control, original Continue
fixture and both dirty-buffer stress variants (first iteration)
passed every independent numerical and scalar check. The synthetic
control's complete prefix consisted of twenty exact 0.5f values,
yet NUnit 4.3.2 rejected:

```csharp
float[] pcm = Enumerable.Repeat(.5f, 20)
    .Concat(Enumerable.Repeat(1f, 80)).ToArray();
Assert.That(pcm.Take(20), Is.All.EqualTo(.5f).Within(1e-6));
```

This reproduces the original failure without executing the renderer;
it is evidence of an assertion false positive, not PCM corruption.
The exact internal framework cause is not established. Remove the
unreliable collection constraints from this oracle, retain the
independent finite-value/error comparisons and every scalar check,
and retain all 240 stress renders. The earlier run aborted each
stress case at iteration zero, so full stress qualification remains
pending. No production changes or tolerance changes. Desktop testing
can resume after the exact-head full suite and stress cases pass.

## R3e — explicit zero Fade

R3d qualification: exact head 17baa6aaf70b, CI 47473743567 passed,
including all 240 dirty-buffer stress renders. Owner confirmed
desktop R3-M through R3-R passed.

Owner requests zero Fade as a valid duration. Explicit zero remains
distinct from a missing tone duration (inherit the Instrument-wide
default). The v1 manifest, captured binding, data/script Instrument
editors and NNA policy accept zero and continue to reject negative
durations. A nonzero UI input rounding to zero ticks remains invalid.

With no volume envelope, Off and NNA Off have no independent release
tail when Fade is zero. With a volume envelope, its ordinary Release
runs to completion; any residual nonzero gain ends at the exclusive
release-completion frame. This uses the existing immediate-Off or
completed-envelope retirement semantics, not a new anti-click
processing stage. NNA Fade with zero duration follows the ordinary
Cut displacement path (including its anti-click residue), without
entering Release; S76 uses the same resolved duration. The separate
S72 past-note fade duration validation is unchanged. Explicit zero
is safe in the existing gain calculations: elapsed >= length handles
a zero length before division.

Added tests for data/script zero-tone override and exact PCM release
boundaries, blanket NNA Fade and S76, persisted zero defaults and
tone overrides through round-trip and snapshots, and editor parsing
and tone-row commit. Existing UI visibility limitations remain until
the independent Fade editor layout slice. CI pending.

## R4a — independent Fade controls

R3e exact-head CI 47480964019 passed; owner confirmed desktop
R3-S through R3-X passed. Fade is now shown before NNA in the
Data Instrument header and tone grid and above NNA in the Script
Instrument editor and selected-tone form, without conditional visibility.

A blank tone Fade field (watermark Default) means inherit the
Instrument-wide duration, not 100 ms and not zero. Explicit zero
remains a real override. Choosing tone NNA Fade with no explicit
duration resolves the Instrument default at binding. No format bump:
the nullable duration field already represents inheritance. A generic
InstrumentSound without a definition duration resolves a missing
Fade action duration from available release/child configuration,
falling back to 100 ms when none is available.

Data Instrument header NNA selection commits the action immediately
using the previously committed duration; Apply Fade commits duration
without altering the action. Tone-grid edits update only the edited
component (action or duration), including whole-row selection ranges;
different pre-existing durations/actions must not be overwritten by
an edit of the other component. Script tone forms retain the existing
Add/Update commit boundary and display Default in the tone list.
Script expression save retains its existing combined save behavior;
the independent Apply Fade button does not save an uncommitted NNA
expression. No new history mechanism; existing history and stale
editor guards remain. CI and desktop qualification pending.

## R4b — commit Fade on focus loss and visit both grid subcontrols

R4a qualification: replaced obsolete Avalonia TextBox.Watermark
with PlaceholderText (a08b3ad28756, CI 47482356651 green).
Owner passed R4 desktop tests apart from arrow navigation skipping
the NNA dropdown, and requested removal of Apply Fade buttons.

Data and Script Instrument-wide Fade fields commit on LostFocus
or Enter; unchanged/invalid drafts do not create history entries
or audio revisions. Existing stale-editor guards apply. Suppress
commits during history replay/projection and teardown. Selected
Script tone forms keep their Add/Update transaction boundary.

Data tone grid column 5 contains both Fade and NNA. Horizontal
navigation now visits both controls in order (Fade, NNA, Volume
Envelope), including reverse movement; vertical navigation from
NNA retains its subcontrol. Text caret boundary checks and
whole-row selection remain intact. Popup close restores the actual
dropdown owner rather than the first control in the cell; row
refresh/history restore retain NNA focus when applicable.
Added headless keyboard regression and adapted Fade history and
validation tests to exercise focus-loss commits. CI pending.

## R4c — reject invalid dismissal and show focused ComboBox border

Owner reported R4-J through R4-O passed, but requested that invalid
outstanding numeric input prevent Escape/Document dismissal, and
that a focused ComboBox have the same highlighted border as a
focused TextBox. Exact R4b CI 47483329012 failed compilation because
the Script Instrument Enter handler lacked using Avalonia.Input;
correct that here before claiming CI qualification.

Both Instrument editor back routes use a validation guard. A valid
focused auto-commit numeric draft is committed before dismissal;
invalid Fade, pitch/index or lookup input blocks dismissal, preserves
the last authored value and focuses the offending input with a
diagnostic. Data row invalid numeric drafts are tracked by projected
row/column identity rather than visual control lifetime, so recycling
or reprojection of the same row does not erase them. An explicit
structural reprojection removing a row discards that row's draft.
Invalid entry-row fields also block deferred entry publication.
Lookup and Script tone Add/Update retain their existing explicit
commit model: invalid numeric fields block dismissal but valid
unapplied forms are not implicitly published. Script source save
prompts remain unchanged. Script Instrument message area is docked
outside its scroll viewer so diagnostics stay visible.

Global desktop Fluent styles target only the ComboBox body template
borders Background and HighlightBackground when focused, using
TextControlBorderBrushFocused and TextControlBorderThemeThicknessFocused
(the same resources as the TextBox template). PopupBorder is untouched.
This applies application-wide, not just the Instrument grid. Headless
tests exercise both back routes, invalid row draft reprojection,
valid zero correction, and focused border equality in light/dark
themes. Exact-head CI and desktop visual qualification pending.

## R4d — selected Script Instrument tone leave decision

R4c exact-head CI 47484616669 passed; owner confirmed R4-P
through R4-W passed. A selected Script Instrument tone with an
unapplied form now prompts on Document or unhandled Escape:
Update Tone, Discard Changes, Cancel. Prompt before validating
the tone. Cancel (also title-bar dismissal) preserves all drafts,
returns focus, and leaves authored state untouched. Discard restores
the selected tone's authored form, does not validate or publish its
draft, and continues the ordinary back action. Update uses the same
validation, selected-tone history transaction and document publication
as Update selected; on failure focus the offending field and retain
the diagnostic and draft. On success the update is one authored
history operation. Modal continuation verifies document revision,
selected tone identity and the staged form before update/discard.

Separate Instrument-wide Fade remains an auto-commit field with
its own dismissal validation. Separate expression drafts continue
through the existing script-source prompt. An insertion form with
no selected tone is not automatically added on departure; the
selected-tone prompt does not apply to it. The prompt is scoped to
the two editor back routes, not arbitrary document replacement or
tone-list selection changes. Added headless coverage of Cancel,
window-close cancellation, invalid pitch/Fade Update, invalid
Discard, clean departure, valid Update, revision count and Undo.
CI pending.

## R5a — retire superseded private lifecycle plumbing

R4d exact-head CI 47485546113 passed; owner confirmed R4-X
through R4-AC passed. The owner-approved private PCM contract
(R3d) renders the inherited lifecycle interface obsolete. Remove
IInheritedLifecycleSound, stopped-descendant end projection,
and inherited EndInput/Fade reconstruction arguments. Keep
the ordinary session EndInput path, including final release
and indefinite-source retirement, and the nonrecursive
RequestFadeOfActiveVoices overloads (including elapsed fade).
Native seek still reconstructs the ordinary child timeline.

Private producer tracking now handles Cut only: retain displaced
non-Cut invocations and existing identity/registration retirement,
skip private scope/past/broadcast Off and Fade without constructing
no-op affected lists. Retain producer-side Cut scheduling and
cancellation; removing the Cut tracker itself would require a
separate ownership proof. No change to the renderer's ordinary
Off/Fade/Cut or flattened event routing. The sequencing engineering
log explicitly identifies its older inherited-release descriptions
as historical. Existing recursive lifetime, native seek, past-note,
registration reclamation and export tests are the regression gate.

CI pending. Further qualification of live-edited Synth Source
volume release transitions and nested Multi/replay remains separate;
do not claim full issue completion on the basis of this cleanup.

## R5a qualification and R5b — live Source Volume release boundary

R5a test-only compile correction 8de88bec3953 retained voice-local
elapsed-release coverage and discarded-prefetch end-input/cancel
coverage. Exact-head CI 47488255548 passed both jobs. Owner confirmed
R5-A through R5-E passed (private PCM Off, NNA Fade, Continue, Cut,
and the private bare looping Sample fixture).

R5b audit: PrepareBoundSourceLifetime recomputes the release projection
on each render block and end query. The outgoing live Volume curve
is discarded when its 100 ms transition finishes. Previously this
could forget its contribution to a deferred secondary Fade start,
move the start backward, and prematurely retire the Source in a
partitioned render. Preserve the projected fade start (and zero-end
silence boundary) for the same child Off origin and elapsed age.
A different release origin/age or rebuilt invocation is projected
afresh. Existing native EOF, Filter tails and live-edit eligibility
are unchanged. This retains the already implemented R3b policy:
if an outgoing audible curve outlasts the revised release, the
independent Fade starts when that contribution ends; a revised zero
endpoint needs no secondary Fade.

Added a constant looping PCM oracle for five old/new endpoint and
release-length combinations, each with whole, single-frame, 7- and
31-frame partitions and repeated exclusive-end queries. It verifies
every frame including the 100 ms smoothstep transition and 40 ms
secondary Fade. CI and desktop qualification pending. Nested Multi
and replay qualification remains separate.

## R5b qualification — preview control limitation and post-Off editing

Exact implementation HEAD b6e4b0437943, CI 47489502411 completed
SUCCESS, including the five endpoint/partition regression cases.
Owner reports R5-F through R5-H are not practical through the
existing Hold/Latch preview controls: Hold releases on loss of
focus and Latch offers Cut/replacement, not an independent Off.
Withdraw those desktop procedures as written; do not count them as
physical passes. The deterministic overlap oracle remains qualified.
A separate explicit Latch Note Off gesture could be useful later.

Owner's R5-I fixture: Synth #1 Oscillator -> Multi x7; Script
Instrument #9 selects #1 with Node Volume #11 (sharp attack, single
sustain at 0.92 at 37 ms, release to zero just after 12 s); Synth
#10 multiplies Source #9 by Node Envelope #8 (sharp attack, 150 ms
triangle PingPong sustain, later an explicit release node). Owner
observed that editing #8 during an audible release affected that
release. This is a graph Envelope edit, not a live edit to the
Instrument's bound Volume #11. Do not classify it as a failed
independent Instrument release test or a frozen-release pass.

PR #12 C2/C4 documents and tests conservatively refuse changed
audible graph Envelope curves after Off in eligible bounded-output
graphs. This was a migration/lifetime limitation, not an intrinsic
musical rule. Current FmSynthSound initializes
_statelessAudioPathNodes only when _canFadeBoundedOutput is true;
the latter excludes Instrument-backed Source nodes. Thus #10's
graph Envelope #8 can bypass that particular refusal (and the
associated bounded output smoothing), consistent with the reported
observation. This is a source-level explanation, not reproduced PCM
evidence. Source-local Instrument Volume migration has separate
admission rules. Owner questions the need for release-edit refusal;
do not broaden/fix that policy silently under #93. A later policy
review should preserve Off origin, release progress, gain continuity,
updated end projection and existing structural generation boundaries.

Transient separate observation: initially #10 sounded normally
with Source as output but very low-pitched and almost inaudible
with Multiply as output. Reopening editor resolved it; reconstructing
the Synth did not reproduce. Exact prior revision/preview state and
other diagnostics unavailable. No established cause or fix. If it
recurs, capture graph, active note generations, fresh-vs-existing
note behavior after output switch, and status before reopening.

Nested Multi and replay qualification remains outstanding. No merge
authorization and no production change in this qualification note.

## R5b follow-up — owner observations and deferred work

Qualification-log HEAD 9cd33ed8e46e, CI 47532079487 completed
SUCCESS. Owner adds that F8, switching the output, and changing
Multiply to Add did not resolve the transient near-inaudible
low-pitched audition; reopening the editor did. Status bar was not
observed. Switching to Pattern playback would probably reset the
same context, so it is not a reliable test of the transient state.
No known trigger or reproducible case. Monitor rather than make a
speculative fix.

Owner proposes permitting live release Envelope edits that preserve
duration while retaining the old curve for incompatible changes.
NodeEnvelopeCurve.HasSameFrozenTimelineAs already checks exact node
times, sustain mode/boundaries and terminal zero policy while allowing
value changes. It is a conservative starting point, not a complete
release-migration proof: keep elapsed release, projected end/Fade
boundary and outgoing gain continuity (including edits near EOF).
The existing Source-dependent audible-path classification inconsistency
and safe admission/smoothing deserve separate qualification. See
the new TODO; no live migration policy change under #93 here.

Owner also reports the Synth #10 -> Script Instrument #9 -> Synth #1
Oscillator/Multi x7 fixture could sustain only two concurrent preview
notes before frame-processing time exceeded its frame-duration budget.
No timing trace, sample rate, block size or quantified overload margin
was supplied. This is an actual desktop performance observation, not
a measured universal limit or established regression. Source audit
suggests repeated generic per-frame nested Render and lifetime queries
as candidate costs, particularly EvaluateOneSource's post-render
IStreamingFiniteSound.GetEndFrameExclusive and RenderMultiConstituent's
release/end checks. Profile the exact graph and matched direct
Multi baseline before optimizing. Record as separate performance TODO.

## R5c — nested Multi and replay independent release oracle

Owner clarifies deferred live release editing must permit moving
ordinary intermediate node timestamps, because mouse edits cannot
reliably change only one axis. Preserve effective sustain endpoints,
loop mode, final time and terminal zero policy, not every node
timestamp. Existing HasSameFrozenTimelineAs is deliberately stricter
and must not be reused unchanged as this future admission rule.
Keep separate from issue #93.

R5b qualification follow-up HEAD 6b024d942ad3, CI 47533474196
completed SUCCESS. R5-F through H withdrawn, R5-I separate policy
observation; no further inaccessible physical procedure.

R5c adds a renderer qualification oracle for Instrument Source under
one and two normalized, phase-aligned Multi levels, optionally
wrapped in another Synth Source. Compare a nonconstant four-frame
loop against analytical gain at every absolute frame: inclusive
Volume Release endpoint, secondary Fade only when nonzero, inherited
elapsed release age (including reconstruction already in Fade).
Check whole and split release blocks and rebuild the same note after
EOF from held, release, Fade and terminal positions. Native PCM
position must follow ordinary replay, not the elapsed release age.
No production DSP changes in this probe. Exact-head CI pending;
randomized phase offsets and full Pattern/manual/export parity are
not claimed by this oracle.

## R5c correction — inherited Fade age must not attenuate held replay

CI 47534479746 at 92bdb7c7ba93 compiled and ran the new tests;
six cases passed, but elapsed release age 7 (already in secondary
Fade) failed replay from target 0 at frame 7, before Off at frame 8:
expected 1.0, observed 0.833333313. Initial live rendering passed.
The native release envelope correctly gates age on Off, but the
post-filter ReleaseFadeGain did not: its projected origin is frame
6 because the reconstructed note is already two frames into Fade
at Off. Gate Fade gain on the same actual released predicate as
Volume. Preserve the unclamped Fade start for correct age at Off.
Clamp only its projected silence endpoint to graph Off, so even
a fully exhausted reconstructed Fade cannot remove the held prefix
during replay. Natural EOF remains an independent earlier bound.
Extend the oracle with exactly exhausted Fade, over-age Fade, and
over-age permanent-zero Volume cases. CI pending; do not claim
qualification before exact-head validation.

## R5d — ordinary Pattern, single-step, arrangement and offline PCM

R5c correction HEAD 92a724eb13a1 completed CI 47535237507
SUCCESS, including all ten nested Multi/replay cases. R5c complete
within its deterministic scope.

R5d adds eight shared-document parity cases using actual production
request factories for traced F6, manual row enqueue, ordinary root
Sequence and OfflinePlaybackRenderer. Compare every frame of a
four-row 480-frame logical body to a separate analytic amplitude
oracle, not merely each other. Data/Script Instrument, direct and
Synth Source binding, nonzero/zero terminal Volume, direct NNA Fade
displacement followed by explicit Off of the replacement. Manual
rows delivered at exactly the ordinary 120-frame row boundaries;
different PCM partitions (480/13/29/17) deliberately cross release
and retirement boundaries. Graph Source does not inherit selected
Instrument NNA. Offline logical body only; no invented equivalence
between indefinite manual idle and offline end-input tail policy.
CI pending, no production change in this qualification probe.

## Original proposed implementation rules (historical)

These are preserved as the initial implementation questions, not the current contract. The R1–R5 decisions and final ledger supersede them, including positive-only validation and inherited private lifecycle.

- Keep existing positive-duration validation initially. Decide whether zero
  is a legitimate immediate fade or an explicit disabled/inherited setting
  before relaxing validation. Do not silently coerce invalid text.
- Resolve duration independently from action; document the hierarchy of
  instrument-wide, tone and child values, including the meaning of existing
  UseToneNna/Inherit. The legacy top-level duration is already persisted even
  when inactive; legacy non-Fade tones have no stored duration. Decide
  explicit defaults/inheritance and backward playback compatibility before
  assigning a new duration to old non-Fade tones. Do not equate missing data
  with an authored zero. Prefer existing names as compatibility aliases,
  and keep v1 unless a genuine format incompatibility is established.
- Bind the release duration immutably at note creation, including tone
  selection and recursive sound preparation. Do not change an already
  sounding voice's configuration via later authoring edits. No allocation
  or script compilation on per-sample paths.
- Keep release-fade and NNA/past-fade semantics distinct. Do not turn
  Note Off into NNA Fade or trigger recursive Fade commands just to make
  an outer post-release gain ramp. Explicit past-note Fade behavior
  remains unchanged unless a specific contract is agreed.
- When an automatic release fade is configured, keep the terminal source
  capable of supplying PCM throughout the applicable volume release and
  fade; allow genuine natural source exhaustion. Preserve independent
  Synth/child release clocks. Account for local volume envelopes without
  sustain loops as well as those with sustain, and filter tails.
- Use the real finite release completion boundary. For a nonzero node
  endpoint, the secondary ramp begins with gain 1 at the exclusive
  completion frame, reaching zero after the configured duration; no
  duration consumed earlier. If the envelope completed while held,
  determine the exact Off boundary without artificially replaying release.
  Handle suspended envelopes and elapsed inherited release reconstruction
  without advancing historical clocks or restarting a completed stage.
  An unbounded script does not have an invented completion time.
- Preserve negative/non-normalized terminal values, multiplicative gain,
  one-shot Off, current note volume edits, Cut, cancellation and
  retrigger. A later explicit Fade on a releasing voice must not restart
  release or cause an upward gain discontinuity. Decide the interaction
  before implementing it. Natural EOF and filter-tail retirement remain
  bounded; no artificial PCM synthesis or infinite-tail regression.

## Original incremental implementation and qualification plan

| Slice | Scope | Qualification |
|---|---|---|
| R0 | Audit, design index and existing NNA Fade oracle | Node and script varying-sustain PCM; CI |
| R1 | Independent authoring/binding model, duration precedence, compatibility | Roundtrip legacy/new, both Instrument kinds, tone-grid copy-on-write/drafts, history, imports/duplication, immutable selection |
| R2 | Shared terminal voice Off and fade lifetime | Actual looping Sample and Synth, no envelope; finite zero/nonzero node endpoints; no-sustain node; finite/unbounded script; source EOF; exact frame, arbitrary block size, repeated Off and retrigger |
| R3 | NNA Off/Fade, explicit past Fade, S76 and recursive lifecycle parity | Both Instrument types, displaced voice, varying sustain, virtual/scoped, nested flatten and private mixdown, inherited release age/seek, export and manual-row PCM parity |
| R4 | Always-visible Fade controls before NNA, independent commit | Header and tone layouts, every NNA action, invalid draft, Undo/Redo, save/reopen, stale-editor checks, desktop listening |
| R5 | Final documentation and complete qualification | CI exact head, owner desktop acceptance, issue/PR reconciliation, explicit merge approval |

The slice ordering can be refined as dependencies become clear. Keep #86
(friend assemblies) and #94 (recursive definition generations) separate.
No new production behavior, new file schema or desktop acceptance claimed
by R0.

## R5e — final contract and qualification ledger (2026-12-05)

**Current behavior** (supersedes earlier provisional sections):

- Fade is always visible before NNA at Instrument and tone level for
  both Data and Script Instruments. Zero is valid, blank tone duration
  inherits; negative/nonfinite or positive input rounded to zero ticks
  is invalid. The v1 persisted names remain `nnaFadeDuration` and
  nullable tone `Nna.FadeDuration`, with a 100 ms default for legacy
  missing Instrument fields. An explicit selected-tone duration takes
  precedence over the Instrument-wide default; action selection is
  independent. Generic adapter fallback retains child configuration
  when no default or tone duration is supplied.
- Explicit Off and NNA Off share the release lifecycle. Without Volume,
  the bound independent Fade begins at Off; with Volume, normal release
  completes through the terminal node, then nonzero residual gain
  fades from the exclusive completion boundary. Zero endpoints need no
  secondary Fade. A finite curve already completed while held has no
  redundant release traversal. Unbounded script release has no invented
  deadline. Zero duration leaves ordinary envelope release intact but
  adds no further tail. Natural EOF and applicable Filter tails remain
  independent constraints.
- NNA Fade and S76 preserve the displaced note's sustain, multiply it
  by immediate independent gain decay, and never send Off; zero uses
  ordinary Cut including anti-click. Continue and Cut remain distinct.
  Explicit past-note Fade/S72 retains its separate captured duration.
  Repeated Off is one-shot; pause/resume, seek and replay preserve the
  release age, retrigger resets note-local clocks. Off and an explicit
  Fade may multiply without restarting either.
- A Synth-bound Instrument contributes its selected tone envelopes,
  Filters and independent release gain, not its selected NNA action.
  Post-gain silence and outgoing live Volume transitions preserve
  exclusive release boundaries across PCM partitions. Reconstructed
  age takes effect only from the actual Off coordinate, not during
  replay of held history.
- Flattened Pattern/Sequence event composition retains scoped
  descendant ownership; Off/Fade/Cut route through that event
  composition but stop at private PCM boundaries. A private PCM
  Pattern/Sequence has no intrinsic Off or Fade; it keeps generating
  its authored child events, including subsequent notes and their own
  releases, while the enclosing voice applies its own gain. Cut or
  consumer retirement disposes the private invocation. Native seek
  reconstructs ordinary child playback, not inherited private lifecycle.
- The UI commits valid auto-commit drafts on Enter/focus loss, refuses
  dismissal with an outstanding invalid auto-commit draft and focuses
  the invalid field. A dirty selected Script Instrument tone prompts
  Update Tone / Discard Changes / Cancel before validation; only Update
  validates the tone draft. Undo/Redo preserves independently edited
  duration and action. Separate insertion and script expression drafts
  retain their existing policies.

| Qualification | Evidence / disposition |
|---|---|
| R0–R2 | Existing NNA sustain regression, independent bindings/persistence, exact release PCM, pauses, retrigger, EOF, zero/nonzero endpoints; owner R2-A–G passed including Synth-selected source |
| R3 | Owner R3-A–H and revised R3-M–R passed, both Instrument kinds, Synth-bound NNA occlusion, private PCM lifecycle; R3-I–L superseded, not failed acceptance; R3d assertion false positive isolated and 240 stress renders green; explicit zero implemented/qualified |
| R4 | Owner editor qualification through R4-AC passed; selected-tone modal, independent controls, focus, validation, commit/history |
| R5a | CI 47488255548 green; owner R5-A–E passed on revised private PCM contract |
| R5b | CI 47489502411 green, 20 deterministic transition/partition renders; R5-F–H withdrawn as inaccessible with current Hold/Latch gestures, not claimed as manual passes; R5-I prompted separate live-edit policy review |
| R5c | CI 47535237507 green, ten nested Multi/replay cases, 40 initial and 200 replay renders; inherited-age-before-Off defect corrected |
| R5d | Exact production/test HEAD bc382f56cfa1935b7b011e170a1369d48bb43a2e, CI [47536835559](https://github.com/logiclrd/Heresy/actions/runs/47536835559) completed SUCCESS, Release and Linux ARM64 jobs; eight cases / 15,360 frame comparisons through F6, single-step, Sequence and offline logical body |
| R5e | Documentation reconciliation only; exact final HEAD CI required before merge |

No additional owner desktop procedure is required by this bounded
qualification. Do not claim exhaustive physical-platform, all graph
topologies, live release-edit migration or realtime capacity coverage.
The transient low-pitched audition has no established trigger or fix;
recursive Synth throughput and compatible release-envelope editing
(including intermediate timestamp changes) remain separate TODOs.
Issues #86 and #94 remain independent. PR #96 must not be merged
without explicit owner authorization.

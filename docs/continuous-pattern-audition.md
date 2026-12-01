# Continuous Pattern audition (#89)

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
The late-delivery policy should be verified for ongoing row-scoped
tick operations (including whether retriggers continue beyond nominal
row duration); finite delayed/cut operations must never execute twice.
Children retain their ordinary schedules. Preserve actual F6 reference
behavior and same-deadline ordering. Do not implement a separate
effect interpreter or pretend the acquisition refactor implements
manual delivery already.

S1 exact-head CI #46565295870 passed. S2a changes only row acquisition,
not transport or keyboard behavior. No desktop acceptance needed yet.

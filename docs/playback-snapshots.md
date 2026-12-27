# Playback snapshot freshness and authoring feedback

Heresy's realtime playback prepares a detached compatible base from the
authoring document. Ordinary automatic Pattern/Sequence playback and
interactive recording (M5c) share the revision-aware musical head.
Compatible Data Pattern rows can publish after completed authoring
operations; each acquisition sees a complete prepared immutable catalog.
Already acquired rows, pending events and existing recursively pinned
invocations remain immutable. Structural changes keep the ordinary head
on the old compatible base and prevent false editor mapping until an
explicit restart. Offline/export and legacy non-revision-aware requests
retain their frozen snapshot behavior. The device has an independent
lifecycle.

## Separate document and audio revisions

`SongDocument.MarkChanged(affectsAudio)` increments `DocumentRevision`
for every change, but increments `AudioRevision` **only** for
audio-affecting changes. `DocumentWorkspace.IsModified` compares the
document revision against the last saved revision. The playback freshness
indicator instead compares the frozen snapshot's audio revision with
the **same authoring document instance**. Saving a modified file does
not refresh an old playback session; reorganizing the tree or other
layout-only authoring changes do not make current playback stale.

`SongDocument.Changed` is published after revision increments, on
the caller's thread, with an `AffectsAudio` classification. MainWindow
subscribes to its current workspace document, moves that subscription
when New/Open successfully replaces the document, and detaches on close.
Asynchronous edit notifications from a replaced document cannot update
the new document's display.

## Transport/session identity

`IPlaybackSnapshotTransport` exposes
`CurrentPlaybackSnapshot` and `PlaybackSnapshotChanged`; the snapshot
contains a monotonically increasing transport generation, the **original
authoring `SongDocument` reference**, and the
audio revision of the installed base or last accepted compatible
automatic catalog, with explicit preparing/incompatible/preparation-failed
status for automatic playback. `SongPlaybackTransport` publishes this snapshot only after
a successful background session start, clears it on Stop/failure,
and replaces it on a subsequent successful Play. Events are isolated
from faulty subscribers and are never invoked inside audio callbacks.
`LazySongPlaybackTransport` forwards subscriptions without opening SDL
merely to read the initial inactive snapshot.

For live note audition, Note Off and other existing-note commands
continue using the existing session after an audio edit. Direct Synth
edits may be compiled and published through a revision-aware overlay,
allowing compatible held voices to migrate and new direct Synth notes
to use revised definitions **without replacing the session's base song
snapshot**. Other sounds can still belong to the original snapshot;
a non-Synth note start that cannot use the overlay normally takes the
conservative fresh-source path. Plain direct Sample starts with only the
supported lifecycle commands may reuse the existing source across Data
Pattern note/source/volume-only changes when the same document's
`AuditionPreparationRevision` still matches. The full frozen audio revision
does not advance. Other audio edits, scoped/filtered/recursive starts and
different authoring document identities retain conservative refresh rules.

## Compatible manual Data Pattern revisions (#94)

Manual 4/8/note/chord gestures synchronously capture the authored row,
channel mask, occurrence identity and exact logical song revision before
the asynchronous command gate. Compatible Data Pattern edits publish
detached immutable contents in a complete catalog view, sharing unchanged
rows and definitions. Other definition types remain supplied by a shared
frozen compatible base. M5c ordinary realtime F6/F5/F7 uses these same
compatible catalogs, captured on completed document mutations rather than
a stationary-row request. Export remains frozen.

The persistent manual root adopts the captured revision at the accepted
row boundary, preserving musical/effect state. Ordinary recursive
invocations pin their own birth revision transitively: future flattened
descendants, future Sequence orders, pending events, private mixdown
factories and Instrument-selected recursive tones resolve in that view.
Retained private voice seek/replay reuses its original view. Retired
recursive-producer Q resurrection is not supported.

Each revision's parametric expression map is prepared before delivery,
with unchanged delegates shared where possible. The PCM worker only
looks up the already-prepared evaluator. Preparation failure or canceled
input cannot fall back to stale content. Incompatible preparation,
membership or root Sequence edits and F8 still retire the session.
Snapshot counters describe the original compatible base, not necessarily
the age of individual recursive invocations. See
[continuous Pattern audition](continuous-pattern-audition.md) and
[revision publication](recursive-pattern-generation-publication.md).

## Compiled program ownership and live event time

Script Pattern/Sequence definitions own version-local nonpersistent prepared
factory holders (separate ordinary/editor-trace slots). Script Instrument
selector, pitch and NNA expressions and Script Envelope expressions each own
independent scalar delegate holders. Matching snapshot clones share the
corresponding holder even before compilation, not mutable invocation or sound
state. Actual compilation-input changes replace that holder; independent
objects and disk-loaded definitions start with independent holders. Pattern
dimensions affect Pattern compilation; tone data, fade/release bounds and
other non-code parameters remain snapshot-local. Preparation publishes
immutable code or deterministic failure once, off PCM; unexpected failures
remain retryable. No cross-song cache or new assembly unloading policy.

Tracker note entry and held-preview gestures carry their original monotonic
timestamps into the live producer. A finite cohort of input captured before
the first producer observation retains relative ceiling-rounded sample-frame
deadlines; render blocks split at deadlines, with each command batch and
ordered Synth publication intact. Later input reanchors to the earliest
available frame, without overtaking pending events; continued input during
replay may remain delayed and cross-cohort spacing need not be preserved.
Untimestamped programmatic events retain immediate-boundary semantics.
Explicit Stop/Play invalidate pending input before the transport gate;
in-flight preparation need not be interrupted, but stale events must not
subsequently apply. Continuous 4/8 and entered note/chord row acquisition
is implemented in #89 and revision-aware in #94 as described above.

## User-facing status

The bottom status bar presents a quiet indicator **separate from the
unsaved-file asterisk**:

- Hidden when no session is active, or the current document's audio
  revision matches the playback snapshot.
- **Playback snapshot is older** after an audio-affecting authoring edit.
  This describes the immutable *base session snapshot*, not proof that
  every sounding note uses an old definition: compatible live Synth
  edits can already have reached held voices, and subsequent manual row
  gestures can start recursive invocations from newer Data Pattern revisions. Since other
  voices or Sound definitions may still reflect the original snapshot,
  the indicator must not be hidden or the base revision advanced just
  because some Synths were published. Restart playback to refresh the
  entire session. The tooltip explains this distinction.
- **Playback uses another song** when New/Open replaces the active
  authoring document while audio from the old document is still playing.

Snapshot events are posted to Avalonia's dispatcher, with monotonically
increasing generations to reject stale out-of-order posts; document
change events also dispatch when necessary. The indicator does not
mutate the running snapshot and neither changes the PCM worker nor
assumes the song file was saved.

Regression coverage includes layout-only versus audio edits, a
successful second Play reset, stopping, failed replacement, live
Note Off versus new-note refresh, distinct document identity and
lazy transport subscriptions.

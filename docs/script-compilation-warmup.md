# Background script compilation and preparation progress (#88)

## Goal

Open a module normally, then automatically populate its ordinary compiled
script caches off the UI thread. Reuse unchanged code for subsequent playback
and show a temporary non-modal compilation progress indication. Do not wait
for warmup to complete before enabling editing or accepting playback input.
Accepting playback input is not immediate audio: playback must complete all
required compilation and remaining preparation before producing audio.
Speculative warmup only reduces outstanding compilation work; on-demand
preparation retains its existing validation and playback prerequisites.

## Slice 1: shared compilation-only preparation

The #84 per-definition/version holders are the ownership boundary. A frozen
SongDocumentSnapshot shares these holders even when empty. An edit to a
compilation input replaces the authoring holder; unrelated objects, separately
loaded documents and old versions cannot be poisoned by a background worker.
Never compile against mutable authoring definitions. Capture the detached
snapshot on the document-owning thread, then hand it exclusively to the worker.

ScriptCachePreparation supplies the same compiler/binding operations for
playback and background warmup. Keep playback's original validation order
(including eager scalar diagnostic propagation) and invocation-local state.
ScriptCompilationWarmup.Prepare takes a detached snapshot and prepares only
ordinary Pattern and Sequence factories, the Instrument selector/pitch/NNA
evaluators (three slots), and the Envelope evaluator (one slot). No execution,
sample I/O, audio device, graph construction, render session, or persisted
mutation. The method is synchronous by design: the caller schedules it on a
preparation worker. Instrumented F6 editor slots remain demand-driven; the
resolver-local parametric-expression dictionary is not a reusable holder and
is not included. Their cost is not counted as completed warmup.

A fixed count of initially empty slots is reported, first 0/total and then
one completion per satisfied slot. Deterministic failed slots count as
prepared and retain the existing diagnostic; don't abort warmup for invalid
user scripts. A competing playback worker can satisfy the same holder before
the warmup reaches it. Existing lock-protected publication prevents duplicate
compilation of a given slot. Unexpected compiler exceptions propagate, with
earlier entries retained. Cancellation is cooperative between slots; neither
Roslyn compilation nor a holder-lock wait is forcibly interrupted. Tests cover
slot counts, diagnostics, identity, revisions, edit isolation, cancellation
and real PCM playback reuse.

## Remaining slices / proposed coordination

2. Wire a single owned warmup worker to successful document identity changes
   (including open/recovery and applicable startup paths), not every tree
   refresh or note edit. Capture a detached snapshot on the owner thread.
   New/Open/Close/undo document replacement invalidate the previous generation;
   stale completion or progress never changes current UI. Cancel old work
   between slots, retain already prepared holders; no modal dialogs, document
   dirtying or implicit audio. Explicit playback takes precedence, cancels
   or yields speculative work at slot boundaries, never awaits an entire
   warmup queue. Playback may still wait for an overlapping compilation in a
   holder; investigate cancellation/priority interaction in the integration
   slice. No parallel fan-out or global cross-song cache. Editing during
   warmup is safe; changed inputs compile on demand. Automatic recompilation
   on every edit is not included in this initial scope.
3. Expose a common preparation progress contract for actual cold playback
   (including on-demand instrumented slots and other noncached preparation).
   Keep compile counts honest and use an indeterminate phase where no exact
   work total is known; distinguish warmup, demand preparation, and playback.
   Marshal/coalesce updates off the PCM and SDL callback paths, isolate
   generations, clear on success/failure/cancel/replacement. Fast cached
   requests should not flash an indicator.
4. Add the bottom status-bar indicator, bold "Compiling scripts…" and a
   classic segmented bar. Use actual completed/total work, hide when idle;
   choose visibility delay and size in the UI slice. Preserve keyboard focus,
   existing playback status/diagnostic messages and window layout.

## Qualification

Slice 1 is an infrastructure-only change; no automatic module-load worker or
visible progress bar yet. Later desktop acceptance should include cold open
with many scripts, immediate play during warmup, editing while warming, rapid
module replacement, failure/cancellation and warm playback. Existing #84
timing, continuous SDL device, script sandbox and snapshot semantics remain
unchanged.


## C2 implementation and exact C4 appearance

C2 starts automatic warmup at MainWindow.TrackWorkspaceDocument when authoring
document identity changes (initial window, successful open/recovery, New and
song history replacement). Normal same-document tree refreshes and edits do
not restart it. DocumentCompilationWarmup captures snapshots synchronously
on the owner thread; skips songs with no unprepared ordinary slots; serializes
speculative workers across replacement; exposes a generation-tagged coherent
state for future UI polling; catches unexpected errors in state without modal
dialogs. Explicit F5/F6/F7 and tracker/ad hoc, Synth and Sample preview entry
points cancel speculative work before transport submission; no waiting for
the full speculative queue. Close cancels without joining. A current Roslyn
invocation or cache-lock wait remains noninterruptible; actual playback may
wait for that overlapping slot. No priority guarantee for unrelated render
export or live dependency publication in this slice. No visible progress yet.

Owner measured a period InstallShield progress bar and specified exact style:
- Each filled tick 11 x 17 pixels; horizontal spacing 2 pixels (pitch 13).
- Overall outer height 21 pixels: one-pixel border on all four sides,
  enclosing a 19-pixel client area. A one-pixel background margin on every
  side of the block area leaves the 17-pixel-tall ticks. At 100% scaling,
  the first block starts at (2, 2), and its successors at (2 + 13*n, 2).
  For N whole ticks with no trailing inter-tick gap, outer width is 13*N + 2 pixels.
- Light: fill #000080, background #D4D0C8, top/left #808080, bottom/right #FFFFFF.
- Dark: fill #0000C0, background #202020, all four edges #C0C0C0.
- Preserve exact discrete rectangles, no partial-width ticks. Implement at
  nominal 100% DPI using DIPs and device-pixel snapping at scaled DPI; verify
  rendering in the UI slice. Use effective application theme.
- Exact width/number of ticks and visibility policy remain C4 design details.

### C2 acceptance clarification

An immediate playback request during warmup is accepted without waiting for
the speculative queue; the requested audio must still wait for its required
cache entries and other preparation. Do not bypass those requirements or
imply audio is available before compilation completes. C2-A/B owner checks
were marked passed; remaining desktop checks are not yet confirmed.


## C3 implementation: demand preparation progress

C2 desktop acceptance: owner confirms all six tests passed, including
responsive editing, switching modules, clean saved state and prompt shutdown.
C3 observes the original preparation order rather than eagerly compiling a
second plan. A worker-owned reporter inventories initially missing reusable
holders (including the selected instrumented Pattern/Sequence variant for F6).
Actual compiler completion satisfies each planned holder once, including
deterministic failed slots and slots concurrently prepared elsewhere.
Cached ordinary slots do not count as pending work. Counts are monotonic for
one operation. The CompilingScripts phase denotes outstanding planned
compilation, not necessarily continuous Roslyn activity: intervening direct
sound preparation may occur. Resolver-local parametric compilation is
explicitly indeterminate (CompilingExpressions), rather than assigned a false
percentage; other source construction is PreparingAudio (indeterminate).
Direct Synth republication counts only scalar slots, as before.

PlaybackRequestAudioSourceFactory publishes immutable snapshots only while
Create/PrepareLiveSynthSource is active, and clears them on success/failure
via scope disposal. Preparation callbacks are detached from the sound resolver
before it reaches the PCM worker. SongPlaybackTransport binds the progress to
the actual authoring document and request snapshot; explicit replacement,
stop and disposal invalidate the old presentation. This does not interrupt
existing noninterruptible preparation or change audio cancellation semantics.
The lazy facade forwards polling without constructing an audio backend.
The main-window UI in C4 must ignore progress for a different document,
poll/coalesce this state alongside DocumentCompilationWarmup.State, and hide
fast cached preparation. No UI dispatch or progress reports during PCM/SDL.
The C3 scope reports source/plan creation, not native device startup or
authoring snapshot capture. Automated checks cover cold/ordinary warm/F6
counts, failure/stop clearing, and lazy initialization. No UI indicator yet.


## C4 implementation: main-window presentation

The existing bottom status bar owns a rightmost noninteractive indicator;
its content has a stable minimum height of 21 DIPs whether the indicator
is shown or hidden. A UI DispatcherTimer polls every 50 ms only while the
window is open. No audio callback or compilation worker posts UI work.
Demand preparation for the current authoring document wins over warmup;
foreign document demand progress is ignored. Document identity replacement
resets presentation synchronously; operation replacement, stop, failure
and completion clear it on the next poll. No audio behavior changes.
An operation must remain observable for 150 ms before it shows (polling
adds up to one interval to initial detection). Phase changes within one
operation do not restart this delay. Separate operations, including
warmup-to-demand transfer, start their own delay; the bar may briefly hide
and restart with the new outstanding total. Counts are genuine, not
smoothed or padded. Unknown totals and expression/audio phases use the
empty framed bar with explicit phase text rather than fake animation.
The label is bold and includes completed/total when determinate. Normal
status text and diagnostic controls are independent.

The bar has ten full ticks, outer width 132 and height 21 DIPs. One-pixel
border, one-pixel inner background margin, 11 x 17 ticks spaced two pixels
apart (pitch 13), including the rightmost inner margin. At 100% DPI these
are exact pixels; at other scales the control uses layout rounding and
rounds rectangle edges to device pixels. Light/dark colors follow the
owner's specified palettes exactly, and effective theme changes invalidate
rendering. The bar uses floor(completed * 10 / total), clamped to [0,10].
No forced 100% frame or minimum display duration. Physical styling and
DPI acceptance still required.

C3 exact-head CI #46557731343 passed. C4 tests exercise the real indicator
control, tick geometry, palette, delay, priority, phase changes and
replacement; desktop acceptance remains separate.


## C4 layout refinement (owner feedback)

Supersedes the fixed ten-tick status-bar placement above. The framed bar
occupies its own temporary full-width 21 DIP row immediately above the
ordinary status bar, with the bold phase/count label remaining at the
right of the ordinary status bar. When hidden the row consumes zero space.
The pane grid compensates for the reserved height: with visible bar,
upper height is half of (available pane height + 21), lower panes take
the remainder. Thus the division stays at its usual position as the
bar appears/disappears, and recomputes on window resize. Editors and the
scope host use the remaining content area normally. Preserve phase and
visibility policy, exact colors, block dimensions and gaps. The frame
stretches across the entire width and draws floor((width - 2)/13) whole
ticks; any leftover horizontal space remains background at the right.
Filled ticks are proportional to that current capacity. No partial blocks,
no extra permanent space for the progress row. Tests exercise resizeable
capacity and the shown-window upper/lower bounds before/during/after.
Previous C4 exact-head CI #46559227229 passed before refinement.


## C5: proactive compilation after committed edits and completion hold

Owner accepted initial full-width bar on load; single-item compilation
was not visible after editing. Earlier deferred edit warmup is now in
scope. On audio-affecting committed changes, MainWindow observes
AuditionPreparationRevision (excluding ordinary tracker note-field
changes) and checks reusable compilation holder identities. A new holder
starts/replaces the speculative snapshot job; unchanged versions, names,
non-code settings and unchanged refreshes do not trigger work. Only
unprepared slots compile. Draft text is not automatically committed or
compiled by this scheduler. Explicit playback can still cancel speculative
work and compile required misses itself. Ordinary slots warm proactively;
instrumented editor slots remain demand-prepared.

A successful nonempty warmup or demand compilation publishes an explicit
monotonic completion timestamp. A full bar and "Compilation complete"
remain for one second after completion, including fast compilations which
complete between polls and never crossed the original 150 ms show delay.
The 150 ms delay still suppresses fast cache-only/audio preparation.
Deterministic compiler diagnostics are completed slots (not a claim that
the module is valid); existing diagnostics behavior remains. Unexpected
failure, cancellation or empty work does not fabricate completion. Demand
completion is only retained after successful transport preparation, and
is owned by its authoring document and request; replacement/stop invalidates
it. Active preparation takes precedence over terminal records, and expired
completion records are not shown. No new callbacks from audio paths.
Timing is UI-polled, so display duration is quantized by the 50 ms poll.

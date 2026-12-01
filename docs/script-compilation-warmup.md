# Background script compilation and preparation progress (#88)

## Goal

Open a module normally, then automatically populate its ordinary compiled
script caches off the UI thread. Reuse unchanged code for subsequent playback
and show a temporary non-modal compilation progress indication. Do not wait
for warmup to complete before enabling editing or accepting playback input.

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

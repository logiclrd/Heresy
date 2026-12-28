# Heresy — outstanding work

This file contains **only open, independently actionable work**. Current
architecture and implemented behavior belong in the [documentation index](README.md)
and linked design contracts; completed milestones remain available in Git history.
Do not reintroduce completed-task checklists here.

## Desktop and listening acceptance

### Pattern editing

- [ ] **Finish physical Pattern row Insert/Delete acceptance on Windows and Linux.**
  On both desktops, exercise Insert/Delete and Alt+Insert/Delete near the
  beginning/end of long populated, multi-channel Patterns and reused Patterns
  in Sequences. Check selection, cursor/focus, scroll position, continued
  realtime playback and underruns. Distinguish Pattern row actions from
  Alt+Insert/Delete in the effect stack, and record any remaining lag or
  platform-specific defects. Linux testing already found major improvement:
  current-channel row edits keep up with normal keyboard repeat, while
  all-channel edits sustain about 4–5 updates/s with some latency; this is
  **not** Windows/device/functional acceptance. Record observations in
  [Pattern row mutation performance](pattern-row-mutation-performance.md).

- [ ] **Complete broader physical acceptance of flattened-source Gxx and
  instantaneous GFF.** **Manually verified (limited):** a single-channel
  Pattern used as an instrument inside another Pattern responded correctly
  to both `G01` (slow continuous portamento) and `GFF` (instant tone
  change). This verifies the core use case, **not** the complexities below.
  **Not yet explicitly manually verified:** multi-channel nested Patterns,
  nested Sequence sources, multiple levels of flattening, simultaneous
  unrelated channels sharing physical hosts, displaced/NNA and virtual
  descendant voices, `G00` target/speed memory, `Lxx` combined pitch and
  volume effects, future Instrument-tone selection after retuning,
  interactions with vibrato, envelopes and glissando, release and native
  sample-position continuity, and `GFF` on ordinary Samples, Instruments,
  Synths and private mixdowns. Recheck the Pattern editor's note/`?` and
  unsupported-effect warning presentation, and verify no inadvertent
  source restarts, altered child-row timing, clicks or underruns. Test on
  Windows and Linux where practicable and record results per case rather
  than treating the one-channel test as blanket acceptance. Automated
  PCM, NNA, nesting and producer tests passed, but do not replace these
  physical listening/UI checks. See [effect operators](effect-operators.md)
  and [UI workflow](user-interface-workflows.md).

### Filters

- [ ] **Finish physical filter-feature listening and desktop acceptance.**
  Complete manual case **11**, per-speaker final-output filter choices,
  independence and preference persistence; and case **12**, filtered
  realtime-versus-export parity, release/tail behavior, actual Windows/Linux
  audio devices and underrun diagnostics. Exercise expensive configurations
  when practical and distinguish missed realtime deadlines from correct but
  slower-than-realtime offline exports. Cases **1–10** have already passed
  their documented manual scopes; do not repeat them without a new regression.
  See [filter physical acceptance](filter-physical-acceptance.md) and
  [realtime filter qualification](filter-realtime-qualification.md).
  CI/PCM equivalence alone cannot close hardware listening checks.

### Node envelopes and FM release

- [ ] **Physically validate node-envelope editing and audible release tails.**
  On a real Windows desktop, recheck the final five-pixel guide hit targets,
  node-versus-guide priority, guide hover cursors, outward and crossing
  drags, sustain-boundary guides, single-node sustain, Match, drag previews,
  keyboard focus, lost-capture cancellation and the fixed display domain
  with its sticky/right-edge refit control. Confirm edits synchronize between
  standalone Envelope and FM inspectors, survive save/reload, and preserve
  unsaved numeric drafts appropriately. Audition held, Note Off, release and
  retirement for Instruments and FM Test notes with **Forward, PingPong
  and no-sustain** modes. Recheck the formerly reported FM modulation-only
  finite Envelope retirement and the sticky-domain/release patch on actual
  audio; the original problematic patch values were not captured.
  Prior manual Windows/Linux editing and headless PCM tests do **not**
  establish these outstanding audible and hands-on results. See
  [interactive envelope graph](envelope-graph.md) and
  [node envelope design](node-envelope-design.md).

### Multichannel output

- [ ] **Validate surround playback and encoded multichannel output on real
  hardware.** Verify SDL speaker routing on actual 5.1/7.1 devices and
  FLAC/MP3 encoder-specific supported layouts with playable outputs.
  Automated PCM, WAV speaker-mask and software routing tests already exist;
  physical-device and codec evidence is still required. See
  [audio output](audio-output.md) and [export workflow](export-workflow.md).

### macOS desktop integration

- [ ] **Show the Heresy application icon in the macOS Dock.** The owner
  observed the wrong/missing Dock icon when switching applications during
  M3 acceptance. Preserve the current standalone executable-directory
  release format; do not require a .app bundle solely for the icon.
  Investigate using the existing Heresy icon asset to create an AppKit
  `NSImage` and setting `[NSApp setApplicationIconImage:nsImage]` via
  macOS-specific interop on the application main thread after AppKit
  initialization. This approach and the absence of an Avalonia API are
  owner hypotheses, not yet verified. Handle native image lifetime and
  platform gating safely. Verify the proper icon in the Dock and
  application switcher from a normal standalone launch on macOS, and
  preserve current Windows and Linux icon behavior. See
  [release packaging](release-packaging.md).

## Sample storage

- [ ] **Requalify KDE Save As initial JSON filter selection after adopting
  an Avalonia release containing [#23205](https://github.com/AvaloniaUI/Avalonia/pull/23205).**
  Keep the two JSON mode identities distinct; do not infer the selected
  path mode from the filename extension. Linked Sample import and its
  native picker acceptance are complete in #114.

- [ ] **Further physical waveform editing in the Sample Editor.**
  See [Sample region design](sample-region-design.md) for the implemented
  physical Trim contract; interior deletion and silence selection are separate.
  Allow interior Delete Selection (remove that region). Consider an automatic
  Select Silence operation to locate silence boundaries, particularly silent
  lead-in or trailing silence, so trimming attacks is straightforward.
  Motivation: a bell Sample had about 66 ms of leading silence, masking
  Q22 retriggers at 40 ms intervals with A06/T125. Define silence threshold
  and multichannel selection behavior, loop-boundary remapping, empty
  selections, Undo/Redo and embedded/filesystem PCM storage semantics
  before implementation; avoid silently overwriting external source files.

## Node Envelope and Synth graph editor improvements

- [ ] **Allow compatible live Envelope value edits during Release.**
  Owner proposes admitting edits that preserve the release duration
  while retaining older frozen curves for incompatible edits. Start
  conservatively with a lifetime-equivalence predicate: same effective
  sustain mode/boundary timestamps, final timestamp and zero/nonzero
  terminal policy. Ordinary intermediate node timestamps may change
  along with values; mouse edits cannot reliably move on only one
  axis. HasSameFrozenTimelineAs is stricter and must not be reused
  unchanged for this admission rule. Preserve Note Off origin and elapsed release,
  independent Instrument Fade projection and native/Filter history.
  Smooth compatible changes within remaining audible lifetime, without
  introducing a nonzero discontinuity at the existing retirement
  boundary or resurrecting a retired voice. Audit graph audible-path
  classification independently of bounded-output fade eligibility,
  Instrument-bound Volume vs graph Envelope migration, Script curves,
  nested Multi and old/current generation status. Retain incompatible
  release timelines for old voices; new notes take current definitions.
  The proposal does not authorize changing existing behavior until
  this migration contract and PCM regressions are established.

## Script objects and editor UX

- [ ] **Admit safe C# array collection expressions in Script policy.**
  Owner found while preparing M5c Script acceptance that
  `int[] whiteKeys = new[] { 0, 2, 4, 5, 7, 9, 11 };` is accepted,
  but the equivalent `int[] whiteKeys = [ 0, 2, 4, 5, 7, 9, 11 ];`
  is rejected. Investigate the existing operation verifier
  (`ICollectionExpressionOperation` in `ScriptRuntimeOperationVerifier`)
  and permit the statically typed array case when it has the same
  allocation/element and execution policy as an already-allowed array
  initializer. Preserve all sandbox, bounded-execution and applicable
  allocation restrictions; separately qualify spread elements, non-array
  targets, builder/conversion invocation and generated IL before allowing
  broader syntax. Add positive and negative compiler/policy tests.
  No change to Script admission in M5c.

- [ ] **Revisit Instrument model, common tone editor, and procedural
  Script Instrument authoring (exploratory design; no implementation yet).**
  Currently `InstrumentDefinition` (Data Instrument) and
  `ScriptInstrumentDefinition` are distinct types. Script Instruments
  use restricted expression-based tone selectors returning indices into
  manually authored `ToneSpecifications`, a separate pitch-scaling
  expression, and an NNA expression. One-at-a-time tone creation and
  fixed predeclared ratios make meaningful physical playback testing
  cumbersome; this was observed while accepting PR #47 (math helpers
  compiled in Instrument expressions but were not auditioned through
  a fully configured Script Instrument).

  **Updated future design (2026-11-22):** Consider richer procedural
  control over the generated Instrument/tone object, including an
  **initialization/setup block** preparing data for reuse by a
  **per-note handler**. Setup allocations are permitted **without warning**;
  per-note allocations are permitted **with an advisory warning**, not
  rejected merely for allocating. Define initialization lifetime,
  output-object ownership, generation isolation and advisory detection
  during discovery. Do not apply these semantics to the current three
  Script Instrument expressions. The general engine allocation policy
  remains strict for systematically hot paths (>~100 calls/row) and
  advisory/avoid-when-practical elsewhere.
  **Planning contract (not current API):**
  [Script Instrument rework](script-instrument-rework-plan.md).

  Investigate whether a Script Instrument is effectively a **superset**
  of a Data Instrument, should reuse the **same fully featured editable
  tone grid**, and whether these can converge into **one Instrument
  object type** with an **optional front-end mapping script**. Compare
  shared editor-only reuse, shared underlying tone-model ownership,
  and complete type consolidation. Do not assume type unification is
  safe or necessary before reviewing actual persisted types, data
  Instrument divisions/offset lookup, Script Instrument selector and
  per-tone NNA/filter/envelope semantics, and compatibility.

  Independently investigate a **procedural Script Instrument program**
  (akin to Script Sequences) in place of the current isolated scalar
  expressions: can it choose or construct/derive tone definitions based
  on incoming `pitchMultiplier`, express dynamic pitch/NNA policy,
  and remain bounded, safe, deterministic and understandable? Compare
  it with declarative helpers and the current indexed tone table.
  Account explicitly for static sound dependency discovery, source
  selection/remapping under import and deep duplicate, snapshot
  isolation, compilation outside realtime playback, audio publication,
  historical song deserialization, upgrades and compatibility for
  existing Script Instruments and Data Instruments. Produce a design
  and acceptance contract **before** modifying either Instrument
  editor or model. Schedule a practical real-instrument test of the
  PR #47 pitch helpers once tone authoring is improved.

- [ ] **Make Script `_O(id)` visual projection edit-local and separately
  undoable.** The semantic Roslyn analysis still checks the complete
  underlying source; visual object-name tokens are **stateful presentation
  projections**, not replacements for the canonical `_O(id)` source.
  Retain the set of currently projected tokens and source-anchored spans,
  rather than rebuilding the token list from every full-document analysis.
  A **caret move alone** must not create, remove, or re-create tokens, even
  when a previously caret-blocked match becomes unblocked. Do not maintain
  a blacklist of ineligible spans: an otherwise valid but undisplayed
  reference remains plain text until a **directly adjacent** qualifying
  text edit or a complete editor reload. A candidate containing the
  current caret is not translated.
  
  Only an **insertion**, including Paste or replacing text with nonempty
  inserted characters, may create new visual tokens. The candidate must
  contain inserted characters or be completed by an insertion directly
  at its boundary; unrelated insertions, even elsewhere on the same line,
  must not re-tokenize it. **Deletion and Cut never create tokens.**
  Deleting inside an existing visual token removes the affected projection
  and reveals canonical source. Adjust unaffected token positions across
  document edits. Re-evaluate projected tokens for semantic invalidation
  (e.g., intrinsic shadowing) without interpreting semantic analysis as
  permission to create new projections. Opening/reloading the editor may
  perform a complete initial projection pass.

  **Known accepted edge case from PR #38:** displayed
  `return Play(New Pattern|);` represents
  `return Play(_O(1)|);`. Backspace on the token's right edge removes
  its own closing `)`, yielding raw `return Play(_O(1|);`.
  Currently the outer `)` immediately re-forms a token and moves the
  caret incorrectly. With this improvement, the expression remains
  unprojected after Backspace, after caret movement, and after unrelated
  edits; re-inserting `)` adjacent to the expression can re-project it.

  **Undo/Redo contract:** Automatic projection is a **separate visual
  Undo checkpoint** after the triggering text edit. Typing the final
  `)` makes a token; first Ctrl+Z undoes **only the translation**,
  revealing the same `_O(1)` source with the caret, and must not
  re-project it; second Ctrl+Z undoes the typed `)`. Redo reverses
  both operations. **Group all token translations caused by one Paste
  into a single visual Undo checkpoint**, not one per reference. A
  visual-only Undo/Redo must never masquerade as a document text edit
  or trigger retranslation. Coordinate these operations with the
  separate [tiered Undo/Redo design](tiered-undo-redo-design.md);
  preserve text-Undo batching boundaries and caret/selection placement.
  Test nested `))`, edits elsewhere on the same line, insert/paste/cut,
  multi-token Paste, caret-only moves, initial reload, semantic invalidation,
  and Undo/Redo ordering. **Separate future work; accepted PR #38 D6-G
  must not be reopened solely for this known issue.**

## Pattern editor and recursive playback

- [ ] **Add a Playback Mark (Ctrl/Cmd+F7) for ordinary F7 playback.**
  With no mark, F7 starts from the selected row as today; with a mark,
  F7 starts at that exact marked location. Ctrl/Cmd+F7 clears a mark
  when the cursor is on it, otherwise replaces it with the cursor location.
  In a projected Sequence tracker, capture the exact Sequence occurrence
  and local row (including repeated references to the same Pattern).
  In a standalone Pattern editor, search the song root for the first
  occurrence of that Pattern/row; if none exists, mark the standalone row
  and play to the end of the Pattern once. In a Sequence editor, show the
  mark only when that exact occurrence is represented. In a standalone
  Pattern editor, show it whenever the marked occurrence refers to that
  Pattern and row; toggling off here clears even a non-first occurrence,
  but toggling on again resolves using the first-occurrence rule.
  Render the marked row blue, matching the existing green playback-row
  highlight style, with a more intense top border (lighter in Dark,
  darker in Light); coincident playback and mark combine to cyan.
  Define mark identity and invalidation when structure changes or a
  document is replaced, handling StartRow/prefix and actual generated
  occurrences without speculative Script execution. Preserve continuous
  F7 disarm of an active recording; decide mark interaction with that
  command explicitly before implementation. Qualify exact aliases,
  no-root fallback, set/move/clear, ordinary F7, both themes and modifiers.
  This is future work, not part of M5c.

- [ ] **Extend Qxy last-note recall to retired recursive sources.**
  Owner observed during #94 D5-B3 that a playing private mixdown
  retriggers correctly but cannot be recalled after natural completion
  or CUT. This was explicitly excluded from #89 terminal recall and #94
  revision publication. Design bounded per-logical-channel restart
  information for retired flattened and private Pattern/Sequence sources,
  including Instrument-selected recursive sources, their pinned song
  revision and resolved onset configuration. Construct fresh producers,
  never retain or resurrect disposed DSP state. Preserve Q volume memory,
  scope/owner cancellation, cycle checks, new-note replacement and F8
  semantics. Define pitch/volume/lifecycle behavior before implementation;
  verify natural completion, CUT, OFF, no prior note, old/new revisions
  and independent voices in manual and ordinary playback with PCM tests.
  See [continuous audition](continuous-pattern-audition.md) and
  [revision publication](recursive-pattern-generation-publication.md).

## MIDI keyboard input (deferred until Synth live-parameter infrastructure)

- [ ] **Implement cross-platform MIDI keyboard input, Program Change Source
  control, and continuous microtonal preview pitch bend.** Preserve all
  decisions, routing, device management, acceptance cases and unresolved
  hardware expectations in the [MIDI keyboard design](midi-keyboard-input-design.md).
  Provide the Pattern Editor's mutually exclusive **Stop, Pause, Record,
  Play+Record** modes and adjacent exclusive **P/S** traversal selector
  (P default). Stop auditions notes without document edits, but still
  allows Program Change Source navigation; Pause inserts notes with Skip.
  Record/Play+Record advance a Note-column-locked record head at the
  **actual effective tempo and speed** (including muted Record-only rows),
  ignoring Skip so repeated incoming notes overwrite the same row under
  the existing edit mask. Play+Record plays **all channels** of each row.
  P wraps within the same Pattern; S advances the Sequence and stops at
  its end. Ctrl+Space selects Play+Record; Ctrl+Shift+Space selects Record.
  Entering either record-head mode **remembers the current Stop/Pause state**;
  switching Record ↔ Play+Record does not change this memory. Escape in a
  recording mode **restores that remembered state** (Stop or Pause), including
  after repeated start/stop cycles. In Stop or Pause, Escape switches to
  the other resting state and updates the memory used by the next recording
  session. Clicking a depressed Play/Record half also returns to the
  remembered resting state.
  The Pattern **Velocity** selector is Off / Channel / MIDI:
  Off offers blank, Channel offers live channel note Volume, MIDI offers
  quantized input velocity (or Channel fallback for PC); audition level
  is independent of the edit mask. M4 establishes onset entry and Hold; M5a–c establish the realtime head.
  M6 Program Change maps each raw 0–127 value to the corresponding actual
  Source ordinal, clamped to the last available entry, and is gated by an
  independent default-checked **MIDI Control** checkbox in every mode.
  No output pairing or reset; the Options dialog configures input only. MIDI Synth/Sample audition
  is independent of computer-keyboard Hold/Latch, always Hold, and
  updates ongoing MIDI voices per channel for pitch bend. Capture
  arbitrary bent pitch multipliers in Pattern notes without recording
  continuous bend automation. Use the completed Synth realtime-parameter
  audition infrastructure without conflating authored graph parameters
  with per-voice MIDI pitch. Implement synthetic and cross-platform
  virtual-port tests and physical hardware acceptance. The EK490+ front-panel
  selector saturates and was not remotely rebased by incoming Program Change;
  final absolute Source selection avoids relying on that behavior.

- [ ] **Compact notation for Pattern pitches beyond the 5-cent named range.**
  M4 uses the named pitch within 5 cents, with superscript direction beyond
  0.1 cent, and exposes the exact multiplier and signed cents by tooltip
  for detuned notes. Outside 5 cents the compact grid still uses the numeric
  multiplier fallback, which may clip. Consider a more useful compact display
  for these genuinely microtonal pitches without changing the stored ratio.

- [ ] **Design continuous recorded Pattern pitch bend.** Separate spanning
  Pattern effect with dynamically packed time/value nodes, automatically
  culling redundant points while retaining full temporal resolution where
  needed; display vertically (X bend, Y time). Row-granular selection,
  independent fragment cut/copy/paste/delete and seamless split/reassembly;
  complete copies apply equivalent bend to another note, partial row copies
  are stand-alone data. Cutting a note carries bend through the next
  break/next note exclusive. Double-click a row chunk for a horizontal
  graph above editable node text, blank lines separating disjoint chunks;
  mouse drawing uses the capture simplification and text commits on focus
  loss like Envelope editing. Independently design representation, time
  basis, duration, association/disassociation, reference to onset pitch
  (avoid double bend), interpolation, loss bounds, persistence, editing
  and playback. No committed format or implementation yet.

- [ ] **Calibrate MIDI pitch-bend wheel endpoints and centre.** Some wheels
  report less than the nominal full-scale range (EK490+: MIN=0, ZERO=8192,
  MAX=16256; the current symmetric mapping uses the theoretical endpoint
  16384, although the largest encodable 14-bit value is 16383). Expose
  independently configurable MIN, ZERO and MAX, with strict ordering and
  valid raw-domain limits. Retain symmetric defaults and a bend range
  `a` in semitones (existing sensitivity setting). Keep the per-channel raw
  bend values so changing calibration/range can recompute active preview
  factors and the bend captured by future note entry.

  Use a saturating, piecewise cubic Hermite mapping, with curvature
  compensation `k = 0.8` initially internal. Return zero for `a == 0`.
  For positive `a`:

  ```text
  dL = ZERO - MIN; dR = MAX - ZERO
  m1 = 2a / (MAX - MIN)
  mL = a / dL; mR = a / dR
  sL = m1 / mL = 2dL / (dL + dR)
  sR = m1 / mR = 2dR / (dL + dR)
  bL = 1 + k(1 - sL); bR = 1 + k(1 - sR)
  t = (raw - MIN) / dL; u = (raw - ZERO) / dR
  fL(t) = a(-1 + bL*t + (3 - 2*bL - sL)*t^2 + (bL + sL - 2)*t^3)
  fR(u) = a(sR*u + (3 - 2*sR - bR)*u^2 + (sR + bR - 2)*u^3)

  raw < MIN  : -a
  raw < ZERO : fL(t)
  raw < MAX  : fR(u)
  otherwise  : +a
  pitch factor = 2^(semitones / 12)
  ```

  Qualify exact endpoints and centre, matched first derivatives `m1`
  at ZERO, strictly monotonic interpolation inside the calibrated range,
  saturation outside it, and the linear special case of symmetric halves.
  Do not require derivative continuity across the outer saturation
  boundaries. Test asymmetric calibration, sensitivity zero, and the
  nominal and observed hardware extremes, including retuning held voices.
  This is a future enhancement, not an M3 qualification failure.

- [ ] **Add auditioning to the Instrument Editor.** Provide a Test piano
  and audition the Instrument being edited, along the same lines as the
  Synth Editor. Support computer-keyboard Hold/Latch and independent MIDI
  Hold voices, MIDI velocity and continuous per-channel pitch bend, reusing
  the shared preview and routing infrastructure rather than adding a
  separate MIDI consumer. Resolve notes through the Instrument's actual
  tone mapping and playback semantics, not directly through a selected
  constituent Sound. Preserve normal editing and focus behavior. Qualify
  polyphonic MIDI onset/release, bend and velocity, concurrent computer
  and MIDI audition, response to Instrument edits, F8, editor changes and
  device disconnect, on the supported desktop platforms. See
  [MIDI keyboard design](midi-keyboard-input-design.md) and
  [Instrument tone-grid model](instrument-tone-grid-model.md).
  This is future work, not an M3 qualification requirement.

## Audio continuity under CPU contention

- [ ] **Qualify native audio continuity across devices and platforms.**
  #100 / PR #101 investigated the previously reported scratchiness during
  heavy UI activity without counted managed-ring underruns. Lossless audio
  and CLR traces showed strong correlation with GC suspension (34 dropout
  onsets within distinct suspension windows); the exact native failing
  layer was not independently instrumented. Callback-free native SDL
  delivery, elastic buffering and physical pause fallback were qualified
  on the owner's Linux device, including D5-C producer sleep. Production
  default is native push with 60 ms base, 200 ms editor reserve and 20 ms
  retirement fade; legacy pull remains an explicit diagnostic fallback.
  Remaining acceptance: other physical devices/platforms, negotiated
  device periods/rates and sustained supported-load envelope. Measure
  responsiveness and audible continuity in Release; distinguish observed
  source-queue starvation from native/hardware xruns (not counted by the
  native queue API). Do not claim universal glitch-free delivery. Preserve
  opt-in diagnostic CSV and documented A/B controls. See
  [native SDL queue investigation](sdl-native-queue-experiment.md),
  [tracker audition latency](tracker-audition-latency.md) and
  [Synth profiling](synth-render-profiling.md).

## Conditional improvements

These are contingent on evidence; they are **not** authorization to
preemptively alter the production architecture.

- [ ] **Consider bounded seek-reconstruction checkpoints only if measured
  underruns justify them.** Profile long-distance Oxx/Qxy private-source
  seeking with the existing underrun instrumentation. Introduce
  deterministic, memory-bounded checkpoints only if measurements demonstrate
  realtime PCM-ring underruns. Preserve native-frame accuracy and the
  coroutine renderer; do not restore eager event journals or PCM caching.
  See [source-seek hints](source-seek-hints.md).

- [ ] **Consider determinate export progress only with a proven finite
  duration.** A percentage must use a logically established total without
  pre-expanding arbitrary scripted sequences. Otherwise continue reporting
  rendered musical time and indeterminate progress. See
  [export workflow](export-workflow.md).

## Deferred compatibility

- [ ] **Add persisted-format migrations only when a genuine schema change
  requires them.** The current `.hm.json`/`.hm` format remains version 1;
  do not invent version 2 preemptively. Existing four-/five-/six-pane
  compatibility, sample metadata tolerance and stable IDs remain supported.
  See [document panes](document-panes.md) and
  [sample storage](sample-storage.md).

## Maintenance policy

New tasks require a reproducible defect or concrete feature, testable
acceptance criteria and the relevant design-contract link. On completion,
update the reference documentation, add appropriate regression coverage,
verify CI on the final commit, then **remove the completed entry** from
this file. Git history preserves the implementation chronology.

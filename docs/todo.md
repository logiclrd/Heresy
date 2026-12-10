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

## Sample storage

- [ ] **Basic waveform editing in the Sample Editor.** Allow selection of a
  region of sample frames and provide Delete Selection (remove that region)
  and Crop to Selection (retain only that region). Consider an automatic
  Select Silence operation to locate silence boundaries, particularly silent
  lead-in or trailing silence, so trimming attacks is straightforward.
  Motivation: a bell Sample had about 66 ms of leading silence, masking
  Q22 retriggers at 40 ms intervals with A06/T125. Define silence threshold
  and multichannel selection behavior, loop-boundary remapping, empty
  selections, Undo/Redo and embedded/filesystem PCM storage semantics
  before implementation; avoid silently overwriting external source files.

- [ ] **Use a per-song PCM directory beside the .hm.json file.** Instead of
  a single generic `pcm` directory, derive the directory name from the
  complete song filename by appending `.pcm` (do not strip `.hm.json`).
  E.g. saving `synthtests.hm.json` places its PCM data in
  `synthtests.hm.json.pcm`. Allow multiple songs in the same parent directory
  without shared PCM storage collisions. Review load compatibility with
  existing saved songs, relative paths, Save As, export/cleanup and
  migration of existing generic PCM directories; never overwrite or
  delete another song's data.

  **Sample Editor Move... (implement together with per-song PCM storage).**
  Add **Move...** next to **Relink...**, visible only when the current
  module has been saved to or loaded from an unpacked `.hm.json` file.
  Open a standard File Save dialog initially located in that module's
  per-song PCM directory. Cancel leaves the Sample and filesystem unchanged.
  On destination selection, write the Sample's currently loaded **encoded
  bytes** (not a fresh PCM encoding or unverified bytes from the old path)
  to the destination and update its persisted asset reference to the
  new location.

  Delete the original file only if its path lies inside this module's
  own per-song PCM directory. Never delete an original outside that
  directory. When deletion would be appropriate, first attempt
  `File.Move` from the original path to the destination. On success,
  reread the moved file and compare its contents with the currently
  loaded encoding. If identical, avoid rewriting; if different, truncate
  the moved file with `SetLength(0)` and rewrite the loaded bytes so the
  result is exactly the same as the write-then-delete path. If moving
  fails, fall back to writing the loaded encoding to the destination and
  deleting the eligible original only after a successful write.

  During implementation, resolve same-path and destination-collision
  behavior, path containment (including symlinks and platform-specific
  path rules), shared asset references, missing original files, failure
  recovery after a move/truncate, asset-reference publication, save/reload
  and Undo/Redo semantics. Preserve the loaded encoding if a filesystem
  operation fails and do not remove files still needed by other Samples
  or songs. Qualify visibility in unsaved/packed/unpacked modules, picker
  initial directory and cancellation, original files inside/outside the
  owned directory, successful move without rewrite, stale externally
  edited source bytes requiring truncation/rewrite, move failure with
  write/delete fallback, and failure/collision cases.

## Node Envelope and Synth graph editor improvements

- [ ] **Scale, translate or normalize an entire Node Envelope.** Add two
  numeric inputs, Time and Value, both initially 1, a mode dropdown and a
  **Scale** button immediately below the node-data textbox and above the
  sustain controls. Modes:
  - **Multiply**: multiply every node's time and value by the corresponding
    inputs.
  - **Multiply (%)**: same transform, dividing both inputs by 100.
    Entering this mode multiplies the current textbox values by 100;
    leaving it divides them by 100, preserving their represented values.
  - **Translate**: add the inputs to every node's time and value.
    Clip the resulting graph to X >= 0; if its first remaining node is
    at X > 0, insert a new (0, 0) node at the start.
  - **Normalize (start)** and **Normalize (end)**: transform all points
    so the time domain is exactly the Time input and the value range
    (max minus min) is exactly the Value input; offset the values so the
    first node (start mode) or last node (end mode) has value zero.
  Resolve edge cases during implementation: zero-width domain/range,
  clipping at a segment crossing zero or removing every node, negative
  factors, coincident/rounded times, sustain-index mapping and invalid
  numeric input. Preserve existing curve invariants and publish one
  validated authored edit/Undo step per successful Scale click, with the
  same behavior in standalone and Synth-hosted editors. Mode conversion
  itself must not transform the Envelope.

- [ ] **Re-evaluate a rejected Vmin/Vmax edit when the other bound changes.**
  When editing both bounds sequentially, the first edit can temporarily
  make Vmin equal Vmax and be rejected. Retain that pending input and
  re-evaluate it after the opposite bound is edited; accept the now-valid
  pair without requiring re-entry of the first field. Preserve strict
  Vmin < Vmax validation, linked-range behavior and coherent Undo/Redo;
  verify both edit orders and genuinely invalid final pairs.

- [ ] **Add an Untangle button to the Operator graph node inspector.**
  Place **Untangle** immediately below the Input node IDs textbox.
  Reorder Operator inputs on a best-effort basis to match their physical
  incoming positions in the graph, reducing crossed/overlapping connectors.
  For example, when nodes 1 (above) and 2 (below) form a column to the left
  of Operator node 3, and its input IDs read `2, 1`, Untangle should
  reorder them to `1, 2`. Handle common arrangements well; a globally
  optimal solution or untangling every intractable arrangement is not
  required. Retain all input occurrences (including duplicates), use
  deterministic ordering for ties, reconcile routing metadata as needed,
  and make any actual reorder one normal graph edit/Undo step. An
  already-ordered input list should be a no-op.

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
  Include a **Velocity** toggle for MIDI and the physical keyboard piano:
  off uses current-channel volume for preview without writing it; on
  uses translated MIDI velocity (or keyboard current-channel volume) for
  both preview and Volume insertion, with edit-mask precedence. Preserve
  Note/Volume/Source/effect mask semantics, source navigation and playback
  scheduling. Numeric MIDI velocity mapping and a few boundary policies
  remain for explicit implementation decisions in the design.
  Program Change navigation uses raw base program **100**, sends reset
  Program Change back to the keyboard, moves Source by signed delta with
  **clamping**, and is gated by an independent, default-checked
  **MIDI Control** checkbox even in Stop mode. MIDI Synth/Sample audition
  is independent of computer-keyboard Hold/Latch, always Hold, and
  updates ongoing MIDI voices per channel for pitch bend. Capture
  arbitrary bent pitch multipliers in Pattern notes without recording
  continuous bend automation. Use the completed Synth realtime-parameter
  audition infrastructure without conflating authored graph parameters
  with per-voice MIDI pitch. Implement synthetic and cross-platform
  virtual-port tests before physical hardware acceptance; the MIDIPLUS
  EK490+ input response and program-counter reset semantics remain
  **unverified**.

## Audio continuity under CPU contention

- [ ] **Investigate audible micro-stutters without counted underruns.**
  During #94 D5-B5 Release desktop qualification, the owner heard minor
  scratchiness/tiny interruptions during CPU-intensive activity, notably
  opening another Pattern editor while music was playing. The displayed
  underrun counter did not increase. Owner believes the behavior predates
  #94 and was exposed by heavy editor switching during sustained playback.
  OBS captured the interruptions; the extracted audio's Audacity stereo
  waveform showed short coincident dips/gaps, estimated by the owner at
  a few milliseconds. Separate AAC distortion of the supersaw was heard;
  distinguish it from the interruptions. No raw audio or time scale was
  supplied for independent measurement. Cause and relationship to #94
  remain unestablished. Reproduce with a steady audible tone and compare idle
  playback, editor creation, compilation and controlled CPU contention,
  preferably against a pre-#94 baseline. Audit what the current underrun
  counter measures; correlate ring occupancy, producer timing, callback
  intervals, GC pauses and available SDL/host backend diagnostics.
  Distinguish producer starvation, late device callbacks, backend xruns,
  and discontinuities already present in PCM before changing buffering or
  thread priorities. Keep diagnostics bounded and out of the audio
  callback's allocating paths. Acceptance: identify the failing layer
  using reproducible evidence, mitigate confirmed interruptions and verify
  audible continuity and latency on the owner's device in Release.
  See [native SDL queue experiment](sdl-native-queue-experiment.md),
  [tracker audition latency](tracker-audition-latency.md) and
  [Synth profiling](synth-render-profiling.md).

## Output oscilloscope

- [ ] **Rotate the waveform for narrow side docking.** When docked to the
  left or right and the oscilloscope pane's arranged width is strictly
  less than one third of its arranged height, render the waveform
  vertically: +90 degrees for left docking, -90 degrees for right
  docking (clockwise-positive screen coordinates). In either case,
  turning one's head toward the docked side should make the graph appear
  as though the oscilloscope were at the top of the window. At or above
  the threshold, or when docked top/bottom, retain the normal horizontal
  waveform. Reevaluate on docking and resizing; rotate only the waveform
  graph, not the pane header or channel selector. Preserve the established
  oldest-to-newest sample order, one actual PCM frame per physical pixel
  along the time axis, channel colours, and amplitude scaling across the
  perpendicular axis. Qualify both directions, resizing across the
  threshold, all four docking edges, and continued editor input/history
  (do not detach the document subtree).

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

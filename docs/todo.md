# Heresy — outstanding work

This file contains **only open, independently actionable work**. Current
architecture and implemented behavior belong in the [documentation index](README.md)
and linked design contracts; completed milestones remain available in Git history.
Do not reintroduce completed-task checklists here.

## Desktop and listening acceptance

### Pattern editing

- [ ] **Preserve musical context when stepping with 4/8.** At normal row cadence,
  manual 8 playback must match F6 (NNA, release/Filter tails, timing, effects,
  nested voices and sequencing memory); 4 must preserve the appropriate
  note/channel context. Define manual step/seek, edit and stop semantics.
  Current ad-hoc requests replace the musical source; removing note-entry
  Off/Cut is not a fix. See [Issue #89](https://github.com/logiclrd/Heresy/issues/89).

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

## Sample storage and song tree UX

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

- [ ] **Move Sample Relink and file acceptance into the storage section.**
  Move both buttons out of the Close-button area and place them immediately
  beneath the textbox labelled Storage in the main Sample editor. Rename
  **Accept Current File** to **Check & Accept Updated File**. Disable
  **Relink...** during initial import. Enable **Check & Accept Updated File**
  only when Storage is Filesystem and Full path has been edited; keep
  existing validation, file checking and acceptance behavior. Verify initial
  import, existing embedded/filesystem samples, path edits and reverting
  the path, and Undo/Redo/commit behavior.

- [ ] **Use a per-song PCM directory beside the .hm.json file.** Instead of
  a single generic `pcm` directory, derive the directory name from the
  complete song filename by appending `.pcm` (do not strip `.hm.json`).
  E.g. saving `synthtests.hm.json` places its PCM data in
  `synthtests.hm.json.pcm`. Allow multiple songs in the same parent directory
  without shared PCM storage collisions. Review load compatibility with
  existing saved songs, relative paths, Save As, export/cleanup and
  migration of existing generic PCM directories; never overwrite or
  delete another song's data.

- [ ] **Route Delete on the song object tree to Delete Object...** Use the
  same command, eligibility, confirmation and reference/dependency handling
  as the existing **Delete Object...** context-menu action. Do not delete
  an object when focus is in an unrelated text field or editor. Preserve
  normal song-level Undo/Redo and selection behavior.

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

- [ ] **Move Node Envelope Loop mode above Sustain start/end.** Place
  the existing Loop mode row immediately before both sustain-boundary
  controls, consistent with the Sample editor, retaining its current
  semantics and focus/commit behavior.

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

## Script objects and editor UX

- [ ] **Make the Script Sequence Song Root controls consistent with the
  Data Sequence editor.** Replace the minimal root-assignment presentation
  with the same persistent current-root status ("● Song root" /
  "○ Not song root") and "Set as Song Root" button behavior used by Data
  Sequences, including disabling the button when the edited Sequence is
  already the root. Show the correct status immediately on opening or
  reopening, refresh after root assignment and relevant Undo/Redo, and
  verify switching the root between Data and Script Sequences. Keep this
  as a separate UI consistency item from the tiered Undo/Redo project.

- [ ] **Polish script-object editors and generated return behavior.**
  Apply consistently to Script Sequences, Script Patterns, Script Envelopes,
  Script Instruments and every applicable script-source field. For scripts
  whose generated entry point requires a return value, provide an implicit
  `return default;` when execution would otherwise fall off the end of
  the user's text; preserve authored explicit returns and actionable
  diagnostics for unrelated compilation errors. Replace the existing
  introductory placeholder text about `_O()` and implementation technologies
  with a short, valid, editable initial source example *for each script
  kind*, matched to the supported API. Generate examples **once, when the
  scripted object is first created**, never on reopening or subsequent
  updates. Prefer existing, compatible song objects for example references:
  Script Sequences must pick actual Patterns for `Play(_O(id))` (not an
  arbitrary Sequence or sound source); Script Patterns should use a
  suitable sound source where available; other expression kinds should
  use actual allowed operands. Provide valid, meaningful, non-referencing
  fallbacks for an otherwise empty song. A Script Sequence can use a
  `switch` on `sequenceIndex` with one actual Pattern and a valid
  terminal/default branch. The initial source is normal mutable authored
  text from creation onward; never regenerate it because referenced
  objects are renamed/deleted. Keep **initial source generation** separate
  from compiler-injected implicit returns.

  **Explicit help remains independent of example source.** Replace the
  current literal technical description under the source editor with
  concise **object-kind-specific explanatory text** plus a full,
  **separately scrollable, read-only but selectable/copyable reference**
  for every supported script API (including parameter types/defaults,
  execution lifecycle, available variables, restrictions, and example
  statements). This is not a second editable code buffer. Script
  Sequence intro: `_O(35)` references object 35; each next-order
  lookup returns `Play(_O(patternId))` or
  `Play(_O(patternId), startRow)`, with accurate end-of-sequence
  behavior. Script Pattern intro: `_O(35)` refers to object 35;
  each Pattern invocation emits note and control commands; document
  physical and virtual channels, `Note`, `NoteVirtual`,
  the owned `VirtualNote` and `NoteGroup` controls (formerly numeric
  virtual helpers; superseded by #54),
  `Random` and **all other currently supported methods** with
  working call signatures. Match the actual runtime and incremental
  compiler, not illustrative invented APIs. In particular `Note`
  receives `pitchMultiplier` and can use the shared
  `Semitone(n)`/`Cent(n)`/`Octave(n)` pitch conversions, while
  `note.Volume` sets note/voice volume
  on its scoped virtual channel rather than generalized song volume.
  Do not present optional bracket notation as copy/pasteable C#;
  distinguish signatures from usage samples. Script Envelope and
  Instrument editors have narrower **expression** contracts and
  require their own shorter, appropriate help/reference content.
  Keep long reference content inside its own scroll viewport instead
  of making the overall document/editor difficult to navigate.

  Use a **monospace editor font** via the first installed candidate in
  exactly this preference order: Commit Mono, Hack, Fira Mono, Noto Mono,
  Liberation Mono, IBM Plex Mono, Ubuntu Mono, Cascadia Mono, Consolas,
  Lucida Console, SF Mono, Menlo, Monaco; then any sans-serif monospace
  family; then any other monospace family; then Courier New, Courier;
  finally the normal UI font if none is available. Do not assume any one
  named font exists on Windows, Linux or macOS.

  Rename the script editor's **Apply source** button to **Save**. Keep
  Save disabled until the text differs from the last applied/saved source
  (and disable it again if the edits are reverted); enabling is driven by
  text changes rather than other object settings. Do not silently lose
  pending edits: attempting to dismiss the editor through Back/navigation,
  close or Cancel with unsaved source text must offer **Save**, **Discard**
  and **Cancel (stay in editor)**. Reconcile the new caption/commit boundary
  with the approved [tiered Undo/Redo design](tiered-undo-redo-design.md),
  including pending 5-second text-undo batches and preserving editor-local
  history rather than introducing an unrelated history mechanism.
  Regression/GUI checks should cover fallthrough vs explicit return,
  valid editable initial examples for each script type, font fallbacks on
  all desktop platforms, Save dirty-state enable/disable and each
  unsaved-dismissal choice.
  **Owner refinement (2026-11-21):** Keep this as a separate TODO; PR #38
  currently implements only the signed `_O(int)` compatibility fix for
  D6-G, not this broader script-editor redesign.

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

## Pattern editor UX

- [ ] **Initialize the current Source when opening a Pattern Editor.**
  Select the Source of the first note event in the first row containing
  any note event, scanning channels from left to right within that row.
  Do not change the authored Pattern or insert a Source selection into it.
  Test leading empty rows and multiple note events in the first occupied
  row. Clarify the fallback for an empty Pattern, a first event of CUT/OFF,
  or a note without an explicit Source before implementation.
  Owner request during [PR #92](https://github.com/logiclrd/Heresy/pull/92)
  desktop qualification; separate TODO, not part of the current slice.

- [ ] **Version edited Data Pattern definitions for recursive audition Sources.**
  Manual 4/8/note/chord input captures the latest authored root row
  without resetting the session, but recursive Sources still resolve
  the prepared catalog. Publish detached definition generations at an
  ordered producer boundary so subsequent invocations can see edits
  while existing invocations retain their prior definitions. Include
  flattened children, private mixdowns and their seek/replay factories,
  Instrument-selected recursive Sources and nested Sequence orders.
  Specify generation ownership/lifetime and future-order semantics,
  retain prepared assets and script caches, avoid full-song cloning on
  every gesture, and do not change ordinary frozen playback.
  Verify old/new concurrent voices and cancellation. See
  [continuous Pattern audition](continuous-pattern-audition.md).
  Scope/merge timing to be agreed with owner.

## Playback preparation feedback

- [ ] **Show script compilation activity at the far right of the main
  status bar.** During Roslyn script compilation/preparation (including
  compilation delaying the *first* preview note), display a distinct,
  readily noticeable status such as **Compiling scripts…** in bold.
  Show the activity while compilation is actually in progress and clear
  it on completion or failure without overwriting the existing status/
  diagnostics or claiming playback has started. Keep compilation off
  the realtime audio/PCM thread and preserve responsive UI behavior.
  Check both short and slow compilations and failure/retry transitions.
  **Context:** Owner-tested [PR #40](https://github.com/logiclrd/Heresy/pull/40)
  fixes an unrelated invalid Script Sequence blocking Synth preview; this
  separate UX request addresses the initial note-playback latency noticed
  during that test.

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

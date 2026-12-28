# MIDI keyboard input — design and implementation status

**Status:** Completed 2026-12-28 in [arc #145](https://github.com/logiclrd/Heresy/issues/145), nine independently qualified steps (M1–M7 including M5a–c). M1 establishes absolute live preview pitch, M2 the [device transport](midi-device-transport.md), M3 direct previews, M4 shared input, M5a–c the [unified recording/ordinary realtime head](recording-head.md), M6 absolute Program Change selection, and M7 compact endpoint/group selection. Physical Linux EK490+ and representative Windows/macOS virtual/Network MIDI acceptance passed. Final exact-head [CI #2530](https://github.com/logiclrd/Heresy/actions/runs/52262125665) passed all six jobs, with 6,911 tests passed, 23 existing skips, zero failures. The EK490+ front-panel selector saturates rather than wraps; incoming Program Change did not change that selector. Its internal powered synthesis response was not independently tested. The relative/recenter mechanism is superseded.

**Reading this design log:** Earlier M4/M5a/M5b descriptions are historical implementation boundaries, not competing current contracts. For current five-state transport, shortcuts, nearest-row quantization/correction, occurrence traversal, live revision and audition semantics, use the [unified musical head](recording-head.md), M5c section below and [editor workflows](user-interface-workflows.md#interactive-pattern-recording). For device/group and reconnect semantics use the [device transport contract](midi-device-transport.md). See [remaining TODOs](todo.md#midi-keyboard-input--remaining-enhancements) and [#150](https://github.com/logiclrd/Heresy/issues/150) for out-of-scope improvements.

## Scope and sequencing

The three main surfaces are (1) Pattern Editor note entry, shared keyboard/MIDI transport and musical-time recording, (2) absolute current Source selection driven by Program Change, and (3) always-Hold Synth/Sample live preview, with arbitrary microtonal pitches and continuous pitch bend. MIDI input is an additional external controller, not a General MIDI mapping for song Sources and not a replacement for physical-computer-keyboard editing. Use fake ports and deterministic tests alongside virtual and physical acceptance.

**Dependency/order:** Realtime Synth parameter audition was completed under PR #12 and provides the safe-audio-boundary publication/control infrastructure that MIDI can build on. M1 provides a runtime-only generalized direct live preview pitch control (see [live preview pitch](live-preview-pitch.md)); qualification was completed in PR #146. M2 establishes MIDI device I/O using DQD.MIDI 1.0.0. Subsequent steps consume the shared service without changing its native transport.

## Application-level MIDI transport (M2)

The application-owned optional [transport implementation and diagnostics](midi-device-transport.md)
uses DQD.MIDI 1.0.0, a dedicated consumer worker, generation-fenced
dispatcher delivery, explicit independent input/output presence and group
selection, and session-only preferences. Neither opening nor receiving
causes automatic transmission or editor/audio changes. Note On/Off,
Pitch Bend and Program Change are normalized, all 16 channels are retained,
and timestamps remain in the Stopwatch domain. M3 and subsequent steps
consume these events and terminate generation-owned state using the service's
lifecycle notifications; no such editor behavior is implemented in M2.

## Pattern Editor: direct pitched note entry

- A valid MIDI Note On with nonzero velocity, while a Pattern Editor is active, is routed according to the Pattern Editor's **Stop / Pause / Record / Play+Record mode** defined below. Stop auditions only; Pause inserts at the **current tracker cursor row and channel regardless of which field or child control currently owns keyboard focus**, then advances according to **Skip** (including Skip=0 and flattened Sequence boundaries); Record and Play+Record overwrite at the record head's current row **without applying Skip**. In insertion modes, resolve focus/selection into the **Note** field, collapsing expanded field state as needed, and perform cursor/selection/scroll/label updates synchronously before awaiting realtime audition. Honor the ordinary Pattern edit mask and Source/Volume preservation rules rather than fabricating an Avalonia physical key or bypassing the pattern command pathway.
- MIDI Note Off does **not** insert a pattern Note Off. Each Note On is a separate entry gesture (including possible repeated equal pitches); normal piano-key repeat suppression is irrelevant. Chord-tool interaction, selection clearing, and mask-dependent behavior should follow the existing pattern note-entry contract explicitly, rather than being guessed from keyboard event simulation.
- MIDI note numbers are absolute pitches independent of the Pattern Editor's **Base Octave** selector: MIDI 60 = Heresy's reference **C4**, pitch multiplier 1. For note number `n`, bend `b`, bend sensitivity `R` semitones, entry pitch is `2^((n - 60 + R*(b - 8192)/8192)/12)`. Values 0..16383 are valid, center is 8192; maximum upward deflection is just short of +R using the conventional signed scaling. Preserve the exact positive finite floating point multiplier in `StartPatternNote`. The renderer already supports non-semitone pitches. Display the nearest tracker name within 5 cents, marking deviations over 0.1 cent with a superscript `⁺` or `⁻`; outside 5 cents retain the numeric multiplier fallback. Detuned notes expose the exact stored ratio and cents in a tooltip. The same classification is used by Generation Trace, which retains its more precise numeric detail.
- Pitch bend is tracked per MIDI input/channel. The current bend is **sampled at Note On** and persisted in that note's pitch multiplier. **Later bend messages do not retroactively edit already-entered pattern notes.** Continuous bend automation recording is explicitly out of scope; it would need its own song representation and design.

### M4 implementation decision: live channel state and independent Hold

Effective channel **note Volume** is the remembered value of the actual
composite playback state for the editor, not a backward search of authored rows
or the current nullable editing stamp. For example, a rendered Volume of
48 remains authoritative when the cursor is after a notation-only 16
that has not been played. The PCM owner publishes the same recalled value
used by recursive sequencing, including the current voice/flattened source
curve, at producer render boundaries when manual playback is authoritative. A synchronous editor gesture reads
the last published value of the matching live request; it does not wait for
pending row deliveries or read mutable channel/voice objects. A channel
with no live state has the renderer's ordinary initial note Volume (64).
Note Volume is distinct from overall channel volume, source gain, and
master level. Neither the snapshot nor a reader reinterprets effects.

A successfully rendered Pause MIDI entry establishes the logical destination
channel's current note Volume from its actual individual Hold renderer
onset. The other lane's manual voice is unaffected: for example manual 48
and MIDI 60 sound independently, and a subsequent PC entry in Channel or
MIDI-fallback mode captures 60. This logical memory remains after Hold
release/cut; undelivered, rejected or preview-only (Stop/Shift) onsets do
not establish it. A later real manual note or note-volume operation regains
capture authority, using the live manual curve, not the cell text.
The composite PCM owner compares actual event frames on a shared output
timeline (manual then Hold if simultaneous), including the offset of a
lazily created Hold renderer. It publishes the resulting scalar at the
render boundary; the UI only reads that publication.

Manual rows and independently held preview notes have separate recursive
rendering states on the same output attachment. The Hold renderer is
prepared on demand on the non-render control worker; it cannot be affected
by the manual renderer's physical-channel replacement, virtual broadcasts
or effects. A first Hold can establish a compatible parked manual root
without playing the captured row. The first subsequent row uses that root;
neither input class replaces the other during compatible row/Pattern edits.
Both use the existing exact captured revision and input fencing. Explicit
transport reset or incompatible preparation/context replacement retires
the attachment, including both states. Per-articulation Hold release and
pitch controls address only the Hold renderer and do not create an audio
session. These are M4 transport foundations; Pattern UI routing and
qualification are tracked separately in the step.

## Pattern Editor: input modes, transport, velocity and record head (refined 16 November 2026)

Controls sit **at the top of the Pattern Editor** and apply to MIDI and
the physical computer-keyboard tracker piano alike. The editor has four
**mutually exclusive operating modes**, not two independent record/play flags:

| Mode | Incoming MIDI / tracker-piano note | Cursor / record head | Playback |
| --- | --- | --- | --- |
| **Stop** | Audition only; no Pattern-document edits or note-driven cursor changes | Stationary | No pattern-row playback |
| **Pause** | Enter notes subject to the Pattern edit mask | Advance according to the configured **Skip** after an entry | No pattern-row playback |
| **Record** | Enter notes at the current record-head row, with **Skip ignored** | Record head advances on the musical clock | Rows remain silent, but their **tempo/speed changes still affect clock advancement** |
| **Play + Record** | Same record-head entry semantics, with Skip ignored | Record head advances on the musical clock | Full row playback, across all channels and their effects |

- The control group consists of a **Stop** button, a **Pause** button, and
  one two-half **Play / Record** compound button. Maintain a **remembered
  resting mode** of Stop or Pause, updated whenever either resting mode is
  explicitly selected. Entering Record or Play+Record from Stop or Pause
  captures that mode; toggling between Record and Play+Record **does not**
  overwrite it. Pressing Play from Stop or Pause depresses **both** Play and
  Record. Pressing Record from Stop or Pause depresses Record alone.
  Pressing Play while only Record is depressed adds Play. Clicking either
  already-depressed half releases **both** halves and restores the remembered
  Stop/Pause resting mode. Clicking Stop or Pause explicitly selects that
  mode and updates the remembered resting mode.
- **Ctrl+Space** selects Play+Record, and **Ctrl+Shift+Space** selects
  Record without Play; while already recording, either shortcut changes
  the active recording variant **without replacing the captured resting mode**.
  **Shift+Escape in Record or Play+Record returns directly to the remembered
  Stop/Pause mode**. **Shift+Escape while in Stop or Pause switches to the other
  resting mode**, making it the newly remembered mode for any subsequent
  recording session. Thus Stop → Record → Shift+Escape → Stop and
  Pause → Record → Shift+Escape → Pause, even over repeated start/stop cycles;
  Stop → Shift+Escape → Pause → Record → Shift+Escape returns to Pause. These shortcuts
  choose modes rather than generating note events; standard text editing and
  unrelated modal contexts must not be hijacked. On macOS use Option+Space
  and Option+Shift+Space rather than Command+Space (Spotlight). Plain
  Escape exits the editor with existing cancellation precedence. These
  owner-approved binding changes are deferred to M5b.
- Stop is **audition-only for notes**: MIDI and the computer piano preview
  sounding notes with no Pattern-document edit, Note-field focus move or
  Skip/cursor advance. **Program Change Source navigation is still active in
  Stop if the separate MIDI Control checkbox permits it**. Stop is not a ban
  on all editor-state changes, only on note-driven document editing.
- In Record and Play+Record, the record head moves through rows using the
  song's **real effective musical row durations**, including tempo and speed
  changes from the Pattern or Sequence. **Record without Play must still
  evaluate tempo/speed changes**, even though the musical rows are not
  sounded. Do not implement silent recording as a fixed-interval timer.
  MIDI notes (and ordinary computer-keyboard piano notes) quantize against
  the actual containing **execution** visit's initial projected midpoint:
  before it current, at or after it actual successor, terminal fallback
  current. Later tempo changes affect real traversal but do not move the
  locked reference; see the recording-head timing contract. They do **not**
  themselves advance the head. See the [M5a timing/ownership contract](recording-head.md).
- During record-head modes, keep the selected channel while locking the
  cursor/focus **field** to the **Note** column; arrow navigation or a click
  selecting another channel lands in that channel's Note column. Cursor
  progression follows the record head rather than the Skip setting.
  Maintain correct alignment between playback and the displayed selected row,
  including the pattern editor's projected Sequence view.
- The adjacent **P / S** two-button selector is exclusive: **P** is selected
  by default; clicking P selects only P, clicking S selects only S, and
  neither click deselects both. **P** wraps the record head to the beginning
  of the *same Pattern* even when opened in a Sequence. **S** advances through
  the Sequence's next Pattern at the current Pattern's end; reaching the end
  of the Sequence **stops the record head**. The existing Sequence projection
  may contain non-editable script/missing separators or repeated references;
  traversing these cases must be explicitly handled without silently
  writing an uneditable row. P/S remains selected in Stop and Pause.
- The always-visible **Velocity** selector has three policies, separate
  from MIDI Control and the edit mask:
  - **Off:** audition at the actual current channel note Volume; offer blank.
  - **Channel:** audition at that same Volume and offer its explicit value.
  - **MIDI:** for a positive input velocity v, use
    `max(1, (64*v + 63)/127)` (integer division) divided by 64 for
    audition and explicit Volume. PC piano falls back to Channel; velocity
    zero remains Note Off. M3's other editors retain their linear velocity.
  The live manual renderer publishes remembered root note Volume, including
  actual voice/flattened volume curves, without accessing mutable renderer
  state from the UI or reconstructing prior notation. Absent live context
  uses the normal initial unity value. The offered field and audition
  level are independent. An editor starts in MIDI with active input,
  otherwise automatic Channel; connecting promotes only untouched
  automatic Channel, with no disconnect demotion or explicit-choice reset.
  - **The Pattern edit mask always wins.** Both normal Skip entry and
    record-head entry modify **only fields enabled by the mask**, with the
    same semantics as existing tracker-piano entry. When Volume is masked
    **on**, a proposed blank value clears that field and a proposed explicit
    value writes it; when Volume is masked **off**, retain the existing row's
    Volume untouched, regardless of velocity setting. Unmasked Source and
    effects remain intact. If Note itself is masked off, the normal
    keyboard-piano rules for the selected edit mask must govern the event.
- A MIDI Note Off is still only a preview-voice release and never writes a
  tracker Note Off event. MIDI Program Change navigation continues to be
  governed separately by **MIDI Control** below, including in Stop. MIDI
  input is optional; computer-keyboard recording with the same transport
  controls must remain usable without an attached MIDI device.
- **Record-only versus Play+Record must share one timing authority**; Play
  adds audible *whole-row* playback, not just auditioning the selected
  channel. The scheduling policy for a note recorded exactly on the playing
  row boundary, and re-entry when changing modes, requires a deterministic
  implementation/test contract rather than an implied UI-timer race.

### M5a engine implementation boundary

See [Musical-time recording head](recording-head.md) for actual engine,
transport, presentation and revision contracts, including producer-selected
resumable pause. Interactive editor functionality remains M5b.

### M5b interactive recording

The live editor now exposes the four-mode model, initial Pause/P, and
producer-owned P/S traversal. The mode shortcuts are Ctrl+Space and
Ctrl+Shift+Space on Linux/Windows, Option+Space and Option+Shift+Space on
macOS. Shift+Escape returns to remembered rest or toggles Stop/Pause
while resting; plain Escape exits the editor normally. This supersedes
the earlier proposed Escape binding below.

PC and MIDI pitched gestures share admission, actual-visit quantization
using the producer's locked initial timing reference, masks, chord/velocity
capture and atomic correction/history. The graphical transport controls
transfer focus to the pattern grid when clicked. F8 remains the global
panic, retiring the recording session and returning to the remembered
Stop/Pause mode while stopping all playback.
A performed note joins the actual root channel and is audible immediately
even in Record-only, rather than waiting for its snapped-to row.
Explicit PC Note Off/Cut follow the same live-now, quantized-on-replay
rule. At the recorded visit, only its authored Note-column operation is
suppressed; regular effects and later iterations are not suppressed.
MIDI Note Off still releases only its owned press, never writing an Off
to the score. In Pause, authored same-cell replacement cuts the earlier
associated articulation; distinct cells use ordinary NNA. Independent
non-authoring auditions remain independent. See [recording-head.md](recording-head.md)
for exact runtime association, retirement, pending decisions and the
limits of timing/voice coordination.

### M5c unified realtime playback and recording

The five editor states are Stop, Pause, PlayOnly, Record and PlayRecord.
Play and Record independently toggle playback and recording; switching
off the last active half returns to remembered rest. The joined Play +
Record Bridge selects both, or returns to remembered rest when both are
already selected. Explicit Stop-button click remembers Stop and invokes
global F8 panic, whereas Shift+Escape's resting-mode toggle does not.
PlayOnly keeps that resting editing policy. Ordinary
MIDI/PC authored entry writes the selected cell and performs once on the actual compatible root channel using
ordinary NNA, not quantized recording claims. Nonauthoring previews
continue in independent Hold. Exact press release/bend remains independent
of later channel onsets and recording disengagement.

A compatible move into recording adopts the actual root occurrence or
explicit matching alias, retaining the source and musical clock with a
new recording admission generation. Backing monitoring and traversal
are distinct from admission. Follow is forced during recording only,
then restores its remembered preference. F5/F7, Record toggled off
from PlayRecord, and normal editor exit can disengage without replacing
the renderer; explicit restart commands remain genuine restarts. The [unified musical head](recording-head.md)
and [editor workflows](user-interface-workflows.md#interactive-pattern-recording)
define the superseding current semantics; earlier mode descriptions in
this design log describe the historical M5b implementation.

### M4 implementation boundary

Stop and Pause are the only exposed transport modes; the pure transition
model additionally represents the two future recording states. MIDI and PC
entry share exact-pitch/chord editing and synchronous projected cursor
advancement. Manual row playback and Hold audition have independent
recursive render states attached to the same output. With no editable row,
Stop's MIDI audition can still use the selected Source via the existing
ad-hoc preview contract. In Pause the resulting explicit Source wins;
omitted Sources prefer the actual published root sequencing selection,
with the established Source-column inheritance across displayed rows
as fallback when no live Source has been selected. Volume is never
inferred from that notation. MIDI Note Off and bend control address unique press-owned virtual articulations (including
chord fan-out). Direct non-mixdown Sample and FM Synth notes without an
event-local Filter can use the existing absolute pitch token. Other
Sources and event-filtered/mixdown starts capture the bent onset but do
not continuously retune through that token. No continuous pitch automation
or Program Change controls are introduced by M4.

## Pattern Editor: Program Change controls current Source

- **MIDI Control**, directly below the Source ComboBox, is visible only when MIDI input is connected. A fresh editor defaults checked, including when opened disconnected; an explicit unchecked choice survives disconnect/reconnect and direct adjacent-editor navigation alongside Source and Velocity. It is not a song or global configuration setting.
- The number is the **raw** Program Change value `p` in 0–127, on any MIDI channel. For the actual existing toolbar catalog of N entries, N > 0 selects zero-based index `min(p, N-1)`; N = 0 is a no-op. A 1–128 printed patch selector that sends raw 0–127 selects the corresponding one-based entry. Overshoot clamps to the last item even if the wheel skips its exact ordinal. With more than 128 entries, the remaining entries still work through keyboard/dropdown selection. Programs 0 and 100 are ordinary selections, not reset markers.
- Every eligible message acts independently of the previous program or selection. Repeated messages can restore an item after a local selection. No relative deltas, wrapping, bank mapping, General MIDI instrument mapping, output pairing, baseline or outgoing messages. The hardware's physical saturation limits its control range; no rebase or reset experiment is required.
- The dispatcher-owned router selects the active application-relative Pattern Editor via its semantic program target before touching held-note ownership. This applies in all five modes (including Stop, PlayOnly and recording over a noneditable Script visit); it requires neither an editable row nor an active musical head. A retired input or editor, another modal/editor, or disabled control discards messages, without buffering/replay on return or enable. OS focus does not choose the receiver.
- Selection runs synchronously through the actual ComboBox Source ID synchronization before subsequent MIDI Note On capture. External selection skips manual focus/scroll and history-interruption side effects (in particular, it does not commit an unrelated pending Volume digit). It neither authors a cell nor changes mask, cursor, transport, bend or owned articulation; a prior captured gesture, including unresolved recording admission, retains its Source. Normal mouse/keyboard navigation retains its existing behavior. MIDI Control does not gate notes or bend.
- Options → MIDI Devices configures input and bend sensitivity only. M7 groups the dialog by endpoint presence and presents actual eligible groups separately without changing exact per-group route selection, Keep/None or explicit reconnect. See the [device transport contract](midi-device-transport.md). The independent outbound service and diagnostic send command remain available for explicitly initiated diagnostics; the application has no output-device selection for this feature.

## Synth/Sample Preview: independent Hold voices

- MIDI Note On in the **currently active Synth or Sample Editor** starts a live note of the editor's source, **regardless of focus within the editor**. Do not move focus. MIDI Note Off releases its corresponding note using Hold-style **Note Off**, regardless of Caps Lock and computer-keyboard Hold/Latch mode. Note Off outside a matching active press must not release an unrelated voice.
- MIDI preview voices are logically independent of the existing Test piano keyboard and use distinct press identities and virtual channel/voice namespaces. MIDI notes can overlap with PC-keyboard held and latched notes, including identical pitches. Computer-keyboard Latch neighbour suppression must **not cut MIDI notes**. F8 emergency stop should stop all preview voices; closing an editor or disconnecting its MIDI input should release/cut its device-owned voices and clean up mappings.
- Every newly started MIDI preview voice captures the channel bend currently in effect. Pitch Bend then retunes **all currently active MIDI voices belonging to that input/channel**, without retriggering, resetting oscillator phase, envelope, Sample position or compatible DSP state. Preserve each voice's **unbent MIDI note number** for absolute target recomputation, rather than repeatedly multiplying the last bent pitch. Consider audible release tails where still live. Bend does not affect PC-keyboard voices, other MIDI channels/devices, or authored graph parameters.
- Use the same 14-bit pitch formula as Pattern entry. Default bend sensitivity is **±2 semitones** (consistent with the EK490+ wheel's described whole-step bend), but expose/configure sensitivity and optionally recognize RPN 0 bend-sensitivity messages. Do not assume device/controller range is synchronized unless observed or configured.
- Use M1's [external preview pitch control](live-preview-pitch.md): supply the initial factor atomically with onset, then send an absolute factor to that articulation's explicit virtual channel and control token. The existing `SetPlaybackFrequencyCommand` retains its C4-referenced absolute-frequency semantics and is not enabled on explicit virtual channels. Do not reuse graph-definition parameter edits as MIDI pitch bend. A consumer must retain the current factor and unbent note pitch for an incompatible preview restart with a fresh token; account for fast wheel events, stop/release ordering and unusual MIDI Note On/Off repetitions.
- Pattern Editor MIDI velocity support is specified below, including preview loudness and optional baked Volume-column values. Synth/Sample/Conversion Test share a session-only MIDI Velocity checkbox, checked by default and hidden without a connected input. Checked yields velocity / 127 at onset; unchecked is full velocity. Sustain pedal and other MIDI expression controls remain deferred.

### M3 editor audition contract

- The single application MIDI consumer routes to the selected Synth, Sample or
  Conversion Test, independent of OS activation and Test keyboard focus.
  Modeless Synth Envelope/Filter child windows retain their graph's target; a
  genuine non-audition modal suspends routing. Returning never replays old
  held keys. Note Off applies to its original owned articulation.
- One held mapping per input generation/channel/note. A second Note On
  releases the previous articulation and starts a fresh voice/token, so its
  release tail may coexist. The next Off releases only the new articulation.
  Extra Offs do nothing. PC Latch neighbour suppression never cuts MIDI.
- Input generation owns sixteen raw wheel values (8192 on connect).
  Application-session sensitivity defaults to ±2 semitones and accepts
  finite 0–96 values; use absolute factor
  `2^(sensitivity * (raw - 8192) / (8192 * 12))` for held notes and
  retained tails. F8 and target changes preserve the connected raw values.
  No automatic centering. A new generation resets them.
- The shared preview controller retains bounded PC and MIDI histories, uses
  distinct process-wide editor voice IDs and per-articulation pitch tokens,
  carries normalized ingress timestamps to the live producer, and cancels
  pending onset/retune work at target, generation and panic boundaries.
  Sample compatible updates keep playhead, direction, bend and onset level;
  an incompatible MIDI restart uses fresh control and the current bend.
- Conversion no-selection audition uses original PCM. During a replacement
  prepare, retain the last ready audio for both already sounding and newly
  started notes. When no audio is ready, Hold/Latch/MIDI starts become silent
  placeholders; release before readiness forgets the placeholder, while
  a still-held or latched placeholder starts afresh on publication with its
  captured level and current bend. Failure and closing cut all voices and
  discard placeholders. Candidate supersession cannot publish late data.
  A compatible publication updates actual held voices without restarting.

## Qualification inventory (historical scope and completed acceptance)

The following describes the original qualification inventory; later M5c–M7 tests supersede the four-mode and pre-unification details. The arc issue and completed step reports record the actual executed cases.\n\n**Deterministic/unit/desktop CI using fake MIDI ports:**

1. Input parsing, 14-bit bend extremes/center and velocity-zero Note On; per-device/channel ordering; thread-safe dispatch and disconnect.
2. Pattern Note On regardless of selected field/textbox focus; Stop audition/no note editing, Pause Skip=0/1/>1, Record/Play+Record ignoring Skip, edit-mask behavior (including Volume clear-versus-preserve), record-head Note-column lock and channel switching, and last-note-wins at a row; last row/Sequence P-wrap/S-advance-and-stop, tempo and speed changes advancing a **silent** Record head at the same musical rate as Play+Record; undo/Source and no accidental Note Off entries; arbitrary bent pitch multipliers.
3. Stop/Pause/Record/Play+Record state-machine transitions including two-half button behavior, Ctrl+Space/Ctrl+Shift+Space, **remembering the Stop/Pause state on entry to recording and restoring it with Escape**, preserving that memory when switching Record ↔ Play+Record, repeated start/Escape cycles from both resting modes, clicking an already-active recording half, Escape alternating Stop/Pause and updating the remembered state, and P/S exclusivity/default; MIDI velocity on/off, computer-piano fallback and preview-versus-baked volume. Current Source selection maps every raw program 0–127 to its actual absolute ordinal with last-item clamp (including empty/single/large catalogs and repeated values), preserves ±1 shortcuts, applies in all five modes, has independent checkbox and generation/modal fencing, preserves pending edits/presses, and needs no output. Verify input-only dialog and independent diagnostics.
4. Synth/Sample preview concurrent notes, Hold release, independent PC/MIDI voice namespace, Latch isolation, per-channel bend of all active notes without retrigger or accumulated error, release tails, F8, editor closure/disconnect, Sample loop restarts and PCM continuity/underruns.
5. Native virtual-port integration where available without depending on a physical keyboard: ALSA sequencer on Linux, IAC on macOS, appropriate loopback on Windows; package/native ABI startup cases.

**Actual-device acceptance:** use captured raw values if printed labels differ, verify clamped ordinal selection, return from saturation, gate/reconnect, all five editor modes, note/Off/bend and app-relative modal/background routing. Verify actual input-only dialog and independent preview use on Linux, Windows and macOS using physical or virtual/Network MIDI as available. Do not attempt to reset the EK490+ selector or infer its powered synthesis behavior. Record physical observations without inferring hardware latency. The owner passed actual-device acceptance on Linux, Windows and macOS. Final M7 native nonzero-group selection/persistence was exercised on macOS, with actual event reception on group 0 only; managed tests cover nonzero route event routing and group-epoch rejection. No claim of native nonzero UMP reception.

## Pre-implementation notes (historical)

- `PatternNoteKeyboardEditor` is tied to computer key mapping, but `StartPatternNote.PitchMultiplier` supports arbitrary positive doubles. Add a MIDI-pitched entry path rather than synthesizing Avalonia KeyDown.
- `PatternSourceNavigation.Move` currently accepts only ±1 and clamps. Expand to signed deltas, preserve clamp semantics.
- Shared `PianoTestControl` and `PianoPreviewPlaybackController` already have separate keyboard, voice and live-audition responsibilities; add MIDI ownership without sharing computer-keyboard Held/Latch press state.
- `PlaybackSessionAudioSource` queues live events for audio-frame application. Generalized safe publication for ongoing Synth parameter changes should be developed before MIDI and reused where appropriate for pitch-control message ordering.

## References

- MIDIPLUS official EK490+ product: https://www.midiplus.com.tw/en/product-detail/EK490plus/
- MIDIPLUS EK490+ owner manual: https://www.midiplus.com.tw/cn/MIDIPLUS-Download-detail/0/Manual_Of_EK490plus_EN/
- [Completed Synth realtime audition and remaining TODOs](todo.md)
- [Pattern/Synth/Sample UI workflow](user-interface-workflows.md)
- [Audio output](audio-output.md)

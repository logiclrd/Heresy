# Heresy — development map

Completed development arcs, with concise summaries of features, architectural
decisions and discoveries. This is a historical completion record, not a
roadmap: open work belongs in [GitHub Issues](https://github.com/logiclrd/Heresy/issues)
or [docs/todo.md](docs/todo.md). Current behavior is defined by the
[documentation index](docs/README.md), source and regression tests.

## 2026-12-28 — MIDI keyboard input and live recording

[Arc #145](https://github.com/logiclrd/Heresy/issues/145), nine steps
(M1–M4, M5a–c, M6–M7; PRs #146–#149 and #151–#155), complete.
Final feature merge: `94babbe01b30b0327421cf9f0b7de9c2e668feac`.

- Created generalized absolute live preview pitch control (M1), preserving
  ongoing Sample position and Synth phase and composing external bend with
  authored pitch without accumulated error or restarting voices. Independent
  press-owned MIDI Hold auditions in Sample and Synth coexist with computer
  Hold/Latch; app-relative routing survives OS focus changes, respects modal
  context and generation boundaries, releases only owned articulations, and
  treats F8 as global panic.
- The libremidi investigation exposed native identity and lifetime constraints.
  Built the separately reusable MIT-licensed
  [DQD.MIDI 1.0.0](https://github.com/logiclrd/DQD.MIDI/tree/release-1.0.0)
  package for ALSA, classic WinRT and CoreMIDI, with six native RID assets.
  Heresy owns optional session-only device routing, a non-realtime service
  worker, normalized and ordered channel events, generation/loss fencing
  and explicit route selection. Keep exact endpoint/group descriptors and
  native incarnation validation; never identify routes by name or index.
  No MIDI dependency on functioning hardware for ordinary application use.
- Shared Pattern keyboard/MIDI input captures exact bent onset pitch,
  ordinary masks and chords, and Off/Channel/MIDI velocity policy using
  the actual effective channel note Volume. MIDI Note Off addresses the
  captured press, not the score. Continuous live bend uses currently
  supported absolute per-articulation pitch controls; unsupported recursive
  or filtered Sources capture bent onset only (#150).
- M5a–c generalized the original recording-head design into one
  revision-aware automatic musical head for ordinary playback and recording.
  Compatible handoffs retain clock, renderer, voices, invocation and queued
  events; monitor and recording admission are independent. Future rows see
  compatible nonstructural edits; incompatible structural revisions do not
  falsely attach the editor to old playback. Frozen/offline plans remain
  distinct. Unified five-mode transport, Record/Play bridge, remembered
  Stop/Pause, P-exact-occurrence repeat/S-one-shot traversal, forced Follow
  while recording, Script visits and boundary-aligned navigation.
  Moving input uses nearest row (upward midpoint), bounded backward
  correction of contiguous current-take snap-forward notes, atomic mask/
  history edits, immediate audible performance (including silent backing),
  no duplicate onset at the recorded visit, and same-visit supplantation
  versus full NNA for other visits. Ordinary non-recording edits use the
  actual compatible root channel without quantization; exact press
  release remains fenced independent of later channel onsets.
- EK490+ front-panel program counter saturates and cannot be rebased by
  received Program Change in observed tests. M6 instead maps raw 0–127 to
  actual Source ordinal, clamps to the last item, and gates selection with
  the session/editor MIDI Control checkbox without authored-note or voice
  side effects. Input-only MIDI Devices; independent outbound diagnostic
  capability remains. M7 groups actual endpoint presences with conditional
  Group selector, carrying the previous group number on deliberate fresh
  endpoint choices if offered. Exact Keep, Cancel, None, explicit
  reconnect, stale drafts and group-incarnation fences remain intact.
- Final [CI #2530 / 52262125665](https://github.com/logiclrd/Heresy/actions/runs/52262125665)
  at `88c3c62fdbe9117fb21e195e5baf7fbc0c5e3655` passed all six jobs
  (macOS ARM64 targeted retry), Debug compile and Release tests:
  6,911 passed, 23 existing skips, zero failures (6,934 discovered).
  Exact qualified content merged without file changes. Owner qualification
  across the arc used physical Linux EK490+ and virtual/Network MIDI on
  Windows and macOS. Final M7 ten manual cases passed; macOS nonzero group
  selection/persistence tested, real input received on group 0 only.
  Nonzero route event handling and stale group incarnation covered by managed
  tests; no claim of actual nonzero UMP reception or measured physical
  latency. Existing allocation/PCM regressions preserved.
- Follow-ups remain independent: [#150](https://github.com/logiclrd/Heresy/issues/150)
  recursive/filtered continuous live pitch control, recorded bend
  automation and wheel calibration, compact microtonal display,
  Instrument Editor audition and other documented TODOs. No release tag.

Permanent contracts: [device transport](docs/midi-device-transport.md),
[MIDI keyboard design](docs/midi-keyboard-input-design.md),
[live preview pitch](docs/live-preview-pitch.md),
[unified musical head](docs/recording-head.md) and
[UI workflows](docs/user-interface-workflows.md).

## 2026-12-20 — Platform-idiomatic dialog action ordering

[Arc #119](https://github.com/logiclrd/Heresy/issues/119), D1–D3
([PR #132](https://github.com/logiclrd/Heresy/pull/132)), complete.
Merged at `d8bfe035b0bfe67390ac1ff4eebbde0748153beb`.

- Centralized managed dialog action placement in `DialogActionPolicy` and
  `DialogActionLayout.CreateButtons`: stable semantic roles and original
  Button identities, independent of captions, default/cancel keys, focus,
  enabled state and result. Separate Windows, KDE Plasma, macOS and GNOME
  conventions; Windows-style deterministic fallback for unidentified Linux
  desktops. Exact desktop-token detection and documented legacy precedence
  need no additional native toolkit. Native OS dialogs retain native order.
- Migrated every multi-action managed dialog, including staged changes,
  asset recovery, import/preview plans, editors and irreversible Trim/Convert
  confirmations. GNOME places Cancel first; macOS places it before a primary
  Accept or last when there is none. Equal-priority recovery methods retain
  File/Folder declaration order, with initially focused Cancel and no
  unconditional default. Risky confirmations preserve safe negative actions.
- Standardized distinct action mnemonics and appropriate initial actual focus;
  preserved editor keyboard routes and independent selection/commit semantics.
  Corrected Audio Output shared header/row columns, speaker-chain help
  scrolling/minimum size and numeric access keys, Tone Filter local Apply vs
  global validated OK (including list Enter), Conversion ready-candidate Enter,
  and nested FM import acknowledgement/disabled preview sizing.
- D3 qualification-only: deterministic all-five-policy actual-window tests,
  physical KDE/GNOME/Windows/macOS qualification and a controlled unknown
  desktop resolver check. [Final PR CI 50684520489](https://github.com/logiclrd/Heresy/actions/runs/50684520489):
  6,660 passed, 23 platform-specific skips, zero failures; additional
  build/package/smoke checks passed. Owner accepted automated-only native-bypassed
  fallback prompts, exceptional risky OK/Cancel and preview-only Synth plan;
  no physical pass claimed for unreachable variants. No D3 code changes.
- Separate follow-ups #133–#142 (storage/codecs, native dialogs, input and
  diagnostic routing), including #140 macOS access-key activation; #144 initial
  focus indication (actual focus works) and #143 Tone Filter unapplied-draft
  cancellation UX. These are not resolved by this arc.

Permanent contracts: [UI workflows](docs/user-interface-workflows.md) and
[managed dialog inventory](docs/dialog-action-inventory.md).

## 2026-12-19 — Sample format conversion

[Arc #118](https://github.com/logiclrd/Heresy/issues/118), Steps 1–6
(W4a–W4f; PRs #124–#129), complete. Builds on non-destructive Sample
regions (#116) and physical Trim (#117).

- Added modal full-asset Sample conversion: WAVE PCM/float32, AIFF PCM and
  AIFF-C float32, FLAC 8/16/24-bit, Ogg Vorbis quality VBR, and native MP3
  VBR plus CBR. Bitrate sorting, optional grouping (on by default), and
  VBR/CBR views use distinct concrete option identities; PCM/FLAC are
  available in both modes. Nominal/estimated rates give way to measured
  whole-file bitrate without reordering until an explicit sort.
- Each selection independently encodes and decodes immutable original PCM
  off the realtime worker, with cancellable weighted progress and a 2 MiB
  encoded-data spool threshold. The qualified candidate swaps into existing
  Hold/Latch audition voices at their current playhead, direction and pitch;
  obsolete preparations cannot publish. Mode-independent selections
  survive filtering; hidden selections clear and restore original audition.
  Preserve native rate, channel order/count, logical frame count, Sample
  region and loop coordinates. Exactness is verified from actual decoded PCM.
- Shared the irreversible physical replacement transaction with Trim:
  memory-only pending assets need no save, persisted assets commit the new
  asset/manifest before retiring exclusively owned old bytes; linked/shared
  originals are retained. Confirmation and hard history boundaries protect
  both Song and Sample Undo/Redo, and failed/cancelled or truly identical
  operations do not reset history. No lossy implicit fallback.
- Corrected the standard MP3 gapless timeline globally, accounting for
  NLayer's 529-frame synthesis delay with the corresponding end adjustment;
  no private metadata or compatibility flag. Representation-preserving Trim
  uses the same inverse mapping and exact retained PCM verification.
  NLayer 3.0.1 fixed a discovered reservoir-wrap frame loss; the fixed
  regression fixture and strict raw-length/decoded-window checks remain.
- Genuine MP3 CBR via libsndfile/LAME: 148 of 216 investigated legal native
  indexed rate/channel/target combinations fit the requisite gapless tag.
  Eligibility follows MPEG frame geometry, not an empirical table; tagless
  imports remain valid, but tagless candidates cannot qualify. Verified every
  offered configuration at three source lengths and actual audio-frame target
  bitrate. Added temporary NAudio managed build submodule for the necessary
  bitrate-mode API, pending [NAudio #1527](https://github.com/naudio/NAudio/pull/1527)
  and qualified NuGet release ([follow-up #130](https://github.com/logiclrd/Heresy/issues/130)).
- Owner accepted W4a–W4f manual qualification; earlier CI failures resolved.
  Final W4f local Release: 6,589 passed, 23 existing platform skips, no
  failures. Final PR CI and [integrated main CI 50563879252](https://github.com/logiclrd/Heresy/actions/runs/50563879252)
  succeeded at merge commit `744326e558c4cc547b6955d21aca934f796a0c45`.
  Low-rate MP3 fidelity remains codec-dependent, not an automatic resampling
  or quality guarantee.

The provisional Vorbis managed-CBR extension and Opus encoding are deliberately
not planned absent practical demand. [Ogg Opus import (#131)](https://github.com/logiclrd/Heresy/issues/131)
is separate backlog work. See [Sample conversion design](docs/sample-conversion-design.md),
[Sample region/Trim design](docs/sample-region-design.md) and
[Sample storage](docs/sample-storage.md) for permanent technical contracts.

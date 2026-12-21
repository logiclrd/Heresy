# Heresy — development map

Completed development arcs, with concise summaries of features, architectural
decisions and discoveries. This is a historical completion record, not a
roadmap: open work belongs in [GitHub Issues](https://github.com/logiclrd/Heresy/issues)
or [docs/todo.md](docs/todo.md). Current behavior is defined by the
[documentation index](docs/README.md), source and regression tests.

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

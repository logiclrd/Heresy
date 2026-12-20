# Heresy — development map

Completed development arcs, with concise summaries of features, architectural
decisions and discoveries. This is a historical completion record, not a
roadmap: open work belongs in [GitHub Issues](https://github.com/logiclrd/Heresy/issues)
or [docs/todo.md](docs/todo.md). Current behavior is defined by the
[documentation index](docs/README.md), source and regression tests.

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

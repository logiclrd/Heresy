# Sample format conversion (issue #118)

## W4a: PCM WAVE foundation

Convert operates on the entire decoded asset, not the current playback region.
Sample rate, channel count/order, frame count, region, loop and source-channel
coordinates are preserved. The candidate is written, decoded through the normal
import path, and checked before acceptance. IEEE float32 preserves the canonical
PCM exactly; integer encodings use nearest-even quantization with saturation
(no normalization or dither). An integer candidate can itself be exact. The
decoded comparison is bit-exact, not a codec-name heuristic.

The modal lists concrete PCM WAVE encodings (8-bit unsigned; 16/24/32-bit signed;
32-bit float). The bitrate header reverses nominal bitrate order; candidate
completion does not reorder the entries. Status shows the actual encoded size
and effective bitrate including container overhead. Each selection starts from
the same immutable original, invalidates the preceding generation, stops its
audition voices, and disables Test/OK until decode and qualification succeed.
The same piano Test keyboard is available from the focused format list (including its items); ordinary list navigation remains available. Presses during candidate preparation are not queued or restarted when ready. The normal piano Test control auditions the decoded candidate using the original
region and loop. Cancel and supersession discard the private candidate; a late
result cannot become current. Encoding progress is determinate; decoder progress
is indeterminate. Small candidates reside in memory; large (>2 MiB) candidates
use private delete-on-close storage. The current span-based decoder may need a
transient complete encoded array during verification, but the large encoded
candidate is not retained in RAM while the dialog is open. Acceptance
materializes the encoded bytes once into pending ownership.

Commit uses the same irreversible replacement transaction as Trim: a pending
asset can change entirely in memory, otherwise a successful save is required.
Linked originals remain untouched; replacement is owned. Saving, collision
avoidance, safe retirement and cancellation are governed by that transaction.
A successful replacement resets both Sample and Song history; failed,
cancelled and identical-encoding operations do not. Identical encoding requires
both an identical byte sequence and identical decoded PCM. A regenerated WAVE
container can therefore be a real replacement even if its PCM is unchanged.
Candidate output names use -converted and the usual collision policy.

W4a deliberately introduces no new encoder dependencies. Other lossless
containers and compressed encoders, with their format-specific timeline and
delay/padding qualification, belong to follow-up slices.

## Manual qualification

| Test | Procedure | Expected |
| --- | --- | --- |
| W4a-T1 | Import stereo audio; define a partial region and loop; open Convert. | Five PCM options, nominal bitrate column toggles ascending/descending; selection shows actual bytes and bitrate. |
| W4a-T2 | Select 8-bit, audition in Hold/Latch directly from the focused format list or Test, select 32-bit float using mouse or arrows; try rapid changes and close during preparation. | Audible candidate only; no extra focus click required; arrow navigation still works; presses made while busy do not replay; previous notes stop; Test/OK disabled while busy; current selection alone qualifies; Cancel leaves audio/storage/history unchanged. |
| W4a-T3 | Select 8/16/24/32-bit integer and float32 in turn on a non-integer-grid float source. | Each is independently prepared from original; float32 is bit-exact; lower integer precision normally differs. Verify actual format using ffprobe and compare frame counts. |
| W4a-T4 | Convert pending imported audio in a new song. | No forced save, both undo/redo tiers reset, region/loop and full asset duration unchanged; later save and reopen produce the chosen encoding. |
| W4a-T5 | Convert persisted owned samples in packed and unpacked songs. | Successful forced save; full asset preserved, owned bytes replaced, obsolete exclusive file retired where applicable. Repeat conversion and check collision handling. |
| W4a-T6 | Convert a linked sample; cancel confirmation or lock the manifest and try again. | Source bytes never changed; Cancel or failed save leaves old sample and history intact; success creates owned copy. |
| W4a-T7 | Re-select float32 on the canonical float WAVE produced by Heresy (or the exact same integer encoding just produced). | Identical encoding is a no-op, no save or history reset. |

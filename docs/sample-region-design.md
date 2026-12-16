# Sample regions (W1)

Non-destructive region selection is separate from physical editing. Store
optional version-one `region` metadata (`startFrame`, `endFrameExclusive`);
absent means start zero and end follows asset length. Null end follows
the asset end. Explicit user edits require a nonempty interval within
PCM; if an asset is replaced with shorter data, resolve by intersection
with its current extent, without mutating the authored region. An empty
effective region produces no sound. No codec work or copying on region
edits. Loop parameters remain independently valid against the asset,
not restricted to the authored Sample region.

## Playback

Effective loop is the intersection of the authored loop and effective
Sample region, translated to the region-relative frame coordinate.
Empty intersection or authored None is effective None. Source offset,
seek, retrigger and natural end are equivalent to the physically cropped
PCM. Interpolation must not read excluded data. Preserve existing loop
and release behavior, sample rate and channel positions. Snapshot region
and effective loop on constructing a renderer; compare effective region
and loop for prepared onset migration. Ongoing Sample Test voices restart
at their original pitches on commit/history replay, not on pointer move.

## UI/history

Full waveform remains visible; excluded PCM dimmed. Sample handles orange,
Loop handles green, with effective loop fill and authored loop handles
even outside the sample interval. Pointer hit both: Sample without Shift,
Loop with Shift; only one type hit: manipulate it regardless of Shift.
Neither: normal new Sample range, Shift new Loop range. Nearest boundary
within each type. Capture choice at pointer-down. A dragged endpoint may
cross the opposite endpoint, which remains anchored at its original frame;
the moving handle switches sides, retaining at least one frame at equality.
Compute each preview from the original interval so repeated crossings do
not shift the anchor. One commit at release;
lost capture restores preview. Existing loop assistant remains an authored
loop operation. Region fields use asset coordinates; blank end means asset
end. Reset Sample Region restores default without changing loop. Invalid
drafts restore committed values. Sample metadata history is I/O-free
except existing explicit Move transaction boundaries. No physical Trim in W1.

## Manual W1 qualification

- W1-A: legacy Sample, entire asset plays; define Sample range both drag
  directions, verify excluded waveform visible, numeric fields and exact
  one-frame interval. Reset restores whole asset.
- W1-B: Shift-drag creates loop; both boundary types directly draggable,
  Shift resolves overlapping hit tolerances; change Shift during capture
  without changing target; capture loss restores preview. Cross each endpoint
past the other and back repeatedly, with the opposite endpoint fixed;
verify one-frame equality and asset edges, highlight follows moving side.
Both endpoint
  directions, no-op click/drag, hover feedback and all channels.
- W1-C: partial/full/disjoint loop intersection; Forward/PingPong and
  one-frame overlap. Move Sample region away and back, authored loop
  parameters/mode unchanged. Natural end, offset, retrigger, seek and
  fractional-rate interpolation match bounded audio.
- W1-D: numeric edits, invalid drafts, Undo/Redo, ongoing preview restart
  only on commit, latched notes and F8. Save/reload packed/unpacked,
  linked/owned assets, duplicated Samples with different regions and
  unchanged PCM/encoding. Move/Undo/Redo retains region metadata.
- W1-E: ordinary Pattern/Instrument/Synth use and playback/export;
  old snapshots retain previous region, new notes use current region.
  Verify no file writes from region edits, no playback allocations/underruns.

## Future W2/W3

Physical Trim creates a replacement immutable PCM/encoding pair, never
silently overwrites linked/shared files. Rebase boundaries with a defined
mapping from retained original PCM. Preserve playback timeline; undo
retains original metadata and payload. Exact float WAVE or appropriate
lossless encoding first. Later investigate MP3 frame dependencies/bit
reservoir, Vorbis overlap/granule clipping, Opus pre-skip and preroll;
retain compressed packets where qualified, with residual region metadata
if needed. Do not assume exact PCM equality from integer FLAC or a lossy
decoder restart. Automatic silence detection is a future non-destructive
region-selection operation. Interior deletion/cropping beyond region Trim
remain separate work.

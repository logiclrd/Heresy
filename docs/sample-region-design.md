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
and loop for prepared onset migration. Ongoing Sample Test voices adopt compatible region/loop changes on
commit/history replay, not on pointer move. See W1b below.

## UI/history

Full waveform remains visible; unreachable PCM dimmed (including after
an effective loop's end). Sample handles orange,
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
- W1-D: numeric edits, invalid drafts, Undo/Redo, ongoing preview transition
  only on commit, latched notes and F8. Save/reload packed/unpacked,
  linked/owned assets, duplicated Samples with different regions and
  unchanged PCM/encoding. Move/Undo/Redo retains region metadata.
- W1-E: ordinary Pattern/Instrument/Synth use and playback/export;
  old snapshots retain previous region, new notes use current region.
  Verify no file writes from region edits, no playback allocations/underruns.

## W1b: continuing Sample Test notes

Explicit Sample Test starts carry a prepared immutable Sample renderer,
rather than forcing a session rebuild when a metadata edit changed the
song revision. Existing scoped/ordinary playback retains its frozen
resolver. Commit/Undo/Redo of region and loop parameters sends one ordered
update to each tracked non-released preview voice. Producer resolves its
current live voice, ignores expired/missing/released/incompatible voices,
and adopts new renderer only for identical PCM and channel placement.

At the event boundary evaluate old unwrapped source position using the
integrated pitch trajectory, then recover the actual absolute asset-frame
coordinate and PingPong direction (reflection is at the final frame,
not the exclusive boundary). Translate into the new region. Before
effective loop, continue forward; inside Forward/None continue forward;
inside PingPong preserve direction where representable. Before Sample
start, at/after Sample end, or at/after an active loop's exclusive end:
restart the source at region-relative zero within the same voice.
If a Forward fractional wrap interval has no PingPong equivalent, clamp
to the nearest final frame. Preserve note age, pitch and filter state.
Restart uses the existing anti-click tail, not a second voice or a
full trajectory crossfade. Do not resurrect a naturally ended voice.
Encoding replacement still uses the previous explicit restart policy.

Waveform shades all unreachable PCM during both preview and commit:
outside the Sample region and after the effective loop end, if any.
Authored handles remain visible. Disjoint loops restore full Sample
region brightness.

### W1b manual acceptance

- G1: latched note in a loop, edit both ends while current position
  remains reachable; no attack restart.
- G2: move the loop beyond the current position, then enable/disable
  looping; playback continues forward from its actual position.
- G3: PingPong reverse leg, edit to another PingPong region containing
  current position; preserve direction. Change to Forward/None; advance
  forward. Fractional pitches and single-frame loops.
- G4: move loop end behind current position or Sample region past it;
  source restarts at Sample start, same voice. Repeat with Undo/Redo.
- G5: multiple simultaneous latched voices at different pitches; new
  preview note after edits must not rebuild/restart existing voices.
- G6: expired, cut, released voices and F8 cannot be resurrected by
  region/loop edit; unaffected Pattern/Sequence snapshots remain frozen.
- G7: shade after loop end and outside Sample; edit both region types
  during drag; disjoint/None restores reachable brightness.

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

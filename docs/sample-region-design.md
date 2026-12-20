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

## W2a: physical Trim (exact float WAVE)

Trim retains the effective Sample interval, NOT just the reachable
pre-loop/loop PCM. All channels, sample rate, order and every decoded
IEEE-754 bit survive. Use a new immutable sliced PCM and a pending
32-bit float extensible WAVE with an unspecified channel mask (spatial
placement remains Sample metadata) and fact chunk. No clipping or
quantization, including when the input was lossy. Output may exceed the
original encoded size. Confirmation states the new format and estimated
size. Original file metadata/chunks and compression are not preserved.
Full asset is a no-op; empty region cannot be trimmed.

Translate authored loop endpoints by clamping each to the retained
interval and subtracting the old Sample start. If they coincide, set
mode None; otherwise preserve authored mode (including None). Reset
Sample region to default. The resulting effective playback geometry
equals the pre-Trim geometry, including one-frame loops. Only discarded
PCM is removed; dimmed post-loop data inside the Sample region remains.

Trim is an irreversible physical optimization. A Sample with a pending
owned encoding and no persisted reference is replaced entirely in memory:
no implicit Save or Save As, no source-file operations, and no advance
of the saved-content baseline. It remains pending for the next ordinary
save. Otherwise, implicitly save the whole song. Prepare the replacement
on a detached graph in either case; for persisted assets, commit new
encoding and manifest/package before publishing live state. New filename
uses original stem plus -trim.wav, normalizing previous -trim and its
collision suffixes so repeated physical Trim does not accumulate markers.
A linked Sample becomes owned audio;
original link stays intact. Current unpacked exclusively owned originals
may be retired only after native reservation, byte verification and
reference revalidation before and after manifest commitment. Other
references, uncertainty, unsupported retirement or failure retain the old
file and produce a bounded retention notice with original path reveal.
No Move marker change. For an untitled song with a persisted reference
(e.g. a link), use Save As as part of the transaction, not as a separate
preliminary save. The shared confirmation warns that the operation
cannot be undone and whether the whole song will be saved;
Cancel is the safe default. Successful commitment establishes new
editor-local and whole-song baselines, discarding all Undo and Redo
checkpoints. Failure/cancel/no-op do not cross that boundary. Encoding
replacement follows the existing Sample Test restart policy; unrelated
playback snapshots may retain old immutable data until stopped.

### W2a qualification

- T1: full region disables Trim; choose nonempty subset, cancel confirmation
  (no Trim edit), then accept. PCM frame count and Sample start/end reset;
  eligible original retired only after save; otherwise retained. Leading only, trailing only, both, one frame.
- T2: partial/complete/disjoint active loops and None; verify rebased
  endpoints and mode; post-loop tail inside region remains. Same audible
  playback before and after Trim, including PingPong and fractional pitch.
- T3: automated exact-bit qualification: compare each channel and frame of
  persisted/reloaded Trim output with the corresponding original decoded
  PCM for stereo WAVE, MPEG Layer III, Vorbis and FLAC. Check native rate
  and retained frame count. New exact float WAVE; size may increase.
  Listening is only a supplemental check, not evidence of numerical equality.
- T4: establish both Undo and Redo histories; commit Trim, verify both
  tiers cannot traverse the boundary, subsequent edits undo normally.
  Cancel/no-op/failed save retain prior payload and histories. A failed
  save must display an owned error acknowledgement, not merely an
  offscreen status text. Audition follows existing audio replacement behavior.
- T5: untitled linked Sample requiring Save As (including picker cancel),
  packed, unpacked relative/absolute; immediately reopen saved song.
  Linked/shared/uncertain source retained; exclusive eligible owned original
  retired. Collision-safe replacement and unrelated edits committed.
  T5f: pending Sample in an untitled song; no Save As, trimmed pending PCM,
  dirty state retained, both histories reset; ordinary Save As/reopen later.
  T5g: newly imported pending Sample in a previously saved song; no save
  or source-file changes, saved baseline unchanged, dirty state retained,
  both histories reset; ordinary Save/reopen later.
- T6: Trim after explicit Move; no historical placement replay across
  the irreversible boundary. Verify retained reference list, natural
  height/scroll overflow and original-file reveal. Platform ordering
  cleanup is tracked separately in #119.

## W2b: format-preserving PCM Trim

Use the retained immutable encoded payload, not a fresh filesystem read.
For supported, structurally unambiguous WAVE (8/16/24/32-bit integer PCM,
32/64-bit IEEE float, including WAVE_FORMAT_EXTENSIBLE), AIFF integer
PCM and uncompressed AIFF-C (NONE, twos, sowt, fl32/FL32, fl64/FL64),
copy the exact retained interleaved encoded frames. Preserve the original
format descriptor (including extensible valid bits/channel mask or AIFF-C
compression/endian representation), sample rate and all original sample
bits, including integer and float64 precision beyond canonical float32.
Rebuild container and chunk lengths, even-byte padding, float WAVE fact
frame count, AIFF COMM frame count and zero-offset SSND. Keep required
AIFF-C FVER; incidental metadata (including source marker/loop chunks)
is not carried forward. AIFF output uses .aiff, AIFF-C uses .aifc,
and WAVE uses .wav. Import, Relink and asset recovery share the same
supported audio file filter, including .aifc.

Use the existing exact float WAVE fallback for compressed formats or
unsupported/ambiguous PCM layouts (e.g. duplicate data chunks, wavl,
nonstandard format descriptors, AIFF block/offset layouts). Never guess
compressed frame boundaries or requantize through integer PCM. Decode
the directly sliced candidate and compare its exact canonical PCM with
the retained original range before permitting publication; a mismatch
fails before commitment, rather than silently changing the approved
output format. The confirmation reports chosen actual format and exact
encoded byte count, original byte count and whether size increases.
The existing W2a irreversible transaction, naming, history barriers,
pending-memory exception and original-file retirement policy are unchanged.

### W2b PCM qualification

- W2b-T1: import 16-bit stereo PCM WAVE, trim a nonempty middle
  interval. Confirmation identifies 16-bit integer PCM WAVE, exact
  smaller byte count (44-byte conventional header + retained PCM bytes).
  Save/reopen and verify unchanged rate/channels and rebased loop.
- W2b-T2: 8/24-bit mono WAVE, retain an odd number of frames; correct
  data length and padding. 32-bit integer, float32/64 and extensible
  multichannel WAVE: preserve format and frame bytes, including bits
  beyond canonical float32. Automated raw-byte and decoded-bit checks.
- W2b-T3: AIFF/AIFF-C integer and float variants; verify actual format,
  COMM/SSND frame/chunk counts, FVER and correct endian bytes, re-open.
  Automated raw bytes, exact decoded PCM and padded chunk qualification.
- W2b-T4: unqualified Vorbis/FLAC/MP3 (see W3c/W3a/W3b) and ambiguous PCM layout use exact
  32-bit float WAVE fallback, with actual size in confirmation (including
  warning if larger); compare persisted/reloaded decoded PCM exactly.
- W2b-T5: repeat native vs fallback Trim across pending-memory and
  persisted owned/linked Samples; verify normal W2a transaction policy,
  original retention/retirement, filename collision safety and history
  reset. Cancel confirmation and verify unchanged source and histories.

## W3a: compressed-frame FLAC Trim

Native FLAC is a frame-addressable compressed representation. A physical Trim
retains precisely the complete FLAC frames intersecting the effective Sample
region. Excluded PCM within the first and last surviving frame remains available
in the new asset but outside its editable region. Rebase the Sample region and
loop endpoints by the physical leading removal, clipping authored loops only to
the actual surviving PCM. The effective loop and the playback interval remain
unchanged. An already block-minimal region is a no-op, including a partial region
within a one-frame FLAC: no conversion, confirmation of irreversibility, save,
retirement or history reset. The Trim command explains this when invoked.

Parse the native FLAC metadata and every frame's header, subframe structure,
Rice-coded or escaped residual and CRCs; do not scan for apparent sync words.
Require contiguous frame/sample numbering, consistent channel/rate/precision,
valid block geometry and agreement with the original decoded PCM. Copy the
selected compressed subframes and padding byte-for-byte, renumber frame/sample
headers, regenerate CRC-8 and CRC-16, retain the STREAMINFO block-size bounds,
recompute total sample count and frame-size bounds, and clear the obsolete MD5
(FLAC defines all zero as unknown). Drop optional metadata, including seek tables
and comments. Output is native .flac. Independently decode the entire candidate
and compare every canonical PCM bit, including both residual regions, before
commit. Any structurally unqualified compressed layout uses the existing exact
float WAVE plan; a failure verifying an approved FLAC output aborts the operation.
The confirmation distinguishes physical removal from residual exclusion and
reports the exact planned byte count. All W2 transaction rules remain in effect.

### W3a qualification

- W3a-T1: long mono/stereo FLAC, choose a middle interval with neither boundary
  aligned to FLAC blocks. Confirmation reports physical leading/trailing removal,
  residual excluded PCM, FLAC format and exact output size. Save/reopen; verify
  playback region and effective loop relative to the new physical asset. Use
  ffprobe to inspect codec, sample rate, channel count, and packet durations.
- W3a-T2: trim at aligned boundaries, including leading-only/trailing-only and
  a short last block. Exact alignment resets the region to the whole new asset.
  A repeated Trim without a newly removable complete frame explains the no-op;
  neither histories nor saved files change. Narrow further across a complete
  block, Trim again, verify the stable filename and correct rebasing.
- W3a-T3: compare exact original and candidate PCM bits and compressed subframe
  bytes in automated fixed- and variable-block tests, including stereo
  decorrelation and multi-byte rebased sample numbers. Corrupt CRC does not
  qualify for compressed copy. A partial single-frame FLAC is a no-op.
- W3a-T4: pending owned FLAC (no forced save), persisted packed/unpacked owned,
  linked and shared sources (owned replacement; linked/shared original intact),
  cancel and failed-save paths. Normal history barrier only on actual commit.

## W3b: compressed-frame MP3 Trim

Qualify contiguous non-free-format MPEG-1/2/2.5 Layer III streams with
consistent version, sample rate and channel count. Parse frame headers,
side information (including main_data_begin), protected-frame CRCs,
ordinary leading ID3v2/trailing ID3v1 and first Xing/Info frame.
Require frame counts, reservoir geometry and canonical PCM length to
agree. Unsupported layouts (including Layer I/II, VBRI, free format,
interleaved tags, inconsistent format and unqualified gapless metadata)
retain the exact float WAVE fallback.

A selected interval intersects complete MPEG audio frames, but the
first such frame is not independently decodable. Copy preceding real
warm-up frames (two granules) to establish hybrid overlap and synthesis
filter history. If copied frames borrow earlier main-data bytes, prepend
a valid silent carrier frame whose final main-data slots contain the
exact required reservoir suffix. No copied frame, including warm-up
and postroll, has any byte changed. Retain a native postroll frame when
possible. Use a new Xing/LAME tag with actual frame and byte counts,
standard encoder delay and padding to hide only the codec context
from decoded PCM, and recalculate tag/music CRCs. Drop old tags,
seek tables and encoding-specific metadata.

**W4e correction:** for structurally qualified LAME-format Xing/Info tags
(including FFmpeg Lavc/Lavf), the NLayer raw decoder window begins at
`encoderDelay + 529` and ends at `rawFrameCount - encoderPadding + 529`.
Decode the raw audio continuously (without feeding the metadata frame to
NLayer), retain exactly that window and verify the raw frame count.
This also fixes NLayer's single-frame limit on applying gapless delay.
NLayer 3.0.1 is required: 3.0.0 mistook an exactly wrapped 8192-byte
Layer III bit-reservoir write index for an empty reservoir, dropping
or corrupting the subsequent frame (upstream issue
[naudio/NLayer#59](https://github.com/naudio/NLayer/issues/59)).
In the W4e seeded stereo noise V2 regression, all 88 MPEG-1 audio frames
are present, but the first 29 fill exactly 16384 main-data slots and
the next borrows 441 bytes. The old decoder reports 101376 raw PCM
frames but returns only 100224, one MPEG frame short. With 3.0.1 the
same continuous decode supplies every frame; no synthetic PCM, altered
tag, or relaxed count check is needed. This fixes the shared decoder
rather than compensating in either conversion or Trim.
Unqualified streams, including ones without recognized native gapless
metadata, retain the permissive NLayer import behavior; never invent
missing PCM. The Trim planner uses the same exposed PCM window. When
writing a replacement tag, subtract the synthesis delay from the raw
leading exclusion and add it to the raw trailing exclusion (prepend a
silent context frame if an untagged source's raw prefix would otherwise
require a negative encoder delay). No manifest field or special MP3
tag dialect is needed. **Existing modules intentionally adopt the corrected
MP3 interpretation on next load**; retained files and encoded SHA-256
hashes do not change, but decoded audio origin/length and existing region
or loop behavior may change. Owner approved this hard fix before W4e.
Its exposed PCM is an exact contiguous interval
of the original canonical decoded data. The ordinary editable region
retains sub-frame exclusion, and authored loop endpoints are rebased by
the actual physical PCM removal. If no complete encoded frame can be
eliminated after accounting for required context, leave the asset and
region unchanged without save or history reset. If structural or
decoded-bit equivalence cannot be proved, offer the float WAVE fallback
before confirmation. No silent requantization or fallback after approval.

### W3b qualification

- W3b-T1: long stereo MPEG-1 Layer III MP3 (CBR or VBR) with a nonempty
  middle region. Choose boundaries neither aligned to decoded packet
  boundaries. Confirm compressed-frame MP3 output, smaller byte count,
  residual region and exact intended playback/effective loop. Reopen.
  Inspect codec, sample rate and channels with ffprobe.
- W3b-T2: leading-only and trailing-only trims; repeat an already minimal
  region (no-op), then choose a narrower region excluding additional
  complete frames and trim again. Verify stable name, rebasing and that
  no-op leaves histories and files intact. Boundary alignment is relative
  to native decoded PCM, accounting for source gapless delay.
- W3b-T3: automated exact decoded bit and source frame byte comparisons
  for real MPEG-1 stereo VBR, MPEG-2/2.5 mono CBR with reservoir borrowing,
  native gapless delay/padding, repeated Trim, packed persistence/reopen,
  and structurally truncated input fallback.
- W3b-T4: pending owned, persisted owned, linked and shared MP3 sources;
  normal W2 ownership, transaction and history rules. In particular,
  pending memory-only Trim does not force a song save, linked original
  bytes remain intact, and cancellation/failure leaves state unchanged.
- W3b-T5: unqualified input (e.g. MPEG Layer II) is still trimmed as
  exact float WAVE, with format and size specified before confirmation.

## W3c: compressed-packet Ogg Vorbis Trim

Parse one contiguous Ogg logical stream in page order, checking capture,
sequence, continuation/lacing, serial, BOS/EOS, granules and page CRCs.
Read the Vorbis setup geometry to identify each packet's block mode and
validate neighboring window flags. The first retained audio packet is
warm-up context and emits no PCM; subsequent packets preserve the exact
original overlap. Distinguish the Vorbis container's packet-center granules
from NVorbis's exposed overlap boundaries when block sizes change.
Reconstruct Ogg pages, including continuation laces, a zero initial audio
granule, rebased subsequent granules, EOS clipping and checksums. Preserve
identification, setup and every retained audio packet byte-for-byte; replace
optional comments with a minimal vendor record. The output is native .ogg.

The original PCM is authoritative: independently decode the constructed
candidate and compare all surviving float bits, including residuals. Do not
commit merely on agreement of packet or granule lengths. Ordinary Sample
region/loop rebasing, pending-memory behavior, ownership, history and failure
rules are unchanged. If no full packet can be removed after warm-up, explain
the no-op. Unsupported or unqualified streams (including chained/multiplexed
Ogg, invalid checksums or nonzero initial granule origin) use exact float WAVE
before confirmation. No hidden decode metadata or re-encoding is required.

Sequential chained Ogg Vorbis import decodes each complete EOS-to-BOS link
with fresh decoder state and concatenates the native interleaved PCM in file
order, including each link's independent EOS clipping. All links must have
identical sample rates and channel counts; format changes, invalid subsequent
links and unsupported link codecs are rejected rather than silently dropping
audio or resampling. Multiplexed logical streams are not sequential links and
retain the ordinary import behavior. Trim of a chain remains the exact float
WAVE fallback, including selections spanning link boundaries.

### W3c qualification

- W3c-T1: long mono/stereo Ogg Vorbis, middle nonaligned region; native
  compressed packet output, residual region and exact byte count; save/reopen,
  verify loop and playback. Compare audio packet SHA-256 sequences (not whole
  file byte runs) with ffprobe or an independent Ogg packet parser.
- W3c-T2: leading-only, trailing-only, repeated no-op and narrower repeated
  Trim. Verify residual region and loop, stable filename, untouched histories
  on no-op. Mixed short/long window transitions supported when qualified.
- W3c-T3: automated independent packet reconstruction and CRC verification,
  variable-block mono/stereo fixtures, every exposed float bit, original EOS
  clipping, mixed-window transitions, packed persistence/reopen and repeated
  Trim; unqualified container or PCM mismatch selects float-WAVE fallback.
- W3c-T4: pending memory-only owned, persisted packed/unpacked owned, linked
  and shared sources; existing W2/W3 transaction and history rules.
- W3c-T5: structurally unqualified Ogg (e.g. a chained stream) still uses exact
  float WAVE if it can be imported; confirm format and size before commitment.
  W3c-T5a: concatenate two compatible independently encoded Vorbis files;
  import their combined duration and verify playback crosses the link boundary.
  Trim across that boundary to exact float WAVE, save and reopen.
  W3c-T5b: concatenate files with different sample rates or channel counts;
  import must fail with a clear format-change diagnostic. Automated tests also
  cover reused serials, truncated subsequent links and invalid page checksums.

## Future region and compressed-domain work

Subsequently add other compact lossless encodings only when decoded PCM
equivalence is qualified; do not silently quantize. Investigate additional Vorbis initial clipping layouts. Ogg Opus import
is separately planned in [#131](https://github.com/logiclrd/Heresy/issues/131);
representation-preserving Opus Trim could subsequently investigate pre-skip
and preroll without an encoder. Retain compressed packets where qualified, with residual
region metadata if needed. Do not assume exact PCM equality from integer
FLAC or a lossy decoder restart. Automatic silence detection is a future
non-destructive region-selection operation. Interior deletion/cropping
beyond region Trim remain separate work.

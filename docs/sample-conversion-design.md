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
the same immutable original, invalidates the preceding generation, and
disables new notes/OK until decode and qualification succeed. Existing latched
(or still-held) notes continue using the last ready PCM, even if conversion fails.
A single explicit voice-set update at a render boundary swaps in the new PCM,
with the same unwrapped playhead, fractional position, pitch and PingPong leg.
Expired, released, cut and unrelated voices are not restarted or replaced.
F8 remains available during conversion. The existing region/loop-edit update
still requires the same immutable PCM; conversion uses a distinct timeline-
compatible preview-only command.

Test is ready immediately on opening the dialog: with no target selected it
uses the original immutable decoded PCM and playback geometry, without any
conversion or enabled OK button. Notes started on the original transfer to
the first qualified candidate just like any other audition transition.
Clearing the format selection cancels pending preparation and restores the
original sound on the existing voice IDs using the ordered PCM replacement.
The same piano Test keyboard is available from the focused format list
(including its items); ordinary navigation remains available. Presses during
candidate preparation are not queued or restarted when ready. Cancel and
supersession discard the private encoded candidate; its decoded PCM can live as
long as it is still being auditioned. A late result cannot become current.
Progress reports separate encoding and decoding/qualification phases. Initial
visual weights are estimates: integer WAVE 60/40, float WAVE 50/50. WAVE reports
determinate decoding progress, including a small final qualification allowance.
Codecs without measurable progress can animate within only their current
weighted phase, retaining filled preceding ticks. Additional encoders should
tune their phase weights using measured or estimated durations. Small candidates
reside in memory; large (>2 MiB) candidates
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
| W4a-T2 | Select 8-bit, audition in Hold/Latch directly from the focused format list or Test, select 32-bit float using mouse or arrows; try rapid changes and close during preparation. | Existing latched notes continue uninterrupted on last ready PCM, switch together at the current playhead/direction when the new candidate qualifies, and can be stopped with F8 even while busy. OK disables acceptance while busy; Test remains enabled, new notes use ready audio or silently wait for publication; Cancel cuts audition and leaves storage/history unchanged. |
| W4a-T2b | Use a distinctive PingPong loop and latch multiple pitches, switch formats during a backward traversal; choose a large asset to observe encode and decode separately. | Retain phase/direction and pitch across replacement; no retrigger. Previously ended notes remain ended. Progress advances through weighted encode/decode portions without jumping back. |
| W4a-T3 | Select 8/16/24/32-bit integer and float32 in turn on a non-integer-grid float source. | Each is independently prepared from original; float32 is bit-exact; lower integer precision normally differs. Verify actual format using ffprobe and compare frame counts. |
| W4a-T4 | Convert pending imported audio in a new song. | No forced save, both undo/redo tiers reset, region/loop and full asset duration unchanged; later save and reopen produce the chosen encoding. |
| W4a-T5 | Convert persisted owned samples in packed and unpacked songs. | Successful forced save; full asset preserved, owned bytes replaced, obsolete exclusive file retired where applicable. Repeat conversion and check collision handling. |
| W4a-T6 | Convert a linked sample; cancel confirmation or lock the manifest and try again. | Source bytes never changed; Cancel or failed save leaves old sample and history intact; success creates owned copy. |
| W4a-T7 | Re-select float32 on the canonical float WAVE produced by Heresy (or the exact same integer encoding just produced). | Identical encoding is a no-op, no save or history reset. |

## W4b: FLAC

Three FLAC settings (signed 8-, 16- and 24-bit PCM) use the existing
NAudio.SoundFile/libsndfile/libFLAC encoding stack shipped for offline rendering,
at its default compression level. The packaged libsndfile supports these
precisions, not 32-bit FLAC; no float FLAC setting is offered. For sources
outside its supported channel/rate range, the FLAC entries are omitted.
The shared WAVE integer quantization is applied explicitly before encoding;
the resulting exact integer-grid float values are passed to the native writer.
The normal managed FLAC import decoder qualifies STREAMINFO, frame count and
every quantized PCM bit before allowing audition/commit. Arbitrary float input
can lose precision even though FLAC compression itself is lossless.

Before preparation, WAVE displays the nominal payload bitrate and FLAC
displays an explicitly labelled estimate, scaled by source rate, channels
and target bit depth. Estimates use depth-specific median compressed/raw
bitrate ratios measured on 5,436 audio assets with the Xiph.org FLAC
reference encoder at compression level 5 (16,308 encoding passes).
The data contained 4,929 stereo 48 kHz and 507 stereo 44.1 kHz sources.
Each measurement is normalized as effective compressed bitrate divided by
`sampleRate * channels * targetBitsPerSample`, with consistent units,
before taking the unweighted per-depth median.

| Target depth | Q1 ratio | Median ratio (used) | Q3 ratio | Estimated 48 kHz stereo kb/s |
| --- | ---: | ---: | ---: | ---: |
| 8-bit | 0.1649 | 0.1966 | 0.2566 | 151.0 |
| 16-bit | 0.1792 | 0.2239 | 0.3081 | 343.9 |
| 24-bit | 0.3873 | 0.4351 | 0.5083 | 1002.5 |

These medians replace the initial 0.568 ratio from a full-song CD survey.
Very short files can exceed the raw bitrate due to container overhead, so
the mean is less representative of a typical file. The estimates
extrapolate linearly to other rates/channel counts (the calibration corpus
is entirely stereo); they are not encoder guarantees or individualized
predictions, and the encoder/container overhead may differ in Heresy.

The original asset is unchanged by candidate preparation. Once a candidate
qualifies, its row displays the actual effective bitrate (including
container overhead), and the status also displays the actual byte count.
Only per-setting measured scalars survive supersession; no old candidate
is retained. Completion updates the row's text in place without moving
items. Explicit bitrate sorting uses actual measurements when available,
otherwise nominal/estimated rates. Unknown rates, if any, sort last in
both directions. Encode/decode progress is initially weighted
70/30 (an estimate, not measured calibration); encoding reports submitted
frame blocks, decoding reports reconstructed PCM blocks and conversion to
float, and the final allowance covers verification. Cancellation is checked
between encoder blocks, decoder block writes and verification blocks.
Existing audition transfer behavior is unchanged.

The native encoder writes into a seekable output that starts in RAM and
spills to private delete-on-close storage when the *encoded* size crosses
2 MiB. Header backpatching retains the correct stream position. The normal
import decoder can still use transient contiguous buffers during
qualification; those are not held by the candidate. Accepted names use
`-converted.flac` and the existing collision/retirement transaction.

### W4b manual qualification

| Test | Procedure | Expected |
| --- | --- | --- |
| W4b-T1 | Open Convert on a conventional stereo sample; toggle bitrate sort twice. Select all three FLAC rows and at least one WAVE row. | FLAC estimated and WAVE nominal bitrates interleave by numerical order. Every completed row changes to its actual bitrate in place; previous measurements remain visible. Explicit sorting uses the displayed rates; completion itself never moves a row. Actual size also shown in status. |
| W4b-T2 | Use a 16-bit integer source, select FLAC 16 and 24, then FLAC 8. Repeat with loud/non-grid float32. | 16/24 bit-exact for the integer source; 8-bit normally quantized. Float source may quantize at all depths. After saving, ffprobe reports selected depth and unchanged channels/rate/duration. |
| W4b-T3 | Latch several pitches on a loop; alternate between WAVE and FLAC settings, including rapid changes during encode/decode. | Existing PCM remains audible until qualified; current voices switch at their playheads, no late candidate or retrigger. Progress covers both phases; F8 stops during conversion. |
| W4b-T4 | Convert a pending sample, save and reopen. Then convert a persisted owned or linked sample; try Cancel before confirmation and subsequently accept. | Correct .flac suffix, full asset and region/loop preserved, pending conversion needs no save, persisted conversion uses the existing irreversible commit and source retention/retirement rules. |
| W4b-T5 | Repeat the exact same FLAC setting on a result generated by Heresy; then physically trim a sufficiently long FLAC result. | Repeated deterministic encoding is a no-op. Trim retains FLAC with packet/block alignment residuals, if applicable. |
| W4b-T6 | Run Convert on a large (preferably incompressible) sample; switch selections or close midway. | No stale candidate, original unaffected. Actual encoded storage threshold and cleanup are additionally tested automatically. |

## W4c: AIFF and AIFF-C

Five additional uncompressed PCM settings: classic AIFF signed 8-/16-/24-/32-bit
integer and AIFF-C big-endian IEEE float32. All have nominal payload bitrate
computed like WAVE, with the measured effective container bitrate replacing it
in place after qualification. The 64-bit floating-point AIFF-C import and
representation-preserving Trim paths are unchanged; encoding float64 from the
canonical float32 PCM would add no precision. No extra AIFF-C integer options
are needed because classic AIFF already represents those depths.

WAVE and AIFF use the same buffered PCM writer, saturation and nearest-even
quantizer, with format-specific header and byte order. AIFF uses signed 8-bit
PCM (unlike unsigned WAVE 8-bit), and all its integer and float samples are
big-endian. The AIFF header includes COMM and SSND; AIFF-C adds the required
FVER and a `fl32` compression ID and even-sized Pascal name inside COMM. The
positive integral sample rate is encoded exactly as an IEEE 80-bit extended
number. SSND offsets and block size are zero; odd payloads receive one zero
pad byte not counted in the chunk length. These layouts are accepted by
the existing representation-preserving Trim planner.

Normal AIFF import decoding also accepts an optional progress callback when
used for candidate preparation. Integer and float conversion reuse the
estimated WAVE phase weights (60/40 and 50/50); parsing/copying, per-block
progress, immutable PCM qualification and cancellation remain off the
realtime worker. The existing FLAC per-sample verification of intended
integer quantization is now shared by all integer conversions. Float32
candidates must preserve every canonical PCM bit. Small and large candidates
use the same known-size memory/private-file policy as WAVE. The standard
replacement transaction uses `-converted.aiff` or `-converted.aifc`.

Container layout reference: Apple, *Audio Interchange File Format AIFF-C*,
Common Chunk and Sound Data Chunk (1991):
https://www.mmsp.ece.mcgill.ca/Documents/AudioFormats/AIFF/Docs/AIFF-C.9.26.91.pdf

The Convert dialog also offers a **Group** checkbox (checked by default as of W4d) to
the left of the bitrate header. When checked, format families are sorted
alphabetically (AIFF and AIFF-C share a family), then each family is sorted
by the selected bitrate direction. Changing the bitrate direction never
reverses family order. When unchecked, the combined list is sorted by
bitrate alone. Either explicit sort uses the best currently available rates
and preserves the selection, candidate, ongoing preparation and audition;
completion updates the measurement in place without moving rows.

### W4c manual qualification

| Test | Procedure | Expected |
| --- | --- | --- |
| W4c-T1 | Open Convert with a conventional stereo Sample. Select each of the five new rows, toggle bitrate sorting. | AIFF/AIFF-C rows have the same nominal bitrate as matching WAVE settings; measured actual rates replace the nominal values in place. Explicit sort uses the best current figures. |
| W4c-T2 | Convert a true float32 source to AIFF 8/16/24/32 and AIFF-C float32; also use an integer-grid source. Save the results and inspect with ffprobe. | Correct native rate/channel/frame count and signed big-endian integer or big-endian float32 format. Float32 round trips bit-exactly; integer quantization follows the corresponding WAVE policy. Numerical equivalence and container fields are covered by automation. |
| W4c-T3 | Use mono 8-bit and mono 24-bit with odd frame count; save each; Trim to another odd-frame interval. | Proper zero padding outside SSND chunk length; Trim retains AIFF and the selected native frames. Automated tests also check chunk bytes and exact PCM. |
| W4c-T4 | Latch multiple pitches on a looping Sample, switch between WAVE, FLAC, AIFF and AIFF-C; use a large source and change formats or close while preparing. | Audition retains playheads/pingpong direction until the latest candidate qualifies, F8 works during conversion, encode/decode progress separate, no stale candidates or committed changes on Cancel. |
| W4c-T5 | Convert pending, saved owned and linked Samples to AIFF/AIFF-C, save and reopen. | Appropriate extension, full decoded asset and region/loop preserved; established irreversible save, history and source-retention semantics. |
| W4c-T6 | Re-select the identical Heresy-generated AIFF/AIFF-C format then Trim a nontrivial region. | Identical conversion is a no-op. Trim preserves AIFF/AIFF-C exactly, without re-encoding the sample bytes. |
| W4c-T7 | Toggle Group on and off with both bitrate directions, with a qualified candidate selected; also toggle during preparation/audition. | Unchecked: one bitrate-sorted list. Checked: AIFF/AIFF-C, FLAC, WAVE in that order in both directions; bitrate order reverses within each family. The existing selection, candidate, ongoing conversion and audition survive; completed measurements update in place. |
| W4c-T8 | Open Convert on a looping Sample without choosing a target. Test in Hold and Latch modes from Test and the focused list; latch several pitches, then select a noticeably different format (e.g. 8-bit for a very quiet source). Clear the selection if possible; exercise F8 and Cancel. | Original PCM audible immediately, OK disabled until a target qualifies, no conversion performed until selection. Original latched notes continue through preparation and change at their current playheads/directions. Clearing selection restores original PCM without retrigger; F8 stops voices and Cancel leaves the source untouched. |

## W4d: Ogg Vorbis

Use the existing NAudio.SoundFile/libsndfile/libvorbis native encoding stack.
Offer the eleven VBR qualities 0–10 (native quality 0.0–1.0); no artificial
fixed bitrate, normalization, resampling or channel mixing. Vorbis explicitly
represents up to 255 channels; encode finite canonical PCM in existing
interleaved channel order. Unsupported native encodes fail before publication.
The decoded value comparison remains literal; unlike integer PCM, Vorbis
has no prescribed quantization grid, and changes are labelled lossy compression
in both audition status and the irreversible confirmation. Do not infer a
no-op merely because the input is already Vorbis or shares a quality label:
a further lossy transcode can change the audio. The exact byte-and-PCM no-op
rule remains unchanged.

Preflight bitrate estimates are the rounded reference libvorbis VBR nominal
rates, probed using vorbis_encode_init_vbr on a Linux reference libvorbis
installation for quality 0.0–1.0 in 0.1 increments. Different rate bands and
stereo coupling have different targets; the implementation uses separate
mono and stereo tables plus the dedicated 5.1 high-rate mode, and extrapolates
discrete multichannel rates. For 44.1/48 kHz stereo the estimates in kb/s are
64, 80, 96, 112, 128, 160, 192, 224, 256, 320 and 500. Outside 8–50 kHz the
reference encoder returns an unspecified nominal bitrate; display Unknown until
the prepared candidate supplies a measurement. These are not guaranteed
individual compressed sizes. Actual effective bitrate and size are measured
after decoding, in place. Group mode places Ogg Vorbis between FLAC and WAVE.

Encode from original PCM in blocks, then validate the native single logical
stream's pages and their checksums, sequence, identification channel/rate
and EOS granule (must equal original frame count). As with Vorbis Trim,
place the first overlap-only packet on a zero-granule page; this prevents
NVorbis's initial position from being anchored at a later mixed-window
boundary. Do not alter packet bytes, subsequent granules or the audible span.
Stream page rewriting through the same 2 MiB spool policy, with both the raw
and repaged streams disposed on cancellation/failure. Reopen the resulting
encoding via the normal NVorbis import decoder, with block progress; reject
any channel/rate/frame-count mismatch or nonfinite decoded PCM rather than
shift existing Sample/loop coordinates. The acquired PCM is the audition
source and exactly the representation accepted on OK. The weighted phases
are provisionally 75/25 for encoding (including page work) versus decoding
and qualification; this is an estimate, not measured duration calibration.
No codec work on the realtime worker.

Reference APIs: Xiph libvorbisenc VBR overview
(https://xiph.org/vorbis/doc/vorbisenc/overview.html) and NAudio.SoundFile 3.1.0
(https://www.nuget.org/packages/NAudio.SoundFile/3.1.0).

### W4d manual qualification

| Test | Procedure | Expected |
| --- | --- | --- |
| W4d-T1 | Open Convert on a 44.1/48 kHz stereo source; inspect the eleven Ogg Vorbis settings with/without Group, both sort directions. Select several quality values (0, 4/5, 10). | Group is initially checked and keeps AIFF/FLAC/Ogg Vorbis/WAVE ascending; the bitrate direction applies within each group. With Group unchecked, quality-specific estimated rates interleave with other formats. Completed rates become actual in place. |
| W4d-T2 | Latch notes on the original looping Sample before any selection; switch among low/high Vorbis qualities and PCM/FLAC. Use large audio, change targets rapidly and F8 while preparing. | Last ready audio remains sounding; qualified candidates replace it at the same playheads, pitch and direction. New notes use last ready audio or remain silent placeholders until qualification; weighting covers separate encoding/decoding stages, Cancel/F8 and supersession work as before. |
| W4d-T3 | Convert short and long mono/stereo Samples, preferably odd frame lengths and transients. Save, reopen and inspect with ffprobe; compare Sample and Loop coordinates. | Codec vorbis in .ogg, rate/channels and exact decoded frame count unchanged, no loop shift; decoded PCM can differ and is labelled lossy. Automated tests check native format, zero-origin/end granules, channel alignment and fresh decoding. |
| W4d-T4 | Convert a source at 96 kHz, if available. | Keep native rate, no resampling. Vorbis estimates initially Unknown, with the settings grouped together by default; an actual measured bitrate replaces Unknown without sorting the row. Unchecking Group sorts unknown bitrates last. |
| W4d-T5 | Convert pending, saved owned and linked Samples, including a packed/unpacked save/reopen. | Correct suffix, complete asset/geometry preserved, established irreversible transaction and original-source retention. Converting an existing Vorbis to the same quality may be lossy; do not call it a no-op unless bytes and PCM match. |
| W4d-T6 | Trim an interior region of a sufficiently long converted Vorbis sample. | The existing W3c compressed packet trim remains available where bit-exact qualification succeeds; otherwise the documented float32 fallback. |
| W4d-T7 | Try a large high-quality noisy source; change format or close during preparation. | Cancelled/obsolete results never commit; no stale audio or progress. Actual encoded threshold, spool disposal and encode/decode cancellation covered by automation. |

## W4e: MP3

Offer the ten native LAME VBR settings V0–V9 (V0 is highest quality,
V9 lowest), using the already shipped NAudio.SoundFile/libsndfile/LAME
encoder used for offline render. The libsndfile quality mapping is
`1 - V/10`. No new encoder dependency, artificial CBR mode, normalization,
resampling or channel transformation. Only mono/stereo at the nine
native MPEG sample rates (8, 11.025, 12, 16, 22.05, 24, 32, 44.1, 48 kHz)
is eligible; other sources omit the MP3 rows. Group places MP3 between
FLAC and Ogg Vorbis. Initial estimates for 44.1/48 kHz stereo are roughly
245, 225, 190, 175, 165, 130, 120, 100, 85 and 70 kb/s for V0–V9,
from LAME usage guidance and published VBR typical/representative values.
These are music-reference estimates, not a calibrated instrument corpus
or bitrate targets; mono and lower-rate modes display Unknown instead
of extrapolating. Each completed row displays the measured effective
bitrate in place.

Finite float PCM is encoded in blocks into the shared 2 MiB spool; native
close writes a standard, unmodified Xing/LAME gapless tag. Qualification
requires validated MPEG frame structure, native rate/channels, frame count
and representable gapless PCM window. The normal managed decode path
qualifies the whole raw stream and applies the corrected window (see W4e
correction in sample-region-design.md). The candidate's PCM is the same
as a freshly imported encoded asset; old modules also use the corrected
interpretation. Numeric timeline tests compare the independently raw
decoded window and cross-correlate original and lossy converted PCM at
zero lag, including competing nearby lags and the 529-frame offset.
Decoded PCM remains lossy; bit-exact compressed Trim is still qualified
against every exposed PCM bit. Preserve authored coordinates and keep
the existing irreversible replacement semantics; conversion uses
`-converted.mp3`.

The native conversion regression on 100003 frames of 44.1 kHz stereo
seeded filtered noise at V2 exposed the NLayer 3.0.0 reservoir-wrap bug,
not an encoder or gapless mapping defect. Upgrade to the published
3.0.1 patch release (same decoder and target frameworks). The native
Xing tag declares 88 frames, encoder delay 576 and padding 797; the
expected raw count is 101376, and exposed raw interval [1105, 101108)
has exactly 100003 frames. 3.0.0 returned 100224 raw frames and only
99119 exposed frames before EOF. NLayer 3.0.1 corrects the reservoir
state and the original conversion-to-Trim test passes without changing
the window or qualification. A fixed native packet fixture tests exact
wrap geometry, independently decoded raw length, read segmentation,
zero-lag channel identity before/around/after the wrap, and exact
freshly imported window. Long native conversions at other rates and
qualities and the converted MP3's copied Trim packets add coverage.
The W4e-T3 long/noisy source should include a V2 stereo 44.1 kHz
conversion and a subsequent nonaligned interior Trim (T6).

The progress split is provisionally 75/25 for encoding versus decoding
and qualification (not measured calibration). Both phases check
cancellation at block boundaries, including when parsing native framing.
A failed or obsolete candidate cannot publish any audio or bytes.

References:
- https://lame.sourceforge.io/usage.php (LAME usage and average bitrate guidance)
- https://wiki.hydrogenaudio.org/index.php?title=LAME (reference VBR targets)
- https://github.com/libsndfile/libsndfile/blob/1.2.2/src/mpeg_l3_encode.c
- https://www.lamemp3.co.uk/lame-quality-vbr/ (representative lower-quality VBR rates)

### W4e manual qualification

| Test | Procedure | Expected |
| --- | --- | --- |
| W4e-T1 | Open Convert on a 44.1/48 kHz stereo Sample; select V0, V4, V9. Toggle Group and bitrate direction. | Ten MP3 settings, V0 highest quality; estimated rates become actual in place; MP3 grouped between FLAC and Vorbis. |
| W4e-T2 | Latch original looping notes; switch among MP3 qualities and other containers; use a large sample and F8/rapid selection. | Existing notes keep their coordinates; ready candidate replaces PCM at current playhead and direction; progress, cancellation and supersession unchanged. |
| W4e-T3 | Convert and save an odd-length mono and stereo source at standard MPEG rates. Reopen and inspect with ffprobe. | Standard native .mp3, same rate/channels and decoded length, no loop shift. Automation checks native gapless tag, decoded window and zero-lag waveform. |
| W4e-T4 | Open Convert on a low-rate mono source, then a 96 kHz or greater-than-stereo source. | Low-rate mono MP3 settings initially Unknown then actual; unsupported PCM has no MP3 rows; no hidden resampling or mixing. |
| W4e-T5 | Convert pending audio and persisted owned/linked audio; save/reopen, Cancel or force a save failure. | Existing ownership, history barrier, save failure and collision rules hold. |
| W4e-T6 | Trim a sufficiently large converted MP3 and inspect copied frame bytes. Repeat an interior trim and a prefix/suffix trim on a tagged imported MP3. | MP3 output where bit-exact qualification succeeds, no re-encoding; regions and loops rebase by actual physical removal. |
| W4e-T7 | Select MP3 conversion for a sufficiently large/noisy source; switch or cancel during preparation. | Candidate uses shared spool/cancellation policy; no obsolete result; automation covers storage and cleanup. |

## W4f: MP3 CBR and bitrate-mode views

The Convert dialog adds a VBR/CBR selector beside Group, defaulting to
VBR. PCM and FLAC are common to both views, not newly classified as
CBR. The two MP3 families are disjoint concrete encoding settings
(quality versus target kb/s); Vorbis remains VBR-only. Group
and explicit ascending/descending sort retain their existing semantics.
CBR rows identify their nominal audio-frame target; completed candidates
display the measured whole-file bitrate, which includes the native
metadata frame, frame padding and encoder delay/padding overhead. Very
short files can have an effective rate much greater than the target.
The scalar measurement belongs to the entire option identity, survives
view changes, and does not reorder the row until an explicit sort.
A shared selection (including its in-flight preparation) keeps its
generation, progress, candidate and playing voices. A selection hidden
by the new view is cleared, obsolete work cancelled/disposed, and any
existing voices restored to the original PCM at their current coordinates,
without a new note. Switching back never reselects the hidden setting.

Use the same native libsndfile/LAME path for both modes, with the temporary
NAudio build pinned by the root submodule pending upstream
[NAudio PR #1527](https://github.com/naudio/NAudio/pull/1527) and a package
release. The added API explicitly sets `SoundFileBitrateMode.Constant`.
For libsndfile 1.2.2's integer mapping of compression to bitrate, select
an interior value of the requested integer bin:
`(max - target - 0.25) / (max - min)`, or zero at the maximum.
The min/max target ranges are 32/320 for MPEG-1, 8/160 for MPEG-2
and 8/64 for MPEG-2.5 (the native encoder's cap, not a general restriction
of all MPEG-2.5 streams). Only indexed targets for each version are
considered, with native mono/stereo and no resampling or remixing.

A CBR metadata frame cannot necessarily contain the full LAME tag at
low rates. LAME suppresses the tag if the unpadded frame length is
less than 4 header bytes + version/channel-dependent side information
+ 156 bytes (full 120-byte Xing/Info fields and 36-byte LAME extension).
The same frame geometry and bitrate tables used by the MP3 parser
determine eligibility, rather than runtime probes or a hardcoded
enumeration of samples. The native preflight covered 216 indexed
target/rate/channel combinations within this encoder's supported ranges:
148 produced the required native gapless tag, 68 suppressed it. The
first offered targets (kb/s) are:

| Sample rate (Hz) | Mono | Stereo | Maximum |
| --- | ---: | ---: | ---: |
| 8000 | 24 | 24 | 64 |
| 11025 | 32 | 32 | 64 |
| 12000 | 32 | 32 | 64 |
| 16000 | 40 | 40 | 160 |
| 22050 | 56 | 56 | 160 |
| 24000 | 64 | 64 | 160 |
| 32000 | 40 | 48 | 320 |
| 44100 | 56 | 64 | 320 |
| 48000 | 64 | 64 | 320 |

All 148 offered combinations are exercised at 10003, 73 and 1 source
frames. Qualification requires the existing W4e native gapless window,
unchanged rate/channels/length, finite PCM and contiguous native MPEG
audio frames: each ordinary audio frame must have the requested header
bitrate, independently of its padding bit or the first metadata frame's
bitrate. The first native tag is retained unchanged; no tag fabrication,
VBR/ABR substitution or alternative resampled result. Tagless CBR can
be a valid MP3, but is not offered here because its native timeline cannot
be qualified to Heresy's conversion contract. This also preserves the
normal import decoder and exact-copy compressed Trim policy, including
the existing float32 fallback where exactness cannot be established.
The same full-asset 2 MiB spool, cancellation, provisional 75/25 phase
weighting, transactional replacement, history barrier and original file
retention rules apply. No codec work is added to realtime paths.

### W4f manual qualification

| Test | Procedure | Expected |
| --- | --- | --- |
| W4f-T1 | Open Convert on 44.1/48 kHz stereo. Verify VBR default and Group checked. Select low/middle/high MP3 CBR settings, toggle Group and both sort directions, switch VBR/CBR repeatedly. | CBR targets begin at 64 and extend through 320 kb/s; no VBR MP3 or Vorbis in CBR view. Same supported PCM/FLAC rows in both. Actual whole-file rates replace nominal values in place; measurements remain distinct per target, persist across mode changes, and participate in explicit sorting. |
| W4f-T2 | On a looping sample, latch several pitches, including a backward-moving ping-pong voice. Select a lossy row, wait for readiness, then change mode. Repeat while preparing on a large source; rapidly change modes, use F8, and Escape. | Hidden row clears, OK disables, original audio returns at current playheads/direction without retrigger. Stale results cannot publish. Returning to the previous mode keeps no selection; Escape cancels, and F8 stops all notes. |
| W4f-T3 | Select a supported PCM or FLAC row, switch mode while busy and again when ready with voices playing. Clear selection and switch mode again. | Same shared selection, progress, ready candidate and uninterrupted audition; no duplicate preparation or restart. No-selection remains empty. |
| W4f-T4 | Convert short odd-length mono/stereo 16/24-bit sources at native MPEG rates, including 8/11.025/12 kHz at low/middle/max available targets. Inspect native headers (e.g. ffprobe packet sizes/timing) and reopen. Test 96 kHz and >2 channels too. | Target holds in every ordinary MPEG audio header; native rate/channels and exact decoded count unchanged, no loop/region shift. Unsupported geometry omits MP3. 8 kHz subjective fidelity is not a qualification gate. |
| W4f-T5 | Convert pending audio, saved owned audio and saved linked audio; record Sample/loop coordinates and old bytes/path. Save/reopen, check history; separately Cancel or induce save failure. | Same full-asset transaction and irreversible history barrier; pending edit doesn't save song, committed owned replacement uses .mp3, linked original retained, coordinates and reloaded PCM unchanged from candidate, failure leaves original state and manifest intact. |
| W4f-T6 | Convert a sufficiently long sample to CBR, choose a nonaligned interior region, Trim and reopen. | Retained MP3 audio frames copied byte-for-byte where exact Trim qualification succeeds; coordinates rebased, PCM exact. Otherwise existing float32 fallback, never lossy re-encoding. |
| W4f-T7 | Select high-target CBR for long/noisy audio large enough that encoded bytes exceed 2 MiB (e.g. >=60 seconds at 320 kb/s). Switch mode/cancel while preparing, then retry and finish. | No stale progress or audio, correct completion and cleanup under shared spool policy; separate encode/decode progress. |

## Arc completion

W4a–W4f completed the owner-approved conversion scope (#118). The
provisional Vorbis managed-CBR extension and Opus encoding are not planned
unless practical demand emerges. Ogg Opus import is a separate backlog
item ([#131](https://github.com/logiclrd/Heresy/issues/131)); no encoder
is required for import. Temporary NAudio build migration is tracked in
[#130](https://github.com/logiclrd/Heresy/issues/130).

### M3 — Test audition lifetime during qualification

The unselected original remains a ready reference. Conversion Test no longer
disables the piano when encoding: PC Hold/Latch and MIDI use the same preview
controller. Actual held notes continue with the most recent ready PCM and
new notes may start against that same PCM. If preparation has failed and
there is no ready audio, starts are silent logical placeholders. A released
placeholder is discarded (there is no rendered note or release tail);
latched placeholders obey ordinary PC neighbour suppression. When the
current candidate qualifies, existing held voices receive the compatible
PCM replacement, and surviving placeholders begin at the normal initial
playhead with captured onset gain and current pitch. No stale candidate may
publish. F8, preparation failure and closing retire placeholders and cut
actual notes, including tails; no stopped note is recreated on completion.

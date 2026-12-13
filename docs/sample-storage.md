# Sample storage and playback architecture

Heresy treats decoded sample PCM as live song state. File/archive formats are
persistence and import concerns; realtime rendering must not perform filesystem,
ZIP, or audio-codec work.

## Live sample state

Every playable sample in a loaded authoring document owns an immutable decoded
PCM representation in memory. Playback snapshots carry that PCM state with the
sample, and render-time source resolution uses it directly.

A sample may also have one of two encoded-source states:

1. **Persisted encoded identity** — a path/location belonging to the current
   saved song plus the recorded content signature. This identity exists so a later save can reuse the
   already-persisted encoded representation after verifying that its signature
   still matches.
2. **Pending encoded payload** — immutable encoded bytes plus their identity
   metadata. This is used for a sample imported from outside the current song
   (for example a flat audio file or a sample copied from another Heresy
   module). The original external location is not a dependency of the imported
   sample.

These persistence states are mutually exclusive. Decoded PCM is present in
both.

### Explicit linked asset provenance

An explicit Add As Link retains a real local audio file as a dependency
rather than acquiring a song-owned copy. The asset carries an optional
`"linked": true` field beside its path and SHA-256 in an unpacked manifest;
missing/false keeps existing layout-based rules. A link is not a filesystem
symlink or hard link. Its decoded PCM and exact immutable encoded bytes are
retained exactly as for other samples. The link marker denies retirement
authority even inside the current PCM root or a legacy sample directory.

Absolute Save and Save As preserve the linked source; relative Save As
preserves a representable linked source and requires the existing copy
consent if outside the destination subtree. A committed copy or package
entry drops link provenance; package manifests never declare links.
Ordinary save checks current source bytes and never writes the source.
Explicit Move from a link materializes a copy, retaining the original.
Undo of such a Move reinstates the verified link without writing its source
or retiring the copied destination. Ordinary history restores the link
and immutable buffers without I/O; later persistence verifies the source.
Same-song duplication of a linked Sample shares the external source and
immutable PCM/encoding; each object has independent authoring metadata.
Cross-song import always copies the hydrated encoding. Check & Accept
Updated File redecodes the real linked file without changing provenance.
Relink on a linked Sample selects a new real file and retains the link
when the current manifest mode can represent it; an incompatible relative
destination requires Save As absolute first. Relink on an owned Sample
continues to import a copy. An explicit linked-source change is an ordinary
history edit even for identical bytes, tracked separately from Move.
Recovery of a linked reference retains a representable replacement link
after matching the hash and decoding, marking the manifest for repair.
An unrepresentable replacement follows the established pending-copy contract.
Automatic owned-directory rename inference is not used for links.
Audio import offers Copy (default) or Link only when the current workspace
is a saved absolute-path JSON song. In other storage modes the existing
single-step Copy workflow is unchanged. The portable picker asks once
after local audio selection, before any objects are published; Cancel
leaves the workspace unchanged. Mixed selections apply the choice only
to audio; importing from another song always copies. Each direct audio
import decodes before acquiring an object ID and commits atomically via
the existing object-import transaction. Multi-file import retains the
existing per-file success/failure policy and common song history boundary.
Both modes retain existing implicit channel-position defaults. Native
picker integration will replace the extra prompt where supported.
History replay is constrained by the current workspace storage form: a
historical link which cannot be represented (packed storage, or an
out-of-tree path in relative JSON) becomes pending owned bytes from the
checkpoint, even if the original has vanished or changed. No file or codec
access occurs. Representable historical links may be restored; compatible
current materializations take precedence. This is not an authored edit or
a new Move boundary. For an incompatible link at an explicit Move history
boundary, ordinary copy placement is used without retiring either original.
Manifest/package replacement checks explicit linked sources for path and
physical aliases before writing and again before publication. Native file
identity checks are available on Windows/Linux; other platforms use
resolved path checks. No global reference discovery or race-free directory
reservation is implied.
The portable Add As Link UI is available; platform-native controls are
subsequent slices.

 Since the tiered Undo/Redo work, an authoring Sample also retains the
immutable original encoding paired with its decoded PCM after load and save.
History shares these buffers without rereading mutable files or decoding again.
The retained encoding is not itself a pending save request. Playback snapshots
need only the audio state; see [tiered Undo/Redo](tiered-undo-redo-design.md).

## Native PCM rate and musical tuning

Decoded `SamplePcmData.SampleRate` is the **functional native sample
frame rate**. `SampleSound` calculates source-frame advance from native
sample rate divided by the output sample rate, multiplied by the note's
pitch and playback-speed multipliers and its live pitch trajectory.
Changing the native sample rate (or deliberately tuning a sample through
its source audio) therefore changes the sound at an otherwise identical
note invocation. A musically authored sample at unity pitch/speed
is conventionally tuned to C-4 (261.6255653005986 Hz), the same
universal reference used by FM, Instrument and recursive sounds.

`SampleDefinition.ReferenceFrequencyHz` was a disconnected, unused
property and **has been removed**; it never influenced the `SampleSound`
resampler. Its former “Reference frequency (Hz)” editor field was equally
ineffective and has been removed, while the editor's loop controls
remain functional. New version-one `.hm.json` and `.hm` manifests
omit the old `referenceFrequencyHz` key. Loading preexisting version-one
documents with that key remains supported: its value is ignored, and
saving the document drops it. There is no schema-version change or
source-specific musical reference-frequency API.

## Instrument-selected samples and Note Off

A bare `SampleSound` retains the established direct-sample rule:
Definite Note Off terminates its PCM at the next eligible output frame.
An Instrument-selected Sample instead has an invocation-local independent
release Fade duration (issue #93), even when no Volume envelope is selected.
The selected tone's explicit duration overrides the Instrument-wide default;
zero is explicit and a missing tone duration inherits. No Sample metadata
or new persisted property is needed.

`SoundState.NoteOffDisposition` distinguishes a definite termination
from an indefinite release request. `PlaybackVoice` preserves Sample
excitation through the effective Volume release and, for a nonzero
terminal value, the independent secondary Fade; without Volume, Fade
begins immediately at Off. A permanently zero endpoint adds no secondary
tail. Natural PCM exhaustion remains authoritative. A looping Sample
can sustain through the release and Fade, with no synthesized extension
for finite PCM. Separate direct and Instrument invocations remain
independent; recursive Instrument selection preserves the captured
binding, not a global Sample flag.

Repeated Off retains one origin. Envelope pause/resume and native seek
preserve the appropriate release age; retrigger restarts note-local
clocks. Zero Fade adds no tail to an immediate Off or completed Volume
release. Physical/virtual/displaced voice retirement uses the composed
exclusive boundary; Cut and explicit Fade retain their separate
semantics. NNA Fade continues sustain rather than initiating Release.

A private Pattern/Sequence tone is an ordinary PCM producer, not an
event-composition scope. Parent Off/Fade does not send child Off/Fade or
stop future authored notes. The enclosing Instrument applies its release
gain to that PCM; the child retains its own authored lifecycle and
natural completion. Parent Cut or consumer retirement disposes the
private invocation. Parent S77/S78 controls the outer envelope only.
Flattened event composition has separate scoped descendant routing.
See [independent Instrument Fade](independent-instrument-fade.md)
and [recursive sounds](recursive-sounds.md).

## Loading

Loading a song resolves each sample's encoded data while the document is being
loaded. Archive entries are opened and compressed audio formats are decoded at
this point. Once loading completes, playback no longer needs the archive,
external file, or codec.

For a loaded authoring sample, the persisted encoded identity/signature,
immutable retained encoding and decoded PCM remain in the live document.

A Heresy module must not create a live cross-module sample dependency. Loading
or importing a sample from another module copies the sample into the current
song; it does not preserve a link back to the other module.


### Interactive recovery when opening a song

File → Open invokes a staged, recovery-aware loader *after* the normal
picker-first unsaved-change guard. Every persisted sample is decoded before
the new document replaces the existing workspace. If an encoded file or
archive entry is missing, unreadable, or fails its manifest hash, the UI
identifies the sample and original location and offers:

- **Choose File:** explicitly locate the encoded audio (including renamed
  files); a stored SHA-256 must match exactly, and decoding must succeed.
  A manifest without a hash may be recovered only by an explicit file choice.
- **Search Folder:** breadth-first bounded search of the selected directory
  and its children, excluding symlinks. Automatic substitutions require both
  the original filename and the manifest SHA-256. Chosen search roots may
  resolve further samples in the same open operation.
- **Cancel:** abandon this open. A failed candidate reopens the recovery
  options with its validation error, without accepting partial recovery.

Explicit user-selected recovery substitutions become **pending encoded payloads** belonging to the staged
song, rather than persisted references to the recovery file. They retain
decoded PCM and encoded bytes until successfully saved, even if the selected
file disappears. The successfully opened song is marked *modified* so that
saving writes these bytes into its own .hm archive or .hm.json PCM subtree,
then clears the pending marker and establishes new persisted identities. Neither the
song's version 1 manifest format nor its existing path-mode rules change.

The original active song, save path and dirty state remain untouched if any
asset cannot be recovered or the user cancels. In a package, a missing
referenced ZIP entry may enter the opt-in recovery path, but an invalid entry
path, malformed manifest, or unreadable root archive is **not** silently
reinterpreted. Normal noninteractive loading keeps its strict missing-entry
error. No recovery operation happens in the realtime PCM worker.

Verified automatic rename repair instead adopts an existing persisted
reference and marks the manifest as needing repair, without importing another
copy. See the layout rules below.

## MP3 decoding and Layer III continuity — 12 October 2026

MP3 decoding at import/load now uses the **managed NLayer 3.0.0
`MpegFile`** decoder rather than Hawkynt's `Mp3Codec.Decompress`.
One `MpegFile` instance is held open and read sequentially into
interleaved float PCM until end-of-file. Its MPEG decoder preserves
the previous frame's **bit reservoir, synthesis filters and overlap
history** between reads. MPEG Layer III frames are not independent
buffers: reinitializing synthesis or discarding main-data
continuation at each boundary can produce repeating audible
clicks/chirps. The previous decoder's intermediate 16-bit PCM
path is removed for MP3 only; FLAC, OGG Vorbis, WAVE and AIFF
continue on their existing codecs.

The `SampleAudioCodec.Decode` entry point still recognizes ID3
and MPEG sync headers (as well as the `.mp3` filename suffix).
The decoded `SamplePcmData` remains the same immutable, live
sample representation. Newly imported audio keeps its **exact
original encoded bytes** in `PendingSampleAsset`; saving a song
copies those encoded bytes into the song's PCM subtree/archive
without transcoding, and reloading decodes them once more before
playback. No MP3 stream object or codec runs during PCM rendering.
The Core dependency on Hawkynt remains for FLAC and AIFF, while
NLayer requires no additional native shared library on ARM64.

Regression evidence is in
`Heresy.Tests.Core/SampleAudioCodecLayer3Tests.cs` and the committed
`Fixtures/layer3-continuous-mono.mp3`. This is **real MPEG-1
Layer III**, not the previous synthetic Layer II single frame:
an offline-generated 0.46-second, 44.1-kHz mono continuous waveform
(437, 1139, 2291 Hz components, tapered at both ends) was encoded
with FFmpeg/libmp3lame at 48 kbit/s CBR, with Xing/ID3 tags
disabled (`-codec:a libmp3lame -b:a 48k -write_xing 0
-id3v2_version 0`). Its **19 consecutive complete frames** are
verified against MPEG-1 Layer III headers, 48-kbit/s bitrate and
44.1-kHz sample rate, with no trailing partial frame. Fixture
SHA-256: `86beda29d06aa64683d894669b6265d9908abf56e78a210c779a1306e34961af`.

Tests also verify finite non-silent PCM, bounded differences between
adjacent samples globally and at every 1,152-sample frame edge,
equality of NLayer reads at dramatically different buffer sizes,
and exact original-byte preservation through `.hm` save/reload.
The historical synthetic Layer II test now supplies four
consecutive frames to the stream parser. Existing tests continue
to cover WAV/FLAC/Vorbis/AIFF and all normal sample import/persistence
formats. These tests prove the fixture remains continuous on the
managed decode path; they do **not** establish audible confirmation
for the original reported MP3, which was not supplied for this run.

## Importing

Importing an audio file or a sample from another song:

- reads/copies the encoded source while the import operation is running;
- decodes it immediately to plain in-memory PCM;
- retains the encoded bytes as the sample's pending encoded payload until the
  current song has saved its own copy;
- does not require the import source to remain present afterward.

This rule applies especially to compressed formats, where re-encoding the PCM
would not necessarily reproduce the imported representation.

## Saving

Before reusing a persisted encoded representation, saving verifies that the
current song-owned file/archive entry still matches the recorded signature.
Playback never depends on this check; it is solely a persistence-integrity
operation.

For a pending imported payload, save writes the encoded bytes into the current
song's storage. After the save commits successfully, the live sample adopts
the new persisted encoded identity/signature and clears the pending marker, retaining the immutable encoded buffer for history. Its state is then equivalent to a sample freshly loaded
from that saved song.

Decoded PCM remains resident throughout saving.

## Realtime boundary

The realtime path may allocate lightweight playback state around already-loaded
PCM, but it must not:

- open sample files;
- open or decompress `.hm` ZIP archives;
- decode WAVE, FLAC, MP3, OGG, AIFF, or any other file format;
- hash persistence files.

Support for additional encoded formats therefore belongs to the load/import
codec layer, not to a "realtime decoder" layer.

## Per-song PCM storage and exact-byte persistence (#110)

The complete manifest filename plus `.pcm` is the logical owned root in both
unpacked and packed songs. For example, `demo.hm.json` and
`demo.hm.json.pcm/tone.wav` live beside each other on disk or inside the
`demo.hm` ZIP. `ManifestSampleLayout` defines the shared naming rules.
There is no schema bump. The directory is created only when needed.
Legacy sibling `pcm/` assets remain readable; Save migrates known legacy
assets by copying, not deleting. Save As copies known old owned/legacy assets
into the destination layout and preserves their hierarchy. External references
are preserved where the requested path mode permits; without known source
context, do not infer ownership from a filename. Packed saving discovers the
actual internal manifest per source archive per save and rebases recognized
owned/legacy hierarchy. Other safe archive/external hierarchy rules remain.
Renaming an outer archive alone does not invalidate its internal references.

### Exact-first loading and repair

For missing relative references beneath an old manifest-named PCM root or
legacy `pcm/`, derive one candidate beneath the actual manifest's owned
root, preserving its descendant suffix. Require observable original absence
and an ordinary candidate beneath the anchored manifest directory on disk;
check exact entry presence in ZIP. Adopt only after recorded SHA-256 matches
and decoding succeeds. Existing exact references take precedence even if
changed; no arbitrary basename search, absolute-path substitution or
automatic adoption without a hash. Mismatch/unhashed candidates enter
ordinary error/recovery handling.

Automatic adoption is a persisted identity repair, not a pending import.
It performs no writes and sets `RequiresManifestRepair`; successful Save
or Save As clears the repair obligation, ordinary history does not. If a
renamed unpacked manifest's original reference still resolves, preserve it.

### Ordinary Save and Save As

`UnpackedSamplePlacementPlan` plans in ObjectId order without mutation.
Verify persisted hashes against both reference and retained encoding;
reserve preserved and explicit names before allocating pending/copy
destinations. Exact source spelling plus verified hash may share a copy;
equal content alone does not imply shared ownership. Collision allocation
preserves an available name or advances canonical `-N` suffixes (N >= 2,
no leading zeros), skipping occupied file/directory entries. Never overwrite
an ordinary Sample destination.

Relative JSON paths must remain beneath the manifest directory. Absolute
JSON uses full host paths. Every newly written unpacked manifest includes
root `"assetPathMode": "relative"` or `"assetPathMode": "absolute"`.
Open honors the explicit absolute preference, even if all stored Sample
paths are relative. An actual absolute Sample path overrides a conflicting
relative preference. Missing or unrecognized metadata retains legacy
inference: absolute if any stored Sample path is absolute, relative otherwise.
Save normalizes both metadata and stored paths to the effective mode.
This persistence metadata is not authored content, history, or package
data and does not change the format version.
Ordinary Save uses the workspace preference. Save As offers native filters
for packed modules, relative JSON and absolute JSON, in that stable order.
The current format and path mode are suggested with the complete matching
filename suffix. The JSON filters both use `*.hm.json`, with MIME types
`application/heresy+json;assetPathMode=relative` and
`application/heresy+json;assetPathMode=absolute` respectively. KDE compares
glob and MIME lists rather than labels when selecting a default. Avalonia
12.1.5's XDG portal backend omits MIME types when globs are also supplied;
[upstream PR #23205](https://github.com/AvaloniaUI/Avalonia/pull/23205)
addresses this limitation. Until a suitable upstream version is adopted
and qualified, KDE may select the wrong initial JSON filter; the user can
choose the intended filter explicitly. No artificial glob difference is
used. Verify default selection and returned filter identity after upgrading.
On Windows, use the existing native Common Item Dialog adapter with
multiple types and explicit initial index. For song saves, omit
SetDefaultExtension altogether (including inside OnTypeChange) and replace
the complete known Heresy suffix in the guarded type-change callback.
Run the song picker on a dedicated STA so the Avalonia dispatcher remains
available. Single-filter Sample Move retains its existing behaviour.
The final native index identifies the filter. The shell may still perform
its own rewriting based on filters; verify actual behaviour on Windows.
Elsewhere use the provider's returned filter name (not glob) to distinguish
JSON modes. Only if a JSON destination has no recognizable
returned filter is an explicit path-mode prompt needed. Reject a known
filter/extension mismatch; never silently rewrite the returned path after
the overwrite prompt. Cancellation does not save. Native filter identity
and compound-extension switching require physical platform qualification.
Any actual absolute Sample path overrides a contradictory hand-edited
relative preference; malformed relative path traversal remains invalid.
For relative Save As, a read-only inventory identifies preserved references
that cannot be represented. Ask Yes/No (default No) before saving. Yes
authorizes copy-only placement of those Sample IDs into the destination
owned PCM root using the existing collision and shared-copy rules; No
does not attempt a save. Recheck the workspace after confirmation.
Originals are retained; no authored Move marker or retirement authority
is created. Without this explicit authorization Core still refuses
unrepresentable relative references.
The logical basename strips the complete `.hm.json` or `.hm` suffix.

`UnpackedSongSave` serializes the detached plan before writing. Ordinary
new assets use exclusive same-directory staging, flush, hash verification
and no-replace publication. Reverify the final asset graph before publishing
the staged manifest; replacement checks its previous hash. Only after
commit publish persisted references, clear pending markers, prune tombstones
and clear repair. Ordinary Save, Save As and Sample deletion do not retire
old files. Packed saving retains its package commit mechanism.

## Explicit Sample Move

Available beside Relink only for an established saved/loaded unpacked
workspace. Start in the current owned PCM root if present, otherwise the
manifest parent. Cancellation creates no directory or history step.
Preserve the encoding extension; require a normalized local destination
representable in current mode. Use exact retained bytes, not fresh PCM
encoding or unverified original contents. Missing/changed originals can
be relocated to distinct destinations; unrelated assets retain strict
verification.

Verified current-file selection (including a verified physical alias) is
a no-op: no implicit Save, marker or history step. A changed current file
is not silently repaired by selecting its own name. Distinct exact bytes
may be reused without rewriting, subject to identity and placement checks.
Distinct different existing files require explicit interactive overwrite
authorization and reference protection. Historical replay never authorizes
destructive replacement of unrelated bytes.

Windows uses an HWND-owned native Common Item Save dialog: validate and
retain the prepared destination across native confirmation, bypass the
prompt for verified same-file no-op, reject invalid/protected selections
without closing. Linux requests native confirmation and accepts the returned
local path as authority for the initial observation, accepting the short
ambiguity before inspection. No redundant Heresy confirmation. Other
providers retain strict non-destructive selection/reuse. Stale workspace,
Sample, encoding or destination identity refuses commitment. Editor-level
failures use an owned MessageBox (native Windows, compact content-sized
Avalonia fallback elsewhere).

### Physical acquisition and protection

Lexical classification alone grants no destructive authority.
`StoragePathInspector` checks normalized absolute components, rejecting
observed links/reparse points, unsafe ancestors and Win32 device/ADS/DOS
aliases. `StorageDirectoryAnchor` explicitly resolves aliases of the
selected manifest directory with bounded traversal and reinspection;
it does not canonicalize arbitrary descendants or pin the namespace.

`NativeStorageFile` distinguishes physical identity, link count and
content hash. Linux x64/ARM64 uses fixed-layout statx (device/inode);
Windows uses no-follow attribute handles, volume and full file ID.
Special files and unsupported identities fail closed for destructive
operations. macOS/FreeBSD native identity/deletion backends remain absent.

An eligible original may be published with a no-replace hard link only if
its bytes match the retained encoding. Verify both names and identity.
Clean failure with no created entry and still-missing destination permits
independent writing; collision or ambiguous created link is an error.
Existing exact reuse does not write the destination.

Independent Move writes on Windows/Linux acquire the final name exclusively
(new) or open the expected existing identity without truncating.
`AcquiredSampleDestination` writes, flushes and verifies through the held
handle, retaining it through commitment. Incomplete new files may be
visible; no temporary Sample name needed. Other platforms use staged
no-replace independent copies.

Replacement checks every live Sample (including the moving one), saved
current manifest (including deleted live Samples), sibling manifests of
song/destination, explicitly known manifests, physical aliases and link
count. Uncertain nonmissing references and multiple hard links prevent
truncation. Recheck after acquisition before writing. No global discovery
of arbitrary manifests.

Arm incomplete cleanup before truncation. Untouched existing files are
left alone; incomplete newly created or destructively modified files may
be removed only if safely attributable. Retain verified output on manifest
failure; no backup/restoration of expressly overwritten unrelated bytes.
Report retained/uncertain artifacts. Linux retains externally renamed
entries rather than chasing a new pathname.

### Manifest commitment and original retirement

Move performs an ordinary full-song Save, including unrelated dirty edits
and pending assets. The manifest remains staged. Only after commitment
and live publication may the original retire. Successful Move establishes
a fresh saved baseline; verified no-op does not.

`SampleRetirementEligibility` considers only persisted ordinary files
in the exact current owned root with verifiable identity and one link
(or two after our own verified link). Other live/saved/known references
and uncertainty block retirement. Legacy, external, shared, missing and
unknown sources are copy-only. A changed but otherwise eligible owned
original is not hard-linked; retained bytes are written independently
and the original may still retire after commitment.

Acquire an unarmed deletion reservation before publication. Windows uses
DELETE plus read attributes, all share flags, no DELETE_ON_CLOSE:
incompatible sharing blocks acquisition; compatible writers may modify
contents. Explicit deletion uses FileDispositionInfoEx DELETE with POSIX
semantics, legacy disposition fallback only if unsupported (may defer).
Linux holds an O_PATH descriptor, verifies statx identity, then checks
name and unlinks: identity reservation, not deletion permission. Dispose
without explicit Delete never retires an original.

Reassess sharing, identity and prospective references before commitment;
new sharing aborts hard-link publication, independent copy may commit
while retaining original. After commitment recheck manifest hash, target
bytes/identity and source eligibility. Postcommit refusal/deferred removal
produces warning, not rollback of save/history. Never retry by blindly
unlinking a path. Historical replay can fall back to independent copy
with warning on reservation failure; direct eligible Move refuses.

These safeguards are best effort under concurrent external modification:
Linux check/unlink and manifest hash-check/replacement are not atomic
identity-conditioned operations or compare-and-swap. No hostile-concurrency
or power-loss multi-file transaction guarantee, global orphan collection
or automatic removal of uncertain staged/link artifacts.

### History and qualification

Move creates a placement marker independent of audio identity. Local
and whole-song Undo/Redo crossing it save the whole resulting document,
restore exact historical encoding and logical placement, and choose
safe publication afresh. Ordinary history remains in memory.
See [tiered Undo/Redo](tiered-undo-redo-design.md).

[#110](https://github.com/logiclrd/Heresy/issues/110) and
[PR #111](https://github.com/logiclrd/Heresy/pull/111) retain the slice
history and owner refinements. The original proposed move/truncate
algorithm was superseded by commitment before retirement.
278 additional automated cases cover layout, loading, persistence, native
identity, relocation, history and UI. Implementation
[CI #49035136090](https://github.com/logiclrd/Heresy/actions/runs/49035136090)
passed at `2f2bc0ec`; Linux ARM64 publish is not native runtime
qualification. Owner passed all applicable M1–M20 cases on Windows and
Linux, including message box, in-picker retry and immediate dirty title
refresh, plus preceding layout/recovery/naming qualification.
[Final desktop record](https://github.com/logiclrd/Heresy/pull/111#issuecomment-7661626939).

Focused native tests on Windows (Release; Linux-specific cases skip):

```cmd
dotnet test Heresy.Tests.Core/Heresy.Tests.Core.csproj -c Release --filter "FullyQualifiedName~NativeStorageFileTests|FullyQualifiedName~SampleRetirementEligibilityTests|FullyQualifiedName~StoragePathInspectionTests|FullyQualifiedName~SampleRelocationTransactionTests|FullyQualifiedName~AcquiredSampleDestinationTests"
dotnet test Heresy.Tests.UserInterface/Heresy.Tests.UserInterface.csproj -c Release --filter "FullyQualifiedName~NativeSaveDialogTests|FullyQualifiedName~SampleAuditionLoopUpdateTests|FullyQualifiedName~MessageBoxTests"
```

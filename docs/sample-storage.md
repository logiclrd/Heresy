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
both. Since the tiered Undo/Redo work, an authoring Sample also retains the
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

All substitutions become **pending encoded payloads** belonging to the staged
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
song's storage. After the save commits successfully, the live sample replaces
the pending bytes with the new persisted encoded identity/signature and clears
the pending marker, retaining the immutable encoded buffer for history. Its state is then equivalent to a sample freshly loaded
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

## Per-song PCM storage — planned layout (#110)

The layout primitive derives the prospective owned root by appending `.pcm`
to the complete normalized `.hm.json` path. It distinguishes strict lexical
children of this root from the legacy sibling `pcm` directory, external
paths, and synthetic/ambiguous archive paths. No directory creation, save
routing, migration, or deletion is performed by this primitive. Case and
component checks do not prove physical ownership: symlinks, reparse points,
file identity, shared references and native deletion semantics must be
handled separately before any destructive action. Linux/macOS path-based
unlink retains a TOCTOU window even after an identity check; do not claim
atomic identity-conditioned unlink there. The Windows PAL will hold a
DELETE-access reservation across the transaction. FreeBSD's `funlinkat`
is an example of identity-conditioned unlink, not an API assumed available
on the supported platforms. See [#110](https://github.com/logiclrd/Heresy/issues/110)
for the proposed transaction and history contract. Existing unpacked save
behavior remains unchanged until the staged persistence implementation.

The S1b planning inspector checks each component of a normalized absolute
filesystem path, including its ancestors, for observable links/reparse points,
non-directory ancestors, missing entries and inspection failures. It refuses
Win32 device/alias paths, including alternate data streams and reserved DOS
names. A missing component is not permission to create or overwrite anything;
exclusive publication and native file identity checks are separate. A regular
filesystem entry reported by the inspector is not yet proven to be a regular
file (Unix special files require native checks). Ancestor aliases, including
system-provided aliases, are refused by this primitive; callers will need an
explicit safe canonical-directory policy before using it for persistence.
Neither this inspection nor a later identity comparison closes a POSIX race
against concurrent path substitution. No Save or Move caller is changed yet.

S2a introduces explicit existing-directory anchoring and exclusive staging.
A caller may resolve aliases in the explicitly selected base directory (for
example a system-provided temporary directory alias); the complete resolved
path is reinspected, with a bounded hop count. Do not apply this operation to
untrusted asset descendants to bypass link checks. The result is a canonical
path spelling, not a held directory identity. Missing parent creation and
ownership decisions belong to the later placement planner.

A staging file is created with `FileMode.CreateNew` in the same directory as
its proposed destination. A synchronous writer supplies bytes; the stream is
flushed and its SHA-256 calculated, optionally compared to an authoritative
expected hash. Publication rechecks the destination and staging hash, then
uses no-overwrite `File.Move`. The manifest replacement operation is separate.
An existing destination or missing parent is not silently replaced or created.
Failed writes retain their staging path in the diagnostic; failed publication
leaves the stage available for diagnosis/retry under ordinary filesystem
conditions. Until native identity/reservation support is available, failed
stages are deliberately retained rather than unlinked by an unverified path.
This is not a defense against hostile concurrent directory substitution or a
power-loss durability guarantee. Existing Save/Move code does not yet call
these primitives.

S2b adds a detached unpacked placement plan. It visits Samples by ObjectId,
verifies all persisted bytes without publishing missing hashes, preserves
existing target-owned and ordinary external references, and assigns pending
payloads to the new PCM root. A caller-supplied current unpacked manifest
identifies legacy or previous owned paths to copy; without source context,
existing filesystem references are preserved, not guessed to be owned.
Archive extraction maps the conventional pcm/ prefix into the new root and
keeps other safe hierarchy. Shared persisted source spelling plus verified
hash shares a destination; equal content alone is not shared ownership.
New filenames use deterministic suffixes for existing file/directory or
planned leaf collisions; unsafe ancestors and invalid paths are refused.
Relative/absolute manifest path-mode validation uses the existing JSON rules.
No files/directories are created, no asset identity/pending marker is changed,
and no source retirement is planned. The target layout is supplied in the
canonical directory spelling by the caller; actual exclusive publication and
revalidation are the executor's responsibility. Ordinary save still uses the
old route until S2c wires the coordinator and manifest commit boundary.

S2c1 activates the unpacked save coordinator. Workspace supplies its current
manifest path for known owned/legacy copy decisions; low-level callers may
omit context and preserve external references. Logical manifest spelling is
retained while new writes use the explicitly anchored physical directory.
All plan and JSON serialization work occurs before writes, including planned
hashes and a detached retained-tombstone filter. New assets are staged and
published without overwrite, then reverified before same-directory manifest
publication. An existing manifest is replaced only after rechecking its prior
hash (not an atomic compare-and-swap). Live Sample references, pending markers
and tombstone pruning occur only after manifest commitment. Failed saves can
leave harmless new/staged files; no old assets are removed. Native identity,
cleanup and hostile-concurrency limitations remain as above. Packed saving
is unchanged in this slice; unpacking now uses the new owned PCM root.

Five end-to-end cases exercise exact-byte pending save/reload and same-song
resave, legacy migration/Save As with original manifest preservation,
preflight failure before directory creation, injected precommit failure
with pending state and saved manifest unchanged, and external manifest
replacement between staging and publication. The internal precommit test
seam is synchronous, authoring-only; it is not exposed by public Save.

S2c2 supplies source manifest context to packed saving as well. Known owned
and legacy relative subpaths map to `pcm/` within the archive, independent
of the destination package directory. Unrelated filesystem subdirectories
and existing archive entry names retain their previous mapping. Exact source
path spellings, rather than a platform-wide case-insensitive comparer, are
used for sharing: distinct case-sensitive entries must not be coalesced.
Archive name collisions remain case-insensitively reserved. This is a mapping
change, not a redesign of the packed-save transaction. Unpacked desktop
qualification S2c-A through F was reported passing by the owner on S2c1;
CI #48915802159 passed. Additional tests cover packed roundtrips, shared and
colliding entries, unpacked tombstone commitment and workspace failure/history.

Additional cases exercise two case-distinct source ZIP entries and saving
through an explicitly selected directory alias with missing descendants,
retaining logical manifest/asset paths across repeated saves.

## Unified logical PCM layout (revised S2c2a)

Supersedes the earlier conventional `pcm/` packed-output mapping. The
manifest's complete filename plus `.pcm` is the owned root in both media.
`ManifestSampleLayout` supplies the common naming and portable entry rules;
`ArchiveSampleLayouts` discovers the actual internal root-level manifest
once per source archive per save. A renamed outer archive is loaded using
its stored references and rebases its manifest and owned root on next save.
Legacy `pcm/` references continue to load and migrate on save; no schema bump.
For archives with no manifest (asset-only fixtures), only the legacy root
is recognized. Other existing external hierarchy policy is unchanged.
Three new cases cover direct extraction parity, renamed archive resave and
legacy package migration. Updated old output expectations without changing
legacy input fixtures. Hash-verified missing-path fallback and repair state
are the next slice, not part of this implementation.

## Rename-aware missing-path resolution (revised S2c2b)

Exact stored paths have precedence. For a missing relative reference with
an old `<name>.hm.json.pcm/` or `pcm/` root, derive one candidate under the
actual manifest name, preserving the entire suffix. Filesystem discovery
requires observable absence and an ordinary existing candidate entry under
the explicitly anchored manifest directory; archive discovery checks entry
presence using the actual internal manifest name. No arbitrary basename
search, absolute external-path substitution or fallback for an existing
changed original. Candidate association is by ObjectId, not just absolute
path, and ordinary and recovery loads share the same hydration logic.
A candidate is auto-adopted only if the expected hash exists, matches, and
decoding succeeds. Mismatch/unhashed candidate errors retain original and
candidate locations for interactive recovery; unhashed files require user
confirmation. Automatic recovery uses the actual persisted identity, not
pending imported bytes, and sets RequiresManifestRepair without audio or
content revisions. No load-time writes. Both save routes clear the flag only
after commitment; workspace saved baseline includes the independent repair
obligation and retains it through ordinary history traversal until successful
Save/Save As. Existing history materialization still uses retained pending
payloads; preserving exact placement across history remains S4 work.
If only the unpacked manifest was renamed and the original reference still
resolves, preserve the link (no speculative ownership or deletion). Actual
filesystem identity and hostile substitution protection remain PAL work.

## S2c2c naming refinements

Owner reported all combined G1–G3 and R1–R5 desktop cases passing, with two
naming observations. Save As now derives the logical song basename using the
complete `.hm.json` or `.hm` suffix and supplies a `.hm` suggestion for the
default picker type; render suggestions reuse the basename helper. Asset
collision candidates are shared by packed and unpacked placement. Preserve
the preferred name if available; on collision advance an existing canonical
`-N` (N >= 2, no leading zero) suffix instead of appending another suffix.
Probe forward from N+1, not backwards; leave semantic-looking `-1`, `-01`
and nonnumeric endings intact. No existing entry is overwritten. The
reported duplicate recovery is covered end-to-end. CI #48927943832 had two
archive-rename fixture failures: the fixture bundled a normal imports/
external path instead of an owned root. Construct an imported Sample and
assert the intended original archive entry before testing rename recovery.

## S3a1 — native identity and no-replace hard links

Owner reported S2c-N1–N3 passed; #48929825650 passed exact-head CI.
The authoring-only PAL separates stable-in-context physical file identity
from observed link count and content hash. Linux uses fixed Linux UAPI
`statx` (type/inode/link count and device major/minor), not libc `stat`
layouts; Windows opens with read-attributes, all share flags and
OPEN_REPARSE_POINT, checks disk/ordinary-file attributes, then uses
FileIdInfo (volume + 128-bit ID) and FileStandardInfo (link count).
Unsupported platforms/APIs or unusable identities fail closed. The first
slice implements Linux and Windows only; macOS/FreeBSD native backends
remain later work, and no guessed stat ABI is used.

Hard-link creation requires a pre-observed source identity, a currently
matching ordinary file and absent destination in existing ordinary parent.
Use link()/CreateHardLinkW (no replace); classify native failure including
cross-device, collision, access, sharing and unsupported where known.
After success, verify both names match original physical identity. If
verification fails, report CreatedEntry=true rather than silently deleting
an uncertain name or retrying as if nothing was created. Neither identity
nor link count proves ownership; no destructive operation is implemented.
Path observations can race, and remote filesystems may have weaker identity
semantics. Later coordinator must verify retained bytes and own-source
eligibility; Windows DELETE handle reservation and POSIX retirement follow.
Eight tests cover actual identity, hard links and nonmutation, Unicode names,
source replacement, occupied/missing destinations, links and Linux FIFO.
Linux ARM64 runtime qualification and actual Windows execution remain
outstanding; existing CI builds Linux x64 and publishes ARM64. No production
Save/Move caller uses this PAL yet.

## S3a2 — explicit scoped retirement capability

S3a1 exact-head CI #48930752465 succeeded. NativeDeletionReservation is a
single-use authoring-thread capability, acquired only for an expected
physical identity. Dispose without Delete never changes the namespace.
Explicit Delete rechecks held identity and current path, performs native
retirement, and consumes/releases the capability even on failure. No
production caller is wired yet; source ownership, sharing/reference checks,
retained bytes and the manifest commit boundary are still caller policy.

Windows opens a no-follow handle with DELETE plus read attributes and all
share flags, never DELETE_ON_CLOSE. Existing incompatible sharing prevents
acquisition; subsequent incompatible data opens are blocked while held.
Compatible readers/writers are permitted, so this is not a content lock.
After explicit Delete use FileDispositionInfoEx DELETE|POSIX_SEMANTICS,
then close the same handle. Fallback to one-byte FILE_DISPOSITION_INFO only
for unsupported class/flags (not readonly/access/sharing failures); return
AcceptedMayBeDeferred rather than promise immediate namespace removal.
See Microsoft FILE_INFO_BY_HANDLE_CLASS, FILE_DISPOSITION_INFORMATION_EX
and SetFileInformationByHandle documentation. Other concurrent renames
remain possible; path identity check is not a directory-entry lock.

Linux x64/ARM64 opens O_PATH|O_NOFOLLOW|O_CLOEXEC (architecture-specific
O_NOFOLLOW), verifies the held fd via statx AT_EMPTY_PATH, and uses a
minus-one-invalid SafeHandle (fd zero is valid). This pins the inode against
reuse but does not reserve permission or prevent rename, write or unlink.
Best-effort path identity recheck then unlink retains the final race; no
claim of atomic identity-conditioned unlink. Other architectures/OSes
fail closed. See Linux open(2), statx(2), unlink(2), UAPI fcntl headers.
Eight additional native tests cover unarmed disposal, link retirement,
wrong identity, single-use, Linux substitution, Windows sharing before/after
reservation and compatible reader across disposition. Windows runtime
qualification still outstanding; Linux CI cannot qualify those branches.

## S3b1 — conservative retirement eligibility

Owner requested Windows-specific automated qualification runnable by hand;
`dotnet test Heresy.Tests.Core/Heresy.Tests.Core.csproj -c Release --filter
"FullyQualifiedName~NativeStorageFileTests|FullyQualifiedName~SampleRetirementEligibilityTests|FullyQualifiedName~StoragePathInspectionTests"`
selects the focused suite. Windows-only sharing, disposition, read-only and
case-alias tests explicitly ignore on other OSes; Linux-only fixtures ignore
on Windows. Run from a local NTFS checkout/temp volume. Symlink tests may
skip without permission; do not count skipped cases as passed.

Retirement eligibility is a non-mutating assessment, not an acquired
reservation or deletion authority. Only persisted ordinary files under the
current exact-spelling owned root with native identity and one link qualify
for consideration. Anchor only the selected manifest directory, not asset
descendants. Inspect every other live reference, saved current manifest
references (including removed Samples), direct sibling unpacked manifests,
and caller-supplied additional known manifests. Only the moving Sample's
reference in the exact current manifest is excluded. Read saved reference
paths without decoding or constructing a song. Compare native identities,
not hashes, and fail closed on unresolved/unsafe references or unreadable
manifests. This intentionally may preserve more files than necessary and
cannot discover arbitrary external manifests. Old, external, shared,
unknown or missing sources are copy-only. Recheck before commitment and
retirement in the eventual coordinator; an Eligible assessment alone never
permits deletion. No content verification or relocation integration yet.
Twelve eligibility cases plus two Windows-only PAL cases added.

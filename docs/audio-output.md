# Final speaker-output processing

## Implemented render path

The output layout is defined by `RenderConfiguration` and its ordered
`OutputChannelConfiguration` entries. A playback channel is a logical
voice host; the output channels are **speaker feeds**, and are not
one-to-one with tracker channels.

The master `PlaybackSession` mixes all physical, scoped virtual,
targeted virtual and NNA-displaced voices, their anti-click tails and
master gain. **After the full mix**, the final speaker output bank uses
one `StreamingFilterChain` with a **separate mono history for each
speaker**. It is applied exactly once, not once per source or host.
The explicit per-speaker choices are:

- `None`: unchanged PCM, no DSP processing for that speaker.
- `LowPass (RC)` / `HighPass (RC)`: exact historical exponential
  one-pole processing, with the configured cutoff and prior preset IDs.
- `Filter chain`: a frozen inline serial `FilterInstance` containing
  any sequence of supported reusable Filter stages and parameters.

The legacy RC coefficient is
`alpha=1-exp(-2*pi*cutoffHz/sampleRate)`; the updated low-pass state is
`low'=low+alpha*(input-low)`. The high-pass output is `input-low'`.
This recurrence is deliberately different from the normal TPT/bilinear
`FilterKind.OnePole`; select the explicitly named
`FilterKind.SpeakerLegacyRc` stage inside a custom chain for an **exact
match** to the older LowPass/HighPass preference response. It retains
the prior silent-input 1e-7 state clamp and very-low-cutoff accumulation
under nonzero input. Existing settings are interpreted without any
automatic algorithmic reinterpretation or schema migration. When all
speakers are `None`, no output-filter bank is allocated. Reusable
Filter stages retain their normal sample-rate-specific preparation,
serial order, per-channel histories, and bounded tail behavior.

Private recursive Pattern/Sequence mixdowns still emit the configured
number and order of speaker feeds, but their private
`PlaybackSession` instances use `applyFinalSpeakerFilters: false`.
Only the *outermost* output session applies the final filter; this
prevents nested Instrument-selected or direct mixdowns from being
filtered twice. Reconstructing a private mixdown for source seeking
does not reset the master filter's continuous state.

## End-of-input and deterministic export

An impulse response can continue after the last note ends. When
input has ended, `PlaybackSession.IsQuiescent` therefore also checks
the speaker-filter tail. Legacy RC silent input brings its
state to exact zero once the decaying magnitude falls below
`1e-7`; **nonzero input is never threshold-clamped**, so even very
low cutoff frequencies accumulate correctly. All final-speaker
Filter chains retain an independent bounded tail-frame budget (up
to the runtime's maximum preparation tail), so offline export
continues draining until quiescence and trims trailing zero frames.

Regression tests exercise asymmetric stereo LowPass/HighPass impulse
responses, independent speaker histories, unequal PCM block sizes,
a private recursive Pattern selected as a sound, the None bypass,
and filter state across the offline tail boundary.

## User-facing configuration and snapshot boundaries

The desktop **Options → Audio Output** dialog edits the selected
sample rate, speaker layout (mono, stereo, 5.1, 7.1), ordered output
positions (X/Y/Z), positional importance, filter type and cutoff per
speaker. Existing speaker choices are explicitly labeled **LowPass (RC)**
and **HighPass (RC)** to preserve historical output, while the
**Filter chain → Edit chain…** option configures an inline reusable
Filter with one serial stage per line using the `Kind Parameter=Value`
text form. Parameter names, values, types and choices come from the
shared Filter catalogue, and the resulting chain is validated by actual
DSP preparation at the selected sample rate. Stage order is the
processing order. The chain editor includes a typed example and the
available Filter kinds. It may also reopen a render configuration with custom
speaker positions and edit that configuration directly. Its 5.1/7.1
output ordering is front-left, front-right, center, LFE, rear-left,
rear-right, then side-left/side-right for 7.1. An LFE output is an
ordinary speaker feed: **no bass-management crossover or implicit
low-frequency extraction** is inserted. A custom importance of zero
does not delete the speaker feed.

`AudioOutputSettings.Current` holds the immutable selected
`RenderConfiguration`, exchanged atomically on Apply. The application
constructs both `PlaybackRequestAudioSourceFactory` and
`OfflineSongRenderPlanFactory` with the same configuration provider.
Each factory captures the choice exactly once at **new render-plan
creation**; the configuration of an active playback source or export
is never mutated. Before publishing a new choice, MainWindow awaits
`StopAsync` to detach the active musical source. The next realtime
request reuses a healthy matching-format device or reopens it for a
different channel count/sample rate (or device fault). Offline
export captures the format synchronously before starting the
background file render, so changing UI preferences does not change
the format of an already running file.

Default output is 48 kHz stereo on first launch or if local settings
cannot be loaded. Settings apply to the **application**, not to the
song document. `AudioOutputPreference` now stores a version-1 JSON
snapshot under `LocalApplicationData/Heresy/audio-output.v1.json`.
At desktop startup `App` injects that preference into
`AudioOutputSettings` **before** realtime transport or offline export
factories are constructed. A subsequent successful dialog Apply
first stops the old SDL session, publishes the new immutable
configuration, then attempts to save it. Dialog Cancel, aborted
stop, and startup loading do not rewrite the preference.

The format preserves the sample rate and ordered 1/2/6/8 speaker
feeds, with each speaker's X/Y/Z position, positional importance,
filter type and active cutoff. Optional per-speaker `FilterChain`
text is added only for the new mode 3; modes 0,1,2 retain their
previous representation and meaning. Inline chains serialize complete
effective stage parameters independent of song-object references.
Unknown versions, missing fields, invalid layouts, nonfinite/out-of-range
parameters, invalid Filter chains and malformed JSON are rejected as
a **whole snapshot** (never partly restored).
The user-configurable sample rate is limited to 8–384 kHz and
active LowPass/HighPass cutoffs must lie strictly below Nyquist.
Filter fields with type None are ignored. Writes use a unique
temporary sibling and atomic replacement; missing/unreadable/
unwritable settings are nonfatal. A failed disk write leaves the
new in-memory selection available for the next render and does
not change previously captured playback/export configurations.

Tests cover mono/stereo/5.1/7.1 preset ordering, speaker positions
and filter selections, configuration snapshots across consecutive
realtime and offline requests, 5.1/7.1 renderer speaker isolation
with per-output filtering, and actual WAV header sample rate/channel
counts from two concurrent background exports using successive
configurations. `AudioOutputPreferenceTests` additionally exercise
persistence of every speaker field and ordering, first-run defaults,
invalid versions/layouts/rates/filters/cutoffs/nonfinite coordinates,
atomic temporary cleanup, unavailable storage, and immutable snapshot
isolation across preference changes.

## Still open

The engine renders the selected layout through realtime and export,
and the UI now persists the selected output across desktop launches.
Actual hardware-speaker mapping on different SDL devices and
encoder-specific 5.1/7.1 support still require device/integration
coverage. No automatic LFE bass management is implemented.
Selectable WAV integer depths (8/16/24/32-bit) and
WAVEFORMATEXTENSIBLE multichannel masks are already implemented and
tested. Only physical device and encoder-specific validation remains
in [todo.md](todo.md).

## Realtime delivery (D6-A)

The default realtime backend uses a callback-free native SDL PCM queue.
The existing PCM producer is the sole submitter; SDL consumes without
entering managed code. Submitted PCM is committed. Replacement and F8
fade the actual outgoing waveform at the render frontier while a new
source can render concurrently. A healthy matching-format device stays
open. Natural completion preserves final PCM and tails. Authored silence
is active; an interactive session may remain attached when it has no
future autonomous events or audio tails. Ten seconds of consumed idle
source frames pauses the device; accepted input resumes it without
recreating the logical session. A full paused queue sleeps until notified.
The right-aligned playback menu indicator shows physical activity.

| Environment override | Meaning |
|---|---|
| `HERESY_SDL_PUSH=0` | Legacy callback/ring delivery (diagnostic fallback) |
| `HERESY_SDL_ELASTIC=0` | Fixed native queue (150 ms unless overridden) |
| `HERESY_SDL_PUSH_MS` | Base native target, 20–2000 ms; elastic default 60 |
| `HERESY_SDL_EDITOR_BUFFER_MS` | Protected Pattern editor target, default 200 ms |
| `HERESY_SDL_FADE_MS` | Retirement fade, 1–5000 ms, default 20 |
| `SDL_AUDIO_DEVICE_SAMPLE_FRAMES` | Optional SDL period request; normally negotiated by SDL |
| `HERESY_SDL_PUSH_CSV` | Opt-in native queue qualification file |
| `HERESY_C5_AUDIO_CSV` | Opt-in legacy pull qualification file |

The former enable values `HERESY_SDL_PUSH=1` and `HERESY_SDL_ELASTIC=1`
remain valid. A fixed-mode backend declines editor reservations. Forced
editor GC and pause switches are diagnostic only and disabled by default.
A native queue target is not a hardware latency guarantee; source-rate
queue measurements are not the device playhead. The native backend does
not expose a hardware underrun count via this queue API. The legacy ring
underrun status does not measure native starvation; use push CSV queue
observations, backend diagnostics and listening tests. Waveform scope
captures submitted PCM on either path (producer in native mode, callback
in legacy mode), not a hardware loopback. See the [investigation and
qualification history](sdl-native-queue-experiment.md).

The following sections describe the historical callback/ring mode and its
qualification; where delivery differs, the native default above applies.

## Realtime playback health

The same single PCM worker and bounded ring used by SDL continue to handle
synthesis and sequencing. `BufferedAudioOutputSource.UnderrunCount` is an
atomic count of short callback reads; those calls emit silence for missing
frames **without** advancing the musical generator. `RenderingFault` is
captured when the PCM worker stops after an exception. SDL also captures its
own callback/queueing failures in `SdlAudioOutputSession.Fault`.

The SDL output session implements the optional
`IAudioOutputUnderrunCounter` interface; the existing
`IAudioOutputSession.Fault` carries either kind of failure. The
`BackgroundPlaybackController` publishes immutable session identities
with each open/stop and exposes a read-only `GetAudioHealth()` snapshot.
Status can be sampled concurrently without taking locks in or invoking
callbacks from SDL or its PCM worker.

`SongPlaybackTransport` polls this health on the **transport timer thread**
and publishes `IPlaybackAudioHealthTransport.AudioHealthChanged` only on
session transitions, count changes or the first observation of a fault.
Faulty event subscribers are isolated. Finite pattern-position completion
no longer stops the timer entirely while the audio session is still active;
ad-hoc audition has the same monitoring. `LazySongPlaybackTransport` relays
subscriptions without forcing eager SDL initialization.

The Avalonia main window dispatches health notifications to its UI thread.
Its status-bar **Audio underruns** counter is completely invisible at zero,
becomes visible on the first underrun and resets for each session.
Recoverable underruns do not generate an unbounded diagnostic entry per
audio callback. Worker and SDL output faults are reported **once per
session**, in the existing bounded last-500-entry Runtime Diagnostics /
Warnings history and as a playback-failure status. Generation IDs reject
stale session updates after stop/replacement. The SDL callback still never
executes scripts, waits, or touches controls.

Regression coverage exercises empty-ring silence, count increments,
worker-exception retention, per-session observation/reset, duplicate-fault
suppression, observer isolation and subscriptions through lazy transport.

## Persistent realtime device and idle lifecycle

The SDL output session and PCM ring are physical-device resources, independent
of the attached musical source. The serialized playback controller detaches
the old source before preparing its replacement; an unattached stream
produces silence. Healthy same-format playback reuses the device across
F8, audition, F6, song changes and preparation failures. Device health
IDs/counters belong to the physical session, not the frozen song snapshot.
Shutdown, changed output format or device fault require reopening/closing.
Backends without the replaceable-session contract retain the legacy behavior.

Source replacement is acknowledged at a producer boundary even when the ring
is full; old FIR work and source disposal occur off the PCM producer. For an
explicit stop/replacement the consumer discards obsolete unread PCM with up
to a 2 ms anti-click fade; already-submitted hardware samples cannot be
withdrawn. Natural completion instead preserves final buffered PCM after the
logical end and all actual sound/filter tails are quiescent. A silent
attached live audition or repeating arrangement is not naturally complete.

Idle pause is based solely on the SDL callback's requested output-frame
count (including silence/underrun padding), not a wall-clock timer.
Each request with an attached source updates the last attached-source frame;
a source-absent interval of at least 10 * sample rate frames triggers a
one-shot wake of the existing serialized controller, which rechecks actual
absence and threshold before pausing off callback. Repeated F8 while detached
does not reset this clock. A matching-format new source resumes the same
healthy device. No idle clock progress occurs without consumer requests.
See the [historical qualification](tracker-audition-latency.md).

## Opt-in C5(e) device qualification CSV

For physical Linux (or Windows) realtime acceptance only, launch Heresy with
`HERESY_C5_AUDIO_CSV` set to an **absolute path** for a new CSV file. Each
actual SDL output session appends a unique session ID, one header per file,
start/stop records and **250-ms background-timer** snapshots of PCM producer
blocks/budget, ring buffered frames/underruns, off-PCM Multi preparation,
and SDL callback request counts/peak elapsed time. The live audio callback
only records a few atomic counters and timestamps when opted in; no file
access, blocking recorder calls or UI action runs inside the callback.
Without that environment setting, **neither production profiling nor the
recorder is enabled**. Open/failed output sessions cannot be treated as
valid device evidence just because an automated CSV test passed.

SDL's reported requested frames (`additionalAmount`) are not a known
hardware interrupt period. The callback's nominal-request-duration
comparison is a diagnostic, **not** a verified hardware-deadline miss.
The existing UI **Audio underruns** status and one-per-session fault
diagnostics remain authoritative for user-visible realtime behavior.
Machine-specific physical observations and reproducible instructions
are in [C5(e) device qualification playbook](synth-live-pr12-c5e-device-playbook.md).
C5(e) and the C5(f) supported load envelope remain open until actual
device evidence is recorded.

## Global output scope — SDL delivery tap

`AudioOutputWaveformCapture` mirrors the final interleaved **float PCM
successfully queued to the SDL output stream**, immediately after
`SdlAudioOutputSession.FeedAudio` calls `PutAudioStreamData`. This is
the already-mixed, spatialized and per-speaker-filtered signal: the
`BufferedAudioOutputSource` has also supplied zeros wherever its
realtime ring under-ran. This is **not** an upstream oscillator preview.
A failed SDL queue is not captured; the sample stream is what was
submitted to SDL, not a hardware loopback measurement.

The bounded history holds at most **16,384 output frames**, with the
first eight interleaved output channels. Supported desktop layouts
(mono, stereo, 5.1 and 7.1) therefore retain every channel. Each SDL
session creates independent ring storage and an identity token; closing
an old session cannot clear its replacement or republish old PCM. The
callback is the single writer and uses per-frame sequence stamps to
permit concurrent reader snapshots without locks or torn channel frames.
The callback performs **no UI calls, blocking, or new allocations**.
Capture is disabled while the View-menu pane is hidden and is reset
to the newest frames when reopened. Gaps or overwritten frames are
rendered as gaps rather than fabricated silence.

The Avalonia view refreshes at approximately **30 Hz** on the UI timer
and draws exactly **one captured PCM frame per physical pixel along
the time axis** (no peak/envelope downsampling). Normally the newest
frames appear at the right edge. In a side-docked pane whose arranged
width is strictly less than one third of its height, the waveform rotates
90 degrees clockwise on the left (newest at the bottom) or counterclockwise
on the right (newest at the top). Time-axis length selects the captured
frame count; older history outside that length is discarded. The
perpendicular axis retains the original amplitude scaling and polarity. A real zero sample draws at the center line. Mono uses a
single light-blue trace; stereo and surround initially overlay front
left (blue) and front right (orange), with a selector for each speaker
in canonical order (FL, FR, Center, LFE, Rear L, Rear R, Side L, Side R
as available). Other channels can be inspected separately. The
amplitude axis is clamped to ±1 for display without modifying PCM.

The capture is optional: the playback backend constructor and the
main window may receive a shared capture object. The app creates one
at startup and supplies it to both, preserving lazy audio
initialization. Hiding/closing the scope stops the UI timer and disables
capture without stopping playback. Stop/replacement clears history.

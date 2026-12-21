# External pitch control of direct live preview voices (M1)

The control is runtime-only and independent of note pitch, speed, authored
pitch effects and envelopes, graph parameters, and the transport's musical
clock. It multiplies the **current** musical pitch rate, not the accumulated
position or phase. The ratio is absolute, not a delta from its previous
value. Neutral is 1. The accepted finite [1/256, 256] range covers eight
octaves in either direction; it rejects zero, negatives, NaN, infinity and
unrepresentable/extreme ratios at command construction. At application, the
voice also checks the composed instantaneous ratio; invalid composition
is ignored, not published. Existing validation of authored graph frequencies
and modulation remains in force.

## Producer interface

Allocate a fresh `PreviewPitchControl` for each onset (the handle is
single-use, with no registry of old handles). Use a stable explicit
`ChannelTarget.Virtual(...)` under that audition session. Publish the
following single-command batches through the existing
`ISongPlaybackTransport.SendLiveEventAsync` API, optionally with the
original gesture timestamp:

- Prepared Sample Test: `new StartSamplePreviewCommand(sound, unbentPitch)
  { InitialPitch = new(control, currentFactor) }`.
- Resolver-backed direct Synth/Sample: `new StartDirectPreviewCommand(id,
  unbentPitch, new(control, currentFactor))`. Only terminal direct
  SampleSound or FmSynthSound resolves on this path; Instrument, private
  recursive/mixdown and scoped starts are not enabled. The ordinary
  Synth publication resolver and revision reuse still prepare the latest
  direct graph.
- Retune: `new SetExternalPreviewPitchCommand(control, absoluteFactor)`.
  Send to the same explicit channel. Neither an absent channel nor its
  remembered last voice is created/recalled. The current voice must own
  that exact handle, including during any finite Note Off tail. A cut,
  expired or displaced articulation, reused channel, different session,
  or stale handle cannot retune another voice. Normal Note Off / Cut and
  global Stop remain unchanged. A command arriving after Stop without
  live audition does not open a new playback session. A legacy
  incompatible replacement must use a new handle and the current absolute
  factor with the unbent note pitch, not bake the factor twice.

A preview consumer owns its current targets/handles and orders commands
through its normal control queue. M1 does not change PC-keyboard previews
or supply a MIDI/editor policy. Opt-in starts initialize the factor on the
new SoundState before attaching the voice. The PCM owner's existing FIFO,
LiveEventFrameClock and input epoch resolve event boundaries; an update at
F leaves frames before F intact and changes the rate of F and later PCM.
Retunes are direct live-only dispatch (not recursive transformation or
authored NoteSchedule commands). Same-deadline writes are ordered and the
last accepted value supplies the rate. No UI-side mutation of voices.

## Position and lifetime contracts

The authored `PitchTrajectory` remains unchanged: it retains chronological
segments, historical seeks, cached integrations and efficient constant end
projection where previously available. The external control never appends a
segment. It occupies one identity reference on PlaybackVoice, one factor
and opt-in flag on SoundState, and for direct Sample a single frame/position
pair on SampleSoundState.

A controlled direct Sample integrates the effective ratio in the same
invocation-frame coordinates and sample loop as ordinary Sample rendering.
Its retained position at frame N is the sum of rates for [0,N). Store it at
the next PCM boundary; further live changes only change future summands.
Base native/output sample-rate scaling remains fixed. Region updates,
source-relative seeks and deliberate playhead restart use this current
unwrapped position when making their anchors. PingPong direction and
same-timeline PCM candidate swaps use the same anchor and fraction. The
controlled direct Sample does not project arbitrary future EOF from an
unbent trajectory: it observes the actual exclusive end during PCM, also
checking the next boundary after the last rendered sample. Note Off timing
and observed natural end remain authoritative. The controlled position
is only valid at its next PCM frame; there is no historical external
bend query or replay. Ordinary and recursive Sample paths, including
FmSourcePitchCurve and prepared streaming-position seeding, retain their
existing historical/adjacent-rate contracts.

For FM, the scalar is composed at GraphPitchAt with the authored pitch
multiplier. The existing oscillator integrator, non-constant Source rates,
nested Synth and Multi constituent rate propagation already operate on that
current factor; graph-rate modulation and explicitly Constant nodes retain
their authored behavior. Compatible publication uses the same outer
SoundState, so does not reset the factor, oscillator phase or existing
embedded Source histories. The child Sample's own original scale and
streaming integration remain unchanged (including prepared Multi
onset-transfer seeding). No historical external automation exists to
replay a controlled outer graph backwards; ordinary graph replay APIs
retain their pre-existing behavior. Live preview is forward-only.

No new song schema, authored pitch parameter, script access, MIDI driver,
recording behavior or editor controls. Relative external pitch does not
reuse SetPlaybackFrequencyCommand: that command's absolute C4-based tracker
semantics and supported dispatch paths are unchanged.

## Qualification

ExternalPreviewPitchTests exercises independent native-frame reference
integration, identity, absolute targets, region/PCM transitions, retained
segment count, authored/inherited curve composition, intentional region restart, and direct/compound FM Sample migration (including a worker-prepared mixed Multi onset). FmSynthPreviewReleaseTests
checks independent phase and release origin. PlaybackRequestAudioSourceFactoryTests
exercises timestamp cohorts across block partitions and measures PCM-owner
allocated bytes on the real prepared live source, excluding caller queue
allocation. The stress profile is 512 warmup blocks followed by 8192
16-frame blocks at 48 kHz, with one Synth or one Synth and one looping
Sample; 8192/16384 immediate retunes, 131072 measured frames and
independent PCM expectations. SongPlaybackTransportTests checks no-session
and wrong-document controls, snapshot reuse and Stop. Results must be
recorded from the actual Release/CI runs, not inferred from source.

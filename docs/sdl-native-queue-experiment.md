# Experimental SDL native PCM queue (D1)

This opt-in investigation retains the existing PCM producer and all source/FIR
ownership; its destination is SDL's native queue instead of a managed ring.
No extra pumping thread, no managed SDL consumption or release callback, no
changes to sequencing, DSP, revision publication or offline export. Pull remains
the default and is the control. This is not production qualification.

## Evidence and hypothesis

During PR #99 desktop qualification, existing editor-switching scratchiness
occurred without increases in the short managed-ring-read counter. Seven
48 kHz stereo C5 runs with a 2048-frame ring found normal-sized callback short
reads confined to startup; 4096/8192-frame requests were structurally too large
for the ring. A 16384-frame hang was reported but not explained. Renicing the
audio threads did not help. The first GC trace had 100 CLR suspension windows,
median 13.23 ms, maximum 98.25 ms. In a second trace (97 windows, median
13.09 ms, maximum 47.11 ms), the earlier analysis found all 34 audio dropout
onsets inside distinct suspension windows using a single fitted offset;
32 entire gaps were contained. Fitting either half independently predicted
all onsets in the other half. This is strong correlation, not proof of every
glitch's mechanism. Source data and fitting code are not included in this repo.

SDL release-3.4.18 [SDL_audiocvt.c](https://github.com/libsdl-org/SDL/blob/release-3.4.18/src/audio/SDL_audiocvt.c)
invokes its get callback while holding the stream mutex. With a null callback
the native consumer drains queued PCM without entering the CLR. Native queue
operations have internal locks; never hold one across managed code.
[SDL_audio.c](https://github.com/libsdl-org/SDL/blob/release-3.4.18/src/audio/SDL_audio.c)
pads native short reads with silence. The protection is limited to consumable
PCM, not a hard real-time guarantee.

## Run (Release)

```bash
unset SDL_AUDIO_DEVICE_SAMPLE_FRAMES HERESY_SDL_PUSH HERESY_SDL_PUSH_MS
HERESY_C5_AUDIO_CSV="$PWD/pull-new.csv" dotnet run --project=Heresy -c Release

HERESY_SDL_PUSH=1 HERESY_SDL_PUSH_MS=150 \
  HERESY_SDL_PUSH_CSV="$PWD/push-new.csv" dotnet run --project=Heresy -c Release
```

Use a new CSV for every run; do not mix pull and push schemas in one file.
Push target is source-format frames (default 150 ms; configurable 20–2000 ms).
The producer polls every 5 ms when full or within a render block of the target;
control operations wake it immediately. The configured target is a bound, not
a minimum reserve; native reads occur in chunks. SDL's device rate/channel count
and nominal period are reported on open. At 48 kHz the 150 ms target is 7200
frames, compared to the old 2048-frame ring. Additional latency is intentional
for initial feasibility; it does not imply the final target is 150 ms. A
device period larger than the target still risks starvation. Startup/resume
attempts to prefill for at most 250 ms; after timeout resumes with whatever is
available. No hard wait for queue drain.

## Provisional contracts and limitations

- Producer is the only submit/clear owner; source switch acknowledges at the
  boundary even when the native queue is full. Explicit switch clears old PCM
  before acknowledging; **no 2 ms anti-click fade yet** (click possible).
  Already-delivered device PCM is unretractable. Natural retirement preserves
  the queue and continues submitting silence.
- A reusable render block and byte staging buffer are used. No second full
  managed ring, no per-block managed buffer rental. The existing byte-array
  binding avoids relying on a newer span overload.
- Idle pause counts observed dequeued source frames, not wall time or submitted
  frames. Discard is excluded. Native padding during starvation and drain
  between query and clear are unobservable, so idle can be delayed. Attachment
  resets the frame baseline; repeated F8 when detached does not. Polling
  continues at 5 ms even while paused in this first slice.
- Native underruns cannot be counted using this API. Push's CSV uses a
  distinct header and includes submitted/observed consumed frames, lowest
  observed queued source frames (-1 until running attached observation),
  empty observations and device geometry. Underrun and callback columns
  are placeholders (zero), not evidence of glitch-free native playback.
  Queue depth is a producer-sampled snapshot, not instantaneous or device
  playback position. Resampler padding can reduce consumable output.
- Scope mirrors successfully submitted PCM, including future audio that may
  subsequently be cleared; native starvation silence is not captured.
- Stop/join the producer before destroying the native stream; preserve default
  pull shutdown order. Native failure is published, not swallowed. No changes
  to thread priorities or GC settings.

## Physical qualification (D1)

A: Run pull and push without trace, identical sustained pure sine / sample
rate / layout / normal scheduling, switch editors aggressively as before.
Report scratchiness, normal playback, visible scope and pw-top errors.
B: Repeat with lossless OBS audio and dotnet-trace gc-verbose, separate CSVs.
Align suspension windows with audio, compare distribution and queue observations.
C: Test push 150 ms, then 100, 60, 43 ms if useful; no claim of a supported
minimum yet. Compare note entry/4/8, explicit F8 and tail completion, device
identity, ten-second idle pause/resume and quit. A click on explicit replacement
is a known provisional limitation. Stop if unresponsive; report any failures.
D: Try different device periods only after baseline, ensuring native queue
target exceeds nominal source-equivalent device request. Separate old pull
oversize defect and unexplained 16384 hang from push qualification.

Retain default pull until physical findings and lifecycle refinements are
qualified. CI is not physical validation. Do not close the TODO prematurely.

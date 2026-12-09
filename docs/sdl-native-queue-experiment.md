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

## D1 owner desktop evidence and D2 elastic buffer experiment

D1-A at 150 ms: all physical cases passed; no audible interruptions under
heavy UI activity including opening the currently-playing Pattern from a
Sequence. Audition latency noticeable compared to main. Exact-head CI
48215101516 succeeded. D1-B sweep: 100 ms no reproduced interruptions;
75 ms occasional single blips; 50 and 43 ms somewhat more frequent, sometimes
pairs, but at least roughly half the trials clean; 25 ms reliably 5+ errors.
These are subjective observations, not counts of native xruns.

D2 holds the SDL period constant. Fixed push defaults remain unchanged; opt in
to elastic mode (default base 60 ms), only on opening a Data Pattern editor
from either tree or Sequence. Set the following for separate runs with fresh
CSV paths:

```bash
# D2-A: fixed 60
HERESY_SDL_PUSH=1 HERESY_SDL_PUSH_MS=60 \
  HERESY_SDL_PUSH_CSV="$PWD/d2-a.csv" dotnet run --project=Heresy -c Release
# D2-B: fixed 100 (D1 already tested continuity)
HERESY_SDL_PUSH=1 HERESY_SDL_PUSH_MS=100 \
  HERESY_SDL_PUSH_CSV="$PWD/d2-b.csv" dotnet run --project=Heresy -c Release
# D2-C: elastic 60 -> 100, no induced GC
HERESY_SDL_PUSH=1 HERESY_SDL_ELASTIC=1 \
  HERESY_SDL_PUSH_CSV="$PWD/d2-c.csv" dotnet run --project=Heresy -c Release
# D2-D: elastic, blocking gen1 collection
HERESY_SDL_PUSH=1 HERESY_SDL_ELASTIC=1 HERESY_SDL_EDITOR_GC_GENERATION=1 \
  HERESY_SDL_PUSH_CSV="$PWD/d2-d.csv" dotnet run --project=Heresy -c Release
```

Unset HERESY_SDL_PUSH_MS (or explicitly set to 60) for elastic runs, and unset
HERESY_SDL_ELASTIC and HERESY_SDL_EDITOR_GC_GENERATION for fixed runs. Forced
collection defaults off; generation 0/1/2 selectable, start with 1. No forced
collection in pull or while no active attached session. A reserve lease raises
the target to max(base, active requests); decreasing it naturally drains PCM.
Observe actual native depth within one render quantum of requested frames,
requiring a new producer sample per wait. Wait at most nominal 100 ms per
stage (scheduler/GC delay may extend elapsed time). UI yields during prefill;
a timeout does not prevent opening the editor. If initial prefill failed or
fresh pre-GC refill cannot be confirmed, skip forced GC. A dispatcher Background
operation and 25 ms delay give deferred layout/render best-effort time to settle;
this is not proof of compositor completion. Run forced blocking GC directly
on the dispatcher, then await recovery before releasing the reservation.
Newer editor requests supersede pending navigation/collection; independent
leases keep their max target until released. No new audio-device calls or
locks across managed execution. CSV's native_queue_target_frames now records
the current target; console per-editor diagnostic records prefill, GC call
duration (not measured suspension duration), recovery and total elapsed.
The diagnostic is enabled by push CSV only. Normal note latency should return
to baseline once the excess drains. No fade/idle-accounting refinements in D2.

Physical tests: compare continuity and note-entry latency in D2-A..D; repeat
Sequence->playing Pattern, tree->Pattern and adjacent Pattern navigation.
Exercise quick repeated opens, leaving editor during prefill/settling, F8,
idle/no playback, restart and shutdown. No stale editor should install after
navigation; no forced collection after a superseded or inactive reservation.
Check that target returns to 60 ms and queue naturally drains, and that a
slow prefill does not prevent opening. Compare observed prefill and GC timings,
lossless audio, pw-top and EventPipe if useful. Record whether forcing GC
helps relative to D2-C; do not assume full collection fits 100 ms. Default
pull stays unchanged; no production qualification or merge yet.

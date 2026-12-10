# SDL native PCM queue — investigation and qualification

> D6-A promotes elastic native-queue delivery to the default on this draft
> branch. Earlier sections describe historical experimental configurations,
> not the current defaults. See D6-A below and [audio output](audio-output.md).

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

## D2/D3 results and D4 temporary consumption pause

Owner reported D2-A (fixed 60 ms) reproducible glitches, D2-B (fixed 100)
and D2-C (elastic 60/100 without GC) no reproduced glitches. Forced GC
gen0: one unrelated blip during longer testing; gen1 semi-regular isolated
blips; gen2 severe glitches every open. The latter two are counterproductive.
CI 48234944607 succeeded on 66b35319. D3 elastic smaller-period tests
(512/256/128 frames, negotiated 48 kHz stereo) had occasional very short
isolated blips, no more than one per editor open. See PR #101 comments for
the original reports and CSV summaries. No measured latency ranking.
Forced GC remains a diagnostic opt-in, not ordinary policy.

D4: elevate from 60 ms to **200 ms** by default; override using
HERESY_SDL_EDITOR_BUFFER_MS (20–2000, invalid/unset uses 200).
The initial nominal 100 ms wait is a real producer queue observation,
not an arbitrary sleep. If not filled and the session is still active,
acquire a disposable physical pause scope before constructing the editor.
After best-effort realization and the 25 ms settling interval, always
await a second fresh reserve observation, bounded to nominal 100 ms.
A timeout must not prevent scope disposal/resume. The device resumes
before the reserve is released. Reducing the target drains naturally.
No musical stop, device reopen, PCM discard or timeline skip for a scope.
The PCM producer may fill the queue while SDL is paused.

Scope lifetime is bound to the exact device and explicit source generation.
A short, separate device-state lock serializes native pause/resume with
ordinary Start/Stop and teardown; scope operations do not await the PCM
producer or acquire the source-control lock. The existing playback control
worker continues to own source transitions and ordinary Start/Stop.
Requested running state survives a temporary pause. Nested scopes resume
only when the last is disposed; disposal is idempotent. Explicit detach
or replacement invalidates old scopes, including the source generation
of an outstanding reservation. If F8 explicitly detaches while physically
paused, leave the device paused rather than resuming it merely to play
silence for the normal ten-second idle interval. Normal running F8
retains its previous silent idle policy. Explicit new Start may resume
a reused device; old scope disposal cannot affect that new source.
Natural detach does not invalidate pause ownership: queued final PCM
must resume and drain. Close invalidates before SDL destruction.
Failed native pause/resume publishes a device fault; failed pause cannot
pretend to have protected editor construction. Exceptions after acquiring
a scope unwind it normally. Native failure can still prevent recovery.
Native pause/resume is synchronous, not a hard wall-clock deadline;
both fill waits can be delayed by scheduling/GC.

### D4 physical qualification

Use new CSV filenames; keep forced GC off, retain the tested device period
or explicitly set it. Example:

```bash
unset HERESY_SDL_EDITOR_GC_GENERATION HERESY_SDL_EDITOR_FORCE_PAUSE
unset HERESY_SDL_PUSH_MS HERESY_SDL_EDITOR_BUFFER_MS
HERESY_SDL_PUSH=1 HERESY_SDL_ELASTIC=1 SDL_AUDIO_DEVICE_SAMPLE_FRAMES=256 \
  HERESY_SDL_PUSH_CSV="$PWD/d4-normal.csv" dotnet run --project=Heresy -c Release
```

D4-A: play a sustained tone, repeat Sequence->playing Pattern and tree
opens. Expect 60->200->60 ms, uninterrupted playback where reserve is
established; note opening/entry responsiveness and console timing.
D4-B: set HERESY_SDL_EDITOR_FORCE_PAUSE=1 to bypass initial refill and
deterministically enter fallback on each active protected open. Use a
fresh CSV. Expect one intentional gap, same musical source/session,
no lost/restarted notes, resumed queued audio, return to 60 ms. Listen
for pause/resume clicks; native/device-buffer details may affect boundary.
This switch tests the scope path, not an actual timeout; blocked-producer
timeout is covered by existing automated tests. Try a genuinely expensive
source to exercise a real timeout when practical. The second wait is
unchanged in forced-fallback mode.
D4-C: in fallback mode, leave/switch editor quickly, repeat opens,
test F8 during a pause, then fresh playback; ensure no stale resume,
permanently paused playback or stale editor. Test natural completion,
idle and no playback; no audio device opened to protect idle UI.
D4-D: close during a protected open and test ordinary pull/default
and fixed push control runs. No new forced collection by default.
Console CSV-enabled lines include prefill success/time, forced fallback,
whether a scope was acquired, scope elapsed time, recovery and total.
The elapsed scope time includes UI work, waits, and native transitions,
not a hardware-observed silence duration. Early returns do not emit a
completed-editor line. Prior anti-click and idle-accounting limitations
remain; this is still an experiment, not production acceptance.

## D5-A: committed PCM and producer-owned session overlap

D4-A owner observed no audible glitches; D4-B/C passed, including normal
shutdown (C7 event dispatch relative to final scope disposal not proven).
See PR #101 qualification comment; old-mode desktop smoke remains open.
The approved D5 direction revises explicit stop/replacement: successfully
submitted SDL PCM is committed, not obsolete. Transitions take effect
at the render frontier. Preserve the original waveform through a
raised-cosine, frame-counted output fade rather than a synthetic last-sample
ramp. Start with 20 ms in transport integration, subject to listening
qualification; longer fades should not delay onset of the replacement.
A second replacement can overlap the remaining fades independently.
Do not append extra PCM beyond the queue target or clear SDL during
ordinary transitions. Natural completion keeps existing release tails.

### D5-A1: composite primitive (isolated slice)

CompositeAudioOutputSource holds a logical active source and its
predecessors, each with its own FIR scheduler and independent fade cursor.
Render mixes actual future waveform, using preallocated scratch and
raised-cosine coefficients. It renders no frames of a fading member
past its endpoint. New active audio starts at unity; summed output
is not normalized. Natural completion retires the active member
without a second fade. Repeated detach does not restart any fade.
Owner callbacks use IRenderSourceOwner, not delegates; the composite
pushes its own replacement from inside Render when its final fading
member completes. The expected source guards the owner's slot.
No per-block simplification check in the direct-source path. The owner
must not allocate, block, or dispose on the render thread; retirement
transfers source and scheduler together to deferred cleanup. Abandon
is a quiesced teardown path, not a live cancellation mechanism.

Tests cover actual waveform, overlapping replacements, repeated stop,
natural completion, independent FIR ownership, teardown, and measured
zero allocation in composite rendering including collapse. This slice
deliberately does not change the live SDL or pull paths.

### D5-A2: remaining integration contract

The controller currently disposes outgoing sources immediately after
ReplaceSource acknowledgement and BufferedAudioOutputSource retires
their FIR schedulers. Integration must separate logical replacement
from physical retirement, keep revision ownership and schedulers alive
through the fade, transfer ownership without double disposal on faults,
and defer actual cleanup off the PCM producer. Direct source reference
and scheduler should remain the steady-state path. Current logical
source remains the target of live/manual events and position/completion;
old members must not receive newly authored input. Cooperative interruption
must remain available for a stalled render or shutdown; don't request
irreversible stop on an ordinary graceful transition. Explicit F8 during
a temporary device pause must resume consumption of committed PCM/fade
on scope release without restarting a retired source. No SDL clear on
normal transition, bounded native queue, idle clock and natural tail
accounting still need integration/qualification. Until D5-A2 lands,
D4 runtime semantics remain unchanged.

### D5-A2: committed native PCM integration

D5-A1 exact-head CI 48249851082 passed. Enable composite transitions for
SDL push delivery; legacy pull and the old generic queue adapter contract
remain unchanged. Default 20 ms raised-cosine fade; use
HERESY_SDL_FADE_MS=1..5000 to qualify different durations. No source-switch
SDL clear. Committed PCM plays first, and the normal render cadence
mixes actual outgoing waveform with incoming audio. Full-queue switches
acknowledge without waiting for consumption; no extra queued fade frames.
Logical detach takes effect immediately for input and completion reporting.
The native attachment clock treats retiring renderers as attached until
the composite becomes silence. Exact consumed-silence accounting remains
D5-B; source-frame queue depth is not a hardware playhead.

An opt-in ownership contract transfers successful Open/ReplaceSource
sources to the device session. A failed native transition precedes
graph mutation; rejected incoming ownership remains with the caller.
Source and FIR scheduler retire together. Control-preallocated retirement
nodes are published via an intrusive atomic stack; the producer wakes
the existing playback worker, which joins schedulers and disposes
sources off the PCM thread. No extra worker or per-block simplification
call. On shutdown cancel cooperative sources, join producer, abandon
remaining graph and drain retirement. During normal source switches,
wait up to nominal 100 ms for a producer boundary before cooperative
emergency cancellation of old members and abandonment of their fades.
A noncooperative renderer or stalled native call is still not bounded.
Unexpected render faults can force abandonment instead of a clean fade.
Input epoch cancellation still rejects old live gestures, but committed
realtime sources detach the root sequencing cancellation from the input
epoch before rendering, retaining explicit cooperative RequestStop.
At graceful retirement drop pending live commands and editor tracing.

Logical source epochs invalidate old buffer reservations; acquired
physical pause scopes persist through F8 and source replacement in push
mode, allowing committed PCM and fades to drain when the UI releases
the pause. They never restart logical playback; closing the physical
device still revokes scope ownership.

Desktop D5-A2 qualification: elastic push 60/200 ms, SDL period 256,
GC off. Sustained bass and harmonically rich audition, F8, then fresh
notes; listen for clicks and expected queued tail. Try 10/20/50 ms,
and optionally 1000 ms for audible overlap while rapidly switching
song/pattern/live auditions. No growing queue, no old logical position
or row routing, no stale gesture after F8. Natural completion remains
unchanged. During forced UI pause F8 may be processed only after
dispatcher resumes; committed PCM should drain on scope release but
no stopped source should become active again. Verify rapid note entry,
manual revision-aware audition and live edits still work; close while
fades are active. Old pull smoke remains outstanding. Overlap sums
un-normalized audio (potential clipping when loud sources overlap).
Position display is logical, not a native audible playhead. No changes
to arbitrary expensive UI transitions, idle polling or exact native idle
accounting in this slice.

### D5-A2 owner qualification and D5-A2k correction

Exact-head CI 48251320387 passed. Owner qualified A2a–j, with A2c
performed using a 2000 ms fade to make incoming onset observable;
A2h/j used repeated F6/F8 of the same Pattern, creating independently
fading instances. All worked as planned. A2k revealed that forced pause
was bypassed when F8 preceded the complex editor open: the reservation
predicate used HasAttachedSource (logical source), excluding fade-only
graphs. Opening while ordinary playback was active did pause/resume.

Replace the eligibility predicate with native committed-PCM protection.
The producer publishes an attachment/frontier state: active and fade-only
renderers remain eligible; natural detach and composite collapse retain
eligibility for the native queue-head frames already submitted, including
the final mixed block. Subsequent silent refill does not extend that
frontier. Once the protected tail drains, idle silence cannot initiate
an unnecessary reserve/pause. Physical scope release still resumes
consumption, not the logical transport. No new per-block graph inspection,
allocation, timer, or native call. Conservative final-block granularity;
source queue observations do not represent downstream hardware PCM.
Exact idle accounting is still D5-B. Three tests exercise protection
through fade-only scope acquisition, final-block drain, natural detach,
repeated detach and renewed attachment.

Retest D5-A2k: 2000 ms fade, forced pause enabled, F6, F8, then immediately
open a complex Pattern from Sequence during the audible fade. Expected
single deliberate pause then remaining fade resumes without restarting
logical playback. Also open once after the fade/queued tail is exhausted:
no artificial reserve/pause during idle silence. Repeat with F8 during
protected playback where feasible, and normal elastic protection without
the forced pause switch. Console diagnostic paused=true confirms acquired
scope; lack of a diagnostic after complete idle is expected.

## D5-B: semantic idle and the consumed PCM frontier

Owner definition (governing specification): "If there is no current active
source of note events, and the output signal will be constant 0 in the
absence of future input, then it is idle." Authored silence, muted or
silent arrangements progressing toward future events, pending live
commands, recursive child timelines, voices, DSP tails and retiring
composites are activity. No PCM amplitude scan or threshold. A parked
manual/live audition can retain its logical session and nevertheless
be idle when all autonomous work has ended. Future MIDI input may justify
a longer idle timeout; keep the existing ten-second default for now.

### D5-B1: consumer-frame classification

Use the existing committed PCM protection frontier as the sole source of
active/idle classification for native source queue consumption. While
attached (including fade-only graphs), all dequeued frames are active,
regardless of sample values. Once detached, Consume returns the active
prefix of a dequeued batch; the suffix is idle. The idle clock advances
in that order and signals only when the idle suffixes total ten seconds.
Do not reset the clock merely because the composite has finished rendering.
Natural detach and repeated detach preserve the frontier; a new attachment
resets idle readiness, including if no native frames have been consumed.
Silent refill and time spent paused do not advance the consumer clock.
The final mixed render block remains conservatively classified as active
in its entirety (up to one render quantum), and the native queue's
source-frame removal is not an exact hardware playhead. Native padding
when the queue is starved is not counted. Legacy pull unchanged.

Three deterministic regression tests cover long active silence, fade and
queued tail consumption across a mixed active/idle batch, natural/repeated
detach, reattachment, and no consumption while paused. D5-A2/k owner
qualification complete; overlapping many instances caused transient
clipping and higher CPU load as expected for unnormalized summation.

### D5-B2: attached source quiescence (next slice)

The existing source-attachment proxy remains deliberately conservative
in B1. PreparedIncrementalAudioSource and IncrementalRecursiveTimeline
must distinguish parked manual roots from autonomous child/row deadlines,
prefetched/deferred events and repeats; PlaybackSession.IsAudioQuiescent
already checks scheduled audio events, voices, anti-click and DSP tails.
LiveRecursiveSource must also include pending/queued live commands and
publish activity transitions for committed delivery. Preserve logical
manual revision ownership while the physical device sleeps. Controller
must serialize input delivery, idle invalidation and wake/resume so no
stale idle signal can pause a newly activated session. Do not change the
legacy pull contract or scan output amplitude. Avoid introducing generic
per-block graph polling into ordinary direct playback. D5-C will address
producer wake/poll elimination while physically paused.

### D5-B1 qualification and physical device indicator

Owner reports D5-B1a–e passed. Apparent premature fade was caused by an
authored Note Off in the continuing outgoing Pattern, not F8. Revert
temporary trace a7923d44 (including its build errors) without rewriting
branch history; B1 exact-head CI 48368629244 was green. Owner wants a
visible physical activity indicator rather than relying on console trace.

Existing IAudioOutputSession/ IReplaceableAudioOutputSession contracts
remain; IObservableAudioOutputSession adds the optional read-only
IAudioOutputActivity contract (IsActive/IsActiveChanged). Physical pause
state is authoritative, not attachment, natural completion, health's
session-open IsActive or waveform amplitude. AudioDevicePauseScopes
publishes change-only notification after successful native transitions or
closure; raw SDL pause/resume remain private to protect scope ownership.
Controller and lazy facade forward stable activity across sessions,
without initializing audio simply to subscribe/read. UI dispatches a
refresh of the latest state; no audio callback/PCM producer logging or
polling. Menu is fifth top-level item on the right (DockPanel items
panel), ellipse diameter half the menu font size, fill #808080 idle,
#008000 active/light, #00C000 active/dark, no stroke. Tooltip/accessibility
name indicate playback/device state. Play song/Stop all use existing F5/F8
command paths; InputGesture displays the shortcut, not a second global
binding (preserves editor-local PianoPreviewKeyboard handling). Alt+P
explicitly opens submenu. Desktop qualification needed for sizing,
right alignment, mouse/menu mnemonics, Alt+P and focus/shortcut behavior.
Indicator reflects physical consumption permission rather than sound
energy. It stays green through committed fade and ten-second idle
interval, turns grey on pause and returns green on resume. Very brief UI
pauses may be coalesced visually because dispatcher cannot repaint while
busy. No B2 quiescence or producer polling changes in this slice.

Indicator CI 48476844632 compiled successfully but the existing document-pane
accelerator test failed (Alt release armed the menu). Alt+P already belongs
to the Patterns pane. Preserve that established mnemonic and use Alt+L
(pLayback) instead; do not weaken the existing pane test. Retest native
Alt routing and the menu on the desktop. Scroll-follow defect separately
tracked in #102; no scroll changes here.

### D5-B2: attached interactive quiescence and wake

Owner qualified D5-B1a-e and physical activity indicator (Alt+L,
CI 48478767890). B2 permits an open-ended manual Pattern or live ad-hoc
source to remain attached across the physical idle pause. Repeating
Patterns and ordinary finite arrangements retain existing behavior.
PreparedIncrementalAudioSource examines the existing semantic audio
quiescence, prefetched/deferred events, recursive NextDeadline (including
child sequences, delayed events and row boundaries), repeat and logical
completion state. LiveRecursiveSource additionally accounts for pending
and queued commands. Only committed interactive sources install a
producer-only IRenderActivityObserver. Report changes after render and
before applying a newly accepted action; no generic per-block graph
polling, PCM scan, amplitude threshold or UI timer. The observer ends the
native active frontier after the final submitted block. A composite
remains active throughout retirement; collapse recognizes a quiescent
survivor. Explicit stop of an already quiescent direct source retires it
without fading silence or resuming a paused device. Preserve the live input timing cohort (the existing mapping automatically
anchors later cohorts at the current render head); keep all revision, row,
voice-controller and effect memory state until explicit replacement.

After accepted live/manual input or prepared Synth publication, the
serialized controller notifies an opt-in attached-idle session. The
producer acknowledges an input-wake generation even at full queue depth,
after resetting the consumed-frame idle baseline. Stale idle readiness
is suppressed while the notification is pending or committed active PCM
remains. A paused device resumes via existing Start (does not bypass
physical pause scopes). No reopen, queue clear or source reconstruction.
The old queue of idle zeros remains committed; a wake is still subject
to ordinary queue latency. New activity conservatively protects the
queued prefix until the next quiescent frontier. A no-op accepted input
can restart the ten-second countdown; cancelled/stale manual gestures
are rejected before notification. The producer continues its existing
refill polling until D5-C; semantic evaluation in active interactive
sources uses existing scheduling/voice queries at render boundaries.
Legacy pull remains attachment-based; no MIDI timeout change.

Automated tests exercise parked roots with recursive child Pattern/Sequence
(including private mixdown), live wake, full-queue input acknowledgment,
quiescent composite survivor, F8 without fade of idle silence, and
controller attached-idle resume of the exact installed request. Desktop
B2: finite sample audition with 4/8 and live Test keyboard, let tails
finish, verify indicator grey after ten consumed idle seconds without F8;
new input turns green on same physical session and retains effect/revision
state. Test long authored silence, parked root with future child events,
held/looping voices and release tails, quick input near the threshold,
repeated sleep/wake, F8 during attached idle and replacement after idle.
Check no stale input resurrection. D5-C producer poll removal separate.

### D5-C: event-driven paused producer wait

B2 owner qualified all cases, CI 48481637782 green; attached capture
had one physical session, 13 completed stationary intervals >=0.5 s,
zero faults/empty observations. Existing 5 ms native polling is useful
only while native consumption is running. Destination now publishes
IsConsumptionRunning (default true for unnotified destinations); SDL
updates it only after successful native Pause/Resume, then signals the
existing AutoResetEvent under its serialized device transition lifetime.
Producer still processes switches/input wake generations before observing
depth; it fills to the existing quantum-aware target regardless of pause.
When there is no room for further production, paused destination waits
indefinitely; running destination waits at most 5 ms. No separate timer,
thread or lock in the producer wait path. Pause/resume notification, input,
source change, reserve target change, fresh readiness request and disposal
all interrupt the same wait. A signal before WaitOne is retained; each wake
rechecks predicates. Temporary editor pause does not prohibit refill.
WaitUntilFilledAsync explicitly requests a fresh observation on each call
(including already-filled reservations); uses existing reserve lifetime
gate to avoid racing disposal. Legacy ring/pull path unchanged.

Push CSV appends push_device_running, producer_queue_observations,
producer_paused_queue_waits, producer_timed_queue_timeouts and
producer_waiting_for_paused_queue. Existing observation counter is reused;
new wait diagnostics enabled only with producer profile. Sampled counters
not atomic; expect stable queue observations/timeouts/rendered frames during
settled grey intervals, except intentional control work. Running intervals
still have timed queue waits. Use a new file (schema mismatch now rejected
rather than corrupt old CSV); same-schema restarts append as before.
Diagnostics timer itself still samples at 250 ms when enabled. No claim
that every thread of the application or SDL is asleep. FIR scheduler and
other maintenance behavior unchanged. Automated tests cover paused full
queue, resume, larger reservation and repeated fresh observations, input
and switch acknowledgment, disposal and CSV schema. Desktop qualification
should include ordinary idle, wake, F8 while asleep, temporary forced pause
and refilling the elevated target, long fades and closing while asleep.

### D6-A: default selection

Owner reported D5-C1–C8 passed; exact-head CI 48484178999 green. No D5-C
capture supplied, so sleep counters were not independently inspected.
Promote already-qualified native push + elastic settings to defaults:
60 ms base, 200 ms editor reserve, 20 ms retirement fade, 100 ms bounded
reserve wait, no forced GC or forced pause. Explicit HERESY_SDL_PUSH=0
selects unchanged legacy pull. HERESY_SDL_ELASTIC=0 disables reservations
and selects 150 ms fixed push unless PUSH_MS is supplied. 1 remains valid
for either flag; invalid values diagnosed instead of silently choosing
another delivery mode. Validate queue/fade before native stream open.
UI requests reservations through capability rather than a backend mode
switch. Keep legacy fallback and all diagnostic overrides. SDL's normal
period negotiation remains unchanged in this slice; qualify it without
SDL_AUDIO_DEVICE_SAMPLE_FRAMES as well as the previously tested 256-frame
setting. Warn if nominal converted device period is at least the effective
minimum full-target queue depth; no silent queue target adjustment. No
claim of zero native underruns. Normal native geometry logging is opt-in
with CSV, except the warning. Qualification: default no switches, legacy
pull explicit, fixed push explicit, configuration changes, editor protection,
waveform scope, audition/transport and output layout. Repeat on another
physical platform before claiming cross-platform physical qualification.

D6-A owner passed A1–A6; exact-head CI 48485514969 green. A7 rapid Ctrl+S
then Ctrl+Q from a Pattern editing session threw stale-history invariant
from OnCellKeyDownAsync's physical Note path. The precise native event
ordering is not captured, but the editor can receive stale routed input
while its history has ended or its document has changed. Guard cell key,
text and pointer entry points (and late volume focus-loss), keeping the
EditPattern invariant rather than swallowing mutation exceptions. Added
deterministic stale-history/document regression and headless Save/Exit
coverage. Requalify rapid Ctrl+S/Ctrl+Q and reopen on physical desktop;
legacy pull/fixed push and other platform acceptance still outstanding.

D5-C capture subsequently supplied: 1026 rows, 3 complete physical sessions,
255.476803 seconds combined, 48 kHz stereo / period 256. Zero empty
observations and faults. Settled paused samples have stationary queue
observation, timed timeout and rendered-frame counters, including session
1 at 17.756152–43.255111 s and session 2 at 2.766805–5.269026 s with
9600-frame elevated reservation. Per-session protected minima 768/1536/2048
frames; terminal submitted minus consumed = 2816 in all three. D5-C sleep
confirmed, not merely inferred from stationary rendering.

D6-A owner confirmed A7 refinements; CI 48486854629 passed. Subsequent
scope regression reproduced by owner in both pull and native delivery:
keyboard input ceases after showing Output oscilloscope with Pattern grid.
Root cause in source: OutputScopeDockHost.RebuildLayout cleared/re-added
all children, detaching the document and active editor. Pattern detach
ends history and removes preview subscriptions; A7 guards then reject
stale input as designed. Keep document permanently attached to dock host,
rebuild only auxiliary children and tracks; reset both grid coordinates
on each transition. Do not relax the A7 stale-session invariant. Add
headless attached Pattern regression exercising all edges, note entry,
navigation and undo/redo. QML tooltip warning may be related to detach;
not independently established. Desktop scope toggle/redock/close and
keyboard regression qualification outstanding.

### D6-B: final integration review

D6-A1–A7 and S1–S6 owner qualified on Linux; D5-C CSV directly confirms
producer sleep. Legacy pull and fixed native queue smoke suites not yet
explicitly reported complete, although the scope defect was reproduced
in both pull and default modes. Other-platform physical acceptance remains
unverified. No claims of authoritative hardware underrun measurement.
Review found a narrow idle-threshold/temporary-pause race: if the native
threshold crosses immediately before a scope suspends consumption, the
controller could mark idle pause attempted without revoking requested
running because IsRunning was false. In attached-idle delivery, always
issue idempotent Stop at the accepted threshold; it invalidates any pending
scope resume. Legacy pull unchanged. Fake session regression models this
ordering; no requirement to reproduce a scheduling race manually. Clarify
replaceable source ownership/acknowledgment and idle signal contracts.

Remaining limits: native PCM is irrevocable; overlapping retirement
sources are summed without normalization and can clip under pathological
load; a 100 ms emergency cooperative cancellation may abandon an outgoing
waveform at a render boundary; device-rate/period negotiation is backend
specific; no hard realtime guarantee under arbitrary GC/CPU stalls. Do not
conflate native queue occupancy with hardware xrun measurements. Keep
legacy mode as explicit diagnostic fallback for this PR. Offline render
path unchanged. The current mitigation is qualified on owner's device,
not a blanket promise across all platforms. Further platform acceptance
and supported-load measurement remain open.

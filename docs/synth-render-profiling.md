# Profiling Synth graph CPU cost

PR #12's PCM producer has two separate problems to measure: deadline
scheduling/underruns at the buffered device boundary and the actual
single-threaded work needed to render Synth voices. The first belongs
to the existing paced callback regression in
`Heresy.Tests.Playback`. For the second, use the diagnostic
`SynthPairedRenderProfileTests` in `Heresy.Tests.Render`.

## What the paired test controls

The test compiles independent Synth sounds and creates four independent
voices per arm, each with 64 running Multi constituents. It warms up both
arms, then renders the same 48-kHz PCM frames in alternating A/B,
B/A order for seven rounds (or a larger explicit local count). Each
arm uses its own persistent DSP state and exactly the same frame
boundaries and seed identities. Every paired PCM buffer is compared
**exactly**; this is a correctness invariant, not a timing assertion.

Three comparisons run in one process:

- Sine versus the *same* Sine graph: a control for scheduling/order
  and host noise; a ratio away from 1 shows the experiment is not
  completely isolated.
- One unmodulated Sine oscillator versus that oscillator followed
  by a Constant(1) and an identity Multiply operator.
- The equivalent Square waveform comparison. Its cheaper native
  waveform helps expose general node-dispatch overhead.

In the latter comparisons both arms produce the same PCM, but the
reference has **one additional authored graph node and the Operator**.
Consequently, B/A is a *graph complexity comparison*, **not** the
measured speedup of the fast-path optimization in isolation. For an
exact optimization A/B, build a separately versioned generic renderer
with identical graph structure or add a well-reviewed profiling-only
control, avoiding any new per-sample production overhead or global
state.

The report records median microseconds per output frame for each arm,
median paired ratio, the range of individual paired ratios, actual
runtime/OS/logical CPU count and rendering-thread managed allocations.
It does not measure thread-specific CPU cycles, cache misses or
allocation sizes elsewhere in the audio pipeline. There are **no**
hardware-dependent timing thresholds or underrun assertions.

## Reproduce the timing comparison

Build in Release, then run the one test fixture directly:

```sh
dotnet test Heresy.Tests.Render/Heresy.Tests.Render.csproj \
  --configuration Release \
  --filter FullyQualifiedName~SynthPairedRenderProfileTests \
  --logger 'console;verbosity=detailed'
```

For longer recordings on Linux/macOS:

```sh
HERESY_SYNTH_PROFILE_ROUNDS=200 dotnet test \
  Heresy.Tests.Render/Heresy.Tests.Render.csproj \
  -c Release --filter FullyQualifiedName~SynthPairedRenderProfileTests \
  --logger 'console;verbosity=detailed'
```

For Windows PowerShell:

```powershell
$env:HERESY_SYNTH_PROFILE_ROUNDS = '200'
dotnet test Heresy.Tests.Render/Heresy.Tests.Render.csproj -c Release --filter FullyQualifiedName~SynthPairedRenderProfileTests --logger 'console;verbosity=detailed'
Remove-Item Env:HERESY_SYNTH_PROFILE_ROUNDS
```

The environment variable is deliberately limited to 7–512 rounds;
unset it for the short CI default. Run at least two independent
local trials when interpreting small differences, and keep the
same .NET version, architecture, sample count and power/CPU
governor when comparing revisions. Do not co-run the paced realtime
stress test during controlled timing.

## Capture CPU samples, separately from timing runs

On Linux with `perf` installed and suitable performance-event
permissions, prefer an independent Release run long enough for a
call-stack sample profile:

```sh
dotnet build Heresy.Tests.Render/Heresy.Tests.Render.csproj -c Release
HERESY_SYNTH_PROFILE_ROUNDS=200 \
DOTNET_PerfMapEnabled=3 DOTNET_EnableWriteXorExecute=0 \
  perf record --no-buildid-mmap -e cycles:u -F 99 \
  --call-graph dwarf -o heresy-synth.perf.data \
  -- dotnet test Heresy.Tests.Render/Heresy.Tests.Render.csproj \
  -c Release --no-build \
  --filter FullyQualifiedName~SynthPairedRenderProfileTests
perf --no-pager report -i heresy-synth.perf.data \
  --stdio --stdio-color=never --no-children -g none --sort symbol \
  > heresy-synth-report.txt
```

This example captures userspace cycles and uses textual .NET JIT
perf maps. On Ubuntu 26.04/.NET 10, the default JIT double mapping
was observed to leave samples as `memfd:doublemapper (deleted)`
hex addresses; the **profiling-only** `DOTNET_EnableWriteXorExecute=0`
environment setting, combined with `DOTNET_PerfMapEnabled=3`,
resolved Heresy's actual method names. Disabling the JIT's W^X
memory-protection mode is not recommended for regular application
execution or benchmark throughput comparisons. It is used here
only to resolve CPU hotspots in a temporary diagnostic subprocess.

On machines reporting `perf_event_paranoid=4`, unprivileged perf
sampling can be blocked. With permission to administer the machine,
temporarily setting `sudo sysctl -w kernel.perf_event_paranoid=2`
may permit this userspace-only run; first record the original value
from `/proc/sys/kernel/perf_event_paranoid` and **restore it immediately
after recording**. This sysctl affects the entire host while changed.
Do not make a permanent system-wide relaxation merely to run these
tests.

`--no-buildid-mmap` suppresses a Linux-kernel build-ID warning on
affected systems. `--no-pager` and `--stdio-color=never` produce
plain-text reports, avoiding terminal escape sequences in `less`.
The flat report (`-g none`) prioritizes exclusive hotspots;
drop `-g none` for caller-stack detail. JIT helper inlining
means that exclusive samples attributed to a managed method may
also represent inlined callees. Keep instrumentation and timing
measurements separate.

For Windows, run the longer test in one terminal and attach a
CPU sampling profiler to the **actual testhost process** (not the
parent `dotnet test` launcher). `dotnet-trace ps` can enumerate
diagnostic processes, and `dotnet-trace collect --process-id <PID>
--profile cpu-sampling` can sample a selected testhost. Open the
trace in a suitable trace viewer. Since sampling introduces its own
overhead, do not report profiled elapsed times as an uninstrumented
throughput measurement.

Inspect inclusive and exclusive samples under
`FmSynthSound.EvaluateFrame`, `EvaluateOscillator`,
`FmOscillatorWaveformEvaluator.EvaluateNormalized`,
`EvaluateMulti`, `RenderMultiChildFrame`,
`GetBaseEndFrameExclusive`, `GetEndFrameExclusive`,
`PitchTrajectory.GetMultiplier` and
`Spatializer.CalculateGain`. If a method is inlined, look at its
caller/assembly mapping rather than concluding it costs zero.
Classify every result by waveform type and rendered constituent count.

## Isolate the graph shape before interpreting method percentages

The ordinary paired test runs three comparisons in one NUnit
testhost. A flat `perf` report of that process mixes direct Sine,
Sine with identity Multiply, and Square with identity Multiply.
It cannot tell which path owns the sampled calls.

To isolate **one shape per test process**, set
`HERESY_SYNTH_PROFILE_CASE` to one of:

- `sine-direct`: single-oscillator Sine children, no Operator.
- `sine-generic`: equivalent Sine children followed by Constant(1)
  and identity Multiply.
- `square-direct`: single-oscillator Square children.
- `square-generic`: equivalent Square children with identity Multiply.

An unset selector retains the complete ordinary paired PCM test and
all of its exact-output assertions. A nonempty unrecognized selector
fails immediately rather than silently profiling the wrong case.
The isolated mode warms a single graph/voice set and renders its
sequential blocks; its printed duration is diagnostic, not a CI
performance threshold. The same test-filter command selects the
fixture in both modes.

**After checking out the desired PR commit**, build its Release testhost:

```sh
dotnet build Heresy.Tests.Render/Heresy.Tests.Render.csproj -c Release
```

Then, for a Linux userspace-only CPU profile of each case (after
restoring any host `perf_event_paranoid` changes you no longer need):

```sh
mkdir -p synth-perf
for shape in sine-direct sine-generic square-direct square-generic; do
  HERESY_SYNTH_PROFILE_CASE="$shape" \
  HERESY_SYNTH_PROFILE_ROUNDS=512 \
  DOTNET_PerfMapEnabled=3 \
  DOTNET_EnableWriteXorExecute=0 \
    perf record --no-buildid-mmap -e cycles:u -F 99 \
      --call-graph dwarf -o "synth-perf/$shape.perf.data" \
      -- dotnet test Heresy.Tests.Render/Heresy.Tests.Render.csproj \
      -c Release --no-build \
      --filter FullyQualifiedName~SynthPairedRenderProfileTests

  perf --no-pager report -i "synth-perf/$shape.perf.data" \
    --stdio --stdio-color=never --no-children -g none \
    --sort symbol > "synth-perf/$shape.txt"
done
```

The loop yields four separately symbolized profiles, one from each
NUnit testhost invocation. Do **not** regard their percentages as
absolute cycle counts or compare report totals without considering
the `perf` sample count and the duration of the measured phase.
The profiler records startup, JIT, and test work too, although the
long single-case render should dominate. Sampling and diagnostic
JIT mapping differ from uninstrumented performance conditions.

First compare `GetBaseEndFrameExclusive`,
`RenderMultiChildFrame`, `EvaluateOscillator`, and
`EvaluateOperator` in the **Sine direct** vs **Sine generic**
reports. If most end-check samples belong to the generic reference,
that explains the surprising overall movement when optimization
made direct oscillator children cheaper. Then check Square's two
graphs to separate waveform expense from lifecycle dispatch.
Only if a path still needs explanation should you next inspect its
individual instructions with `perf annotate`. Do not add a
generalized lifetime shortcut solely on the mixed-workload samples.

## Repeated long-form JIT instruction samples

The first per-shape Linux profiles on a Ryzen 7 7840HS attributed
`GetBaseEndFrameExclusive` to **34.19%** of exclusive samples for
`sine-direct`, **31.78%** for `square-direct`, but only 1.98%
and 2.53% for the generic identity-Multiply shapes. The first
`sine-direct` JIT annotation placed about **600 samples** in
`GetBaseEndFrameExclusive`, of which 60.16% were attributed to a
nullable stack copy and 32.84% to two nearby conditional tests.
The other graph-traversal instructions had no samples. This
corresponds to the method's *held/no-Source early return*, rather
than traversing the graph. However, sampled instruction pointers
can skid and correlated CPU samples are not independent
observations; these percentages are not actual per-instruction
cycle accounting.

To increase sample yield and test reproducibility, the opt-in
**isolated** mode now allows up to **65,536 rounds**. Normal
paired exact-PCM tests keep their **512-round cap** and default
seven-round CI workload. The isolated mode still uses one shape
per process, persistent voice state and the same waveform graph;
it neither asserts an execution-time threshold nor changes the
production renderer.

Use the **same JIT dump settings** that already produced usable
annotation on this laptop, and keep the sampling rate at 499 Hz.
Start with one 8,192-round `sine-direct` calibration:

```sh
mkdir -p synth-perf/long

HERESY_SYNTH_PROFILE_CASE=sine-direct \
HERESY_SYNTH_PROFILE_ROUNDS=8192 \
DOTNET_PerfMapEnabled=2 \
DOTNET_PerfMapStubGranularity=4 \
DOTNET_EnableWriteXorExecute=0 \
perf record -k mono --no-buildid-mmap -e cycles:u -F 499 \
  --call-graph dwarf \
  -o synth-perf/long/sine-direct-calibration.perf.data \
  -- dotnet test Heresy.Tests.Render/Heresy.Tests.Render.csproj \
  -c Release --no-build \
  --filter FullyQualifiedName~SynthPairedRenderProfileTests

perf inject --jit \
  -i synth-perf/long/sine-direct-calibration.perf.data \
  -o synth-perf/long/sine-direct-calibration-injected.perf.data

perf --no-pager annotate \
  -i synth-perf/long/sine-direct-calibration-injected.perf.data \
  --stdio --stdio-color=never --no-source --percent-limit=1 \
  > synth-perf/long/sine-direct-calibration-annotate.txt
```

Inspect the `GetBaseEndFrameExclusive` annotation's
`(N samples, percent: local period)` header. The earlier
512-round run had about 600 samples *in that method*; 8,192
rounds may produce several thousand samples, though startup,
tiering, profiler overhead and differing CPU load prevent
reliable linear scaling. If fewer than approximately 5,000
samples land in the method, increase the isolated rounds to
16,384 or 32,768 for subsequent recordings (not `-F`).
If the count is at least roughly 5,000, keep **8,192 rounds**
for the repeated comparison.

Next, capture **three fresh, independent testhost recordings**
of both `sine-direct` and `sine-generic`, using distinct
`*.perf.data` outputs, identical rounds/sampling rate, and
the same JIT settings. Collect a flat `perf report` and
`perf annotate` for each run with the commands above, replacing
the output basename. Compare the independent within-method
hot-instruction proportions before pooling counts; the generic
recordings also show whether its short lifetime path receives
samples. An optional third independent `square-direct`
set can test whether the pattern is waveform-dependent,
but Sine is the first priority.

Aiming for 5,000–10,000 per-method samples per run is a
pragmatic first target, not a statistical guarantee. Additional
samples reduce random uncertainty but **do not correct**
nonrepresentative workloads, instruction-pointer skid, JIT
tier transitions, or inlining differences. Therefore record
`perf` capture sample counts, the per-method annotation counts,
and each diagnostic `Isolated Synth renderer:` timing line.
Only consider a larger 50,000–60,000 sample study if the
independent runs disagree or instruction-level distinction
materially affects a proposed optimization.

## Before/after throughput for the held single-oscillator lifetime bypass

The first **independent, longer** `sine-direct` JIT recordings (one
8,192-round calibration plus two replicated runs) consistently attributed
most direct-graph samples to the early-return path of
`GetBaseEndFrameExclusive`; the corresponding identity-Multiply graph
attributed only approximately 3% there. In the direct runs,
roughly 93–95% of samples local to the method landed on the three
instructions implementing the nullable Note Off value copy and nearby
branches. Repeated attribution is useful for finding a redundant call,
**not** accurate per-instruction cycle cost accounting: skid and
different machine code can move samples among adjacent instructions.

The implementation now bypasses `GetBaseEndFrameExclusive` in
`RenderMultiChildFrame` **only** for a single-oscillator child with no
`NoteOffTime`, where the skipped function deterministically returns
`null` and changes no state. This is a correctness-preserving
hypothesis about overhead, **not** a measured performance result.
Released children, inherited release extensions, Source/Filter/Operator
graphs, spatialization and discontinuous replay retain the existing
semantics. The exact PCM suite now explicitly crosses held frames,
a nonsequential frame gap, a compatible live revision, Note Off,
and the downstream-envelope release boundary.

Measure actual benefit with two separately built copies of **the same
8,192-round Sine-direct isolated benchmark**, one on the prior commit
`792cea4` and the other on the new PR head. For example, from the
current checkout root:

```sh
git worktree add --detach ../Heresy-profile-before 792cea4
dotnet build Heresy.Tests.Render/Heresy.Tests.Render.csproj -c Release
(cd ../Heresy-profile-before &&
  dotnet build Heresy.Tests.Render/Heresy.Tests.Render.csproj -c Release)
mkdir -p synth-perf/ab

i=0
for variant in before after after before before after after before; do
  i=$((i + 1))
  case "$variant" in
    before) root="../Heresy-profile-before" ;;
    after) root="." ;;
  esac
  echo "=== run $i: $variant ==="
  (cd "$root" &&
    env -u DOTNET_PerfMapEnabled -u DOTNET_PerfMapStubGranularity \
        -u DOTNET_EnableWriteXorExecute \
      HERESY_SYNTH_PROFILE_CASE=sine-direct \
      HERESY_SYNTH_PROFILE_ROUNDS=8192 \
      dotnet test Heresy.Tests.Render/Heresy.Tests.Render.csproj \
        -c Release --no-build \
        --filter FullyQualifiedName~SynthPairedRenderProfileTests \
        --logger 'console;verbosity=detailed') \
    2>&1 | tee "synth-perf/ab/$i-$variant.log" \
    | grep -E 'Isolated Synth renderer:|Failed:'
done
```

Run without `perf` or the profiling-only JIT memory flags, and avoid
unrelated heavy work during the comparison. The alternating
`before/after` ordering dampens drift, but thermal behavior,
scheduling, CPU frequency, per-run tier transitions and JIT
optimizations still affect timing. Each test logs
`us/output frame` and zero expected managed rendering-thread
allocations; compare medians and run-to-run ranges, not one isolated
measurement or cross-host CI timings. Do not convert these numbers
into portable pass/fail thresholds. Remove the temporary worktree
with `git worktree remove ../Heresy-profile-before` after recording.

## Result of the controlled lifetime-bypass comparison

The user's actual Ryzen 7 7840HS, Ubuntu 26.04, .NET 10.0.14
**uninstrumented** alternating Sine-direct A/B experiment
contradicted the expectation of a substantial speedup despite the
prechange `GetBaseEndFrameExclusive` method's roughly 63–70%
CPU sample attribution. Before times were
`10.742, 10.670, 10.644, 10.776` µs/output frame;
after times were `10.715, 10.708, 10.642, 10.865`.
Median **before 10.706**, **after 10.7115** µs/frame,
a +0.0055 µs/frame (roughly **+0.05%**) difference, well
within the observed run-to-run variation. Every recorded run
allocated **zero rendering-thread bytes** and printed the
identical PCM probe `-419683.9955374971`. This is
**no measurable speed improvement**, not evidence of a
small definite regression. The probe is not an exact-PCM
comparison of every rendered frame; the unit tests are.

Do **not** interpret the dramatic percentage in the previous
prechange instruction-level reports as a proportional runtime
cost. Independent perf repetitions showed reproducible
attribution, but that alone neither determines causal
instruction costs nor predicts an optimization's benefit.

The next optional experiment is **one fresh after-build**
per-shape `sine-direct` sampling run. Ensure that the PR-head
Release assembly was rebuilt and record the selected SHA.
Re-use the same 8,192-round, 499 Hz JIT-dump command above,
then check whether `GetBaseEndFrameExclusive` vanishes from
the flat method profile. If it does, the call was skipped but
its sampled share was a misleading performance predictor.
If it remains large, check the actual binaries, alternative
callers, and JIT attribution before drawing conclusions.
Do not increase sampling frequency or broaden lifecycle
shortcuts without this check.

## Follow-up: the bypass moves exclusive samples to its caller

After a confirmed clean Release build of PR head `5f20f3d`,
the user captured **12,622** `sine-direct` CPU samples with
the same isolated 8,192-round, 499 Hz Linux JIT-perf settings.
`GetBaseEndFrameExclusive` no longer appeared in the selected
flat symbol matches; `RenderMultiChildFrame` accounted for
**78.88%** of exclusive samples (versus roughly 6–7% before
the bypass). `EvaluateMulti` had 4.12% and
`EvaluateOscillator` 3.27%. The test reported
**10.901 µs/output frame with perf attached**, zero
render-thread managed allocations and the identical PCM
probe. Do **not** compare that profiled time against the
earlier **uninstrumented** A/B medians.

The earlier uninstrumented before/after median times,
**10.706** and **10.7115 µs/output frame**, were
effectively identical despite the large shift in reported
exclusive method samples. This strongly establishes that
`perf`'s sample attribution to the eliminated callee
was not equivalent to removable elapsed CPU time.
Potential explanation: JIT code location changes or
instruction sampling skid, but neither is yet proven.

No additional `perf record` pass is needed for the
next inspection. Annotate the existing after-bypass
injected file to find out which instructions of
`RenderMultiChildFrame` receive most samples:

```sh
perf --no-pager annotate \
  -i synth-perf/after-bypass-injected.perf.data \
  --stdio --stdio-color=never --no-source \
  --percent-limit=1 \
  > synth-perf/after-bypass-annotate.txt
sed -n '1,130p' synth-perf/after-bypass-annotate.txt
```

As before, an instruction pointer can represent delayed
retirement or skid rather than the actual instruction
that consumed all the attributed cycles. Do not make
a second optimization based only on this annotation.

## Direct Note Off presence accessor experiment

The annotated post-bypass `RenderMultiChildFrame` profile contains
9,641 method-local samples, **59.30%** attributed to a
`vmovups` store of the 16-byte nullable `TimeSpan?` and
**35.35%** to the neighboring `HasValue` comparison/branch.
These reproduce the hot instruction sequence previously seen
inside `GetBaseEndFrameExclusive`: the old one-line bypass
relocated the same nullable check into its caller, explaining
why a large JIT symbol-attribution shift produced **no
measurable uninstrumented speedup**. The instruction percentages
do **not** prove these instructions themselves consume
94.65% of execution time.

The new, deliberately narrow experiment adds an **internal**
`SoundState.HasNoteOffTime => _noteOffTime.HasValue` property.
`RenderMultiChildFrame` now uses `!child.HasNoteOffTime`
rather than `child.NoteOffTime is null` for the
single-oscillator held-child bypass. Its private nullable
field, public value getter/setter and lifecycle semantics
remain unchanged; it stores **no extra Boolean**.
An inlined accessor might allow the JIT to test the flag
in place rather than copy a whole 16-byte nullable to stack.
This is a hypothesis to verify, not a promised speedup.
Other `NoteOffTime` call sites have not been changed.

**First**, compare the old checked-nullable bypass commit
`a925705` against the new PR head using the **same**
uninstrumented 8,192-round `sine-direct` workload:

```sh
git worktree add --detach ../Heresy-noteoff-before a925705
dotnet build Heresy.Tests.Render/Heresy.Tests.Render.csproj -c Release
(cd ../Heresy-noteoff-before &&
  dotnet build Heresy.Tests.Render/Heresy.Tests.Render.csproj -c Release)
mkdir -p synth-perf/noteoff-ab

i=0
for variant in before after after before before after after before; do
  i=$((i + 1))
  case "$variant" in
    before) root="../Heresy-noteoff-before" ;;
    after) root="." ;;
  esac
  echo "=== run $i: $variant ==="
  (cd "$root" &&
    env -u DOTNET_PerfMapEnabled -u DOTNET_PerfMapStubGranularity \
        -u DOTNET_EnableWriteXorExecute \
      HERESY_SYNTH_PROFILE_CASE=sine-direct \
      HERESY_SYNTH_PROFILE_ROUNDS=8192 \
      dotnet test Heresy.Tests.Render/Heresy.Tests.Render.csproj \
        -c Release --no-build \
        --filter FullyQualifiedName~SynthPairedRenderProfileTests \
        --logger 'console;verbosity=detailed') \
      2>&1 | tee "synth-perf/noteoff-ab/$i-$variant.log" \
      | grep -E 'Isolated Synth renderer:|Failed:'
done
```

No `perf` overhead should contaminate throughput measurements.
Keep independent baseline and candidate Release binaries;
check all runs report `rounds=8192`, zero managed
render-thread allocations and matching PCM probes.

**Second**, use a fresh **after-only** JIT-symbolized
8,192-round perf recording with the established 499 Hz
settings, to see whether the generated code removes
`vmovups`:

```sh
mkdir -p synth-perf/noteoff-ab
HERESY_SYNTH_PROFILE_CASE=sine-direct \
HERESY_SYNTH_PROFILE_ROUNDS=8192 \
DOTNET_PerfMapEnabled=2 \
DOTNET_PerfMapStubGranularity=4 \
DOTNET_EnableWriteXorExecute=0 \
perf record -k mono --no-buildid-mmap -e cycles:u -F 499 \
  --call-graph dwarf \
  -o synth-perf/noteoff-ab/after-perf.data \
  -- dotnet test Heresy.Tests.Render/Heresy.Tests.Render.csproj \
    -c Release --no-build \
    --filter FullyQualifiedName~SynthPairedRenderProfileTests

perf inject --jit -i synth-perf/noteoff-ab/after-perf.data \
  -o synth-perf/noteoff-ab/after-injected.perf.data
perf --no-pager annotate \
  -i synth-perf/noteoff-ab/after-injected.perf.data \
  --stdio --stdio-color=never --no-source --percent-limit=1 \
  > synth-perf/noteoff-ab/after-annotate.txt
perf --no-pager report -i synth-perf/noteoff-ab/after-injected.perf.data \
  --stdio --stdio-color=never --no-children -g none --sort symbol \
  > synth-perf/noteoff-ab/after-report.txt
```

Inspect the `RenderMultiChildFrame[OptimizedTier1]`
annotation to verify direct flag access and compare the
hot-method samples with the previous run. A lower sampled
percentage without lower uninstrumented duration is **not**
a verified optimization.

The processor advertises `ibs_op` and `ibs_fetch`
in `perf list`; if ordinary instruction attribution
remains puzzling, an AMD IBS-based recording may provide
more precise sampling. This is optional and separate from
the throughput experiment, since ISA-level attribution
alone does not prove an end-to-end speedup.

## Interpretation and remaining acceptance

A strongly consistent paired B/A difference above the same-vs-same
control's noise establishes an interesting cost difference between
the two graph shapes on that host. It does not prove which exact
instruction accounts for the difference. In particular, additional
Operator dispatch, a second compiled node and audio-value routing
all contribute to the generic reference's overhead.

Do not derive a maximum supported number of realtime voices from
single-thread throughput alone. The device ring, GUI, FIR/Multi worker,
OS scheduling, release tails and other application activity also
consume resources. Physical listening/device callback tests are
still necessary, as are complete non-structural live-parameter
migrations and pending crossfade behavior.

Record observations in `docs/synth-live-parameter-plan.md`. Keep
PR #12 draft and the all-properties Synth TODO open.

## Recursive Source / Instrument producer profile — issue #97 (P0)

Owner's #93 observation: Synth -> Script Instrument -> Oscillator/Multi
x7, with a long Volume release and an outer PingPong multiplier, exceeds
the frame-processing budget at three concurrent notes. P0 uses the actual
live request factory with audition headroom, at 48 kHz mono, 256-frame
blocks (5.333 ms nominal budget), 1/2/3 simultaneously held notes. The
fixture is a controlled approximation, not the exact original song:
seven detuned 220 Hz saws, random phase disabled, gain compensated;
Script Instrument Volume sustains at 0.92 from 37 ms and releases over
12 seconds; the Multiply arm also uses a 150 ms PingPong envelope with
a long release. Compare five shapes:

- multi: direct inner Synth
- instrument: direct Script Instrument selecting inner Synth
- synth-source: outer Source directly selecting inner Synth
- instrument-source: outer Source selecting Script Instrument
- multiply: outer Source multiplied by the PingPong envelope

The bare Synth controls have no release tail. The Instrument arms also
receive actual queued Off commands and measure the continuing release
after the first Off block. Each case has independent document, session
and warm-up. This is a single-thread unpaced PCM producer measurement,
not device underrun/jitter evidence. Report median, p95, max, mean
microseconds per output frame, count over nominal budget, managed bytes
on producer thread, peak PCM, runtime and host configuration. Assert
finite non-silent PCM; no timing thresholds. No renderer changes.

Run the full matrix on the target desktop after Release build:

```sh
dotnet test Heresy.Tests.Playback/Heresy.Tests.Playback.csproj -c Release \
  --filter FullyQualifiedName~RecursiveSynthProducerProfileTests \
  --logger 'console;verbosity=normal' | tee recursive-synth-profile.txt
```

Default 12 measured blocks per phase; for a longer uninstrumented run
set HERESY_RECURSIVE_PROFILE_BLOCKS=128 (max 512). Optional
HERESY_RECURSIVE_PROFILE_CASE selects one of the five names,
HERESY_RECURSIVE_PROFILE_NOTES=1/2/3 selects note count, and
HERESY_RECURSIVE_PROFILE_PHASE=held/release selects reported phase.
For sampling, isolate one shape, use 512 blocks, and follow the JIT
perf-map instructions above with the Playback test project/filter.
Release-only still warms up the held history. Keep perf sampling
separate from uninstrumented timing. No conclusions about a bottleneck
until measurements; compare nested Source Render/end queries and
lifetime propagation against direct Multi. Subsequent PCM correctness
and device qualification remain required.

### P0-A target desktop baseline (2026-12-05)

Owner supplied recursive-synth-profile.txt: .NET 10.0.15, Ubuntu
26.04, 16 logical CPUs, 48 kHz mono, 256-frame blocks, warmup 16,
128 measured blocks per phase. All 24 cases passed; CI at
5da85a3466a4 also passed (47539151632). Median ms/block:

| Shape | Held 1 | Held 2 | Held 3 | Release 1 | Release 2 | Release 3 |
|---|---:|---:|---:|---:|---:|---:|
| multi | 1.066 | .284 | .420 | — | — | — |
| instrument | 1.064 | .291 | .442 | 2.297 | .336 | .485 |
| synth-source | .269 | .442 | .674 | — | — | — |
| instrument-source | .200 | .309 | .465 | .475 | .581 | .891 |
| multiply | .253 | .499 | .613 | .531 | .723 | 1.054 |

Full three-note held/release p95 .625/1.091 ms, max .799/2.574 ms,
zero blocks over 5.333 ms in either case. The original desktop
overload is NOT reproduced. Three individual missed nominal budgets
in 3072 measured blocks: one-note instrument held and release,
two-note multiply release. Not evidence of actual underruns.
Initial one-note direct Multi/Instrument much slower than later
two/three-note cases; strongly suspect tiered JIT/warm-up, not
proven. All measured cases report about 1.9 MB / 128 blocks
(~14.8–14.9 KB/block), with small systematic note-count variation,
not isolated recursive DSP allocation evidence. The old per-sample
NUnit constraint and message were outside measured Render delta
but could create significant garbage and disturb timing.

P0-B: add configurable warm-up, idle live-session control, first/last
half timing, allocation per block, and nonallocating successful PCM
validation scan outside Render. No production modifications. Repeat
with warmed histories and check whether shared transport allocation
persists without notes. Run a fresh physical comparison with original
song/settings, actual concurrent held vs releasing voices and
audio underrun/status diagnostics before choosing optimization.
Record whether phase randomization was enabled, output sample rate,
speaker layout, buffer, and whether problem depends on editing or
cold/warm audition. Benchmark uses randomized phase off; original supersaw settings
not known. Do not treat the benchmark as a realtime-device guarantee.

```sh
HERESY_RECURSIVE_PROFILE_WARMUP=256 HERESY_RECURSIVE_PROFILE_BLOCKS=128 \
dotnet test Heresy.Tests.Playback/Heresy.Tests.Playback.csproj -c Release \
  --filter FullyQualifiedName~RecursiveSynthProducerProfileTests \
  --logger 'console;verbosity=normal' | tee recursive-synth-profile-warm.txt
```

### P0-B / P0-C results and P1 focused diagnostics (2026-12-05)

P0-B HEAD 1ce06a619eb6 passed CI 47540003141. Owner supplied
recursive-synth-profile-warm.txt (.NET 10.0.15, Ubuntu 26.04,
16 logical CPUs, 256-frame/48 kHz mono, 256 held warm-up blocks,
128 measured blocks). All 25 cases (including idle) passed.

| Shape | Held 1 | Held 2 | Held 3 | Release 1 | Release 2 | Release 3 |
|---|---:|---:|---:|---:|---:|---:|
| multi | .197 | .243 | .368 | — | — | — |
| instrument | .185 | .302 | .472 | 1.448 | 2.532 | .519 |
| synth-source | .320 | .400 | .627 | — | — | — |
| instrument-source | .254 | .437 | .405 | 1.854 | 3.522 | .920 |
| multiply | .273 | .528 | .590 | 1.601 | 3.670 | 1.164 |

Idle median .046 ms, 14768 bytes/block, nearly identical to all
active allocation measurements (~14736–14881 bytes/block).
Allocation largely shared, not explained by graph complexity.
Full graph Release/held ratios 5.86, 6.95 and 1.97; three-note
Release is much faster than two-note Release, likewise direct
Instrument Release .519 vs 2.532. Separate Release-specific
tiered JIT/PGO remains a strong hypothesis, not a measured cause.
Full three-note Release p95 1.203 ms, max 1.303, 0/128 missed
nominal budget. Owner's actual editor retest: three held notes now
fit, but releasing them causes a flood of audio underruns; five held
notes fit and sixth incurs ~30 underruns/sec. Unknown actual sample
rate, speaker layout, device/producer quantum and random phase.
Unpaced 1–3 note benchmark does not reproduce the full device load.

P1 source audit: FmSynthSound.RenderMultiChildFrame computes the
single oscillator's release end during each released constituent
frame. RenderMultiConstituent immediately calls GetEndFrameExclusive
again for that same child; GetBaseEndFrameExclusive traverses
HasSustainRelease before its single-oscillator release branch and
converts the Off timestamp again. Each constituent also reprojects
the parent Off coordinate and inherited end. These are plausible
hotspots, not yet attributed CPU samples. Preserve inherited release
age, random phase offsets, live transitions, exact exclusive EOF and
no per-sample allocations. Inspect held and released call stacks
before broad caching or reordering lifecycle checks.

P1 measurement-only harness: optional 1–8 note counts, random phase
switch, separately timed first Off block, early Release and optional
steady Release after additional warm-up. Default matrix remains
1–3 notes (with Off-boundary diagnostics). 1024 max extra release
warm-up plus two 512-block measurements stays inside the authored
~12 s release at 48 kHz. Keep the warmed and early observations
separate. Use separate processes and disable tiering to distinguish
JIT changes from DSP work (diagnostic only; not production setting).
Build once, then:

```sh
dotnet build Heresy.Tests.Playback/Heresy.Tests.Playback.csproj -c Release
for n in 3 5 6; do
  DOTNET_TieredCompilation=0 HERESY_RECURSIVE_PROFILE_NOTES=$n \
    HERESY_RECURSIVE_PROFILE_WARMUP=256 \
    HERESY_RECURSIVE_PROFILE_BLOCKS=128 \
    HERESY_RECURSIVE_PROFILE_RELEASE_WARMUP=256 \
    HERESY_RECURSIVE_PROFILE_CASE=multiply \
    dotnet test Heresy.Tests.Playback/Heresy.Tests.Playback.csproj \
      -c Release --no-build --filter FullyQualifiedName~RecursiveSynthProducerProfileTests \
      --logger 'console;verbosity=normal'
done | tee recursive-synth-profile-fixed-jit.txt
```

Repeat with default tiering if needed; optional random phase 1
reproduces phase offsets. For isolated CPU samples use the earlier
perf/JIT map instructions, select multiply or instrument, 3 notes,
and HERESY_RECURSIVE_PROFILE_PHASE=release; use 512 blocks and 512
release warm-up to emphasize releasing work. The process still
renders held history, so inspect caller stacks and compare a separate
held-only run rather than calling the whole trace release-only.
No production changes in this slice.

### P1a — traversal locality / allocation experiment

P1 diagnostic HEAD 789d4e1fabec passed CI 47541538026.
Idle 14,768 bytes/block is consistent with the .NET 10.0.15
SortedDictionary enumeration of empty global Volume slides per
sample (32-byte Stack + 24-byte zero-length array = 14,336 bytes
per 256 samples, ~97% of idle total). This is a source-based
attribution pending before/after allocation measurement.

Owner prefers dense ordered arrays over a threaded AVL because
read frequency and cache locality dominate structural costs.
Pattern defaults to 8 channels, no positive-count upper cap;
flattened owners and virtual generations may coexist. Typical sizes
are not measured. Begin with parallel sorted key/value arrays
and binary search, overlapping copies, retained capacity, cleared
removed references. No mutation while span is live. Reserve 8
global-slide entries initially; expand on structural events only.
Use existing default tuple ordering. Only global Volume slides
migrated, not other six SortedDictionary maps. Diagnostic snapshot
exposes seven cardinalities on producer thread, sampled outside
timing by profile; maxima at measured block ends only, not exact
intra-block or whole-song high water. No default UI polling or
per-sample instrumentation. Full application workloads still need
measurement.

Randomized differential tests (both comparator directions), reserved
steady-state read/mutation zero-allocation tests, and idle allocation
scaling regression. Overall zero allocation remains a goal; the
idle regression rejects sample-count-proportional allocation, not
every block-level allocation. Existing Wxx/tempo/PCM tests unchanged.

Opt-in comparative traversal and random remove/reinsert roundtrips
at 0/8/32/64/128/256/1024/4096 entries; alternate arm order, five
rounds, warm identical paths, median ns/pass and max bytes/pass.
SortedList uses indexed Values; all arms verify the same checksum.
No timing threshold in CI. Run:

```sh
DOTNET_TieredCompilation=0 dotnet test Heresy.Tests.Render/Heresy.Tests.Render.csproj -c Release \
  --filter FullyQualifiedName~OrderedArrayMapProfileTests.CompareTraversalAndMutation \
  --logger 'console;verbosity=normal' | tee ordered-array-map-profile.txt
```

Repeat the original warmed producer matrix (P0-B), compare idle and
active allocations, plus sampled collection maxima. P1 fixed-JIT
release capacity investigation remains separate. No chunked map or
further migrations until representative measurements warrant them.

### P1a result / P1b channel maps (2026-12-05)

CI 47543619254 SUCCESS on 174a6db53dac. Owner supplied
recursive-synth-profile-array-map(1).txt and ordered-array-map-profile(1).txt.
Idle exactly 432 B/block (before 14768; delta 14336 = 256*56),
median .011 ms (before .046). Direct 1–3-note and recursive
steady measurements ~400–528 B/block; first Off may allocate
more (event processing distinct from steady rendering).
All measured shapes retain nonzero finite PCM, idle zero.
Prior warm profile three-note Multiply held/release .590/1.164 ms;
after .572/1.040 ms, different runs with tiering/scheduling noise.
Three-note direct Instrument release first/last half 2.922/.476 ms,
strong evidence of a changing execution cost, not proof of JIT
attribution; fixed-JIT 3/5/6-note profile remains outstanding.
Sampled peak counts only 0–3 targeted virtual channels, all six
other maps empty; not representative song cardinalities.

Opt-in fixed-JIT integer map benchmark, median nanoseconds:
| Count | Tree walk | SortedList walk | Array walk | Tree mutation | SortedList mutation | Array mutation |
|---:|---:|---:|---:|---:|---:|---:|
| 0 | 22.6 | .5 | .7 | — | — | — |
| 8 | 83.5 | 14.7 | 2.4 | 108.9 | 133.2 | 128.7 |
| 32 | 286.6 | 58.4 | 8.8 | 218.0 | 158.7 | 171.7 |
| 64 | 528.2 | 116.3 | 15.7 | 289.2 | 174.8 | 180.7 |
| 128 | 1022.0 | 232.8 | 29.8 | 345.3 | 203.0 | 216.4 |
| 256 | 2114.9 | 466.4 | 58.7 | 403.7 | 248.7 | 268.9 |
| 1024 | 8052.5 | 1866.1 | 236.6 | 511.8 | 419.2 | 427.8 |
| 4096 | 32825.6 | 7425.2 | 943.8 | 632.2 | 869.9 | 863.8 |

Mutation roundtrip = two remove/reinsert pairs + reads, same
precomputed positions. Tree 56 B empty walk, 104–248 B nonempty,
96 B per mutation roundtrip; both arrays zero allocation. Array
walk 32.6–36.0x faster than tree and 6.1–8.0x faster than indexed
SortedList for nonempty sizes; integer checksum JIT/cache behavior
not representative of DSP and tuple/reference key/value costs.
Flat mutation competitive even at 4096; no chunking justified yet.

P1b: migrate the three channel-state maps (physical, targeted
virtual, scoped virtual) to dense ordered maps, reserve 8 entries
each, identical Comparer<T>.Default ordering and identity semantics.
Add concrete pair enumerator and qualify order/checksum/zero
allocation; Keys/Values retain spans. Existing retirement removes
after traversal. Preserve exact mixing order, virtual generations,
scope retirement and remembered channel state. Leave output Filter
maps unchanged because their helpers use IReadOnlyDictionary; plan
separate migration and bus scratch review. Predicted six empty
tree scans/block (three RenderSegment plus three CountOlderAudioVoices)
account for 336 bytes of 432 idle bytes, residual ~96 B before other
changes; verify experimentally rather than enforce this estimate.
No broad zero-allocation assertion yet; remaining diagnostic drains,
private-mixdown retirement, structural event allocations and other
render paths still need audit. CI pending.

### P1b result / P1c Filter maps and diagnostic forwarding (2026-12-05)

Exact HEAD 156abd40818d CI 47546219762 passed. Owner supplied
recursive-synth-profile-channel-maps.txt. Idle exactly 96 B/block,
down from 432 B/block as predicted; 336 bytes = six empty ordered
tree enumerations. Compared to original 14768, later active 32
B/block is 99.78% lower. First active cases 128 B/block, transitional
instrument-source Release average 90 B/block, then every remaining
steady case 32 B/block. Consistent with optimization of temporary
allocations during the run, not an attributed heap trace. First Off
event allocations 352–992 bytes (separate from steady). Idle median
.010 ms. Full 3-note held/release medians .700/1.305 ms, vs
.572/1.040 in previous run; no capacity improvement claimed from
this variable-tiering run. One of 3072 active measured blocks over
budget (one-note instrument-source Release), no Off block over.
Fixture still has only 0–3 targeted virtual channels and empty
Filter maps, so cannot qualify large real-song cardinalities.

P1c: final three Filter host maps use OrderedArrayMap with same
ordering. Helpers accept concrete maps rather than IReadOnlyDictionary
(no interface enumeration/boxing). Retain session-owned Dictionary
bus bookkeeping across segments, return all rented PCM arrays and
clear entries in finally; capacity can grow when a new structural
high-water mark is encountered, not each block. Existing ArrayPool
PCM ownership unchanged; does not guarantee zero pool misses.
Add repeat-pulse tests for physical/targeted/scoped host histories
across blocks 1/2/8. Existing Filter PCM/NNA/scoped tests remain.
Separately, use SequencingDiagnosticLog.TryDequeue directly into
the producer's warning queue; empty Drain now explicitly returns
empty array without allocating a List. Add empty poll allocation and
FIFO/cap regressions. Skip private retirement snapshots when all
five collections empty (no change for private PCM in use). These
are bounded source-based cleanup candidates; exact attribution of
the remaining 32/96 bytes requires measurement. No steady-state
zero-allocation claim yet; private nonempty retirement and dynamic
filter/tail/scheduler cases remain to audit.
Repeat warmed producer matrix after CI, preferably fixed tiering
for 3/5/6 full graph as documented above. Target zero for quiet
idle and warm held/releasing paths without musical events.

### P1c result / P1d steady-state allocation invariant

Exact HEAD 0522f1e623ee passed CI 47582462017. Owner's
recursive-synth-profile-final-maps.txt (.NET 10.0.15, Ubuntu
26.04, 16 logical CPUs, 48 kHz mono, 256-frame blocks,
256 warm-up, 128 measured, random phase off, default tiering):
all 25 steady phases (idle, 15 held, 9 Release) measured zero
producer-thread managed bytes across 3200 blocks / 819200 frames.
Idle 14768 -> 432 -> 96 -> 0 bytes/block across the four
implementations, eliminating 2,769,000 bytes/sec at 48 kHz.
All measured PCM peaks identical to P1b; finite/non-silent
checks passed, idle zero. Nine Off-boundary blocks allocated
296–960 bytes and all fit the nominal budget. Four steady
blocks exceeded nominal budget (one direct Multi held,
one direct Instrument Release, two Instrument Source Release),
despite zero measured allocations. Not actual SDL underruns.
Full Multiply held/Release medians (1, 2, 3 notes):
.227/1.529, .458/3.364, .412/.825 ms. Direct 3-note Instrument
held/Release .358/.444 ms. Tiering, CPU frequency, scheduling
and other run-to-run variables not controlled; no causal
throughput improvement claimed from these comparisons.

P1d: enforce zero measured producer-thread allocations in the
existing production-factory profile for idle, held, continuing
Release and optional warmed Release. Off-boundary intentionally
excluded; creation, musical event processing, retirement and
structural capacity changes have distinct contracts. Default
held warm-up now 256 blocks, matching successful owner profile;
default 12 measured blocks per phase, no timing assertions or
allocation retries. Scope is these warmed, event-free Synth
fixtures, not every renderer state or device callback. Pool
misses, active private mixdowns, host Filter bus expansion,
live revision publication, and dynamic scheduling require
separate qualification. CI pending.

Next: obtain fixed-JIT isolated 3/5/6-note Multiply measurements
using P1 instructions above (held, first Off, early and
warmed Release); compare default tiering and profile callers
before optimizing. Allocation elimination does not resolve
original Release/device capacity complaint.

### P1d / P1-A result — fixed-JIT baseline and physical discrepancy

Exact HEAD 57465020a18e passed CI 47584103878. Owner supplied
recursive-synth-profile-fixed-jit.txt: three separate processes,
.NET 10.0.15, Ubuntu 26.04, 16 logical CPUs, 48 kHz mono,
256-frame quantum, 256 held/256 Release warm-up blocks,
128 measured blocks per steady phase, randomized phase off,
DOTNET_TieredCompilation=0. All three test runs passed, all
1152 steady blocks (294912 frames) allocated zero managed
producer-thread bytes and stayed inside the nominal 5.333 ms
budget. Median milliseconds:

| Notes | Held | First Off block | Early Release | Warm Release |
|---:|---:|---:|---:|---:|
| 3 | .401 | 10.084 | .918 | .930 |
| 5 | .668 | 11.299 | 1.526 | 1.514 |
| 6 | .785 | 10.813 | 1.823 | 1.811 |

Warm Release/held ratios 2.32/2.27/2.31; linear scaling, nearly
unchanged after Release warm-up, so sustained extra work is real
in this fixture independently of tiered compilation. First Off
allocations 320 bytes/note (960/1600/1920); every first Off block
exceeded budget. One-time spike is mostly count-independent,
compatible with initial JIT of release-only paths even with
tiering disabled (not proved; first-use preparation/scheduling
may contribute). Not evidence that steady DSP is over budget.

Owner retested actual Synth audition after allocation changes:
audible improvement / slower underrun accumulation, but same
threshold (3 releasing notes or 6 held). Allocation optimization
is worthwhile but does not solve original issue. Six held notes
consume ~14.7% nominal benchmark budget; three releasing notes
~17.4%. No claim that actual device shares benchmark cost.
Potential differences: app build configuration, authored graph,
pitch/phase, sample rate/layout, actual quantum/callback demand,
producer scheduling and FIR/Multi control adoption/queueing.
The unpaced fixture uses identical pitch notes and neutral mono
configuration, no live edits. Actual SDL default ring capacity
2048, max producer quantum 256; requests can split at ring
wrap/free-space boundaries. Source.Render timing excludes
AdoptPreparedFirControls and QueuePendingFirControls, as well as
ring/wake overhead; cannot infer total producer CPU from that
counter alone.

### P2-A — Actual device attribution before renderer changes

Use existing C5 opt-in device CSV recorder (no new production code).
See synth-live-pr12-c5e-device-playbook.md. Fresh file per process.
Use same original song and output settings, no graph edits during
measured intervals, Release app build and normal tiering first.
If earlier manual test was Debug, record that difference rather
than treating it as equivalent to the Release benchmark.

```sh
export HERESY_C5_AUDIO_CSV="$PWD/recursive-synth-device-$(date +%Y%m%d-%H%M%S).csv"
dotnet run --project Heresy/Heresy.csproj -c Release
```

Warm original graph and F8. Observe idle ~5s; five concurrent
held notes ~8s, sixth ~8s, F8 and idle ~5s; three simultaneous
held notes ~5s then release all, listen during authored tail
(~12s or actual duration); repeat the held/release trial once
without changing graph to separate first-use effects. F8 between
trials. Use actual note gestures that retain 5/6 distinct voices,
not adjacent Latch replacement. For Release use Hold mode and
simultaneous key release (or other genuine Note Off); do not
substitute F8/Cut. Record rough UTC or elapsed times of changes,
underrun count deltas, graph settings/random phase, audio output
configuration and whether original manual run was Debug/Release.
Exit normally for stop record. Send CSV and phase notes.

Interpret deltas within stationary intervals: actual source.Render
elapsed per rendered frame vs 1/sample rate, over-budget blocks,
ring occupancy, callback requested frames and underruns. Source
Render over budget under actual graph -> profile actual PCM
thread/callers; if source.Render comfortably under budget while
ring empties -> measure full producer quantum incl control passes,
wakeup/callback demand and scheduling. Neither sampled ring
minimum nor nominal callback duration is exact hardware timing.
Avoid inferring causal release bottleneck from count ratios alone.
Prioritize actual measured bottleneck before release-lifetime
fast path or broad caching. Keep zero-allocation fixture invariant.

### P2-A — Build-configuration discrepancy resolved / desktop accepted (2026-12-05)

Owner confirmed all preceding manual audition runs had used
`dotnet run --project=Heresy &` (default Debug), whereas the
producer profiles were explicitly Release. With
`dotnet run --project=Heresy --configuration=Release`, the
same original Synth can sustain latched triads across every
available octave concurrently without observed underruns.
Owner clarified that all six simultaneously held notes
could also be released together without problems: the
previous wording "in Release mode" meant the notes' Release
phase, not just the application configuration. Keyboard
rollover appears to limit simultaneous physical key presses
to six; that is not a measured renderer polyphony limit.
Exact latched polyphony and instrumented device counters
not supplied; no universal capacity or hardware deadline
claim. Owner's hands-on held and simultaneous Note Off
qualification accepted for this workload. No additional
device CSV or repeated acceptance run required.

This resolves the reported Debug-vs-Release discrepancy
for both held and releasing notes. Prior Debug thresholds
(six held / three releasing) are not Release capacity limits.
Allocation fixes are independently valuable and retained,
with zero steady producer allocation qualified by CI and
owner profiles. Fixed-JIT Release remains ~2.3x held cost
in the fixture, comfortably within measured budget through
six voices. Defer speculative recursive lifetime caching
and broad hot-path rewrites; revisit only on measured need.
Use explicit Release configuration in future performance
qualification. Zero allocation is bounded to the tested
warmed producer paths, not every possible scheduler,
Filter, private mixdown, structural event, or device state.
Issue #97 acceptance complete, pending exact-head CI and
owner authorization to merge PR #98. No production changes.

# Tracker audition latency (#84)

L1 measurement-only branch from 863843d8beadae14e2801a17a4956a8b87aef9f1. No playback behavior changes intended. Hypotheses: UI/history work, transport gate, revision-triggered snapshot refresh, full session replacement/preparation, or live commands drained at one producer frame.

Run Release on diagnostic branch:

```sh
HERESY_AUDITION_TRACE="$PWD/tracker-audition.csv" dotnet run --project Heresy/Heresy.csproj -c Release
```

Or set the environment variable for your usual launcher. Exit normally to export (overwrites file). Bounded 32768 records, opt-in, no file or console IO during recording; producer records explicit IDs in preallocated slots. No SDL callback changes. PCM application and first render are not DAC onset; frames are session-relative. Trace records numeric key/row/channel/revision values, not song text or sample data.

Use disposable song, simple audible Sample, simple Synth and optional Instrument; separately repeat on the real song with delay. Prepopulate consecutive rows, Skip=1, short attack. Reproduce on main if practical.

1. F8, 4 once, then 4 three times at ~1 s intervals, then 8 three times.
2. F8, ordinary distinct pitches slowly then rapid same-channel entry, no chord mode.
3. F8, Shift+piano held previews without authored edits, release each key, repeat rapidly.
4. Exit normally, attach CSV(s) and identify source/order and perceived delay/merged notes.

Sort by ms, correlate id. ui.key a/b/c = physical key/row/channel; ui.edit.begin/end a = audio revision; ui.entry.send follows UI refresh. transport.live a/b = revision/command count; gate.wait/acquired measures serialization; snapshot.begin/end measures snapshot; worker.enqueue/begin measures control queue; worker.stop/prepare/device.open/device.start/synth.prepare pairs measure component durations; transport.live.reuse/restart/synth-refresh a/b = current/previous session revision. transport.live.classified a=1 for a batch containing a note start, 0 otherwise. pcm.live.apply a/b/c = frame/block length/creation trace ID (session identity); pcm.first-render c=sample rate. Multiple note-start IDs applied at same frame within same session imply no rendered separation. No hardware timing thresholds. Next slice follows measured evidence.


## L1 physical trace results (2026-11-29)

Owner trace 1,990 records, 48 kHz. CI #46320160222 passed at d23bc1e5e447. Raw owner CSV is not committed; aggregate timings below are in ms. Cohorts keyed by trace ID:

| Cohort | Count | Median key to PCM | Median worker.prepare |
|---|---:|---:|---:|
| 4 after initial backlog (16–23) | 8 | 446.40 | 436.16 |
| 8 (28–44) | 17 | 387.95 | 375.15 |
| Slow Sample entry (99–107) | 9 | 402.94 | 378.78 |
| Warm direct Synth entry (194–199) | 6 | 44.02 | n/a (Synth prep 15.20) |
| Warm Shift preview starts (122–191) | 20 | 11.61 | n/a |

4/8 endpoint first producer render, live endpoint apply; neither DAC timing. First 4 prepare 3,080.81 ms, queued requests then spend up to 2,691 ms waiting for gate. Sample starts 99–107 all restart after revision increments; UI edit median 0.15 ms, key to send 8.25, snapshot 0.86, device open 7.47, stop 1.17. Warm Shift previews reuse unchanged session. First direct Synth after F8 restarts, 395.90 ms; subsequent synth-refresh 34.96–51.97 ms. Owner heard similar latency in Synth; trace distinguishes producer timing from actual audio onset.

Rapid sample entry 108–111: keypresses at relative 0/30.97/79.02/118.94 ms. First start applied frame 256 of session 108 at +435.09 ms; worker began stopping that session about 1.35 ms after application. Second acquired gate after 387.83 ms, rebuilt using latest revision 13; third and fourth waited 740.08 and 709.45 ms. Starts 109/110/111 applied at frame 256 in session 109, so no rendered separation for those three. This directly explains lost intermediate notes. Cold Shift burst also coalesced; warm preview normally fast, but extremely close events can still share a block boundary.

## L2a: partition preparation cost

Every CreateAdHoc eagerly constructs PreparedRoslynIncrementalScriptSources (all Script Patterns/Sequences) and prepares direct sounds, tone Filter plans, parametric grid expressions, and envelopes across the song. Determine the actual breakdown before selecting safe optimization. Add prepare.frozen, scripts, resolver, direct, timeline begin/end; within direct, filters, sounds, parametric, envelopes and per-sound/per-envelope ID begin/end. Per-object spans may nest dependency work: do not double-count them. Existing worker.synth.prepare includes direct spans as well. No behavior changes. For one compact repeat with same complex song, 3 warm 4, 3 warm 8, 3 slow Sample notes, rapid 4-note entry, then warm Shift and Synth entry suffice. Avoid filling bounded journal with a large number of per-object records. Controlled F6/export/audio capture useful as secondary onset control, not a prerequisite to identifying preparation cost. Future optimization must keep source state isolated, compiled program caching bounded/correct by source and instrumentation mode, prevent unrelated Pattern revisions from rebuilding sound preparation, preserve recursive Pattern/Sequence audition and not shift compilation to PCM.

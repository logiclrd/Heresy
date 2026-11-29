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

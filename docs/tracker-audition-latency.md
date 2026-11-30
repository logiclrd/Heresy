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


## L2a results and L2b compiled-factory reuse

Second owner trace 1343 records. L2a CI #46321576398 passed. Warm 8 IDs 10–13 median worker.prepare 420.45 ms, prepare.scripts 409.79 ms, key-to-first-render 430.68 ms. Sample entry IDs 18–25 median worker.prepare 410.83 ms, scripts 399.16 ms, key-to-apply 438.55 ms; direct sounds 5.53 ms, envelopes 1.68 ms, parametric/filter each 0.03 ms. Warm Synth IDs 32–35 median key-to-apply 42.68 ms, worker.synth.prepare 12.76 ms. Script preparation accounts for ~97% of full preparation. First cold prepare 3231 ms, script portion 3129 ms, later 4 preparation gradually falls to 543 ms. Do not group startup/warmup with warm timing.

L2b: reuse immutable compiled incremental Pattern generators and Sequence factories across requests in PlaybackRequestAudioSourceFactory, including F6 and ad hoc. Exact source string, Pattern row/channel dimensions, kind and callsite instrumentation flag form key. Bounded 512-entry LRU owned by realtime factory, not process-global; fresh private snapshots, timeline, program instances, diagnostics, RNG and sound state per request. No compilation deferred to PCM; deterministic NotSupportedException compilation failures cached as messages, fresh exceptions and per-snapshot failure behavior preserved. Old programs retain original dimensions and instrumentation. Existing Assembly.Load(byte[]) behavior is unchanged: LRU bounds retained cache entries, not loaded assemblies' lifetime. Reduces repeat assembly loading, does not implement unloading. No changes to note scheduling or revision invalidation in this slice. Regression tests compare reuse across snapshots, dimensions/source/mode invalidation, invocation isolation, bounded eviction and error recovery. Test warmed trace and compare prepare.scripts, total, rapid entry; cold compile still expected. Subsequent slice addresses revision-triggered restart and rapid event separation if still needed.


### L2b ownership refinement (supersedes LRU)

Owner and assistant agreed on per-element cache holders rather than a general dictionary. Each Script Pattern/Sequence owns a typed, non-persistent PreparedScriptCache<T>, one holder per current source version with ordinary/instrumented slots. SongDocumentSnapshot.Create transfers the holder reference (even empty) from each corresponding source object, after deserializing and verifying identical compilation inputs, analogous to immutable PCM. Cold compilation on any clone thus populates all copies of that version. Source changes and Pattern dimension changes replace the holder; same-value setters and non-compilation metadata edits retain it. Previous snapshots retain their holders; reverting a changed input creates a fresh generation rather than rediscovering a historical one. Disk reload/new objects and whole-song history reconstruction may compile cold. Cache lifetime follows object/version references; no cross-object deduplication, central dictionary, hash, capacity or eviction. Thread-safe preparation publishes each immutable result or deterministic failure once. Prepared resolver no longer maintains secondary compilation dictionaries: it checks snapshot ownership and reads the correct slot directly without locks, allocation on successful lookup, or lazy compilation on PCM. Fresh program instances, timeline, RNG and frozen document remain independent. Core depends only on existing sequencing interfaces, not Roslyn. Cache not serialized, no revision changes. Existing generated assembly lifetime unchanged. LRU source removed. Regressions exercise propagation before initial compilation, clones of clones, concurrent same-slot/snapshot preparation, old versions, invalidation, metadata no-ops, diagnostic isolation, independently authored identical scripts, and persistence. L2b previous CI #46322272165 green; refined HEAD CI and desktop profiling pending.


## L2b Windows trace and L3a — stop restarting plain Sample entry

Owner trace (tracker-audition-3.csv, 1088 records, different song and Windows machine, not controlled comparison to Linux). Exact L2b CI #46324501774 passed. Cold entry ID 19: 1715.49 ms key-to-apply, 1595.58 ms source preparation incl 1394.08 ms scripts. IDs 20–23 leisurely entries: median 130.60 ms key-to-apply; prepare 68.43, scripts 0.38, stop 25.51, device open 28.10 ms. IDs 30–34 4 audition median 109.14 ms key-to-first-render; prepare 61.20, scripts 0.39, stop 28.47, device open 19.22 ms. Warm scripts all <1 ms; other Script Instrument/Envelope preparation and device replacement remain costs. Bursts 36–39, 40–43, 44–47 each start 3 sessions; final two starts in each burst applied at identical frame 256 in final session. First burst key relative 0/56.03/112.04/168.02 ms, application 111.39/218.19/328.28/328.31 ms. This confirms continued loss of rendered separation and teardown of prior sessions. Raw trace not committed.

L3a: distinguish ordinary Data Pattern note/source/volume-only authored mutations from other audio changes via AuditionPreparationRevision, captured in request snapshot alongside full AudioRevision. Only narrowly classified field mutation methods use MarkPatternNoteFieldsChanged; all other changes (including effect/structural edits, history restore, source changes, membership/import) retain conservative invalidation; import rollback restores new revision. Existing plain direct Sample live starts with only NoteOff/Cut and unfiltered/unscoped direct starts can reuse same authoring document's existing live session if preparation revision matches, even after full audio revision increments. All other command types/sources keep previous semantics; do not advance full frozen revision or snapshot indicator. The ordinary full audio revision still increments and drives history/dirty state/recursive playback. Regression verifies actual editor field mutations, session open count, warm overlapping dispatch FIFO, conservative refresh after source edit and recursive/filtered start. No change to 4/8 schedule replacement, first cold preparation, source expression compilation or producer batching. If cold or closely spaced events still coalesce, measure and address ordering/timing separately; warm plain Sample entry should no longer queue behind repeated device rebuilds. No hardware-dependent assertion.

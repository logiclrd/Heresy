# Heresy documentation index

Keep three categories distinct: **open tasks**, **implemented contracts**,
and **historical engineering records**. Production code and regression
tests supersede contradictory old prose.

## Start here

- [Open work](todo.md): outstanding physical desktop/listening acceptance,
  conditional performance/progress improvements, and deferred schema migration.
  **Only unchecked, actionable items appear in that file.**
- [Root README](../README.md): current architecture, projects and UI.
- [Development map](../DEVELOPMENTMAP.md): completed arcs and key decisions
  (historical, not open work).
- [Recursive sounds](recursive-sounds.md): **current production contract**
  first; early eager/prototype designs are historical below it.
- [Incremental sequencing](incremental-sequencing.md): detailed
  chronological engineering log with later corrections and regression
  milestones. **Not a list of unfinished work.**

## Original-design programmability

- [Script programmability](script-programmability.md): **implemented**
  Pattern virtual channels, script-defined Instruments and Envelopes,
  and compiled native parametric effect expressions. Their supported
  parameter ranges, restricted-C# contracts and regression tests are
  documented here; unrelated outstanding desktop validation and conditional
  work are listed in [open work](todo.md).

## Current technical references

| Contract | Document |
| --- | --- |
| Samples, encoded-asset ownership and recovery | [Sample storage](sample-storage.md) |
| Sample regions, physical Trim and exact compressed-domain qualifications | [Sample region design](sample-region-design.md) |
| full-asset format conversion, codec modes, candidate audition and irreversible replacement | [Sample conversion design](sample-conversion-design.md) |
| Tracker/native operators and timing | [Effect operators](effect-operators.md) |
| Reusable FIR/IIR filter catalogue, runtime/authoring contracts and historical integration milestones | [Filter design](filter-design.md) |
| Realtime processing limits and measured filter qualification | [Filter realtime qualification](filter-realtime-qualification.md) |
| Synth graph recursive ISound sources and implementation chronology | [Synth graph sound sources](synth-sound-source.md) |
| **In progress** live editing of all nonstructural Synth parameters, including renderer/transport dependencies | [Synth realtime parameter plan](synth-live-parameter-plan.md) |
| PR #12 **bounded Linux** realtime device qualification, measured load envelopes, known overload limits | [C5 qualification ledger](synth-live-pr12-c5-realtime-qualification.md), [27-trial physical load results](synth-live-pr12-c5f-results-2026-11-15.md) |
| PR #12 **open** physical Synth listening/editor acceptance matrix and staged human test instructions | [C6 physical listening](synth-live-pr12-c6-physical-listening.md) |
| Physical Filter audition status and outstanding Windows/Linux acceptance cases | [Filter manual acceptance](filter-physical-acceptance.md) |
| Native seek semantics and replay warnings | [Source-seek hints](source-seek-hints.md) |
| PCM ring, persistent device lifecycle, speakers, device settings, filters | [Audio output](audio-output.md) |
| Tracker audition latency investigation and measured qualification (historical) | [Tracker audition latency](tracker-audition-latency.md) |
| Export, formats, progress, cancellation and parity | [Export workflow](export-workflow.md) |
| Engine hot-path versus cooler-path managed allocations; author-script policy | [Managed allocation policy](allocation-policy.md) |
| Compile-time access to internal implementation details in tests | [Test assembly access](test-assembly-access.md) |
| Live song vs. frozen playback revisions | [Playback snapshots](playback-snapshots.md) |
| Continuous manual 4/8/note/chord audition and revision-aware recursive definitions (#89/#94) | [Continuous Pattern audition](continuous-pattern-audition.md), [Revision publication design and qualification](recursive-pattern-generation-publication.md) |
| Desktop splash, icon and maximize state | [Application branding](application-branding.md) |

## Authoring/editor references

| Contract | Document |
| --- | --- |
| Comprehensive UI and keyboard behavior (formerly in root README) | [UI workflows](user-interface-workflows.md) |
| **Approved future design**: graph-aware Synth import, dependency remapping and atomic transaction | [Synth import planning](synth-import-plan.md) |
| **Proposed** USB MIDI keyboard input (Pattern note entry, Program Change Source navigation, microtonal notes and preview bend) | [MIDI keyboard design](midi-keyboard-input-design.md) |
| Implemented source tints, finite flattened-source overlays and overlap diagnostics | [Pattern source highlighting](pattern-source-highlighting.md) |
| Pattern row Insert/Delete performance, measured Release baseline and localized redraw | [Pattern row mutation performance](pattern-row-mutation-performance.md) |
| October 10 editor redesign **historical snapshot** (ADSR and older pane/grid counts superseded) | [UI editor redesign archive](ui-editor-redesign.md) |
| Six pane roots, legacy four-/five-pane migration | [Document panes](document-panes.md) |
| Implemented node-envelope model, interactive graph and sustain gestures | [Node envelope design](node-envelope-design.md), [Envelope graph](envelope-graph.md) |
| Eleven-column tone grid, chromatic notation and NNA | [Instrument tone grid](instrument-tone-grid-model.md) |
| Independent Instrument Fade, release lifetime and qualification (#93) | [Independent Instrument Fade](independent-instrument-fade.md) |
| **Proposed:** opt-in Script Pattern generation trace, loop/group provenance, diagnostic-only compiler | [Generation trace design](script-generation-trace-design.md) |
| **Future exploratory design:** procedural Script Instrument, initialization/reuse and per-note allocation advisory | [Script Instrument rework plan](script-instrument-rework-plan.md) |

## Documentation maintenance

On completion, **remove the completed task entry entirely**; put durable
implementation contracts in a topical reference and preserve the change
history in Git commits and explicitly historical logs. The TODO contains
open work only. Do not duplicate completion narratives in current indexes
or mislabel superseded design snapshots as active contracts.

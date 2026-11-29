# Tiered Undo/Redo — approved design (future feature, not PR #38)

**Status:** Contract approved by owner on 19 November 2026; implementation started as a separate project after arrangement duplication PR #81. **No new user-visible history functionality is to be implemented under Duplicate Object PR #38**; its former D6 one-off history work is superseded. The existing guarded Core batch receipt remains a useful transaction primitive and is not a general song-history system.

## Two levels

1. **Whole-song history** is active only in the six-pane main song view. Ctrl+Z and Ctrl+Y move backward/forward across coarse **song-level authored states**. Checkpoint on **completion of an editing session**, including direct editor-to-editor transitions (not literal operating-system keyboard focus changes). Checkpoint any successful discrete operation performed directly in the song view, such as create/delete/rename/import/duplicate or tree reorder. No-op state repetitions are suppressed. Returning from a picker, moving focus among song-tree controls, or switching applications creates no checkpoint. An editor's entire session becomes one song-level step if its resulting song state differs from the last one.
2. **Editor-local histories** live only while their editor session is open. Ctrl+Z/Ctrl+Y are never passed through to song-level history even when no local step is available. Each editor begins a new local history when reopened; navigating away discards that local history after completing/committing outstanding edits. The nested Instrument Filter-parameter dialog owns a third, nested history, independent of its parent editor.

A new authored change after Undo invalidates that tier's Redo branch. Undo and Redo playback do not create new checkpoints. A failed New/Open retains history, successful New/Open start a fresh whole-song history. Save preserves history and its current cursor.

## Per-editor capture boundaries

- **Synth:** one breadcrumb for every completed graph change or authored parameter change. A drag/slider held across many live audio publications is one gesture, closed at release. Undo should focus the affected node/control and may switch the selected node. Snapshots preserve complete state (including disappearing Filter fields, disconnected nodes, graph layout, routing, and linked property groups).
- **Sample:** each committed change is one step.
- **Filter:** add/remove/reorder stage and each committed stage-editor update are steps. Kind-switch snapshots preserve disappearing fields and historical overrides as one transition.
- **Envelope:** each finished node drag, Set nodes click, and committed remaining control edit creates one step.
- **Instrument:** each committed edit is one step; a multi-selected tone edit is one **single batch**. The nested Filter-parameter dialog has its own local history; accept/close makes exactly one parent Instrument step if changed, and cancel makes none. Apply lookup is one step; snapshots retain all discarded configuration when Divisions changes, in both directions.
- **Sequence:** Set as song root, Apply pattern, and per-row Apply/Remove/reorder actions are steps.
- **Object names:** a committed rename is one step for every relevant editor (including editors without a name field today; when implemented they follow this rule).

### Pattern editing: inactivity coalescing and forced flush

- Note/pattern authored edits are combined into a **pending batch**, closed five seconds **after the last grid edit**, never every five seconds during continuous activity.
- Clicking **Apply layout** is a flush boundary and separately records the layout change when one occurs.
- Changing the current channel flushes the previous channel's pending changes before changing channels.
- **Any interaction outside the Pattern grid that interrupts note entry** (including changing Octave or Skip, using an editor control, switching focus out of the grid, or navigating to an outside control) ends the current grid batch immediately. A subsequent grid edit starts a new batch even if the five-second inactivity deadline has not yet passed. Thus two notes, a click to change Octave, and two more notes produce two Undo units; Octave retains its new value after both Undos.
- Skip and Octave are **editor state**, not authored history changes. They do not independently create breadcrumbs and are **not reverted by Pattern Undo**, even if persisted for the next editor session.
- Ctrl+Z during a still-open pending batch **immediately undoes that batch**; it never waits for the timer or requires a first keypress solely to flush. Similarly, Ctrl+Y behaves normally once a batch has been undone.
- Leaving the editor, saving, or another specified commit boundary flushes pending authored changes. No-op flushes do not create duplicate points.

### Script source: separate text-editor and song state

- Source typing produces **editor-local text-buffer history**, coalesced into one breadcrumb five seconds after the most recent change. A subsequent change resets the timer.
- The five-second timeout **does not apply script source to the song**. Several local Undo points may exist even though song source has not changed at all.
- **Apply source** commits the current buffer to the document, first finalizing any open text edit batch, and never inserts an identical redundant local checkpoint. The local snapshot includes enough information to restore editor buffer, authored applied source, caret and selection coherently.
- Explicit actions outside source text, editor leaving, applying source, Ctrl+Z/Ctrl+Y and other interaction boundaries flush a pending typing batch consistently.
- This applies to all script-source fields across scripted object types and any other relevant editor parameters. Caret/selection changes alone are not authored source changes.

## Restoration and invariants

- Undo points store **coherent before/after domain state**, not individual incidental property-change event streams. Filter type changes and Instrument Divisions restore all lost/hidden data. Undo of a node creation may select a sensible surviving node if the original edit target no longer exists.
- Undo/Redo restores the most relevant field, row, channel or node selection where possible; selection/caret is metadata attached to the checkpoint, not necessarily an authored song change.
- Intermediate Synth live updates still publish realtime audio but do not create independent breadcrumbs. Undo/Redo of audio-affecting state must trigger the normal renderer/preview publication and shared-object notifications.
- Document dirty state is **saved authoring state identity/fingerprint equality**, not monotonic revision number equality. Undo to exact saved content clears the modified indicator; Redo makes it dirty again when appropriate. Save does not erase history.
- Whole-song snapshots include graph references, deleted objects, tree organization, scripts, Sample asset ownership and all authored metadata. Share immutable decoded PCM as appropriate; do not repeatedly duplicate large buffers. Provisional or aborted transactions have no history entry.
- Shared objects edited through multiple simultaneously open views require revision-aware invalidation or reconciliation so a local Undo cannot silently destroy a newer change in another view.
- Existing one-level `SongImportUndoHistory` will be **replaced** by this general whole-song history and should not be expanded into another separate subsystem. Imported objects and Duplicate operations become ordinary whole-song breadcrumbs once the new system is implemented.

## Implementation approach (later independent work)

Build shared song-history checkpoint/cursor and saved-state baseline; shared editor-session history with idle batching, gesture/forced-flush boundaries and caret/selection metadata; and domain-specific state capture/restore adapters for Synth, Sample, Filter, Envelope, Instrument, Sequence, Pattern and Script. Integrate keyboard routing by active view, nested dialogs and saved-state comparison. Keep this future project independently bounded and regression-tested rather than sneaking partial history into a tree-context-menu feature.


## Implementation slices and current-state audit (2026-11-28)

**U1 — shared checkpoint cursor (this slice).** Introduce a UI-independent history of detached, coherent states with explicit Record, Undo, Redo and Reset boundaries. It accepts a domain-specific equality comparer so no-op states do not add steps or discard Redo, and the adapter can exclude caret/selection metadata from authored equality. A new changed state after Undo truncates only that history's future branch. Restore is synchronous and must succeed before the cursor moves; a throwing restore leaves the cursor unchanged. The caller must stage/validate its domain restore atomically; the generic cursor cannot roll back arbitrary callbacks. Recursive mutation during replay is rejected rather than creating breadcrumbs. Reset establishes a new baseline; Save is not a Reset. Histories are independent instances, including nested dialogs. All states supplied by adapters must be immutable or detached and never mutated by restore. No UI routes to this class until a domain adapter is ready.

**U2 — complete song snapshots and saved-content identity.** Audit the current `SongDocumentJson.SerializeAuthoringSnapshot` and Core restore facilities. The existing JSON snapshot was designed for transaction freshness, includes allocator state, tree and tombstones, and encodes asset paths or pending asset names but not owned encoded bytes. Save can materialize pending assets, relocate archive paths and prune unreferenced tombstones; neither a raw revision counter nor blindly comparing this transaction fingerprint is a sufficient saved-content identity. Define restoration and saved-content equality separately, including explicit policies for allocator/tombstones, stable sample content identity across Save/Save As, recovery dirty state, and durable access to historical encoded bytes. Share immutable PCM and retained encoded assets between checkpoints rather than copying them per edit. Do not re-decode/re-read mutable external files during replay. Preserve detached mutable graph/configuration state, including historical Filter overrides; audit what the persistence schema does and does not serialize. Prove restoration and saved identity before routing production Undo.

**U3 — whole-song integration.** Replace `DocumentWorkspace.ImportUndo` and `MainWindow`'s import-only command path together with the general history. Observe successful authored operations at the documented view boundaries (not every Changed event). Ensure direct editor transitions and editor-to-song transitions finalize sessions; preserve Save history; reset only on successful New/Open; handle failure and recovery without dropping history. Rebind the view, document event subscriptions, playback publication, and selection after restore. Do not route editor-local Ctrl+Z/Y to the song. Keep Core batch receipts as transaction primitives, not an alternate user history. Test create/delete/rename, tree organization, root change, imports and duplicates, no-ops, Save, failed Open, and repeated Undo/Redo.

**U4 — editor-session infrastructure and batching.** Build local session capture/restore/commit boundaries and independent five-second idle batching with a testable clock. A pending edit must be committed and undone by the same Ctrl+Z, timers reset after the last change, and forced flushes must not create duplicates. Include metadata and guards for stale shared-object state, and explicit suppression of replay-generated edits. Keep script buffer and applied source separate; no idle auto-apply.

**U5 — domain adapters and local command routing.** Integrate in small independently verified slices (Sample, Envelope, Filter, Sequence; Synth gesture/graph; Instrument and nested Filter dialog; Pattern grid batching; Script source buffers and applied state). Exact editor ordering can be refined after auditing the controls; all approved per-editor boundaries remain authoritative. Local histories reset on session exit/reopen; history must not cross tiers even when no steps exist. Preserve live audio updates, focus restoration and unsaved-source rules. Do not introduce the deferred Script token-projection feature as part of this project.

**U6 — cross-tier acceptance and final cleanup.** Test transitions, nested dialogs, Save/dirty-state round trips, playback publication, editor-specific lossless restoration and real desktop gestures/shortcuts. Remove the outstanding TODO only after successful final CI and owner acceptance.

The current workspace uses `_savedDocumentRevision` and the one-level `SongImportUndoHistory`; MainWindow routes import Undo/Redo through `OnDocumentImportUndoKeyDown`. These are deliberately unchanged by U1. The existing `SongDocument.Changed` event and `DocumentWorkspace.SharedAudioObjectCommitted` notification must be accounted for in later integration. This project does not change the persisted song format simply to store history.

### U2a — immutable Sample ownership

U1 passed [CI #46217312326](https://github.com/logiclrd/Heresy/actions/runs/46217312326). U2 is divided into smaller slices because the current playback-oriented `SongDocumentSnapshot.Create` reuses serialized song state and shares PCM/pending data, but is not a lossless history snapshot: it exposes a mutable copy and does not preserve dormant Filter overrides or retain the encoded representation of already-persisted Samples.

U2a retains the immutable encoded payload paired with decoded PCM for each live authoring Sample, including persisted load/reload and newly imported data. A successful Save clears only the pending-save marker; it does not release the current payload. This increases steady-state memory by one encoded buffer per loaded Sample; it does not duplicate PCM or encoding per checkpoint. Retaining older payloads through history is intentional, since subsequent Save or external mutation may destroy their original archive entry. `SampleHistoryPayload.Capture` shares the immutable references and does no I/O or decoding; missing/unhydrated data refuses explicitly. `RestoreInto` binds the historical PCM and encoding as pending song-owned data to a detached Sample of the same ObjectId, independent of old paths. It does not restore Sample metadata or publish a document. Pending after replay is an implementation/storage state, not by itself a user edit; later saved-identity integration must account for this and preserve recovery-dirty semantics separately. Existing persistence integrity checks and import/duplicate behavior remain unchanged. Playback snapshots need not retain the additional history encoding because they are not authoring checkpoints.

U2b will implement the detached full-song snapshot and complete Filter sidecars (including dormant overrides and correct rebinding), then U2c will establish saved-content comparison and tests across allocator/tombstone changes, Save/Save As and recovery. No history routing or workspace dirty-state behavior changes in U2a.

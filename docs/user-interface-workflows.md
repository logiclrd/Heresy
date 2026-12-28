# User-interface authoring and workflow contracts

This is the detailed **implemented** UI contract preserved from the former
root README (October 10, 2026), not an open implementation checklist.
For focused controls see [the documentation index](README.md) and
[document panes](document-panes.md); for genuinely open items see
[todo.md](todo.md). The [October 10 redesign snapshot](ui-editor-redesign.md)
is historical; source code and current tests win over dated prose.

Keyboard notation: Heresy-authored Ctrl-modified shortcuts and pointer
gestures use Command on macOS; additional modifiers and existing
logical/physical key identity are preserved. Ctrl+Tab/Ctrl+Shift+Tab
focus traversal and IBM CUA clipboard aliases remain literal. All chord
commands use primary+Alt; physical top-row 0 exits chord mode. See [keyboard diagnostics](keyboard-diagnostics.md)
for the current policy and native qualification.


## Document identity and six panes

The UI is a projection/editor of the semantic Core model rather than a second
song model. `DocumentWorkspace` owns the one active `SongDocument` plus its
save baseline, while `SongTreeItemViewModel` resolves tree object IDs to live
names and falls back through tombstones to raw IDs for broken references.
Tree-only reorganization uses `SongTreeEditor` and advances `DocumentRevision`
without advancing `AudioRevision`; moving a node never changes its ObjectId.

In each of the six document panes, drag a tree item by its row label (after
moving at least six device-independent pixels). The tree captures the pointer
for the duration of its drag, including when the pointer moves outside the
tree's visible viewport; release or Escape ends the drag and releases capture.
Dragging **above** or **below** that viewport scrolls continuously at a speed
proportional to the distance past the edge, with a bounded maximum speed.
Moving the pointer back inside stops auto-scrolling. This is an in-application
tree move, not an operating-system/native drag-and-drop operation.

Hover over the **top** or **bottom** of another object row to insert **before**
or **after** it. Folder rows have three drop zones: top quarter = before the
folder, middle half = inside the folder (including an empty folder), bottom
quarter = after the folder. Blue insertion-edge and folder-outline guides
are drawn as **non-hit-testable overlays** and must never change row layout,
spacing or pointer hit testing. Drop on the section **heading** (or the empty
tree background) to append the item to that section's otherwise invisible
fixed root, allowing items to leave nested folders. Cross-section moves and
a folder dropped into itself or its descendants are rejected. Successful
tree-only moves preserve object IDs and audio revision, and are persisted in
both .hm and .hm.json formats. These semantics apply to all six sections.

After dropping, rebuilding and reselecting the moved item must **preserve all
six panes' existing scroll offsets**. If the moved item's new header rectangle
is already entirely visible in its pane, its scroll offset must remain
unchanged. Otherwise, scroll in that pane only by the **minimum distance**
needed to make the whole header visible; for oversized rows that cannot fit,
prefer the nearest edge rather than oscillating. This overrides the TreeView's
normal automatic scrolling to newly selected items during drop processing.


The document tree has **six** fixed top-level sections, persisted in
visual row-major order: Sequences, Patterns, Patches, Filters, Envelopes
and Instruments. The top row has two half-width panes (Sequences and
Patterns); the bottom has four quarter-width panes (Patches, Filters,
Envelopes and Instruments). The shared **four-column** grid spans two
columns for each top pane and one for each bottom pane. Pane action
buttons wrap rather than overflow. The fixed root nodes are not shown
within their panes because each pane represents one section subtree.

**Patches** is the general UI label for the section containing both
decoded PCM Samples and Synths. The user-visible New/Edit/Import names now say **Synth**, including `+ Synth`, `+ Import Synths`, `Edit Synth...`, and the corresponding dialogs and status messages. Existing saved Synth objects retain the same FM implementation type and IDs. The Core section enum remains
`SongTreeSection.Samples` for compatibility. UI labels tied strictly
to PCM data (sample import, sample file formats, sample waveform and
loop editing) still say **Sample**. New Envelopes receive canonical
placements in the first-class Envelopes section rather than under
Instruments. Folders can be reorganized within a section, not moved
between sections.

Legacy version-1 `.hm.json` and `.hm` documents load into the
current six-section tree **without a song format version change**.
Four-section trees (Sequences, Patterns, Instruments, Samples) move
Envelope placements/tombstones out of Instruments while preserving
folder paths and object IDs, then rename Samples to Patches. Five-section
trees (Sequences, Patterns, Patches, Envelopes, Instruments) gain the
Filters section between Patches and Envelopes. Current six-section trees
load directly. Saving writes six sections, and migration itself does not
increment audio or document revisions. See
[document panes](document-panes.md).

## Same-song object duplication

Every live object offers **Duplicate** in its tree context menu. This creates
an independent definition and owned authoring data, retaining all original
external object references. Both Data and Script Sequences additionally offer
**Duplicate (deep)**; neither Data nor Script Patterns offers deep duplication.
A Sequence deep clone duplicates the reachable arrangement only: Data Sequence
entries reference the copied Patterns with their original order and start rows;
Script Sequence literal intrinsic references to reachable Sequences and Patterns
are remapped semantically. Shared or repeated targets produce exactly one copy.
Both Pattern types terminate discovery, but references within a copied Pattern
to objects already in the clone set are still remapped. Sound sources, Filters
and Envelopes outside the arrangement retain their original identities.

The established deep actions for Instruments, Script Instruments, Synths and
Script Envelopes retain their original traversal. The selected root determines
the traversal policy for the entire operation. The root copy is placed beside
the exact selected occurrence and selected; dependency copies follow their
deterministic first placement (or section root if unplaced). Missing or invalid
arrangement entries and ambiguous/computed/unresolvable intrinsic references
refuse the deep operation atomically. No song format version change is needed.
See [Duplicate Object specification](duplicate-object-plan.md).

## Whole-song Undo and Redo

In the six-pane song view, Ctrl+Z / Ctrl+Y (or Ctrl+Shift+Z)
and Edit > Undo / Redo move between completed authored checkpoints.
A completed editor session is one song-level step, including direct
editor-to-editor navigation; a successful create, rename, delete, import,
duplicate or tree reorganization is a discrete step. No-op navigation
does not add a step. An actual divergent edit discards Redo; Save/Save As
preserve history and establish the clean-content baseline. Successful New
or Open resets history. Undo restores object identities, tree organization,
and the most relevant available selection. Existing playback may continue
from the previous frozen document until stopped or restarted. Editor-local
shortcuts do not fall through to song history; local editor history remains
under implementation in the tiered Undo/Redo project.

## Object-tree keyboard interaction

In any of the six document trees, unmodified **F2** opens the same
Rename dialog as the row's context menu. On acceptance, keep the exact
selected occurrence and return keyboard focus to its rebuilt row (or
the originating tree if the row cannot be focused). Cancel also returns
focus without modifying the document. Renaming does not change audio
revision.

Unmodified **Delete** inside a selected song-object tree row invokes the
same action as its context menu: **Delete Object...**, **Remove from
Tree...** for a missing reference, or **Delete Folder**. A folder with
no live objects in its subtree is removed immediately. Otherwise confirm
the distinct live-object count, with warnings for surviving references,
then remove the whole subtree and those definitions (including other
placements) as one song-history edit. Fixed section roots, modified keys,
focus outside the tree, and unrelated editor inputs do not invoke deletion.

Unmodified **Enter** activates the selected live object through the same
default editor dispatcher used by double-click and the default context-menu
action, including after ordinary mouse or keyboard selection when focus
lands in a tree template or ancestor. Folders and missing references have
no default editor; modified or already-handled keys, unrelated panes,
dialogs and other editing controls retain their own key handling.

In embedded object editors, unhandled unmodified **Escape** takes the
same back-navigation action as the displayed back button (including
returning to a parent Sequence, rather than always to Document). Local
cancel actions such as an inline Pattern rename or Synth field revert
take precedence. In Generation Trace, Escape first returns to Source.
The existing pending-field and unsaved-script confirmation rules apply
equally to keyboard and pointer navigation. The modal Sample editor's
Close action also responds to Escape.

When returning to the Document view, the existing selected occurrence
and pane are restored and keyboard focus goes to the rebuilt row, with a
guarded fallback to the tree after layout. Sample-dialog closure likewise
restores focus to the selected occurrence.

In Document, pane accelerators are Alt+S (Sequences), Alt+P (Patterns),
Alt+A (Patches), Alt+I (Filters), Alt+N (Envelopes), and Alt+U
(Instruments); File/Edit/Options/View retain their existing menu keys.
Pane mnemonics use Avalonia's native access-key dispatch, including
its Alt-release bookkeeping, and target the tree directly, never a
header/action button. Entering a nonempty pane retains its selected row
or selects its first row, then focuses that row. Empty panes receive
focus themselves. Home/End select and reveal the first/last currently
visible tree row, traversing expanded folders without opening collapsed
ones. Alt alone retains ordinary menu activation.

For Pattern and Script Pattern layout, Instrument lookup/NNA fade,
Script Instrument NNA fade, Script Envelope release metadata, and Sample
metadata, the applicable Apply action is default only while the relevant
fields have keyboard focus. A closed dropdown accepts its scoped action
on Enter; an open dropdown retains its own selection gesture.
Script Pattern layout exposes only Rows and Channels; obsolete grid
highlight metadata remains unchanged for persisted compatibility.
In the Script Pattern/Sequence editor, Alt+R focuses Object reference,
Enter on its closed dropdown inserts at the source caret/selection and
returns focus to the editable TextArea, and Alt+G opens Generation Trace
for Script Patterns. Alt+T focuses the common Synth/Sample Test area.

In the Instrument grid, Left/Right from row-only focus enter the first/last
cell of the selected row. Home/End jump to the first/last cell;
Ctrl+Home/End jump to the first/last displayed row, retaining the current
column when a cell is focused (row-only focus remains row-only). During
virtualized row jumps, focus is temporarily held by the stable list
before moving to the realized destination, never falling back to the menu.
Horizontal arrows in text inputs still respect the caret boundary.
Unmodified arrows replace selection with the destination row; Shift+vertical
arrows extend the inclusive row range from its anchor. Ctrl+arrows move
only the focused cell, without changing either selection endpoint, even
outside the selected range; Ctrl+horizontal arrows bypass text caret
boundaries. Tab re-entry preserves the existing range, including when
focus returns to the list rather than a cell. The next ordinary Up/Down
or horizontal cell-navigation gesture replaces the range with its
destination row; Shift+Up/Down extends from the retained anchor.
Row-only vertical navigation uses the same explicit selection rules;
transient native focus and selection events do not own the range.
Opening a grid dropdown (including Alt+Down) transfers keyboard ownership
to the popup. Popup arrows and Escape belong to that popup, not the grid.
If the editing cell is in the selected range, its choice applies to
all selected data rows; if outside, first replace the range with its
own row, so only that row receives the choice. The insertion row
remains separate from batch edits. Native popup closing and deferred
batch refresh preserve the logical cursor and selection. In the Pattern grid, the initial
cursor cell receives actual keyboard focus on opening. The logical cursor,
block selection and effect selection are gray while the grid is unfocused,
and use their normal active colors when focused; playback row colors
are unchanged. Ctrl+Tab and Ctrl+Shift+Tab from the Pattern grid skip
the entire grid, focusing the instructions/status pane or the preceding
toolbar control respectively without moving the logical cursor.
The status pane has a single tab stop and selectable diagnostic text.
Up/Down scroll it by a text line, Alt+Up/Down enlarge/shrink the pane by
a line, and its horizontal splitter supports pointer resizing. The
default viewport is 2.25 themed font lines until manually resized;
manual size survives font changes and is clamped to keep the grid usable.

### Contextual Apply actions

An editor's Apply button is the Enter default only while a field in
its own group has keyboard focus. This includes Filter stage name,
type and current dynamic parameters; Filter override toggles and
enabled values; and each Data Sequence entry's replacement and start
row fields. Rebuilding a Filter stage replaces the registered field
set, rather than retaining handlers for removed controls. Applying
from a field preserves the corresponding field focus after normalization
or reconstruction. Data Sequence Apply updates only the edited row in
place, retaining its caret and selection and other rows' uncommitted
replacement/start-row drafts. Each entry's Apply button is enabled only
while its replacement or start-row text differs from the committed entry.
The trailing grid row immediately after the final order contains only
Apply All in the Actions column; it scrolls with the orders, is not a
real sequence entry and is disabled when no drafts remain. Apply All
validates all outstanding edits before publishing a single document/audio
revision and updates the affected rows in place. Invalid start-row text
leaves all drafts intact and focuses the first invalid field. Returning a
draft to its committed representation disables its Apply button. Enter in an open dropdown selects/closes it
without applying the group; Ctrl+Enter in a contextual dropdown popup is
a no-op, rather than Avalonia's native selection toggle. Multiline text
retains newline editing. Modified Enter does not invoke a contextual
Apply, leaving explicit application shortcuts available. Ordinary modal accept/cancel roles remain unchanged.

## New-object and import destination

All six panes use the same creation-parent rule (issue #41): if the
relevant pane's selected occurrence is a folder, create/import inside that
folder; if an object occurrence is selected, append to its immediate
parent folder; with no selection in the pane, append at the fixed
section root. A selection from another pane must not affect this action.
This rule applies to both data/script variants and to Patches' Synth
and Audio imports, not just to **+ Folder**. The full destination folder
is retained across import dialogs instead of querying a potentially
changed selection after accepting the import.

Creation validates the selected destination's membership in the
correct section **before** allocating ObjectIds, and `SongDocument.Add`
also validates before adding an object. A detached or wrong-section
destination is rejected rather than silently falling back to root.
Graph-aware Synth imports validate the destination as part of the
existing all-or-nothing `CommitImportedObjects` transaction, placing
copied Patches/Sample/Synth objects in the selected Patches folder while
other-kind dependencies stay in their own section roots. The imported
root Synth is selected, as before; multi-file Audio imports retain
deterministic source-song ordering and single-object editor activation.
Both song formats persist the chosen nested tree placement unchanged.

## Object-type colour presentation

The six main document trees use a canonical shared object-type colour around
each live name; folder labels and missing-object tombstones remain uncoloured.
The Instrument tone Source ComboBox uses the same name badges for expanded
choices and the selected collapsed value, without colouring the whole grid
cell. The Synth graph Source inspector also uses these badges; a Source node
with a live reference shows the actual object name in the original 22-DIP
status row, on the matching type-colour background, with its full source ID
and pitch information in the tooltip. Unassigned/missing Source nodes retain
their original text and warning styling. These editor changes do not affect
audio or source IDs.

The Pattern editor uses **two independent Source colours**: each live source
already owns a persisted translucent `SourceColourArgb` (alpha 0x33), used
for resolved Note-start cell backgrounds; the Source toolbar dropdown and
Source-column popup now also render each option on that source-specific
translucent row colour. Inside the option is a separate type-coloured name
inset with **2-DIP rounded corners**, created using the same shared
`SongObjectTypePalette` as the main object tree. The toolbar's closed
selected option has the same two-layer template. In every Pattern grid's
Source field, an explicit, resolvable Source shows its **actual name**
on that type-coloured inset, with the full ID/name in its tooltip.
Unassigned and missing references remain uncoloured and retain the
existing warning text; transient Source changes and referenced-object
renames repaint the existing field without rebuilding cells.

The existing **28-DIP grid row, 24-DIP Source field, note-start tints,
cursor/selection shading, flattened-range overlays, source IDs, playback,
and edit semantics do not change**. No vertical padding is added to option
rows or field insets, keeping dropdown/cell row heights unchanged.
The source-colour tint and type-colour name are separate layers and must
never replace or persist over one another. See
[document panes](document-panes.md).

## Held-key input and nested X11 servers

The Synth **Test** area, Sample **Test** area, Pattern editor's momentary
Shift piano preview, and playback-follow toggle use **physical** held-key
tracking. On X11 servers without detectable autorepeat, including some
Xephyr configurations, a repeating key can generate a synthetic
`KeyUp`/`KeyDown` pair. An immediate key-up used to release notes or rearm
a shortcut would therefore retrigger the held key on every repeat.

These four held-key paths defer individual physical key releases for a
**40 ms grace interval**. A new keydown during that interval cancels the
pending release and is ignored as a repeat. A release without a matching
keydown then sends Note Off (Synth/Pattern preview), re-enables a Sample
Test piano key for another distinct note, or rearms the playback-follow
toggle. Multiple held keys are tracked separately. Focus loss, window
deactivation, and editor detachment discard pending releases and perform
the previous immediate cleanup; the Sample dialog intentionally lets
released sample notes continue sounding until explicitly stopped,
displaced, or finished.

Ordinary tracker note entry, editing, text fields and navigation retain
their normal key-repeat behavior. Confirmed physical key releases incur
at most roughly 40–50 ms of extra latency (grace interval plus UI timer
scheduling); this is deliberate to distinguish X11 synthetic repeat
pairs without requiring platform-specific Xlib hooks.

## Synth oscillator Curvature (authoring and persistence)

A Synth oscillator has an independent **Curvature** numeric parameter, shown
immediately beneath **Waveform** in the graph inspector. Its default is `0`,
including when opening version-1 songs that predate the parameter. The editor
accepts finite values from `-32` through `+32`, using invariant-culture
numeric entry and the existing Enter/focus-loss commit and Escape draft-revert
behavior. Each successful change replaces that oscillator's immutable graph
node and advances the document/audio revision; no-op edits do not.

**Oscillator waveform preview:** Waveform and Curvature controls occupy the
left cell of a two-column inspector row. The right cell contains a
resizable graph of exactly three cycles of the selected oscillator's
*normalized waveform*, over continuous phase `[0.5, 3.5]`; the left/right
edges correspond to phases 0.5/3.5 and integer-phase cycle resets occur
at 1, 2, and 3. The graph uses the renderer's shared waveform evaluator
and the same prepared Curvature transfer function; it shows the wave
*before* `Vmin`/`Vmax` scaling. Both Waveform selection and committed
Curvature edits update the graph immediately without rebuilding the
inspector or discarding another field's draft. A rejected numeric edit
does not alter the preview. The graph redraws at the current layout width
when its inspector is resized; it is an authoring aid, not a live PCM
oscilloscope.

Curvature is saved on the oscillator node as `curvature` and retained by
graph connections/disconnections, cross-song Synth imports, and playback
snapshots without a persisted schema-version increment. The **sample-level
exponential shaping** is now applied by the prepared oscillator renderer:
nonzero Curvature shapes the normalized waveform before Vmin/Vmax, while
zero Curvature preserves the original PCM path. See the
[Synth sound source contract](synth-sound-source.md) for its transfer function,
lookup-table approximation, and realtime-performance guarantees.

## FM oscillator frequency and Constant mode

Every oscillator's **Frequency Hz** is interpreted relative to the requested
note by default: its frequency scales with the note's pitch, playback-speed
pitch multiplier, and live pitch trajectory. This is appropriate for pitched
carriers and pitched modulators, and is the default for newly created patches.

The **Constant** checkbox sits immediately below the selected oscillator's
**Frequency Hz** field in the FM graph inspector. When checked, that
oscillator ignores the note-related pitch multiplier and instead advances at
its configured frequency in real time. This permits fixed-rate vibrato,
tremolo, and other LFO sources that don't accelerate when a higher note is
played. The checkbox applies to the selected oscillator only; other
oscillators in the same FM graph retain their independent settings.

A connected **Multiplier input** remains active in Constant mode, including
the **Exponential multiplier (semitones)** interpretation. Constant
disconnects the oscillator from the *note pitch*, not from deliberate
FM graph modulation. Changes immediately replace the persistent graph and
advance audio/document revision, and the flag is preserved across song
save/load, snapshotting, node connections, disconnections, and synth imports.

## FM graph editing

FM synth graph connections are drawn as orthogonal routes from producer to
consumer, with a small arrowhead **only at the consuming/input end**. Hovering
over a node border reveals connection ports: green output handles on the
right, blue input handles on the left, and an additional gold input handle on
operators for appending an input. Dragging between an output and a compatible
input (in either direction) creates the semantic connection; dropping elsewhere
does not change the graph. An oscillator has one replaceable multiplier input,
while operators can replace a selected input or append another ordered input.
Cycle detection and all other graph validation occur before committing, and
invalid drags leave the graph, revisions and routing hints unchanged.

Removing a non-output FM node disconnects every consumer atomically: oscillator
multiplier inputs become unset while retaining the oscillator settings, and
all matching operands are removed from operators (including repeated inputs).
An operator with no remaining inputs is converted into a zero-valued constant
with the same node ID, preserving its location, output selection and any
downstream dependencies without relaxing the Core requirement that operators
have at least one input. Surviving connection waypoints are remapped to their
new operator input indices. The deletion advances the audio/document revision
once. The selected output node still cannot be removed until another output
is selected.

Clicking a graph node also focuses the graph canvas for keyboard shortcuts.
With a node selected, **Delete** invokes the same **Remove node** action as
its inspector button, including disconnected consumers, one audio/document
revision, and selection moving to the remaining output node. Trying to delete
the output node displays the same refusal as the button. Delete with no node
selected or with keyboard modifiers is ignored. When a parameter text field
has focus, Delete continues editing that text and cannot remove a graph node.

### Synth graph labels and connection-port geometry

**Every** node shows the green **Out** label on its right side. The
output socket remains **36 DIPs below the top**, the midpoint of the
**base 72-DIP** node, regardless of subsequent height expansion. The
**Out text** itself is lowered **3 DIPs** from the original
centre-aligned label position, halfway toward the previous 6-DIP drop.
The change is purely typographic: the green
socket and attached output wires do **not** move. Coordinates remain in
logical canvas DIPs, without display-scaling offsets.

**Filter** inputs occupy individually labelled rows in the order of
`GetPorts()`: Input and the stage-parameter names. **Operator** nodes
likewise expand vertically and have an explicit **Mode: ...** row followed
by one row for each connected input, in operand order. Each Operator input
row repeats its connected node's graph title (`#id Type`, plus
`[OUTPUT]` if that source is selected as the graph's output). Duplicate
operands each retain their own row. Long labels can be inspected through
their tooltip when clipped to the node width.

The Operator inspector's **Untangle** button, directly below **Input node
IDs**, reorders the existing input occurrences from top to bottom according
to their incoming positions: the last authored waypoint, if present, or the
source output socket otherwise. Equal heights preserve the original order.
This is a best-effort local ordering, not a global graph-layout optimizer.
Nodes and waypoint coordinates stay fixed; routing hints follow the
individual input occurrence to its new port, including duplicate operands.
An actual reorder is one normal Undo/Redo step. Already ordered inputs are
a no-op. Add/Multiply/Minimum/Maximum remain the same operation; changing
operand order follows ordinary graph-edit audio revision semantics (floating
point reduction order may differ). A duplicate-only routing change is
layout-only.

**Oscillator** and **Source** nodes preserve their existing grey
waveform/source status below the heading, then add a separate light-blue
**Pitch** input row; **Multi** preserves its distribution/voice status,
then adds an identically coloured **In** row. The corresponding blue
connector moves to the centre of this explicit input row, rather than
coincidentally lining up with the grey status. These three compact node
types are now 80 DIPs tall (20-DIP heading, 22-DIP status, 22-DIP named
input, plus content margins/borders). Their output stays at the base
height's fixed 36-DIP position. Nodes with no input continue to show
their ordinary heading and status at the original 72-DIP height. Full
status text remains available in a tooltip if the line is truncated.

The Filter and Operator layouts share a 20-DIP title/header row, 22-DIP
input rows, 6-DIP top/bottom content margins and 2-DIP border thickness;
an Operator inserts an extra 22-DIP mode row before the inputs. The
framework-neutral `FmSynthConnectionPorts` calculates port centers from
these **same** dimensions so rendered labels, wire endpoints, hover dots
and hit-testing remain aligned even for many connections.

The Operator's special **gold/yellow append-input handle** is always
centred on the **bottom-left corner** of its border, rather than getting a
blank dedicated row. Dropping a connection there appends a semantic input
and adds one new, properly labelled blue input row; the gold handle moves
down to the new bottom-left corner. Because the handle straddles the
border, drags can be started from either its inside or outside half.
The append port itself never carries a persistent connection.

This is editor-only geometry; neither the audio graph nor its persisted
node connections change. Actual arranged Avalonia label positions are
regression-tested against sockets and routes for varying Filter/Operator
input counts and positions.


### Synth graph scrolling, virtual margins and unbounded panning

Every Synth graph node body and **every segment of each rendered connection**
(including automatic detours and edited waypoints) contributes to a signed
graph-coordinate bounding rectangle. Add **20 DIPs** on each side as the
required visible-content margin. The scrollbars provide **another 20% of the
current graph viewport width on the left and right**, and **another 20% of
its height above and below**, measured beyond those fixed content margins.
The percentages are of the *viewport*, not the graph's overall bounding
box; they recompute when the viewport is resized. Each scrollbar's
minimum and maximum come from actual extents (which may be negative),
not an assumed graph origin at (0, 0). Each axis independently hides its
scrollbar when that total extended span fits the viewport.

The actual graph **camera/pan position** is unbounded and independent of
both scrollbar values. Dragging truly empty graph background can pan any
distance on either axis, even past both ends of the scrollbar track or
when an axis has no visible scrollbar. The scrollbar thumb projects the
camera into its current finite range and clamps at the corresponding
end, while the graph itself continues moving. If the user subsequently
*edits* a scrollbar (mouse, keyboard, wheel or another native scroll
action), that scrollbar position becomes authoritative: the camera
snaps immediately to the new in-range position; no off-range value is
encoded in the thumb.

Moving a node may give it **negative X or Y**, which is a supported,
persisted document coordinate. Node dragging does not clamp to zero.
Moving or adding/removing any node or connection waypoint, or
rewiring a connection, recalculates **all four** range endpoints from
the changed graph geometry. The in-progress wire preview also expands
the extents while it is dragged. Such recalculations must **never**
change the actual camera position, even if the new scrollbar range
excludes that position. Native scrollbar offsets are only updated to
the clamped projection. Recalculation after viewport resizing follows
the same rule, and delayed ScrollViewer layout/reclamping events do not
rewrite the camera.

A common presentation-only scene transform keeps node bodies, connection
routes, hit targets and port handles aligned independently of the
ScrollViewer's bounded offset. Stored node coordinates and routing hints
are unaffected by panning, resizing and extent changes. Node-body
dragging, port wiring, and wire/waypoint editing take precedence over
background panning, and drag displacement uses stable screen coordinates
even if an outermost node changes the graph bounds during the gesture.
The graph opens showing the content's first 20-DIP margin, with the
additional 20% scrollbar room available outside the original edges.

**Synth connection-port handles** appear when the pointer is within
**8 physical pixels of a node body's boundary**, including just outside
the rectangle and at its corners. Proximity uses the actual shortest
distance to the rectangle perimeter, with Euclidean distance around
outside corners, and accounts for window render scaling. If multiple
nodes are nearby, the closest boundary determines hover, while port
dragging selects the closest actual socket. An inside-body press may
start a node move **only when it lands on the node body**; pressing
near the outside edge may initiate wiring from a port, but may not
move the node. Ports and wire/waypoint handles retain precedence over
empty-background panning. The hover highlight persists as the pointer
crosses the node border and follows the shared scene transform through
scrolling; moving outside the proximity region hides the handles.
Output, input, and bottom-left Operator append ports share this rule.

**New Synth nodes** use a **stable grid in signed graph coordinates**,
anchored at (80, 80) rather than the camera or an object-count index. For
the current initial node geometry this grid has 190-DIP horizontal spacing
and 100-DIP vertical spacing. The viewport selects which *fixed* cells are
preferred first, but moving the camera (including automatic reveal after
an insertion) must never shift or re-anchor the lattice. Before insertion,
the editor searches nearby cells where the node's full initial body and a
20-DIP buffer avoid every existing node body and every segment of every
already-rendered connection, including remote routing detours and waypoints.
The search expands outward through populated areas, with a fallback beyond
existing graph geometry **that also remains aligned to the fixed lattice**.
Subsequent additions must independently find free space; deleting a node
makes its grid cell available again. Manual node moves remain unrestricted
and do not have to follow the grid. After each insertion, the editor intentionally pans **only if
necessary** to reveal the entire new node with its 20-DIP buffer, using its
actual height and the current post-layout viewport. If a viewport axis is
too small to fit the buffered node, align the padded near edge. This
insertion-only reveal is presentation state: it changes neither document nor
audio revisions. Ordinary graph extent recalculations must continue to
preserve the camera without this auto-reveal behavior.

Connection routes terminate at the exact input-port positions, including the
individual inputs of an operator; backward connections travel around an
exterior lane to reach the fixed port sides. Arrowheads follow the last
nonzero segment and scale down for short segments. Explicit routing waypoints
are retained and the route finishes with a short horizontal approach to the
consumer. Editor-only node positions and routing hints never alter the
semantic audio graph.

Graph connections share **one exclusive selection space** with nodes:
pressing a rendered connection (including an existing waypoint) selects
the exact source/target/input-slot edge and deselects any selected node.
Pressing a node selects it and deselects any connection. The selected wire
uses a bright, thicker stroke; selection alone never changes document
revisions. Clicking and dragging a selected wire still inserts or moves
routing waypoints using the existing gestures. With graph focus, plain
**Delete** removes the selected **semantic connection**, leaving its
source and target nodes intact; with a node selected, Delete retains its
existing node-removal behavior. Delete inside inspector text fields remains
ordinary text editing. Removing one of an Operator's ordered operands
does not remove other instances of the same source; subsequent inputs and
their routing hints shift left to preserve identity. An Operator losing
its final operand becomes a silent Constant with the same node ID, as
when deleting a source node. Disconnecting a Filter input removes only
that selected audio or modulation connection. Any later graph rewire
must invalidate a stale connection selection before Delete can act on
a different edge. On successful disconnect the graph selection clears.

Connection waypoints are edited directly on the canvas. Wire clicks
accept a **4-DIP buffer beyond either outer edge of the actual rendered
stroke**, including its full 2-DIP unselected or 3-DIP selected width.
That buffer is 4 physical pixels at 100% scaling and 6 at 150%.
The proximity test measures shortest distance to each finite route
segment in graph-space DIPs, so it follows display scaling automatically.
Both visible segments and their pointer hit regions are evaluated in the connection-rendering layer's own coordinate system, so scrolling, scene transforms and display scaling cannot introduce a sibling-layer coordinate offset. The closest eligible connection wins where these hit zones overlap. A
persisted routing waypoint (the small gold connector node) has a separate
circular hit zone extending **3 DIPs beyond the actual rendered outer edge**.
Its disc radius is 4.5 DIPs and its 1.5-DIP outline is centered on that
radius, so the outside visible radius is 5.25 DIPs and the total hit radius
is **8.25 DIPs** from the center. Both its paint and hit dimensions are shared
constants, independent of display scaling (the 3-DIP margin appears as 4.5
physical pixels at 150% scaling). Waypoint hits take precedence over
nearby wire segments: pressing within that circle selects its connection
and begins dragging the *existing* waypoint, preserving the pointer offset.
Dragging a wire outside a waypoint's circle creates a new waypoint at the
clicked segment's nearest position, inserted before or after existing waypoints
according to the actual route. Double-clicking a waypoint within its circle
removes only that point. The path is previewed live during drag and persisted
only on release; a simple click without moving does not add a waypoint.
Deleting the final waypoint clears the routing hint and restores automatic
routing. Port and node-body hit priorities remain unchanged, and the old raw
text waypoint editor and its buttons remain removed. These layout-only
edits never advance the audio revision.

The FM editor and Sample editor use the **same focusable Test control**, the
layout-independent tracker piano (`Z S X D C` and higher rows), and the
keypad `*`/`/` octave shortcuts (initially octave 4, bounded to 0–8).
In **Hold mode** (Caps Lock off on platforms with a native state query),
each note is held until its own confirmed key release and receives
**Note Off**. In **Latch mode**, notes remain playing
after key release, ending naturally or when F8 explicitly cuts the preview;
each latched note start also **cuts any existing note fewer than three
semitones away**, including an identical pitch and across octave boundaries.
The rule applies equally to Sample and Synth, not only looping samples.
A note's release-on-keyup mode is captured at note start; changing Caps Lock
while holding a note does not retroactively change that note's lifetime.
Every press has its own identity and a unique virtual voice. Synthetic X11
repeat events cannot retrigger a held key; F8 doesn't rearm any keys still
physically held. Moving focus away or deactivating the window releases only
momentary notes, leaving latched notes alive; closing the editor cuts all
of its remaining preview voices. Ordinary song data remains unmodified.

The Test **keyboard controller** is separate from its **voice controller**.
The input emits NoteOn with pitch, press identity and `SuppressNeighbours`,
NoteOff by press identity, or StopAll. No modifier or lock-state query reaches
the voice layer. The voice layer handles unique voice IDs, suppression,
Note Off, Note Cut, release-tail tracking and Sample loop-edit restarts.
Both editors reuse the same control and voice controller, with an adapter
that compiles ordered events to the existing live-note transport. The mode
label displays Hold or Latch.

Native Caps Lock query uses Win32 `GetKeyState(VK_CAPITAL)`, CoreGraphics
`CGEventSourceFlagsState`, or X11 `XkbGetState` against the active `DISPLAY`
(which includes Xephyr). The Test control observes Caps Lock **throughout
its containing window**, not only while Test has keyboard focus. Its separate
held-key repeat filter prevents a synthetic Xephyr KeyUp/KeyDown pair from
changing the mode twice; changing focus within the window does not rearm it.
The window-wide observer does not mark Caps Lock as handled, leaving other
controls free to process the event. The Test piano keys themselves only work
while Test is focused.

**Nested Xephyr note (2026-11-16).** A separate nested-X11 keyboard
problem caused Caps Lock to generate shifted punctuation for the physical
apostrophe, comma, period and semicolon keys. It was traced to incorrect
**Xephyr XKB key type assignments**, not a Heresy preview or textbox
policy. Explicitly **reloading the XKB map inside the Xephyr session**
restores those assignments. The attempted local correction and diagnostic
branches (PRs #22 and #23) were closed unmerged; no application-wide key
translation shim is installed. The number-row keys were not among the
four affected keys.

Native Wayland does not provide a generally queryable global lock-state API
outside the compositor's keyboard protocol. If a native query is unavailable,
the preview starts in Hold, labels its state `(locally tracked)`, and each
confirmed Caps Lock KeyDown toggles **Heresy's own** Hold/Latch mode regardless
of the actual keyboard LED. An already-on Caps Lock LED could therefore
correspond to Heresy's Hold mode on initial display; the visible mode is
authoritative for preview behavior. Focus changes and window deactivation do
not reset the local mode. When the window activates again, a *known* native
state resynchronizes the mode; an unavailable query leaves it unchanged.
The mode captured at each piano NoteOn remains unchanged for that note.

FM node-parameter fields commit individually on Enter or loss of keyboard
focus; dropdowns and checkboxes commit as soon as their selection changes.
There is no node-parameter Apply button. Each text field tracks its own latest
successfully committed value. Escape restores only the current uncommitted
draft: editing a field, tabbing/clicking elsewhere to commit, then returning
and pressing Escape does **not** undo that committed edit. Invalid values
report a validation error without changing the graph; invalid drafts are
reverted on focus loss. Parameter edits use the current immutable node value
when constructing the replacement, so editing another parameter does not
overwrite unrelated committed settings. Ordinary commits refresh the graph
without rebuilding the inspector or disrupting focus.


## FM editor preview release lifecycle

In Hold mode, Test key-up (or loss of Test focus/window focus)
emits **Note Off**, not **Note Cut**. In Latch mode, the key-up does
not issue Note Off; the same underlying FM envelope and finite-tail rules
still apply to latched Synth voices. FM synths calculate their Envelope
nodes *inside the graph*, so the sound now reports a deterministic end
when the output graph is proven silent after its embedded envelope tail.
A bare Envelope output is finite when its envelope declares a release
bound. Multiplication becomes silent when **any** operand is guaranteed
zero; addition/minimum/maximum require **all** inputs to become zero.
An Envelope used only as an oscillator's frequency input does **not**
prove its output silent. Live audition therefore preserves audible
release tails for envelope-gated FM sounds without retaining indefinite
ungated oscillators: unbounded FM sources still use the existing live
virtual-voice safety cut. Ordinary Pattern playback continues to use
its existing Note Off semantics without that live-preview fallback.

## Sample waveform loops and note audition

The **Relink...** and **Check & Accept Updated File** actions sit directly
beneath Storage; Close remains in the bottom action row. Relink is disabled
in the initial import editor but available on reopening. File acceptance
reloads the existing filesystem asset only when its current hash differs
from its recorded SHA-256; pending and archive-backed assets are excluded.
The displayed Full path is read-only. Returning from an external editor
rechecks diagnostics, and acceptance rechecks before loading the bytes.
Relink continues to import a replacement into song-owned memory.

The waveform shows the whole decoded asset. The Sample region selects the
audible interval; unreachable data is dimmed, including PCM after an
active effective loop's end. Ordinary drag defines a new
Sample region; Shift+drag defines a Loop region. Existing handles are
directly draggable with either modifier; when both region types hit,
normal drag selects Sample and Shift selects Loop. Target is fixed on
press. Dragging an endpoint past the other inverts the interval around
its fixed opposite endpoint; the moving handle changes sides. At exact
equality retain one frame. Release commits once; capture loss restores the preview. Numeric
fields are in asset-native frames, end exclusive. A blank Sample end
means asset end. Reset Sample Region restores the whole asset without
altering Loop parameters. Loop selection enables Forward when mode was
None; existing Forward/PingPong modes remain unchanged. Effective looping
uses the intersection of authored loop and Sample regions; an empty
intersection behaves as None without changing authored fields.

Trim... physically retains the Sample region (not merely the reachable
loop interval). Confirmation gives the frame counts and new float WAVE
size; Cancel leaves the payload unchanged. The exact decoded PCM becomes
a new song-owned asset, with region reset and loop endpoints clipped/rebased.
A collapsed loop becomes None. Trim cannot be undone; confirmation warns
that both Undo/Redo histories are cleared. A pending owned Sample with no
persisted reference is trimmed entirely in memory, with no Save or Save As;
the song remains modified. Otherwise Trim saves the entire song; an untitled
song with a linked Sample prompts for Save As. Eligible exclusive owned files are retired
only after successful commitment; linked/shared/uncertain originals are
retained and reported with a reveal-file link. Other Samples are not
modified. The new encoding may be larger than a compressed source.
Full-region Trim is disabled; cancellation and failed commitment preserve
existing history.

Sample Test has the same Hold/Latch Caps Lock contract as Synth Test,
including press-specific Note Off, neighbour suppression when latched,
and independent voices even when repeatedly striking the same key. A
non-looping sample can end naturally while the Test control retains its
voice identity for future note cuts; held Sample keys are not treated
as automatically persistent. The adjacent-note rule is driven by the
NoteOn event's policy flag, never by the Sample controller reading
Caps Lock or Loop Mode.

Editing region or loop frame fields and leaving focus commits the edit,
as does waveform mouse release. For unchanged PCM the Sample editor sends
ordered updates to continuing voices, preserving actual PCM position and
PingPong direction wherever reachable; otherwise restart the source at the
Sample start within the same voice. Pitch and note age are retained; retired
voices are not recalled. Encoding replacement retains the explicit restart
policy. Provisional mouse movement does not update sounding voices. F8 stops playback, but does not falsely rearm still-held physical keys.
Deactivating the dialog releases its momentary notes; its latched voices
continue while the user edits, and closing it cuts all remaining voices. Sample metadata,
not a cached preview-only loop, remains the source of truth for every
transition.

## Sample storage relocation

In a saved unpacked `.hm.json` song, Sample Editor **Move...** selects an
explicit destination for retained encoded audio. Start in the owned PCM
directory if present, otherwise manifest parent. Unsaved/packed workspaces
do not expose Move. Verified same-file selection is a no-op. Distinct
existing destinations require native authorization on Windows/Linux and
reference protection before destructive replacement. Windows keeps its
picker open on validation refusal; Linux may display an owned error after
portal closure. No second confirmation after native acceptance. Other
providers retain strict non-destructive policy.

Move saves all authored changes like Ctrl+S, clearing the main-window dirty
indicator immediately. The local history step does not restart audition for
unchanged audio. Undo/Redo crossing a Move boundary saves the resulting song;
ordinary local edits remain in memory until Save. The usual modal-return
song checkpoint remains. Retirement warnings identify an original that
could not safely be removed. See [Sample storage](sample-storage.md) and
[tiered Undo/Redo](tiered-undo-redo-design.md).

## File menu and unsaved changes

The desktop File menu offers New (`Ctrl+N`), Open (`Ctrl+O`), Save
(`Ctrl+S`) and Exit (`Ctrl+Q`). These shortcuts are handled by the window
only after the focused control has had an opportunity to handle its key event,
so pattern-editor key bindings take precedence on conflicts. File -> Exit uses
the normal window-close path: when the document is dirty, the existing
save/discard/cancel confirmation can prevent closing, just as it does for New
and Open.

Dialog action rows are anchored at the lower-right of their windows using a
flexible content area and a bottom button row, including in resizable import
and sample dialogs. Standard accept/confirm buttons are the Enter defaults,
while Cancel (or the Sample editor's Close button) responds to Escape.
Risky confirmations deliberately use the negative action as both the Enter
default and Escape action. The shared [dialog action ordering policy](#managed-dialog-action-ordering)
is independent of those keyboard roles. In the
unsaved-changes confirmation, the actions are **Yes / No / Cancel** on
Windows, KDE and fallback, **No / Cancel / Yes** on macOS, and
**Cancel / No / Yes** on GNOME,
with Alt+Y / Alt+O / Alt+N access keys. Yes is initially focused and is the Enter default,
Cancel is the Escape action, and No explicitly discards unsaved changes.
File → Open now opens its picker **before** prompting: canceling the
picker does not prompt to save; a chosen usable path is only loaded
after the existing save/discard/cancel guard permits replacement.
A failed load preserves the current authoring document and save mode.


### Managed dialog action ordering

The managed horizontal footer policy (arc #119) uses
`DialogActionLayout.CreateButtons` with existing button instances and explicit
semantic roles. The role is not derived from the caption, result type, current
position, or keyboard default. The role vocabulary is:

- **Accept**: the primary affirmative closing action, including irreversible
  Trim/Conversion and closing “Apply”.
- **Alternate**: another closing choice (e.g. Absolute paths, when Relative is Accept).
- **Cancel**: abandon the operation (including No in a binary confirmation).
- **Discard**: proceed without retaining changes (e.g. No in Save/Discard/Cancel).
- **Apply**, **Help**, **Reset**: nonclosing commit, assistance, and reset respectively.

The following orders are left-to-right, filtered to actions that exist:

| Policy | Role order |
| --- | --- |
| Windows / fallback | Reset, Accept, Alternate, Discard, Cancel, Apply, Help |
| KDE | Help, Reset, Accept, Alternate, Apply, Discard, Cancel |
| macOS | Help, Reset, Apply, Discard, Alternate, Cancel, Accept |
| GNOME | Cancel, Help, Reset, Apply, Discard, Alternate, Accept |

GNOME follows its HIG by placing Cancel first in a left-to-right footer
and Accept last, whereas macOS places Cancel immediately before Accept.
For Heresy's shared horizontal footer, GNOME's other roles retain their
relative order, including nonclosing Reset. In particular, the graph-aware
import plan is Cancel / Reset / Import on GNOME and Reset / Cancel / Import
on macOS. Binary Accept/Cancel remains identical on those two platforms.

Ordering is stable within a role. Multiple actions sharing a role keep their
declaration order. Each action identity must be unique. The ordered children
also provide the normal Avalonia tab traversal for footer buttons with equal
TabIndex; the layout does not rewrite content navigation, IsDefault, IsCancel,
focus, captions, access keys, enabled state, or click handlers.
`ConfigureButtons` remains a separate keyboard-role helper.
`Create(content, actions, margin, spacing)` remains usable with arbitrary
action surfaces; the pure `DialogActionPolicy.Order` and horizontal row helper
can also be used with custom grids.

Runtime Windows and macOS select their own policies. Linux consults
`XDG_CURRENT_DESKTOP`, a colon-separated list; empty/whitespace tokens are
ignored, and the first recognized token wins. Exact case-insensitive
identifiers are KDE, Plasma (KDE policy), and GNOME (GNOME policy); for example
`ubuntu:GNOME` selects GNOME, `KDE:GNOME` selects KDE, and `GNOME:KDE`
selects GNOME. An explicitly nonempty list with no recognized token selects
Windows-style fallback without consulting potentially stale legacy indicators.

Only when the primary list is absent or effectively empty, check
`XDG_SESSION_DESKTOP`, then `DESKTOP_SESSION`, using the same exact identifiers
as single values (not colon lists). The first recognized named session wins.
If neither identifies a supported desktop, `KDE_FULL_SESSION=true` (exact
case-insensitive value after trimming) selects KDE. Other values, including
false, 0 and 1, are not accepted. Otherwise use Windows-style fallback, as
on unsupported runtime platforms. No inference from display server,
window manager, distribution or toolkit is made. The centralized adapter
and pure resolution are testable without modifying global process environment.

These are convention-informed Heresy footer layouts, not complete native
button-box imitations; no additional left-side groups, native widgets or
dependencies are introduced. References: [Windows keyboard guidance](https://learn.microsoft.com/en-us/windows/win32/uxguide/inter-keyboard),
[Apple alerts](https://developer.apple.com/design/human-interface-guidelines/alerts),
[GNOME dialogs](https://developer.gnome.org/hig/patterns/feedback/dialogs.html),
[Qt button-box conventions](https://doc.qt.io/qt-6/qdialogbuttonbox.html)
([horizontal role order](https://codebrowser.dev/qt6/qtbase/src/gui/kernel/qplatformdialoghelper.cpp.html)),
[XDG desktop identifiers](https://specifications.freedesktop.org/desktop-entry/latest/recognized-keys.html),
and [KDE session variables](https://planet.kde.org/ivan-cukic-2026-09-07-replacing-startplasma-with-shell-scripts-or-dinit-part-1/).

All managed multi-action dialog footers use the shared policy (D1 and D2).
ConfirmDialog, both ErrorMessageDialog confirmation variants and the shared
IrreversibleSampleOperationDialog for Trim and Conversion were migrated first.
The single OK acknowledgement keeps its original footer and both keyboard
roles. Simple decision-only prompts explicitly focus their intended default
button on opening, independent of position. Ordinary confirmation remains
affirmative by default; managed risky confirmation defaults to and focuses
No/Cancel, and irreversible operations explicitly focus Cancel. Text-entry
and editing dialogs retain their content focus behavior. Native pickers and native Windows message boxes retain their
own platform order and behaviour. The application-wide
[dialog action inventory](dialog-action-inventory.md) names every audited
managed window/footer and the intentional exclusions. A new multi-action
managed footer must use the shared policy; preserve custom content/reset
groups, keyboard contracts and geometry rather than imposing a uniform
keyboard default. In the missing Sample recovery dialog neither lookup
method is preferred: both lookup buttons have Alternate role in declaration
order (Choose File, Search Folder), with Cancel first on GNOME and last
elsewhere. Cancel has initial focus and IsCancel, but no action has IsDefault. Enter activates only the focused button. Instrument Filter's
ordinary Close/OK validates and accepts edits while custom Escape cancels;
OK is the enclosing dialog's fallback default, yielding to Apply Overrides
within the editor's existing focus scope so two buttons are never default
simultaneously. Plain Enter from the stage list runs validated OK explicitly
because the native list control otherwise consumes that key. Speaker Filter
Chain uses a multiline editor and explicit closing Apply chain, not a
global Enter default; Escape cancels through its Cancel button. Alternative choices retain semantic order even when
the preferred keyboard default changes; disabled actions retain their slot.

Managed dialog action captions use explicit unique access keys within the
dialog: `O_K`, `Ca_ncel`, `C_lose`, `S_ave`, `_Accept` are the common
baseline. Yes uses Y and No uses O (so Cancel can consistently use N).
Assign other static action captions distinct mnemonics, including secondary
selection and sorting buttons. Repeated speaker actions use the 1–8 keys
according to physical output row; repeated graph-plan cell actions remain
row-local keyboard navigable controls, not duplicate window-wide mnemonics.
Native controls and modeless/embedded editor command surfaces are outside the
managed modal action contract. Do not bind a generic Enter handler over a
multiline editor or an unrelated control's editing keys. In Convert Sample,
plain Enter from the focused format list explicitly accepts only a ready,
enabled candidate via the same path as OK. The speaker output table uses a
single Grid for column alignment; long filter catalogue help scrolls at small
sizes so the action row remains accessible.

## Pattern and Sequence views

Opening or creating a data pattern switches the main workspace into pattern
mode rather than opening a modal editor. The pattern grid edits semantic note
(empty/start/off/cut), Source, Volume and effect columns directly; Start notes
carry pitch/playback-speed/mixdown while Source is independent pattern-cell data.
CUT/OFF display an empty Source field and do not update playback Source memory,
even if a Source ID is stored. Retain that authored value in persistence,
clipboard and Undo/Redo; replacing CUT/OFF with a Start note using a mask
that excludes Source reveals it again. Source-only cells still select a
remembered Source. Explicit Source edits and edit masks continue to operate
on the stored value; reference analysis retains dormant IDs for restoration
and copy/import correctness.
A fresh Pattern Editor initializes Current Source from the first Start
note with a resolvable explicit Source, in row-major order, preferring the
Source column over an inline start-note source. Skip unresolved, CUT/OFF,
empty and source-less events and continue scanning. If none qualifies,
retain the previous default policy. Restored navigation state takes
precedence; initialization does not edit the Pattern.
The editor exposes row/channel dimensions plus minor/major row-highlight
intervals and warns before shrinking dimensions when populated cells would be
discarded. The Back control is fixed at the left of the editor header; the
Pattern name and toolbar controls through **Apply layout** are in a horizontally
scrollable area with an automatic scrollbar (hidden when there is no overflow).
The scrollable region always measures an extra bottom gutter for the scrollbar,
including when it is hidden, so narrow windows do not cover the lower halves
of inputs and resizing does not change the header height.
Double-clicking the displayed Pattern name **or pressing unmodified F2
while a tracker grid cell is focused** overlays the existing editable text field
containing its current name. Losing focus or pressing Enter commits a nonblank
rename through `SongTreeEditor.RenameObject` (synchronizing all document-tree
placements without an audio revision); Esc cancels and restores the label.
In Sequence projection mode, renaming edits the underlying current Pattern
rather than renaming the Sequence or changing its order.

Pattern row divisions are presentation rather than typography: major/minor
rows use translucent background bands instead of bold text. The shared
`UserInterfaceConfiguration` currently defaults major rows to ARGB
`80808080` and minor rows to `40808080`, allowing the neutral grey to blend
lighter in dark themes and darker in light themes.

Opening or creating a data sequence likewise switches the main workspace into
an arrangement-list editor. Sequence entries remain ordered `(PatternId,
StartRow)` references rather than duplicating pattern data. The editor can add
live data or script patterns, replace an entry's pattern, edit its non-negative
start row, reorder/remove entries, and explicitly mark the sequence as the
song's `RootSequenceId`. Creating a sequence does not implicitly make it root.
Broken pattern references are preserved and projected through tombstones; their
start row remains editable and they can be repaired by selecting a live pattern.

There is only one tracker-pattern editor implementation. When opened for a
single `DataPatternDefinition`, its display-row context maps directly to that
pattern. When opened from a data-sequence order, the same `PatternEditorControl`
is instead given a sequence context plus the order that should receive initial
focus. That context flattens the sequence's declared data-pattern entries into
adjacent display rows, respecting each entry's `StartRow`, while every display
row resolves back to the original live `(DataPatternDefinition, local row)`.
Scrolling or cursor paint-down can therefore cross a pattern boundary directly;
editing never creates sequence-local copies. Repeated references to the same
pattern are multiple projections of the same object, so an edit is refreshed in
every visible occurrence. Script-pattern and missing-pattern orders remain
visible as non-editable segment separators rather than being silently hidden.
The sequence projection follows declared arrangement order; it does not attempt
to predict runtime Bxx/Cxx jumps or pattern-break control flow, which remains a
Core sequencing concern. The Back control becomes **← Sequence** and returns to
the arrangement list.

During realtime playback, row highlighting and Follow track the Pattern
being played directly, or the current direct Pattern order when playing a
Sequence. If a note invokes a flattened Pattern or Sequence sound source,
its internally generated rows do **not** replace the parent editor's playback
position. The nested music still runs on the shared clock, including its
independent timing and effects; this distinction affects UI tracking only.

Follow uses the actual laid-out row bounds, including Sequence separators.
An offscreen or partly visible new row is centered; a fully visible row
above the viewport center leaves the offset unchanged. Crossing the center
from above centers the new row. When both previous and new row centers are
below the center, the signed center-to-center delta preserves the previous
row's screen position. At the bottom edge, an immediately succeeding
display row is allowed to start outside the viewport when the previous
row is fully visible below center and its clamped center delta would
bring the successor fully into view. This preserves bottom tracking after
F7 or manual scrolling, including across Sequence separators. Other
offscreen transitions still center. All offsets clamp to the scroll extent; horizontal
scroll and the edit cursor are unchanged. F7's initial highlight instead
reveals the requested row by the minimum vertical distance, leaving a
fully visible row where it is. Re-enabling Follow with an existing mapped
playback highlight uses the same minimum-distance reveal, regardless of
which Follow shortcut or checkbox enabled it. Later advances use the
ordinary policy. An oversized row on initial reveal keeps an overlapping
viewport or reveals its nearest edge. Other first highlights (including
enabling Follow without a mapped playback row) and unavailable previous
row geometry use centering. Rapid ordinary updates may coalesce; repeated
Pattern occurrences retain nearest-viewport selection.

External changes to the measured grid viewport height (including the
compilation progress row, window size and splitters) preserve the visible
anchor row's distance from its nearest vertical edge: a row below
center remains bottom-relative, a row above center remains top-relative,
and a centered row remains centered (half the signed height delta).
Classify against the old viewport. If a shrink would carry an edge-relative
row across the new midpoint, stop at that midpoint; subsequent resizing
treats it as centered. Without a center snap or range clamp, reversing a
resize restores the original offset. The followed playback occurrence
takes precedence when Follow is active; otherwise the edit cursor is the
anchor. An absent or offscreen anchor leaves the top-relative position
unchanged. Clamp the desired offset once against the new extent and
preserve horizontal scrolling; no persistent anchor compensation is
performed after clamping.
This also handles F7's initial reveal immediately before the progress bar
appears, without special-casing the progress bar or changing playback.

Script patterns and script sequences can also be created directly from their
respective document panes and are edited by one shared main-workspace script
source editor. Script-pattern authoring exposes the same row/channel and
minor/major-highlight layout values as other pattern definitions; script
sequences can be explicitly selected as the song root. Both Sequence editors
show the current root status (● Song root / ○ Not song root) in their header,
with **Set as Song Root** disabled when already root. Root assignment and
local Undo/Redo refresh the status. Opening a script-pattern
order from a data-sequence arrangement opens that script source editor with
**← Sequence** navigation rather than creating a second tracker representation.

## Script editor and diagnostics

Persisted script source remains ordinary restricted-C# text. Script editing now
uses AvaloniaEdit. The desktop `App.Initialize()` must register the
AvaloniaEdit Fluent style resource
(`avares://AvaloniaEdit/Themes/Fluent/AvaloniaEdit.xaml`) after the
application's Fluent theme; the general Avalonia theme does not supply
AvaloniaEdit's text-control template. Omitting this style produces a blank
reserved editor area despite the source control being present. A desktop
initialization regression checks that the actual App registers the theme.
Its `TextDocument` always contains the canonical source
including literal `_O(id)` expressions. Roslyn semantic analysis supplies the
raw source spans for actual Heresy object lookups; comments, string lookalikes
and shadowed helper calls do not become references. A custom
`VisualLineElementGenerator` replaces each semantic lookup only in the visual
line with one named `FormattedTextElement`. That visual element has visual
length 1 while consuming the complete raw `_O(id)` document span, so the object
name behaves as one editor token without introducing a second editable string
or a second coordinate system. AvaloniaEdit therefore keeps native caret,
selection, clipboard and undo behavior against valid raw restricted C#.
Current live names are projected without rewriting source, tombstones retain
their last-known names, and unresolved references display their canonical raw
ID.

Live authoring analysis also retains an incremental Roslyn syntax snapshot.
Each text change uses `SyntaxTree.WithChangedText`, allowing Roslyn to reuse
unchanged syntax while still returning an error-tolerant tree and diagnostics
for incomplete code. Valid semantic references and highlighting elsewhere in
the document remain available while another expression is being typed.

The script editor now builds syntax-highlighting spans directly from that same
Roslyn tree. Keywords (including contextual keyword spellings), string/character
and raw-string literals, interpolated string text, numeric literals, comments,
disabled/preprocessor text, and semantic object references receive distinct
highlight kinds. Comment/directive and object-reference spans take precedence
over nested lexical spans. In particular, the complete raw `_O(id)` source span
is emitted as one `ObjectReference` highlight rather than separate identifier,
punctuation and number spans. A `DocumentColorizingTransformer` clips those raw
spans to each `DocumentLine` and applies them with `ChangeLinePart` after
AvaloniaEdit has run the object-reference element generator. Consequently a
generated one-column object-name element is styled through the exact Roslyn
source span that produced it, while ordinary source remains normal
`VisualLineText`. Multi-line comments/raw strings are naturally colored a line
at a time.

Compiler diagnostics now use the same raw-coordinate model for in-editor
adornments. Diagnostic spans are normalized to the current document before
rendering; non-empty spans retain their source range, while zero-length Roslyn
diagnostics (such as an expected token at end-of-file) expand to a visible
one-character anchor when the document is non-empty. An AvaloniaEdit
`IBackgroundRenderer` asks `BackgroundGeometryBuilder` for the visual rectangles
corresponding to each raw span and draws severity-colored wavy underlines on the
text layer. Because the geometry builder resolves through the completed visual
line, a diagnostic covering a raw `_O(id)` span automatically underlines the
single generated object-name element rather than assuming one visual column per
source character. Error, warning and informational diagnostics use distinct
marker colors.

Diagnostic markers also drive hover help and navigation without invoking Roslyn
again. Pointer movement is converted by AvaloniaEdit from the rendered editor
position back to a raw `TextLocation`/document offset, then the current marker
catalog is queried for diagnostics covering that offset. The lookup is tolerant
of the end boundary of a diagnostic span so both halves of a generated
one-column object-reference element map back to the same hover. Overlapping
diagnostics are aggregated in severity order and shown in a pointer-positioned
tooltip containing severity, diagnostic code and message. The tooltip is cached
while the same diagnostic set remains under the pointer and is cleared
immediately when analysis refreshes or the pointer leaves the editor.

The persistent diagnostics list below the editor renders each diagnostic as a
clickable row. Activating one maps its *original* Roslyn span back into the
current AvaloniaEdit document, selects that range, moves the caret to its start,
scrolls the source location into view and focuses the editor. Navigation
deliberately uses the original span rather than the normalized visual-marker
span: a zero-width diagnostic at end-of-file therefore navigates to EOF even
though its squiggle is anchored to the preceding character for visibility.
Out-of-range stale spans are clamped to the current document. Object-reference
summaries remain non-interactive informational rows beneath the diagnostics.
The shared script editor continues to run the full restricted-C# compiler
validation without assembly emission/loading.

Core remains Roslyn-free through `IScriptObjectReferenceAnalyzer`. With no
analyzer, `SongReferenceAnalyzer` retains the conservative opaque-script
fallback. The authoring workspace supplies the Roslyn adapter for Save/Save As,
so persistence can retain tombstones referenced by real `_O(id)` expressions
while pruning tombstones mentioned only in comments or strings. If analysis is
unreliable because of syntax/reference diagnostics, the opaque safety fallback
remains active and tombstones are conservatively retained.

Script Pattern and Sequence definitions use the same incremental recursive
timeline as data-driven objects. Restricted-C# scripts are compiled through
the Roslyn scripting boundary into invocation-local cooperative iterators,
not eagerly evaluated into a full-song `NoteSchedule`. Pattern scripts
produce raw `NoteEvent` steps consumed by the common timing/effect processor;
Sequence scripts select the next order via `GetSequenceEntry(absoluteIndex,
sequenceIndex, previousSequenceIndex)` and may continue indefinitely.
The helper surfaces include `_O(id)`, `Note`, `Off`, `Cut`, `Tempo`,
`Speed`, `Play` (for Sequences), and deterministic `Random`.
`System.Math` is permitted; disallowed framework access, allocation,
async/exception control and other unsupported language features are
rejected with scripting diagnostics. Script loops yield cooperative
progress checkpoints and retain resource/iteration budgets so an
unbounded source need not block rendering. Generated state and seeded
randomness are scoped to an invocation, allowing deterministic
reconstruction when private sources are rewound.

The current song execution bridge is
`PreparedIncrementalPlaybackFactory`, not the removed eager
`SongScheduleCompiler`. It supports root or explicitly requested
Pattern/Sequence invocations with order/row starting positions, and
prepares restricted-C# generators for lazy invocation. A script is
evaluated only when musical progression reaches it; the resulting
event stream stays incremental throughout realtime playback and
export. Errors from invoked scripts remain surfaced through the
compiler/runtime diagnostic paths, and script layout/source edits
remain audio-affecting.

## Instrument tone grid

The Instruments pane creates `InstrumentDefinition` objects and now uses
**one unified eleven-column tone grid**, with implicitly managed
ToneSpecifications and ToneTable references. The additional per-tone
NNA and Filter fields are described in
[instrument tone grid](instrument-tone-grid-model.md). Divisions and Offset are
the pitch-to-index lookup parameters used by the renderer. The
top blank row creates/overwrites a mapping when the entire row loses
focus; rows descend from the highest regular pitch, with additional
mapped out-of-range indices highlighted translucent red (ARGB
`40FF0000`). Select a row and press Delete to remove its mapping.
Each mapped row chooses any live sound-producing Source (including
sample, FM synthesizer, instrument, pattern and sequence), one
logarithmic **Pitch** offset, and Volume, Pitch, Panning and Filter
envelope overrides.

The two nearest-note columns are derived from the **instrument's actual
Divisions and Offset**. The closest conventional 12-note chromatic
pitch is named (C, C♯, etc.), followed by one `+` or `-` for
**each instrument index step** away from that chromatic note's nominal
index. This notation is not tied to 48 divisions per octave.
Chromatic ties favor the lower pitch. The editable Pitch column is
`log2(pitch multiplier)`. Its adjacent note dropdown offers exact
instrument-grid pitches within ±0.3 of that logarithmic offset.
Typing a Pitch offset automatically highlights the nearest note
**without changing the entered value**; choosing a note explicitly
snaps the multiplier to the exact value.

Source and envelope selectors start with a clearing option. A row
without a Source keeps its pitch/envelope edits **only while the current
editor instance remains open**; it is not persisted to the song.
Assigning a Source automatically publishes the row to Core; removing
it restores the silent mapping while retaining the editable draft.
Shared Core tone specifications are copy-on-write, and equivalent
active specifications are interned when publishing, avoiding stale
indices and unintended modifications to other rows. Playback's
frozen document snapshots remain isolated from subsequent edits.
See [tone-grid implementation](instrument-tone-grid-model.md) and
[historical redesign snapshot](ui-editor-redesign.md).

## Node envelopes and FM envelope editing

Node envelopes are first-class shared objects in the **Envelopes** pane.
Ordinary New Envelope creates a `NodeEnvelopeDefinition` with a piecewise
linear sequence of time/value nodes, indexed sustain start and end points,
and Forward/PingPong looping. Script Envelopes remain a distinct supported
authoring type. The standalone Envelope editor and the FM synth's Envelope-node
inspector both use the same **interactive node graph** and auxiliary
node-list editor for precision.

The node graph displays connected linear segments, faint vertical
guides and the sustain band at ARGB `#40808080` (25% gray opacity).
None mode has no sustain band or looping. Vmin/Vmax controls define
a persistent, fixed vertical scale with 5% padding above and below,
independent of actual node values. Click within 4 pixels of a node to select
it; the selected node gets two small brackets. Dragging a node edits
its time and value (without crossing neighbours), while the time of
node zero remains fixed at zero. Double-click a node to delete it,
or double-click a line to insert a new node at its closest projected
point. Deleting the first node re-bases the remaining times to zero;
the last surviving node cannot be deleted. All operations commit
atomically through the shared envelope document revision path.
The sustain highlight uses `#40808080` and its endpoint guides are
3 pixels thick, versus 1 pixel for ordinary guides. Even a single-node
sustain is visible. Each vertical guide has a 5-pixel-wide drag target
(2 pixels to either side). Hover over an endpoint shows `SizeWestEast`,
and hover over another guide shows `Ibeam`. Cursor shape stays fixed
during capture. Dragging either boundary moves only that boundary,
crossing and reordering the two indices when necessary. Dragging any
non-endpoint guide—inside or outside the sustain region—defines
a new interval in either direction; self-drags do nothing. Double-clicking any vertical guide away from
its node sets a single-node sustain, whereas double-clicking the dot
deletes the node. Sustain drags preview before a one-time commit on
release and cancel if pointer capture is lost. When one of two distinct
sustain endpoints is selected, **Match** appears below the graph and
copies the opposite endpoint's value only when they differ.

The graph is one focusable tab stop. It selects node zero on first
keyboard entry; subsequent entry retains its selected node. Arrow keys
select a spatial neighbor (nearest in the requested 90-degree sector,
falling back to the forward half-plane for cardinal directions;
diagonals require both axes). At an edge selection stays put.
Alt+arrows nudge by one graph DIP and Shift+arrows by 25 graph DIPs
on the current transform; physical keypad 2/4/6/8 are cardinal equivalents
and 7/9/1/3 are diagonals, with either Num Lock state. Dedicated
Home/End/Page keys are not aliases.
Horizontal nudges preserve node zero, strict neighboring time bounds,
and the sticky domain; vertical nudges preserve the existing unrestricted
finite-value policy. Tab/Shift+Tab leave the graph normally.
The compact open brackets remain visible for text-driven selection,
with a contrasting theme-aware stroke. Selection alone creates no revision.

The node-list editor accepts one `timeSeconds, value` pair per line, using
invariant-culture decimals. Node 0 must begin at zero and all later times
must strictly increase. Values are unrestricted finite scalars. Sustain
start/end indices and loop mode are edited separately; **Apply envelope**
validates all fields atomically and creates an audio revision only for an
actual change. Invalid input does not change the live Envelope. This
precise text editor complements the implemented interactive node graph,
which replaces the obsolete ADSR numeric fields and drag caps; see
[node-envelope design](node-envelope-design.md) and
[envelope graph](envelope-graph.md).

Creating a new FM Envelope node leaves its reference unassigned
(`ObjectId.None`), even if Envelopes already exist. Its dropdown starts
blank, with italicized **New...** first, then **(None)** and existing
Envelopes. New... creates a shared **node envelope** in the document's
Envelopes section and assigns it without leaving the FM editor. Clearing a
reference does not delete the shared object. Unassigned FM Envelope nodes
serialize as ID 0 and evaluate to silence; import skips their absent
dependency. Import copies node envelopes and Script Envelopes as their
original types, preserving each node curve or expression.

## Tracker keyboard

The note field supports direct tracker-keyboard entry. A current toolbar Source
(sample, instrument, pattern or sequence) and base octave are editor state; the
toolbar Source is not implicitly written when a note is entered. The physical-
layout convention is the familiar chromatic tracker piano:
`Z S X D C V G B H N J M` spans the lower octave and
`Q 2 W 3 E R 5 T 6 Y 7 U` the next, continuing through `I 9 O 0 P`.
Tracker piano entry is driven from Avalonia's layout-independent physical-key
codes rather than produced text, so changing the operating-system keyboard
layout does not move the musical keys: the physical QWERTY `Z` position still
enters C even if that key currently produces some other character. Entered
pitches are stored as semantic pitch multipliers relative to Heresy's existing
C4 reference convention, so multiplier 1.0 is displayed as `C-4`. Pitches
within 0.1 cent of the nearest equal-tempered semitone use its unmarked tracker
name; pitches farther from it but within 5 cents add a superscript `⁺` (sharp)
or `⁻` (flat) immediately after the octave. Farther pitches use the numeric
multiplier fallback. Hover over a detuned Note/Octave to see the round-trippable
stored multiplier and signed cent difference; the display never quantizes
playback or the stored note. `1` enters note cut and
backtick enters note off. The tracker note-entry **skip value** starts at 1.
The toolbar's integer Skip spinner accepts 0–128 rows to advance after a
recognized note/cut/off entry; its width is measured using a hidden prototype
with value 128 under the active theme and font. Physical Alt+0 through Alt+9
remain convenient shortcuts for the corresponding presets and synchronize the spinner. Skip 0
leaves the cursor on the same row; other values move as though Down were
pressed that many times, clamping at the final row and crossing projected
sequence-pattern boundaries (including channel clamps at narrower intermediate
Patterns). Chord entry and completed field-clearing actions use the same Skip.
The selected value is retained when switching standalone patterns.
Without Shift, physical key auto-repeat continues inserting notes in
successive rows using this skip; while Shift is held, piano keys preview
without editing the Pattern. Once a piano key enters preview, its repeats
remain preview-only until the key itself is released, even if Shift is
released earlier. Non-piano Shift shortcuts (selection, Tab navigation,
clipboard actions) retain their previous behavior. Replacing an existing start note changes its pitch
but preserves its playback-speed multiplier and mixdown flag; Enter remains
available for the detailed semantic note dialog.

## Interactive Pattern recording

The Pattern toolbar initially selects Pause and P. Stop auditions without
writing notes. Pause authors notes with the configured Skip and auditions
them through the musical root. Replacing a note at the same stationary
cell cuts the earlier associated articulation; different cells use normal
NNA. Shift+piano remains a non-authoring held preview.
In the Note column, physical 4 (current channel) and 8 (whole row) audition
one stationary row and advance one row. While the automatic musical head
is scheduling rows, both commands are consumed without audition or cursor
movement, regardless of recording admission, monitoring, Follow, or editor
compatibility. A parked head and sounding release tails do not block them.

Click Play for ordinary PlayOnly, Record for moving recording with silent
scheduled backing, or the captionless joined **Play + Record** Bridge
for audible moving recording. In PlayRecord all three mode buttons are
checked. Play independently toggles scheduled backing playback, and Record
independently toggles recording admission: either half can be added to or
removed from the combined state. Turning off the sole active half returns
to remembered Stop/Pause. The Bridge selects both halves, or returns to
remembered rest if both are already active. All four icon buttons occupy
the same full-height central row, balanced by equal-height top and bottom
rows; the Bridge occupies only the bottom row under Record and Play,
with the theme's intrinsic button borders providing separation.
While a mode change is awaiting
the producer, the controls retain their last acknowledged checked state
and normal appearance; competing mode/traversal commands are ignored
except explicit Stop/panic.
PlayOnly retains the remembered Stop/Pause editing policy:
ordinary cursor/Skip entry is not quantized; live authored audition uses
the actual root channel's normal NNA where compatible. F8 stops all
voices and invalidates admission. The editor remains in remembered rest
when panic detaches the musical request, including while the persistent
output device is still open or retiring old sources. Clicking the Stop
button explicitly selects Stop and invokes the same global panic, even
from Pause or Stop. Shift+Escape's resting-mode toggle does not panic.

Ctrl+Space selects PlayRecord and Ctrl+Shift+Space selects Record on
Linux/Windows (Option instead of Ctrl on macOS). Shift+Escape returns
to remembered rest or toggles Stop/Pause while resting. Play from rest
uses F7; Record from PlayRecord continuously disengages admission while
retaining audible playback. Play from PlayRecord silences backing while
retaining recording. F5 continues the actual head in root-song traversal when
resolvable (Ctrl/Cmd+F5 always restarts). F6 restarts the editor Pattern
or Sequence from its beginning; Shift+F6 restarts the cursor Pattern at
row zero. F7 is a deliberate cursor start when not recording, or a
seamless disarm into ordinary one-shot traversal while recording.
Plain Escape exits: PlayRecord P continues standalone repeat, S
continues the actual arrangement one-shot, Record-only ceases automatic
progression without unmuting backing, PlayOnly continues unchanged.

P repeats the current exact Pattern occurrence, honoring its normal
StartRow; S follows the actual Pattern or Sequence until execution ends.
While recording, Follow is forced checked and disabled, the highlighted/
edit row follows presented playback, not the quantized destination, and
Left/Right and Tab select channels. Click another editable row to request
a jump at the next uncommitted natural row boundary without interrupting
the beat. In P an intentional click on another occurrence selects that
occurrence as the new repeat scope. Source, Velocity, chord and mask
controls remain available; click Note, Source and Volume mask headings.
With MIDI input connected, **MIDI Control** appears directly below Source
and defaults checked. Incoming raw Program Change 0 selects the first
Source, 1 the second, and so on through 127; larger ordinals than the
catalog contains select its last entry. The control applies in all modes
without changing the score, cursor, transport or already-held note.
Uncheck it to ignore Program Change while notes and bend continue. The
choice survives disconnect/reconnect and direct Pattern switching, not a
fresh independent editor. Only the active Pattern Editor receives these
events, regardless of OS focus; no replay or automatic output messages.
Options → MIDI Devices selects input and pitch-bend sensitivity only.
Choose an endpoint once, then a Group from the right-hand list if that
endpoint offers multiple addressable groups. A sole group is implicit.
When choosing another endpoint, the preceding group number is retained if
available on the new endpoint; otherwise group 0 is chosen if offered, or
the lowest available group.
The currently configured group and connection survive opening, Refresh,
unchanged OK and sensitivity-only changes. Select again / reconnect
explicitly chooses the displayed observation on OK; Keep current discards
the draft. None on OK clears input, and Cancel discards all draft changes.
If a selected group is not listed, its marked exceptional entry retains
the outstanding choice rather than silently selecting another group.
Unknown support is shown in the draft status and does not guarantee a
successful open.

Recording entry ignores Skip. On disengagement the prior ordinary Follow
preference returns; PlayOnly follows the highlight independently of the
edit cursor and permits ordinary cursor navigation.

A note sounds immediately and is authored at the nearest actual row start;
a midpoint tie snaps forward. On replay it sounds where authored. Explicit
PC Off/Cut follow the same rule. An eligible collision shifts previously
forward-snapped notes backward only if a contiguous free Note cell can
be reached; otherwise the incoming entry replaces the target. One gesture
and its correction form one Undo/Redo transaction, retaining independent
fields and effects. MIDI release does not write a Note Off. The real
producer may already have committed some sound; previously delivered audio
cannot be erased.

Sequence rows before an occurrence's configured StartRow are revealed
when execution deliberately reaches them; the configured start is still
marked by a dashed separator. Repeated references reveal independently.
A Script Pattern has a noneditable progress display during moving modes;
the exact currently presented Script occurrence's identity row (second
of four rows) uses the same playback highlight as Data Pattern grid rows.
Progress and highlight follow actual occurrence identity in ordinary or
recording playback and clear on departure. Input over a noneditable
target is audition-only, not a fabricated row.

## Gxx tone portamento and GFF snap

Gxx changes the **base pitch** of an ongoing note, without restarting its
sample, Synth, Instrument, private mixdown, or non-mixdown flattened
Pattern/Sequence source. A note in the same cell supplies the target; if
there is no playing source, the target note can start it instead.
`G01`–`GFE` glide continuously; **`GFF` snaps to the target at the
effect frame**. `G00` recalls the last G byte, including FF's snap mode.
`Lxx` combines that remembered pitch action with its volume slide.
Independent modulation (for example vibrato) continues.

For a flattened nested Pattern/Sequence the controller retunes existing
descendant voices and supplies the updated transposition to future notes,
including Instrument tone selection. Its Pattern-row timing is unchanged.
The editor warns only for effects that are still voice-specific and genuinely
inapplicable to the flattened logical source. For a precise architecture
contract see [effect operators](effect-operators.md).

Tracker users familiar with Impulse Tracker may notice that its GFF means
maximum *finite slide speed*; Heresy deliberately uses FF for an immediate
pitch switch. This comparison is a helpful usage note, not a compatibility
goal.

## Source and volume cells

Source is a separate tracker column and may be omitted. An explicit Source value
updates the remembered source for that mapped physical channel even on a row
without a note. A Start note whose Source field is empty uses that remembered
source; if the channel has never had a source, the note remains valid pattern
data but generates no playback start. Sequencing source memory survives later
pattern invocations in the same sequencing context, while mixdown children
naturally receive independent memory with their independent channel-state map.
During song compilation, Source selections are resolved as each row executes,
not precomputed for the entire pattern. Direct note entry and held-key
preview also support Pattern/Sequence Sources: unlike full playback, a live
event has no originating Pattern timeline to flatten into, so only the
temporary audition voice runs the child as a private recursive invocation.
That choice does not alter the saved note's Mixdown setting; normal
non-Mixdown playback continues to flatten into the shared timeline. A flattened Pattern or Sequence may
therefore change the mapped channel's remembered source before a later parent
row, even when the child merely selects a source without starting a note.
Source changes in skipped rows do not execute; standalone raw-note generator
callers retain their previous eager resolution behavior.
Pitched names and octave digits share the script editor's installed
monospace font selection and meet at their shared field boundary without
inter-field padding. Their text layout is independent of the cursor
outlines. Note focus outlines the entire pitched note, centred on its
glyphs; Octave focus outlines the octave text with 20% extra width.
The outer cell selection stroke also leaves content positions unchanged.
CUT and OFF use the full combined 66-DIP Note/Octave pitch-region
outline for either pitch focus stop, excluding Source, Volume and Effects.
Moving vertically preserves logical Octave focus through those rows.
Entering a pitched note there with a physical piano key promotes the
cursor to Note only if a pitch is applied (including across Skip).
Pitched rows use a narrower Note input region and wider Octave region
(including multi-digit/signed octaves); CUT/OFF retain the wider Note
region. The combined width stays constant, so Source layout and optional
indicator space remain unchanged. Pointer hits use the arranged input
columns, not the fitted cursor rectangles.

The cursor order is **Note-name → Octave → Source → Volume → Effect
Command → Effect Parameter**. The Octave digit is a separately focusable
subfield: when a pitched Note exists, physical top-row or keypad digits
change only its octave (preserving pitch class and other cell properties),
then advance by Skip within that same field. On CUT/OFF, physical piano
keys (including the number-row sharps) instead enter a pitch and promote
the cursor to Note when the Note edit mask permits it. With the Note mask
disabled, the cursor retains Octave. Other octave digits do not fabricate
or replace a Note, and blank rows retain their existing octave-input
behavior. Physical QWERTY comma/period positions do nothing in Octave
focus. Clicking any field moves the cursor there, including blank space.

Plain **Page Up/Page Down** moves the focused Pattern cursor by
`floor(grid viewport height / complete row height)` rows—the same effect
as repeatedly pressing Up or Down that many times. The row height includes
each row's top border, which is shared with the preceding row; the bottom
border is not counted separately. Navigation crosses flattened Sequence
Pattern boundaries, clamps the channel at every intermediate narrower
Pattern, and preserves the focused Note-name/Octave/Source/Volume/effect
subfield. Expanded effect strips collapse as with ordinary vertical arrows.
**Shift+Page Up/Down** extends the rectangular selection as repeated
Shift+Arrow presses would; plain Page leaves the existing selection
unchanged. The editor scrolls only as much as necessary to reveal the
new cursor and does not independently scroll a whole page of content.
**Ctrl+Page Up/Down** still uses the existing Pattern-boundary navigation
shortcut, not this viewport-based cursor movement.
When Source is already focused, clicking it again opens a field-anchored picker
wide enough to show full source names; `Alt+Down` opens the same picker.
Space copies the Source selected in the pattern toolbar into the field, `.`
clears it, and the Source field's right-click menu also provides **Clear**.
In the focused Note-name field, physical QWERTY-period (regardless of OS
keyboard layout) always clears the Note and the entire tracker/native effect
stack. It clears Source only when the Source edit-mask bit is enabled, and
Volume only when the Volume bit is enabled, even if the Note mask bit is off.
Disabled fields retain their values; genuine no-ops do not change the song
revision, and the cursor advances by Skip. Clearing from Source or Volume
focus still clears only that focused field. Effect-field punctuation remains
layout-sensitive and clipboard-region Clear remains a separate whole-cell
operation.

Volume is first-class pattern-cell data, independent of the effect stack. It is
stored as an optional normalized value and presented in the tracker grid as a
decimal `00..64` column (`..` means absent). Two decimal digits set the volume and
advance one row; `.` clears it and advances, so volume values can be painted
down rows even when those rows contain no new notes. After typing only the
**first** digit, the editor previews that new tens digit alongside **exactly**
the previously stored/displayed units digit (or zero for an empty cell),
without yet changing the song. **Every first digit `0–9` is accepted**,
including `7`, `8` and `9`; the intermediate two-digit preview remains
faithful to the typed tens digit and the displayed units digit, even when the
number exceeds the tracker maximum. When that Volume field/cell **loses focus**
(mouse or keyboard navigation, switching panes, deactivating the window or
leaving the Pattern editor), its preview is committed through the normal
validated Pattern volume operation, **clamped to `64` when larger**, without
advancing the row. For example, a provisional `68` commits as `64`;
`78`, `88` and `98` likewise become `64`. The editor never changes the
displayed units digit merely to obtain a valid provisional value. Two typed
digits also clamp (e.g. `65` or `99` → `64`) and advance one row as usual.
Pressing **Backspace after the first digit** cancels the provisional preview,
restores the exact previous field contents (including `..` for an empty cell),
and leaves focus, cursor, document and audio revision unchanged; a later
focus-loss event must not commit the cancelled digit. Programmatic cursor
redraws and unrelated editing cancellations are not interpreted as focus
loss; duplicate focus-loss notifications cannot publish the same edit twice.
The normal document/audio revision, notification and save/reopen path applies
to committed changes.

Pattern translation treats that single volume column differently according to
what the row does. For an ordinary `StartPatternNote`, the value is folded
directly into `StartNoteCommand.Volume`, keeping the common note+volume case
atomic and compact. A volume-only row, a note-off row, or a note used only as a
tone-portamento target instead emits `SetNoteVolumeCommand` for the current
note. Note off deliberately keeps the releasing voice attached to its physical
channel, so same-row and subsequent volume-column changes continue to affect
that voice throughout its release phase; more such changes may follow until the
voice ends naturally or is explicitly cut. A note-cut row is different: CUT
ends the current note immediately, so any volume value stored on that same row
is retained as pattern data but ignored during translation and does not alter
the channel's remembered note volume. A direct start volume is applied by
playback only after the source successfully resolves and starts, so a broken
source cannot seed the volume of a later note.

## Ordered effect stacks

Effects are projected as coloured tabs attached to the right edge of each cell.
Multiple effects remain in semantic application order and collapse into an
overlapping stack with a constant five-pixel reveal between tabs; the compact
effect control occupies only the effect column, so it cannot intercept clicks
intended for the note or volume fields and the cell clips the stack so it can
never bleed into a neighbouring channel. Hovering or tapping a stack expands it
over the cell into equal-width tabs side by side. Expanded tabs are right-aligned
when their combined width is smaller than the cell; when they need the full cell
or overflow it, they use the available width and left/right edge controls scroll
the strip on hover or tap. The expanded strip collapses on a click outside it,
or once the pointer moves more than five row heights beyond that pattern row.
Clicking the note, volume, effect-command or effect-parameter region places the
tracker cursor in that field; clicking a visible effect tab selects its logical
field while expanding the stack.

The tracker cursor treats an IT-style effect as two keyboard fields: command and
parameter byte. Typing a command letter replaces/creates a lone tracker effect
while preserving its existing parameter and advances one row; typing two hex
digits replaces the parameter byte and then advances, while `.` writes `00`
and advances immediately. This deliberately supports tracker paint-down entry
such as repeated `G` commands or repeated `15` parameters across rows whose
effect types differ. A collapsed cell containing multiple effects rejects direct
typing until Enter expands it. In the expanded strip, left/right traverse the
individual fields but clamp at the ends; up/down collapse and move vertically,
and Enter collapses in place. Native effects occupy one whole-tab keyboard stop
and ignore direct tracker typing. Enter on a selected native effect, double-
clicking its tab, or choosing **Edit Parameters...** from that tab's context menu
all open the same generic native-effect parameter dialog. The dialog is driven
by a framework-independent semantic edit model rather than effect-specific
Avalonia code: all current native effect shapes project named fields, reconstruct
the same concrete Core effect type, and rely on the Core constructors for value
validation. Clicking **Apply**, or pressing **Ctrl+Enter** anywhere in the
modal (including a focused multiline Filter-assignment field), submits the
same validated edit and closes the dialog on success. Invalid fields leave it
open with diagnostic text so the draft can be corrected and retried; **Cancel**
and Escape retain their normal cancellation behavior. Applying a change replaces
the selected stack member through the same stack-editing command path used by
the tracker UI.

The bottom status area uses a fixed-height content viewport equal to
**2.25 measured lines of its actual themed diagnostic font**, plus its
existing padding. Both diagnostic/status text and effect-specific keyboard
guidance remain **separate, vertically stacked text blocks** inside that
viewport. The vertical scrollbar appears only when the text (including
wrapped multiline messages) exceeds the viewport, stays visible while
overflow exists, and disappears when everything fits. Changing a message
or selecting a longer effect hint never resizes the Pattern grid; the entire
text can be scrolled into view. Font/theme changes update the measured
viewport height rather than relying on a fixed pixel estimate. Guidance is
shown only when the tracker cursor selects an effect field. Empty slots
suggest A–Z or right-click insertion; a single tracker effect describes
command/hex entry; a collapsed multi-effect stack says **Expand stacked
effects with Enter**; an expanded tracker effect describes Enter collapse;
and selecting any native effect says **Configure effect with Enter**.
Moving out of the effect field hides the guidance without erasing the
diagnostic/status line. Bad direct input continues to report the actual
failure in diagnostics (including collapsed stack and native-effect
restrictions), not on the transient guidance line. Mouse hover/tooltips
never replace the existing diagnostic text.

The same dialog also creates native effects. Creation adds a type selector backed
by the native-effect catalog, seeds a valid default instance for the selected
type, then renders exactly the same semantic parameter fields used for editing.
**Ctrl+Enter** is equivalent to the creation modal's **Insert** button too.

The Set Note/Channel Filter Stage Assignments assistant reads the current
multiline assignment script each time a Filter stage is selected. An
unambiguous last recognized comment (`# Filter: name`, `# name: description`
for a Filter, or a uniquely identifying `# stageName: description`) helps
choose the Filter/stage; otherwise the saved authoring hint and first available
stage are used. Existing individually valid assignments populate each numeric
or choice field; absent or malformed values use that Filter stage's defaults.
Opening the assistant never edits the script. **Update this stage's
assignments** changes existing matching parameter rows in place and adds only
missing rows beside them. Existing section annotations, unrelated comments,
other stages and manually authored text stay where they were. A new
`# stageName:` section comment is emitted only for a completely new stage
without assignments or a heading. Repeating the same update is idempotent.
If other script lines remain invalid, the assistant may still update the
unsaved draft and report validation errors; saving still requires the native
effect editor's strict validation.
All eleven current native effect shapes are available. `Alt+N` inserts a native
effect before the selected stack member (or into an empty effect column), while
`Alt+Shift+N` inserts after it. A tab's context menu exposes **Insert Native
Effect Before...** and **Insert Native Effect After...**; an empty effect strip
offers **Insert Native Effect...**. Native insertion is audio-affecting and
selects the inserted native tab immediately, including when it is the only effect
in the cell. The sequence-integrated tracker uses the same mapped cursor path,
so insertion edits the underlying shared pattern rather than sequence-local data.

Effect stacks can be edited without leaving the tracker keyboard flow. `Alt+Insert`
inserts a new IT-style slot before the selected effect; `Alt+Shift+Insert` inserts
after it and selects the new slot. A new slot is persisted as a musically inert
`...` placeholder rather than as a real `xx=00` command, because many tracker
commands use zero as effect memory and therefore are not no-ops. Parameter entry
may precede the command (for example, an empty slot can hold `.15`, then become
`G15` when `G` is entered). `Alt+Delete` removes the selected effect; when only
one effect remains, the expanded stack collapses back to the ordinary single-
effect view. `Alt+Left`/`Alt+Right` reorder the selected effect while expanded,
and `Alt+Home`/`Alt+End` select the first/last stack member. Expanded tabs may
also be dragged to reorder them. A tab's context menu labels tracker insertion
explicitly as **Insert Tracker Slot Before/After**, alongside native insertion
and **Delete**; all operations route through the same framework-independent
stack-editing commands.

Effect copy/paste treats the complete ordered effect list of one pattern cell as
the clipboard unit; note, Source and Volume data are never included or replaced.
`Ctrl+C` (Command+C on macOS) while the tracker cursor is in either
effect field copies the stack, and `Ctrl+V` replaces only the destination
cell's effects. The same commands are available as **Copy Effect Stack** and
**Paste Effect Stack** in effect-strip context menus; an empty strip still
offers paste so a copied stack can be placed into a blank cell. The clipboard
payload is plain text with a Heresy pattern-effects/version header followed by
the canonical polymorphic `PatternEffect` JSON representation used by document
persistence. Mixed native/tracker stacks, ordering and inert `...` parameters
therefore round-trip without a parallel clipboard schema. Copying an empty stack
and pasting it clears destination effects while preserving any note, Source or
Volume in that cell. A stack replacement is a no-op when values are identical;
changes involving only inert tracker placeholders advance document revision but
not audio revision. In sequence context, paste resolves through the same mapped
cursor and modifies the underlying shared pattern object.


## Native parametric effect authoring

The Pattern effect sticker's native insertion/editor dialog includes
**Parametric expression**. Select a destination (Global volume,
overall channel volume, spatial X, current note volume or linear
pitch units), specify a wall-time duration in seconds, write a
restricted scalar C# expression using `elapsedSeconds` and
`rowTime`, and choose whether to commit the terminal delta.
Validation happens before replacing the persisted effect; a
compilation failure preserves the existing stack and song
revision. This is independent of tracker effect-letter typing
and compatibility tick timing. See
[effect operators](effect-operators.md) and
[script programmability](script-programmability.md).


### Shared node-envelope workflow and audition validation

The standalone editor, FM graph inspector and modeless shared Volume
window can reference the same node Envelope object. Every accepted model
change notifies its mounted editors immediately. **Last accepted commit
wins:** if two views contain unsaved raw node text, accepting a valid
node edit in one replaces the other's pending text with the newly accepted
values. There is no Set nodes button. Node text commits on focus loss,
Save, or leaving the editor. Each node slot retains its full-precision
accepted coordinates and the last displayed tokens; ordinary formatting
uses up to four decimal places, with extra precision for colliding times
and tiny nonzero values. An unchanged coordinate token reuses the exact
accepted coordinate, even if the other coordinate was edited. Times are
stored at TimeSpan tick precision. On acceptance the records sort by time;
sustain indices follow surviving endpoint identities and are normalized
to ascending order. Duplicate times and a missing zero-time node are
invalid. Blank lines and lines whose first non-space character is # are
inert; routine synchronization preserves their positions between node
slots. This presentation state is editor-local, not saved song metadata.

When the number of node entries matches the accepted graph, invalid
lines retain their raw input and last valid coordinate baseline while
other valid edits commit as one validated curve. A graph edit of an
invalid node is refused; its text line is selected/scrolled into view,
red for one second and then fades to gray over one second. Changing
selection or focusing the text ends the flash. Other graph nodes remain
editable, including insert/delete, with the exception of deleting node
zero while any invalid line remains (rebasing would indirectly move an
invalid node). When structural changes leave an invalid list that cannot
be mapped, the graph dims and disables editing; **Replace invalid node
data** explicitly restores the accepted graph projection, discarding
the unmapped draft and inert lines. Correcting the entire text list
instead also restores synchronization. Save/leave/accept is refused
while invalid data remains, including the modeless Volume editor. On
refusal, focus the node textbox and select the first invalid line.
For unmapped text this uses the first parsing failure in source order,
or a relevant entry for a semantic curve error; an empty list has no
line to select. Hold the focused selection red for one second, then
fade over one second to the captured normal theme selection color
(typically the accent). The original brush is restored when the timer
expires or selection/focus changes. Graph edit refusal remains inactive
red-to-gray.

Double-click a valid node line to accept and focus its mapped graph node,
even if another line remains invalid. Text caret movement selects the
corresponding graph node without moving focus; graph selection highlights
its full line, excluding the newline, without scrolling the enclosing
editor or moving the graph beneath a pointer drag. Inert lines do not
select nodes.
Selection is inactive gray while text is unfocused and uses the
theme's normal brush while focused.

The **Scale** tool below the node text transforms the entire accepted
curve, not its display limits. Time and Value initially equal 1. **Multiply**
multiplies coordinates; **Multiply (%)** divides both inputs by 100 before
multiplying. Switching into/out of percentage mode converts the input
numbers without editing the curve. **Translate** adds both offsets (time
in seconds); a positive time shift inserts (0, 0), while a negative shift
clips at zero, interpolating the crossing segment at zero when needed.
Surviving nodes retain identity and clipped sustain/selection indices map
to zero. **Normalize (start/end)** sets total duration and value span to
Time and Value and offsets the first/last value to zero respectively.
Time and span targets must be nonnegative; a flat curve cannot acquire
nonzero span and a zero-duration curve cannot acquire duration through
normalization. Negative time multipliers, removing all nodes, nonfinite
results and tick-colliding timestamps are rejected; zero/negative value
multipliers are supported. Time is quantized to TimeSpan ticks. Scale
preserves loop mode, display range, and unrelated parameter drafts.
Invalid node text must be corrected before scaling; each actual transform
is one authored audio edit/Undo step, with no edit for an identity
transform. Scale inputs/mode are editor-local controls, not song data. Undo/Redo does not
rewind them. The Synth inspector retains the latest raw Scale text and
mode per shared Envelope for its editor session, including across
inspector reconstruction and node selection; percentage values are
restored in their existing units.

Loop mode is above both Sustain indices in the existing four-column
label/control Grid (maximum width 800); Vmin/Vmax now sit horizontally
beneath labels with a centered chain toggle. The toggle initially reflects
whether the accepted bounds satisfy Vmin = -Vmax, and is **not persisted**.
While linked, accepting either bound also writes the negative of it to
the other bound through one validated document change; enabling the link
recenters the accepted values using `(Vmax - Vmin) / 2`.
Turning it off makes no document change. The Envelope's Vmin < Vmax
invariant is preserved. Validated values commit on losing focus or when
leaving/saving the editor; another view's accepted edit refreshes all fields. Invalid entries
do not alter the song; the user can correct them before a guarded
view/close transition. In unlinked mode the two bounds form one validation
domain: a rejected bound stays in its textbox, and committing the opposite
bound re-evaluates both dirty values together. A valid pair is published
atomically in one history step; a nonfinite, equal or inverted pair
publishes neither bound. Ordinary focus loss never traps focus in a
rejected range field, so the companion can be edited. If Save or leaving
is refused, focus and full text selection return to the malformed bound,
or to the sole dirty bound for a relational error (Vmin when both are dirty).
An ordinary single valid edit still commits on its own, and linked mode
retains edited-bound/negation semantics.
Vmin/Vmax edits are display-only and do not
advance the audio revision; sustain, loop and node changes do. The
editors retain the same graphical control and standalone
**← Document** navigation.

Synth Oscillator and Noise inspectors also place a chain toggle
**between** Vmin and Vmax, using the existing linked/unlinked icons.
Unlike the shared Envelope display range, Oscillator/Noise values can
be equal or inverted; the default bipolar -1/+1 range starts linked.
The chain maintains symmetric opposite-sign bounds on each accepted
text edit and updates the companion field's Escape/focus-loss baseline.
Independent mode preserves the prior per-field semantics. One linked edit
makes one Synth graph replacement and follows ordinary live publication
and bounded audio-transition policy; no new persisted flag is introduced.

The automated playback regressions exercise both Forward and PingPong
sustain, Note Off release and eventual silence for direct FM graph
outputs and sample-backed Instrument tone volumes, including irregular
PCM block boundaries. Real desktop audio audition and native pointer
behaviour require a physical smoke pass and remain tracked in
[todo.md](todo.md).


### Graph time-domain refit and FM pitch envelopes

The graph preserves its expanded horizontal domain when its last node
moves left. Extending a node beyond the right edge expands the domain;
the right-aligned **↔** button refits it only when more than one pixel
of empty domain is visible. Refit changes the view, not the song.

FM synth frequency-modulating envelopes have a post-Note-Off voice
lifetime, even if the oscillator output is not amplitude-gated.
The finite release tail is heard before the FM voice retires.

## Global output oscilloscope

**View → Output oscilloscope** toggles a live dock around the current
main-window content without replacing the active document editor.
The scope starts hidden. It can dock on **Top, Bottom, Left, or Right**:
drag the scope title bar toward the desired edge and release. A
6-pixel `GridSplitter` between the scope and document allows resizing
its thickness; horizontal and vertical dock thicknesses are remembered
within the window session. The small × control closes it and
synchronizes the View-menu checkmark.

The display shows the newest **final SDL-queued output frames** with
one frame per physical pixel along the time axis, refreshing at approximately
30 Hz. The display does not synthesize or aggregate waveform peaks.
For left/right docking only, when the arranged scope pane width is
strictly less than one third of its height, the graph rotates clockwise
(+90 degrees) on the left or counterclockwise (-90 degrees) on the right.
Oldest-to-newest time runs down the left graph and up the right graph;
the amplitude axis rotates with it. At or above the threshold, or in
top/bottom docking, the normal left-to-right graph is retained. Docking
and resizing reevaluate the rule immediately. The header, speaker
selector and status line remain upright, and the editor remains attached.
An empty capture or stopped playback is blank (not invented silence);
actual underrun-inserted PCM zeros appear as a flat center line.
Mono has one blue trace. Stereo and surround default to overlaid
front L (blue) and front R (orange); the header selector can switch
to any individual speaker, including Center, LFE and rear/side
surround channels. The view is the actual interleaved speaker output
after all final processing, independent of the currently selected
instrument or song editor. See [audio output](audio-output.md).

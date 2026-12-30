# UI4b: Pattern grid surface — implementation checkpoint

## Base and scope

The starting revision is `5e94e617dd0ec2b73f6934bed4819f4ecbd719a6`
(tree `30d7f6a70d9e0b86d7e95365ce2e567a011f3f6a`), the UI4a
documentation successor to `f338591cfa1403ec38ec6b51b2f27f54ab3c37e8`.
PR #159 remains draft. The private Q1 fixture was verified against the
specified length and digest; it and all derived evidence remain outside Git.

UI4a's reference evidence remains in [the realization report](pattern-editor-realization-cost.md).
This checkpoint introduces reusable geometry, text shaping, actual
surface collection, a retained layer painter backed by live editor state,
and surface input, native transient interaction and focus/navigation wiring,
but **does not switch the production Pattern editor to the surface yet**. There is no claim of a native performance gain
or UI4b acceptance at this checkpoint.

## Existing authority and realization inventory

| Responsibility | Existing implementation / coupling | Conversion contract |
|---|---|---|
| Projection | `PatternEditorContext.Rows/Segments`, exact authored pattern/row plus Sequence entry, StartRow visibility | Remains authoritative; no visual-derived rows or edit availability |
| Realization | `RefreshGrid`, `AddRealizedRow`, `AddPrefixAndSuffix` construct whole native Grid, Border, TextBlock, strip/menu shells, including invisible prefix cells | Replace with one content extent, indexed bands, bounded cell/strip descriptors; no hidden old grid |
| Row geometry | `PlaybackRowBounds`, `ScrollCursorIntoView`, `ScrollHistoryRegion` use realized controls' translated bounds | Use geometry by logical display/channel address, including offscreen positions; history must retain existing policy |
| Focus/reveal | `FocusCursorCell`, recording focus transition, root Ctrl+Tab, preview release, focus-loss volume commit use focused cell or grid | Focus genuine surface; logical cursor is separate; reveal explicitly on actual navigation; manual scroll alone neither changes focus nor commits volume |
| Cursor/selection/playback | `ReconcileCellVisuals`, `PaintCellVisual`, `PaintRowHeader`; old/new symmetric differences, brush updates, selection rectangles | Reconcile state locally, invalidate current visible scene; no descriptor reconstruction for unaffected cells; UI2 current-state reconciliation unchanged |
| Content | `RefreshCell`, `RefreshUnderlyingCell`, `RefreshFlattenedIndications/Ranges`, `RefreshSourceTints`, `PopulateRangeOverlays` | Keep occurrence-specific analyses; dirtiness updates cached visible entries only, offscreen reentry resolves current data; preserve alias semantics |
| Cell layers | outer row/selection/playback background, Gray border, active-cell stroke, source tint, range fill/strokes, split pitch name/octave, indicator, Source badge, volume incl. provisional digits, effect stickers and cursor | Preserve order and colors, measured columns, labels/ellipsis, opacity and stroke alignment; ghost has quarter opacity and no editing |
| Cell hit geometry | `PitchCellGrid.ArrangeOverride`, `SetNoteParts`, `OnCellPointerPressed` use actual Auto indicator and fixed pitch columns, fitted cursor separate from hit stops | Measure actual text and use shared geometry for drawing/hit/reveal; do not substitute average width |
| Script/furniture | `AddText`, `AddPlaybackRowHeader`, `AddSegmentHeader`, `ScriptOccurrenceDisplay`: normal banners' height is auto/wrapped, Script placeholder fixed 112 DIP, revealed prefix separator 2 DIP | Exact full extent includes all bands; visible contribution only in Render (including furniture, text, separators, icon and progress) |
| Input | cell PointerPressed, KeyDown/Up, TextInput, ContextRequested; root hover/mouse and preview key routes; toolbar/modal operations | Surface routes current logical address; use actual positions, preserve Alt/Ctrl/Meta platform routing and key-up even after focus transition |
| Effects | `PatternEffectStripControl` uses `EffectStripLayout` compact/expanded, selected field, palette, clipping, hover/edge scroll, capture and drag outline/reorder; lazy menu generation/identity checks | Extract reusable strip layout/state; one bounded native transient interaction/anchor as necessary, no closed shell per cell; binding fenced by generation/occurrence and effect instance |
| Source | `OpenSourcePopup` real Flyout anchored at Source Border; Clear ContextMenu currently allocated in BuildCell; status/tooltip per field | Bounded real anchors, native list and menus only on invocation; validate exact target across await/dismiss/retirement |
| Prefix | `RevealRecordingPrefix` rekeys all control maps and reveals prebuilt container | Rebuild compact bands after logical projection changes; map cursor/selection/follow by occurrence; retire interactions; no concealed visual resources |
| Recording | `Recording.cs`, `RecordingProjection.cs`, `MainWindow` installation/retirement, UI2 presentation invalidation | Recording visit processing and accepted notes independent of surface visibility; current Script state and exact occurrence only; not tied to Render |
| Diagnostics/tests | `Diagnostics.cs` actual realized inventory; test seams expose individual cell/field/header/strip controls and native input routes | Replace obsolete control identity assertions with retained resource, draw submission, geometry and functional tests; do not manufacture zero old controls |

No production audio/transport changes are involved. All surface/text work
belongs exclusively to the UI thread.

## Geometry and measurement primitives

`PatternGridGeometry` represents a column header, each segment banner,
ordinary row runs and a separator at a revealed prefix. It stores only bands
and an index of row runs, no per-cell/row presentation nodes; extent computation
is proportional to segments and does not inspect cells. Binary search finds
the band containing a content-space Y or logical row, then arithmetic finds
half-open visible row/channel intervals. Partial edge intersections are included;
touching edges and zero-sized views are excluded. A hit in ghost space must
still be rejected by the caller's occurrence channel validity check. Existing
tracker DIPs are shared with the legacy grid while transitioning.

Owner clarification, 2026-12-30: normal Sequence segment headers retain
their existing word-wrapping. Exact scroll extent and row bounds require
measurement of even unseen normal banners. The shaped layout that supplies
each height must also supply the actual draw when the banner enters view;
a second independent flow calculation is not permitted. This is an explicit
exception to the viewport-only layout-creation bound, solely for the necessary
geometry of variable-height segment headers. Fixed-height Script banners
do not need such measurement. No offscreen drawing is issued.

`PatternGridSegmentHeaders` owns the current generation's measured normal
banner layouts, derives the indexed geometry directly from those heights,
and draws the same prepared text through its measured line index. Shared
keys are shaped once per scope, including when the historical cache is too
small to hold them. Line bounds incorporate ink overhang; the visible subset
of lines is found from the retained prefix/suffix vertical extent index and
only intersecting lines are submitted, with clipping as the final guard.
Normal banner furniture is clipped before submission. The fixed-height
Script banner is drawn by the editor painter from the current Script state.

This necessarily retains one shaped layout per distinct normal banner key
for the current topology/width/style generation. Order numbers can make
even repeated Pattern banners distinct. This is O(segments plus banner text
and glyphs), not O(rows × channels); it is an intentional resource cost of
the owner's exact-measurement and no-reflow requirement. It is not a history
of scrolled-through locations. Dispose this generation when replaced; clear
obsolete cached styles when font/theme/scale changes.

`PatternNoteLabelParts` shares exact splitting of pitch, octave, microtonal
direction, [mix], speed, warnings and tooltip. `PatternGridCellGeometry`
accepts measured advances; the user-facing Source stop follows the indicator
width, and the full octave column (not fitted cursor) remains the input stop.
The legacy grid currently still provides its arranged measurements.

`PatternGridTextCache` keys actual Avalonia TextLayout by string, typeface,
size, brush, flow/alignment/line height/spacing, width, trim and wrap.
Its historical LRU defaults to at most 2,048 entries and 65,536 UTF-16 units.
A geometry-owned `LayoutScope` retains the original prepared result even
after LRU eviction, including an individual string too large for the LRU.
Ordinary cell scopes must be bounded by current visible geometry, plus at
most explicitly retained active interaction targets; the normal-banner
exception above is accounted for separately. A shape is disposed once
neither a live scope nor the LRU owns it. The UI thread consumes the already
shaped handle directly; neither the hit-test geometry nor the Draw call
repeats shaping. `PatternGridNoteLayout` demonstrates this for the
content-sized note, octave and indicator fields, preserving the shared
pitch stop and Source allocation even across eviction. The cache does not
assume drawing itself is allocation-free.

`PatternGridSurface` is a genuine focusable Avalonia Control, using the
existing ScrollViewer as host. Its measure returns the logical extent;
effective viewport is in the surface's content DIPs, and is intersected with
the current ScrollViewer offset/viewport. ScrollChanged and
EffectiveViewportChanged explicitly invalidate, not enqueue historical
work. Detached/empty view draws nothing. The actual Render collection directly seeks visible bands/channels and
dispatches each intersecting header/row/cell once to a specialized painter.
The surface can own a `PatternGridSegmentHeaders` generation and take its
geometry and prepared text together; replacing that geometry retires the
previous measured generation atomically on the UI thread. The surface
itself draws normal banners using this generation; only fixed-height
Script banners dispatch to their dedicated painter. Explicit surface
retirement releases the prepared headers and scroll subscriptions. Individual painter
responsibilities are responsible for primitive-level culling and clipping;
this root alone is not a proof of full production operation bounds.
The transparent input backdrop is clipped to the visible rect.

## Retained layer painter and live editor adapter

The editor-backed `PatternGridEditorPainter` supplies row and column
captions, fixed Script banners (identity, icon and progress),
prefix-separator dashes and the real cell layers. `PatternGridCellPainter`
uses the same prepared note layout for field stops and text drawing, with
source badge, volume, provisional volume digits, source/range tints,
selection/playback/active-cell decorations and ghost treatment. Creating
shaped note text is deferred if only the effect region intersects the
viewport. Cell label descriptors retain their text and measured layout
scope across stationary repaint and cursor/playback changes. Column
caption height uses retained prepared Row and Channel 1 layouts, which also
draw those captions. Offscreen furniture and effect tabs do not issue
drawing operations; primitive-level intersection and clipping is performed
before submission.

`EffectStripLayout` now exposes arithmetic compact/expanded placement,
visible intervals and frontmost-tab hit lookup without allocating an
entire stack's layout. The native strip uses the same placement and
selection rules. `PatternGridEffectPainter` draws the compact and expanded
strips from this placement, including empty placeholder, field selection,
scroll edges and drag outline. Only intersecting effect identities have
formatted descriptors; the frame retires identities no longer submitted.
The descriptor cache is independent of the bounded historical text LRU.

At every collection, the painter stamps retained cells and furniture and
retires the remainder (including empty collections). A hit before a
collection can prepare at most one additional pending cell descriptor;
the next draw can adopt that exact descriptor and text layout. The
editor adapter reads current authored cells, occurrence-specific
indications, ranges and presentation state directly rather than querying
realized controls. Existing edit paths invalidate affected retained
labels, whereas decoration-only changes repaint without rebuilding
descriptors. Geometry/projection replacement and editor retirement
release the painter and its shape scopes.

### Qualification of this checkpoint

The structured renderer tests exercise a 1,000-effect stack, equal-sized
viewports over 128×8 and 4,096×32 projections, partial edge visibility,
stationary repaint, cursor movement, single-cell label invalidation,
offscreen reentry, and actual logical editor-state label/measurement reuse.
The arithmetic placement tests compare the indexed path with the legacy
array path. A local offline Release UI test-project dependency build
succeeded with zero warnings/errors. These are renderer/adapter tests and
do not qualify native visual parity, actual integrated UI input, or
performance of the production editor.

## Installed surface interaction checkpoint

The internal editor constructor can now select the drawing implementation
from initial construction, without realizing the legacy grid at all. The
existing structured switch also retires the legacy grid when explicitly
used by a test. The selected renderer is the sole ScrollViewer content for
the editor and all subsequent topology refreshes. The public constructors
still select the legacy renderer at this checkpoint; the remaining
production cutover and legacy observation migration are deliberately
separate from proving these native input routes.

The root surface receives pointer, keyboard, text-input and focus events.
Indexed row/channel lookup rejects furniture and invalid ghost channels;
cell field hits use the painter's retained measured geometry and effect
tabs use the painter's arithmetic placement (including frontmost overlap
and scroll edge precedence). Ordinary field selection and existing
keyboard/edit commands remain the same editor commands as before. Losing
surface focus commits a pending Volume digit, while logical navigation
commits it before leaving the field; plain scrollbar movement does
neither. Root preview-key release, Ctrl+Tab and recording routes remain
on the existing editor boundary.

Effect hover is driven only by actual pointer movement. There is one
expanded address, scroll offset, hover-edge timer and captured drag;
the four-DIP radial threshold and containing-tab drop rule are shared
with the legacy semantics. Capture loss, changed target, collapse,
projection replacement and detachment cancel the gesture. The exact
effect-stack identity is captured on press and checked on drop, not
traversed on pointer moves. Keyboard selection explicitly reveals the
selected tab if it falls behind an overflow edge. A single logical
tooltip target and reusable timer handle field/indicator/effect hover.

Native Source flyouts, Source Clear and effect context menus create one
real anchor on invocation, positioned from the same field/tab bounds
used by the painter. The anchor has no hit surface and does not alter
logical extent. Menu items are created on invocation, not in ordinary
rendering, and the native strip and surface use one common menu-item
builder. Each popup action is fenced by the actual current editor
generation, occurrence and target identity; menu sessions expire at
dismissal. Anchor and menu resources are retired on dismissal, scrolling
entirely out of view, geometry replacement and editor retirement.
Existing awaited effect action guards continue to apply.

Cursor reveal, playback follow and history-region reveal use indexed
logical bounds even when no descriptor exists for the target. The root
retains focus across logical cell moves. Prefix reveal remaps cursor,
selection and the followed row by occurrence/authored row and replaces
the surface geometry/header generation in place, without pre-realizing
concealed rows. Font/foreground or monitor scale changes replace the
painter and measured generation together on the existing focus host;
the old shapes are disposed.

Headless tests use actual routed Avalonia events on the installed
surface and assert that the old realized maps are empty, that no native
child exists during idle operation, and that the single popup anchor
retires. They cover input field stops, distant two-axis navigation,
manual scroll versus pending Volume, offscreen history reveal,
clicked-tab menu validity and stale-item rejection, Source flyout
placement and stale selection rejection, effect hover/edge scrolling,
keyboard-selected overflow reveal, press/drag/capture-loss, prefix
reveal for one of two aliases, and font-change retirement.

### Remaining integration

The next integration is production cutover: remove the obsolete
realized-cell/furniture/menu maps, legacy control construction and
identity-based test observations; migrate existing diagnostics to
actual surface draw/retention/interaction metrics and bound any
remaining per-edit presentation traversal. The installed headless
surface is the actual renderer/input path, not a mock, but this does
not yet qualify native platform visual, focus and popup parity, nor
the specified Q1 performance/retained-memory workloads. No physical
acceptance is requested until the production conversion is complete.

# UI4b: Pattern grid surface — implementation checkpoint

## Base and scope

The starting revision is `5e94e617dd0ec2b73f6934bed4819f4ecbd719a6`
(tree `30d7f6a70d9e0b86d7e95365ce2e567a011f3f6a`), the UI4a
documentation successor to `f338591cfa1403ec38ec6b51b2f27f54ab3c37e8`.
PR #159 remains draft. The private Q1 fixture was verified against the
specified length and digest; it and all derived evidence remain outside Git.

UI4a's reference evidence remains in [the realization report](pattern-editor-realization-cost.md).
This checkpoint introduces reusable geometry, text shaping and actual
surface collection primitives but **does not switch the production Pattern
editor to the surface yet**. There is no claim of a native performance gain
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

One detail requiring owner clarification: old normal Sequence segment
headers word-wrap at full logical grid width. Exact scroll extent and row
bounds therefore need their heights even if unseen. Proposed: when topology,
logical width or font/scale changes, measure distinct header strings for this
purpose only, retain scalar heights in segment metadata and do not issue
offscreen draw operations or retain offscreen layouts. Script banner height
is fixed. This distinguishes necessary logical extent work from paint work.
Do not replace wrapping with a fixed height without approval.

`PatternNoteLabelParts` shares exact splitting of pitch, octave, microtonal
direction, [mix], speed, warnings and tooltip. `PatternGridCellGeometry`
accepts measured advances; the user-facing Source stop follows the indicator
width, and the full octave column (not fitted cursor) remains the input stop.
The legacy grid currently still provides its arranged measurements.

`PatternGridTextCache` keys actual Avalonia TextLayout by string, typeface,
size, brush, flow/alignment/line height/spacing, width, trim and wrap;
LRU retention defaults to at most 2,048 entries and 65,536 UTF-16 units,
oversized individual text is not retained. A layout is disposed upon eviction,
clear or a transient oversized measurement/draw; its ownership never escapes
the cache. Hits reuse shaped layout without
allocating cache nodes. This is a glyph/text-content bound, not an exact
native-memory or allocation guarantee. The cache does not assume that
Draw itself is allocation free. The integrated owner must reset on
font/theme/scale/lifetime changes.

`PatternGridSurface` is a genuine focusable Avalonia Control, using the
existing ScrollViewer as host. Its measure returns the logical extent;
effective viewport is in the surface's content DIPs, and is intersected with
the current ScrollViewer offset/viewport. ScrollChanged and
EffectiveViewportChanged explicitly invalidate, not enqueue historical
work. Detached/empty view draws nothing. The actual Render collection
directly seeks visible bands/channels and dispatches each intersecting
header/row/cell once to a specialized painter. Individual painter
responsibilities are responsible for primitive-level culling and clipping;
this root alone is not a proof of full production operation bounds.
The transparent input backdrop is clipped to the visible rect.

The next integration needs the full layer painter and cache, native transient
menu and interaction routing, shared cursor/history/reveal geometry,
prefix/lifetime retirement, and translation of the existing test seams.
The current grid remains intact during this staging; no performance
qualification should be run against these primitives as though the renderer
conversion were complete.

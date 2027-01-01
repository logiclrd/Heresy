using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using Avalonia.Media;
using Avalonia.Input;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;
using Heresy.Core.Sequences;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Diagnostics;
using Heresy.UserInterface.Styling;
using Heresy.UserInterface.ViewModels;
using Heresy.Playback;

namespace Heresy.UserInterface.Views;

public sealed partial class PatternEditorControl
{
    private PatternGridSurface? _drawingSurface;
    private PatternGridEditorPainter? _drawingPainter;

    private CursorVisual? _lastSurfaceFocus;
    private ScrollContentPresenter? _drawingScrollPresenter;
    private ScrollBar? _drawingHorizontalScrollBar, _drawingVerticalScrollBar;
    private readonly record struct DrawingTypography(PatternGridTextCache.Style Regular,
        PatternGridTextCache.Style Pitch, PatternGridTextCache.Style Header, double Scale);
    private DrawingTypography? _drawingTypography;
    private bool _updatingDrawingTypography;
    private bool IsDrawingSurfaceInstalled => _drawingSurface is not null
        && ReferenceEquals(_scroll.Content, _drawingSurface);
    internal PatternGridSurface? DrawingSurfaceForTesting => _drawingSurface;
    internal PatternGridEditorPainter? DrawingPainterForTesting => _drawingPainter;

    private DrawingTypography ReadDrawingTypography()
    {
        var regular = new PatternGridTextCache.Style(
            new Typeface(_message.FontFamily, _message.FontStyle, FontWeight.Normal, _message.FontStretch),
            _message.FontSize, _message.Foreground ?? Brushes.Black);
        var pitch = regular with { Typeface = new Typeface(ScriptEditorFonts.SelectedFamily ?? regular.Typeface.FontFamily,
            regular.Typeface.Style, FontWeight.Normal, regular.Typeface.Stretch) };
        var header = regular with { Typeface = new Typeface(regular.Typeface.FontFamily, regular.Typeface.Style,
            FontWeight.SemiBold, regular.Typeface.Stretch) };
        return new(regular, pitch, header, TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
    }

    private void InstallDrawingSurface()
    {
        var typography = ReadDrawingTypography();
        PatternGridSurface surface;
        using (Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.Realize))
            (surface, _) = CreateDrawingSurface(_scroll, typography.Regular, typography.Pitch,
                typography.Header, typography.Scale);
        _drawingTypography = typography;
        using (Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.GridAttach))
            _scroll.Content = surface;
        using (Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.InitialPresentation))
        {
            RefreshScriptRecordingDisplays();
            UpdateCurrentPatternControls();
            InvalidateVisualBaseline();
            RefreshCursorVisuals();
        }
        using (Ui1Diagnostics.BeginEditorPhase(DiagnosticId, Ui1Diagnostics.EditorPhase.InitialFocus))
        {
            FocusCursorCell();
            if (!_historyReplaying) RequestPlaybackFollow();
        }
        ObserveRealization();
    }

    private void RefreshDrawingTypography()
    {
        if (_updatingDrawingTypography || !IsDrawingSurfaceInstalled || _drawingSurface is not { } surface)
            return;
        var typography = ReadDrawingTypography();
        if (_drawingTypography == typography) return;
        _updatingDrawingTypography = true;
        var source = new SurfaceVisualSource(this, () => surface.IsKeyboardFocusWithin,
            () => _surfaceEffectScroll, () => _surfaceDragActive ? _surfaceDragIndex : -1);
        var text = new PatternGridTextCache();
        PatternGridEditorPainter? painter = null;
        try
        {
            painter = new(source, text, typography.Regular, typography.Pitch, typography.Header, typography.Scale);
            var headers = painter.CreateHeaders(IsDrawingScriptSegment);
            RetireSurfaceInteractions(surface);
            surface.ReplacePresentation(headers, painter);
            _drawingPainter = painter;
            _drawingTypography = typography;
            painter = null; // surface owns it
            if (_cursor.IsExpanded) RevealDrawingEffect(_cursor.Row, _cursor.Channel, _cursor.ExpandedEffectIndex);
            InvalidateDrawingPresentation(force: true);
        }
        catch
        {
            if (painter is not null && !ReferenceEquals(_drawingPainter, painter)) painter.Dispose();
            else if (_drawingTypography != typography) text.Dispose();
            throw;
        }
        finally { _updatingDrawingTypography = false; }
    }

    private void OnDrawingScaleChanged(object? sender, EventArgs e) => RefreshDrawingTypography();

    private void FocusDrawingCursor()
    {
        if (_drawingSurface is not { } surface || !ValidSurfaceAddress(_cursor.Row, _cursor.Channel)) return;
        var current = CurrentVisualInputs().Cursor;
        bool selectionChanged = _lastSurfaceFocus != current;
        bool needsFocus = !surface.IsKeyboardFocusWithin;
        bool autoScroll = _scroll.BringIntoViewOnFocusChange;
        _scroll.BringIntoViewOnFocusChange = false;
        try { if (needsFocus) surface.Focus(); }
        finally { _scroll.BringIntoViewOnFocusChange = autoScroll; }
        if (autoScroll && (selectionChanged || needsFocus)) RevealDrawingCursor(horizontal: true);
        if (selectionChanged && current.Expanded)
            RevealDrawingEffect(current.Row, current.Channel, current.EffectIndex);
        if (_scroll.Viewport.Height > 0) _lastSurfaceFocus = current;
    }

    private void OnDrawingScrollTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        // Resolve once per template, never walk the scrollbar visual tree
        // on cursor moves. A custom theme may omit either part.
        _drawingScrollPresenter = e.NameScope.Find("PART_ContentPresenter") as ScrollContentPresenter;
        _drawingHorizontalScrollBar = e.NameScope.Find("PART_HorizontalScrollBar") as ScrollBar;
        _drawingVerticalScrollBar = e.NameScope.Find("PART_VerticalScrollBar") as ScrollBar;
    }

    private double DrawingRevealTrailingOcclusion(ScrollBar? bar, bool horizontal)
    {
        // Fluent auto-hiding scrollbars retain a hit-testable strip even
        // while their thumb is visually collapsed. Use their outer bounds,
        // not opacity or the bounds of the animated thumb. A non-overlay
        // scrollbar lies outside the actual viewport and costs nothing.
        if (_drawingScrollPresenter is not { } presenter
            || bar is not { IsVisible: true }
            || bar.TranslatePoint(default, presenter) is not Point origin)
            return 0;
        var viewport = new Rect(_scroll.Viewport);
        var overlap = viewport.Intersect(new Rect(origin, bar.Bounds.Size));
        if (overlap.Width <= 0 || overlap.Height <= 0) return 0;
        return horizontal ? viewport.Right - overlap.Left : viewport.Bottom - overlap.Top;
    }

    private void RevealDrawingCursor(bool horizontal)
    {
        if (_drawingSurface?.Geometry.TryGetCellBounds(_cursor.Row, _cursor.Channel, out Rect bounds) != true) return;
        double y = PatternPageNavigation.OffsetToKeepVisible(bounds.Y, bounds.Height, _scroll.Offset.Y,
            _scroll.Viewport.Height, _scroll.Extent.Height,
            DrawingRevealTrailingOcclusion(_drawingHorizontalScrollBar, horizontal: false));
        double x = horizontal ? PatternPageNavigation.OffsetToKeepVisible(bounds.X, bounds.Width, _scroll.Offset.X,
            _scroll.Viewport.Width, _scroll.Extent.Width,
            DrawingRevealTrailingOcclusion(_drawingVerticalScrollBar, horizontal: true)) : _scroll.Offset.X;
        if (Math.Abs(x - _scroll.Offset.X) > .001 || Math.Abs(y - _scroll.Offset.Y) > .001)
            _scroll.Offset = new Vector(x, y);
    }

    private void RevealDrawingEffect(int row, int channel, int index)
    {
        if (_expandedCell != (row, channel) || !ValidSurfaceAddress(row, channel)) return;
        var stack = SurfaceEffects(row, channel);
        if ((uint)index >= (uint)stack.Count) return;
        var placement = PatternGridEffectPainter.Placement(stack.Count, CellWidth - 2, true, _surfaceEffectScroll);
        if (placement.EdgeWidth <= 0) return;
        var tab = placement[index];
        if (tab.X < placement.EdgeWidth)
            ScrollSurfaceEffects(tab.X - placement.EdgeWidth);
        else if (tab.X + tab.Width > placement.ViewportWidth - placement.EdgeWidth)
            ScrollSurfaceEffects(tab.X + tab.Width - (placement.ViewportWidth - placement.EdgeWidth));
    }

    private void OnDrawingViewportChanged()
    {
        if (!IsDrawingSurfaceInstalled || _drawingSurface is not { } surface) return;
        var view = new Rect(new Point(_scroll.Offset.X, _scroll.Offset.Y), _scroll.Viewport);
        if (_surfaceAnchor is not null && surface.AnchorBounds.Intersect(view) is not { Width: > 0, Height: > 0 })
            RetireSurfacePopup(surface);
        if (_surfaceDragPointer is not null
            && surface.Geometry.TryGetCellBounds(_surfaceDragAddress.Row, _surfaceDragAddress.Channel, out Rect bounds)
            && bounds.Intersect(view) is not { Width: > 0, Height: > 0 })
            CancelSurfaceDrag();
        StopSurfaceEdge();
        SetSurfaceTooltip(null, null);
        // First usable viewport: attachment can have happened before the
        // ScrollViewer established its extent. Do not force focus here.
        if (_lastSurfaceFocus is null && surface.IsKeyboardFocusWithin)
            FocusDrawingCursor();
    }

    private readonly record struct DrawingInputs(VisualInputs Visuals, (int Row, int Channel)? VolumeAddress,
        int? PendingVolume, PatternInputMode InputMode, RootRowVisit? RecordingVisit, PlaybackPatternPosition? Playback);
    private DrawingInputs? _drawingInputs;
    private readonly HashSet<int> _drawingPlaybackRows = new();

    private void InvalidateDrawingPresentation(bool force = false)
    {
        if (_drawingSurface is not { } surface) return;
        var current = new DrawingInputs(CurrentVisualInputs() with { Focused = surface.IsKeyboardFocusWithin },
            _volumePreviewAddress, _volumeInput.PendingTensDigit, _inputMode.Mode, _presentedRecordingVisit, _playbackPosition);
        if (!force && _drawingInputs == current && _drawingPlaybackRows.SetEquals(_playbackDisplayRows))
            return;
        bool accessibleChange = _drawingInputs is not { } previous
            || previous.Visuals.Cursor != current.Visuals.Cursor
            || previous.PendingVolume != current.PendingVolume
            || previous.VolumeAddress != current.VolumeAddress;
        _drawingInputs = current;
        _drawingPlaybackRows.Clear();
        _drawingPlaybackRows.UnionWith(_playbackDisplayRows);
        surface.InvalidateVisual();
        if (accessibleChange) surface.RefreshAccessibleName();
    }

    private void RetireDrawingSurface()
    {
        var old = _drawingSurface;
        if (old is not null) RetireSurfaceInteractions(old);
        _lastSurfaceFocus = null;
        _drawingTypography = null;
        _drawingSurface = null;
        _drawingPainter = null;
        _drawingInputs = null;
        _drawingPlaybackRows.Clear();
        old?.Dispose();
    }
    internal (PatternGridCellGeometry Geometry, PatternGridCellLabels Labels, PatternGridCellPaintState State) ObserveCell(int row, int channel)
        => _drawingPainter!.ObserveCell(row, channel);
    internal IBrush? ObserveRowBackground(int row) => _drawingPainter!.ObserveRowBackground(row);
    internal PatternGridScriptPaintState ObserveScript(int order)
    {
        for (int i = 0; i < _context.Segments.Count; i++)
            if (_context.Segments[i].SequenceEntryIndex == order) return _drawingPainter!.ObserveScript(i);
        throw new ArgumentOutOfRangeException(nameof(order));
    }
    internal string ScriptProgressForTesting(int order)
    {
        var state = ObserveScript(order);
        return state.Moving && state.Row is int row ? $"Row: {row + 1} / {state.Count}" : "";
    }

    // Only called by an actual automation peer, not by ordinary input
    // or playback. Describe the logical focus even if the cell is offscreen.
    private string DescribeAccessibleCursor()
    {
        if (!ValidSurfaceAddress(_cursor.Row, _cursor.Channel)) return "Pattern grid";
        var row = _context.GetRow(_cursor.Row);
        var cell = row.Pattern.Grid[row.PatternRow, _cursor.Channel];
        string note = PatternCellViewModel.FormatNote(cell?.Note, out _);
        string source = PatternCellViewModel.FormatSource(_workspace.Document, cell?.EffectiveSourceColumnId ?? ObjectId.None);
        string volume = PatternCellViewModel.FormatVolume(cell?.Volume);
        if (_volumePreviewAddress == (_cursor.Row, _cursor.Channel) && _volumeInput.PendingTensDigit is int digit)
            volume = PatternVolumePreviewRenderer.PendingText(digit, volume);
        string occurrence = row.SequenceEntryIndex is int order ? $"order {order + 1}, " : "";
        string field = _cursor.IsExpanded ? $"effect {_cursor.ExpandedEffectIndex + 1} {_cursor.ExpandedField}" : _cursor.Field.ToString();
        string effect = PatternEffectStatusHints.ForSelection(_cursor, cell) ?? "";
        return $"Pattern grid, {occurrence}{row.Pattern.Name}, row {row.PatternRow:X2}, channel {_cursor.Channel + 1}, {field}: {note}, {source}, volume {volume}. {effect}";
    }

    private bool IsDrawingScriptSegment(PatternEditorSegment segment)
        => segment.SequenceEntryIndex.HasValue && segment.Pattern is null
            && _workspace.Document.TryGet(segment.PatternId, out var value) && value is ScriptPatternDefinition;

    // The adapter deliberately reads the current logical editor state, not
    // any realized row/field/strip dictionary.
    private sealed class SurfaceVisualSource(PatternEditorControl editor,
        Func<bool> focused, Func<double> effectScroll, Func<int> dragSource) : IPatternGridVisualSource
    {
        public PatternEditorContext Context => editor._context;

        public PatternGridCellLabels ReadLabels(int row, int channel)
        {
            var mapped = Context.GetRow(row);
            PatternCell? cell = mapped.Pattern.Grid[mapped.PatternRow, channel];
            string note = PatternCellViewModel.FormatNote(cell?.Note, out string? pitchDetail);
            editor._flattenedIndications.TryGetValue((row, channel), out var indication);
            editor._seekIndications.TryGetValue((row, channel), out var seek);
            var warnings = PatternGridIndicationLabels.Create(indication, seek, pitchDetail,
                editor._configuration.ShowReplayRequiredSeekHints);
            ObjectId sourceId = cell?.EffectiveSourceColumnId ?? ObjectId.None;
            string source = PatternCellViewModel.FormatSource(editor._workspace.Document, sourceId);
            string sourceTooltip = source;
            IBrush? badge = null;
            if (!sourceId.IsNone && editor._workspace.Document.TryGet(sourceId, out SongObject? value)
                && value is not null && SongObjectTypePalette.ForObject(value) is Color colour)
            {
                source = value.Name;
                badge = editor.TintBrush((uint)colour.A << 24 | (uint)colour.R << 16
                    | (uint)colour.G << 8 | colour.B);
            }
            return new(PatternNoteLabelParts.Split(note, warnings.Prefix), source, badge,
                PatternCellViewModel.FormatVolume(cell?.Volume), warnings.PitchTooltip, warnings.WarningTooltip, sourceTooltip);
        }

        public PatternGridCellPaintState ReadPaintState(int row, int channel)
        {
            bool focus = focused();
            bool active = editor._cursor.Row == row && editor._cursor.Channel == channel;
            IBrush cursor = focus ? Brushes.DeepSkyBlue : Brushes.Gray;
            var mapped = Context.GetRow(row);
            bool selected = editor._selection.Region is PatternSelectionRegion selection && selection.Contains(row, channel);
            IBrush? background = editor._playbackDisplayRows.Contains(row) ? editor.PlaybackRowBrush
                : selected ? editor.SelectionBrush(focus) : editor.GetRowBackground(mapped.Pattern, mapped.PatternRow);
            var tint = editor.GetSourceTintBrush(row, channel);
            System.Collections.Generic.IReadOnlyList<FlattenedSourceRangeCell>? pieces = null;
            editor._flattenedRanges?.Cells.TryGetValue((row, channel), out pieces);
            bool keyboardEffect = active && editor._cursor.Field is PatternCellField.EffectCommand or PatternCellField.EffectParameter;
            bool expanded = editor._expandedCell == (row, channel);
            var effect = new EffectStripDecoration(expanded, keyboardEffect, editor._cursor.Field,
                keyboardEffect && editor._cursor.IsExpanded ? editor._cursor.ExpandedEffectIndex : -1,
                keyboardEffect && editor._cursor.IsExpanded ? editor._cursor.ExpandedField : default, focus);
            int? pending = active && editor._cursor.Field == PatternCellField.Volume
                && editor._volumePreviewAddress == (row, channel) ? editor._volumeInput.PendingTensDigit : null;
            return new(background, tint, pieces, active, cursor, editor._cursor.Field, effect,
                expanded ? effectScroll() : 0, expanded ? dragSource() : -1, pending);
        }

        public IBrush? RowBackground(int row)
        {
            var address = Context.GetRow(row);
            return editor.GetDisplayRowBackground(row, address.Pattern, address.PatternRow);
        }

        public IBrush TintBrush(uint argb) => editor.TintBrush(argb);

        public PatternGridScriptPaintState ScriptState(int segment)
        {
            var address = Context.Segments[segment];
            int? order = address.SequenceEntryIndex;
            int? row, count;
            bool moving;
            if (editor._inputMode.Mode == PatternInputMode.PlayOnly
                && editor._playbackPosition is { ScriptRowCount: int playingCount } ordinary
                && ordinary.SequenceId == Context.SequenceId && ordinary.SequenceEntryIndex == order
                && ordinary.PatternId == address.PatternId)
            {
                moving = true;
                row = ordinary.PatternRow;
                count = playingCount;
            }
            else
            {
                RootRowVisit? current = editor._presentedRecordingVisit is { IsDataPattern: false } visit
                    && visit.SequenceId == Context.SequenceId && visit.SequenceEntryIndex == order
                    && visit.PatternId == address.PatternId ? visit : null;
                moving = !editor._inputMode.IsResting;
                row = current?.Row;
                count = current?.RowCount;
            }
            return new(moving, row, count, moving && row.HasValue ? editor.PlaybackRowBrush : null);
        }
    }

    // The renderer factory creates one focusable surface and its owned text generation.
    private (PatternGridSurface Surface, PatternGridEditorPainter Painter) CreateDrawingSurface(
        ScrollViewer scroll, PatternGridTextCache.Style regular, PatternGridTextCache.Style pitch,
        PatternGridTextCache.Style header, double scale, Func<double>? effectScroll = null,
        Func<int>? dragSource = null)
    {
        RetireDrawingSurface();
        PatternGridSurface? surface = null;
        var source = new SurfaceVisualSource(this, () => surface?.IsKeyboardFocusWithin == true,
            effectScroll ?? (() => _surfaceEffectScroll),
            dragSource ?? (() => _surfaceDragActive ? _surfaceDragIndex : -1));
        var text = new PatternGridTextCache();
        var painter = new PatternGridEditorPainter(source, text, regular, pitch, header, scale);
        try
        {
            var headers = painter.CreateHeaders(IsDrawingScriptSegment);
            surface = new PatternGridSurface(scroll, headers, painter);
            _drawingSurface = surface;
            _drawingPainter = painter;
            surface.AccessibleName = DescribeAccessibleCursor;
            WireDrawingInput(surface);
            if (DiagnosticId != 0 && Ui1Diagnostics.EditorEnabled)
            {
                surface.DiagnosticId = DiagnosticId;
                bool first = true;
                surface.Collected += () =>
                {
                    if (!ReferenceEquals(_drawingSurface, surface) || _drawingPainter is not { } current) return;
                    var counts = surface.LastCollection;
                    Ui1Diagnostics.EditorDraw(DiagnosticId, _diagnosticGridRevision, counts.Cells, counts.Columns,
                        counts.RowHeaders, counts.Segments, counts.Separators, current.TabSubmissions,
                        current.LayoutCreations, current.CellCreations, current.EffectCreations);
                    var submissions = surface.LastSubmissions;
                    Ui1Diagnostics.EditorPrimitives(DiagnosticId, _diagnosticGridRevision, submissions.Fills,
                        submissions.Rounded, submissions.Lines, submissions.Icons);
                    if (first && submissions.Fills > 0)
                    {
                        first = false;
                        Ui1Diagnostics.EditorMilestone(DiagnosticId, Ui1Diagnostics.EditorLife.FirstCollection,
                            _diagnosticGridRevision);
                        Ui1Diagnostics.EditorMemory(DiagnosticId, Ui1Diagnostics.EditorLife.FirstCollection);
                    }
                    ObserveRealization();
                };
            }
            surface.PropertyChanged += (_, args) =>
            {
                if (args.Property == InputElement.IsKeyboardFocusWithinProperty
                    && ReferenceEquals(_drawingSurface, surface))
                    InvalidateDrawingPresentation();
            };
            surface.Retired += () =>
            {
                if (ReferenceEquals(_drawingSurface, surface))
                {
                    RetireSurfaceInteractions(surface);
                    _lastSurfaceFocus = null;
                    _drawingTypography = null;
                    _drawingSurface = null;
                    _drawingPainter = null;
                    _drawingInputs = null;
                    _drawingPlaybackRows.Clear();
                }
            };
            return (surface, painter);
        }
        catch
        {
            painter.Dispose();
            throw;
        }
    }
}

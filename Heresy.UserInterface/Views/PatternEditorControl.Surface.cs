using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Input;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;
using Heresy.Core.Sequences;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Styling;
using Heresy.UserInterface.ViewModels;
using Heresy.Playback;

namespace Heresy.UserInterface.Views;

public sealed partial class PatternEditorControl
{
    private PatternGridSurface? _drawingSurface;
    private PatternGridEditorPainter? _drawingPainter;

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
        _drawingInputs = current;
        _drawingPlaybackRows.Clear();
        _drawingPlaybackRows.UnionWith(_playbackDisplayRows);
        surface.InvalidateVisual();
    }

    private void RetireDrawingSurface()
    {
        var old = _drawingSurface;
        _drawingSurface = null;
        _drawingPainter = null;
        _drawingInputs = null;
        _drawingPlaybackRows.Clear();
        old?.Dispose();
    }
    // The adapter deliberately reads the current logical editor state, not
    // any realized row/field/strip dictionary. The surface can be driven by
    // the same editor after its input/anchor routing is migrated.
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
            IBrush? badge = null;
            if (!sourceId.IsNone && editor._workspace.Document.TryGet(sourceId, out SongObject? value)
                && value is not null && SongObjectTypePalette.ForObject(value) is Color colour)
            {
                source = value.Name;
                badge = editor.TintBrush((uint)colour.A << 24 | (uint)colour.R << 16
                    | (uint)colour.G << 8 | colour.B);
            }
            return new(PatternNoteLabelParts.Split(note, warnings.Prefix), source, badge,
                PatternCellViewModel.FormatVolume(cell?.Volume), warnings.PitchTooltip, warnings.WarningTooltip);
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

    // This is the actual renderer factory and the current structured test
    // seam. It makes no child grid controls and owns the text generation.
    // Input/anchor integration still needs to take ownership of this
    // surface in RefreshGrid before the legacy grid can be removed.
    internal (PatternGridSurface Surface, PatternGridEditorPainter Painter) CreateDrawingSurface(
        ScrollViewer scroll, PatternGridTextCache.Style regular, PatternGridTextCache.Style pitch,
        PatternGridTextCache.Style header, double scale, Func<double>? effectScroll = null,
        Func<int>? dragSource = null)
    {
        RetireDrawingSurface();
        PatternGridSurface? surface = null;
        var source = new SurfaceVisualSource(this, () => surface?.IsKeyboardFocusWithin == true,
            effectScroll ?? (() => 0), dragSource ?? (() => -1));
        var text = new PatternGridTextCache();
        var painter = new PatternGridEditorPainter(source, text, regular, pitch, header, scale);
        try
        {
            var headers = new PatternGridSegmentHeaders(_context, painter.ColumnHeaderHeight, text, header, scale,
                segment => segment.SequenceEntryIndex.HasValue && segment.Pattern is null
                    && _workspace.Document.TryGet(segment.PatternId, out var value) && value is ScriptPatternDefinition);
            surface = new PatternGridSurface(scroll, headers, painter);
            _drawingSurface = surface;
            _drawingPainter = painter;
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

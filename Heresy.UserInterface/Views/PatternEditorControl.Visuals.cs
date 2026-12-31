using System;
using System.Collections.Generic;
using System.Linq;

using Heresy.Core.Patterns;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

using Heresy.UserInterface.Diagnostics;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.ViewModels;

namespace Heresy.UserInterface.Views;

public sealed partial class PatternEditorControl
{
    // Last successfully painted input, not cursor, selection or playback
    // authority. Display indices belong to this generation of the grid.
    private readonly record struct CursorVisual(
        int Row, int Channel, PatternCellField Field, bool Expanded,
        int EffectIndex, ExpandedEffectField EffectField);

    private readonly record struct VisualInputs(
        CursorVisual Cursor, (int Row, int Channel)? ExpandedCell,
        PatternSelectionRegion? Selection, bool Focused,
        Color Major, Color Minor, Color Playback, Color Selected);

    private bool _refreshingVisuals;
    private bool _refreshVisualsAgain;
    private SolidColorBrush? _majorRowBrush, _minorRowBrush, _playbackRowBrush;
    private SolidColorBrush? _selectionBrush, _unfocusedSelectionBrush;

    internal void SetSelectionRegionForTesting(PatternSelectionRegion region)
        => _selection.SetRegion(region);

    private void InvalidateVisualBaseline()
    {
        _drawingInputs = null;
        _drawingPlaybackRows.Clear();
    }

    private VisualInputs CurrentVisualInputs() => new(
        new CursorVisual(_cursor.Row, _cursor.Channel, _cursor.Field,
            _cursor.IsExpanded, _cursor.ExpandedEffectIndex, _cursor.ExpandedField),
        _expandedCell, _selection.Region, GridHasKeyboardFocus,
        _configuration.MajorPatternRowHighlight, _configuration.MinorPatternRowHighlight,
        _configuration.PatternPlaybackRowHighlight, _configuration.PatternSelectionHighlight);

    internal void RefreshCursorVisuals()
    {
        // A legitimate expand/collapse can dismiss a popup, synchronously
        // changing focus. Finish this local paint before sampling again.
        // This is not a transport reconciliation loop or historical replay.
        if (_refreshingVisuals)
        {
            _refreshVisualsAgain = true;
            return;
        }
        _refreshingVisuals = true;
        try
        {
            do
            {
                _refreshVisualsAgain = false;
                ReconcileCellVisuals();
            }
            while (_refreshVisualsAgain);
        }
        catch
        {
            InvalidateVisualBaseline();
            throw;
        }
        finally { _refreshingVisuals = false; }
    }

    private void ReconcileCellVisuals()
    {
        RefreshVolumePreview();
        RefreshEffectHint();
        InvalidateDrawingPresentation();
    }

    private static IBrush CachedRowBrush(ref SolidColorBrush? brush, Color color)
    {
        if (brush is null || brush.Color != color) brush = new SolidColorBrush(color);
        return brush;
    }

    private IBrush PlaybackRowBrush => CachedRowBrush(ref _playbackRowBrush, _configuration.PatternPlaybackRowHighlight);

    private IBrush SelectionBrush(bool focused)
    {
        Color color = _configuration.PatternSelectionHighlight;
        if (focused) return CachedRowBrush(ref _selectionBrush, color);
        byte gray = (byte)Math.Round(0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B);
        return CachedRowBrush(ref _unfocusedSelectionBrush, Color.FromArgb(color.A, gray, gray, gray));
    }

    // Structural edits retire outstanding coordinate-based actions. This
    // generation does not change on ordinary scrolling or visual repaint.
    private long _logicalTargetGeneration;

    internal Func<bool> CaptureEffectActionTarget(int row, int channel)
    {
        if (!CanAcceptCellInput || (uint)row >= (uint)_context.Rows.Count)
            return static () => false;
        PatternEditorRow address = _context.GetRow(row);
        if ((uint)channel >= (uint)address.Pattern.ChannelCount)
            return static () => false;

        long generation = _logicalTargetGeneration;
        PatternCell? cell = address.Pattern.Grid[address.PatternRow, channel];
        var stack = cell?.Effects.ToArray() ?? Array.Empty<PatternEffect>();

        // Capture the logical binding, not a realized row/control.
        // Reference identity also distinguishes equal-valued effect instances.
        // Empty targets must be invalidated by structural shifts even when
        // both the old and new cells happen to be null.
        return () =>
        {
            if (!CanAcceptCellInput || _logicalTargetGeneration != generation
                || (uint)row >= (uint)_context.Rows.Count
                || !ReferenceEquals(_context.GetRow(row), address)
                || (uint)channel >= (uint)address.Pattern.ChannelCount)
                return false;
            PatternCell? current = address.Pattern.Grid[address.PatternRow, channel];
            if (!ReferenceEquals(cell, current) || (current?.Effects.Count ?? 0) != stack.Length)
                return false;
            for (int i = 0; i < stack.Length; i++)
                if (!ReferenceEquals(current!.Effects[i], stack[i])) return false;
            return true;
        };
    }

    private void RetireEffectMenus()
    {
        if (_drawingSurface is { } surface) RetireSurfacePopup(surface);
    }
}

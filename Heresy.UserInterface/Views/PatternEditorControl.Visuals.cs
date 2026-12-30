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

    private VisualInputs? _paintedVisuals;
    private readonly HashSet<int> _paintedPlaybackRows = [];
    private readonly Dictionary<(int Row, int Channel), Border> _unavailableCells = [];
    private int _realizedChannelCount;
    private bool _refreshingVisuals;
    private bool _refreshVisualsAgain;
    private SolidColorBrush? _majorRowBrush, _minorRowBrush, _playbackRowBrush;
    private SolidColorBrush? _selectionBrush, _unfocusedSelectionBrush;

    internal void SetSelectionRegionForTesting(PatternSelectionRegion region)
        => _selection.SetRegion(region);

    private void InvalidateVisualBaseline()
    {
        _paintedVisuals = null;
        _paintedPlaybackRows.Clear();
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
        if (IsDrawingSurfaceInstalled)
        {
            RefreshVolumePreview();
            RefreshEffectHint();
            InvalidateDrawingPresentation();
            return;
        }
        using var refresh = Ui1Diagnostics.BeginRefresh(_context.Rows.Count, _cellBorders.Count);
        VisualInputs current = CurrentVisualInputs();
        if (_paintedVisuals == current && _paintedPlaybackRows.SetEquals(_playbackDisplayRows))
        {
            RefreshVolumePreview();
            RefreshEffectHint();
            return;
        }
        if (_paintedVisuals is not VisualInputs previous
            || previous.Major != current.Major || previous.Minor != current.Minor)
        {
            foreach (var address in _cellBorders.Keys)
                if (address.Row >= 0) PaintCellVisual(address.Row, address.Channel);
            foreach (var address in _unavailableCells.Keys)
                if (address.Row >= 0) PaintCellVisual(address.Row, address.Channel);
            using var headers = Ui1Diagnostics.BeginHeaders(_rowHeaders.Count);
            foreach (int row in _rowHeaders.Keys)
                PaintRowHeader(row);
        }
        else
        {
            HashSet<(int Row, int Channel)> dirty = [];
            HashSet<int> dirtyRows = [];
            if (previous.Cursor != current.Cursor || previous.Focused != current.Focused)
            {
                dirty.Add((previous.Cursor.Row, previous.Cursor.Channel));
                dirty.Add((current.Cursor.Row, current.Cursor.Channel));
            }
            if (previous.ExpandedCell != current.ExpandedCell)
            {
                if (previous.ExpandedCell is { } old) dirty.Add(old);
                if (current.ExpandedCell is { } next) dirty.Add(next);
            }

            // Membership symmetric difference, not a walk of all cells.
            foreach (int row in _paintedPlaybackRows)
                if (!_playbackDisplayRows.Contains(row)) dirtyRows.Add(row);
            foreach (int row in _playbackDisplayRows)
                if (!_paintedPlaybackRows.Contains(row) || previous.Playback != current.Playback)
                    dirtyRows.Add(row);

            void AddSelectionRect(int top, int left, int bottom, int right)
            {
                if (left > right || top > bottom) return;
                top = Math.Max(0, top);
                bottom = Math.Min(bottom, _context.Rows.Count - 1);
                for (int row = top; row <= bottom; row++)
                {
                    // Playback shading takes precedence over selection.
                    if (_playbackDisplayRows.Contains(row)) continue;
                    int channels = _context.GetRow(row).Pattern.ChannelCount;
                    for (int channel = Math.Max(0, left); channel <= Math.Min(right, channels - 1); channel++)
                        dirty.Add((row, channel));
                }
            }

            void AddDifference(PatternSelectionRegion? from, PatternSelectionRegion? except)
            {
                if (from is not { } a) return;
                if (except is not { } b || b.BottomRow < a.TopRow || b.TopRow > a.BottomRow
                    || b.RightChannel < a.LeftChannel || b.LeftChannel > a.RightChannel)
                {
                    AddSelectionRect(a.TopRow, a.LeftChannel, a.BottomRow, a.RightChannel);
                    return;
                }
                // Four disjoint bands around the intersection. In particular,
                // growing a tall selection by one row never walks its interior.
                int top = Math.Max(a.TopRow, b.TopRow);
                int bottom = Math.Min(a.BottomRow, b.BottomRow);
                AddSelectionRect(a.TopRow, a.LeftChannel, top - 1, a.RightChannel);
                AddSelectionRect(bottom + 1, a.LeftChannel, a.BottomRow, a.RightChannel);
                AddSelectionRect(top, a.LeftChannel, bottom, Math.Max(a.LeftChannel, b.LeftChannel) - 1);
                AddSelectionRect(top, Math.Min(a.RightChannel, b.RightChannel) + 1, bottom, a.RightChannel);
            }

            if (previous.Selection != current.Selection)
            {
                AddDifference(previous.Selection, current.Selection);
                AddDifference(current.Selection, previous.Selection);
            }
            if ((previous.Selected != current.Selected || previous.Focused != current.Focused)
                && current.Selection is { } selection)
                AddSelectionRect(selection.TopRow, selection.LeftChannel, selection.BottomRow, selection.RightChannel);

            foreach (int row in dirtyRows)
                if ((uint)row < (uint)_context.Rows.Count)
                    for (int channel = 0; channel < _realizedChannelCount; channel++)
                        dirty.Add((row, channel));

            foreach (var address in dirty)
                PaintCellVisual(address.Row, address.Channel);

            if (dirtyRows.Count != 0)
            {
                using var headers = Ui1Diagnostics.BeginHeaders(_rowHeaders.Count);
                foreach (int row in dirtyRows) PaintRowHeader(row);
            }
        }

        _paintedVisuals = current;
        _paintedPlaybackRows.Clear();
        _paintedPlaybackRows.UnionWith(_playbackDisplayRows);
        RefreshVolumePreview();
        RefreshEffectHint();
    }

    private void PaintRowHeader(int row)
    {
        if ((uint)row >= (uint)_context.Rows.Count || !_rowHeaders.TryGetValue(row, out Border? header))
            return;
        Ui1Diagnostics.VisitHeader();
        PatternEditorRow mapped = _context.GetRow(row);
        SetBackground(header, GetDisplayRowBackground(row, mapped.Pattern, mapped.PatternRow)
            ?? Brushes.Transparent);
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

    private static void SetBackground(Border border, IBrush value)
    {
        if (ReferenceEquals(border.Background, value)) return;
        border.Background = value;
        Ui1Diagnostics.PropertyWrite();
    }

    private static void SetBorderBrush(Border border, IBrush value)
    {
        if (ReferenceEquals(border.BorderBrush, value)) return;
        border.BorderBrush = value;
        Ui1Diagnostics.PropertyWrite();
    }

    private static void SetBorderThickness(Border border, Thickness value)
    {
        if (border.BorderThickness == value) return;
        border.BorderThickness = value;
        Ui1Diagnostics.PropertyWrite();
    }

    private bool IsCurrentEffectMenuTarget(RealizedRowAddress address, int channel,
        IReadOnlyList<PatternEffectViewModel> stack)
    {
        int row = address.DisplayRow;
        if (!CanAcceptCellInput || (uint)row >= (uint)_context.Rows.Count
            || !_realizedRows.TryGetValue(row, out var realized)
            || !ReferenceEquals(address, realized))
            return false;
        PatternEditorRow mapped = _context.GetRow(row);
        if (!ReferenceEquals(mapped.Pattern, address.Row.Pattern)
            || mapped.PatternRow != address.Row.PatternRow
            || mapped.SequenceEntryIndex != address.Row.SequenceEntryIndex
            || (uint)channel >= (uint)mapped.Pattern.ChannelCount)
            return false;
        var effects = mapped.Pattern.Grid[mapped.PatternRow, channel]?.Effects;
        if ((effects?.Count ?? 0) != stack.Count) return false;
        for (int i = 0; i < stack.Count; i++)
            if (!ReferenceEquals(effects![i], stack[i].Effect)) return false;
        return true;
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
        foreach (var strip in _effectStrips.Values) strip.RetireMenus();
    }
}

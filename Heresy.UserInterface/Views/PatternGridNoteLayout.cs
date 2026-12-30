using System;
using Avalonia;
using Avalonia.Media;
using Heresy.UserInterface.PatternEditing;

namespace Heresy.UserInterface.Views;

/// <summary>
/// Immutable measured pitch/indicator presentation for current geometry.
/// The viewport owner retains the scope, and the geometry and drawing use the
/// same three prepared glyph layouts. No measuring or shaping occurs in Draw.
/// </summary>
internal readonly struct PatternGridNoteLayout
{
    private readonly PatternGridTextCache.PreparedText _note;
    private readonly PatternGridTextCache.PreparedText? _octave, _indicator;
    public PatternNoteLabelParts Parts { get; }
    public PatternGridCellGeometry Geometry { get; }

    public PatternGridNoteLayout(PatternGridTextCache.LayoutScope scope, PatternNoteLabelParts parts,
        PatternGridTextCache.Style noteStyle, PatternGridTextCache.Style octaveStyle,
        PatternGridTextCache.Style indicatorStyle, double scale)
    {
        if (!double.IsFinite(scale) || scale <= 0) throw new ArgumentOutOfRangeException(nameof(scale));
        Parts = parts;
        double noteWidth = parts.Pitched ? PatternGridCellGeometry.PitchedNoteNameWidth
            : PatternGridCellGeometry.NoteNameWidth - 6;
        _note = scope.Prepare(parts.Note, noteStyle, noteWidth, trimming: TextTrimming.CharacterEllipsis);
        _octave = parts.Octave.Length == 0 ? null : scope.Prepare(parts.Octave, octaveStyle,
            PatternGridCellGeometry.PitchedNoteOctaveWidth);
        _indicator = parts.Indicator.Length == 0 ? null : scope.Prepare(parts.Indicator, indicatorStyle,
            PatternGridCellGeometry.MaximumIndicatorTextWidth, trimming: TextTrimming.CharacterEllipsis);
        double indicatorWidth = _indicator?.Measurement.WidthIncludingTrailingWhitespace ?? 0;
        Geometry = PatternGridCellGeometry.Create(parts, _note.Measurement.WidthIncludingTrailingWhitespace,
            _octave?.Measurement.WidthIncludingTrailingWhitespace ?? 0, Math.Ceiling(indicatorWidth * scale) / scale);
    }

    public void Draw(DrawingContext context, Point cellOrigin, Rect visible)
    {
        // Translate each relative field to content coordinates; pitch name
        // and octave share one stop and the indicator's 3-DIP gap is preserved.
        Rect note = Translate(Geometry.Note, cellOrigin);
        Rect octave = Translate(Geometry.Octave, cellOrigin);
        Rect indicator = Translate(Geometry.Indicator, cellOrigin);
        if (!Parts.Pitched)
            note = new Rect(note.X + 3, note.Y, note.Width - 6, note.Height);
        double noteLeft = Parts.Pitched
            ? note.Right - _note.Measurement.WidthIncludingTrailingWhitespace : note.Left;
        // The legacy pitch labels meet at the shared stop without each
        // TextBlock clipping its ink at that stop. Only the cell content is
        // clipped here; the indicator wrapper separately clips its suffix.
        var contentClip = new Rect(cellOrigin.X + PatternGridCellGeometry.Inset,
            cellOrigin.Y + PatternGridCellGeometry.Inset,
            PatternGridGeometry.CellWidth - 2 * PatternGridCellGeometry.Inset,
            PatternGridGeometry.RowHeight - 2 * PatternGridCellGeometry.Inset).Intersect(visible);
        DrawField(context, _note, note, noteLeft, contentClip);
        if (_octave is not null) DrawField(context, _octave, octave, octave.Left, contentClip);
        if (_indicator is not null)
        {
            var content = new Rect(indicator.X, indicator.Y,
                indicator.Width - PatternGridCellGeometry.IndicatorPadding, indicator.Height);
            DrawField(context, _indicator, content, content.Left, content.Intersect(visible));
        }
    }

    private static Rect Translate(Rect rect, Point origin)
        => new(rect.X + origin.X, rect.Y + origin.Y, rect.Width, rect.Height);

    private static void DrawField(DrawingContext context, PatternGridTextCache.PreparedText text,
        Rect bounds, double x, Rect viewport)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0) return;
        var origin = new Point(x, bounds.Y + (bounds.Height - text.Measurement.Height) / 2);
        text.DrawVisible(context, origin, viewport);
    }
}

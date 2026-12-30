using System;
using Avalonia;

namespace Heresy.UserInterface.PatternEditing;

/// <summary>
/// Relative content geometry of a tracker cell. The caller supplies measured
/// glyph advances and rounded indicator width, not a character-count
/// approximation. Hit columns and fitted cursor outlines are distinct.
/// </summary>
internal readonly record struct PatternGridCellGeometry(
    Rect Note, Rect Octave, Rect Indicator, Rect Source, Rect Volume, Rect Effect,
    Rect NoteCursor, Rect OctaveCursor)
{
    public const double Inset = 1;
    public const double VolumeWidth = 34;
    public const double EffectWidth = 54;
    public const double NoteNameWidth = 44;
    public const double NoteOctaveWidth = 22;
    public const double PitchedNoteNameWidth = 26;
    public const double PitchedNoteOctaveWidth = NoteNameWidth + NoteOctaveWidth - PitchedNoteNameWidth;
    public const double MinimumSourceWidth = 64;
    public const double IndicatorPadding = 3;
    public const double MaximumIndicatorTextWidth = PatternGridGeometry.CellWidth - VolumeWidth
        - EffectWidth - NoteNameWidth - NoteOctaveWidth - MinimumSourceWidth - IndicatorPadding;

    // Widths are in DIPs, measured with actual text formatting and the
    // applicable layout rounding before entering this relative geometry.
    public static PatternGridCellGeometry Create(PatternNoteLabelParts parts,
        double noteAdvance, double octaveAdvance, double indicatorAdvance)
    {
        double nameWidth = parts.Pitched ? PitchedNoteNameWidth : NoteNameWidth;
        double octaveWidth = parts.Pitched ? PitchedNoteOctaveWidth : NoteOctaveWidth;
        double indicatorWidth = parts.Indicator.Length == 0 ? 0
            : Math.Clamp(indicatorAdvance, 0, MaximumIndicatorTextWidth) + IndicatorPadding;
        double h = PatternGridGeometry.RowHeight - 2 * Inset;
        Rect note = new(Inset, Inset, nameWidth, h);
        Rect octave = new(note.Right, Inset, octaveWidth, h);
        Rect indicator = new(octave.Right, Inset, indicatorWidth, h);
        Rect effect = new(PatternGridGeometry.CellWidth - Inset - EffectWidth, Inset, EffectWidth, h);
        Rect volume = new(effect.Left - VolumeWidth, Inset, VolumeWidth, h);
        Rect source = new(indicator.Right, Inset, volume.Left - indicator.Right, h);

        const double cursorHeight = PatternGridGeometry.RowHeight - 4;
        const double cursorTop = 2;
        Rect noteCursor = new(note.Left, cursorTop,
            parts.Lifecycle ? nameWidth + octaveWidth : nameWidth, cursorHeight);
        Rect octaveCursor = new(octave.Left, cursorTop, octaveWidth, cursorHeight);
        if (parts.Pitched)
        {
            double noteLeft = note.Right - Math.Clamp(noteAdvance, 0, note.Width);
            double octaveRight = octave.Left + Math.Clamp(octaveAdvance, 0, octave.Width);
            double pad = Math.Max(0, Math.Min(noteLeft - Inset, octave.Right - octaveRight));
            noteCursor = new Rect(noteLeft - pad, cursorTop, octaveRight - noteLeft + 2 * pad, cursorHeight);
            double w = Math.Clamp(octaveAdvance, 0, octave.Width);
            octaveCursor = new Rect(octave.Left - 0.1 * w, cursorTop, 1.2 * w, cursorHeight);
        }
        return new(note, octave, indicator, source, volume, effect, noteCursor, octaveCursor);
    }

    public PatternCellField HitTest(double localX, int effectCount, bool singleTrackerStyle)
        // Preserve the existing hit-test convention for the rightmost two
        // fields (the historical one-DIP inset is not subtracted there).
        => PatternCellFieldGeometry.HitTest(localX, PatternGridGeometry.CellWidth,
            PatternGridGeometry.CellWidth - VolumeWidth - EffectWidth - Source.Left,
            VolumeWidth, EffectWidth, effectCount, singleTrackerStyle,
            octaveLeft: Octave.Left, octaveWidth: Octave.Width);
}

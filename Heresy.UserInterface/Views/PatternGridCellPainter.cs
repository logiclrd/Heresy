using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using Heresy.Core.Patterns;
using Heresy.UserInterface.PatternEditing;

namespace Heresy.UserInterface.Views;

internal readonly record struct PatternGridCellLabels(PatternNoteLabelParts Note, string Source,
    IBrush? SourceBadge, string Volume, string? PitchTooltip = null, string? WarningTooltip = null, string? SourceTooltip = null);

internal readonly record struct PatternGridCellPaintState(IBrush? Background, IBrush? Tint,
    IReadOnlyList<FlattenedSourceRangeCell>? Ranges, bool Active, IBrush CursorBrush,
    PatternCellField Field, EffectStripDecoration EffectSelection, double EffectScroll = 0,
    int DragSourceIndex = -1, int? PendingVolumeTens = null);

/// <summary>The currently measured text of one intersecting editable cell.
/// Dynamic selection, row tint, stack identity and playback state are not
/// copied into this descriptor. The owner retires it when it leaves view or
/// the authoritative labels change.</summary>
internal sealed class PatternGridCellPainter : IDisposable
{
    private static readonly string[] Digits = ["0","1","2","3","4","5","6","7","8","9"];
    private readonly PatternGridTextCache.LayoutScope _text;
    private readonly PatternGridTextCache.Style _regular, _pitch;
    private readonly PatternGridCellLabels _labels;
    private readonly double _scale;
    private PatternGridNoteLayout? _note;
    private PatternGridTextCache.PreparedText? _sourceRegular, _sourceActive;
    private bool _disposed;

    public PatternGridCellPainter(PatternGridTextCache cache, PatternGridTextCache.Style regular,
        PatternGridTextCache.Style pitch, PatternGridCellLabels labels, double scale)
    {
        _text = cache.BeginLayoutScope();
        _regular = regular;
        _pitch = pitch;
        _labels = labels;
        _scale = scale;
    }

    private PatternGridNoteLayout NoteLayout => _note ??= new PatternGridNoteLayout(_text, _labels.Note,
        _pitch, _pitch, _regular, _scale);
    public PatternGridCellGeometry Geometry => NoteLayout.Geometry;
    public PatternGridCellLabels Labels => _labels;

    /// <summary>Paint ordered cell layers. An effects-only fragment need
    /// not measure Note or Source; fixed right-hand stops are arithmetic.
    /// For note/source/cursor geometry, painting and hit testing use exactly
    /// the same retained prepared note layout.</summary>
    public void Draw(DrawingContext context, Rect cell, Rect visible, PatternGridCellPaintState state,
        IReadOnlyList<PatternEffect> effects, PatternGridEffectPainter effectPainter, Func<uint, IBrush> tintBrush)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Rect clip = cell.Intersect(visible);
        if (clip.Width <= 0 || clip.Height <= 0) return;
        Rect content = PatternGridDraw.Inset(cell, 1);
        Rect contentClip = content.Intersect(clip);
        PatternGridDraw.Fill(context, state.Background, cell, clip);
        PatternGridDraw.Border(context, state.Active ? state.CursorBrush : Brushes.Gray, cell, clip, new Thickness(1));
        if (contentClip.Width <= 0 || contentClip.Height <= 0) return;
        PatternGridDraw.Fill(context, state.Tint, content, contentClip);
        if (state.Ranges is { } ranges)
        {
            foreach (var piece in ranges)
            {
                if (!piece.IsOrigin) PatternGridDraw.Fill(context, tintBrush(piece.FillArgb), content, contentClip);
                PatternGridDraw.Border(context, tintBrush(piece.OutlineArgb), content, contentClip,
                    new Thickness(piece.LeftEdge ? 2 : 0, piece.TopEdge ? 2 : 0,
                        piece.RightEdge ? 2 : 0, piece.BottomEdge ? 2 : 0));
            }
        }

        // Note/indicator/Source occupy only the left part of the cell.
        double volumeLeft = content.Right - PatternGridCellGeometry.EffectWidth - PatternGridCellGeometry.VolumeWidth;
        if (contentClip.Left < volumeLeft)
        {
            var note = NoteLayout;
            var geometry = note.Geometry;
            Rect textArea = new(content.Left, content.Top, volumeLeft - content.Left, content.Height);
            if (textArea.Intersect(contentClip) is { Width: > 0, Height: > 0 })
                note.Draw(context, cell.Position, contentClip);

            if (state.Active)
            {
                if (state.Field == PatternCellField.Note
                    || _labels.Note.Lifecycle && state.Field == PatternCellField.Octave)
                    DrawCursor(geometry.NoteCursor);
                else if (state.Field == PatternCellField.Octave)
                    DrawCursor(geometry.OctaveCursor);
            }

            Rect source = CenterField(PatternGridDraw.Translate(geometry.Source, cell.Position));
            DrawSource(context, source, contentClip, state);
        }

        Rect volume = CenterField(new Rect(volumeLeft, content.Y,
            PatternGridCellGeometry.VolumeWidth, content.Height));
        DrawVolume(context, volume, contentClip, state);
        if (state.Active)
            PatternGridDraw.Border(context, state.CursorBrush, content, contentClip, new Thickness(1));
        effectPainter.Draw(context, effects, cell, contentClip, state.EffectSelection,
            state.EffectScroll, state.DragSourceIndex);

        void DrawCursor(Rect relative)
            => PatternGridDraw.Border(context, state.CursorBrush,
                PatternGridDraw.Translate(relative, cell.Position), contentClip, new Thickness(2));
    }

    private static Rect CenterField(Rect bounds) => new(bounds.X, bounds.Y + 1,
        bounds.Width, Math.Max(0, bounds.Height - 2));

    private void DrawSource(DrawingContext context, Rect field, Rect visible, PatternGridCellPaintState state)
    {
        var clip = field.Intersect(visible);
        if (clip.Width <= 0 || clip.Height <= 0) return;
        bool active = state.Active && state.Field == PatternCellField.Source;
        double border = active ? 2 : 1;
        var inner = PatternGridDraw.Inset(field, border);
        double badgeWidth = Math.Max(0, inner.Width - 4);
        double labelWidth = Math.Max(0, badgeWidth - 6);
        if (labelWidth > 0)
        {
            var style = _labels.SourceBadge is not null ? _regular with { Foreground = Brushes.Black } : _regular;
            ref var prepared = ref (active ? ref _sourceActive : ref _sourceRegular);
            var text = prepared ??= _text.Prepare(_labels.Source, style, labelWidth, trimming: TextTrimming.CharacterEllipsis);
            double height = Math.Min(inner.Height, Math.Ceiling(text.Measurement.Height * _scale) / _scale);
            var badge = new Rect(inner.X + 2, inner.Y + (inner.Height - height) / 2, badgeWidth, height);
            if (_labels.SourceBadge is not null)
                PatternGridDraw.Rounded(context, _labels.SourceBadge, null, badge, clip, 2);
            var label = new Rect(badge.X + 3, badge.Y, labelWidth, badge.Height);
            PatternGridTextCache.DrawPreparedInRect(context, text, label, clip);
        }
        if (active) PatternGridDraw.Border(context, state.CursorBrush, field, clip, new Thickness(2));
    }

    private void DrawVolume(DrawingContext context, Rect field, Rect visible, PatternGridCellPaintState state)
    {
        var clip = field.Intersect(visible);
        if (clip.Width <= 0 || clip.Height <= 0) return;
        bool active = state.Active && state.Field == PatternCellField.Volume;
        var inner = PatternGridDraw.Inset(field, active ? 2 : 1);
        if (active && state.PendingVolumeTens is int digit && (uint)digit <= 9)
        {
            int units = _labels.Volume.Length == 2 && _labels.Volume[1] is >= '0' and <= '9'
                ? _labels.Volume[1] - '0' : 0;
            var first = _text.Prepare(Digits[digit], _regular with { Foreground = state.CursorBrush });
            var second = _text.Prepare(Digits[units], _regular);
            double w1 = first.Measurement.WidthIncludingTrailingWhitespace;
            double w2 = second.Measurement.WidthIncludingTrailingWhitespace;
            double x = inner.X + (inner.Width - w1 - w2) / 2;
            Rect innerClip = inner.Intersect(clip);
            first.DrawVisible(context, new Point(x, inner.Y + (inner.Height - first.Measurement.Height) / 2), innerClip);
            second.DrawVisible(context, new Point(x + w1, inner.Y + (inner.Height - second.Measurement.Height) / 2), innerClip);
        }
        else
        {
            var text = _text.Prepare(_labels.Volume, _regular, inner.Width);
            PatternGridTextCache.DrawPreparedInRect(context, text, inner, clip, TextAlignment.Center);
        }
        if (active) PatternGridDraw.Border(context, state.CursorBrush, field, clip, new Thickness(2));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _text.Dispose();
        _note = null;
        _sourceRegular = _sourceActive = null;
    }
}

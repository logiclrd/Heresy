using Avalonia;
using Avalonia.Controls;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;
using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

internal static class PatternSurfaceTestAccess
{
    public static PatternGridSurface Surface(this PatternEditorControl editor)
        => editor.DrawingSurfaceForTesting!;
    public static Rect CellBounds(this PatternEditorControl editor, int row, int channel)
    {
        Assert.That(editor.Surface().Geometry.TryGetCellBounds(row, channel, out var bounds), Is.True);
        return bounds;
    }
    public static Rect RowBounds(this PatternEditorControl editor, int row)
    {
        Assert.That(editor.Surface().Geometry.TryGetRowBounds(row, out var bounds), Is.True);
        return bounds;
    }
    public static Point CellPoint(this PatternEditorControl editor, Window window, int row, int channel, Point local)
        => editor.Surface().TranslatePoint(editor.CellBounds(row, channel).Position + (Vector)local, window)!.Value;
    public static bool FocusSurface(this PatternEditorControl editor)
        => editor.Surface().Focus();
    public static bool FocusedAt(this PatternEditorControl editor, int row, int channel)
        => editor.Surface().IsKeyboardFocusWithin && editor.CursorForTesting.Row == row && editor.CursorForTesting.Channel == channel;
    public static bool ExpandedAt(this PatternEditorControl editor, int row, int channel)
        => editor.ObserveCell(row, channel).State.EffectSelection.Expanded;
    public static Point TabPoint(this PatternEditorControl editor, Window window, int row, int channel,
        int count, int index, double x)
    {
        var state = editor.ObserveCell(row, channel).State;
        var bounds = PatternGridEffectPainter.Bounds(editor.CellBounds(row, channel), state.EffectSelection.Expanded);
        var tab = PatternGridEffectPainter.Placement(count, bounds.Width, state.EffectSelection.Expanded, state.EffectScroll)[index];
        return editor.Surface().TranslatePoint(new Point(bounds.X + tab.X + x, bounds.Center.Y), window)!.Value;
    }
    public static string VolumeDisplay(this PatternEditorControl editor, int row, int channel)
    {
        var cell = editor.ObserveCell(row, channel);
        return cell.State.PendingVolumeTens is int tens
            ? PatternVolumePreviewRenderer.PendingText(tens, cell.Labels.Volume) : cell.Labels.Volume;
    }
}

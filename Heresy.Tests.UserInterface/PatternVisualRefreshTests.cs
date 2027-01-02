using System;
using System.Linq;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;

using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Playback;
using Heresy.UserInterface;
using Heresy.UserInterface.Diagnostics;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.ViewModels;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternVisualRefreshTests
{
    private static Ui1Diagnostics.WorkCounts Observe(Action action)
    {
        using var work = Ui1Diagnostics.ObserveWorkForTesting();
        action();
        return work.Counts;
    }

    [AvaloniaTest]
    public async Task DenseAndEmptyGridsRetainVisibleDescriptorsForLocalCursorAndPlaybackChanges()
    {
        foreach ((int rows, bool dense) in new[] { (128, true), (400, true), (128, false) })
        {
            DocumentWorkspace workspace = new();
            var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Visual", rows, 8);
            if (dense)
                for (int r = 0; r < rows; r++)
                    for (int c = 0; c < 8; c++)
                    {
                        var cell = pattern.Grid.GetOrCreateCell(r,c);
                        cell.Note = new PatternNoteOff();
                        cell.Effects.Add(new TonePortamentoPatternEffect(0x17));
                    }
            var editor = new PatternEditorControl(new Window(), workspace, pattern, () => { }, _ => { });
            var surface = editor.Surface();
            var painter = editor.DrawingPainterForTesting!;
            var clip = new Avalonia.Rect(0, 0, 670, 300);
            using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize(670,300), new Avalonia.Vector(96,96));
            using var drawing = bitmap.CreateDrawingContext();
            surface.CountSubmissionsForTesting = true;
            surface.Collect(drawing, clip);
            Assert.That(surface.LastSubmissions.Fills, Is.GreaterThan(0));
            Assert.That(surface.LastSubmissions.Lines, Is.GreaterThan(0));
            long cells = painter.CellCreations, effects = painter.EffectCreations;
            Assert.That(painter.RetainedCells, Is.LessThan(32));
            Assert.That(surface.LastCollection.Cells, Is.EqualTo(painter.RetainedCells));
            editor.SetCursorPositionForTesting(0,0,PatternCellField.Octave);
            editor.RefreshCursorVisuals();
            surface.Collect(drawing, clip);
            Assert.That(painter.CellCreations, Is.EqualTo(cells));
            Assert.That(painter.EffectCreations, Is.EqualTo(effects));
            await editor.OnCellKeyDownAsync(0,0,new KeyEventArgs { Key = Key.Down, PhysicalKey = PhysicalKey.ArrowDown });
            Assert.That(editor.CursorForTesting.Row, Is.EqualTo(1));
            editor.SetCursorPositionForTesting(1,1,PatternCellField.Source);
            editor.RefreshCursorVisuals();
            editor.SetPlaybackPosition(new(pattern.Id,5,null,null));
            var playback = new UserInterfaceConfiguration().PatternPlaybackRowHighlight;
            Assert.That(((ISolidColorBrush)editor.ObserveCell(5,1).State.Background!).Color, Is.EqualTo(playback));
            Assert.That(((ISolidColorBrush)editor.ObserveRowBackground(5)!).Color, Is.EqualTo(playback));
            editor.SetPlaybackPosition(new(pattern.Id,6,null,null));
            Assert.That(((ISolidColorBrush)editor.ObserveRowBackground(6)!).Color, Is.EqualTo(playback));
            Assert.That((editor.ObserveRowBackground(5) as ISolidColorBrush)?.Color, Is.Not.EqualTo(playback));
            editor.SetPlaybackPosition(null);
            surface.Collect(drawing,clip);
            Assert.That(painter.CellCreations, Is.EqualTo(cells));
            Assert.That(painter.EffectCreations, Is.EqualTo(effects));
            editor.EndHistorySession();
        }
    }

    [AvaloniaTest]
    public void RectangularSelectionAndAliasPlaybackMembershipAreDisplayLocal()
    {
        DocumentWorkspace workspace = new();
        var a = PatternDocumentEditor.CreateDataPattern(workspace, "A",24,3);
        var b = PatternDocumentEditor.CreateDataPattern(workspace, "B",8,2);
        var seq = SequenceDocumentEditor.CreateDataSequence(workspace, "ABA");
        seq.Entries.Add(new SequenceEntry(a.Id));
        seq.Entries.Add(new SequenceEntry(b.Id));
        seq.Entries.Add(new SequenceEntry(a.Id));
        var editor = new PatternEditorControl(new Window(),workspace,PatternEditorContext.ForSequence(workspace.Document,seq,0),() => { },_ => { });
        editor.SetSelectionRegionForTesting(new(2,0,20,1));
        editor.RefreshCursorVisuals();
        var interior = editor.ObserveCell(9,1).State.Background;
        editor.SetSelectionRegionForTesting(new(2,0,21,1));
        editor.RefreshCursorVisuals();
        Assert.That(editor.ObserveCell(9,1).State.Background, Is.SameAs(interior));
        editor.SetSelectionRegionForTesting(new(3,1,21,2));
        editor.RefreshCursorVisuals();
        editor.SetPlaybackPosition(new(a.Id,9,null,null));
        var playback = new UserInterfaceConfiguration().PatternPlaybackRowHighlight;
        Assert.That(((ISolidColorBrush)editor.ObserveCell(9,1).State.Background!).Color, Is.EqualTo(playback));
        editor.SetPlaybackPosition(new(a.Id,9,seq.Id,2));
        Assert.That(((ISolidColorBrush)editor.ObserveCell(41,1).State.Background!).Color, Is.EqualTo(playback));
        Assert.That(editor.ObserveCell(9,1).State.Background, Is.SameAs(interior));
        editor.SetPlaybackPosition(null);
        editor.EndHistorySession();
    }

    [AvaloniaTest]
    public void FocusChangesRecolorSelectionWithoutReplacingSurface()
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace,"Focus",8,2);
        pattern.Grid.GetOrCreateCell(0,0).Effects.Add(new VibratoPatternEffect(0x12));
        Window window = new() { Width = 1100, Height = 700 };
        var editor = new PatternEditorControl(window,workspace,pattern,() => { },_ => { });
        window.Content = editor;
        window.Show();
        try
        {
            window.UpdateLayout();
            editor.FocusSurface();
            editor.SetCursorPositionForTesting(0,0,PatternCellField.EffectCommand);
            editor.SetSelectionRegionForTesting(new(0,0,3,1));
            editor.RefreshCursorVisuals();
            var surface = editor.Surface();
            var selected = new UserInterfaceConfiguration().PatternSelectionHighlight;
            Assert.That(((ISolidColorBrush)editor.ObserveCell(1,1).State.Background!).Color, Is.EqualTo(selected));
            editor._rowCount.Focus();
            Color gray = ((ISolidColorBrush)editor.ObserveCell(1,1).State.Background!).Color;
            Assert.That(gray.R, Is.EqualTo(gray.G));
            Assert.That(gray.G, Is.EqualTo(gray.B));
            Assert.That(gray.A, Is.EqualTo(selected.A));
            Assert.That(editor.Surface(), Is.SameAs(surface));
            editor.FocusSurface();
            Assert.That(((ISolidColorBrush)editor.ObserveCell(1,1).State.Background!).Color, Is.EqualTo(selected));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void EqualEffectDecorationRetainsMeasuredLayoutsAndCreatesNoMenus()
    {
        var workspace = new DocumentWorkspace();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Effects", 2, 1);
        var cell = pattern.Grid.GetOrCreateCell(0, 0);
        cell.Effects.Add(new TonePortamentoPatternEffect(0x12));
        var editor = new PatternEditorControl(new Window(), workspace, pattern, () => { }, _ => { });
        var surface = editor.Surface();
        var painter = editor.DrawingPainterForTesting!;
        using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize(362,100), new Avalonia.Vector(96,96));
        using var drawing = bitmap.CreateDrawingContext();
        var bounds = new Avalonia.Rect(0,0,362,100);
        surface.Collect(drawing, bounds);
        long initial = painter.EffectCreations;
        editor.SetCursorPositionForTesting(0,0,PatternCellField.EffectCommand);
        editor.RefreshCursorVisuals();
        var work = Observe(() => surface.Collect(drawing,bounds));
        Assert.That(work.Menus, Is.Zero);
        Assert.That(work.Choices, Is.Zero);
        Assert.That(painter.EffectCreations, Is.EqualTo(initial));
        Assert.That(editor.ObserveCell(0,0).State.EffectSelection.Segment(1,0,ExpandedEffectField.Command), Is.True);
        editor.SetCursorPositionForTesting(0,0,PatternCellField.EffectParameter);
        editor.RefreshCursorVisuals();
        surface.Collect(drawing,bounds);
        Assert.That(painter.EffectCreations, Is.EqualTo(initial));
        Assert.That(editor.ObserveCell(0,0).State.EffectSelection.Segment(1,0,ExpandedEffectField.Parameter), Is.True);
        cell.Effects[0] = new TonePortamentoPatternEffect(0x13);
        editor.RefreshCell(0,0);
        surface.Collect(drawing,bounds);
        Assert.That(painter.EffectCreations, Is.EqualTo(initial + 1));
        Assert.That(painter.RetainedEffects, Is.EqualTo(1));
    }
}

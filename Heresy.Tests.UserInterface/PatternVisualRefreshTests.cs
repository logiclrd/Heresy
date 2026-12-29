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

    private static void AssertLocal(Ui1Diagnostics.WorkCounts work, int cells, int headers = 0)
    {
        Assert.Multiple(() =>
        {
            Assert.That(work.Cells, Is.EqualTo(cells));
            Assert.That(work.Headers, Is.EqualTo(headers));
            Assert.That(work.Rebuilds, Is.Zero);
            Assert.That(work.Tabs, Is.Zero);
            Assert.That(work.Menus, Is.Zero);
            Assert.That(work.Choices, Is.Zero);
            Assert.That(work.MenuShells, Is.Zero);
        });
    }

    [AvaloniaTest]
    public async Task DenseAndEmptyGridsRetainTabsForLocalCursorAndPlaybackChanges()
    {
        foreach ((int rows, bool dense) in new[] { (128, true), (400, true), (128, false) })
        {
            DocumentWorkspace workspace = new();
            var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Visual", rows, 8);
            if (dense)
                for (int r = 0; r < rows; r++)
                    for (int c = 0; c < 8; c++)
                    {
                        var cell = pattern.Grid.GetOrCreateCell(r, c);
                        cell.Note = new PatternNoteOff();
                        cell.Effects.Add(new TonePortamentoPatternEffect(0x17));
                    }
            PatternEditorControl editor;
            using (var work = Ui1Diagnostics.ObserveWorkForTesting())
            {
                editor = new(new Window(), workspace, pattern, () => { }, _ => { });
                Assert.That(work.Counts.Menus, Is.Zero);
                Assert.That(work.Counts.Choices, Is.Zero);
            }
            var retained = editor.EffectStripsForTesting[(10, 1)];
            var children = retained._canvas.Children.ToArray();
            var noOp = Observe(editor.RefreshCursorVisuals);
            AssertLocal(noOp, 0);
            Assert.That(noOp.PropertyWrites, Is.Zero);

            var one = Observe(() =>
            {
                editor.SetCursorPositionForTesting(0, 0, PatternCellField.Octave);
                editor.RefreshCursorVisuals();
            });
            AssertLocal(one, 1);
            if (dense)
            {
                Assert.That(editor.NoteFieldsForTesting[(0, 0)].BorderBrush, Is.SameAs(Brushes.Gray));
                Assert.That(editor.OctaveFieldsForTesting[(0, 0)].BorderBrush, Is.SameAs(Brushes.Transparent));
            }
            using (var work = Ui1Diagnostics.ObserveWorkForTesting())
            {
                await editor.OnCellKeyDownAsync(0, 0, new KeyEventArgs { Key = Key.Down, PhysicalKey = PhysicalKey.ArrowDown });
                AssertLocal(work.Counts, 2);
            }
            Assert.That(editor.CursorForTesting.Row, Is.EqualTo(1));

            AssertLocal(Observe(() =>
            {
                editor.SetCursorPositionForTesting(1, 1, PatternCellField.Source);
                editor.RefreshCursorVisuals();
            }), 2);
            Assert.That(editor.SourceFieldsForTesting[(1, 1)].BorderThickness.Left, Is.EqualTo(2));
            Assert.That(editor.SourceFieldsForTesting[(1, 0)].BorderThickness.Left, Is.EqualTo(1));

            AssertLocal(Observe(() => editor.SetPlaybackPosition(new(pattern.Id, 5, null, null))), 8, 1);
            Color playback = new UserInterfaceConfiguration().PatternPlaybackRowHighlight;
            Assert.That(((ISolidColorBrush)editor.CellBordersForTesting[(5, 6)].Background!).Color, Is.EqualTo(playback));
            Assert.That(((ISolidColorBrush)editor.RowHeadersForTesting[5].Background!).Color, Is.EqualTo(playback));
            AssertLocal(Observe(() => editor.SetPlaybackPosition(new(pattern.Id, 6, null, null))), 16, 2);
            AssertLocal(Observe(() => editor.SetPlaybackPosition(new(pattern.Id, 6, null, null))), 0);
            Assert.That(((ISolidColorBrush)editor.RowHeadersForTesting[6].Background!).Color, Is.EqualTo(playback));
            Assert.That(((ISolidColorBrush)editor.RowHeadersForTesting[5].Background!).Color, Is.Not.EqualTo(playback));
            AssertLocal(Observe(() => editor.SetPlaybackPosition(null)), 8, 1);
            Assert.That(retained._canvas.Children.ToArray(), Is.EqualTo(children));
            editor.EndHistorySession();
        }
    }

    [AvaloniaTest]
    public void RectangularSelectionDeltaAndAliasPlaybackMembershipAreDisplayLocal()
    {
        DocumentWorkspace workspace = new();
        var a = PatternDocumentEditor.CreateDataPattern(workspace, "A", 24, 3);
        var b = PatternDocumentEditor.CreateDataPattern(workspace, "B", 8, 2);
        var seq = SequenceDocumentEditor.CreateDataSequence(workspace, "ABA");
        seq.Entries.Add(new SequenceEntry(a.Id));
        seq.Entries.Add(new SequenceEntry(b.Id));
        seq.Entries.Add(new SequenceEntry(a.Id));
        PatternEditorControl editor = new(new Window(), workspace,
            PatternEditorContext.ForSequence(workspace.Document, seq, 0), () => { }, _ => { });
        editor.SetSelectionRegionForTesting(new(2, 0, 20, 1));
        editor.RefreshCursorVisuals();
        var interior = editor.CellBordersForTesting[(9, 1)].Background;
        AssertLocal(Observe(() =>
        {
            editor.SetSelectionRegionForTesting(new(2, 0, 21, 1));
            editor.RefreshCursorVisuals();
        }), 2);
        Assert.That(editor.CellBordersForTesting[(9, 1)].Background, Is.SameAs(interior));
        AssertLocal(Observe(() =>
        {
            editor.SetSelectionRegionForTesting(new(3, 1, 21, 2));
            editor.RefreshCursorVisuals();
        }), 40); // 40 + 38 - 2*19

        // No order identity maps both A occurrences. Adding the exact
        // occurrence identity removes only the first highlighted row.
        AssertLocal(Observe(() => editor.SetPlaybackPosition(new(a.Id, 9, null, null))), 6, 2);
        AssertLocal(Observe(() => editor.SetPlaybackPosition(new(a.Id, 9, seq.Id, 2))), 3, 1);
        var alias = editor.CellBordersForTesting[(41, 1)].Background;
        Assert.That(((ISolidColorBrush)alias!).Color,
            Is.EqualTo(new UserInterfaceConfiguration().PatternPlaybackRowHighlight));
        Assert.That(editor.CellBordersForTesting[(9, 1)].Background, Is.SameAs(interior));
        AssertLocal(Observe(() => editor.SetPlaybackPosition(null)), 3, 1);
        editor.RefreshGrid();
        AssertLocal(Observe(editor.RefreshCursorVisuals), 0);
    }

    [AvaloniaTest]
    public void FocusChangesRecolorSelectionWithoutReconstructingTabs()
    {
        DocumentWorkspace workspace = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Focus", 8, 2);
        pattern.Grid.GetOrCreateCell(0, 0).Effects.Add(new VibratoPatternEffect(0x12));
        Window window = new() { Width = 1100, Height = 700 };
        PatternEditorControl editor = new(window, workspace, pattern, () => { }, _ => { });
        window.Content = editor;
        window.Show();
        try
        {
            window.UpdateLayout();
            editor.CellBordersForTesting[(0, 0)].Focus();
            editor.SetCursorPositionForTesting(0, 0, PatternCellField.EffectCommand);
            editor.SetSelectionRegionForTesting(new(0, 0, 3, 1));
            editor.RefreshCursorVisuals();
            var strip = editor.EffectStripsForTesting[(0, 0)];
            var tab = (Border)strip._canvas.Children[0];
            Color selected = new UserInterfaceConfiguration().PatternSelectionHighlight;
            Assert.That(((ISolidColorBrush)editor.CellBordersForTesting[(1, 1)].Background!).Color, Is.EqualTo(selected));
            var focusLoss = Observe(() => editor._rowCount.Focus());
            AssertLocal(focusLoss, 8);
            Color gray = ((ISolidColorBrush)editor.CellBordersForTesting[(1, 1)].Background!).Color;
            Assert.That(gray.R, Is.EqualTo(gray.G));
            Assert.That(gray.G, Is.EqualTo(gray.B));
            Assert.That(gray.A, Is.EqualTo(selected.A));
            Assert.That(strip._canvas.Children[0], Is.SameAs(tab));
            AssertLocal(Observe(() => editor.CellBordersForTesting[(0, 0)].Focus()), 8);
            Assert.That(((ISolidColorBrush)editor.CellBordersForTesting[(1, 1)].Background!).Color, Is.EqualTo(selected));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void EqualStripContentAndDecorationKeepCanvasAndMenus()
    {
        var effect = new TonePortamentoPatternEffect(0x12);
        PatternEffectStripControl strip = new(280, 54, 26,
            () => { }, (_, _) => { }, _ => { }, (_, _) => { }, () => { },
            () => { }, () => { }, _ => { }, (_, _) => { }, (_, _) => { }, (_, _, _) => { });
        strip.SetEffects([PatternEffectViewModel.Create(effect)]);
        Border tab = (Border)strip._canvas.Children[0];
        var menu = tab.ContextMenu;
        var unchanged = Observe(() =>
        {
            strip.SetEffects([PatternEffectViewModel.Create(effect)]);
            strip.SetVisualState(false, false, PatternCellField.Volume, 42, ExpandedEffectField.Native, false);
        });
        AssertLocal(unchanged, 0);
        Assert.That(unchanged.PropertyWrites, Is.Zero);
        var selected = Observe(() => strip.SetVisualState(false, true, PatternCellField.EffectCommand, -1, default));
        AssertLocal(selected, 0);
        Grid segments = (Grid)tab.Child!;
        Assert.That(((Border)segments.Children[0]).BorderThickness.Left, Is.EqualTo(2));
        Assert.That(((Border)segments.Children[0]).BorderBrush, Is.SameAs(Brushes.White));
        AssertLocal(Observe(() => strip.SetVisualState(false, true, PatternCellField.EffectParameter, -1, default, false)), 0);
        Assert.That(((Border)segments.Children[0]).BorderThickness.Left, Is.Zero);
        Assert.That(((Border)segments.Children[1]).BorderBrush, Is.SameAs(Brushes.Gray));
        Assert.That(strip._canvas.Children[0], Is.SameAs(tab));
        Assert.That(tab.ContextMenu, Is.SameAs(menu));
        Assert.That(menu!.ItemsSource, Is.Null);
        AssertLocal(Observe(() => strip.SetEffects([PatternEffectViewModel.Create(new TonePortamentoPatternEffect(0x12))])), 0);
        Assert.That(strip._canvas.Children[0], Is.SameAs(tab));
        var changed = Observe(() => strip.SetEffects([PatternEffectViewModel.Create(new TonePortamentoPatternEffect(0x13))]));
        Assert.That(changed.Rebuilds, Is.EqualTo(1));
        Assert.That(changed.Choices, Is.Zero);
        Assert.That(strip._canvas.Children[0], Is.Not.SameAs(tab));
    }
}

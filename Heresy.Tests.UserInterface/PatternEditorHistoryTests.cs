using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;

using Heresy.Core.Patterns;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternEditorHistoryTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object owner, string name)
        => (T)owner.GetType().GetField(name, Flags)!.GetValue(owner)!;

    [AvaloniaTest]
    public async Task PhysicalNotesSharePendingBatchAndReplayRestoresLogicalCell()
    {
        DocumentWorkspace work = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(work, "Pattern", 8, 2);
        Window window = new() { Width = 1400, Height = 900 };
        var editor = new PatternEditorControl(window, work, pattern, () => { }, _ => { });
        window.Content = editor;
        window.Show();
        try
        {
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            void Press(Key key, PhysicalKey physical, string text, RawInputModifiers mods = RawInputModifiers.None)
            {
                window.KeyPress(key, mods, physical, text);
                window.KeyRelease(key, mods, physical, text);
                window.UpdateLayout();
            }
            Border Cell(int row, int channel) => Field<Dictionary<(int,int), Border>>(editor, "_cellBorders")[(row,channel)];
            Assert.That(Cell(0,0).Focus(), Is.True);
            var originalGrid = Field<Grid>(editor, "_patternGrid");
            Border unchanged = Cell(7,1);
            Border changed = Cell(0,0);
            var scroll = Field<ScrollViewer>(editor, "_scroll");
            var originalOffset = scroll.Offset;
            uint revision = work.Document.AudioRevision;
            Press(Key.Z, PhysicalKey.Z, "z");
            Press(Key.X, PhysicalKey.X, "x");
            Assert.That(pattern.Grid[0,0]!.Note, Is.TypeOf<StartPatternNote>());
            Assert.That(pattern.Grid[1,0]!.Note, Is.TypeOf<StartPatternNote>());
            Assert.That(editor.CanUndo, Is.True);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 2));
            Press(Key.Z, PhysicalKey.Z, "z", RawInputModifiers.Control);
            Assert.That(pattern.Grid.EnumerateNonEmptyCells(), Is.Empty);
            Assert.That(editor.CanUndo, Is.False);
            Assert.That(editor.CanRedo, Is.True);
            Assert.That(Cell(0,0).IsKeyboardFocusWithin, Is.True);
            Assert.That(Field<Grid>(editor, "_patternGrid"), Is.SameAs(originalGrid));
            Assert.That(Cell(0,0), Is.SameAs(changed));
            Assert.That(Cell(7,1), Is.SameAs(unchanged));
            Assert.That(scroll.Offset, Is.EqualTo(originalOffset));
            Press(Key.Z, PhysicalKey.Z, "z", RawInputModifiers.Control | RawInputModifiers.Shift);
            Assert.That(pattern.Grid[0,0]!.Note, Is.TypeOf<StartPatternNote>());
            Assert.That(pattern.Grid[1,0]!.Note, Is.TypeOf<StartPatternNote>());
            Assert.That(Cell(1,0).IsKeyboardFocusWithin, Is.True);
            Assert.That(Field<Grid>(editor, "_patternGrid"), Is.SameAs(originalGrid));
            Assert.That(scroll.Offset, Is.EqualTo(originalOffset));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 4));

            Press(Key.C, PhysicalKey.C, "c");
            editor.CommitPendingVolumeOnLeavingEditor();
            Assert.That(editor.CanUndo, Is.True);
            editor.ReplayHistory(false);
            Assert.That(pattern.Grid[1,0]!.Note, Is.TypeOf<StartPatternNote>());
            Assert.That(editor.CanRedo, Is.True);
        }
        finally { window.Close(); }
    }

    [TestCase(100, 180, 90, 100, 500, true, 90)]
    [TestCase(100, 180, 140, 100, 500, true, 100)]
    [TestCase(100, 180, 10, 100, 500, true, 80)]
    [TestCase(100, 280, 90, 100, 500, true, 180)]
    [TestCase(100, 280, 220, 100, 500, false, 100)]
    [TestCase(420, 510, 200, 100, 500, true, 400)]
    public void ChangedRangeScrollsMinimallyOrAnchorsPreferredEdge(double start, double end,
        double current, double viewport, double extent, bool preferEnd, double expected)
        => Assert.That(PatternHistoryViewport.Offset(start, end, current, viewport, extent, preferEnd),
            Is.EqualTo(expected));

    [AvaloniaTest]
    public async Task LayoutApplyIsSeparateFromGridBatch()
    {
        DocumentWorkspace work = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(work, "Pattern", 4, 1);
        Window window = new() { Width = 1400, Height = 900 };
        var editor = new PatternEditorControl(window, work, pattern, () => { }, _ => { });
        window.Content = editor;
        window.Show();
        try
        {
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var cursor = Field<PatternEffectCursor>(editor, "_cursor");
            cursor.SetPosition(0, 0, PatternCellField.Note);
            window.KeyPress(Key.Z, RawInputModifiers.None, PhysicalKey.Z, "z");
            window.KeyRelease(Key.Z, RawInputModifiers.None, PhysicalKey.Z, "z");
            Assert.That(pattern.Grid[0,0]!.Note, Is.TypeOf<StartPatternNote>());
            Field<TextBox>(editor, "_rowCount").Text = "8";
            await (Task)typeof(PatternEditorControl).GetMethod("ApplyLayoutAsync", Flags)!.Invoke(editor, null)!;
            Assert.That(pattern.RowCount, Is.EqualTo(8));
            editor.ReplayHistory(false);
            Assert.That(pattern.RowCount, Is.EqualTo(4));
            Assert.That(pattern.Grid[0,0]!.Note, Is.TypeOf<StartPatternNote>());
            editor.ReplayHistory(false);
            Assert.That(pattern.Grid.EnumerateNonEmptyCells(), Is.Empty);
            editor.ReplayHistory(true);
            editor.ReplayHistory(true);
            Assert.That(pattern.RowCount, Is.EqualTo(8));
            Assert.That(pattern.Grid[0,0]!.Note, Is.TypeOf<StartPatternNote>());
        }
        finally { window.Close(); }
    }
}

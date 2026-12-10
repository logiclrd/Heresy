using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;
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
    public async Task StaleCellInputCannotMutateEndedOrReplacedPatternHistory()
    {
        foreach (bool replaceDocument in new[] { false, true })
        {
            DocumentWorkspace work = new();
            var pattern = PatternDocumentEditor.CreateDataPattern(work, "Pattern", 8, 1);
            Window window = new() { Width = 1400, Height = 900 };
            var editor = new PatternEditorControl(window, work, pattern, () => { }, _ => { });
            window.Content = editor;
            window.Show();
            try
            {
                window.UpdateLayout();
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var cell = Field<Dictionary<(int,int), Border>>(editor, "_cellBorders")[(0,0)];
                Assert.That(cell.Focus(), Is.True);
                // Model both the end-before-detach boundary and replacement
                // of the document while an old routed event is in flight.
                if (replaceDocument) work.New();
                else typeof(PatternEditorControl).GetMethod("EndHistorySession", Flags)!
                    .Invoke(editor, null);
                uint revision = work.Document.DocumentRevision;
                var key = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Q,
                    PhysicalKey = PhysicalKey.Q,
                    KeyModifiers = KeyModifiers.None,
                    KeySymbol = "q",
                };
                await (Task)typeof(PatternEditorControl).GetMethod("OnCellKeyDownAsync", Flags)!
                    .Invoke(editor, [0, 0, key])!;
                Assert.That(key.Handled, Is.True);
                var input = new TextInputEventArgs
                {
                    RoutedEvent = InputElement.TextInputEvent,
                    Text = ".",
                };
                cell.RaiseEvent(input);
                Assert.That(input.Handled, Is.True);
                Assert.That(pattern.Grid.EnumerateNonEmptyCells(), Is.Empty);
                Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
                Assert.That(editor.CanUndo, Is.False);
            }
            finally { window.Close(); }
        }
    }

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
            uint compatible = work.Document.ManualPreparationRevision;
            var empty = work.Document.CaptureManualSongRevision();
            int Starts(SongRevision<DataPatternDefinition.FrozenContent, ManualSongRevisionBase> view)
                => view.Objects[pattern.Id].Value.EnumerateRawSteps(new SequencingContext
                    { ResolvePatternSourcesAtRowTime = true })
                    .OfType<RawPatternStep.Emit>().SelectMany(e => e.Note.Commands)
                    .OfType<StartNoteCommand>().Count();
            Press(Key.Z, PhysicalKey.Z, "z");
            Press(Key.X, PhysicalKey.X, "x");
            var entered = work.Document.CaptureManualSongRevision();
            Assert.That(Starts(empty), Is.Zero);
            Assert.That(Starts(entered), Is.EqualTo(2));
            Assert.That(pattern.Grid[0,0]!.Note, Is.TypeOf<StartPatternNote>());
            Assert.That(pattern.Grid[1,0]!.Note, Is.TypeOf<StartPatternNote>());
            Assert.That(editor.CanUndo, Is.True);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 2));
            Press(Key.Z, PhysicalKey.Z, "z", RawInputModifiers.Control);
            Assert.That(pattern.Grid.EnumerateNonEmptyCells(), Is.Empty);
            var undone = work.Document.CaptureManualSongRevision();
            Assert.That(Starts(undone), Is.Zero);
            Assert.That(undone, Is.Not.SameAs(empty));
            Assert.That(entered.Superseder, Is.SameAs(undone));
            Assert.That(Starts(entered), Is.EqualTo(2));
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
            var redone = work.Document.CaptureManualSongRevision();
            Assert.That(Starts(redone), Is.EqualTo(2));
            Assert.That(undone.Superseder, Is.SameAs(redone));
            Assert.That(Starts(undone), Is.Zero);
            Assert.That(redone.Metadata, Is.SameAs(empty.Metadata));
            Assert.That(work.Document.ManualPreparationRevision, Is.EqualTo(compatible));

            Press(Key.C, PhysicalKey.C, "c");
            editor.CommitPendingVolumeOnLeavingEditor();
            Assert.That(editor.CanUndo, Is.True);
            editor.ReplayHistory(false);
            Assert.That(pattern.Grid[1,0]!.Note, Is.TypeOf<StartPatternNote>());
            Assert.That(editor.CanRedo, Is.True);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task ToolbarAndChannelRoundTripCloseBatchesWithoutRecordingPreferences()
    {
        DocumentWorkspace work = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(work, "Pattern", 12, 2);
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
            var octave = Field<ComboBox>(editor, "_noteOctave");
            var skip = Field<NumericUpDown>(editor, "_skipEditor");
            Assert.That(Cell(0,0).Focus(), Is.True);
            Press(Key.Z, PhysicalKey.Z, "z");
            Press(Key.X, PhysicalKey.X, "x");
            octave.SelectedItem = 5;
            Press(Key.C, PhysicalKey.C, "c");
            // Merely visiting another channel and coming back is a boundary.
            Press(Key.Right, PhysicalKey.ArrowRight, "", RawInputModifiers.Alt);
            Press(Key.Left, PhysicalKey.ArrowLeft, "", RawInputModifiers.Alt);
            Press(Key.V, PhysicalKey.V, "v");
            skip.Value = 2;
            Press(Key.B, PhysicalKey.B, "b");
            Assert.That(pattern.Grid[4,0]!.Note, Is.TypeOf<StartPatternNote>());
            editor.ReplayHistory(false);
            Assert.That(pattern.Grid[4,0], Is.Null);
            Assert.That(pattern.Grid[3,0]!.Note, Is.TypeOf<StartPatternNote>());
            editor.ReplayHistory(false);
            Assert.That(pattern.Grid[3,0], Is.Null);
            Assert.That(pattern.Grid[2,0]!.Note, Is.TypeOf<StartPatternNote>());
            editor.ReplayHistory(false);
            Assert.That(pattern.Grid[2,0], Is.Null);
            Assert.That(pattern.Grid[1,0]!.Note, Is.TypeOf<StartPatternNote>());
            editor.ReplayHistory(false);
            Assert.That(pattern.Grid.EnumerateNonEmptyCells(), Is.Empty);
            Assert.That(editor.CanUndo, Is.False);
            Assert.That(octave.SelectedItem, Is.EqualTo(5));
            Assert.That(skip.Value, Is.EqualTo(2m));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task FocusOutsideGridWithoutPreferenceChangeClosesBatch()
    {
        DocumentWorkspace work = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(work, "Pattern", 8, 1);
        Window window = new() { Width = 1400, Height = 900 };
        var editor = new PatternEditorControl(window, work, pattern, () => { }, _ => { });
        window.Content = editor;
        window.Show();
        try
        {
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            void Note()
            {
                window.KeyPress(Key.Z, RawInputModifiers.None, PhysicalKey.Z, "z");
                window.KeyRelease(Key.Z, RawInputModifiers.None, PhysicalKey.Z, "z");
                window.UpdateLayout();
            }
            var cells = Field<Dictionary<(int,int), Border>>(editor, "_cellBorders");
            Assert.That(cells[(0,0)].Focus(), Is.True);
            Note();
            Assert.That(Field<TextBox>(editor, "_rowCount").Focus(), Is.True);
            Assert.That(cells[(1,0)].Focus(), Is.True);
            Note();
            editor.ReplayHistory(false);
            Assert.That(pattern.Grid[1,0], Is.Null);
            Assert.That(pattern.Grid[0,0]!.Note, Is.TypeOf<StartPatternNote>());
            editor.ReplayHistory(false);
            Assert.That(pattern.Grid.EnumerateNonEmptyCells(), Is.Empty);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task ReorderedExpandedEffectRestoresSelectedStackMemberInBothDirections()
    {
        DocumentWorkspace work = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(work, "Pattern", 8, 1);
        var cell = pattern.Grid.GetOrCreateCell(0,0);
        cell.Effects.Add(new TrackerSpeedPatternEffect(3));
        cell.Effects.Add(new TrackerTempoPatternEffect(125));
        work.Document.MarkChanged(true);
        Window window = new() { Width = 1400, Height = 900 };
        var editor = new PatternEditorControl(window, work, pattern, () => { }, _ => { });
        window.Content = editor;
        window.Show();
        try
        {
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var cursor = Field<PatternEffectCursor>(editor, "_cursor");
            typeof(PatternEditorControl).GetMethod("SelectExpandedEffect", Flags)!
                .Invoke(editor, [0, 0, 0, ExpandedEffectField.Parameter]);
            typeof(PatternEditorControl).GetMethod("ReorderEffectByDrag", Flags)!
                .Invoke(editor, [0, 0, 0, 1]);
            Assert.That(cursor.ExpandedEffectIndex, Is.EqualTo(1));
            Assert.That(pattern.Grid[0,0]!.Effects[1], Is.TypeOf<TrackerSpeedPatternEffect>());
            editor.ReplayHistory(false);
            Assert.That(cursor.IsExpanded, Is.True);
            Assert.That(cursor.ExpandedEffectIndex, Is.Zero);
            Assert.That(pattern.Grid[0,0]!.Effects[0], Is.TypeOf<TrackerSpeedPatternEffect>());
            editor.ReplayHistory(true);
            Assert.That(cursor.IsExpanded, Is.True);
            Assert.That(cursor.ExpandedEffectIndex, Is.EqualTo(1));
            Assert.That(pattern.Grid[0,0]!.Effects[1], Is.TypeOf<TrackerSpeedPatternEffect>());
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
            var rows = Field<TextBox>(editor, "_rowCount");
            Assert.That(rows.IsFocused, Is.True);
            Assert.That(rows.CaretIndex, Is.EqualTo(rows.Text!.Length));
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

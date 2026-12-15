using System;
using System.Linq;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

using Heresy.Core.Objects;
using Heresy.Core.Sequences;
using Heresy.UserInterface;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Views;

using NUnit.Framework;

using Heresy.UserInterface.Keyboard;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class SequenceEditorHistoryTests
{
    [AvaloniaTest]
    public void AllDiscreteActionsReplayInPlaceAndPublishOneRevisionPerStep()
    {
        DocumentWorkspace work = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(work, "A");
        var other = PatternDocumentEditor.CreateDataPattern(work, "B");
        var sequence = SequenceDocumentEditor.CreateDataSequence(work, "Arrangement");
        var previousRoot = SequenceDocumentEditor.CreateDataSequence(work, "Previous");
        SequenceDocumentEditor.SetRootSequence(work, previousRoot);
        SequenceDocumentEditor.InsertEntry(work, sequence, 0, pattern.Id, 0);
        SequenceDocumentEditor.InsertEntry(work, sequence, 1, other.Id, 1);
        work.RecordSongCheckpoint();
        SongDocument song = work.Document;
        SequenceEditorControl editor = new(work, sequence, () => { }, _ => { }, (_, _) => { });
        Window window = new() { Content = editor, Width = 1300, Height = 800 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var rows = editor.EntryRowsForTesting;
            TextBox Start(int index) => ((Grid)rows[index].Child!).Children.OfType<TextBox>().Single();
            Button RowButton(int index, string label) => rows[index].GetVisualDescendants()
                .OfType<Button>().Single(b => Equals(b.Content, label));
            Button Named(string label) => editor.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, label));
            void Orders(params SequenceEntry[] expected) => Assert.That(sequence.Entries, Is.EqualTo(expected));
            void Replay(Key key)
            {
                uint revision = song.AudioRevision;
                Assert.That(Press(editor, key).Handled, Is.True);
                Assert.That(song.AudioRevision, Is.EqualTo(revision + 1));
                Assert.That(work.Document, Is.SameAs(song));
                Assert.That(song.Objects[sequence.Id], Is.SameAs(sequence));
            }
            Click(editor._setRoot);
            Assert.That(song.RootSequenceId, Is.EqualTo(sequence.Id));
            editor._addStartRow.Text = "7";
            Click(Named("Add Pattern"));
            Orders(new(pattern.Id, 0), new(other.Id, 1), new(pattern.Id, 7));
            Start(0).Text = "12";
            Start(1).Text = "21";
            Click(editor._applyAll);
            Orders(new(pattern.Id, 12), new(other.Id, 21), new(pattern.Id, 7));
            Click(RowButton(2, "↑"));
            Orders(new(pattern.Id, 12), new(pattern.Id, 7), new(other.Id, 21));
            Click(RowButton(0, "Remove"));
            Orders(new(pattern.Id, 7), new(other.Id, 21));

            Replay(Key.Z);
            Orders(new(pattern.Id, 12), new(pattern.Id, 7), new(other.Id, 21));
            Replay(Key.Z);
            Orders(new(pattern.Id, 12), new(other.Id, 21), new(pattern.Id, 7));
            Replay(Key.Z);
            Orders(new(pattern.Id, 0), new(other.Id, 1), new(pattern.Id, 7));
            Replay(Key.Z);
            Orders(new(pattern.Id, 0), new(other.Id, 1));
            Replay(Key.Z);
            Assert.That(song.RootSequenceId, Is.EqualTo(previousRoot.Id));
            uint baseline = song.AudioRevision;
            Assert.That(Press(editor, Key.Z).Handled, Is.True);
            Assert.That(song.AudioRevision, Is.EqualTo(baseline));
            for (int i = 0; i < 5; i++) Replay(Key.Y);
            Orders(new(pattern.Id, 7), new(other.Id, 21));
            Assert.That(song.RootSequenceId, Is.EqualTo(sequence.Id));
            Assert.That(work.CanRedoSong, Is.False);
            Assert.That(work.RecordSongCheckpoint(), Is.True);
            Assert.That(work.TryUndoSong(), Is.True);
            Assert.That(((DataSequenceDefinition)work.Document.Objects[sequence.Id]).Entries.Count, Is.EqualTo(2));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void DraftInputsAreNotDestroyedAndReopeningStartsWithEmptyLocalHistory()
    {
        DocumentWorkspace work = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(work, "A");
        var sequence = SequenceDocumentEditor.CreateDataSequence(work, "Sequence");
        SequenceDocumentEditor.InsertEntry(work, sequence, 0, pattern.Id);
        SequenceEditorControl editor = new(work, sequence, () => { }, _ => { }, (_, _) => { });
        Window window = new() { Content = editor, Width = 1300, Height = 800 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var rows = editor.EntryRowsForTesting;
            TextBox Start() => ((Grid)rows[0].Child!).Children.OfType<TextBox>().Single();
            Start().Text = "5";
            Click(editor._applyAll);
            Assert.That(sequence.Entries[0].StartRow, Is.EqualTo(5));
            Start().Text = "invalid";
            uint revision = work.Document.AudioRevision;
            Assert.That(Start().Focus(), Is.True);
            Assert.That(Press(Start(), Key.Z).Handled, Is.True);
            Assert.That(Start().Text, Is.EqualTo("invalid"));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision));
            Start().Text = "5";
            Assert.That(Press(Start(), Key.Z).Handled, Is.True);
            Assert.That(sequence.Entries[0].StartRow, Is.Zero);
            Assert.That(Press(editor, Key.Z, ApplicationShortcutKeys.PrimaryModifier | KeyModifiers.Shift).Handled, Is.True);
            Assert.That(sequence.Entries[0].StartRow, Is.EqualTo(5));
            editor.EndHistorySession();
            SequenceEditorControl reopened = new(work, sequence, () => { }, _ => { }, (_, _) => { });
            window.Content = reopened;
            window.UpdateLayout();
            Assert.That(Press(reopened, Key.Z).Handled, Is.True);
            Assert.That(sequence.Entries[0].StartRow, Is.EqualTo(5));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void HistoricalMissingPatternReferenceRestoresAndExternalMutationRefusesReplay()
    {
        DocumentWorkspace work = new();
        var missing = PatternDocumentEditor.CreateDataPattern(work, "Missing");
        var live = PatternDocumentEditor.CreateDataPattern(work, "Live");
        var sequence = SequenceDocumentEditor.CreateDataSequence(work, "Sequence");
        SequenceDocumentEditor.InsertEntry(work, sequence, 0, missing.Id, 9);
        work.Document.Remove(missing.Id);
        SequenceEditorControl editor = new(work, sequence, () => { }, _ => { }, (_, _) => { });
        var rows = editor.EntryRowsForTesting;
        ComboBox replacement = ((Grid)rows[0].Child!).Children.OfType<ComboBox>().Single();
        replacement.SelectedIndex = 0;
        Click(editor._applyAll);
        Assert.That(sequence.Entries[0].PatternId, Is.EqualTo(live.Id));
        Press(editor, Key.Z);
        Assert.That(sequence.Entries[0], Is.EqualTo(new SequenceEntry(missing.Id, 9)));
        Press(editor, Key.Y);
        Assert.That(sequence.Entries[0].PatternId, Is.EqualTo(live.Id));
        live.Name = "Changed elsewhere";
        work.Document.MarkChanged(false);
        uint revision = work.Document.AudioRevision;
        Press(editor, Key.Z);
        Assert.That(sequence.Entries[0].PatternId, Is.EqualTo(live.Id));
        Assert.That(work.Document.AudioRevision, Is.EqualTo(revision));
        Assert.That(editor._message.Text, Does.Contain("outside"));
    }

    [AvaloniaTest]
    public void MainWindowMenuAndRealKeyboardRouteToActiveSequenceAfterRowRebuild()
    {
        MainWindow window = new();
        DocumentWorkspace work = window._workspace;
        window.Show();
        try
        {
            var pattern = PatternDocumentEditor.CreateDataPattern(work, "A");
            var sequence = SequenceDocumentEditor.CreateDataSequence(work, "Sequence");
            SequenceDocumentEditor.InsertEntry(work, sequence, 0, pattern.Id);
            window.RefreshDocumentView("Created", null);
            window.ShowSequenceEditor(sequence, null);
            window.UpdateLayout();
            var editor = (SequenceEditorControl)window._mainContent.Content!;
            var undo = window.UndoSongMenuItemForTesting!;
            var redo = window.RedoSongMenuItemForTesting!;
            var rows = editor.EntryRowsForTesting;
            TextBox Start(int index) => ((Grid)rows[index].Child!).Children.OfType<TextBox>().Single();
            Button Add() => editor.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, "Add Pattern"));
            Assert.That(undo.IsEnabled, Is.False);
            Assert.That(redo.IsEnabled, Is.False);
            Assert.That(Add().Focus(), Is.True);
            Click(Add());
            window.UpdateLayout();
            Assert.That(sequence.Entries, Has.Count.EqualTo(2));
            Assert.That(undo.IsEnabled, Is.True);
            Assert.That(redo.IsEnabled, Is.False);
            Assert.That(Start(1).IsFocused, Is.True);
            window.KeyPress(Key.Z, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier, PhysicalKey.Z, "z");
            window.KeyRelease(Key.Z, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier, PhysicalKey.Z, "z");
            Assert.That(sequence.Entries, Has.Count.EqualTo(1));
            Assert.That(undo.IsEnabled, Is.False);
            Assert.That(redo.IsEnabled, Is.True);
            redo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.That(sequence.Entries, Has.Count.EqualTo(2));
            Assert.That(undo.IsEnabled, Is.True);
            Assert.That(redo.IsEnabled, Is.False);

            Start(0).Text = "12";
            Assert.That(undo.IsEnabled, Is.False, "protect staged row drafts");
            Click(editor._applyAll);
            Assert.That(sequence.Entries[0].StartRow, Is.EqualTo(12));
            Assert.That(undo.IsEnabled, Is.True);
            Assert.That(Start(0).Focus(), Is.True);
            Start(0).CaretIndex = 0;
            undo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.That(sequence.Entries[0].StartRow, Is.Zero);
            Assert.That(Start(0).IsFocused, Is.True);
            AssertCaretAtEnd(Start(0));
            Assert.That(redo.IsEnabled, Is.True);
            // Even a key routed through the host rather than a row uses
            // the active editor, never the song-level cursor.
            Assert.That(Press(window, Key.Y).Handled, Is.True);
            Assert.That(sequence.Entries[0].StartRow, Is.EqualTo(12));
            AssertCaretAtEnd(Start(0));
            Assert.That(work.Document.Objects[sequence.Id], Is.SameAs(sequence));
            window.RefreshDocumentView("Returned", null);
            Assert.That(undo.IsEnabled, Is.True);
            undo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.That(((DataSequenceDefinition)work.Document.Objects[sequence.Id]).Entries,
                Has.Count.EqualTo(1));
        }
        finally
        {
            work.New();
            window.Close();
        }
    }

    private static void AssertCaretAtEnd(TextBox box)
    {
        int length = box.Text!.Length;
        Assert.That(box.CaretIndex, Is.EqualTo(length));
        Assert.That(box.SelectionStart, Is.EqualTo(length));
        Assert.That(box.SelectionEnd, Is.EqualTo(length));
    }

    private static void Click(Button button)
        => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static KeyEventArgs Press(Control target, Key key,
        KeyModifiers? modifiers = null)
    {
        KeyEventArgs args = new()
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = key,
            KeyModifiers = modifiers ?? ApplicationShortcutKeys.PrimaryModifier,
        };
        target.RaiseEvent(args);
        return args;
    }
}

using System;
using System.Linq;
using System.Reflection;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;

using Heresy.Core.FmSynthesis;
using Heresy.Core.Objects;
using Heresy.UserInterface;
using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class MainWindowSongUndoTests
{
    [AvaloniaTest]
    public void DocumentTreeShortcutsUndoAndRedoImportWithoutStealingEditorsKeys()
    {
        MainWindow window = new();
        DocumentWorkspace workspace = (DocumentWorkspace)typeof(MainWindow)
            .GetField("_workspace", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(window)!;
        window.Show();
        try
        {
            SongDocument song = workspace.Document;
            Import(song);
            Refresh(window, "Imported");
            UpdateMenu(window);
            (MenuItem undo, MenuItem redo) = SongMenu(window);
            Assert.That(undo.IsEnabled, Is.True);
            Assert.That(redo.IsEnabled, Is.False);
            Assert.That(undo.InputGesture, Is.Null,
                "a global key gesture would intercept editor Ctrl+Z");
            Assert.That(redo.InputGesture, Is.Null);

            Control documentView = DocumentView(window);
            KeyEventArgs ctrlZ = Press(documentView, Key.Z, KeyModifiers.Control);
            Assert.That(ctrlZ.Handled, Is.True);
            Assert.That(workspace.Document.Objects, Is.Empty);
            Assert.That(undo.IsEnabled, Is.False);
            Assert.That(redo.IsEnabled, Is.True);

            KeyEventArgs ctrlShiftZ = Press(documentView, Key.Z,
                KeyModifiers.Control | KeyModifiers.Shift);
            Assert.That(ctrlShiftZ.Handled, Is.True);
            Assert.That(workspace.Document.Objects, Has.Count.EqualTo(1));
            Assert.That(undo.IsEnabled, Is.True);
            Assert.That(redo.IsEnabled, Is.False);

            // An editor belongs to a separate control tree. No global
            // Ctrl+Z handler or menu InputGesture may steal its undo.
            ContentControl mainContent = (ContentControl)typeof(MainWindow)
                .GetField("_mainContent",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(window)!;
            TextBox editor = new() { Text = "editable" };
            mainContent.Content = editor;
            UpdateMenu(window);
            Assert.That(undo.IsEnabled, Is.False);
            Assert.That(redo.IsEnabled, Is.False);
            KeyEventArgs editorKey = Press(editor, Key.Z, KeyModifiers.Control);
            // TextBox may handle Ctrl+Z itself; only the song state matters.
            Assert.That(workspace.Document.Objects, Has.Count.EqualTo(1));

            // A stale routed event on an inactive document tree is also inert.
            KeyEventArgs orphan = Press(documentView, Key.Z, KeyModifiers.Control);
            Assert.That(orphan.Handled, Is.False);
            Assert.That(workspace.Document.Objects, Has.Count.EqualTo(1));
        }
        finally
        {
            workspace.New(); // no unsaved-document close prompt
            window.Close();
        }
    }

    [AvaloniaTest]
    public void UncheckpointedAuthoredChangeIsRecordedBeforeUndoRatherThanLost()
    {
        MainWindow window = new();
        DocumentWorkspace workspace = (DocumentWorkspace)typeof(MainWindow)
            .GetField("_workspace", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(window)!;
        window.Show();
        try
        {
            SongDocument song = workspace.Document;
            SongImportBatchEdit receipt = Import(song);
            Refresh(window, "Imported");
            FmSynthDefinition copied = (FmSynthDefinition)song.Objects[
                receipt.ImportedObjectIds.Single()];
            copied.Name = "Later editor change without document MarkChanged";
            KeyEventArgs undo = Press(DocumentView(window),
                Key.Z, KeyModifiers.Control);
            Assert.That(undo.Handled, Is.True);
            Assert.That(workspace.Document.Objects, Has.Count.EqualTo(1));
            Assert.That(workspace.Document.Objects[copied.Id].Name, Is.EqualTo("Imported"));
            Assert.That(workspace.CanUndoSong, Is.True);
            Assert.That(workspace.CanRedoSong, Is.True);
            Press(DocumentView(window), Key.Y, KeyModifiers.Control);
            Assert.That(workspace.Document.Objects[copied.Id].Name,
                Is.EqualTo("Later editor change without document MarkChanged"));
        }
        finally
        {
            workspace.New();
            window.Close();
        }
    }

    [AvaloniaTest]
    public void DirectEditorTransitionCoalescesSessionAndSelectionRebindsToExactOccurrence()
    {
        MainWindow window = new();
        DocumentWorkspace workspace = (DocumentWorkspace)typeof(MainWindow)
            .GetField("_workspace", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(window)!;
        window.Show();
        try
        {
            SongDocument song = workspace.Document;
            ObjectId id = song.AllocateObjectId();
            var pattern = new Heresy.Core.Patterns.DataPatternDefinition(id, "Pattern");
            song.Add(pattern);
            SongTreeFolder section = song.GetSectionRoot(SongTreeSection.Patterns);
            SongTreeFolder folder = new("Second");
            section.Children.Add(folder);
            SongTreeObject occurrence = new("Pattern", id);
            folder.Children.Add(occurrence);
            song.MarkChanged(false);
            Refresh(window, "Created", occurrence);
            Control documentView = DocumentView(window);
            SetEditor(window, new TextBox());
            pattern.RowCount = 16;
            song.MarkChanged(true);
            pattern.RowCount = 32;
            song.MarkChanged(true);
            SetEditor(window, new TextBox());
            pattern.Name = "Renamed";
            song.MarkChanged(false);
            Refresh(window, "Returned", occurrence);
            Assert.That(Press(documentView, Key.Z, KeyModifiers.Control).Handled, Is.True);
            Assert.That(workspace.Document.Objects[id].Name, Is.EqualTo("Pattern"));
            Assert.That(((Heresy.Core.Patterns.DataPatternDefinition)workspace.Document.Objects[id]).RowCount,
                Is.EqualTo(32));
            SongTreeNode? selected = workspace.ResolveSongCheckpointSelection();
            Assert.That(selected, Is.SameAs(workspace.Document.GetSectionRoot(SongTreeSection.Patterns)
                .Children.OfType<SongTreeFolder>().Single().Children.Single()));
            Press(documentView, Key.Z, KeyModifiers.Control);
            Assert.That(((Heresy.Core.Patterns.DataPatternDefinition)workspace.Document.Objects[id]).RowCount,
                Is.Not.EqualTo(32));
            Press(documentView, Key.Z, KeyModifiers.Control);
            Assert.That(workspace.Document.Objects, Is.Empty);
        }
        finally
        {
            workspace.New();
            window.Close();
        }
    }

    private static void Refresh(MainWindow window, string status, SongTreeNode? selection = null)
        => typeof(MainWindow).GetMethod("RefreshDocumentView",
            BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [status, selection]);

    private static void SetEditor(MainWindow window, Control editor)
        => Assert.That(typeof(MainWindow).GetMethod("TrySetEditorContent",
            BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [editor, null]), Is.True);

    private static SongImportBatchEdit Import(SongDocument song)
    {
        ObjectId next = song.NextUnallocatedObjectId;
        FmSynthDefinition candidate = new(next, "Imported",
            new FmSynthGraph([new FmConstantNode(0, 1)], 0));
        return song.CommitImportedObjects([candidate], next, _ => true);
    }

    private static (MenuItem Undo, MenuItem Redo) SongMenu(MainWindow window)
    {
        DockPanel shell = (DockPanel)window.Content!;
        Menu menu = shell.Children.OfType<Menu>().Single();
        MenuItem edit = menu.ItemsSource!.Cast<MenuItem>()
            .Single(item => Equals(item.Header, "_Edit"));
        MenuItem[] actions = edit.ItemsSource!.Cast<MenuItem>().ToArray();
        return (actions[0], actions[1]);
    }

    private static void UpdateMenu(MainWindow window) =>
        typeof(MainWindow).GetMethod("UpdateSongUndoActions",
            BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, []);

    private static Control DocumentView(MainWindow window) =>
        (Control)typeof(MainWindow).GetField("_documentView",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;

    private static KeyEventArgs Press(Control target, Key key, KeyModifiers modifiers)
    {
        KeyEventArgs args = new()
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = key,
            KeyModifiers = modifiers,
        };
        target.RaiseEvent(args);
        return args;
    }
}

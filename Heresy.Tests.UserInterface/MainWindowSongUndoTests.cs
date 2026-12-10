using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;

using Heresy.Core.Envelopes;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Objects;
using Heresy.Playback;
using Heresy.Render.Realtime;
using Heresy.UserInterface;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;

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

    [AvaloniaTest]
    public async Task RealEditorSessionsSaveAndReplayAcrossTiersWithoutChangingFrozenDocument()
    {
        using TempDir temp = new();
        MainWindow window = new();
        var work = Field<DocumentWorkspace>(window, "_workspace");
        var first = EnvelopeDocumentEditor.CreateScriptEnvelope(work, "First", "1.0");
        var second = EnvelopeDocumentEditor.CreateScriptEnvelope(work, "Second", "1.0");
        ObjectId a = first.Id, b = second.Id;
        string path = Path.Combine(temp.Path, "song.hm.json");
        window.Show();
        try
        {
            Refresh(window, "Created");
            work.SaveAs(path);
            Refresh(window, "Saved");
            var (undo, redo) = SongMenu(window);
            var original = work.Document;
            async Task<ScriptEnvelopeEditorControl> Open(ScriptEnvelopeDefinition envelope)
            {
                typeof(MainWindow).GetMethod("ShowEnvelopeEditor",
                    BindingFlags.Instance | BindingFlags.NonPublic, null,
                    [typeof(ScriptEnvelopeDefinition), typeof(SongTreeNode)], null)!
                    .Invoke(window, [envelope, null]);
                window.UpdateLayout();
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var editor = (ScriptEnvelopeEditorControl)Field<ContentControl>(window, "_mainContent").Content!;
                Assert.That(Field<TextBox>(editor, "_source").Focus(), Is.True);
                return editor;
            }
            void KeyChord(bool forward)
            {
                Key key = forward ? Key.Y : Key.Z;
                PhysicalKey physical = forward ? PhysicalKey.Y : PhysicalKey.Z;
                window.KeyPress(key, RawInputModifiers.Control, physical, forward ? "y" : "z");
                window.KeyRelease(key, RawInputModifiers.Control, physical, forward ? "y" : "z");
            }
            async Task Save()
            {
                var task = (Task<bool>)typeof(MainWindow).GetMethod("SaveDocumentAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null)!;
                Assert.That(await task, Is.True);
                Assert.That(work.IsModified, Is.False);
                Assert.That(window.Title, Does.Not.Contain(" *"));
            }

            var editorA = await Open(first);
            var source = Field<TextBox>(editorA, "_source");
            Assert.That(work.CanUndoSong, Is.True);
            Assert.That(undo.IsEnabled, Is.False);
            KeyChord(false); // exhausted local cursor, no song replay
            Assert.That(work.Document, Is.SameAs(original));
            source.Text = "0.5";
            Assert.That(editorA.TrySaveScriptSource(), Is.True);
            source.Text = "0.25";
            Assert.That(editorA.TrySaveScriptSource(), Is.True);
            KeyChord(false);
            Assert.That(first.Source, Is.EqualTo("0.5"));
            Assert.That(source.Text, Is.EqualTo("0.25"));
            Assert.That(editorA.HasUnsavedScriptSource, Is.True);
            KeyChord(false);
            Assert.That(source.Text, Is.EqualTo("0.5"));
            await Save(); // persist at a local undone position
            Assert.That(editorA.CanRedo, Is.True);
            Assert.That(redo.IsEnabled, Is.True);
            KeyChord(true);
            Assert.That(work.IsModified, Is.False, "Draft-only Redo");
            KeyChord(true);
            Assert.That(first.Source, Is.EqualTo("0.25"));
            Assert.That(work.IsModified, Is.True);
            Assert.That(window.Title, Does.Contain(" *"));
            await Save();
            Assert.That(editorA.CanUndo, Is.True);

            // A real editor-to-editor transition, not a synthetic content
            // placeholder. The entire first editing session is one step.
            var editorB = await Open(second);
            Assert.That(editorA.CanUndo, Is.False);
            Assert.That(undo.IsEnabled, Is.False);
            KeyChord(false);
            Assert.That(work.Document, Is.SameAs(original));
            Field<TextBox>(editorB, "_source").Text = "0.75";
            Assert.That(editorB.TrySaveScriptSource(), Is.True);
            Refresh(window, "Returned");
            Assert.That(editorB.CanUndo, Is.False);
            Assert.That(undo.IsEnabled, Is.True);

            // Whole-song replay leaves an existing frozen playback
            // document alone. The indicator must distinguish it from the
            // newly restored authoring document.
            typeof(MainWindow).GetField("_playbackSnapshot",
                BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(window, new PlaybackSnapshotInfo(1, original, original.AudioRevision));
            // Root/menu focus is not in the six tree controls; the active
            // song view nevertheless owns the keyboard shortcut.
            Assert.That(Press(window, Key.Z, KeyModifiers.Control).Handled, Is.True);
            Assert.That(work.Document, Is.Not.SameAs(original));
            Assert.That(((ScriptEnvelopeDefinition)work.Document.Objects[a]).Source, Is.EqualTo("0.25"));
            Assert.That(((ScriptEnvelopeDefinition)work.Document.Objects[b]).Source, Is.EqualTo("1.0"));
            Assert.That(second.Source, Is.EqualTo("0.75"));
            Assert.That(work.IsModified, Is.False);
            Assert.That(Field<TextBlock>(window, "_playbackSnapshotIndicator").Text,
                Is.EqualTo("Playback uses another song"));
            Assert.That(redo.IsEnabled, Is.True);

            // A draft-only local edit, undone before departure, cannot
            // truncate an existing song-level Redo branch.
            var reopened = await Open((ScriptEnvelopeDefinition)work.Document.Objects[b]);
            Assert.That(reopened.CanUndo, Is.False);
            Field<TextBox>(reopened, "_source").Text = "0.125";
            KeyChord(false);
            Assert.That(reopened.HasUnsavedScriptSource, Is.False);
            Assert.That(reopened.CanUndo, Is.False);
            Refresh(window, "No authored edit");
            Assert.That(redo.IsEnabled, Is.True);
            await Save(); // also preserves a song-level Redo branch
            Assert.That(redo.IsEnabled, Is.True);
            Assert.That(Press(DocumentView(window), Key.Z,
                KeyModifiers.Control | KeyModifiers.Shift).Handled, Is.True);
            Assert.That(((ScriptEnvelopeDefinition)work.Document.Objects[b]).Source, Is.EqualTo("0.75"));
            Assert.That(work.IsModified, Is.True);
            Press(DocumentView(window), Key.Z, KeyModifiers.Control);
            Assert.That(work.IsModified, Is.False);
            Press(DocumentView(window), Key.Z, KeyModifiers.Control);
            Assert.That(((ScriptEnvelopeDefinition)work.Document.Objects[a]).Source, Is.EqualTo("1.0"));
            Assert.That(work.IsModified, Is.True);
            Assert.That(work.FilePath, Is.EqualTo(path));
        }
        finally { work.New(); window.Close(); }
    }

    [AvaloniaTest]
    public async Task FailedOpenRetainsRealLocalCursorAndSuccessfulOpenEndsIt()
    {
        using TempDir temp = new();
        MainWindow window = new();
        var work = Field<DocumentWorkspace>(window, "_workspace");
        var envelope = EnvelopeDocumentEditor.CreateScriptEnvelope(work, "Script", "1.0");
        string path = Path.Combine(temp.Path, "song.hm.json");
        window.Show();
        try
        {
            Refresh(window, "Created");
            work.SaveAs(path);
            Refresh(window, "Saved");
            var editor = new ScriptEnvelopeEditorControl(work, envelope, () => { }, _ => { });
            SetEditor(window, editor);
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var source = Field<TextBox>(editor, "_source");
            source.Text = "0.5";
            Assert.That(editor.TrySaveScriptSource(), Is.True);
            editor.ReplayHistory(false);
            editor.ReplayHistory(false);
            Assert.That(work.IsModified, Is.False);
            Assert.That(editor.HasUnsavedScriptSource, Is.False);
            Assert.That(editor.CanRedo, Is.True);

            var preflight = (Task<bool>)typeof(MainWindow).GetMethod("ConfirmCanReplaceDocumentAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null)!;
            Assert.That(await preflight, Is.True);
            var before = work.Document;
            Assert.That(() => work.Open(Path.Combine(temp.Path, "missing.hm.json")),
                Throws.InstanceOf<IOException>());
            Assert.That(work.Document, Is.SameAs(before));
            Assert.That(Field<ContentControl>(window, "_mainContent").Content, Is.SameAs(editor));
            Assert.That(editor.CanRedo, Is.True);
            Assert.That(SongMenu(window).Redo.IsEnabled, Is.True);

            // Successful replacement has already passed the old-document
            // preflight. Refresh must end the old cursor rather than run
            // old controls against the new SongDocument.
            work.Open(path);
            Refresh(window, "Opened");
            Assert.That(work.Document, Is.Not.SameAs(before));
            Assert.That(Field<ContentControl>(window, "_mainContent").Content, Is.SameAs(DocumentView(window)));
            Assert.That(editor.CanUndo || editor.CanRedo, Is.False);
            Assert.That(work.CanUndoSong || work.CanRedoSong, Is.False);
            Assert.That(SongMenu(window).Undo.IsEnabled || SongMenu(window).Redo.IsEnabled, Is.False);
            Assert.That(work.IsModified, Is.False);
            editor.ReplayHistory(true);
            Assert.That(((ScriptEnvelopeDefinition)work.Document.Objects[envelope.Id]).Source, Is.EqualTo("1.0"));

            await (Task)typeof(MainWindow).GetMethod("NewDocumentAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null)!;
            Assert.That(work.Document.Objects, Is.Empty);
            Assert.That(work.FilePath, Is.Null);
            Assert.That(work.CanUndoSong || work.CanRedoSong, Is.False);
            Assert.That(work.IsModified, Is.False);
        }
        finally { work.New(); window.Close(); }
    }

    [AvaloniaTest]
    public async Task RapidSaveAndExitFromPatternCellClosesWithoutStaleEdit()
    {
        using TempDir temp = new();
        MainWindow window = new();
        var work = Field<DocumentWorkspace>(window, "_workspace");
        var pattern = PatternDocumentEditor.CreateDataPattern(work, "Pattern", 8, 1);
        string path = Path.Combine(temp.Path, "song.hm.json");
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        window.Show();
        try
        {
            Refresh(window, "Created");
            work.SaveAs(path);
            var editor = new PatternEditorControl(window, work, pattern, () => { }, _ => { });
            SetEditor(window, editor);
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var cells = Field<System.Collections.Generic.Dictionary<(int,int), Border>>(editor, "_cellBorders");
            Assert.That(cells[(0,0)].Focus(), Is.True);
            window.KeyPress(Key.Z, RawInputModifiers.None, PhysicalKey.Z, "z");
            window.KeyRelease(Key.Z, RawInputModifiers.None, PhysicalKey.Z, "z");
            Assert.That(work.IsModified, Is.True);
            window.KeyPress(Key.S, RawInputModifiers.Control, PhysicalKey.S, "s");
            window.KeyRelease(Key.S, RawInputModifiers.Control, PhysicalKey.S, "s");
            Assert.That(work.IsModified, Is.False);
            window.KeyPress(Key.Q, RawInputModifiers.Control, PhysicalKey.Q, "q");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(closed, Is.True);
            // A late physical event targeting the old cell is harmless.
            var late = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Q,
                PhysicalKey = PhysicalKey.Q,
                KeySymbol = "q",
            };
            await (Task)typeof(PatternEditorControl).GetMethod("OnCellKeyDownAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, [1, 0, late])!;
            Assert.That(late.Handled, Is.True);
            Assert.That(pattern.Grid[1,0], Is.Null);
            Assert.That(work.IsModified, Is.False);
            var reopened = new DocumentWorkspace();
            reopened.Open(path);
            var restored = (Heresy.Core.Patterns.DataPatternDefinition)reopened.Document.Objects[pattern.Id];
            Assert.That(restored.Grid[0,0]!.Note, Is.TypeOf<Heresy.Core.Patterns.StartPatternNote>());
            Assert.That(restored.Grid[1,0], Is.Null);
        }
        finally { if (!closed) { work.New(); window.Close(); } }
    }

    private static T Field<T>(object target, string name)
        => (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "heresy-cross-tier-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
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

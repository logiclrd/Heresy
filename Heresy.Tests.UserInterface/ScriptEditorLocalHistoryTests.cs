using System;
using System.Reflection;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using AvaloniaEdit;

using Heresy.UserInterface;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class ScriptEditorLocalHistoryTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object target, string name)
        => (T)target.GetType().GetField(name, Flags)!.GetValue(target)!;

    private static void Press(Window window, Key key, PhysicalKey physical, string text,
        RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, physical, text);
        window.KeyRelease(key, modifiers, physical, text);
        window.UpdateLayout();
    }

    [AvaloniaTest]
    public async Task NativeGroupedEditsAndSaveReplayThroughWindowKeyboard()
    {
        MainWindow window = new();
        var workspace = Field<DocumentWorkspace>(window, "_workspace");
        var pattern = ScriptDocumentEditor.CreateScriptPattern(workspace, "Script");
        string initial = pattern.Source;
        var editor = new ScriptEditorControl(workspace, pattern, () => { }, _ => { });
        window.Show();
        try
        {
            // Use the real active-editor subscription and routing path.
            var switchEditor = typeof(MainWindow).GetMethod("TrySetEditorContent", Flags)!;
            Assert.That(switchEditor.Invoke(window, new object?[] { editor, null }), Is.EqualTo(true));
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var source = Field<TextEditor>(editor, "_source");
            var undo = Field<MenuItem>(window, "_undoSongMenuItem");
            var redo = Field<MenuItem>(window, "_redoSongMenuItem");
            Assert.That(source.TextArea.Focus(), Is.True);
            source.Select(0, 2);
            uint revision = workspace.Document.AudioRevision;
            // Direct native grouped mutation represents paste/replacement
            // paths as well as the canonical object-reference operations.
            source.Document.BeginUpdate();
            try
            {
                source.Document.Replace(0, 2, "//");
                source.Document.Insert(source.Document.TextLength, "\n// draft");
            }
            finally { source.Document.EndUpdate(); }
            string draft = source.Text;
            source.Select(draft.Length - 5, 5);
            Assert.That(editor.CanUndo, Is.True);
            Assert.That(undo.IsEnabled, Is.True);
            Assert.That(pattern.Source, Is.EqualTo(initial));
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
            Press(window, Key.Z, PhysicalKey.Z, "z", RawInputModifiers.Control);
            Assert.That(source.Text, Is.EqualTo(initial));
            Assert.That(source.SelectionStart, Is.Zero);
            Assert.That(source.SelectionLength, Is.EqualTo(2));
            Assert.That(source.CaretOffset, Is.EqualTo(2));
            Assert.That(undo.IsEnabled, Is.False);
            Assert.That(redo.IsEnabled, Is.True);
            Press(window, Key.Z, PhysicalKey.Z, "z", RawInputModifiers.Control | RawInputModifiers.Shift);
            Assert.That(source.Text, Is.EqualTo(draft));
            Assert.That(source.SelectionLength, Is.EqualTo(5));
            Assert.That(source.CaretOffset, Is.EqualTo(draft.Length));
            Assert.That(editor.TrySaveScriptSource(), Is.True);
            Assert.That(pattern.Source, Is.EqualTo(draft));
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 1));
            Press(window, Key.Z, PhysicalKey.Z, "z", RawInputModifiers.Control);
            Assert.That(pattern.Source, Is.EqualTo(initial));
            Assert.That(source.Text, Is.EqualTo(draft));
            Assert.That(editor.HasUnsavedScriptSource, Is.True);
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 2));
            Press(window, Key.Y, PhysicalKey.Y, "y", RawInputModifiers.Control);
            Assert.That(pattern.Source, Is.EqualTo(draft));
            Assert.That(editor.HasUnsavedScriptSource, Is.False);
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 3));
            Assert.That(source.Document.UndoStack.CanUndo, Is.False);
        }
        finally { workspace.New(); window.Close(); }
    }

    [AvaloniaTest]
    public async Task FocusBoundaryLayoutDraftAndRootAreLocalHistory()
    {
        var workspace = new DocumentWorkspace();
        var pattern = ScriptDocumentEditor.CreateScriptPattern(workspace, "Script");
        var editor = new ScriptEditorControl(workspace, pattern, () => { }, _ => { });
        Window window = new() { Width = 1200, Height = 900, Content = editor };
        window.Show();
        try
        {
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var source = Field<TextEditor>(editor, "_source");
            var rows = Field<TextBox>(editor, "_rowCount");
            string initial = source.Text;
            Assert.That(source.TextArea.Focus(), Is.True);
            source.Document.Insert(source.Document.TextLength, "\n// first");
            string first = source.Text;
            Assert.That(rows.Focus(), Is.True);
            Assert.That(source.TextArea.Focus(), Is.True);
            source.Document.Insert(source.Document.TextLength, "\n// second");
            string second = source.Text;
            editor.ReplayHistory(false);
            Assert.That(source.Text, Is.EqualTo(first));
            editor.ReplayHistory(false);
            Assert.That(source.Text, Is.EqualTo(initial));
            editor.ReplayHistory(true);
            editor.ReplayHistory(true);
            Assert.That(source.Text, Is.EqualTo(second));
            Assert.That(rows.Focus(), Is.True);
            rows.Text = "96";
            Press(window, Key.Z, PhysicalKey.Z, "z", RawInputModifiers.Control);
            Assert.That(rows.Text, Is.EqualTo(pattern.RowCount.ToString()));
            Assert.That(rows.CaretIndex, Is.EqualTo(rows.Text!.Length));
            Assert.That(source.Text, Is.EqualTo(second));
            rows.Text = "96";
            typeof(ScriptEditorControl).GetMethod("ApplyPatternLayout", Flags)!.Invoke(editor, null);
            Assert.That(pattern.RowCount, Is.EqualTo(96));
            editor.ReplayHistory(false);
            Assert.That(pattern.RowCount, Is.EqualTo(64));
            Assert.That(source.Text, Is.EqualTo(second));
            Assert.That(pattern.Source, Is.EqualTo(initial));
            Assert.That(rows.IsFocused, Is.True);
            editor.ReplayHistory(true);
            Assert.That(pattern.RowCount, Is.EqualTo(96));
        }
        finally { window.Close(); }

        var sequence = ScriptDocumentEditor.CreateScriptSequence(workspace, "Sequence");
        var rootBefore = workspace.Document.RootSequenceId;
        var sequenceEditor = new ScriptEditorControl(workspace, sequence, () => { }, _ => { });
        Window sequenceWindow = new() { Width = 1200, Height = 900, Content = sequenceEditor };
        sequenceWindow.Show();
        try
        {
            sequenceWindow.UpdateLayout();
            var root = Field<Button>(sequenceEditor, "_historyRootButton");
            var status = Field<TextBlock>(sequenceEditor, "_rootStatus");
            Assert.That(root.Content, Is.EqualTo("Set as Song Root"));
            Assert.That(root.IsEnabled, Is.True);
            Assert.That(status.Text, Is.EqualTo("○ Not song root"));
            root.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.That(workspace.Document.RootSequenceId, Is.EqualTo(sequence.Id));
            Assert.That(status.Text, Is.EqualTo("● Song root"));
            Assert.That(root.IsEnabled, Is.False);
            sequenceEditor.ReplayHistory(false);
            Assert.That(workspace.Document.RootSequenceId, Is.EqualTo(rootBefore));
            Assert.That(status.Text, Is.EqualTo("○ Not song root"));
            Assert.That(root.IsEnabled, Is.True);
            sequenceEditor.ReplayHistory(true);
            Assert.That(workspace.Document.RootSequenceId, Is.EqualTo(sequence.Id));
            Assert.That(status.Text, Is.EqualTo("● Song root"));
            Assert.That(root.IsEnabled, Is.False);
        }
        finally { sequenceWindow.Close(); }
    }

    [AvaloniaTest]
    public async Task ClipboardCommandsAreDiscreteBetweenTypingBatches()
    {
        DocumentWorkspace workspace = new();
        var pattern = ScriptDocumentEditor.CreateScriptPattern(workspace, "Clipboard");
        pattern.Source = "// A";
        var editor = new ScriptEditorControl(workspace, pattern, () => { }, _ => { });
        Window window = new() { Content = editor, Width = 1200, Height = 900 };
        window.Show();
        try
        {
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var source = Field<TextEditor>(editor, "_source");
            Assert.That(source.TextArea.Focus(), Is.True);
            uint revision = workspace.Document.AudioRevision;

            // All edits occur without waiting for the inactivity timer.
            source.Document.Insert(source.Document.TextLength, "BC");
            source.Select(4, 2);
            source.Cut(); // native routed command, not just a shortcut
            Assert.That(source.Text, Is.EqualTo("// A"));
            source.Document.Insert(source.Document.TextLength, "D");
            editor.ReplayHistory(false);
            Assert.That(source.Text, Is.EqualTo("// A"));
            editor.ReplayHistory(false);
            Assert.That(source.Text, Is.EqualTo("// ABC"));
            Assert.That(source.SelectionStart, Is.EqualTo(4));
            Assert.That(source.SelectionLength, Is.EqualTo(2));
            editor.ReplayHistory(false);
            Assert.That(source.Text, Is.EqualTo("// A"));
            Assert.That(editor.CanUndo, Is.False);
            editor.ReplayHistory(true);
            editor.ReplayHistory(true);
            editor.ReplayHistory(true);
            Assert.That(source.Text, Is.EqualTo("// AD"));

            source.Document.Insert(source.Document.TextLength, "E");
            source.Select(source.Text.Length, 0);
            // Keep the transfer alive across the native asynchronous read.
            using DataTransfer data = new();
            DataTransferItem item = new();
            item.Set(DataFormat.Text, "FG");
            data.Add(item);
            await window.Clipboard!.SetDataAsync(data);
            source.Paste();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(source.Text, Is.EqualTo("// ADEFG"));
            source.Document.Insert(source.Document.TextLength, "H");
            editor.ReplayHistory(false);
            Assert.That(source.Text, Is.EqualTo("// ADEFG"));
            editor.ReplayHistory(false);
            Assert.That(source.Text, Is.EqualTo("// ADE"));
            editor.ReplayHistory(false);
            Assert.That(source.Text, Is.EqualTo("// AD"));
            editor.ReplayHistory(true);
            editor.ReplayHistory(true);
            editor.ReplayHistory(true);
            Assert.That(source.Text, Is.EqualTo("// ADEFGH"));
            editor.ReplayHistory(false);
            source.Select(3, 1);
            source.Copy();
            Assert.That(editor.CanRedo, Is.True);
            Assert.That(pattern.Source, Is.EqualTo("// A"));
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
        }
        finally { window.Close(); }
    }
}

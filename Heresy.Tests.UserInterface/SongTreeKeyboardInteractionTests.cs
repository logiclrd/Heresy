using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Heresy.Core.Objects;
using Heresy.UserInterface;
using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.ViewModels;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class SongTreeKeyboardInteractionTests
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Instance;

    private static T Field<T>(object owner, string name)
        => (T)owner.GetType().GetField(name, Flags)!.GetValue(owner)!;

    private static void Refresh(MainWindow window, SongTreeNode? node)
        => typeof(MainWindow).GetMethod("RefreshDocumentView", Flags)!
            .Invoke(window, new object?[] { "Ready", node });

    private static TreeView Tree(MainWindow window, SongTreeSection section)
        => Field<Dictionary<SongTreeSection, TreeView>>(window, "_trees")[section];

    private static TreeViewItem Row(ItemsControl tree)
        => tree.ItemsSource!.Cast<TreeViewItem>().Single();

    private static KeyEventArgs Press(Control origin, Key key,
        KeyModifiers modifiers = KeyModifiers.None, bool handled = false)
    {
        KeyEventArgs args = new()
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = key,
            KeyModifiers = modifiers,
            Handled = handled,
        };
        origin.RaiseEvent(args);
        return args;
    }

    [AvaloniaTest]
    public async Task PatternRenameReselectsAndFocusesRebuiltNestedOccurrence()
    {
        MainWindow window = new() { Width = 1200, Height = 900 };
        var workspace = Field<DocumentWorkspace>(window, "_workspace");
        var folder = SongTreeEditor.CreateFolder(workspace.Document,
            workspace.Document.GetSectionRoot(SongTreeSection.Patterns), "Folder");
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Original",
            rowCount: 4, channelCount: 1, destinationFolder: folder);
        var node = folder.Children.Single();
        Refresh(window, node);
        window.Show();
        try
        {
            window.UpdateLayout();
            var tree = Tree(window, SongTreeSection.Patterns);
            var original = Row(Row(tree));
            Assert.That(tree.SelectedItem, Is.SameAs(original));
            Assert.That(original.Focus(), Is.True);
            uint audio = workspace.Document.AudioRevision;
            Assert.That(Press(original, Key.F2).Handled, Is.True);
            var prompt = Field<TextPromptDialog>(window, "_activeRenamePrompt");
            Assert.That(prompt, Is.Not.Null);
            prompt.Close("Renamed");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var selected = (TreeViewItem)tree.SelectedItem!;
            Assert.That(selected, Is.Not.SameAs(original));
            Assert.That(((SongTreeItemViewModel)selected.Tag!).Node, Is.SameAs(node));
            Assert.That(pattern.Name, Is.EqualTo("Renamed"));
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audio));
            Assert.That(tree.IsKeyboardFocusWithin, Is.True);
            Assert.That(selected.IsKeyboardFocusWithin, Is.True);

            // The restored focus can immediately invoke the selected editor.
            Assert.That(Press(selected, Key.Enter).Handled, Is.True);
            Assert.That(Field<ContentControl>(window, "_mainContent").Content,
                Is.InstanceOf<PatternEditorControl>());
        }
        finally { workspace.New(); window.Close(); }
    }

    [AvaloniaTest]
    public async Task ContextRenameAndCancelRestoreTheOriginatingFolderPane()
    {
        MainWindow window = new() { Width = 1200, Height = 900 };
        var workspace = Field<DocumentWorkspace>(window, "_workspace");
        var folder = SongTreeEditor.CreateFolder(workspace.Document,
            workspace.Document.GetSectionRoot(SongTreeSection.Filters), "Folder");
        Refresh(window, folder);
        window.Show();
        try
        {
            window.UpdateLayout();
            var tree = Tree(window, SongTreeSection.Filters);
            var row = Row(tree);
            var rename = row.ContextMenu!.Items.OfType<MenuItem>()
                .Single(item => Equals(item.Header, "Rename..."));
            rename.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var prompt = Field<TextPromptDialog>(window, "_activeRenamePrompt");
            Assert.That(prompt, Is.Not.Null);
            prompt.Close("Renamed folder");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var selected = (TreeViewItem)tree.SelectedItem!;
            Assert.That(((SongTreeItemViewModel)selected.Tag!).Node, Is.SameAs(folder));
            Assert.That(folder.Name, Is.EqualTo("Renamed folder"));
            Assert.That(tree.IsKeyboardFocusWithin, Is.True);

            uint revision = workspace.Document.DocumentRevision;
            Assert.That(Press(selected, Key.F2).Handled, Is.True);
            Field<TextPromptDialog>(window, "_activeRenamePrompt").Close((string?)null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(tree.SelectedItem, Is.SameAs(selected));
            Assert.That(tree.IsKeyboardFocusWithin, Is.True);
            Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(revision));
        }
        finally { workspace.New(); window.Close(); }
    }

    [AvaloniaTest]
    public async Task DeleteObjectUsesExistingConfirmation()
    {
        MainWindow window = new() { Width = 1200, Height = 900 };
        var workspace = Field<DocumentWorkspace>(window, "_workspace");
        var folder = SongTreeEditor.CreateFolder(workspace.Document,
            workspace.Document.GetSectionRoot(SongTreeSection.Patterns), "Folder");
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Disposable",
            rowCount: 4, channelCount: 1, destinationFolder: folder);
        var node = folder.Children.Single();
        Refresh(window, folder);
        window.Show();
        try
        {
            window.UpdateLayout();
            var tree = Tree(window, SongTreeSection.Patterns);
            Refresh(window, node);
            window.UpdateLayout();
            var row = (TreeViewItem)tree.SelectedItem!;
            Assert.That(row.Focus(), Is.True);
            Assert.That(Press(row, Key.Delete, KeyModifiers.Control).Handled, Is.False);
            Assert.That(Press(row, Key.Delete).Handled, Is.True);
            var prompt = window.OwnedWindows.OfType<ConfirmDialog>().Single();
            Assert.That(prompt.Title, Is.EqualTo("Delete object"));
            prompt.Close(false);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(workspace.Document.TryGet(pattern.Id, out _), Is.True);
            Assert.That(Press(row, Key.Delete).Handled, Is.True);
            window.OwnedWindows.OfType<ConfirmDialog>().Single().Close(true);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(workspace.Document.TryGet(pattern.Id, out _), Is.False);
            Assert.That(workspace.CanUndoSong, Is.True);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.OfType<ConfirmDialog>().ToArray()) dialog.Close(false);
            workspace.New();
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task FolderDeleteConfirmsLiveObjectsAndUndoesSubtreeInOneStep()
    {
        MainWindow window = new() { Width = 1200, Height = 900 };
        var workspace = Field<DocumentWorkspace>(window, "_workspace");
        var root = workspace.Document.GetSectionRoot(SongTreeSection.Patterns);
        var folder = SongTreeEditor.CreateFolder(workspace.Document, root, "Folder");
        var nested = SongTreeEditor.CreateFolder(workspace.Document, folder, "Nested");
        var first = PatternDocumentEditor.CreateDataPattern(workspace, "First",
            rowCount: 4, channelCount: 1, destinationFolder: folder);
        var second = PatternDocumentEditor.CreateDataPattern(workspace, "Second",
            rowCount: 4, channelCount: 1, destinationFolder: nested);
        var empty = SongTreeEditor.CreateFolder(workspace.Document, root, "Empty");
        SongTreeEditor.CreateFolder(workspace.Document, empty, "Empty child");
        Refresh(window, empty);
        window.Show();
        try
        {
            window.UpdateLayout();
            var tree = Tree(window, SongTreeSection.Patterns);
            uint audio = workspace.Document.AudioRevision;
            Assert.That(Press((TreeViewItem)tree.SelectedItem!, Key.Delete).Handled, Is.True);
            Assert.That(window.OwnedWindows.OfType<ConfirmDialog>(), Is.Empty);
            Assert.That(root.Children, Does.Not.Contain(empty));
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audio));
            Refresh(window, folder);
            window.UpdateLayout();
            var row = (TreeViewItem)tree.SelectedItem!;
            Assert.That(Press(row, Key.Delete).Handled, Is.True);
            var prompt = window.OwnedWindows.OfType<ConfirmDialog>().Single();
            Assert.That(prompt.Title, Is.EqualTo("Delete folder"));
            prompt.Close(false);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(root.Children, Does.Contain(folder));
            Assert.That(workspace.Document.TryGet(first.Id, out _), Is.True);
            Assert.That(workspace.Document.TryGet(second.Id, out _), Is.True);
            row.ContextMenu!.Items.OfType<MenuItem>()
                .Single(item => Equals(item.Header, "Delete Folder..."))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            window.OwnedWindows.OfType<ConfirmDialog>().Single().Close(true);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(root.Children, Does.Not.Contain(folder));
            Assert.That(workspace.Document.TryGet(first.Id, out _), Is.False);
            Assert.That(workspace.Document.TryGet(second.Id, out _), Is.False);
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audio + 1));
            Assert.That(workspace.TryUndoSong(), Is.True);
            Assert.That(workspace.Document.TryGet(first.Id, out _), Is.True);
            Assert.That(workspace.Document.TryGet(second.Id, out _), Is.True);
            var restored = workspace.Document.GetSectionRoot(SongTreeSection.Patterns);
            Assert.That(restored.Children.OfType<SongTreeFolder>().Single().Name, Is.EqualTo("Folder"));
            Assert.That(workspace.TryRedoSong(), Is.True);
            Assert.That(workspace.Document.TryGet(first.Id, out _), Is.False);
            Assert.That(workspace.Document.TryGet(second.Id, out _), Is.False);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.OfType<ConfirmDialog>().ToArray()) dialog.Close(false);
            workspace.New();
            window.Close();
        }
    }

    [AvaloniaTest]
    public void EnterOnlyActivatesASelectedEditableObjectInTheTree()
    {
        MainWindow window = new() { Width = 1200, Height = 900 };
        var workspace = Field<DocumentWorkspace>(window, "_workspace");
        var folder = SongTreeEditor.CreateFolder(workspace.Document,
            workspace.Document.GetSectionRoot(SongTreeSection.Patterns), "Folder");
        var pattern = ScriptDocumentEditor.CreateScriptPattern(workspace, "Script");
        var node = workspace.Document.GetSectionRoot(SongTreeSection.Patterns)
            .Children.OfType<SongTreeObject>().Single();
        Refresh(window, folder);
        window.Show();
        try
        {
            window.UpdateLayout();
            var tree = Tree(window, SongTreeSection.Patterns);
            var main = Field<ContentControl>(window, "_mainContent");
            var documentView = main.Content;
            var folderRow = (TreeViewItem)tree.SelectedItem!;
            Assert.That(Press(folderRow, Key.Enter).Handled, Is.False);
            Assert.That(main.Content, Is.SameAs(documentView));
            Refresh(window, node);
            window.UpdateLayout();
            var row = (TreeViewItem)tree.SelectedItem!;
            Assert.That(row.Focus(), Is.True);
            Assert.That(Press(row, Key.Enter, KeyModifiers.Control).Handled, Is.False);
            Assert.That(Press(row, Key.Enter, KeyModifiers.Shift).Handled, Is.False);
            Assert.That(Press(row, Key.Enter, KeyModifiers.Alt).Handled, Is.False);
            Press(row, Key.Enter, handled: true);
            Assert.That(main.Content, Is.SameAs(documentView));
            Assert.That(Press(Tree(window, SongTreeSection.Filters), Key.Enter).Handled, Is.False);

            // Preview routing uses the same activation resolver/dispatcher
            // as the existing double-tap and default context-menu action.
            Assert.That(Press(row, Key.Enter).Handled, Is.True);
            Assert.That(main.Content, Is.InstanceOf<ScriptEditorControl>());
            var editor = (ScriptEditorControl)main.Content!;
            Assert.That(Field<AvaloniaEdit.TextEditor>(editor, "_source").Text,
                Is.EqualTo(pattern.Source));
        }
        finally { workspace.New(); window.Close(); }
    }

    [AvaloniaTest]
    public async Task TreeActivationUsesCurrentSelectionAndBackRestoresFocus()
    {
        MainWindow window = new() { Width = 1200, Height = 900 };
        var workspace = Field<DocumentWorkspace>(window, "_workspace");
        var first = ScriptDocumentEditor.CreateScriptPattern(workspace, "First");
        var second = ScriptDocumentEditor.CreateScriptPattern(workspace, "Second");
        var nodes = workspace.Document.GetSectionRoot(SongTreeSection.Patterns)
            .Children.OfType<SongTreeObject>().ToArray();
        var firstNode = nodes.Single(n => n.ObjectId == first.Id);
        var secondNode = nodes.Single(n => n.ObjectId == second.Id);
        Refresh(window, firstNode);
        window.Show();
        try
        {
            window.UpdateLayout();
            var tree = Tree(window, SongTreeSection.Patterns);
            var main = Field<ContentControl>(window, "_mainContent");
            var documentView = main.Content;
            var secondRow = tree.ItemsSource!.Cast<TreeViewItem>()
                .Single(r => ReferenceEquals(((SongTreeItemViewModel)r.Tag!).Node, secondNode));
            Point point = secondRow.TranslatePoint(new Point(70, 10), window)!.Value;
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Assert.That(tree.SelectedItem, Is.SameAs(secondRow));

            var focused = window.FocusManager?.GetFocusedElement() as Control ?? window;
            Assert.That(Press(focused, Key.Enter).Handled, Is.True);
            Assert.That(main.Content, Is.InstanceOf<ScriptEditorControl>());
            var editor = (ScriptEditorControl)main.Content!;
            Assert.That(editor.ScriptPatternId, Is.EqualTo(second.Id));
            window.UpdateLayout();
            var back = editor.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, "← Document"));
            back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(main.Content, Is.SameAs(documentView));
            var restored = (TreeViewItem)tree.SelectedItem!;
            Assert.That(((SongTreeItemViewModel)restored.Tag!).Node, Is.SameAs(secondNode));
            Assert.That(restored.IsKeyboardFocusWithin, Is.True);

            // Arrow navigation changes the selected occurrence; Enter must
            // not reuse the row that was most recently renamed or opened.
            Press(restored, Key.Up);
            var selected = (TreeViewItem)tree.SelectedItem!;
            Assert.That(((SongTreeItemViewModel)selected.Tag!).Node, Is.SameAs(firstNode));
            // Explicitly exercise an internal tree template and the common
            // ancestor route, neither of which is literally a TreeViewItem.
            var viewer = tree.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.That(Press(viewer, Key.Enter).Handled, Is.True);
            Assert.That(((ScriptEditorControl)main.Content!).ScriptPatternId, Is.EqualTo(first.Id));
            Assert.That(Press(window, Key.Escape).Handled, Is.True);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(main.Content, Is.SameAs(documentView));
            selected = (TreeViewItem)tree.SelectedItem!;
            Assert.That(((SongTreeItemViewModel)selected.Tag!).Node, Is.SameAs(firstNode));
            Assert.That(selected.IsKeyboardFocusWithin, Is.True);
            Assert.That(Press(window, Key.Enter).Handled, Is.True);
            Assert.That(((ScriptEditorControl)main.Content!).ScriptPatternId, Is.EqualTo(first.Id));
        }
        finally { workspace.New(); window.Close(); }
    }

    [AvaloniaTest]
    public void HomeEndNavigateVisibleTreeBoundariesAndRevealSelectedHeader()
    {
        MainWindow window = new() { Width = 1200, Height = 650 };
        var workspace = Field<DocumentWorkspace>(window, "_workspace");
        var root = workspace.Document.GetSectionRoot(SongTreeSection.Patterns);
        for (int i = 0; i < 40; i++)
            SongTreeEditor.CreateFolder(workspace.Document, root, "Folder " + i);
        var final = (SongTreeFolder)root.Children.Last();
        var child = SongTreeEditor.CreateFolder(workspace.Document, final, "Nested");
        Refresh(window, root.Children[0]);
        window.Show();
        try
        {
            window.UpdateLayout();
            var tree = Tree(window, SongTreeSection.Patterns);
            var first = tree.ItemsSource!.Cast<TreeViewItem>().First();
            var last = tree.ItemsSource!.Cast<TreeViewItem>().Last();
            var nested = Row(last);
            Assert.That(first.Focus(), Is.True);
            Assert.That(Press(first, Key.End).Handled, Is.True);
            window.UpdateLayout();
            Assert.That(tree.SelectedItem, Is.SameAs(nested));
            Assert.That(((SongTreeItemViewModel)nested.Tag!).Node, Is.SameAs(child));
            Assert.That(nested.IsKeyboardFocusWithin, Is.True);
            var viewer = tree.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.That(viewer.Offset.Y, Is.GreaterThan(0));
            Assert.That(Press(nested, Key.Home).Handled, Is.True);
            window.UpdateLayout();
            Assert.That(tree.SelectedItem, Is.SameAs(first));
            Assert.That(first.IsKeyboardFocusWithin, Is.True);
            Assert.That(viewer.Offset.Y, Is.LessThanOrEqualTo(1), "one DIP of template border is allowed");
            last.IsExpanded = false;
            Assert.That(Press(first, Key.End).Handled, Is.True);
            Assert.That(tree.SelectedItem, Is.SameAs(last));
            Assert.That(last.IsExpanded, Is.False);
        }
        finally { workspace.New(); window.Close(); }
    }

    [AvaloniaTest]
    public async Task EscapeUsesBackButInlineRenameRetainsItsOwnCancellation()
    {
        MainWindow window = new() { Width = 1200, Height = 900 };
        var workspace = Field<DocumentWorkspace>(window, "_workspace");
        var pattern = PatternDocumentEditor.CreateDataPattern(workspace, "Pattern", 4, 1);
        var node = workspace.Document.GetSectionRoot(SongTreeSection.Patterns).Children.Single();
        Refresh(window, node);
        window.Show();
        try
        {
            window.UpdateLayout();
            var tree = Tree(window, SongTreeSection.Patterns);
            var main = Field<ContentControl>(window, "_mainContent");
            var documentView = main.Content;
            Assert.That(Press((TreeViewItem)tree.SelectedItem!, Key.Enter).Handled, Is.True);
            var editor = (PatternEditorControl)main.Content!;
            window.UpdateLayout();
            typeof(PatternEditorControl).GetMethod("BeginTitleEdit", Flags)!
                .Invoke(editor, null);
            var title = Field<TextBox>(editor, "_titleEditor");
            Assert.That(title.IsVisible, Is.True);
            title.Text = "Discard";
            Assert.That(Press(title, Key.Escape).Handled, Is.True);
            Assert.That(title.IsVisible, Is.False);
            Assert.That(pattern.Name, Is.EqualTo("Pattern"));
            Assert.That(main.Content, Is.SameAs(editor));
            Press(editor, Key.Escape, KeyModifiers.Control);
            Assert.That(main.Content, Is.SameAs(editor));
            Assert.That(Press(editor, Key.Escape).Handled, Is.True);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(main.Content, Is.SameAs(documentView));
            Assert.That(((TreeViewItem)tree.SelectedItem!).IsKeyboardFocusWithin, Is.True);
        }
        finally { workspace.New(); window.Close(); }
    }

    [AvaloniaTest]
    public async Task EscapeReturnsFromGenerationTraceBeforeLeavingScriptEditor()
    {
        MainWindow window = new() { Width = 1200, Height = 900 };
        var workspace = Field<DocumentWorkspace>(window, "_workspace");
        ScriptDocumentEditor.CreateScriptPattern(workspace, "Script");
        var node = workspace.Document.GetSectionRoot(SongTreeSection.Patterns).Children.Single();
        Refresh(window, node);
        window.Show();
        try
        {
            window.UpdateLayout();
            var main = Field<ContentControl>(window, "_mainContent");
            var documentView = main.Content;
            var tree = Tree(window, SongTreeSection.Patterns);
            Assert.That(Press((TreeViewItem)tree.SelectedItem!, Key.Enter).Handled, Is.True);
            var editor = (ScriptEditorControl)main.Content!;
            window.UpdateLayout();
            await (Task)typeof(ScriptEditorControl).GetMethod("StartGenerationTraceAsync", Flags)!
                .Invoke(editor, null)!;
            var traceVisible = typeof(ScriptEditorControl).GetProperty("IsGenerationTraceVisible", Flags)!;
            Assert.That(traceVisible.GetValue(editor), Is.EqualTo(true));
            Assert.That(Press(editor, Key.Escape).Handled, Is.True);
            Assert.That(traceVisible.GetValue(editor), Is.EqualTo(false));
            Assert.That(main.Content, Is.SameAs(editor));
            Assert.That(Press(editor, Key.Escape).Handled, Is.True);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(main.Content, Is.SameAs(documentView));
            Assert.That(((TreeViewItem)tree.SelectedItem!).IsKeyboardFocusWithin, Is.True);
        }
        finally { workspace.New(); window.Close(); }
    }
}

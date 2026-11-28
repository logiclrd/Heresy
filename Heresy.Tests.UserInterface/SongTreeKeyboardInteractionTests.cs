using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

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

            // A bubbled row event uses the same activation resolver/dispatcher
            // as the existing double-tap and default context-menu action.
            Assert.That(Press(row, Key.Enter).Handled, Is.True);
            Assert.That(main.Content, Is.InstanceOf<ScriptEditorControl>());
            var editor = (ScriptEditorControl)main.Content!;
            Assert.That(Field<AvaloniaEdit.TextEditor>(editor, "_source").Text,
                Is.EqualTo(pattern.Source));
        }
        finally { workspace.New(); window.Close(); }
    }
}

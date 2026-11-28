using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using AvaloniaEdit;

using Heresy.Core.Objects;
using Heresy.UserInterface;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class EditorAcceleratorAndDefaultTests
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Instance;

    private static T Field<T>(object owner, string name)
        => (T)owner.GetType().GetField(name, Flags)!.GetValue(owner)!;

    private static KeyEventArgs Press(Control source, Key key, KeyModifiers modifiers = KeyModifiers.None)
    {
        KeyEventArgs args = new()
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = key,
            KeyModifiers = modifiers,
            KeySymbol = key >= Key.A && key <= Key.Z ? key.ToString().ToLowerInvariant() : null,
        };
        source.RaiseEvent(args);
        return args;
    }

    [AvaloniaTest]
    public void DocumentPaneAcceleratorsFocusTheCorrectTreeWithoutClaimingMenuKeys()
    {
        MainWindow window = new() { Width = 1200, Height = 900 };
        var work = Field<DocumentWorkspace>(window, "_workspace");
        var trees = Field<Dictionary<SongTreeSection, TreeView>>(window, "_trees");
        foreach (var section in trees.Keys)
            SongTreeEditor.CreateFolder(work.Document, work.Document.GetSectionRoot(section), "Folder");
        typeof(MainWindow).GetMethod("RefreshDocumentView", Flags)!
            .Invoke(window, new object?[] { "Ready", null });
        window.Show();
        try
        {
            window.UpdateLayout();
            var menu = window.GetVisualDescendants().OfType<Menu>().Single();
            foreach (var (key, section) in new[]
            {
                (Key.S, SongTreeSection.Sequences),
                (Key.P, SongTreeSection.Patterns),
                (Key.A, SongTreeSection.Samples),
                (Key.I, SongTreeSection.Filters),
                (Key.N, SongTreeSection.Envelopes),
                (Key.U, SongTreeSection.Instruments),
            })
            {
                Control origin = window.FocusManager?.GetFocusedElement() as Control ?? window;
                Press(origin, Key.LeftAlt, KeyModifiers.Alt);
                Assert.That(Press(origin, key, KeyModifiers.Alt).Handled, Is.True);
                var tree = trees[section];
                var focused = window.FocusManager?.GetFocusedElement() as Control ?? window;
                focused.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyUpEvent,
                    Key = Key.LeftAlt,
                    KeyModifiers = KeyModifiers.None,
                });
                Assert.That(menu.IsOpen, Is.False, "Alt release must not arm the menu");
                Press(focused, Key.Down);
                Assert.That(menu.IsOpen, Is.False, "Down must stay in the list");
                Assert.That(tree.IsKeyboardFocusWithin, Is.True, section.ToString());
                Assert.That(tree.SelectedItem, Is.InstanceOf<TreeViewItem>());
            }
            foreach (Key menuKey in new[] { Key.F, Key.E, Key.O, Key.V })
            {
                // Invoke the application preview gate alone: the native
                // menu is allowed to consume its own accelerator later.
                KeyEventArgs args = new() { Key = menuKey, KeyModifiers = KeyModifiers.Alt, Source = window };
                typeof(MainWindow).GetMethod("OnNavigationAndScriptShortcutPreviewKeyDown", Flags)!
                    .Invoke(window, new object[] { window, args });
                Assert.That(args.Handled, Is.False);
            }
            // Alt alone must still open the native menu.
            Control prior = window.FocusManager?.GetFocusedElement() as Control ?? window;
            Press(prior, Key.LeftAlt, KeyModifiers.Alt);
            prior.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyUpEvent,
                Key = Key.LeftAlt,
                KeyModifiers = KeyModifiers.None,
            });
            Assert.That(menu.IsOpen, Is.True);
            menu.Close();
        }
        finally { work.New(); window.Close(); }
    }

    [AvaloniaTest]
    public void ScriptLayoutAndReferenceActionsAreDefaultOnlyWithinTheirOwnFields()
    {
        DocumentWorkspace work = new();
        var pattern = ScriptDocumentEditor.CreateScriptPattern(work, "Script");
        pattern.MinorHighlightRows = 3;
        pattern.MajorHighlightRows = 9;
        PatternDocumentEditor.CreateDataPattern(work, "Reference");
        ScriptEditorControl editor = new(work, pattern, () => { }, _ => { });
        Window window = new() { Content = editor, Width = 1200, Height = 900 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var rows = Field<TextBox>(editor, "_rowCount");
            var reference = Field<ComboBox>(editor, "_reference");
            var source = Field<TextEditor>(editor, "_source");
            var buttons = editor.GetVisualDescendants().OfType<Button>().ToArray();
            var apply = buttons.Single(b => Equals(b.Content, "Apply layout"));
            var insert = buttons.Single(b => Equals(b.Content, "Insert object"));
            Assert.That(editor.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.Text is "Minor highlight" or "Major highlight"), Is.False);
            Assert.That(buttons.Any(b => Equals(b.Content, "_Generation Trace")), Is.True);
            Assert.That(editor.GetVisualDescendants().OfType<Label>()
                .Any(l => ReferenceEquals(l.Target, reference)
                    && Equals(l.Content, "Object _reference:")), Is.True);

            Assert.That(rows.Focus(), Is.True);
            Assert.That(apply.IsDefault, Is.True);
            Assert.That(insert.IsDefault, Is.False);
            rows.Text = (pattern.RowCount + 1).ToString();
            int expectedRows = pattern.RowCount + 1;
            Assert.That(Press(rows, Key.Enter).Handled, Is.True);
            Assert.That(pattern.RowCount, Is.EqualTo(expectedRows));
            Assert.That(pattern.MinorHighlightRows, Is.EqualTo(3));
            Assert.That(pattern.MajorHighlightRows, Is.EqualTo(9));

            source.Text = "// ";
            source.Select(source.Text.Length, 0);
            reference.SelectedIndex = 0;
            var choice = (ScriptObjectReferenceOption)reference.SelectedItem!;
            Assert.That(reference.Focus(), Is.True);
            Assert.That(apply.IsDefault, Is.False);
            Assert.That(insert.IsDefault, Is.True);
            Assert.That(Press(reference, Key.Enter).Handled, Is.True);
            Assert.That(source.Text, Is.EqualTo("// " + choice.ReferenceText));
            Assert.That(source.CaretOffset, Is.EqualTo(source.Text.Length));
            Assert.That(source.TextArea.IsKeyboardFocusWithin, Is.True);
            Assert.That(insert.IsDefault, Is.False);
            Assert.That(apply.IsDefault, Is.False);
        }
        finally { window.Close(); }
    }
}

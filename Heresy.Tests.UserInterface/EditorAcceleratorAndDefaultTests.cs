using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Avalonia.Headless;
using Avalonia.Threading;
using System.Linq;
using System.Reflection;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using AvaloniaEdit;

using Heresy.Core.Objects;
using Heresy.Core.Filters;
using Heresy.UserInterface;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Views;
using Heresy.UserInterface.ViewModels;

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
    [AvaloniaTest]
    public async Task FilterStageApplyFollowsRebuiltFieldsAndNativePopupOwnership()
    {
        DocumentWorkspace work = new();
        var filter = FilterDocumentEditor.CreateFilter(work, "Dynamic defaults");
        var editor = new FilterEditorControl(work, filter, () => { }, _ => { });
        var window = new Window { Content = editor, Width = 1100, Height = 900 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var fields = Field<Dictionary<string, Control>>(editor, "_editors");
            var name = Field<TextBox>(editor, "_name");
            var kind = Field<ComboBox>(editor, "_kind");
            var apply = editor.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, "Apply stage"));
            var old = (TextBox)fields["CutoffHz"];
            Assert.That(name.Focus(), Is.True);
            Assert.That(apply.IsDefault, Is.True);
            name.Text = "Renamed_stage";
            uint revision = work.Document.AudioRevision;
            Press(name, Key.Enter, KeyModifiers.Control);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(apply.IsDefault, Is.True);
            Assert.That(Press(name, Key.Enter).Handled, Is.True);
            Assert.That(filter.GetStage(1).Name, Is.EqualTo("Renamed_stage"));

            Assert.That(kind.Focus(), Is.True);
            kind.SelectedItem = kind.Items.OfType<ComboBoxItem>()
                .Single(item => item.Tag is FilterKind k && k == FilterKind.FirBandPass);
            window.UpdateLayout();
            var phase = (ComboBox)fields["PhaseResponse"];
            Assert.That(phase.Focus(), Is.True);
            Assert.That(apply.IsDefault, Is.True);
            revision = work.Document.AudioRevision;
            phase.IsDropDownOpen = true;
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(apply.IsDefault, Is.False);
            object? selected = phase.SelectedItem;
            window.KeyPress(Key.Enter, RawInputModifiers.Control, PhysicalKey.Enter, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.Control, PhysicalKey.Enter, null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(phase.SelectedItem, Is.EqualTo(selected), "Ctrl+Enter must not deselect the current choice");
            Assert.That(phase.IsDropDownOpen, Is.True);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision));
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(phase.IsDropDownOpen, Is.False);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision),
                "Enter in an open popup chooses an item, not Apply stage");
            var taps = (TextBox)fields["TapCount"];
            taps.Text = "255";
            Assert.That(taps.Focus(), Is.True);
            Assert.That(apply.IsDefault, Is.True);
            Assert.That(Press(taps, Key.Enter).Handled, Is.True);
            Assert.That(filter.GetStage(1).Kind, Is.EqualTo(FilterKind.FirBandPass));
            Assert.That(filter.GetStage(1).DefaultParameters["TapCount"].NumericValue, Is.EqualTo(255));
            window.UpdateLayout();
            Assert.That(fields["TapCount"].IsKeyboardFocusWithin, Is.True);
            Assert.That(apply.IsDefault, Is.True);
            Assert.That(editor.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, "Reload shared stage")).Focus(), Is.True);
            Assert.That(apply.IsDefault, Is.False);
            Assert.That(Press(old, Key.Enter).Handled, Is.False, "removed controls no longer own Apply");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void FilterOverrideEnterAppliesOnlyCurrentStageAndRetainsInputFocus()
    {
        FilterDefinition definition = new((ObjectId)48U, "Two stages", new[] {
            new FilterStageDefinition(1, "low", FilterKind.OnePole),
            new FilterStageDefinition(2, "peak", FilterKind.BiquadPeaking),
        });
        FilterInstance current = new(definition);
        int publishes = 0;
        var editor = new FilterInstanceEditorControl(
            new FilterInstanceEditSession(() => current, next =>
            {
                current = next;
                publishes++;
            }), _ => { }, synthBatchMode: true, initialBatchChanges: true);
        var window = new Window { Content = editor, Width = 900, Height = 950 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var toggles = Field<Dictionary<string, CheckBox>>(editor, "_overrideToggles");
            var values = Field<Dictionary<string, Control>>(editor, "_editors");
            var apply = Field<Button>(editor, "_apply");
            var stages = Field<ListBox>(editor, "_stages");
            var toggle = toggles["CutoffHz"];
            var cutoff = (TextBox)values["CutoffHz"];
            Assert.That(toggle.Focus(), Is.True);
            Assert.That(apply.IsDefault, Is.True);
            toggle.IsChecked = true;
            Assert.That(Press(toggle, Key.Enter).Handled, Is.True);
            Assert.That(publishes, Is.EqualTo(1));
            Assert.That(toggle.IsChecked, Is.True, "Enter applies instead of toggling the checkbox");
            Assert.That(cutoff.Focus(), Is.True);
            cutoff.Text = "2400";
            Assert.That(Press(cutoff, Key.Enter).Handled, Is.True);
            Assert.That(publishes, Is.EqualTo(2));
            Assert.That(current.GetStageParameters(1).GetParameter("CutoffHz").NumericValue, Is.EqualTo(2400));
            Assert.That(cutoff.IsFocused, Is.True);
            Assert.That(Field<Button>(editor, "_reload").Focus(), Is.True);
            Assert.That(apply.IsDefault, Is.False);
            stages.SelectedIndex = 1;
            window.UpdateLayout();
            var gainToggle = toggles["GainDb"];
            gainToggle.IsChecked = true;
            var gain = (TextBox)values["GainDb"];
            Assert.That(gain.Focus(), Is.True);
            gain.Text = "3";
            Assert.That(Press(gain, Key.Enter).Handled, Is.True);
            Assert.That(publishes, Is.EqualTo(3));
            Assert.That(current.GetStageParameters(2).GetParameter("GainDb").NumericValue, Is.EqualTo(3));
            Assert.That(current.GetStageParameters(1).GetParameter("CutoffHz").NumericValue, Is.EqualTo(2400));
            Assert.That(Press(cutoff, Key.Enter).Handled, Is.False);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void SequenceEntryDefaultsAreRowScopedAndRestoreTheEditedField()
    {
        DocumentWorkspace work = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(work, "Pattern");
        var otherPattern = PatternDocumentEditor.CreateDataPattern(work, "Other");
        var sequence = SequenceDocumentEditor.CreateDataSequence(work, "Sequence");
        SequenceDocumentEditor.InsertEntry(work, sequence, 0, pattern.Id, 0);
        SequenceDocumentEditor.InsertEntry(work, sequence, 1, pattern.Id, 1);
        ObjectId opened = ObjectId.None;
        var editor = new SequenceEditorControl(work, sequence, () => { }, _ => { }, (_, id) => opened = id);
        var window = new Window { Content = editor, Width = 1300, Height = 800 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var rows = Field<Dictionary<int, Border>>(editor, "_entryRows");
            TextBox Start(int index) => ((Grid)rows[index].Child!).Children.OfType<TextBox>().Single();
            Button Apply(int index) => rows[index].GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, "Apply"));
            ComboBox Replacement(int index) => ((Grid)rows[index].Child!).Children.OfType<ComboBox>().Single();
            var untouchedRow = rows[0];
            var untouchedInput = Start(0);
            var editedInput = Start(1);
            untouchedInput.Text = "19";
            Replacement(0).SelectedItem = Replacement(0).Items.Cast<SequencePatternOption>()
                .Single(option => option.Id == otherPattern.Id);
            var pendingChoice = Replacement(0).SelectedItem;
            Replacement(1).SelectedItem = Replacement(1).Items.Cast<SequencePatternOption>()
                .Single(option => option.Id == otherPattern.Id);
            Assert.That(Start(1).Focus(), Is.True);
            Assert.That(Apply(0).IsDefault, Is.False);
            Assert.That(Apply(1).IsDefault, Is.True);
            Start(1).Text = "17";
            Start(1).CaretIndex = 1;
            Start(1).SelectionStart = Start(1).SelectionEnd = 1;
            uint revision = work.Document.AudioRevision;
            Assert.That(Press(Start(1), Key.Enter).Handled, Is.True);
            Assert.That(sequence.Entries[0].StartRow, Is.Zero);
            Assert.That(sequence.Entries[1].StartRow, Is.EqualTo(17));
            Assert.That(sequence.Entries[1].PatternId, Is.EqualTo(otherPattern.Id));
            Assert.That(rows[0], Is.SameAs(untouchedRow));
            Assert.That(Start(0), Is.SameAs(untouchedInput));
            Assert.That(Start(0).Text, Is.EqualTo("19"));
            Assert.That(Replacement(0).SelectedItem, Is.SameAs(pendingChoice));
            Assert.That(Start(1), Is.SameAs(editedInput));
            Assert.That(Start(1).CaretIndex, Is.EqualTo(1));
            Assert.That(Start(1).SelectionStart, Is.EqualTo(1));
            Assert.That(Start(1).SelectionEnd, Is.EqualTo(1));
            rows[1].GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, "Open"))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.That(opened, Is.EqualTo(otherPattern.Id), "Open must use the new committed Pattern");
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 1));
            window.UpdateLayout();
            Assert.That(Start(1).IsFocused, Is.True);
            Assert.That(Apply(1).IsEnabled, Is.False);
            Assert.That(Apply(1).IsDefault, Is.False);
            Assert.That(Start(0).Focus(), Is.True);
            Assert.That(Apply(0).IsDefault, Is.True);
            Assert.That(Apply(1).IsDefault, Is.False);
            Assert.That(Field<TextBox>(editor, "_addStartRow").Focus(), Is.True);
            Assert.That(Apply(0).IsDefault, Is.False);
            Assert.That(Apply(1).IsDefault, Is.False);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void SequenceApplyAllIsTrailingRowAndCommitsOnlyValidCompleteBatch()
    {
        DocumentWorkspace work = new();
        var pattern = PatternDocumentEditor.CreateDataPattern(work, "Pattern");
        var other = PatternDocumentEditor.CreateDataPattern(work, "Other");
        var sequence = SequenceDocumentEditor.CreateDataSequence(work, "Sequence");
        SequenceDocumentEditor.InsertEntry(work, sequence, 0, pattern.Id, 0);
        SequenceDocumentEditor.InsertEntry(work, sequence, 1, pattern.Id, 1);
        int notifications = 0;
        var editor = new SequenceEditorControl(work, sequence, () => { }, _ => notifications++, (_, _) => { });
        var window = new Window { Content = editor, Width = 1300, Height = 800 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var rows = Field<Dictionary<int, Border>>(editor, "_entryRows");
            var panel = Field<StackPanel>(editor, "_rows");
            var all = Field<Button>(editor, "_applyAll");
            TextBox Start(int index) => ((Grid)rows[index].Child!).Children.OfType<TextBox>().Single();
            ComboBox Replacement(int index) => ((Grid)rows[index].Child!).Children.OfType<ComboBox>().Single();
            Button Apply(int index) => rows[index].GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, "Apply"));
            void ClickAll() => all.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

            Assert.That(panel.Children.Count, Is.EqualTo(3));
            var footer = (Grid)panel.Children[2];
            Assert.That(panel.Children[1], Is.SameAs(rows[1]));
            Assert.That(footer.Children.Single(), Is.SameAs(all));
            Assert.That(Grid.GetColumn(all), Is.EqualTo(4));
            Assert.That(all.IsEnabled, Is.False);
            Assert.That(Apply(0).IsEnabled, Is.False);
            Assert.That(Apply(1).IsEnabled, Is.False);
            Assert.That(Start(0).Focus(), Is.True);
            Start(0).Text = "13";
            Assert.That(Apply(0).IsEnabled, Is.True);
            Assert.That(Apply(0).IsDefault, Is.True);
            Assert.That(all.IsEnabled, Is.True);
            Start(0).Text = "0";
            Assert.That(Apply(0).IsEnabled, Is.False);
            Assert.That(Apply(0).IsDefault, Is.False);
            Assert.That(all.IsEnabled, Is.False);
            Replacement(0).SelectedItem = Replacement(0).Items.Cast<SequencePatternOption>()
                .Single(option => option.Id == other.Id);
            Assert.That(Apply(0).IsEnabled, Is.True);
            Replacement(0).SelectedItem = Replacement(0).Items.Cast<SequencePatternOption>()
                .Single(option => option.Id == pattern.Id);
            Assert.That(all.IsEnabled, Is.False);

            Start(0).Text = "13";
            Start(1).Text = "invalid";
            var row0 = rows[0];
            var row1 = rows[1];
            uint revision = work.Document.AudioRevision;
            uint documentRevision = work.Document.DocumentRevision;
            ClickAll();
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision));
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(documentRevision));
            Assert.That(sequence.Entries[0].StartRow, Is.Zero);
            Assert.That(Start(1).IsFocused, Is.True);
            Assert.That(Start(1).Text, Is.EqualTo("invalid"));
            Assert.That(Apply(0).IsEnabled && Apply(1).IsEnabled && all.IsEnabled, Is.True);
            Assert.That(notifications, Is.Zero);

            Start(1).Text = "24";
            Start(1).CaretIndex = 1;
            ClickAll();
            Assert.That(sequence.Entries[0].StartRow, Is.EqualTo(13));
            Assert.That(sequence.Entries[1].StartRow, Is.EqualTo(24));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 1));
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(documentRevision + 1));
            Assert.That(notifications, Is.EqualTo(1));
            Assert.That(rows[0], Is.SameAs(row0));
            Assert.That(rows[1], Is.SameAs(row1));
            Assert.That(Start(1).CaretIndex, Is.EqualTo(1));
            Assert.That(all.IsEnabled, Is.False);
            Assert.That(Apply(0).IsEnabled, Is.False);
            Assert.That(Apply(1).IsEnabled, Is.False);
            Assert.That(all.IsDefault, Is.False);
        }
        finally { window.Close(); }
    }

}

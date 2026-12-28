using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;

using Heresy.Core.Assets;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Samples;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Midi;
using Heresy.UserInterface.PatternEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class PatternMidiProgramTests
{
    private static MidiDevicePort Port() => new(1, 1, MidiPortDirection.Input, "Test", "", 0, false, new object());

    private static void AddSources(DocumentWorkspace workspace, int count)
    {
        // Duplicate names, distinct IDs; both source kind and catalog order matter.
        for (int i = 0; i < count; i++)
            workspace.Document.Add(new SampleDefinition(workspace.Document.AllocateObjectId(), "Same",
                new ExternalAssetReference(Path.GetFullPath("not-loaded.wav"))));
    }

    [Test]
    public void EmptyCatalogHasNoOrdinalAndInvalidProgramsHaveNoIndex()
    {
        for (int p = 0; p < 128; p++)
            Assert.That(PatternSourceNavigation.ProgramIndex(0, p), Is.Null);
        Assert.That(PatternSourceNavigation.ProgramIndex(5, -1), Is.Null);
        Assert.That(PatternSourceNavigation.ProgramIndex(5, 128), Is.Null);
    }

    [AvaloniaTest]
    [TestCase(1)]
    [TestCase(5)]
    [TestCase(128)]
    [TestCase(150)]
    public void EveryProgramSelectsActualCatalogIdentityWithoutAuthoring(int count)
    {
        var work = new DocumentWorkspace();
        var pattern = PatternDocumentEditor.CreateDataPattern(work, "Data", 2, 1);
        AddSources(work, count - 1); // The edited Pattern is itself a Source.
        var editor = new PatternEditorControl(new Window(), work, pattern, () => { }, _ => { },
            midiConnected: true);
        var catalog = editor.NoteSourcesForTesting;
        Assert.That(catalog.Count, Is.EqualTo(count));
        using var router = new MidiPreviewRouter();
        var port = Port();
        router.Connect(new(port, 1, "Connected"));
        router.SetBaseTarget(editor);
        var cursor = editor.CursorForTesting;
        var mask = editor.EditMaskForTesting;
        var revision = work.Document.DocumentRevision;
        Assert.That(editor._midiControl.IsVisible, Is.True);
        Assert.That(editor._midiControl.IsChecked, Is.True);
        // A permutation exercises jumps and both directions, rather than a
        // predictable stream of successive wheel entries.
        for (int i = 0; i < 128; i++)
        {
            int p = (100 + i * 37) % 128;
            router.Receive(new(port, 1, (ulong)i, 100, i % 16, MidiEventKind.ProgramChange, p, 0));
            Assert.That(editor._noteSource.SelectedItem, Is.SameAs(catalog[Math.Min(p, count - 1)]));
        }
        editor._noteSource.SelectedIndex = 0;
        router.Receive(new(port, 1, 129, 100, 15, MidiEventKind.ProgramChange, 127, 0));
        Assert.That(editor._noteSource.SelectedItem, Is.SameAs(catalog[Math.Min(127, count - 1)]));
        editor._noteSource.SelectedIndex = 0;
        router.Receive(new(port, 1, 130, 100, 15, MidiEventKind.ProgramChange, 127, 0));
        Assert.That(editor._noteSource.SelectedItem, Is.SameAs(catalog[Math.Min(127, count - 1)]),
            "an identical subsequent message must override manual selection");
        Assert.That(editor.CursorForTesting, Is.EqualTo(cursor));
        Assert.That(editor.EditMaskForTesting, Is.EqualTo(mask));
        Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
        Assert.That(editor.CanUndo, Is.False);
        Assert.That(pattern.Grid.EnumerateNonEmptyCells(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task ConnectionModalFocusAndDirectNavigationPreserveOnlyDeliberatePreference()
    {
        var work = new DocumentWorkspace();
        var pattern = PatternDocumentEditor.CreateDataPattern(work, "Data", 4, 1);
        AddSources(work, 3);
        var owner = new Window { Width = 1800, Height = 800 };
        PatternEditorSwitchRequest? request = null;
        var editor = new PatternEditorControl(owner, work, pattern, () => { }, _ => { },
            switchPattern: r => request = r);
        owner.Content = editor;
        owner.Show();
        using var router = new MidiPreviewRouter();
        var port = Port();
        router.SetBaseTarget(editor);
        void Program(int p, ulong generation = 1)
            => router.Receive(new(port, generation, 1, 100, 0, MidiEventKind.ProgramChange, p, 0));
        try
        {
            owner.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(editor._midiControl.IsVisible, Is.False);
            Assert.That(editor._midiControl.IsChecked, Is.True);
            var toolbarControls = (Grid)editor._noteSource.Parent!;
            var titleSlot = (Grid)editor._title.Parent!;
            Assert.That(editor._midiControl.Parent, Is.SameAs(toolbarControls));
            Assert.That(Grid.GetRow(editor._midiControl), Is.EqualTo(1));
            Assert.That(Grid.GetColumn(editor._midiControl), Is.EqualTo(Grid.GetColumn(editor._noteSource)));
            // Discover the layout text boxes from the toolbar rather than exposing
            // private editor fields; all four layout inputs must participate.
            var layoutInputs = toolbarControls.Children.OfType<TextBox>().ToArray();
            Assert.That(layoutInputs, Has.Length.EqualTo(4));
            Assert.That(layoutInputs, Does.Contain(editor._rowCount));
            Control[] topInputs = [.. toolbarControls.Children.OfType<ComboBox>(),
                editor._skipEditor, .. layoutInputs];
            owner.UpdateLayout();
            double[] topHeights = topInputs.Select(c => c.Bounds.Height).ToArray();
            Assert.That(topHeights, Is.All.GreaterThan(0));
            double withoutControl = toolbarControls.DesiredSize.Height;

            double CenterY(Control control)
                => control.TranslatePoint(
                    new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), owner)!.Value.Y;

            void AssertStableTopRow()
            {
                // The measured first row, not the combined toolbar height,
                // governs every peer input and the independently hosted title.
                double topCenter = CenterY(editor._noteSource);
                for (int i = 0; i < topInputs.Length; i++)
                {
                    var input = topInputs[i];
                    Assert.That(input.Bounds.Height, Is.EqualTo(topHeights[i]).Within(1), "top-row input height");
                    Assert.That(CenterY(input), Is.EqualTo(topCenter).Within(1), "top-row input alignment");
                }
                Assert.That(titleSlot.Bounds.Height, Is.GreaterThan(0));
                Assert.That(CenterY(titleSlot), Is.EqualTo(topCenter).Within(1),
                    "title slot remains aligned to the first row");
                Assert.That(CenterY(editor._title), Is.EqualTo(topCenter).Within(1),
                    "visible title remains aligned to the first row");
            }
            AssertStableTopRow();

            router.Connect(new(port, 1, "Connected"));
            owner.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            owner.UpdateLayout();
            Assert.That(editor._midiControl.IsVisible, Is.True);
            Assert.That(toolbarControls.DesiredSize.Height, Is.GreaterThan(withoutControl));
            AssertStableTopRow();
            Program(2);
            Assert.That(editor._noteSource.SelectedIndex, Is.EqualTo(2));

            Assert.That(editor._rowCount.Focus(), Is.True);
            editor._rowCount.Text = "7"; // unapplied layout draft
            var cursor = editor.CursorForTesting;
            var offset = editor._scroll.Offset;
            Program(0);
            Assert.That(editor._rowCount.IsFocused, Is.True);
            Assert.That(editor._rowCount.Text, Is.EqualTo("7"));
            Assert.That(editor.CursorForTesting, Is.EqualTo(cursor));
            Assert.That(editor._scroll.Offset, Is.EqualTo(offset));
            Assert.That(pattern.RowCount, Is.EqualTo(4));

            // App-relative target selection does not require the owning
            // desktop window to have focus, or focus to be in the grid.
            var other = new Window { Content = new TextBox() };
            other.Show(owner);
            try
            {
                ((TextBox)other.Content!).Focus();
                Program(1);
                Assert.That(editor._noteSource.SelectedIndex, Is.EqualTo(1));
                Assert.That(((TextBox)other.Content!).IsFocused, Is.True);
                Program(0);
            }
            finally { other.Close(); }

            editor._midiControl.IsChecked = false;
            Program(1);
            Assert.That(editor._noteSource.SelectedIndex, Is.Zero);
            router.Terminate(new(port, 1, "Disconnected"));
            owner.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            owner.UpdateLayout();
            Assert.That(editor._midiControl.IsVisible, Is.False);
            Assert.That(toolbarControls.DesiredSize.Height, Is.EqualTo(withoutControl));
            AssertStableTopRow();
            router.Connect(new(port, 2, "Connected"));
            Assert.That(editor._midiControl.IsVisible, Is.True);
            Assert.That(editor._midiControl.IsChecked, Is.False);
            Program(1, 2);
            editor._midiControl.IsChecked = true;
            Assert.That(editor._noteSource.SelectedIndex, Is.Zero, "no replay on enable");
            Program(1, 1);
            Assert.That(editor._noteSource.SelectedIndex, Is.Zero, "old generation");
            using (router.PushModal(null)) Program(1, 2);
            Assert.That(editor._noteSource.SelectedIndex, Is.Zero, "non-audition modal");
            router.SetBaseTarget(null);
            Program(1, 2);
            router.SetBaseTarget(editor);
            Assert.That(editor._noteSource.SelectedIndex, Is.Zero, "inactive editor");
            Program(2, 2);
            Assert.That(editor._noteSource.SelectedIndex, Is.EqualTo(2));
            editor.OnCellTextInput(0, 0, new TextInputEventArgs { Text = "<" });
            Assert.That(editor._noteSource.SelectedIndex, Is.EqualTo(1));
            editor.OnCellTextInput(0, 0, new TextInputEventArgs { Text = ">" });
            Assert.That(editor._noteSource.SelectedIndex, Is.EqualTo(2));

            editor._midiControl.IsChecked = false;
            editor.OnCellTextInput(0, 0, new TextInputEventArgs { Text = "+" });
            Assert.That(request, Is.Not.Null);
            var carried = request!.State;
            Assert.That(carried.MidiControl, Is.False);
            Assert.That(carried.SourceId, Is.EqualTo(editor.NoteSourcesForTesting[2].Id));
            var next = new PatternEditorControl(new Window(), work, pattern, () => { }, _ => { },
                initialState: carried, midiConnected: true);
            Assert.That(next._midiControl.IsChecked, Is.False);
            Assert.That(next._noteSource.SelectedIndex, Is.EqualTo(2));
            editor.EndHistorySession();
            editor._midiControl.IsChecked = true;
            Program(0, 2);
            Assert.That(editor._noteSource.SelectedIndex, Is.EqualTo(2), "retired editor");
        }
        finally { owner.Close(); }
    }

    [AvaloniaTest]
    public void EmptyPatternProjectionStillSelectsSource()
    {
        var work = new DocumentWorkspace();
        var pattern = PatternDocumentEditor.CreateDataPattern(work, "Empty", 0, 1);
        AddSources(work, 2);
        var editor = new PatternEditorControl(new Window(), work, pattern, () => { }, _ => { });
        using var router = new MidiPreviewRouter();
        var port = Port();
        router.SetBaseTarget(editor);
        router.Connect(new(port, 1, "Connected"));
        router.Receive(new(port, 1, 1, 100, 0, MidiEventKind.ProgramChange, 127, 0));
        Assert.That(editor._noteSource.SelectedItem, Is.SameAs(editor.NoteSourcesForTesting[^1]));
        Assert.That(editor.CanUndo, Is.False);
    }

    [AvaloniaTest]
    public void ProgramDoesNotCommitPendingVolumeDigit()
    {
        var work = new DocumentWorkspace();
        var pattern = PatternDocumentEditor.CreateDataPattern(work, "Data", 4, 1);
        AddSources(work, 2);
        var editor = new PatternEditorControl(new Window(), work, pattern, () => { }, _ => { });
        using var router = new MidiPreviewRouter();
        var port = Port();
        router.SetBaseTarget(editor);
        router.Connect(new(port, 1, "Connected"));
        editor.SetCursorPositionForTesting(0, 0, PatternCellField.Volume);
        editor.OnCellTextInput(0, 0, new TextInputEventArgs { Text = "4" });
        Assert.That(editor.CanUndo, Is.True, "the first digit is provisional");
        var revision = work.Document.DocumentRevision;
        var cursor = editor.CursorForTesting;
        router.Receive(new(port, 1, 1, 100, 0, MidiEventKind.ProgramChange, 1, 0));
        Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
        Assert.That(pattern.Grid[0, 0], Is.Null);
        Assert.That(editor.CursorForTesting, Is.EqualTo(cursor));
        editor.OnCellTextInput(0, 0, new TextInputEventArgs { Text = "8" });
        Assert.That(pattern.Grid[0, 0]!.Volume, Is.EqualTo(.75));
    }
}

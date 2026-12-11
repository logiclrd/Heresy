using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

using Heresy.Core.Envelopes;
using Heresy.Core.Objects;
using Heresy.UserInterface;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.EnvelopeEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class EnvelopeEditorHistoryTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;

    [AvaloniaTest]
    public void MainWindowRoutesOneCompletedDragAndEachFieldEditToEnvelopeHistory()
    {
        MainWindow window = new();
        DocumentWorkspace work = Field<DocumentWorkspace>(window, "_workspace");
        window.Show();
        try
        {
            var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Envelope");
            typeof(MainWindow).GetMethod("RefreshDocumentView", Flags)!
                .Invoke(window, ["Created", null]);
            typeof(MainWindow).GetMethods(Flags).Single(method =>
                method.Name == "ShowEnvelopeEditor" && method.GetParameters().Length == 2
                && method.GetParameters()[0].ParameterType == typeof(NodeEnvelopeDefinition))
                .Invoke(window, [envelope, null]);
            window.UpdateLayout();
            var editor = (EnvelopeEditorControl)Field<ContentControl>(window, "_mainContent").Content!;
            var child = Field<NodeEnvelopeEditorControl>(editor, "_editor");
            var graph = Field<NodeEnvelopeGraphControl>(child, "_graph");
            var surface = Field<Control>(graph, "_surface");
            var undo = Field<MenuItem>(window, "_undoSongMenuItem");
            var redo = Field<MenuItem>(window, "_redoSongMenuItem");
            Assert.That(undo.IsEnabled, Is.False);
            var geometry = (NodeEnvelopeGraphGeometry)surface.GetType().GetMethod("Layout", Flags)!
                .Invoke(surface, [])!;
            var (x, y) = geometry.Point(2);
            Point Translate(double a, double b) => surface.TranslatePoint(new Point(a, b), window)!.Value;
            var original = envelope.Nodes.ToArray();
            uint revision = work.Document.AudioRevision;
            Point start = Translate(x, y);
            Point finish = Translate(x, geometry.Y(0.35));
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(Translate(x, geometry.Y(0.5)));
            window.MouseMove(finish);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision));
            Assert.That(undo.IsEnabled, Is.False, "pointer movements only preview");
            window.MouseUp(finish, MouseButton.Left);
            var moved = envelope.Nodes.ToArray();
            Assert.That(moved[2].Value, Is.Not.EqualTo(original[2].Value));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 1));
            Assert.That(undo.IsEnabled, Is.True);
            window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            window.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            Assert.That(envelope.Nodes, Is.EqualTo(original));
            Assert.That(undo.IsEnabled, Is.False);
            Assert.That(redo.IsEnabled, Is.True);
            redo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.That(envelope.Nodes, Is.EqualTo(moved));

            TextBox vmin = Field<TextBox>(child, "_vmin");
            TextBox vmax = Field<TextBox>(child, "_vmax");
            uint audio = work.Document.AudioRevision;
            Assert.That(vmin.Focus(), Is.True);
            vmin.Text = "-12";
            Assert.That(vmax.Focus(), Is.True);
            Assert.That(envelope.Vmin, Is.EqualTo(-12));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(audio));
            Assert.That(vmin.Focus(), Is.True);
            vmin.Text = "-345";
            vmin.CaretIndex = 1;
            window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            window.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            Assert.That(envelope.Vmin, Is.EqualTo(-12));
            Assert.That(vmin.IsFocused, Is.True);
            Assert.That(vmin.CaretIndex, Is.EqualTo(vmin.Text!.Length));
            Assert.That(vmin.SelectionStart, Is.EqualTo(vmin.Text.Length));
            Assert.That(vmin.SelectionEnd, Is.EqualTo(vmin.Text.Length));
            vmin.Text = "bad";
            window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            window.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            Assert.That(vmin.Text, Is.EqualTo("-12"));
            Assert.That(vmin.CaretIndex, Is.EqualTo(vmin.Text!.Length));
            Assert.That(envelope.Vmin, Is.EqualTo(-12));
            Assert.That(redo.IsEnabled, Is.True, "invalid draft rollback preserves the redo branch");
            undo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.That(envelope.Vmin, Is.Zero);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(audio));

            // Return records one coarse checkpoint, and reopening has no
            // local history even though the shared object survived.
            typeof(MainWindow).GetMethod("RefreshDocumentView", Flags)!
                .Invoke(window, ["Returned", null]);
            Assert.That(editor.CanUndo, Is.False);
            Assert.That(undo.IsEnabled, Is.True);
            undo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.That(((NodeEnvelopeDefinition)work.Document.Objects[envelope.Id]).Nodes, Is.EqualTo(original));
        }
        finally { work.New(); window.Close(); }
    }

    [AvaloniaTest]
    public void SustainIndexEditsPushOppositeBoundaryAndRejectInvalidFocusLoss()
    {
        DocumentWorkspace work = new();
        var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Sustain");
        var editor = new EnvelopeEditorControl(work, envelope, () => { }, _ => { });
        var child = Field<NodeEnvelopeEditorControl>(editor, "_editor");
        var start = Field<TextBox>(child, "_sustainStart");
        var end = Field<TextBox>(child, "_sustainEnd");
        var min = Field<TextBox>(child, "_vmin");
        var message = Field<TextBlock>(child, "_message");
        Window window = new() { Width = 900, Height = 900, Content = editor };
        window.Show();
        try
        {
            window.UpdateLayout();
            uint audio = work.Document.AudioRevision;
            void AssertRange(int a, int b)
            {
                Assert.That(envelope.SustainStartIndex, Is.EqualTo(a));
                Assert.That(envelope.SustainEndIndex, Is.EqualTo(b));
                Assert.That(start.Text, Is.EqualTo(a.ToString()));
                Assert.That(end.Text, Is.EqualTo(b.ToString()));
            }

            Assert.That(start.Focus(), Is.True);
            start.Text = "3";
            Assert.That(end.Focus(), Is.True);
            AssertRange(3, 3);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(audio + 1));
            end.Text = "1";
            Assert.That(min.Focus(), Is.True);
            AssertRange(1, 1);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(audio + 2));
            editor.ReplayHistory(false);
            AssertRange(3, 3);
            editor.ReplayHistory(false);
            AssertRange(2, 2);
            Assert.That(editor.CanUndo, Is.False);
            editor.ReplayHistory(true);
            AssertRange(3, 3);
            editor.ReplayHistory(true);
            AssertRange(1, 1);
            Assert.That(editor.CanRedo, Is.False);

            uint before = work.Document.DocumentRevision;
            foreach (var (field, rejected) in new[] { (start, "4"), (end, "-1"), (start, "bad") })
            {
                Assert.That(field.Focus(), Is.True);
                field.Text = rejected;
                min.Focus();
                Dispatcher.UIThread.RunJobs();
                Assert.That(field.IsFocused, Is.True, "failed index commit restores focus");
                Assert.That(field.Text, Is.EqualTo(rejected));
                Assert.That(field.SelectedText, Is.EqualTo(rejected));
                Assert.That(message.Text, Does.Contain("node index"));
                Assert.That(envelope.SustainStartIndex, Is.EqualTo(1));
                Assert.That(envelope.SustainEndIndex, Is.EqualTo(1));
                Assert.That(work.Document.DocumentRevision, Is.EqualTo(before));
                Assert.That(editor.TryCommitPendingFields(), Is.False);
                Assert.That(field.IsFocused, Is.True);
                editor.ReplayHistory(false);
                AssertRange(1, 1);
                Assert.That(field.IsFocused, Is.True);
                Assert.That(field.CaretIndex, Is.EqualTo(field.Text!.Length));
                Assert.That(work.Document.DocumentRevision, Is.EqualTo(before));
            }
            // A correction is accepted normally after rejected focus loss.
            Assert.That(end.Focus(), Is.True);
            end.Text = "2";
            Assert.That(min.Focus(), Is.True);
            AssertRange(1, 2);
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(before + 1));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void RepeatedKeyboardNudgesAreOneLiveGesturePerPhysicalKeyPress()
    {
        DocumentWorkspace work = new();
        var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Envelope");
        var editor = new EnvelopeEditorControl(work, envelope, () => { }, _ => { });
        var child = Field<NodeEnvelopeEditorControl>(editor, "_editor");
        var graph = Field<NodeEnvelopeGraphControl>(child, "_graph");
        var surface = Field<Control>(graph, "_surface");
        Window window = new() { Width = 900, Height = 850, Content = editor };
        window.Show();
        try
        {
            window.UpdateLayout();
            surface.GetType().GetMethod("Select")!.Invoke(surface, [2]);
            Assert.That(surface.Focus(), Is.True);
            var original = envelope.Nodes.ToArray();
            uint audio = work.Document.AudioRevision;
            void Down() => window.KeyPress(Key.Down, RawInputModifiers.Alt, PhysicalKey.ArrowDown, null);
            void Up() => window.KeyRelease(Key.Down, RawInputModifiers.Alt, PhysicalKey.ArrowDown, null);
            for (int i = 0; i < 5; i++) Down();
            var first = envelope.Nodes.ToArray();
            Assert.That(first[2].Value, Is.LessThan(original[2].Value));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(audio + 5),
                "each repeat continues to publish the live curve");
            Assert.That(editor.CanUndo, Is.True);
            Up();
            for (int i = 0; i < 3; i++) Down();
            Up();
            var second = envelope.Nodes.ToArray();
            Assert.That(second[2].Value, Is.LessThan(first[2].Value));
            editor.ReplayHistory(false);
            Assert.That(envelope.Nodes, Is.EqualTo(first));
            editor.ReplayHistory(false);
            Assert.That(envelope.Nodes, Is.EqualTo(original));
            Assert.That(editor.CanUndo, Is.False);
            editor.ReplayHistory(true);
            Assert.That(envelope.Nodes, Is.EqualTo(first));
            editor.ReplayHistory(true);
            Assert.That(envelope.Nodes, Is.EqualTo(second));
            Assert.That(editor.CanRedo, Is.False);

            // Losing focus closes a held gesture even if key-up is routed
            // elsewhere. A subsequent press must start a separate step.
            Down(); Down();
            var beforeFocusLoss = envelope.Nodes.ToArray();
            Assert.That(Field<TextBox>(child, "_vmin").Focus(), Is.True);
            Assert.That(surface.Focus(), Is.True);
            Down(); Up();
            editor.ReplayHistory(false);
            Assert.That(envelope.Nodes, Is.EqualTo(beforeFocusLoss));
            editor.ReplayHistory(false);
            Assert.That(envelope.Nodes, Is.EqualTo(second));

            // Undo while the key is still down flushes and undoes the
            // whole open gesture, not just its final repeat.
            Down(); Down();
            editor.ReplayHistory(false);
            Assert.That(envelope.Nodes, Is.EqualTo(second));
            Up();
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void StandaloneReplaysNodeListSustainAndLinkedRangeAndRejectsStaleHistory()
    {
        DocumentWorkspace work = new();
        var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Envelope");
        var editor = new EnvelopeEditorControl(work, envelope, () => { }, _ => { });
        var child = Field<NodeEnvelopeEditorControl>(editor, "_editor");
        var graph = Field<NodeEnvelopeGraphControl>(child, "_graph");
        var original = envelope.Nodes.ToArray();
        TextBox nodes = Field<TextBox>(child, "_nodesInput");
        nodes.Text = "0, 0\n0.02, 2\n0.2, 0.5\n0.5, 0";
        Assert.That(editor.TryCommitPendingFields(), Is.True);
        var edited = envelope.Nodes.ToArray();
        Assert.That(edited, Is.Not.EqualTo(original));
        var request = new NodeEnvelopeGraphEdit(edited, 0, 3, SelectedNodeIndex: 2);
        Invoke(graph, "Commit", request);
        Assert.That(envelope.SustainStartIndex, Is.Zero);
        Assert.That(envelope.SustainEndIndex, Is.EqualTo(3));
        Field<ValueRangeLinkToggle>(child, "_rangeLink").IsChecked = true;
        Assert.That(envelope.Vmin, Is.EqualTo(-0.5));
        Assert.That(envelope.Vmax, Is.EqualTo(0.5));
        uint audio = work.Document.AudioRevision;
        editor.ReplayHistory(false);
        Assert.That(envelope.Vmin, Is.Zero);
        Assert.That(envelope.Vmax, Is.EqualTo(1));
        Assert.That(work.Document.AudioRevision, Is.EqualTo(audio));
        editor.ReplayHistory(false);
        Assert.That(envelope.SustainStartIndex, Is.EqualTo(2));
        Assert.That(envelope.SustainEndIndex, Is.EqualTo(2));
        editor.ReplayHistory(false);
        Assert.That(envelope.Nodes, Is.EqualTo(original));
        Assert.That(editor.CanUndo, Is.False);
        editor.ReplayHistory(true);
        Assert.That(envelope.Nodes, Is.EqualTo(edited));
        EnvelopeDocumentEditor.UpdateNodeEnvelopeDisplayRange(work, envelope, -20, 20);
        editor.ReplayHistory(false);
        Assert.That(envelope.Vmin, Is.EqualTo(-20));
        Assert.That(envelope.Nodes, Is.EqualTo(edited));
        Assert.That(Field<TextBlock>(child, "_message").Text, Does.Contain("outside"));
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void RecoveredRangePairIsOneStandaloneHistoryStep(bool minFirst)
    {
        DocumentWorkspace work = new();
        var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Range");
        var editor = new EnvelopeEditorControl(work, envelope, () => { }, _ => { });
        var child = Field<NodeEnvelopeEditorControl>(editor, "_editor");
        var min = Field<TextBox>(child, "_vmin");
        var max = Field<TextBox>(child, "_vmax");
        TextBox first = minFirst ? min : max;
        TextBox second = minFirst ? max : min;
        uint audio = work.Document.AudioRevision;
        first.Text = minFirst ? "1" : "0";
        first.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));
        Assert.That(envelope.Vmin, Is.Zero);
        Assert.That(envelope.Vmax, Is.EqualTo(1));
        second.Text = minFirst ? "2" : "-1";
        second.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));
        Assert.That(envelope.Vmin, Is.EqualTo(minFirst ? 1 : -1));
        Assert.That(envelope.Vmax, Is.EqualTo(minFirst ? 2 : 0));
        editor.ReplayHistory(false);
        Assert.That(envelope.Vmin, Is.Zero);
        Assert.That(envelope.Vmax, Is.EqualTo(1));
        Assert.That(editor.CanUndo, Is.False);
        Assert.That(editor.CanRedo, Is.True);
        editor.ReplayHistory(true);
        Assert.That(envelope.Vmin, Is.EqualTo(minFirst ? 1 : -1));
        Assert.That(envelope.Vmax, Is.EqualTo(minFirst ? 2 : 0));
        Assert.That(editor.CanRedo, Is.False);
        Assert.That(work.Document.AudioRevision, Is.EqualTo(audio));
    }

    [AvaloniaTest]
    [TestCase("1", null, true, false, "less than")]
    [TestCase(null, "0", false, false, "less than")]
    [TestCase("2", "2", true, false, "less than")]
    [TestCase("2", "bad", false, false, "Vmax must be finite")]
    [TestCase("bad", "3", true, false, "Vmin must be finite")]
    [TestCase("1", null, true, true, "less than")]
    [TestCase(null, "-1", false, true, "less than")]
    public void RangeValidationOnLeaveRestoresOffendingFieldWithoutBlockingOrdinaryFocusLoss(
        string? minDraft, string? maxDraft, bool focusMin, bool linked, string diagnostic)
    {
        DocumentWorkspace work = new();
        var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Range");
        int closes = 0;
        var editor = new EnvelopeEditorControl(work, envelope, () => closes++, _ => { });
        var child = Field<NodeEnvelopeEditorControl>(editor, "_editor");
        var min = Field<TextBox>(child, "_vmin");
        var max = Field<TextBox>(child, "_vmax");
        var header = (DockPanel)((DockPanel)editor.Content!).Children[0];
        var back = header.Children.OfType<Button>().Single();
        var window = new Window { Width = 900, Height = 900, Content = editor };
        window.Show();
        try
        {
            window.UpdateLayout();
            if (linked) Field<ValueRangeLinkToggle>(child, "_rangeLink").IsChecked = true;
            uint revision = work.Document.DocumentRevision;
            double originalMin = envelope.Vmin, originalMax = envelope.Vmax;
            if (minDraft is not null)
            {
                Assert.That(min.Focus(), Is.True);
                min.Text = minDraft;
            }
            if (maxDraft is not null)
            {
                Assert.That(max.Focus(), Is.True);
                max.Text = maxDraft;
            }
            Assert.That(back.Focus(), Is.True);
            Dispatcher.UIThread.RunJobs();
            Assert.That(back.IsFocused, Is.True, "ordinary range focus loss must not steal focus");
            Assert.That(editor.TryCommitPendingFields(), Is.False);
            var offending = focusMin ? min : max;
            Assert.That(offending.IsFocused, Is.True);
            Assert.That(offending.SelectedText, Is.EqualTo(focusMin ? minDraft : maxDraft));
            Assert.That(Field<TextBlock>(child, "_message").Text, Does.Contain(diagnostic));
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
            Assert.That(envelope.Vmin, Is.EqualTo(originalMin));
            Assert.That(envelope.Vmax, Is.EqualTo(originalMax));

            // The actual navigation button must also refuse and restore focus.
            Assert.That(back.Focus(), Is.True);
            back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(closes, Is.Zero);
            Assert.That(offending.IsFocused, Is.True);
            Assert.That(offending.SelectedText, Is.EqualTo(focusMin ? minDraft : maxDraft));
            // Correct the unresolved pair, then leave normally.
            min.Text = "-3";
            if (!linked) max.Text = "4";
            else if (!focusMin) max.Text = "3";
            Assert.That(back.Focus(), Is.True);
            back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(closes, Is.EqualTo(1));
            Assert.That(envelope.Vmin, Is.EqualTo(-3));
            Assert.That(envelope.Vmax, Is.EqualTo(linked ? 3 : 4));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void EmbeddedControlsDelegateBeforeMutatingAndNeverOwnLocalCursors()
    {
        DocumentWorkspace work = new();
        var first = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "First");
        var second = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Second");
        var a = new NodeEnvelopeEditorControl(work, first, _ => { });
        var b = new NodeEnvelopeEditorControl(work, second, _ => { });
        var journal = new List<(ObjectId Id, uint Before, uint After)>();
        void Bind(NodeEnvelopeEditorControl editor, NodeEnvelopeDefinition envelope)
        {
            Action<Control, int, EditorEditBoundary, Action> edit = (_, _, _, mutation) =>
            {
                uint before = work.Document.DocumentRevision;
                mutation();
                journal.Add((envelope.Id, before, work.Document.DocumentRevision));
            };
            typeof(NodeEnvelopeEditorControl).GetProperty("HistoryEdit", Flags)!.SetValue(editor, edit);
        }
        Bind(a, first);
        Bind(b, second);
        Field<TextBox>(a, "_vmin").Text = "-3";
        Assert.That(a.TryCommitPendingFields(), Is.True);
        Field<TextBox>(b, "_vmax").Text = "4";
        Assert.That(b.TryCommitPendingFields(), Is.True);
        var nodes = first.Nodes.ToArray();
        nodes[1] = nodes[1] with { Value = 2 };
        Invoke(Field<NodeEnvelopeGraphControl>(a, "_graph"), "Commit",
            new NodeEnvelopeGraphEdit(nodes, 2, 2, SelectedNodeIndex: 1));
        Assert.That(journal.Select(e => e.Id), Is.EqualTo(new[] { first.Id, second.Id, first.Id }));
        Assert.That(journal.All(e => e.After == e.Before + 1), Is.True);
        Assert.That(first.Vmin, Is.EqualTo(-3));
        Assert.That(second.Vmax, Is.EqualTo(4));
        Assert.That(first.Nodes[1].Value, Is.EqualTo(2));
        Assert.That((object)a, Is.Not.InstanceOf<IEditorHistoryCommands>());
        Assert.That((object)b, Is.Not.InstanceOf<IEditorHistoryCommands>());
    }

    private static T Field<T>(object owner, string name)
        => (T)owner.GetType().GetField(name, Flags)!.GetValue(owner)!;

    private static void Invoke(object target, string method, params object[] args)
        => target.GetType().GetMethod(method, Flags)!.Invoke(target, args);
}

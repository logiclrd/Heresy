using System;
using System.Linq;
using System.Reflection;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;

using Heresy.Core.Envelopes;
using Heresy.Core.FmSynthesis;
using Heresy.UserInterface;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.EnvelopeEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class FmSynthEmbeddedEnvelopeHistoryTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object owner, string name)
        => (T)owner.GetType().GetField(name, Flags)!.GetValue(owner)!;
    private static void Call(object owner, string name, params object[] args)
        => owner.GetType().GetMethod(name, Flags)!.Invoke(owner, args);

    [AvaloniaTest]
    public void EmbeddedFieldsShareMainWindowCursorAcrossGraphAndInspectorReconstruction()
    {
        MainWindow window = new() { Width = 1500, Height = 1000 };
        DocumentWorkspace work = Field<DocumentWorkspace>(window, "_workspace");
        window.Show();
        try
        {
            var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Synth");
            var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Shared");
            int envNode = FmSynthDocumentEditor.AddEnvelopeNode(work, synth, envelope.Id, 300, 80);
            Call(window, "RefreshDocumentView", "Created", null!);
            typeof(MainWindow).GetMethods(Flags).Single(method =>
                method.Name == "ShowFmSynthEditor" && method.GetParameters().Length == 2)
                .Invoke(window, [synth, null]);
            window.UpdateLayout();
            var editor = (FmSynthEditorControl)Field<ContentControl>(window, "_mainContent").Content!;
            var undo = Field<MenuItem>(window, "_undoSongMenuItem");
            var redo = Field<MenuItem>(window, "_redoSongMenuItem");
            StackPanel Inspector() => Field<StackPanel>(editor, "_inspector");
            TextBox Constant() => Inspector().Children.OfType<TextBox>().Single();
            NodeEnvelopeEditorControl Child() => Inspector().Children.OfType<NodeEnvelopeEditorControl>().Single();
            TextBox Min() => Field<TextBox>(Child(), "_vmin");
            TextBox Max() => Field<TextBox>(Child(), "_vmax");
            void Press(Key key, RawInputModifiers mods, PhysicalKey physical, string? text)
            {
                window.KeyPress(key, mods, physical, text);
                window.KeyRelease(key, mods, physical, text);
                window.UpdateLayout();
            }
            void Undo() => Press(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            Assert.That(undo.IsEnabled, Is.False);
            Assert.That(Constant().Focus(), Is.True);
            Constant().Text = "7";
            Press(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            Call(editor, "SelectNode", envNode);
            window.UpdateLayout();
            double originalMin = envelope.Vmin;
            Assert.That(Min().Focus(), Is.True);
            Min().Text = "-12";
            Assert.That(Max().Focus(), Is.True);
            Assert.That(envelope.Vmin, Is.EqualTo(-12));
            Call(editor, "SelectNode", 0);
            window.UpdateLayout();
            Assert.That(Constant().Focus(), Is.True);
            Constant().Text = "9";
            Press(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            uint audio = work.Document.AudioRevision;
            Undo();
            Assert.That(((FmConstantNode)synth.Graph.Nodes[0]).Value, Is.EqualTo(7));
            Undo();
            Assert.That(envelope.Vmin, Is.EqualTo(originalMin));
            Assert.That(Min().IsFocused, Is.True);
            Assert.That(Min().CaretIndex, Is.EqualTo(Min().Text!.Length));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(audio + 1));
            Undo();
            Assert.That(((FmConstantNode)synth.Graph.Nodes[0]).Value, Is.Zero);
            Assert.That(undo.IsEnabled, Is.False);
            redo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            window.UpdateLayout();
            Press(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
            Assert.That(envelope.Vmin, Is.EqualTo(-12));
            Assert.That(Min().IsFocused, Is.True);
            Min().Text = "bad";
            Min().CaretIndex = 1;
            uint beforeBad = work.Document.DocumentRevision;
            Undo();
            Assert.That(envelope.Vmin, Is.EqualTo(-12));
            Assert.That(Min().Text, Is.EqualTo("-12"));
            Assert.That(Min().IsFocused, Is.True);
            Assert.That(Min().CaretIndex, Is.EqualTo(Min().Text!.Length));
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(beforeBad));
            Assert.That(redo.IsEnabled, Is.True);
            Press(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
            Assert.That(((FmConstantNode)synth.Graph.Nodes[0]).Value, Is.EqualTo(9));
            Assert.That(work.Document.Objects[envelope.Id], Is.SameAs(envelope));
        }
        finally { work.New(); window.Close(); }
    }

    [AvaloniaTest]
    public void RecoveredRangePairIsOneSynthHistoryStep()
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Synth");
        var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Shared");
        FmSynthDocumentEditor.UpdateNode(work, synth, new FmEnvelopeNode(0, envelope.Id));
        var editor = new FmSynthEditorControl(work, synth, () => { }, _ => { });
        var window = new Window { Width = 1500, Height = 1000, Content = editor };
        window.Show();
        try
        {
            window.UpdateLayout();
            NodeEnvelopeEditorControl Child() => Field<StackPanel>(editor, "_inspector")
                .Children.OfType<NodeEnvelopeEditorControl>().Single();
            TextBox Min() => Field<TextBox>(Child(), "_vmin");
            TextBox Max() => Field<TextBox>(Child(), "_vmax");
            uint audio = work.Document.AudioRevision;
            uint revision = work.Document.DocumentRevision;
            Assert.That(Min().Focus(), Is.True);
            Min().Text = "1";
            Assert.That(Max().Focus(), Is.True);
            Assert.That(envelope.Vmin, Is.Zero);
            Assert.That(envelope.Vmax, Is.EqualTo(1));
            Assert.That(Min().Text, Is.EqualTo("1"));
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
            Max().Text = "2";
            Assert.That(Min().Focus(), Is.True);
            Assert.That(envelope.Vmin, Is.EqualTo(1));
            Assert.That(envelope.Vmax, Is.EqualTo(2));
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision + 1));
            editor.ReplayHistory(false);
            Assert.That(envelope.Vmin, Is.Zero);
            Assert.That(envelope.Vmax, Is.EqualTo(1));
            Assert.That(editor.CanUndo, Is.False);
            editor.ReplayHistory(true);
            Assert.That(envelope.Vmin, Is.EqualTo(1));
            Assert.That(envelope.Vmax, Is.EqualTo(2));
            Assert.That(editor.CanRedo, Is.False);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(audio));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void EmbeddedKeyboardNudgesPublishLiveAndUndoAsOneGesture()
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Synth");
        var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Shared");
        FmSynthDocumentEditor.UpdateNode(work, synth, new FmEnvelopeNode(0, envelope.Id));
        int publications = 0;
        var editor = new FmSynthEditorControl(work, synth, () => { }, _ => { },
            publishSynthEditAsync: () =>
            {
                ++publications;
                return System.Threading.Tasks.Task.CompletedTask;
            });
        Window window = new() { Width = 1500, Height = 1000, Content = editor };
        window.Show();
        try
        {
            window.UpdateLayout();
            NodeEnvelopeEditorControl Child() => Field<StackPanel>(editor, "_inspector")
                .Children.OfType<NodeEnvelopeEditorControl>().Single();
            Control Surface() => Field<Control>(Field<NodeEnvelopeGraphControl>(Child(), "_graph"), "_surface");
            var surface = Surface();
            surface.GetType().GetMethod("Select")!.Invoke(surface, [2]);
            Assert.That(surface.Focus(), Is.True);
            var original = envelope.Nodes.ToArray();
            uint audio = work.Document.AudioRevision;
            void Down() => window.KeyPress(Key.Down, RawInputModifiers.Alt, PhysicalKey.ArrowDown, null);
            void Up() => window.KeyRelease(Key.Down, RawInputModifiers.Alt, PhysicalKey.ArrowDown, null);
            for (int i = 0; i < 5; i++) Down();
            var first = envelope.Nodes.ToArray();
            Assert.That(first[2].Value, Is.LessThan(original[2].Value));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(audio + 5));
            Up();
            Down(); Down(); Up();
            var second = envelope.Nodes.ToArray();
            Assert.That(second[2].Value, Is.LessThan(first[2].Value));
            editor.ReplayHistory(false);
            window.UpdateLayout();
            Assert.That(envelope.Nodes, Is.EqualTo(first));
            Assert.That(Surface().IsFocused, Is.True);
            editor.ReplayHistory(false);
            window.UpdateLayout();
            Assert.That(envelope.Nodes, Is.EqualTo(original));
            Assert.That(editor.CanUndo, Is.False);
            editor.ReplayHistory(true);
            Assert.That(envelope.Nodes, Is.EqualTo(first));
            editor.ReplayHistory(true);
            Assert.That(envelope.Nodes, Is.EqualTo(second));
            Assert.That(publications, Is.EqualTo(11));
        }
        finally { window.Close(); }
    }
}

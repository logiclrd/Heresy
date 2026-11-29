using System;
using System.Linq;
using System.Reflection;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;

using Heresy.Core.FmSynthesis;
using Heresy.UserInterface;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class FmSynthEditorHistoryTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object owner, string name)
        => (T)owner.GetType().GetField(name, Flags)!.GetValue(owner)!;
    private static void Call(object owner, string name, params object[] args)
        => owner.GetType().GetMethod(name, Flags)!.Invoke(owner, args);

    [AvaloniaTest]
    public void MainWindowRoutesParameterHistoryAndPendingDraftWithoutFallingThrough()
    {
        MainWindow window = new() { Width = 1500, Height = 900 };
        DocumentWorkspace work = Field<DocumentWorkspace>(window, "_workspace");
        window.Show();
        try
        {
            var synth = FmSynthDocumentEditor.CreateFmSynth(work, "History");
            typeof(MainWindow).GetMethod("RefreshDocumentView", Flags)!.Invoke(window, ["Created", null]);
            typeof(MainWindow).GetMethods(Flags).Single(method =>
                method.Name == "ShowFmSynthEditor" && method.GetParameters().Length == 2)
                .Invoke(window, [synth, null]);
            window.UpdateLayout();
            var editor = (FmSynthEditorControl)Field<ContentControl>(window, "_mainContent").Content!;
            var undo = Field<MenuItem>(window, "_undoSongMenuItem");
            var redo = Field<MenuItem>(window, "_redoSongMenuItem");
            TextBox Value() => Field<StackPanel>(editor, "_inspector").Children.OfType<TextBox>().Single();
            double Current() => ((FmConstantNode)synth.Graph.Nodes.Single()).Value;
            void Press(Key key, RawInputModifiers modifiers, PhysicalKey physical, string text)
            {
                window.KeyPress(key, modifiers, physical, text);
                window.KeyRelease(key, modifiers, physical, text);
                window.UpdateLayout();
            }
            Assert.That(undo.IsEnabled, Is.False);
            Assert.That(Value().Focus(), Is.True);
            uint revision = work.Document.AudioRevision;
            Value().Text = "1234";
            Press(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            Assert.That(Current(), Is.EqualTo(1234));
            Assert.That(undo.IsEnabled, Is.True);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 1));
            Press(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            Assert.That(Current(), Is.Zero);
            Assert.That(undo.IsEnabled, Is.False);
            Assert.That(redo.IsEnabled, Is.True);
            Press(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            Assert.That(work.Document.Objects[synth.Id], Is.SameAs(synth));
            redo.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            window.UpdateLayout();
            Assert.That(Current(), Is.EqualTo(1234));
            Assert.That(Value().Focus(), Is.True);
            Value().Text = "bad";
            Value().CaretIndex = 1;
            uint beforeBad = work.Document.AudioRevision;
            Press(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            Assert.That(Current(), Is.EqualTo(1234));
            Assert.That(Value().Text, Is.EqualTo("1234"));
            Assert.That(Value().CaretIndex, Is.EqualTo(4));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(beforeBad));
            Value().Text = "56";
            Press(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            Assert.That(Current(), Is.EqualTo(1234), "pending valid edit is committed and undone in one chord");
            Assert.That(Value().Text, Is.EqualTo("1234"));
            Assert.That(redo.IsEnabled, Is.True);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(beforeBad + 2));
            Press(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
            Assert.That(Current(), Is.EqualTo(56));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void GraphOperationsReplayTopologyLayoutAndRedoWithoutReplacingSynth()
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Graph");
        var editor = new FmSynthEditorControl(work, synth, () => { }, _ => { });
        Call(editor, "AddConstant");
        int constant = synth.Graph.Nodes.Last().Id;
        Call(editor, "AddOperator");
        int op = synth.Graph.Nodes.Last().Id;
        Call(editor, "ConnectNodes", 0, op, 0);
        Call(editor, "MoveNode", constant, -80.0, 150.0);
        var moved = synth.NodePositions.Single(p => p.NodeId == constant);
        uint audio = work.Document.AudioRevision;
        editor.ReplayHistory(false);
        Assert.That(synth.NodePositions.Single(p => p.NodeId == constant), Is.Not.EqualTo(moved));
        Assert.That(work.Document.AudioRevision, Is.EqualTo(audio));
        editor.ReplayHistory(false);
        Assert.That(((FmOperatorNode)synth.Graph.Nodes.Last()).InputNodeIds, Is.EqualTo(new[] {constant}));
        editor.ReplayHistory(false);
        Assert.That(synth.Graph.Nodes.Any(n => n.Id == op), Is.False);
        editor.ReplayHistory(false);
        Assert.That(synth.Graph.Nodes, Has.Count.EqualTo(1));
        Assert.That(editor.CanUndo, Is.False);
        Assert.That(editor.CanRedo, Is.True);
        for (int i = 0; i < 4; ++i) editor.ReplayHistory(true);
        Assert.That(synth.NodePositions.Single(p => p.NodeId == constant), Is.EqualTo(moved));
        Assert.That(((FmOperatorNode)synth.Graph.Nodes.Last()).InputNodeIds, Is.EqualTo(new[] {0}));
        Assert.That(editor.CanRedo, Is.False);
        Call(editor, "SelectNode", constant);
        Call(editor, "RemoveNode", constant);
        Assert.That(synth.Graph.Nodes.Any(n => n.Id == constant), Is.False);
        editor.ReplayHistory(false);
        Assert.That(synth.Graph.Nodes.Any(n => n.Id == constant), Is.True);
        Assert.That(work.Document.Objects[synth.Id], Is.SameAs(synth));
    }

    [AvaloniaTest]
    public void ExternalRevisionRefusesReplayButNewOwnedEditCanStartFreshHistory()
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Graph");
        var editor = new FmSynthEditorControl(work, synth, () => { }, _ => { });
        Call(editor, "AddConstant");
        var other = FmSynthDocumentEditor.CreateFmSynth(work, "Other");
        uint revision = work.Document.DocumentRevision;
        editor.ReplayHistory(false);
        Assert.That(synth.Graph.Nodes, Has.Count.EqualTo(2));
        Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
        Assert.That(Field<TextBlock>(editor, "_message").Text, Does.Contain("outside this Synth history"));
        Call(editor, "AddNoise");
        Assert.That(Field<TextBlock>(editor, "_message").Text, Does.Contain("invalidated"));
        editor.ReplayHistory(false);
        Assert.That(synth.Graph.Nodes, Has.Count.EqualTo(2));
        Assert.That(work.Document.Objects[other.Id], Is.SameAs(other));
        Assert.That(editor.CanUndo, Is.False);
    }
}

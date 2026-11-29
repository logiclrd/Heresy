using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;

using Heresy.Core.FmSynthesis;
using Heresy.UserInterface;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class FmSynthEmbeddedScriptEnvelopeHistoryTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object owner, string name)
        => (T)owner.GetType().GetField(name, Flags)!.GetValue(owner)!;
    private static void Call(object owner, string name, params object[] args)
        => owner.GetType().GetMethod(name, Flags)!.Invoke(owner, args);

    [AvaloniaTest]
    public async Task GraphAndScriptDraftPromotionShareOneChronologyAcrossRebuilds()
    {
        MainWindow window = new() { Width = 1500, Height = 1000 };
        DocumentWorkspace work = Field<DocumentWorkspace>(window, "_workspace");
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Synth");
        var envelope = EnvelopeDocumentEditor.CreateScriptEnvelope(work, "Script", "1.0");
        int node = FmSynthDocumentEditor.AddEnvelopeNode(work, synth, envelope.Id, 300, 80);
        window.Show();
        try
        {
            Call(window, "RefreshDocumentView", "Created", null!);
            typeof(MainWindow).GetMethods(Flags).Single(method =>
                method.Name == "ShowFmSynthEditor" && method.GetParameters().Length == 2)
                .Invoke(window, [synth, null]);
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var editor = (FmSynthEditorControl)Field<ContentControl>(window, "_mainContent").Content!;
            var undo = Field<MenuItem>(window, "_undoSongMenuItem");
            StackPanel Inspector() => Field<StackPanel>(editor, "_inspector");
            TextBox Constant() => Inspector().Children.OfType<TextBox>().Single();
            ScriptEnvelopeEditorControl Child() => Inspector().Children.OfType<ScriptEnvelopeEditorControl>().Single();
            TextBox Source() => Field<TextBox>(Child(), "_source");
            void Press(Key key, RawInputModifiers mods, PhysicalKey physical, string text)
            {
                window.KeyPress(key, mods, physical, text);
                window.KeyRelease(key, mods, physical, text);
                window.UpdateLayout();
            }
            void Undo() => Press(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            void Redo() => Press(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
            Constant().Focus();
            Constant().Text = "7";
            Press(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            Call(editor, "SelectNode", node);
            window.UpdateLayout();
            Assert.That(Source().Focus(), Is.True);
            Source().CaretIndex = 3;
            Source().SelectionStart = 3;
            Source().SelectionEnd = 0;
            uint before = work.Document.AudioRevision;
            Source().SelectedText = "0.5";
            Source().Text = "0.25";
            Assert.That(envelope.Source, Is.EqualTo("1.0"));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(before));
            Assert.That(undo.IsEnabled, Is.True);
            Assert.That(Child().CanUndo, Is.False, "No independent local cursor");
            Assert.That(Child().TrySaveScriptSource(), Is.True);
            Call(editor, "SelectNode", 0);
            window.UpdateLayout();
            Constant().Focus();
            Constant().Text = "9";
            Press(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            Undo();
            Assert.That(((FmConstantNode)synth.Graph.Nodes[0]).Value, Is.EqualTo(7));
            Undo();
            Assert.That(envelope.Source, Is.EqualTo("1.0"));
            Assert.That(Source().Text, Is.EqualTo("0.25"));
            Assert.That(Child().HasUnsavedScriptSource, Is.True);
            Assert.That(Source().IsFocused, Is.True);
            uint draftRevision = work.Document.AudioRevision;
            Undo();
            Assert.That(Source().Text, Is.EqualTo("1.0"));
            Assert.That(Source().SelectionStart, Is.EqualTo(3));
            Assert.That(Source().SelectionEnd, Is.Zero);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(draftRevision));
            Undo();
            Assert.That(((FmConstantNode)synth.Graph.Nodes[0]).Value, Is.Zero);
            Assert.That(editor.CanUndo, Is.False);
            Redo(); Redo();
            Assert.That(Source().Text, Is.EqualTo("0.25"));
            Assert.That(envelope.Source, Is.EqualTo("1.0"));
            Redo();
            Assert.That(envelope.Source, Is.EqualTo("0.25"));
            Redo();
            Assert.That(((FmConstantNode)synth.Graph.Nodes[0]).Value, Is.EqualTo(9));
            Assert.That(work.Document.Objects[envelope.Id], Is.SameAs(envelope));
        }
        finally { work.New(); window.Close(); }
    }

    [AvaloniaTest]
    public async Task CombinedApplyAndInvalidDraftUseSynthCursorWithoutPrompt()
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Synth");
        var envelope = EnvelopeDocumentEditor.CreateScriptEnvelope(work, "Shared", "1.0");
        FmSynthDocumentEditor.UpdateNode(work, synth, new FmEnvelopeNode(0, envelope.Id));
        var editor = new FmSynthEditorControl(work, synth, () => { }, _ => { });
        Window window = new() { Content = editor, Width = 1500, Height = 1000 };
        window.Show();
        try
        {
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            ScriptEnvelopeEditorControl Child() => Field<StackPanel>(editor, "_inspector")
                .Children.OfType<ScriptEnvelopeEditorControl>().Single();
            TextBox Source() => Field<TextBox>(Child(), "_source");
            TextBox Release() => Field<TextBox>(Child(), "_release");
            Source().Text = "0.5";
            Release().Text = "0.25";
            Call(Child(), "Apply");
            Assert.That(envelope.Source, Is.EqualTo("0.5"));
            Assert.That(envelope.ReleaseDuration, Is.EqualTo(TimeSpan.FromSeconds(0.25)));
            uint revision = work.Document.AudioRevision;
            editor.ReplayHistory(false);
            Assert.That(envelope.Source, Is.EqualTo("1.0"));
            Assert.That(envelope.ReleaseDuration, Is.Null);
            Assert.That(Source().Text, Is.EqualTo("0.5"));
            Assert.That(Release().IsFocused, Is.True);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 1));
            editor.ReplayHistory(true);
            Assert.That(envelope.Source, Is.EqualTo("0.5"));
            Assert.That(envelope.ReleaseDuration, Is.EqualTo(TimeSpan.FromSeconds(0.25)));
            Release().Text = "-1";
            Call(Child(), "Apply");
            editor.ReplayHistory(false);
            Assert.That(Release().Text, Is.EqualTo("0.25"));
            Assert.That(Release().CaretIndex, Is.EqualTo(4));
            Assert.That(envelope.Source, Is.EqualTo("0.5"));
            Source().Text = "invalidFunction()";
            Assert.That(Child().TrySaveScriptSource(), Is.False);
            editor.ReplayHistory(false);
            Assert.That(Source().Text, Is.EqualTo("0.5"));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 2));
        }
        finally { window.Close(); }
    }
}

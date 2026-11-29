using System;
using System.Reflection;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;

using Heresy.UserInterface;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class ScriptEnvelopeHistoryTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object target, string name)
        => (T)target.GetType().GetField(name, Flags)!.GetValue(target)!;
    private static void Apply(ScriptEnvelopeEditorControl editor)
        => typeof(ScriptEnvelopeEditorControl).GetMethod("Apply", Flags)!.Invoke(editor, null);
    private static void Undo(Window window)
    {
        window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
        window.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
    }

    [AvaloniaTest]
    public async Task SourceSelectionPromotionAndValidationAreIndependent()
    {
        MainWindow window = new();
        var workspace = Field<DocumentWorkspace>(window, "_workspace");
        var envelope = EnvelopeDocumentEditor.CreateScriptEnvelope(workspace, "Envelope", "1.0");
        var editor = new ScriptEnvelopeEditorControl(workspace, envelope, () => { }, _ => { });
        window.Show();
        try
        {
            var transition = typeof(MainWindow).GetMethod("TrySetEditorContent", Flags)!;
            Assert.That(transition.Invoke(window, new object?[] { editor, null }), Is.EqualTo(true));
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var source = Field<TextBox>(editor, "_source");
            var undo = Field<MenuItem>(window, "_undoSongMenuItem");
            var redo = Field<MenuItem>(window, "_redoSongMenuItem");
            Assert.That(source.Focus(), Is.True);
            source.CaretIndex = 3;
            source.SelectionStart = 3;
            source.SelectionEnd = 0;
            uint revision = workspace.Document.AudioRevision;
            source.SelectedText = "0.5";
            Assert.That(source.Text, Is.EqualTo("0.5"));
            Assert.That(envelope.Source, Is.EqualTo("1.0"));
            Assert.That(undo.IsEnabled, Is.True);
            Undo(window);
            Assert.That(source.Text, Is.EqualTo("1.0"));
            Assert.That(source.SelectionStart, Is.EqualTo(3));
            Assert.That(source.SelectionEnd, Is.Zero);
            Assert.That(source.CaretIndex, Is.EqualTo(3));
            Assert.That(undo.IsEnabled, Is.False);
            Assert.That(redo.IsEnabled, Is.True);
            editor.ReplayHistory(true);
            Assert.That(source.Text, Is.EqualTo("0.5"));
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
            var expressionLabel = Field<TextBlock>(editor, "_expressionLabel");
            Assert.That(expressionLabel.Text, Is.EqualTo("Expression*"));
            Assert.That(editor.TrySaveScriptSource(), Is.True);
            Assert.That(envelope.Source, Is.EqualTo("0.5"));
            Assert.That(expressionLabel.Text, Is.EqualTo("Expression"));
            Undo(window);
            Assert.That(expressionLabel.Text, Is.EqualTo("Expression*"));
            Assert.That(envelope.Source, Is.EqualTo("1.0"));
            Assert.That(source.Text, Is.EqualTo("0.5"));
            Assert.That(editor.HasUnsavedScriptSource, Is.True);
            editor.ReplayHistory(true);
            Assert.That(envelope.Source, Is.EqualTo("0.5"));
            Assert.That(expressionLabel.Text, Is.EqualTo("Expression"));
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 3));
            source.Text = "notAValidEnvelopeFunction()";
            Assert.That(editor.TrySaveScriptSource(), Is.False);
            Assert.That(envelope.Source, Is.EqualTo("0.5"));
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 3));
            Undo(window);
            Assert.That(source.Text, Is.EqualTo("0.5"));
            Assert.That(editor.HasUnsavedScriptSource, Is.False);
            Assert.That(editor.CanRedo, Is.True);
        }
        finally { workspace.New(); window.Close(); }
    }

    [AvaloniaTest]
    public async Task ReleaseApplyIsAtomicAndDraftRollbackDoesNotApplySource()
    {
        var workspace = new DocumentWorkspace();
        var envelope = EnvelopeDocumentEditor.CreateScriptEnvelope(workspace, "Envelope", "1.0");
        var editor = new ScriptEnvelopeEditorControl(workspace, envelope, () => { }, _ => { });
        Window window = new() { Content = editor, Width = 1200, Height = 900 };
        window.Show();
        try
        {
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var source = Field<TextBox>(editor, "_source");
            var release = Field<TextBox>(editor, "_release");
            uint revision = workspace.Document.AudioRevision;
            source.Text = "0.25";
            release.Text = "0.5";
            Apply(editor);
            Assert.That(envelope.Source, Is.EqualTo("0.25"));
            Assert.That(envelope.ReleaseDuration, Is.EqualTo(TimeSpan.FromSeconds(0.5)));
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 1));
            editor.ReplayHistory(false);
            Assert.That(envelope.Source, Is.EqualTo("1.0"));
            Assert.That(envelope.ReleaseDuration, Is.Null);
            Assert.That(release.Text, Is.Empty);
            Assert.That(source.Text, Is.EqualTo("0.25"));
            editor.ReplayHistory(true);
            Assert.That(envelope.Source, Is.EqualTo("0.25"));
            Assert.That(envelope.ReleaseDuration, Is.EqualTo(TimeSpan.FromSeconds(0.5)));
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 3));
            release.Text = "-1";
            Apply(editor);
            Assert.That(envelope.ReleaseDuration, Is.EqualTo(TimeSpan.FromSeconds(0.5)));
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 3));
            editor.ReplayHistory(false);
            Assert.That(release.Text, Is.EqualTo("0.5"));
            Assert.That(release.CaretIndex, Is.EqualTo(3));
            Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 3));
            source.Text = "0.75";
            release.Text = "2";
            Assert.That(editor.TrySaveScriptSource(), Is.True);
            Assert.That(envelope.Source, Is.EqualTo("0.75"));
            Assert.That(envelope.ReleaseDuration, Is.EqualTo(TimeSpan.FromSeconds(2)));
            Assert.That(release.Text, Is.EqualTo("2"));
            Assert.That(editor.HasUnsavedScriptSource, Is.False);
            editor.ReplayHistory(false);
            Assert.That(envelope.Source, Is.EqualTo("0.25"));
            Assert.That(envelope.ReleaseDuration, Is.EqualTo(TimeSpan.FromSeconds(0.5)));
            Assert.That(source.Text, Is.EqualTo("0.75"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task CutAndPasteSplitTypingAndHostedEditorHasNoIndependentHistory()
    {
        var workspace = new DocumentWorkspace();
        var envelope = EnvelopeDocumentEditor.CreateScriptEnvelope(workspace, "Envelope", "1.0");
        var editor = new ScriptEnvelopeEditorControl(workspace, envelope, () => { }, _ => { });
        Window window = new() { Content = editor, Width = 1200, Height = 900 };
        window.Show();
        try
        {
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var source = Field<TextBox>(editor, "_source");
            source.Focus();
            source.Text = "1.0 + 2.0";
            source.SelectionStart = 3;
            source.SelectionEnd = 9;
            source.Cut();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(source.Text, Is.EqualTo("1.0"));
            source.Text = "1.0 + 3.0";
            editor.ReplayHistory(false);
            Assert.That(source.Text, Is.EqualTo("1.0"));
            editor.ReplayHistory(false);
            Assert.That(source.Text, Is.EqualTo("1.0 + 2.0"));
            editor.ReplayHistory(false);
            Assert.That(source.Text, Is.EqualTo("1.0"));
            Assert.That(editor.CanUndo, Is.False);
            source.CaretIndex = 3;
            await window.Clipboard!.SetTextAsync(" + 4.0");
            source.Paste();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(source.Text, Is.EqualTo("1.0 + 4.0"));
            source.Text = "1.0 + 4.0 + 5.0";
            editor.ReplayHistory(false);
            Assert.That(source.Text, Is.EqualTo("1.0 + 4.0"));
            editor.ReplayHistory(false);
            Assert.That(source.Text, Is.EqualTo("1.0"));
            Assert.That(editor.CanUndo, Is.False);
            Assert.That(envelope.Source, Is.EqualTo("1.0"));
        }
        finally { window.Close(); }
        var hosted = new ScriptEnvelopeEditorControl(workspace, envelope, () => { }, _ => { },
            enableLocalHistory: false);
        var hostedSource = Field<TextBox>(hosted, "_source");
        hostedSource.Text = "0.5";
        Assert.That(hosted.CanUndo, Is.False);
        Assert.That(hostedSource.IsUndoEnabled, Is.True);
        Assert.That(hosted.TrySaveScriptSource(), Is.True);
        Assert.That(envelope.Source, Is.EqualTo("0.5"));
    }
}

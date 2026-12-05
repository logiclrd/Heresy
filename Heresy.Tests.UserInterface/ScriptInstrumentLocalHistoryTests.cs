using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Heresy.Core.Instruments;
using Heresy.UserInterface;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class ScriptInstrumentLocalHistoryTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object owner, string name)
        => (T)owner.GetType().GetField(name, Flags)!.GetValue(owner)!;
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static void Undo(Window window)
    {
        window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
        window.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
    }

    [AvaloniaTest]
    public async Task ThreeExpressionFieldsAndPromotionGroupsShareWindowCursor()
    {
        MainWindow window = new();
        var work = Field<DocumentWorkspace>(window, "_workspace");
        var instrument = ScriptInstrumentDocumentEditor.Create(work, "Script", "-1");
        var editor = new ScriptInstrumentEditorControl(work, instrument, () => { }, _ => { });
        window.Show();
        try
        {
            Assert.That(typeof(MainWindow).GetMethod("TrySetEditorContent", Flags)!
                .Invoke(window, new object?[] { editor, null }), Is.EqualTo(true));
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var selector = Field<TextBox>(editor, "_expression");
            var pitch = Field<TextBox>(editor, "_pitchExpression");
            var nna = Field<TextBox>(editor, "_nnaExpression");
            var undo = Field<MenuItem>(window, "_undoSongMenuItem");
            Assert.That(selector.Focus(), Is.True);
            selector.CaretIndex = 2;
            selector.SelectionStart = 2;
            selector.SelectionEnd = 0;
            uint revision = work.Document.AudioRevision;
            selector.SelectedText = "0";
            pitch.Focus();
            pitch.Text = "2.0";
            nna.Focus();
            nna.Text = "InstrumentNnaAction.Continue";
            Assert.That(undo.IsEnabled, Is.True);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision));
            Click(Field<Button>(editor, "_saveExpressions"));
            Assert.That(instrument.Source, Is.EqualTo("0"));
            Assert.That(instrument.PitchExpression, Is.EqualTo("2.0"));
            Assert.That(instrument.NnaExpression, Is.EqualTo("InstrumentNnaAction.Inherit"));
            Click(Field<Button>(editor, "_saveNnaExpression"));
            Assert.That(instrument.NnaExpression, Is.EqualTo("InstrumentNnaAction.Continue"));
            Undo(window);
            Assert.That(instrument.NnaExpression, Is.EqualTo("InstrumentNnaAction.Inherit"));
            Assert.That(nna.Text, Is.EqualTo("InstrumentNnaAction.Continue"));
            Undo(window);
            Assert.That(instrument.Source, Is.EqualTo("-1"));
            Assert.That(pitch.Text, Is.EqualTo("2.0"));
            Undo(window);
            Assert.That(nna.Text, Is.EqualTo("InstrumentNnaAction.Inherit"));
            Undo(window);
            Assert.That(pitch.Text, Is.EqualTo("1.0"));
            Undo(window);
            Assert.That(selector.Text, Is.EqualTo("-1"));
            Assert.That(selector.SelectionStart, Is.EqualTo(2));
            Assert.That(selector.SelectionEnd, Is.Zero);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 4));
            Assert.That(undo.IsEnabled, Is.False);
            for (int i = 0; i < 5; i++) editor.ReplayHistory(true);
            Assert.That(instrument.Source, Is.EqualTo("0"));
            Assert.That(instrument.NnaExpression, Is.EqualTo("InstrumentNnaAction.Continue"));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 6));
            pitch.Text = "invalidFunction()";
            Assert.That(editor.TrySaveScriptSource(), Is.False);
            Undo(window);
            Assert.That(pitch.Text, Is.EqualTo("2.0"));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 6));
        }
        finally { work.New(); window.Close(); }
    }

    [AvaloniaTest]
    public async Task ToneOperationsAndFadeShareCursorAndDraftRollbackIsNotACommit()
    {
        DocumentWorkspace work = new();
        var instrument = ScriptInstrumentDocumentEditor.Create(work, "Script");
        FmSynthDocumentEditor.CreateFmSynth(work, "A");
        var editor = new ScriptInstrumentEditorControl(work, instrument, () => { }, _ => { });
        Window window = new() { Content = editor, Width = 1500, Height = 1400 };
        window.Show();
        try
        {
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Button Button(string caption) => editor.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, caption));
            var selector = Field<TextBox>(editor, "_expression");
            var fade = Field<TextBox>(editor, "_nnaFadeMilliseconds");
            var ratio = Field<TextBox>(editor, "_ratio");
            var rows = Field<ListBox>(editor, "_tones");
            var sound = Field<ComboBox>(editor, "_sound");
            sound.SelectedItem = sound.Items!.Cast<object>().First(x => x.ToString()!.StartsWith("A [", StringComparison.Ordinal));
            uint revision = work.Document.AudioRevision;
            Click(Button("Add tone"));
            Assert.That(instrument.ToneSpecifications.Count, Is.EqualTo(1));
            Assert.That(rows.SelectedIndex, Is.Zero);
            selector.Text = "0";
            Assert.That(fade.Focus(), Is.True);
            fade.Text = "250";
            Assert.That(instrument.NnaFadeDuration, Is.EqualTo(TimeSpan.FromMilliseconds(100)));
            Assert.That(ratio.Focus(), Is.True);
            Assert.That(instrument.Source, Is.EqualTo("-1"));
            Assert.That(instrument.NnaFadeDuration, Is.EqualTo(TimeSpan.FromMilliseconds(250)));
            ratio.Text = "1.5";
            Click(Button("Update selected"));
            Assert.That(instrument.ToneSpecifications[0].PitchMultiplier, Is.EqualTo(1.5));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 3));
            ratio.Text = "bad";
            ratio.Focus();
            editor.ReplayHistory(false);
            Assert.That(ratio.Text, Is.EqualTo("1.5"));
            Assert.That(ratio.CaretIndex, Is.EqualTo(3));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 3));
            editor.ReplayHistory(false);
            Assert.That(instrument.ToneSpecifications[0].PitchMultiplier, Is.EqualTo(1.0));
            Assert.That(ratio.IsFocused, Is.True);
            Assert.That(ratio.CaretIndex, Is.EqualTo(ratio.Text!.Length));
            editor.ReplayHistory(false);
            Assert.That(instrument.NnaFadeDuration, Is.EqualTo(TimeSpan.FromMilliseconds(100)));
            Assert.That(selector.Text, Is.EqualTo("0"));
            editor.ReplayHistory(false);
            Assert.That(selector.Text, Is.EqualTo("-1"));
            editor.ReplayHistory(false);
            Assert.That(instrument.ToneSpecifications, Is.Empty);
            Assert.That(editor.CanUndo, Is.False);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 6));
            for (int i = 0; i < 4; i++) editor.ReplayHistory(true);
            Assert.That(instrument.ToneSpecifications[0].PitchMultiplier, Is.EqualTo(1.5));
            Assert.That(instrument.NnaFadeDuration, Is.EqualTo(TimeSpan.FromMilliseconds(250)));
            Click(Button("Remove selected"));
            Assert.That(instrument.ToneSpecifications, Is.Empty);
            editor.ReplayHistory(false);
            Assert.That(instrument.ToneSpecifications[0].PitchMultiplier, Is.EqualTo(1.5));
            Assert.That(rows.SelectedIndex, Is.Zero);
            editor.DiscardUnsavedScriptSource();
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task ClipboardOperationsAreDiscreteInDifferentExpressionFields()
    {
        DocumentWorkspace work = new();
        var instrument = ScriptInstrumentDocumentEditor.Create(work, "Script");
        var editor = new ScriptInstrumentEditorControl(work, instrument, () => { }, _ => { });
        Window window = new() { Content = editor, Width = 1200, Height = 900 };
        window.Show();
        try
        {
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var pitch = Field<TextBox>(editor, "_pitchExpression");
            pitch.Focus();
            pitch.Text = "1.0 + 2.0";
            pitch.SelectionStart = 3;
            pitch.SelectionEnd = 9;
            pitch.Cut();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(pitch.Text, Is.EqualTo("1.0"));
            pitch.Text = "1.0 + 3.0";
            editor.ReplayHistory(false);
            Assert.That(pitch.Text, Is.EqualTo("1.0"));
            editor.ReplayHistory(false);
            Assert.That(pitch.Text, Is.EqualTo("1.0 + 2.0"));
            editor.ReplayHistory(false);
            Assert.That(pitch.Text, Is.EqualTo("1.0"));
            Assert.That(editor.CanUndo, Is.False);
            var selector = Field<TextBox>(editor, "_expression");
            selector.Focus();
            selector.CaretIndex = 2;
            await window.Clipboard!.SetTextAsync(" + 1");
            selector.Paste();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.That(selector.Text, Is.EqualTo("-1 + 1"));
            selector.Text += " + 2";
            editor.ReplayHistory(false);
            Assert.That(selector.Text, Is.EqualTo("-1 + 1"));
            editor.ReplayHistory(false);
            Assert.That(selector.Text, Is.EqualTo("-1"));
            Assert.That(instrument.Source, Is.EqualTo("-1"));
        }
        finally { window.Close(); }
    }
}

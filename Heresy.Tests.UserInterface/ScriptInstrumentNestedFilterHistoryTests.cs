using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Heresy.Core.Filters;
using Heresy.UserInterface;
using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class ScriptInstrumentNestedFilterHistoryTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object owner, string name)
        => (T)owner.GetType().GetField(name, Flags)!.GetValue(owner)!;
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static void Cancel(InstrumentFilterDialog dialog)
        => typeof(InstrumentFilterDialog).GetMethod("Cancel", Flags)!.Invoke(dialog, null);
    private static double Cutoff(FilterInstance use)
        => use.GetStageParameters(1).GetParameter("CutoffHz").NumericValue;
    private static FilterInstanceEditorControl Child(InstrumentFilterDialog dialog)
        => Field<FilterInstanceEditorControl>(dialog, "_editor");
    private static TextBox Value(InstrumentFilterDialog dialog)
        => (TextBox)Field<Dictionary<string, Control>>(Child(dialog), "_editors")["CutoffHz"];
    private static void Set(InstrumentFilterDialog dialog, string value)
    {
        var child = Child(dialog);
        Field<Dictionary<string, CheckBox>>(child, "_overrideToggles")["CutoffHz"].IsChecked = true;
        Value(dialog).Text = value;
        Click(Field<Button>(child, "_apply"));
    }
    private static void Undo(InstrumentFilterDialog dialog)
    {
        dialog.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
        dialog.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
    }

    [AvaloniaTest]
    public async Task ExistingUseHasNestedHistoryAndOneParentAcceptance()
    {
        DocumentWorkspace work = new();
        var source = FmSynthDocumentEditor.CreateFmSynth(work, "Source");
        var instrument = ScriptInstrumentDocumentEditor.Create(work, "Script");
        var filter = FilterDocumentEditor.CreateFilter(work, "Shared");
        var use = new FilterInstance(filter);
        use.SetStageParameter(1, "CutoffHz", FilterParameterValue.FromNumber(1200));
        ScriptInstrumentDocumentEditor.AddTone(work, instrument, source.Id, filterConfiguration: use);
        ScriptInstrumentDocumentEditor.AddTone(work, instrument, source.Id, filterConfiguration: use);
        var other = instrument.ToneSpecifications[1];
        var editor = new ScriptInstrumentEditorControl(work, instrument, () => { }, _ => { });
        Window owner = new() { Content = editor, Width = 1500, Height = 1400 };
        InstrumentFilterDialog? dialog = null;
        owner.Show();
        async Task Drain() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        try
        {
            owner.UpdateLayout();
            await Drain();
            Field<ListBox>(editor, "_tones").SelectedIndex = 0;
            var sourceText = Field<TextBox>(editor, "_expression");
            var ratio = Field<TextBox>(editor, "_ratio");
            sourceText.Text = "0";
            double Current() => Cutoff(instrument.ToneSpecifications[0].FilterConfiguration!);
            async Task<InstrumentFilterDialog> Open()
            {
                Click(Field<Button>(editor, "_editFilter"));
                var active = Field<InstrumentFilterDialog?>(editor, "_activeFilterDialog")
                    ?? throw new InvalidOperationException("Expected nested dialog.");
                dialog = active;
                await Drain();
                active.UpdateLayout();
                return active;
            }
            async Task Close(InstrumentFilterDialog active, bool cancel = false)
            {
                if (cancel) Cancel(active); else active.Close();
                Assert.That(active.IsVisible, Is.False);
                dialog = null;
                await Drain();
                Assert.That(Field<InstrumentFilterDialog?>(editor, "_activeFilterDialog"), Is.Null);
            }
            uint revision = work.Document.AudioRevision;
            ratio.Text = "1.5"; // unrelated staged row field
            var active = await Open();
            Set(active, "2400");
            Set(active, "3600");
            Assert.That(Current(), Is.EqualTo(1200));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision));
            Assert.That(editor.CanUndo, Is.False, "Parent inactive while modal");
            Assert.That(Value(active).Focus(), Is.True);
            Value(active).Text = "bad";
            Undo(active);
            Assert.That(Value(active).Text, Is.EqualTo("3600"));
            Undo(active);
            Assert.That(Value(active).Text, Is.EqualTo("2400"));
            Field<MenuItem>(active, "_redo").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.That(Value(active).Text, Is.EqualTo("3600"));
            Value(active).Text = "bad";
            active.Close();
            Assert.That(active.IsVisible, Is.True);
            Assert.That(Current(), Is.EqualTo(1200));
            Value(active).Text = "3500";
            await Close(active);
            Assert.That(Current(), Is.EqualTo(3500));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 1));
            Assert.That(instrument.ToneSpecifications[1], Is.SameAs(other));
            Assert.That(instrument.ToneSpecifications[0].PitchMultiplier, Is.EqualTo(1));
            Assert.That(ratio.Text, Is.EqualTo("1.5"));
            Assert.That(instrument.Source, Is.EqualTo("-1"));
            Assert.That(sourceText.Text, Is.EqualTo("0"));
            editor.ReplayHistory(false); // staged ratio rollback only
            Assert.That(ratio.Text, Is.EqualTo("1"));
            Assert.That(Current(), Is.EqualTo(3500));
            editor.ReplayHistory(false);
            Assert.That(Current(), Is.EqualTo(1200));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 2));
            Assert.That(editor.CanRedo, Is.True);
            active = await Open();
            Set(active, "2200");
            await Close(active, cancel: true);
            Assert.That(editor.CanRedo, Is.True);
            active = await Open();
            Set(active, "2500");
            Undo(active);
            await Close(active);
            Assert.That(editor.CanRedo, Is.True);
            Assert.That(Current(), Is.EqualTo(1200));
            editor.ReplayHistory(true);
            Assert.That(Current(), Is.EqualTo(3500));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 3));
            editor.ReplayHistory(false);
            editor.ReplayHistory(false);
            Assert.That(sourceText.Text, Is.EqualTo("-1"));
            Assert.That(editor.CanUndo, Is.False);
        }
        finally
        {
            if (dialog?.IsVisible == true) Cancel(dialog);
            owner.Close();
        }
    }

    [AvaloniaTest]
    public async Task NewlySelectedFilterAcceptanceIsOneParentCheckpointAndStaleRowCannotPublish()
    {
        MainWindow owner = new() { Width = 1500, Height = 1400 };
        var work = Field<DocumentWorkspace>(owner, "_workspace");
        var source = FmSynthDocumentEditor.CreateFmSynth(work, "Source");
        var instrument = ScriptInstrumentDocumentEditor.Create(work, "Script");
        var filter = FilterDocumentEditor.CreateFilter(work, "Shared");
        ScriptInstrumentDocumentEditor.AddTone(work, instrument, source.Id);
        ScriptInstrumentDocumentEditor.AddTone(work, instrument, source.Id, 2, filterConfiguration: new FilterInstance(filter));
        var editor = new ScriptInstrumentEditorControl(work, instrument, () => { }, _ => { });
        InstrumentFilterDialog? dialog = null;
        owner.Show();
        async Task Drain() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        try
        {
            Assert.That(typeof(MainWindow).GetMethod("TrySetEditorContent", Flags)!
                .Invoke(owner, new object?[] { editor, null }), Is.EqualTo(true));
            owner.UpdateLayout();
            await Drain();
            var rows = Field<ListBox>(editor, "_tones");
            rows.SelectedIndex = 0;
            Field<ComboBox>(editor, "_filter").SelectedIndex = 1;
            uint revision = work.Document.AudioRevision;
            async Task<InstrumentFilterDialog> Open()
            {
                Click(Field<Button>(editor, "_editFilter"));
                var active = Field<InstrumentFilterDialog?>(editor, "_activeFilterDialog")
                    ?? throw new InvalidOperationException("Expected nested dialog.");
                dialog = active;
                await Drain();
                return active;
            }
            var active = await Open();
            Set(active, "2400");
            active.Close();
            Assert.That(active.IsVisible, Is.False);
            dialog = null;
            await Drain();
            Assert.That(Cutoff(instrument.ToneSpecifications[0].FilterConfiguration!), Is.EqualTo(2400));
            Assert.That(Cutoff(Field<FilterInstance>(editor, "_toneFilter")), Is.EqualTo(2400));
            Assert.That(rows.SelectedIndex, Is.Zero);
            Assert.That(rows.SelectedItem!.ToString(), Does.Contain($"Filter:{filter.Id.Value}"));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 1));
            Assert.That(Field<MenuItem>(owner, "_undoSongMenuItem").IsEnabled, Is.True);
            Click(editor.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Update selected")));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 1), "No extra Update is necessary.");
            owner.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            owner.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
            Assert.That(instrument.ToneSpecifications[0].FilterConfiguration, Is.Null);
            Assert.That(rows.SelectedIndex, Is.Zero);
            Assert.That(Field<MenuItem>(owner, "_undoSongMenuItem").IsEnabled, Is.False);
            Assert.That(Field<MenuItem>(owner, "_redoSongMenuItem").IsEnabled, Is.True);
            owner.KeyPress(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
            owner.KeyRelease(Key.Y, RawInputModifiers.Control, PhysicalKey.Y, "y");
            Assert.That(Cutoff(instrument.ToneSpecifications[0].FilterConfiguration!), Is.EqualTo(2400));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 3));

            active = await Open();
            Set(active, "3600");
            // Programmatically replace the captured row while the owner is
            // modal. A stale callback must not write to the shifted row.
            ScriptInstrumentDocumentEditor.RemoveTone(work, instrument, 0);
            uint externalRevision = work.Document.AudioRevision;
            var survivor = instrument.ToneSpecifications[0];
            active.Close();
            Assert.That(active.IsVisible, Is.True);
            Assert.That(instrument.ToneSpecifications[0], Is.SameAs(survivor));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(externalRevision));
            Cancel(active);
            dialog = null;
            await Drain();
        }
        finally
        {
            if (dialog?.IsVisible == true) Cancel(dialog);
            work.New();
            owner.Close();
        }
    }

    [AvaloniaTest]
    public async Task InsertionFormAndChangedSharedDefinitionRemainUnpublished()
    {
        DocumentWorkspace work = new();
        var source = FmSynthDocumentEditor.CreateFmSynth(work, "Source");
        var instrument = ScriptInstrumentDocumentEditor.Create(work, "Script");
        var filter = FilterDocumentEditor.CreateFilter(work, "Shared");
        var editor = new ScriptInstrumentEditorControl(work, instrument, () => { }, _ => { });
        Window owner = new() { Content = editor, Width = 1500, Height = 1400 };
        InstrumentFilterDialog? dialog = null;
        owner.Show();
        async Task Drain() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        try
        {
            owner.UpdateLayout();
            await Drain();
            var sound = Field<ComboBox>(editor, "_sound");
            sound.SelectedItem = sound.Items.Cast<object>().Single(x => x.ToString()!.StartsWith("Source [", StringComparison.Ordinal));
            Field<ComboBox>(editor, "_filter").SelectedIndex = 1;
            uint revision = work.Document.AudioRevision;
            async Task<InstrumentFilterDialog> Open()
            {
                Click(Field<Button>(editor, "_editFilter"));
                var active = Field<InstrumentFilterDialog?>(editor, "_activeFilterDialog")
                    ?? throw new InvalidOperationException("Expected nested dialog.");
                dialog = active;
                await Drain();
                return active;
            }
            var active = await Open();
            Set(active, "2400");
            active.Close();
            Assert.That(active.IsVisible, Is.False);
            dialog = null;
            await Drain();
            Assert.That(instrument.ToneSpecifications, Is.Empty);
            Assert.That(editor.CanUndo, Is.False);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision));
            Assert.That(Cutoff(Field<FilterInstance>(editor, "_toneFilter")), Is.EqualTo(2400));
            Click(editor.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Add tone")));
            Assert.That(Cutoff(instrument.ToneSpecifications[0].FilterConfiguration!), Is.EqualTo(2400));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(revision + 1));
            editor.ReplayHistory(false);
            Assert.That(instrument.ToneSpecifications, Is.Empty);
            editor.ReplayHistory(true);
            Assert.That(Cutoff(instrument.ToneSpecifications[0].FilterConfiguration!), Is.EqualTo(2400));

            active = await Open();
            Set(active, "3600");
            // Bypass the ordinary document mutation intentionally: the
            // dependency guard must also detect changed stage content.
            filter.RenameStage(1, "Changed_externally");
            uint externalRevision = work.Document.AudioRevision;
            active.Close();
            Assert.That(active.IsVisible, Is.True);
            Assert.That(Cutoff(instrument.ToneSpecifications[0].FilterConfiguration!), Is.EqualTo(2400));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(externalRevision));
            Cancel(active);
            dialog = null;
            await Drain();
        }
        finally
        {
            if (dialog?.IsVisible == true) Cancel(dialog);
            owner.Close();
        }
    }
}

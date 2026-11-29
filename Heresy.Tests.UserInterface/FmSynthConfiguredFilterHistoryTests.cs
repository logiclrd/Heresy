using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;

using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class FmSynthConfiguredFilterHistoryTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object owner, string field)
        => (T)owner.GetType().GetField(field, Flags)!.GetValue(owner)!;
    private static void Call(object owner, string method, params object[] args)
        => owner.GetType().GetMethod(method, Flags)!.Invoke(owner, args);

    [AvaloniaTest]
    public void BatchDraftsAndCommittedOverridesRestoreLogicalNodeStageAndField()
    {
        DocumentWorkspace work = new();
        var filter = FilterDocumentEditor.CreateFilter(work, "Shared");
        int stage = FilterDocumentEditor.AddStage(work, filter).StageId;
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Synth");
        int one = FmSynthDocumentEditor.AddFilterNode(work, synth, 100, 100);
        int two = FmSynthDocumentEditor.AddFilterNode(work, synth, 300, 100);
        FmSynthDocumentEditor.SetFilterConfiguration(work, synth, one, new FilterInstance(filter));
        FmSynthDocumentEditor.SetFilterConfiguration(work, synth, two, new FilterInstance(filter));
        var view = new FmSynthEditorControl(work, synth, () => { }, _ => { });
        Window window = new() { Width = 1500, Height = 1000, Content = view };
        window.Show();
        try
        {
            void Select(int id) { Call(view, "SelectNode", id); window.UpdateLayout(); }
            FilterInstanceEditorControl Use() => Field<StackPanel>(view, "_inspector")
                .Children.OfType<FilterInstanceEditorControl>().Single();
            CheckBox Batch() => Field<CheckBox>(Use(), "_batchChanges");
            CheckBox Toggle() => Field<Dictionary<string, CheckBox>>(Use(), "_overrideToggles")["CutoffHz"];
            TextBox Cutoff() => (TextBox)Field<Dictionary<string, Control>>(Use(), "_editors")["CutoffHz"];
            void Stage(int id)
            {
                var stages = Field<ListBox>(Use(), "_stages");
                stages.SelectedItem = stages.Items.OfType<ListBoxItem>().Single(item => Equals(item.Tag, id));
                window.UpdateLayout();
            }
            void Undo()
            {
                window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
                window.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
                window.UpdateLayout();
            }
            FilterInstance Configuration(int id) => ((FmFilterNode)synth.Graph.Nodes
                .Single(node => node.Id == id)).Configuration!;
            Select(one);
            Stage(stage);
            uint audio = work.Document.AudioRevision;
            Batch().IsChecked = true;
            Assert.That(work.Document.AudioRevision, Is.EqualTo(audio));
            Toggle().IsChecked = true;
            Assert.That(Cutoff().Focus(), Is.True);
            Cutoff().Text = "3700";
            uint revision = work.Document.DocumentRevision;
            Undo();
            Assert.That(Cutoff().Text, Is.EqualTo("1000"));
            Assert.That(Toggle().IsChecked, Is.True);
            Assert.That(Cutoff().CaretIndex, Is.EqualTo(Cutoff().Text!.Length));
            Undo();
            Assert.That(Toggle().IsChecked, Is.False);
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
            Assert.That(Batch().IsChecked, Is.True);

            Toggle().IsChecked = true;
            Cutoff().Text = "3700";
            Call(Use(), "ApplyDraft");
            Assert.That(Configuration(one).GetOverrides(stage)["CutoffHz"].NumericValue, Is.EqualTo(3700));
            Assert.That(Configuration(two).GetOverrides(stage), Is.Empty);
            Select(two);
            view.ReplayHistory(false);
            window.UpdateLayout();
            Assert.That(Field<int?>(view, "_selectedNodeId"), Is.EqualTo(one));
            Assert.That(Configuration(one).GetOverrides(stage), Is.Empty);
            Assert.That(((ListBoxItem)Field<ListBox>(Use(), "_stages").SelectedItem!).Tag, Is.EqualTo(stage));
            Assert.That(Toggle().IsFocused, Is.True);
            view.ReplayHistory(true);
            Assert.That(Configuration(one).GetOverrides(stage)["CutoffHz"].NumericValue, Is.EqualTo(3700));
            Assert.That(Toggle().IsFocused, Is.True);

            Cutoff().Text = "4200";
            Call(Use(), "ApplyDraft");
            view.ReplayHistory(false);
            Assert.That(Cutoff().Text, Is.EqualTo("3700"));
            Assert.That(Cutoff().IsFocused, Is.True);
            Assert.That(Cutoff().CaretIndex, Is.EqualTo(Cutoff().Text!.Length));
            view.ReplayHistory(false);
            view.ReplayHistory(false);
            Assert.That(Batch().IsChecked, Is.False);
            Assert.That(Batch().IsFocused, Is.True);
            Assert.That(view.CanUndo, Is.False);
            Assert.That(Configuration(one).GetOverrides(stage), Is.Empty);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void AutoCommitUndoAcceptsValidPendingInputAndDiscardsInvalidWithoutConsumingRedo()
    {
        DocumentWorkspace work = new();
        var filter = FilterDocumentEditor.CreateFilter(work, "Shared");
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Synth");
        int id = FmSynthDocumentEditor.AddFilterNode(work, synth, 100, 100);
        var config = new FilterInstance(filter);
        config.SetStageParameter(1, "CutoffHz", FilterParameterValue.FromNumber(2300));
        FmSynthDocumentEditor.SetFilterConfiguration(work, synth, id, config);
        var view = new FmSynthEditorControl(work, synth, () => { }, _ => { });
        Window window = new() { Width = 1500, Height = 1000, Content = view };
        window.Show();
        try
        {
            Call(view, "SelectNode", id);
            window.UpdateLayout();
            FilterInstanceEditorControl Use() => Field<StackPanel>(view, "_inspector")
                .Children.OfType<FilterInstanceEditorControl>().Single();
            TextBox Cutoff() => (TextBox)Field<Dictionary<string, Control>>(Use(), "_editors")["CutoffHz"];
            Assert.That(Cutoff().Focus(), Is.True);
            Cutoff().Text = "3100";
            uint audio = work.Document.AudioRevision;
            view.ReplayHistory(false);
            Assert.That(Cutoff().Text, Is.EqualTo("2300"));
            Assert.That(work.Document.AudioRevision, Is.EqualTo(audio + 2));
            Assert.That(view.CanUndo, Is.False);
            Assert.That(view.CanRedo, Is.True);
            Cutoff().Text = "invalid";
            uint revision = work.Document.DocumentRevision;
            view.ReplayHistory(false);
            Assert.That(Cutoff().Text, Is.EqualTo("2300"));
            Assert.That(Cutoff().IsFocused, Is.True);
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
            Assert.That(view.CanRedo, Is.True);
            view.ReplayHistory(true);
            Assert.That(Cutoff().Text, Is.EqualTo("3100"));
            Assert.That(Cutoff().IsFocused, Is.True);
            CheckBox Toggle() => Field<Dictionary<string, CheckBox>>(Use(), "_overrideToggles")["CutoffHz"];
            FilterInstance Current() => ((FmFilterNode)synth.Graph.Nodes.Single(n => n.Id == id)).Configuration!;
            uint beforeToggle = work.Document.AudioRevision;
            Assert.That(Toggle().Focus(), Is.True);
            Toggle().IsChecked = false;
            Assert.That(work.Document.AudioRevision, Is.EqualTo(beforeToggle + 1));
            Assert.That(Current().GetOverrides(1), Is.Empty);
            Assert.That(Cutoff().Text, Is.EqualTo("1000"));
            Assert.That(Toggle().IsFocused, Is.True);
            view.ReplayHistory(false);
            Assert.That(Current().GetOverrides(1)["CutoffHz"].NumericValue, Is.EqualTo(3100));
            Assert.That(Toggle().IsFocused, Is.True);
            view.ReplayHistory(true);
            Assert.That(Current().GetOverrides(1), Is.Empty);
            Assert.That(Toggle().IsFocused, Is.True);
            beforeToggle = work.Document.AudioRevision;
            Toggle().IsChecked = true;
            Assert.That(work.Document.AudioRevision, Is.EqualTo(beforeToggle + 1));
            Assert.That(Current().GetOverrides(1)["CutoffHz"].NumericValue, Is.EqualTo(1000));
            view.ReplayHistory(false);
            Assert.That(Current().GetOverrides(1), Is.Empty);
            Assert.That(Toggle().IsFocused, Is.True);
        }
        finally { window.Close(); }
    }
}

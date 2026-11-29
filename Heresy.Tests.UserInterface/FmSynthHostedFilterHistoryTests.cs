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
public sealed class FmSynthHostedFilterHistoryTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object instance, string name)
        => (T)instance.GetType().GetField(name, Flags)!.GetValue(instance)!;
    private static void Call(object instance, string name, params object[] args)
        => instance.GetType().GetMethod(name, Flags)!.Invoke(instance, args);

    [AvaloniaTest]
    public void SharedDefinitionUsesSynthCursorAndRestoresDormantGenerationsAfterClosing()
    {
        DocumentWorkspace work = new();
        var filter = FilterDocumentEditor.CreateFilter(work, "Shared");
        var use = new FilterInstance(filter);
        use.SetStageParameter(1, "CutoffHz", FilterParameterValue.FromNumber(2300));
        var generations = filter.StageGenerationsForPersistence;
        int next = filter.NextStageIdForPersistence;
        var wire = new FmFilterParameterConnection(1, FilterKind.OnePole,
            generations[1], "CutoffHz", 0);
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Synth");
        synth.Graph = new FmSynthGraph([new FmConstantNode(0, .25),
            new FmFilterNode(1, configuration: use, connections: [wire]),
            new FmFilterNode(2, configuration: use)], 1);
        var other = FmSynthDocumentEditor.CreateFmSynth(work, "Other");
        other.Graph = new FmSynthGraph([new FmFilterNode(0, configuration: use)], 0);
        var otherUse = ((FmFilterNode)other.Graph.Nodes.Single()).Configuration!;
        var editor = new FmSynthEditorControl(work, synth, () => { }, _ => { });
        Window owner = new() { Width = 1500, Height = 1000, Content = editor };
        owner.Show();
        try
        {
            Window Open()
            {
                var row = Field<StackPanel>(editor, "_inspector").Children.OfType<StackPanel>()
                    .Single(panel => panel.Children.OfType<Button>()
                        .Any(button => Equals(button.Content, "Edit Definition...")));
                row.Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                return owner.OwnedWindows.Single();
            }
            MenuItem Command(Window popup, int index) => ((MenuItem)((Menu)((DockPanel)
                popup.Content!).Children[0]).ItemsSource!.Cast<object>().ElementAt(1))
                .ItemsSource!.Cast<MenuItem>().ElementAt(index);
            FilterEditorControl Child(Window popup) => ((DockPanel)popup.Content!)
                .Children.OfType<FilterEditorControl>().Single();
            Window popup = Open();
            Assert.That(Open(), Is.SameAs(popup), "one modeless window per definition");
            popup.UpdateLayout();
            var definitionEditor = Child(popup);
            var kind = Field<ComboBox>(definitionEditor, "_kind");
            var name = Field<TextBox>(definitionEditor, "_name");
            Assert.That(Command(popup, 0).IsEnabled, Is.False);
            name.Focus();
            name.Text = "Unapplied";
            Assert.That(Command(popup, 0).IsEnabled, Is.True);
            uint draftRevision = work.Document.DocumentRevision;
            Command(popup, 0).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.That(work.Document.DocumentRevision, Is.EqualTo(draftRevision));
            Assert.That(name.Text, Is.EqualTo(filter.GetStage(1).Name));
            Assert.That(editor.CanUndo, Is.False);

            // Earlier graph step, then an applied shared structural change.
            Call(editor, "AddConstant");
            Assert.That(synth.Graph.Nodes, Has.Count.EqualTo(4));
            var graph = synth.Graph;
            var node = (FmFilterNode)graph.Nodes.Single(n => n.Id == 1);
            // Kind selector uses FilterKind values; find the item's tag
            // using the same selection mechanism as the standalone editor.
            var item = kind.Items.OfType<ComboBoxItem>()
                .Single(choice => Equals(choice.Tag, FilterKind.FirLowPass));
            kind.SelectedItem = item;
            name.Text = "Changed_name";
            Call(definitionEditor, "ApplyDraft");
            Assert.That(filter.GetStage(1).Kind, Is.EqualTo(FilterKind.FirLowPass),
                Field<TextBlock>(definitionEditor, "_message").Text);
            Assert.That(node.StaleConnections, Is.EqualTo(new[] { wire }));
            Assert.That(otherUse.GetOverrides(1), Is.Empty);
            Assert.That(Command(popup, 0).IsEnabled, Is.True);
            editor.ReplayHistory(false);
            Assert.That(filter.GetStage(1).Kind, Is.EqualTo(FilterKind.OnePole));
            Assert.That(filter.StageGenerationsForPersistence, Is.EqualTo(generations));
            Assert.That(filter.NextStageIdForPersistence, Is.EqualTo(next));
            Assert.That(node.StaleConnections, Is.Empty);
            Assert.That(node.Configuration!.GetOverrides(1)["CutoffHz"].NumericValue, Is.EqualTo(2300));
            Assert.That(otherUse.GetOverrides(1)["CutoffHz"].NumericValue, Is.EqualTo(2300));
            Assert.That(synth.Graph, Is.SameAs(graph));
            Assert.That(name.IsFocused, Is.True, "name is the first changed field");
            Assert.That(name.CaretIndex, Is.EqualTo(name.Text!.Length));
            Command(popup, 1).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.That(node.StaleConnections, Is.EqualTo(new[] { wire }));
            Assert.That(name.IsFocused, Is.True);
            Assert.That(name.Text, Is.EqualTo("Changed_name"));
            Call(editor, "SelectNode", 2);
            Call(editor, "SelectNode", 0);
            popup.Close();
            Assert.That(owner.OwnedWindows, Is.Empty);
            editor.ReplayHistory(false);
            Assert.That(node.StaleConnections, Is.Empty);
            Assert.That(Field<int?>(editor, "_selectedNodeId"), Is.EqualTo(2),
                "closed definition replay selects the last inspected matching use");
            editor.ReplayHistory(false);
            Assert.That(synth.Graph.Nodes, Has.Count.EqualTo(3));
            Assert.That(editor.CanUndo, Is.False);
            editor.ReplayHistory(true);
            editor.ReplayHistory(true);
            Assert.That(filter.GetStage(1).Kind, Is.EqualTo(FilterKind.FirLowPass));
            Assert.That(owner.OwnedWindows, Is.Empty);
            Assert.That(work.Document.Objects[filter.Id], Is.SameAs(filter));
        }
        finally { owner.Close(); }
    }
}

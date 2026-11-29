using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;

using Heresy.Core.Envelopes;
using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Objects;
using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class FmSynthCreationHistoryTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object owner, string name)
        => (T)owner.GetType().GetField(name, Flags)!.GetValue(owner)!;

    [AvaloniaTest]
    public Task EnvelopeNewSelectorCreatesAndUndoesAtomically() => Exercise(false);

    [AvaloniaTest]
    public Task FilterNewSelectorClosesRemovedDefinitionWindow() => Exercise(true);

    private static async Task Exercise(bool filter)
    {
        DocumentWorkspace work = new();
        var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Synth");
        int id = filter ? FmSynthDocumentEditor.AddFilterNode(work, synth, 300, 80)
            : FmSynthDocumentEditor.AddEnvelopeNode(work, synth, ObjectId.None, 300, 80);
        FmSynthEditorControl view = new(work, synth, () => { }, _ => { });
        Window window = new() { Width = 1500, Height = 1000, Content = view };
        window.Show();
        try
        {
            typeof(FmSynthEditorControl).GetMethod("SelectNode", Flags)!.Invoke(view, [id]);
            window.UpdateLayout();
            StackPanel Inspector() => Field<StackPanel>(view, "_inspector");
            ComboBox Selector() => filter
                ? Inspector().Children.OfType<StackPanel>().Single(panel =>
                    panel.Children.OfType<Button>().Any(button => Equals(button.Content, "Edit Definition...")))
                    .Children.OfType<ComboBox>().Single()
                : Inspector().Children.OfType<ComboBox>().Single();
            async Task New(string? name)
            {
                Selector().SelectedIndex = 0;
                var prompt = window.OwnedWindows.OfType<TextPromptDialog>().Single();
                if (name is null) prompt.Close((string?)null);
                else
                {
                    Field<TextBox>(prompt, "_textBox").Text = name;
                    typeof(TextPromptDialog).GetMethod("Accept", Flags)!.Invoke(prompt, null);
                }
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                window.UpdateLayout();
            }
            ObjectId objectId = work.Document.NextUnallocatedObjectId;
            uint audio = work.Document.AudioRevision;
            await New(null);
            Assert.That(work.Document.NextUnallocatedObjectId, Is.EqualTo(objectId));
            Assert.That(view.CanUndo, Is.False);
            Assert.That(Selector().SelectedItem, Is.Null);
            await New("Created");
            Assert.That(work.Document.AudioRevision, Is.EqualTo(audio + 1),
                Field<TextBlock>(view, "_message").Text);
            SongObject created = work.Document.Objects[objectId];
            Assert.That(created.Name, Is.EqualTo("Created"));
            Assert.That(Selector().SelectedItem, Is.Not.Null);
            if (filter)
            {
                var node = (FmFilterNode)synth.Graph.Nodes.Single(n => n.Id == id);
                Assert.That(node.Configuration!.Definition, Is.SameAs(created));
                var row = Inspector().Children.OfType<StackPanel>().Single(panel =>
                    panel.Children.OfType<Button>().Any(button => Equals(button.Content, "Edit Definition...")));
                row.Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.That(window.OwnedWindows.Count(), Is.EqualTo(1));
            }
            else
            {
                Assert.That(((FmEnvelopeNode)synth.Graph.Nodes.Single(n => n.Id == id)).EnvelopeId,
                    Is.EqualTo(objectId));
                Assert.That(Inspector().Children.OfType<NodeEnvelopeEditorControl>().Count(), Is.EqualTo(1));
            }
            view.ReplayHistory(false);
            window.UpdateLayout();
            Assert.That(work.Document.Objects.ContainsKey(objectId), Is.False,
                Field<TextBlock>(view, "_message").Text);
            Assert.That(work.Document.NextUnallocatedObjectId, Is.EqualTo(objectId));
            Assert.That(work.Document.Tombstones.ContainsKey(objectId), Is.False);
            Assert.That(window.OwnedWindows, Is.Empty);
            Assert.That(Selector().SelectedItem, Is.Null);
            Assert.That(Selector().IsFocused, Is.True);
            Assert.That(view.CanUndo, Is.False);
            Assert.That(view.CanRedo, Is.True);
            await New(null);
            Assert.That(view.CanRedo, Is.True, "cancelled prompt must preserve Redo");
            view.ReplayHistory(true);
            Assert.That(work.Document.Objects[objectId], Is.SameAs(created));
            Assert.That(window.OwnedWindows, Is.Empty, "Redo must not reopen a popup");
            Assert.That(Selector().IsFocused, Is.True);
            Assert.That(work.Document.AudioRevision, Is.EqualTo(audio + 3));
        }
        finally { window.Close(); }
    }
}

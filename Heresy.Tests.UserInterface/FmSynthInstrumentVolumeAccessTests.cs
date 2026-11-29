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

using AwesomeAssertions;

using Heresy.Core.Envelopes;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class FmSynthInstrumentVolumeAccessTests
{
	[AvaloniaTest]
	public void SingleSourceInspectorEditsSharedInstrumentVolumeWithoutLeavingSynthView()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Tone release");
		ObjectId instrumentId = workspace.Document.AllocateObjectId();
		InstrumentDefinition instrument = new(instrumentId, "Tone");
		instrument.ToneSpecifications.Add(new ToneSpecification
		{
			SourceId = ObjectId.None,
			VolumeEnvelopeId = envelope.Id,
		});
		instrument.ToneTable.Add(0);
		workspace.Document.Add(instrument);
		ObjectId synthId = workspace.Document.AllocateObjectId();
		FmSynthDefinition synth = new(synthId, "Source audition",
			new FmSynthGraph([
				new FmSoundSourceNode(0, instrumentId,
					FmMultiNode.NeutralFrequencyHz),
			], 0));
		workspace.Document.Add(synth);
		int changed = 0;
		FmSynthEditorControl editor = new(workspace, synth,
			() => { }, _ => changed++);
		Window host = new() { Width = 1200, Height = 850, Content = editor };
		host.Show();
		try
		{
			StackPanel inspector = Field<StackPanel>(editor, "_inspector");
			Button edit = inspector.Children.OfType<Button>().Single(button =>
				Equals(button.Content, "Edit shared Volume envelope…"));
			edit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			Dictionary<ObjectId, Window> windows =
				Field<Dictionary<ObjectId, Window>>(editor, "_sharedVolumeEditors");
			windows.Should().ContainKey(envelope.Id);
			Window popup = windows[envelope.Id];
			ScrollViewer scroll = ((DockPanel)popup.Content!).Children.OfType<ScrollViewer>().Single();
			NodeEnvelopeEditorControl volume =
				(NodeEnvelopeEditorControl)scroll.Content!;
			popup.UpdateLayout();
			Assert.That(volume.MinWidth, Is.EqualTo(1000));
			Assert.That(double.IsNaN(volume.Width), Is.True, "layout owns width");
			Assert.That(scroll.Viewport.Width, Is.GreaterThanOrEqualTo(1000),
				"the initial window should fit the minimum form");
			Assert.That(volume.Bounds.Width, Is.EqualTo(scroll.Viewport.Width).Within(1));
			Assert.That(scroll.Extent.Width, Is.LessThanOrEqualTo(scroll.Viewport.Width + 1),
				"the initial window should not require horizontal scrolling");
			var graph = Field<NodeEnvelopeGraphControl>(volume, "_graph");
			double initialGraphWidth = graph.Bounds.Width;
			double initialViewportWidth = scroll.Viewport.Width;
			// Explicitly drive the layout constraint: changing Width on a
			// shown headless Window did not actually resize its platform
			// client area in the earlier CI run.
			void LayoutAt(double width)
			{
				double height = scroll.Bounds.Height;
				scroll.Measure(new Size(width, height));
				scroll.Arrange(new Rect(0, 0, width, height));
			}
			LayoutAt(1300);
			Assert.That(scroll.Viewport.Width, Is.GreaterThan(1000));
			Assert.That(volume.Bounds.Width, Is.EqualTo(scroll.Viewport.Width).Within(1));
			Assert.That(graph.Bounds.Width, Is.GreaterThan(initialGraphWidth));
			LayoutAt(700);
			Assert.That(volume.Bounds.Width, Is.EqualTo(1000).Within(1));
			Assert.That(graph.Bounds.Width, Is.EqualTo(initialGraphWidth - (initialViewportWidth - 1000)).Within(1));
			Assert.That(scroll.Extent.Width, Is.GreaterThan(scroll.Viewport.Width));
			Assert.That(double.IsNaN(volume.Width), Is.True);
			popup.UpdateLayout();
			uint audioRevision = workspace.Document.AudioRevision;
			Field<TextBox>(volume, "_nodesInput").Text =
				"0, 0.4\n0.01, 0.8\n0.02, 0.2\n0.09, 0";
			Field<TextBox>(volume, "_nodesInput").RaiseEvent(new Avalonia.Input.FocusChangedEventArgs(Avalonia.Input.InputElement.LostFocusEvent));
			workspace.Document.AudioRevision.Should().Be(audioRevision + 1);
			changed.Should().Be(1);
			host.Content.Should().BeSameAs(editor,
				"the Synth preview view must remain mounted during shared edits");
		}
		finally { host.Close(); }
	}

	[AvaloniaTest]
	public void ModelessWindowsShareOneCursorAndClosedWindowHistorySurvives()
	{
		DocumentWorkspace workspace = new();
		var first = EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "First");
		var second = EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Second");
		var synth = FmSynthDocumentEditor.CreateFmSynth(workspace, "Synth");
		int publications = 0;
		var editor = new FmSynthEditorControl(workspace, synth, () => { }, _ => { },
			publishSynthEditAsync: () =>
			{
				++publications;
				return System.Threading.Tasks.Task.CompletedTask;
			});
		Window owner = new() { Width = 1500, Height = 1000, Content = editor };
		owner.Show();
		try
		{
			var windows = Field<Dictionary<ObjectId, Window>>(editor, "_sharedVolumeEditors");
			Window Open(NodeEnvelopeDefinition envelope)
			{
				typeof(FmSynthEditorControl).GetMethod("OpenSharedInstrumentVolumeEditor",
					BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, [envelope]);
				var window = windows[envelope.Id];
				window.UpdateLayout();
				return window;
			}
			NodeEnvelopeEditorControl Child(Window window) => (NodeEnvelopeEditorControl)
				((DockPanel)window.Content!).Children.OfType<ScrollViewer>().Single().Content!;
			MenuItem Action(Window window, int index) => ((MenuItem)((Menu)((DockPanel)
				window.Content!).Children[0]).ItemsSource!.Cast<object>().ElementAt(1))
				.ItemsSource!.Cast<MenuItem>().ElementAt(index);
			void EditMin(Window window, string value)
			{
				var min = Field<TextBox>(Child(window), "_vmin");
				min.Text = value;
				min.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));
			}
			void KeyUndo(Window window)
			{
				window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
				window.KeyRelease(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
			}
			var initial = (first.Vmin, second.Vmin);
			Window one = Open(first);
			Window two = Open(second);
			Assert.That(Action(one, 0).IsEnabled, Is.False);
			Assert.That(Action(two, 0).IsEnabled, Is.False);
			uint audio = workspace.Document.AudioRevision;
			EditMin(one, "-2");
			EditMin(two, "-3");
			Assert.That((first.Vmin, second.Vmin), Is.EqualTo((-2.0, -3.0)));
			Assert.That(editor.CanUndo, Is.True);
			Assert.That(Action(one, 0).IsEnabled, Is.True);
			Assert.That(Action(two, 0).IsEnabled, Is.True);
			typeof(FmSynthEditorControl).GetMethod("AddConstant",
				BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, []);
			Assert.That(synth.Graph.Nodes, Has.Count.EqualTo(2));
			Action(one, 0).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
			Assert.That(synth.Graph.Nodes, Has.Count.EqualTo(1));
			Assert.That((first.Vmin, second.Vmin), Is.EqualTo((-2.0, -3.0)));
			Action(one, 0).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
			Assert.That(second.Vmin, Is.EqualTo(initial.Item2));
			Assert.That(first.Vmin, Is.EqualTo(-2));
			two.Close();
			Assert.That(windows.ContainsKey(second.Id), Is.False);
			one.Activate();
			Assert.That(Field<TextBox>(Child(one), "_vmin").Focus(), Is.True);
			KeyUndo(one);
			Assert.That(first.Vmin, Is.EqualTo(initial.Item1));
			Assert.That(editor.CanUndo, Is.False);
			Assert.That(Action(one, 0).IsEnabled, Is.False);
			Assert.That(Action(one, 1).IsEnabled, Is.True);
			Action(one, 1).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
			Assert.That(first.Vmin, Is.EqualTo(-2));
			Action(one, 1).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
			Assert.That(second.Vmin, Is.EqualTo(-3));
			Assert.That(windows.ContainsKey(second.Id), Is.False, "replay does not reopen closed windows");
			editor.ReplayHistory(true);
			Assert.That(synth.Graph.Nodes, Has.Count.EqualTo(2));
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audio + 3));
			Assert.That(publications, Is.EqualTo(3));
			Assert.That(workspace.Document.Objects[first.Id], Is.SameAs(first));
			Assert.That(workspace.Document.Objects[second.Id], Is.SameAs(second));
			Assert.That(editor.CanRedo, Is.False);
		}
		finally { owner.Close(); }
	}

	private static T Field<T>(object instance, string name)
		=> (T)instance.GetType().GetField(name,
			BindingFlags.Instance | BindingFlags.NonPublic)!
			.GetValue(instance)!;
}

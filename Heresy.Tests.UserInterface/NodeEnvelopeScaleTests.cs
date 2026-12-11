using System;
using System.Linq;
using System.Reflection;

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;

using Heresy.Core.Envelopes;
using Heresy.Core.FmSynthesis;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.EnvelopeEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class NodeEnvelopeScaleTests
{
	private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
	private static T Field<T>(object owner, string name)
		=> (T)owner.GetType().GetField(name, Flags)!.GetValue(owner)!;
	private static NodeEnvelopeDefinition Create(DocumentWorkspace work)
	{
		var e = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Scale");
		EnvelopeDocumentEditor.UpdateNodeEnvelope(work, e,
			[new(TimeSpan.Zero, 2), new(TimeSpan.FromSeconds(1), 4),
			 new(TimeSpan.FromSeconds(2), -2), new(TimeSpan.FromSeconds(4), 1)],
			1, 2, EnvelopeSustainLoopMode.PingPong);
		return e;
	}
	private static void AssertCurve(System.Collections.Generic.IReadOnlyList<EnvelopeNode> nodes,
		double[] times, double[] values)
	{
		Assert.That(nodes.Select(n => n.Time.TotalSeconds), Is.EqualTo(times).Within(1e-7));
		Assert.That(nodes.Select(n => n.Value), Is.EqualTo(values).Within(1e-12));
	}

	[TestCase(NodeEnvelopeScaleMode.Multiply, 2, -3)]
	[TestCase(NodeEnvelopeScaleMode.MultiplyPercent, 200, -300)]
	public void MultiplyKeepsIdentityAndAllowsNegativeValues(NodeEnvelopeScaleMode mode, double t, double v)
	{
		var e = Create(new());
		var r = NodeEnvelopeScale.Transform(e, mode, t, v, 2);
		AssertCurve(r.Nodes, [0, 2, 4, 8], [-6, -12, 6, -3]);
		Assert.That((r.SustainStart, r.SustainEnd, r.Selected), Is.EqualTo((1, 2, 2)));
	}

	[Test]
	public void PositiveTranslationInsertsZeroAndShiftsIndices()
	{
		var r = NodeEnvelopeScale.Transform(Create(new()), NodeEnvelopeScaleMode.Translate, 2, -1, 2);
		AssertCurve(r.Nodes, [0, 2, 3, 4, 6], [0, 1, 3, -3, 0]);
		Assert.That((r.SustainStart, r.SustainEnd, r.Selected), Is.EqualTo((2, 3, 3)));
		Assert.That(r.InsertedZero, Is.True);
	}

	[Test]
	public void NegativeTranslationInterpolatesOrRetainsExactZero()
	{
		var e = Create(new());
		var r = NodeEnvelopeScale.Transform(e, NodeEnvelopeScaleMode.Translate, -1.5, 1, 0);
		AssertCurve(r.Nodes, [0, .5, 2.5], [2, -1, 2]);
		Assert.That((r.SustainStart, r.SustainEnd, r.Selected), Is.EqualTo((0, 1, 0)));
		Assert.That(r.FirstRetainedIndex, Is.EqualTo(2));
		r = NodeEnvelopeScale.Transform(e, NodeEnvelopeScaleMode.Translate, -2, 1, 2);
		AssertCurve(r.Nodes, [0, 2], [-1, 2]);
		Assert.That((r.SustainStart, r.SustainEnd, r.Selected), Is.EqualTo((0, 0, 0)));
		Assert.That(r.InsertedZero, Is.False);
		r = NodeEnvelopeScale.Transform(e, NodeEnvelopeScaleMode.Translate, -4, 0);
		AssertCurve(r.Nodes, [0], [1]);
		Assert.That((r.SustainStart, r.SustainEnd), Is.EqualTo((0, 0)));
	}

	[TestCase(NodeEnvelopeScaleMode.NormalizeStart)]
	[TestCase(NodeEnvelopeScaleMode.NormalizeEnd)]
	public void NormalizeSetsDurationSpanAndAnchor(NodeEnvelopeScaleMode mode)
	{
		var r = NodeEnvelopeScale.Transform(Create(new()), mode, 2, 12);
		AssertCurve(r.Nodes, [0, .5, 1, 2],
			mode == NodeEnvelopeScaleMode.NormalizeStart ? [0, 4, -8, -2] : [2, 6, -6, 0]);
		Assert.That((r.SustainStart, r.SustainEnd), Is.EqualTo((1, 2)));
	}

	[TestCase(NodeEnvelopeScaleMode.Multiply, -1, 1)]
	[TestCase(NodeEnvelopeScaleMode.Multiply, 0, 1)]
	[TestCase(NodeEnvelopeScaleMode.Multiply, 1e-12, 1)]
	[TestCase(NodeEnvelopeScaleMode.Multiply, 1, double.MaxValue)]
	[TestCase(NodeEnvelopeScaleMode.Translate, -5, 0)]
	[TestCase(NodeEnvelopeScaleMode.NormalizeStart, 0, 1)]
	[TestCase(NodeEnvelopeScaleMode.NormalizeEnd, 2, -1)]
	[TestCase(NodeEnvelopeScaleMode.NormalizeEnd, 1e-9, 1)]
	[TestCase(NodeEnvelopeScaleMode.Multiply, double.NaN, 1)]
	public void InvalidTransformsNeverMutateEnvelope(NodeEnvelopeScaleMode mode, double t, double v)
	{
		var e = Create(new());
		var original = e.Nodes.ToArray();
		Assert.That(() => NodeEnvelopeScale.Transform(e, mode, t, v), Throws.InstanceOf<ArgumentException>());
		Assert.That(e.Nodes, Is.EqualTo(original));
	}

	[Test]
	public void DegenerateNormalizationAndZeroValueScaleAreExplicit()
	{
		var work = new DocumentWorkspace();
		var e = Create(work);
		var r = NodeEnvelopeScale.Transform(e, NodeEnvelopeScaleMode.Multiply, 1, 0);
		Assert.That(r.Nodes.All(n => n.Value == 0), Is.True);
		EnvelopeDocumentEditor.UpdateNodeEnvelope(work, e, [new(TimeSpan.Zero, 5)], 0, 0, EnvelopeSustainLoopMode.None);
		Assert.That(() => NodeEnvelopeScale.Transform(e, NodeEnvelopeScaleMode.NormalizeStart, 1, 0), Throws.ArgumentException);
		Assert.That(() => NodeEnvelopeScale.Transform(e, NodeEnvelopeScaleMode.NormalizeEnd, 0, 1), Throws.ArgumentException);
		r = NodeEnvelopeScale.Transform(e, NodeEnvelopeScaleMode.NormalizeEnd, 0, 0);
		AssertCurve(r.Nodes, [0], [0]);
		EnvelopeDocumentEditor.UpdateNodeEnvelope(work, e,
			[new(TimeSpan.Zero, 5), new(TimeSpan.FromSeconds(1), 5)], 0, 1, EnvelopeSustainLoopMode.None);
		Assert.That(() => NodeEnvelopeScale.Transform(e, NodeEnvelopeScaleMode.NormalizeStart, 2, 1), Throws.ArgumentException);
		r = NodeEnvelopeScale.Transform(e, NodeEnvelopeScaleMode.NormalizeEnd, 2, 0);
		AssertCurve(r.Nodes, [0, 2], [0, 0]);
	}

	[AvaloniaTest]
	public void ScaleToolConvertsPercentWithoutEditAndUndoRedoIsAtomic()
	{
		var work = new DocumentWorkspace();
		var e = Create(work);
		var editor = new EnvelopeEditorControl(work, e, () => { }, _ => { });
		var child = Field<NodeEnvelopeEditorControl>(editor, "_editor");
		var time = Field<TextBox>(child, "_scaleTime");
		var value = Field<TextBox>(child, "_scaleValue");
		var mode = Field<ComboBox>(child, "_scaleMode");
		var scale = Field<Button>(child, "_scaleButton");
		var nodes = Field<TextBox>(child, "_nodesInput");
		void Click() => scale.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		uint revision = work.Document.DocumentRevision, audio = work.Document.AudioRevision;
		Assert.That(time.Text, Is.EqualTo("1"));
		Assert.That(value.Text, Is.EqualTo("1"));
		Click();
		Assert.That(editor.CanUndo, Is.False);
		mode.SelectedIndex = 1;
		Assert.That(time.Text, Is.EqualTo("100"));
		Assert.That(value.Text, Is.EqualTo("100"));
		time.Text = "200";
		value.Text = "-300";
		mode.SelectedIndex = 0;
		Assert.That(time.Text, Is.EqualTo("2"));
		Assert.That(value.Text, Is.EqualTo("-3"));
		Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
		Click();
		AssertCurve(e.Nodes, [0, 2, 4, 8], [-6, -12, 6, -3]);
		Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision + 1));
		Assert.That(work.Document.AudioRevision, Is.EqualTo(audio + 1));
		Assert.That(e.SustainLoopMode, Is.EqualTo(EnvelopeSustainLoopMode.PingPong));
		Assert.That((e.Vmin, e.Vmax), Is.EqualTo((0d, 1d)));
		editor.ReplayHistory(false);
		AssertCurve(e.Nodes, [0, 1, 2, 4], [2, 4, -2, 1]);
		Assert.That(editor.CanUndo, Is.False);
		editor.ReplayHistory(true);
		AssertCurve(e.Nodes, [0, 2, 4, 8], [-6, -12, 6, -3]);
		Assert.That(editor.CanRedo, Is.False);
		uint after = work.Document.DocumentRevision;
		value.Text = "bad";
		Click();
		mode.SelectedIndex = 1;
		Assert.That(mode.SelectedIndex, Is.Zero);
		Assert.That(time.Text, Is.EqualTo("2"));
		Assert.That(value.Text, Is.EqualTo("bad"));
		Assert.That(work.Document.DocumentRevision, Is.EqualTo(after));
		value.Text = "1";
		nodes.Text = "invalid";
		Click();
		Assert.That(nodes.Text, Is.EqualTo("invalid"));
		Assert.That(work.Document.DocumentRevision, Is.EqualTo(after));
	}

	[AvaloniaTest]
	public void SynthInspectorScaleToolStateFollowsEnvelopeIdentityAcrossSelection()
	{
		var work = new DocumentWorkspace();
		var first = Create(work);
		var second = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Other");
		var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Synth");
		FmSynthDocumentEditor.UpdateNode(work, synth, new FmEnvelopeNode(0, first.Id));
		int alias = FmSynthDocumentEditor.AddEnvelopeNode(work, synth, first.Id, 300, 100);
		int other = FmSynthDocumentEditor.AddEnvelopeNode(work, synth, second.Id, 600, 100);
		var editor = new FmSynthEditorControl(work, synth, () => { }, _ => { });
		NodeEnvelopeEditorControl Child() => Field<StackPanel>(editor, "_inspector")
			.Children.OfType<NodeEnvelopeEditorControl>().Single();
		void Select(int id) => typeof(FmSynthEditorControl).GetMethod("SelectNode", Flags)!.Invoke(editor, [id]);
		void Check(int mode, string time, string value)
		{
			Assert.That(Field<ComboBox>(Child(), "_scaleMode").SelectedIndex, Is.EqualTo(mode));
			Assert.That(Field<TextBox>(Child(), "_scaleTime").Text, Is.EqualTo(time));
			Assert.That(Field<TextBox>(Child(), "_scaleValue").Text, Is.EqualTo(value));
		}
		uint revision = work.Document.DocumentRevision;
		Field<ComboBox>(Child(), "_scaleMode").SelectedIndex = 1;
		Field<TextBox>(Child(), "_scaleTime").Text = "250";
		Field<TextBox>(Child(), "_scaleValue").Text = "-50";
		Select(other);
		Check(0, "1", "1");
		Field<ComboBox>(Child(), "_scaleMode").SelectedIndex = 4;
		Field<TextBox>(Child(), "_scaleTime").Text = "4";
		Select(alias);
		Check(1, "250", "-50");
		Select(0);
		Check(1, "250", "-50");
		Select(other);
		Check(4, "4", "1");
		Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
		Assert.That(editor.CanUndo, Is.False);
	}

	[AvaloniaTest]
	public void SynthHostedScaleUsesParentHistoryAndRemapsClippedNodes()
	{
		var work = new DocumentWorkspace();
		var e = Create(work);
		var synth = FmSynthDocumentEditor.CreateFmSynth(work, "Synth");
		FmSynthDocumentEditor.UpdateNode(work, synth, new FmEnvelopeNode(0, e.Id));
		var editor = new FmSynthEditorControl(work, synth, () => { }, _ => { });
		var child = Field<StackPanel>(editor, "_inspector").Children.OfType<NodeEnvelopeEditorControl>().Single();
		var nodes = Field<TextBox>(child, "_nodesInput");
		nodes.Text = "# curve\n0, 2\n1, 4\n# middle\n2, -2\n4, 1";
		Assert.That(child.TryCommitPendingFields(), Is.True);
		Field<ComboBox>(child, "_scaleMode").SelectedIndex = 2;
		Field<TextBox>(child, "_scaleTime").Text = "-1.5";
		Field<TextBox>(child, "_scaleValue").Text = "1";
		Field<Button>(child, "_scaleButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		AssertCurve(e.Nodes, [0, .5, 2.5], [2, -1, 2]);
		Assert.That((e.SustainStartIndex, e.SustainEndIndex), Is.EqualTo((0, 1)));
		Assert.That(nodes.Text, Does.Contain("# curve").And.Contain("# middle"));
		NodeEnvelopeEditorControl CurrentChild() => Field<StackPanel>(editor, "_inspector")
			.Children.OfType<NodeEnvelopeEditorControl>().Single();
		void AssertTool(int mode, string time, string value)
		{
			var current = CurrentChild();
			Assert.That(Field<ComboBox>(current, "_scaleMode").SelectedIndex, Is.EqualTo(mode));
			Assert.That(Field<TextBox>(current, "_scaleTime").Text, Is.EqualTo(time));
			Assert.That(Field<TextBox>(current, "_scaleValue").Text, Is.EqualTo(value));
		}
		editor.ReplayHistory(false);
		AssertCurve(e.Nodes, [0, 1, 2, 4], [2, 4, -2, 1]);
		Assert.That(editor.CanUndo, Is.False);
		AssertTool(2, "-1.5", "1");

		// Change the current tool, not the document. Redo must neither
		// rewind those settings nor re-convert percentage input.
		var current = CurrentChild();
		Field<ComboBox>(current, "_scaleMode").SelectedIndex = 1;
		Field<TextBox>(current, "_scaleTime").Text = "125.0";
		Field<TextBox>(current, "_scaleValue").Text = "bad";
		Assert.That(editor.CanRedo, Is.True);
		editor.ReplayHistory(true);
		AssertCurve(e.Nodes, [0, .5, 2.5], [2, -1, 2]);
		Assert.That(editor.CanRedo, Is.False);
		AssertTool(1, "125.0", "bad");
		editor.ReplayHistory(false);
		AssertTool(1, "125.0", "bad");
	}
}

using System;
using System.Linq;
using System.Reflection;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Headless.NUnit;

using AwesomeAssertions;

using Heresy.Core.Envelopes;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Objects;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.EnvelopeEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class NodeEnvelopeEditorControlTests
{
	[AvaloniaTest]
	public void NodeFocusLossOnlyCommitsRawNodeListAndLeavesParameterDraftsUntouched()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "LFO");
		string? notification = null;
		NodeEnvelopeEditorControl editor = new(
			workspace, envelope, msg => notification = msg);
		uint initial = workspace.Document.AudioRevision;

		TextBox nodes = Field<TextBox>(editor, "_nodesInput");
		TextBox start = Field<TextBox>(editor, "_sustainStart");
		TextBox end = Field<TextBox>(editor, "_sustainEnd");
		ComboBox mode = Field<ComboBox>(editor, "_loopMode");
		nodes.Text = "0, -0.5\n0.25, 1.5\n0.5, 0.25\n0.8, 0";
		start.Text = "1";
		end.Text = "3";
		mode.SelectedItem = EnvelopeSustainLoopMode.PingPong;
		FocusLoss(nodes);

		workspace.Document.AudioRevision.Should().Be(initial + 1);
		envelope.Nodes.Should().HaveCount(4);
		envelope.Nodes[1].Time.Should().Be(TimeSpan.FromMilliseconds(250));
		envelope.Nodes[1].Value.Should().Be(1.5);
		envelope.Nodes[0].Value.Should().Be(-0.5);
		envelope.SustainStartIndex.Should().Be(2,
			"node focus loss must not commit pending sustain fields");
		envelope.SustainEndIndex.Should().Be(2);
		envelope.SustainLoopMode.Should().Be(EnvelopeSustainLoopMode.Forward);
		start.Text.Should().Be("1",
			"committing nodes in the same view leaves other drafts alone");
		end.Text.Should().Be("3");
		mode.SelectedItem.Should().Be(EnvelopeSustainLoopMode.PingPong);
		notification.Should().Contain("Updated envelope");

		FocusLoss(start);
		FocusLoss(end);
		FocusLoss(mode);
		envelope.SustainStartIndex.Should().Be(1);
		envelope.SustainEndIndex.Should().Be(3);
		envelope.SustainLoopMode.Should().Be(EnvelopeSustainLoopMode.PingPong);
		workspace.Document.AudioRevision.Should().Be(initial + 4);

		FocusLoss(nodes);
		workspace.Document.AudioRevision.Should().Be(initial + 4);
		nodes.Text = "0, 0\n0, 1\n0.1, 0.4\n0.4, 0";
		FocusLoss(nodes);
		workspace.Document.AudioRevision.Should().Be(initial + 5,
			"the independent valid rows publish together, while the duplicate-time row is retained");
		envelope.Nodes[1].Value.Should().Be(0.4);
		envelope.Nodes[2].Value.Should().Be(1.5,
			"the invalid node retains its previously accepted coordinates and sorts with the valid edits");
		nodes.Text.Should().Contain("0, 1");
		Field<TextBlock>(editor, "_message").Text.Should()
			.Contain("Invalid node");
	}

	[AvaloniaTest]
	public void LiveIndependentBoundsApplyOnFocusLossWithoutAudioRevision()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition env =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Scale");
		NodeEnvelopeEditorControl editor = new(workspace, env, _ => { });
		TextBox vmin = Field<TextBox>(editor, "_vmin");
		TextBox vmax = Field<TextBox>(editor, "_vmax");
		ComboBox loop = Field<ComboBox>(editor, "_loopMode");
		uint audio = workspace.Document.AudioRevision;
		uint document = workspace.Document.DocumentRevision;

		vmin.Text = "-10";
		FocusLoss(vmin);
		env.Vmin.Should().Be(-10);
		env.Vmax.Should().Be(1);
		workspace.Document.AudioRevision.Should().Be(audio);
		workspace.Document.DocumentRevision.Should().Be(document + 1);

		vmax.Text = "20";
		FocusLoss(vmax);
		env.Vmax.Should().Be(20);
		workspace.Document.AudioRevision.Should().Be(audio);
		workspace.Document.DocumentRevision.Should().Be(document + 2);

		vmax.Text = "-100";
		FocusLoss(vmax);
		env.Vmax.Should().Be(20);
		workspace.Document.DocumentRevision.Should().Be(document + 2);
		Field<TextBlock>(editor, "_message").Text.Should().Contain("less than");

		vmax.Text = "20";
		FocusLoss(vmax);
		workspace.Document.DocumentRevision.Should().Be(document + 2);
		loop.SelectedItem = EnvelopeSustainLoopMode.None;
		FocusLoss(loop);
		env.SustainLoopMode.Should().Be(EnvelopeSustainLoopMode.None);
		workspace.Document.AudioRevision.Should().Be(audio + 1);
		workspace.Document.DocumentRevision.Should().Be(document + 3);
	}

	[AvaloniaTest]
	[TestCase(true)]
	[TestCase(false)]
	public void RejectedUnlinkedBoundIsAcceptedWithOppositeBoundInOneRevision(bool minFirst)
	{
		DocumentWorkspace work = new();
		var env = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Range");
		var editor = new NodeEnvelopeEditorControl(work, env, _ => { });
		TextBox min = Field<TextBox>(editor, "_vmin");
		TextBox max = Field<TextBox>(editor, "_vmax");
		TextBox first = minFirst ? min : max;
		TextBox second = minFirst ? max : min;
		uint revision = work.Document.DocumentRevision;
		uint audio = work.Document.AudioRevision;
		int changes = 0;
		env.Changed += (_, _) => changes++;
		first.Text = minFirst ? "1" : "0";
		FocusLoss(first);
		Assert.That(env.Vmin, Is.Zero);
		Assert.That(env.Vmax, Is.EqualTo(1));
		Assert.That(first.Text, Is.EqualTo(minFirst ? "1" : "0"));
		Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
		Assert.That(changes, Is.Zero);
		second.Text = minFirst ? "2" : "-1";
		FocusLoss(second);
		Assert.That(env.Vmin, Is.EqualTo(minFirst ? 1 : -1));
		Assert.That(env.Vmax, Is.EqualTo(minFirst ? 2 : 0));
		Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision + 1));
		Assert.That(work.Document.AudioRevision, Is.EqualTo(audio));
		Assert.That(changes, Is.EqualTo(1));
		FocusLoss(first);
		FocusLoss(second);
		Assert.That(editor.TryCommitPendingFields(), Is.True);
		Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision + 1));
	}

	[AvaloniaTest]
	[TestCase("2", "1")] // inverted pair
	[TestCase("2", "2")] // equal pair
	[TestCase("bad", "3")] // nonnumeric companion
	[TestCase("NaN", "3")] // nonfinite companion
	public void InvalidUnlinkedPairPublishesNeitherBoundAndCanBeCorrected(string first, string second)
	{
		DocumentWorkspace work = new();
		var env = EnvelopeDocumentEditor.CreateNodeEnvelope(work, "Range");
		var editor = new NodeEnvelopeEditorControl(work, env, _ => { });
		TextBox min = Field<TextBox>(editor, "_vmin");
		TextBox max = Field<TextBox>(editor, "_vmax");
		uint revision = work.Document.DocumentRevision;
		min.Text = first;
		FocusLoss(min);
		max.Text = second;
		FocusLoss(max);
		Assert.That(editor.TryCommitPendingFields(), Is.False);
		Assert.That(env.Vmin, Is.Zero);
		Assert.That(env.Vmax, Is.EqualTo(1));
		Assert.That(min.Text, Is.EqualTo(first));
		Assert.That(max.Text, Is.EqualTo(second));
		Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision));
		min.Text = "-1";
		FocusLoss(min);
		Assert.That(env.Vmin, Is.EqualTo(-1));
		Assert.That(env.Vmax, Is.EqualTo(double.Parse(second, System.Globalization.CultureInfo.InvariantCulture)));
		Assert.That(editor.TryCommitPendingFields(), Is.True);
		Assert.That(work.Document.DocumentRevision, Is.EqualTo(revision + 1));
	}

	[AvaloniaTest]
	public void EnvelopeRangeLinkStartsFromCurrentBoundsAndRecentersAtomically()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition env =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Symmetry");
		NodeEnvelopeEditorControl editor = new(workspace, env, _ => { });
		ValueRangeLinkToggle toggle = Field<ValueRangeLinkToggle>(editor, "_rangeLink");
		TextBox min = Field<TextBox>(editor, "_vmin");
		TextBox max = Field<TextBox>(editor, "_vmax");
		Assert.That(toggle.IsChecked, Is.False,
			"the original Envelope display range 0..1 is asymmetric");
		uint audio = workspace.Document.AudioRevision;
		uint initial = workspace.Document.DocumentRevision;
		toggle.IsChecked = true;
		Assert.Multiple(() =>
		{
			Assert.That(env.Vmin, Is.EqualTo(-0.5));
			Assert.That(env.Vmax, Is.EqualTo(0.5));
			Assert.That(min.Text, Is.EqualTo("-0.5"));
			Assert.That(max.Text, Is.EqualTo("0.5"));
			Assert.That(workspace.Document.DocumentRevision,
				Is.EqualTo(initial + 1), "a recenter is one atomic update");
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audio),
				"display limits do not change audio PCM");
		});
		min.Text = "-3";
		FocusLoss(min);
		Assert.That(env.Vmin, Is.EqualTo(-3));
		Assert.That(env.Vmax, Is.EqualTo(3));
		Assert.That(max.Text, Is.EqualTo("3"));
		Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(initial + 2));

		max.Text = "2";
		FocusLoss(max);
		Assert.That(env.Vmin, Is.EqualTo(-2));
		Assert.That(env.Vmax, Is.EqualTo(2));
		Assert.That(min.Text, Is.EqualTo("-2"));
		Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(initial + 3));
		toggle.IsChecked = false;
		Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(initial + 3),
			"unlinking must be entirely UI-only");
		min.Text = "-7";
		FocusLoss(min);
		Assert.That(env.Vmin, Is.EqualTo(-7));
		Assert.That(env.Vmax, Is.EqualTo(2));
		Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(initial + 4));
		toggle.IsChecked = true;
		Assert.That(env.Vmax, Is.EqualTo(4.5),
			"newVmax = (oldVmax - oldVmin) / 2");
		Assert.That(env.Vmin, Is.EqualTo(-4.5));
		Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(initial + 5));
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audio));
		NodeEnvelopeEditorControl reopened = new(workspace, env, _ => { });
		Assert.That(Field<ValueRangeLinkToggle>(reopened, "_rangeLink").IsChecked,
			Is.True);
	}

	[AvaloniaTest]
	public void EnvelopeLinkedInvalidSignOrPendingRawTextIsNeverPartiallyCommitted()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition env =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Ranges");
		NodeEnvelopeEditorControl editor = new(workspace, env, _ => { });
		ValueRangeLinkToggle toggle = Field<ValueRangeLinkToggle>(editor, "_rangeLink");
		toggle.IsChecked = true;
		uint revision = workspace.Document.DocumentRevision;
		TextBox min = Field<TextBox>(editor, "_vmin");
		TextBox max = Field<TextBox>(editor, "_vmax");
		TextBox nodes = Field<TextBox>(editor, "_nodesInput");
		nodes.Text = "not a node";
		min.Text = "1"; // Linked positive Vmin would violate Vmin < Vmax.
		FocusLoss(min);
		Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(revision));
		Assert.That(env.Vmin, Is.EqualTo(-0.5));
		Assert.That(env.Vmax, Is.EqualTo(0.5));
		Assert.That(max.Text, Is.EqualTo("0.5"));
		Assert.That(nodes.Text, Is.EqualTo("not a node"));
		Assert.That(Field<TextBlock>(editor, "_message").Text,
			Does.Contain("less than"));
		min.Text = "-2";
		FocusLoss(min);
		Assert.That(env.Vmin, Is.EqualTo(-2));
		Assert.That(env.Vmax, Is.EqualTo(2));
		Assert.That(nodes.Text, Is.EqualTo("not a node"),
			"the raw node draft remains separately staged");
		Assert.That(workspace.Document.DocumentRevision, Is.EqualTo(revision + 1));
	}

	[AvaloniaTest]
	public void InvalidNodeTextDoesNotBlockIndependentValidParameterCommit()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Curve");
		NodeEnvelopeEditorControl editor = new(workspace, envelope, _ => { });
		TextBox nodes = Field<TextBox>(editor, "_nodesInput");
		TextBox vmin = Field<TextBox>(editor, "_vmin");
		nodes.Text = "not a time";
		uint audio = workspace.Document.AudioRevision;
		uint document = workspace.Document.DocumentRevision;
		vmin.Text = "-8";
		FocusLoss(vmin);
		envelope.Vmin.Should().Be(-8);
		nodes.Text.Should().Be("not a time",
			"committing a field here does not implicitly accept the raw text");
		workspace.Document.AudioRevision.Should().Be(audio);
		workspace.Document.DocumentRevision.Should().Be(document + 1);
		FocusLoss(nodes);
		workspace.Document.DocumentRevision.Should().Be(document + 1);
		Field<TextBlock>(editor, "_message").Text.Should()
			.Contain("Invalid node");
	}

	[AvaloniaTest]
	public void SharedEditorsUpdateFromObjectChangeAndIndependentFieldCommit()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Shared");
		FmSynthDefinition synth =
			FmSynthDocumentEditor.CreateFmSynth(workspace, "FM shared");
		int fmNodeId = FmSynthDocumentEditor.AddEnvelopeNode(
			workspace, synth, envelope.Id, 200, 100);
		FmSynthDocumentEditor.SetOutputNode(workspace, synth, fmNodeId);

		NodeEnvelopeEditorControl standalone =
			new(workspace, envelope, _ => { });
		FmSynthEditorControl fm =
			new(workspace, synth, () => { }, _ => { });
		StackPanel inspector = (StackPanel)typeof(FmSynthEditorControl)
			.GetField("_inspector", BindingFlags.Instance
				| BindingFlags.NonPublic)!.GetValue(fm)!;
		NodeEnvelopeEditorControl sharedInspector =
			inspector.Children.OfType<NodeEnvelopeEditorControl>().Single();
		Window host = new()
		{
			Width = 1100, Height = 850,
			Content = new StackPanel { Children = { standalone, fm } },
		};
		host.Show();
		try
		{
			TextBox standaloneNodes = Field<TextBox>(standalone, "_nodesInput");
			TextBox fmNodes = Field<TextBox>(sharedInspector, "_nodesInput");
			int signals = 0;
			envelope.Changed += (_, _) => signals++;

			EnvelopeNode[] modified = envelope.Nodes.ToArray();
			modified[2] = modified[2] with { Value = 0.37 };
			EnvelopeDocumentEditor.UpdateNodeEnvelope(
				workspace, envelope, modified, 1, 2,
				EnvelopeSustainLoopMode.PingPong, -2, 4);
			standaloneNodes.Text.Should().Contain("0.37");
			fmNodes.Text.Should().Contain("0.37");
			Field<TextBox>(sharedInspector, "_sustainStart")
				.Text.Should().Be("1");
			Field<TextBox>(sharedInspector, "_sustainEnd")
				.Text.Should().Be("2");
			Field<ComboBox>(sharedInspector, "_loopMode")
				.SelectedItem.Should().Be(EnvelopeSustainLoopMode.PingPong);
			Field<TextBox>(standalone, "_vmin").Text.Should().Be("-2");
			signals.Should().Be(1,
				"compound accepted changes notify object observers only once");

			TextBox fmVmax = Field<TextBox>(sharedInspector, "_vmax");
			fmVmax.Text = "8";
			FocusLoss(fmVmax);
			Field<TextBox>(standalone, "_vmax").Text.Should().Be("8");
			signals.Should().Be(2);

			// A raw-node acceptance on one editor updates the other.
			fmNodes.Text = "0, 0\n0.01, 0.8\n0.11, 0.2\n0.41, 0";
			FocusLoss(fmNodes);
			standaloneNodes.Text.Should().Contain("0.8");
			envelope.Nodes[1].Value.Should().Be(0.8);
			signals.Should().Be(3);
		}
		finally { host.Close(); }
	}

	[AvaloniaTest]
	public void LastAcceptedNodeEditReplacesOtherViewsPendingText()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Conflict");
		NodeEnvelopeEditorControl first = new(workspace, envelope, _ => { });
		NodeEnvelopeEditorControl second = new(workspace, envelope, _ => { });
		Window host = new()
		{
			Width = 900, Height = 600,
			Content = new StackPanel { Children = { first, second } },
		};
		host.Show();
		try
		{
			TextBox draft = Field<TextBox>(first, "_nodesInput");
			TextBox current = Field<TextBox>(second, "_nodesInput");
			draft.Text = "0, 0\n0.01, 1.25\n0.11, 0.7\n0.41, 0";
			current.Text = "0, 0\n0.01, 0.25\n0.11, 0.7\n0.41, 0";
			uint revision = workspace.Document.AudioRevision;

			FocusLoss(current);
			workspace.Document.AudioRevision.Should().Be(revision + 1);
			draft.Text.Should().Contain("0.25");
			draft.Text.Should().NotContain("1.25",
				"the latest accepted edit replaces another view's pending draft");
			Field<TextBlock>(first, "_message").Text.Should()
				.Contain("replaced");

			FocusLoss(draft);
			envelope.Nodes[1].Value.Should().Be(0.25);
			workspace.Document.AudioRevision.Should().Be(revision + 1);

			// Reversing the winning view works too.
			draft.Text = "0, 0\n0.01, 0.9\n0.11, 0.7\n0.41, 0";
			current.Text = "0, 0\n0.01, 0.3\n0.11, 0.7\n0.41, 0";
			FocusLoss(draft);
			current.Text.Should().Contain("0.9");
			current.Text.Should().NotContain("0.3");
			envelope.Nodes[1].Value.Should().Be(0.9);
			workspace.Document.AudioRevision.Should().Be(revision + 2);
		}
		finally { host.Close(); }
	}

	[AvaloniaTest]
	public void DetachingEditorCommitsParameterFieldAndRawNodeDraft()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Leaving");
		NodeEnvelopeEditorControl editor = new(workspace, envelope, _ => { });
		Window host = new() { Width = 900, Height = 600, Content = editor };
		host.Show();
		try
		{
			Field<TextBox>(editor, "_nodesInput").Text =
				"0, 0\n0.01, 1.8\n0.11, 0.7\n0.41, 0";
			TextBox vmin = Field<TextBox>(editor, "_vmin");
			vmin.Text = "-3";
			uint audio = workspace.Document.AudioRevision;
			uint document = workspace.Document.DocumentRevision;
			host.Content = new TextBlock { Text = "Different view" };
			envelope.Vmin.Should().Be(-3);
			envelope.Nodes[1].Value.Should().Be(1.8);
			workspace.Document.AudioRevision.Should().Be(audio + 1);
			workspace.Document.DocumentRevision.Should().Be(document + 2);
		}
		finally { host.Close(); }
	}

	[AvaloniaTest]
	public void NodeTextHasNoSetButtonAndGridHasRequestedColumns()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Layout");
		NodeEnvelopeEditorControl editor = new(workspace, envelope, _ => { });
		StackPanel body = (StackPanel)editor.Content!;
		TextBox nodes = Field<TextBox>(editor, "_nodesInput");
		body.Children.Should().Contain(nodes);
		body.Children.OfType<Button>().Select(b => b.Content)
			.Should().NotContain("Set nodes");
		body.Children.OfType<Button>().Select(b => b.Content)
			.Should().NotContain("Reload shared envelope");
		Grid grid = body.Children.OfType<Grid>().Single();
		grid.MaxWidth.Should().Be(800);
		grid.ColumnDefinitions.Should().HaveCount(4);
		TextBox start = Field<TextBox>(editor, "_sustainStart");
		TextBox end = Field<TextBox>(editor, "_sustainEnd");
		Grid.GetRow(Field<ComboBox>(editor, "_loopMode")).Should().Be(0);
		Grid.GetRow(start).Should().Be(1);
		Grid.GetRow(end).Should().Be(1);
		Grid.GetColumn(start).Should().Be(1);
		Grid.GetColumn(end).Should().Be(3);
		StackPanel range = grid.Children.OfType<StackPanel>()
			.Single(x => x.Name == "EnvelopeValueRange");
		Grid.GetRow(range).Should().Be(2);
		Grid.GetColumn(range).Should().Be(0);
		Grid.GetColumnSpan(range).Should().Be(4);
		range.Children.OfType<StackPanel>().Should().HaveCount(2);
		range.Children.OfType<StackPanel>().Select(x =>
			x.Children.OfType<TextBlock>().Single().Text)
			.Should().Equal("Vmin", "Vmax");
		range.Children.OfType<ValueRangeLinkToggle>().Should().ContainSingle();
		range.Children.OfType<StackPanel>()
			.SelectMany(x => x.Children.OfType<TextBox>())
			.Should().Equal(Field<TextBox>(editor, "_vmin"),
				Field<TextBox>(editor, "_vmax"));
	}

	[AvaloniaTest]
	public void ActualNodeTextFocusLossCommitsValidTextAndInvalidTextIsNotApplied()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Focus");
		NodeEnvelopeEditorControl editor = new(workspace, envelope, _ => { });
		Window host = new() { Width = 900, Height = 900, Content = editor };
		host.Show();
		try
		{
			host.UpdateLayout();
			TextBox nodes = Field<TextBox>(editor, "_nodesInput");
			TextBox min = Field<TextBox>(editor, "_vmin");
			Assert.That(nodes.Focus(), Is.True);
			uint audio = workspace.Document.AudioRevision;
			nodes.Text = "0, 0\n0.01, 0.8\n0.11, 0.2\n0.41, 0";
			Assert.That(min.Focus(), Is.True);
			Assert.That(envelope.Nodes[1].Value, Is.EqualTo(0.8));
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audio + 1));
			Assert.That(nodes.Focus(), Is.True);
			nodes.Text = "invalid";
			Assert.That(min.Focus(), Is.True);
			Assert.That(envelope.Nodes[1].Value, Is.EqualTo(0.8));
			Assert.That(nodes.Text, Is.EqualTo("invalid"));
			Assert.That(editor.TryCommitPendingFields(), Is.False);
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(audio + 1));
		}
		finally { host.Close(); }
	}

	[AvaloniaTest]
	public void TextCaretAndGraphSelectionSynchronizeWithoutCommittingSelection()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Synchronization");
		NodeEnvelopeEditorControl editor = new(workspace, envelope, _ => { });
		Window host = new() { Width = 900, Height = 900, Content = editor };
		host.Show();
		try
		{
			host.UpdateLayout();
			var graph = Field<NodeEnvelopeGraphControl>(editor, "_graph");
			var surface = (Control)typeof(NodeEnvelopeGraphControl)
				.GetField("_surface", BindingFlags.Instance | BindingFlags.NonPublic)!
				.GetValue(graph)!;
			var nodes = Field<TextBox>(editor, "_nodesInput");
			uint revision = workspace.Document.AudioRevision;
			Assert.That(nodes.Focus(), Is.True);
			string accepted = nodes.Text!;
			int start = accepted.IndexOf('\n') + 1;
			int end = accepted.IndexOf('\n', start);
			nodes.CaretIndex = start + 1;
			Assert.That(graph.SelectedNodeIndex, Is.EqualTo(1));
			Assert.That(surface.Focus(), Is.True);
			Assert.That(nodes.SelectionStart, Is.EqualTo(start));
			Assert.That(nodes.SelectionEnd, Is.EqualTo(end));
			Assert.That(nodes.IsInactiveSelectionHighlightEnabled, Is.True);
			Assert.That(nodes.SelectionBrush, Is.EqualTo(Avalonia.Media.Brushes.Gray));
			surface.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent,
				Key = Key.Right, PhysicalKey = PhysicalKey.ArrowRight });
			Assert.That(graph.SelectedNodeIndex, Is.GreaterThan(1));
			Assert.That(nodes.SelectionStart, Is.GreaterThan(start));
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
			Assert.That(nodes.Focus(), Is.True);
			Assert.That(nodes.SelectionBrush, Is.Not.EqualTo(Avalonia.Media.Brushes.Gray));
			nodes.Text = "invalid";
			nodes.CaretIndex = 3;
			Assert.That(graph.SelectedNodeIndex, Is.EqualTo(-1));
			Assert.That(Field<TextBox>(editor, "_vmin").Focus(), Is.True);
			Assert.That(surface.IsEnabled, Is.False);
			Assert.That(GraphField<Button>(graph, "_replaceInvalid").IsVisible, Is.True);
			Assert.That(nodes.Text, Is.EqualTo("invalid"));
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
			Assert.That(nodes.Focus(), Is.True);
			nodes.Text = accepted;
		}
		finally { host.Close(); }
	}

	[AvaloniaTest]
	public void InactiveNodeHighlightDoesNotScrollEnclosingEditor()
	{
		DocumentWorkspace workspace = new();
		var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Scroll");
		var editor = new NodeEnvelopeEditorControl(workspace, envelope, _ => { });
		var scroll = new ScrollViewer { Content = editor };
		Window host = new() { Width = 900, Height = 280, Content = scroll };
		host.Show();
		try
		{
			host.UpdateLayout();
			var graph = Field<NodeEnvelopeGraphControl>(editor, "_graph");
			var nodes = Field<TextBox>(editor, "_nodesInput");
			var surface = GraphField<Control>(graph, "_surface");
			Assert.That(surface.Focus(), Is.True);
			host.UpdateLayout();
			scroll.Offset = new Avalonia.Vector(0, 0);
			host.UpdateLayout();
			var offset = scroll.Offset;
			uint revision = workspace.Document.AudioRevision;
			GraphSelect(graph, 1);
			// Model a delayed native TextPresenter request after selection.
			nodes.BringIntoView();
			host.UpdateLayout();
			Assert.That(scroll.Offset, Is.EqualTo(offset));
			Assert.That(nodes.SelectedText, Is.Not.Empty);
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
			surface.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent,
				Key = Key.Right, PhysicalKey = PhysicalKey.ArrowRight });
			host.UpdateLayout();
			Assert.That(scroll.Offset, Is.EqualTo(offset));
		}
		finally { host.Close(); }
	}

	[AvaloniaTest]
	public void CompactTextPreservesExactUnchangedCoordinatesAndSortsWithInertSlots()
	{
		DocumentWorkspace workspace = new();
		var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Precision");
		var editor = new NodeEnvelopeEditorControl(workspace, envelope, _ => { });
		var nodes = Field<TextBox>(editor, "_nodesInput");
		nodes.Text = "# attack\n0, 0\n0.1234567, 0.987654321\n\n# rest\n0.11, 0.7\n0.41, 0";
		Assert.That(editor.TryCommitPendingFields(), Is.True);
		Assert.That(envelope.Nodes[2].Time.Ticks, Is.EqualTo(1234567));
		Assert.That(envelope.Nodes[2].Value, Is.EqualTo(0.987654321));
		Assert.That(nodes.Text, Is.EqualTo("# attack\n0, 0\n0.11, 0.7\n\n# rest\n0.1235, 0.9877\n0.41, 0"));
		Assert.That(envelope.SustainStartIndex, Is.EqualTo(1));
		Assert.That(envelope.SustainEndIndex, Is.EqualTo(1));
		uint revision = workspace.Document.AudioRevision;
		Assert.That(editor.TryCommitPendingFields(), Is.True);
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
		nodes.Text = nodes.Text!.Replace("0.1235, 0.9877", "0.1235, 0.543210987");
		Assert.That(editor.TryCommitPendingFields(), Is.True);
		Assert.That(envelope.Nodes[2].Time.Ticks, Is.EqualTo(1234567));
		Assert.That(envelope.Nodes[2].Value, Is.EqualTo(0.543210987));
		nodes.Text = nodes.Text!.Replace("0.1235, 0.5432", "0.2, 0.5432");
		Assert.That(editor.TryCommitPendingFields(), Is.True);
		Assert.That(envelope.Nodes[2].Time, Is.EqualTo(TimeSpan.FromSeconds(0.2)));
		Assert.That(envelope.Nodes[2].Value, Is.EqualTo(0.543210987));
	}

	[AvaloniaTest]
	public void PartialInvalidLineRetainsBaselineAndSurvivesOtherGraphEdits()
	{
		DocumentWorkspace workspace = new();
		var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Partial");
		var editor = new NodeEnvelopeEditorControl(workspace, envelope, _ => { });
		var nodes = Field<TextBox>(editor, "_nodesInput");
		var graph = Field<NodeEnvelopeGraphControl>(editor, "_graph");
		var surface = GraphField<Control>(graph, "_surface");
		Window host = new() { Width = 900, Height = 900, Content = editor };
		host.Show();
		try
		{
			host.UpdateLayout();
			nodes.Text = "0, 0\n0.0123456, 0.987654321\n# hold\n0.11, 0.7\n0.41, 0";
			Assert.That(editor.TryCommitPendingFields(), Is.True);
			nodes.Text = nodes.Text!.Replace("0.0123, 0.9877", "0.0123, abc")
				.Replace("0.11, 0.7", "0.11, 0.4");
			uint revision = workspace.Document.AudioRevision;
			Assert.That(editor.TryCommitPendingFields(), Is.False);
			Assert.That(envelope.Nodes[1].Time.Ticks, Is.EqualTo(123456));
			Assert.That(envelope.Nodes[1].Value, Is.EqualTo(0.987654321));
			Assert.That(envelope.Nodes[2].Value, Is.EqualTo(0.4));
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 1));
			Assert.That(surface.IsEnabled, Is.True);
			Assert.That(surface.Focus(), Is.True);
			GraphSelect(graph, 1);
			revision = workspace.Document.AudioRevision;
			surface.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent,
				Key = Key.Up, PhysicalKey = PhysicalKey.ArrowUp, KeyModifiers = KeyModifiers.Shift });
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
			Assert.That(nodes.SelectedText, Is.EqualTo("0.0123, abc"));
			Assert.That(((ISolidColorBrush)nodes.SelectionBrush!).Color, Is.EqualTo(Colors.Red));
			GraphSelect(graph, 2);
			Assert.That(nodes.SelectionBrush, Is.EqualTo(Brushes.Gray));
			surface.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent,
				Key = Key.Up, PhysicalKey = PhysicalKey.ArrowUp, KeyModifiers = KeyModifiers.Shift });
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 1));
			Assert.That(nodes.Text, Does.Contain("0.0123, abc\n# hold"));
			Assert.That(editor.TryCommitPendingFields(), Is.False);
			nodes.Text = nodes.Text!.Replace("0.0123, abc", "0.0123, 0.75");
			Assert.That(editor.TryCommitPendingFields(), Is.True);
			Assert.That(envelope.Nodes[1].Time.Ticks, Is.EqualTo(123456));
			Assert.That(envelope.Nodes[1].Value, Is.EqualTo(0.75));
		}
		finally { host.Close(); }
	}

	[AvaloniaTest]
	public void StructuralRecoveryRequiresValidTextOrExplicitReplacement()
	{
		DocumentWorkspace workspace = new();
		var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Recovery");
		var editor = new NodeEnvelopeEditorControl(workspace, envelope, _ => { });
		var nodes = Field<TextBox>(editor, "_nodesInput");
		var graph = Field<NodeEnvelopeGraphControl>(editor, "_graph");
		var surface = GraphField<Control>(graph, "_surface");
		var replace = GraphField<Button>(graph, "_replaceInvalid");
		uint revision = workspace.Document.AudioRevision;
		string original = nodes.Text!;
		nodes.Text = original + "\n# draft\nbroken";
		Assert.That(editor.TryCommitPendingFields(), Is.False);
		Assert.That(surface.IsEnabled, Is.False);
		Assert.That(replace.IsVisible, Is.True);
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
		nodes.Text = nodes.Text!.Replace("broken", "0.5, 1");
		Assert.That(editor.TryCommitPendingFields(), Is.True);
		Assert.That(surface.IsEnabled, Is.True);
		Assert.That(replace.IsVisible, Is.False);
		Assert.That(envelope.Nodes.Count, Is.EqualTo(5));
		Assert.That(nodes.Text, Does.Contain("# draft\n0.5, 1"));
		nodes.Text += "\ninvalid";
		Assert.That(editor.TryCommitPendingFields(), Is.False);
		revision = workspace.Document.AudioRevision;
		replace.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		Assert.That(nodes.Text, Does.Not.Contain("invalid").And.Not.Contain("# draft"));
		Assert.That(surface.IsEnabled, Is.True);
		Assert.That(editor.TryCommitPendingFields(), Is.True);
		Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
	}

	[AvaloniaTest]
	public void DuplicateAndMissingZeroKeepInvalidLineWithoutPublishingInvalidCurve()
	{
		DocumentWorkspace workspace = new();
		var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Ordering");
		var editor = new NodeEnvelopeEditorControl(workspace, envelope, _ => { });
		var nodes = Field<TextBox>(editor, "_nodesInput");
		nodes.Text = "0.005, 0\n0.11, 1\n0.11, 0.7\n0.41, 0.2";
		Assert.That(editor.TryCommitPendingFields(), Is.False);
		Assert.That(envelope.Nodes[0].Time, Is.EqualTo(TimeSpan.Zero));
		Assert.That(envelope.Nodes[1].Time, Is.EqualTo(TimeSpan.FromSeconds(0.01)));
		Assert.That(envelope.Nodes[3].Value, Is.EqualTo(0.2));
		Assert.That(nodes.Text, Does.Contain("0.005, 0\n0.11, 1"));
		nodes.Text = nodes.Text!.Replace("0.005, 0", "0, 0").Replace("0.11, 1", "0.01, 1");
		Assert.That(editor.TryCommitPendingFields(), Is.True);
	}

	private static T GraphField<T>(NodeEnvelopeGraphControl graph, string name)
		=> (T)typeof(NodeEnvelopeGraphControl).GetField(name,
			BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(graph)!;

	private static void GraphSelect(NodeEnvelopeGraphControl graph, int index)
		=> typeof(NodeEnvelopeGraphControl).GetMethod("SelectNode",
			BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(graph, [index]);

	[AvaloniaTest]
	public void SaveAndBackFocusAndFlashFirstInvalidLineUsingFocusedThemeBrush()
	{
		DocumentWorkspace workspace = new();
		var envelope = EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Feedback");
		int backCount = 0;
		var standalone = new EnvelopeEditorControl(workspace, envelope, () => backCount++, _ => { });
		var editor = (NodeEnvelopeEditorControl)typeof(EnvelopeEditorControl)
			.GetField("_editor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(standalone)!;
		var nodes = Field<TextBox>(editor, "_nodesInput");
		var graph = Field<NodeEnvelopeGraphControl>(editor, "_graph");
		var surface = GraphField<Control>(graph, "_surface");
		var back = (Button)((DockPanel)((DockPanel)standalone.Content!).Children[0]).Children[0];
		Window host = new() { Width = 900, Height = 900, Content = standalone };
		host.Show();
		try
		{
			host.UpdateLayout();
			Assert.That(nodes.Focus(), Is.True);
			var normal = nodes.SelectionBrush;
			var target = ((ISolidColorBrush)normal!).Color;
			string accepted = nodes.Text!;
			nodes.Text = "# attack\n0, 0\n0.01, broken\n\n0.11, invalid\n0.41, 0";
			Assert.That(surface.Focus(), Is.True);
			uint revision = workspace.Document.AudioRevision;
			Assert.That(standalone.TryCommitPendingFields(), Is.False);
			Assert.That(nodes.IsFocused, Is.True);
			Assert.That(nodes.SelectedText, Is.EqualTo("0.01, broken"));
			Assert.That(graph.SelectedNodeIndex, Is.EqualTo(1));
			Assert.That(((ISolidColorBrush)nodes.SelectionBrush!).Color, Is.EqualTo(Colors.Red));
			void Advance(double seconds) => typeof(NodeEnvelopeEditorControl)
				.GetMethod("AdvanceInvalidFlashAt", BindingFlags.Instance | BindingFlags.NonPublic)!
				.Invoke(editor, [seconds]);
			Advance(0.5);
			Assert.That(((ISolidColorBrush)nodes.SelectionBrush!).Color, Is.EqualTo(Colors.Red));
			Advance(1.5);
			byte Half(byte a, byte b) => (byte)Math.Round((a + b) / 2.0);
			Assert.That(((ISolidColorBrush)nodes.SelectionBrush!).Color,
				Is.EqualTo(Color.FromArgb(Half(255, target.A), Half(255, target.R),
					Half(0, target.G), Half(0, target.B))));
			Advance(2);
			Assert.That(nodes.SelectionBrush, Is.EqualTo(normal));
			Assert.That(nodes.SelectedText, Is.EqualTo("0.01, broken"));

			nodes.Text = accepted + "\n# unmapped\nfirst broken\nsecond broken";
			Assert.That(back.Focus(), Is.True);
			back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			Assert.That(backCount, Is.Zero);
			Assert.That(nodes.IsFocused, Is.True);
			Assert.That(nodes.SelectedText, Is.EqualTo("first broken"));
			Assert.That(surface.IsEnabled, Is.False);
			Assert.That(((ISolidColorBrush)nodes.SelectionBrush!).Color, Is.EqualTo(Colors.Red));
			nodes.CaretIndex = 0;
			Assert.That(nodes.SelectionBrush, Is.EqualTo(normal),
				"changing selection cancels the focused flash");
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
			nodes.Text = accepted;
			Assert.That(back.Focus(), Is.True);
			back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			Assert.That(backCount, Is.EqualTo(1));
		}
		finally { host.Close(); }
	}

	[AvaloniaTest]
	public void StandaloneEditorBackButtonReturnsToDocumentNavigation()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Navigate");
		int backCount = 0;
		EnvelopeEditorControl editor = new(
			workspace, envelope, () => backCount++, _ => { });
		Window host = new() { Width = 800, Height = 700, Content = editor };
		host.Show();
		try
		{
			DockPanel root = (DockPanel)editor.Content!;
			DockPanel header = (DockPanel)root.Children[0];
			Button back = (Button)header.Children[0];
			back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
			backCount.Should().Be(1);
			workspace.Document.Objects[envelope.Id].Should().BeSameAs(envelope);
		}
		finally { host.Close(); }
	}

	private static T Field<T>(NodeEnvelopeEditorControl editor, string name)
		=> (T)typeof(NodeEnvelopeEditorControl).GetField(
			name, BindingFlags.Instance | BindingFlags.NonPublic)!
			.GetValue(editor)!;

	private static void Invoke(NodeEnvelopeEditorControl editor, string name)
		=> typeof(NodeEnvelopeEditorControl).GetMethod(
			name, BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(editor, []);

	private static void FocusLoss(Control control)
		=> control.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));
}

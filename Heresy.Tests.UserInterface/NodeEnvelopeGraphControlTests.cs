using System;
using System.Linq;
using System.Reflection;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Headless.NUnit;

using AwesomeAssertions;

using Heresy.Core.Envelopes;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.EnvelopeEditing;
using Heresy.UserInterface.Views;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class NodeEnvelopeGraphControlTests
{
	[AvaloniaTest]
	public void GraphCommitUpdatesSharedEnvelopeAndSynchronizesNodeList()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Shared");
		string? changed = null;
		NodeEnvelopeEditorControl editor = new(
			workspace, envelope, s => changed = s);
		NodeEnvelopeGraphControl graph =
			(NodeEnvelopeGraphControl)typeof(NodeEnvelopeEditorControl)
				.GetField("_graph",
					BindingFlags.Instance | BindingFlags.NonPublic)!
				.GetValue(editor)!;
		uint revision = workspace.Document.AudioRevision;
		EnvelopeNode[] nodes = envelope.Nodes.ToArray();
		nodes[1] = new EnvelopeNode(
			TimeSpan.FromMilliseconds(20), 2.5);
		NodeEnvelopeGraphEdit request =
			new(nodes, 2, 2, SelectedNodeIndex: 1);
		typeof(NodeEnvelopeGraphControl).GetMethod(
			"Commit", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(graph, [request]);
		envelope.Nodes[1].Value.Should().Be(2.5);
		envelope.Nodes[1].Time.Should().Be(TimeSpan.FromMilliseconds(20));
		graph.SelectedNodeIndex.Should().Be(1);
		workspace.Document.AudioRevision.Should().Be(revision + 1);
		changed.Should().Contain("Updated envelope");
		TextBox text = (TextBox)typeof(NodeEnvelopeEditorControl)
			.GetField("_nodesInput",
				BindingFlags.Instance | BindingFlags.NonPublic)!
			.GetValue(editor)!;
		text.Text.Should().Contain("0.02, 2.5");

		typeof(NodeEnvelopeGraphControl).GetMethod(
			"Commit", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(graph, [request]);
		workspace.Document.AudioRevision.Should().Be(revision + 1,
			"equivalent edits do not generate extra audio revisions");
	}

	[AvaloniaTest]
	public void MatchAppearsForSelectedDistinctEndpointAndCommitsOneValue()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Match test");
		EnvelopeDocumentEditor.UpdateNodeEnvelope(
			workspace, envelope, envelope.Nodes,
			1, 2, EnvelopeSustainLoopMode.PingPong);
		NodeEnvelopeEditorControl editor =
			new(workspace, envelope, _ => { });
		NodeEnvelopeGraphControl graph =
			(NodeEnvelopeGraphControl)typeof(NodeEnvelopeEditorControl)
				.GetField("_graph", BindingFlags.Instance
					| BindingFlags.NonPublic)!.GetValue(editor)!;
		Button match = (Button)typeof(NodeEnvelopeGraphControl)
			.GetField("_match", BindingFlags.Instance
				| BindingFlags.NonPublic)!.GetValue(graph)!;
		object surface = typeof(NodeEnvelopeGraphControl)
			.GetField("_surface", BindingFlags.Instance
				| BindingFlags.NonPublic)!.GetValue(graph)!;
		MethodInfo select = surface.GetType().GetMethod("Select")!;
		MethodInfo action = typeof(NodeEnvelopeGraphControl)
			.GetMethod("MatchSelected", BindingFlags.Instance
				| BindingFlags.NonPublic)!;
		match.IsVisible.Should().BeFalse();
		match.IsEnabled.Should().BeFalse();

		select.Invoke(surface, [1]);
		match.IsVisible.Should().BeTrue();
		match.IsEnabled.Should().BeTrue();
		double oldOpposite = envelope.Nodes[2].Value;
		TimeSpan oldTime = envelope.Nodes[1].Time;
		uint revision = workspace.Document.AudioRevision;
		action.Invoke(graph, []);
		envelope.Nodes[1].Value.Should().Be(oldOpposite);
		envelope.Nodes[1].Time.Should().Be(oldTime);
		envelope.Nodes[2].Value.Should().Be(oldOpposite);
		envelope.SustainStartIndex.Should().Be(1);
		envelope.SustainEndIndex.Should().Be(2);
		envelope.SustainLoopMode.Should().Be(EnvelopeSustainLoopMode.PingPong);
		workspace.Document.AudioRevision.Should().Be(revision + 1);
		match.IsVisible.Should().BeTrue();
		match.IsEnabled.Should().BeFalse();
		action.Invoke(graph, []);
		workspace.Document.AudioRevision.Should().Be(revision + 1);

		select.Invoke(surface, [2]);
		match.IsVisible.Should().BeTrue();
		match.IsEnabled.Should().BeFalse();
		select.Invoke(surface, [0]);
		match.IsVisible.Should().BeFalse();
		match.IsEnabled.Should().BeFalse();
		select.Invoke(surface, [-1]);
		match.IsVisible.Should().BeFalse();
	}

	[AvaloniaTest]
	public void MatchCanCopyTheOtherDirectionAndHidesForSingleNodeSustain()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Two ends");
		EnvelopeDocumentEditor.UpdateNodeEnvelope(
			workspace, envelope, envelope.Nodes,
			1, 2, EnvelopeSustainLoopMode.Forward);
		NodeEnvelopeGraphControl graph = new(workspace, envelope);
		Button match = (Button)typeof(NodeEnvelopeGraphControl)
			.GetField("_match", BindingFlags.Instance
				| BindingFlags.NonPublic)!.GetValue(graph)!;
		object surface = typeof(NodeEnvelopeGraphControl)
			.GetField("_surface", BindingFlags.Instance
				| BindingFlags.NonPublic)!.GetValue(graph)!;
		surface.GetType().GetMethod("Select")!.Invoke(surface, [2]);
		match.IsVisible.Should().BeTrue();
		match.IsEnabled.Should().BeTrue();
		uint revision = workspace.Document.AudioRevision;
		typeof(NodeEnvelopeGraphControl).GetMethod(
			"MatchSelected", BindingFlags.Instance
				| BindingFlags.NonPublic)!.Invoke(graph, []);
		envelope.Nodes[2].Value.Should().Be(1.0);
		envelope.Nodes[1].Value.Should().Be(1.0);
		workspace.Document.AudioRevision.Should().Be(revision + 1);

		EnvelopeDocumentEditor.UpdateNodeEnvelope(
			workspace, envelope, envelope.Nodes,
			2, 2, EnvelopeSustainLoopMode.Forward);
		graph.RefreshFromEnvelope();
		match.IsVisible.Should().BeFalse();
		match.IsEnabled.Should().BeFalse();
	}

	[AvaloniaTest]
	public void SustainBoundaryCommitUpdatesNumericFieldsAndOnlyOneAudioRevision()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Sustain");
		EnvelopeDocumentEditor.UpdateNodeEnvelope(
			workspace, envelope, envelope.Nodes,
			1, 2, EnvelopeSustainLoopMode.PingPong);
		NodeEnvelopeEditorControl editor =
			new(workspace, envelope, _ => { });
		NodeEnvelopeGraphControl graph =
			(NodeEnvelopeGraphControl)typeof(NodeEnvelopeEditorControl)
				.GetField("_graph", BindingFlags.Instance
					| BindingFlags.NonPublic)!.GetValue(editor)!;
		MethodInfo commit = typeof(NodeEnvelopeGraphControl)
			.GetMethod("Commit", BindingFlags.Instance
				| BindingFlags.NonPublic)!;
		uint revision = workspace.Document.AudioRevision;
		NodeEnvelopeGraphEdit region = new(envelope.Nodes,
			SustainStartIndex: 0, SustainEndIndex: 3,
			SelectedNodeIndex: -1);
		commit.Invoke(graph, [region]);
		envelope.SustainStartIndex.Should().Be(0);
		envelope.SustainEndIndex.Should().Be(3);
		workspace.Document.AudioRevision.Should().Be(revision + 1);
		((TextBox)typeof(NodeEnvelopeEditorControl)
			.GetField("_sustainStart", BindingFlags.Instance
				| BindingFlags.NonPublic)!.GetValue(editor)!)
			.Text.Should().Be("0");
		((TextBox)typeof(NodeEnvelopeEditorControl)
			.GetField("_sustainEnd", BindingFlags.Instance
				| BindingFlags.NonPublic)!.GetValue(editor)!)
			.Text.Should().Be("3");
		commit.Invoke(graph, [region]);
		workspace.Document.AudioRevision.Should().Be(revision + 1);
	}

	[AvaloniaTest]
	public void GuideHoverUsesDistinctCursorsAndFreezesCursorDuringDrag()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Hover");
		EnvelopeDocumentEditor.UpdateNodeEnvelope(workspace, envelope,
			envelope.Nodes, 1, 3, EnvelopeSustainLoopMode.Forward);
		NodeEnvelopeGraphControl graph = new(workspace, envelope);
		Control surface = (Control)typeof(NodeEnvelopeGraphControl)
			.GetField("_surface", BindingFlags.Instance
				| BindingFlags.NonPublic)!.GetValue(graph)!;
		surface.Measure(new Size(440, 250));
		surface.Arrange(new Rect(0, 0, 440, 250));
		NodeEnvelopeGraphGeometry geometry =
			(NodeEnvelopeGraphGeometry)surface.GetType()
				.GetMethod("Layout", BindingFlags.Instance
					| BindingFlags.NonPublic)!.Invoke(surface, [])!;
		Type type = surface.GetType();
		BindingFlags privateFlags = BindingFlags.NonPublic
			| BindingFlags.Instance;
		BindingFlags staticFlags = BindingFlags.NonPublic
			| BindingFlags.Static;
		object endpoint = type.GetField("EndpointCursor", staticFlags)!
			.GetValue(null)!;
		object range = type.GetField("RangeCursor", staticFlags)!
			.GetValue(null)!;
		object normal = type.GetField("NormalCursor", staticFlags)!
			.GetValue(null)!;
		MethodInfo hover = type.GetMethod(
			"UpdateHoverCursor", privateFlags)!;
		// Keep cursor tests away from node dots, which intentionally
		// take precedence over their vertical guide hit regions.
		double y = (geometry.Top + geometry.Bottom) / 2;

		hover.Invoke(surface, [new Point(geometry.Point(1).X, y)]);
		surface.Cursor.Should().BeSameAs(endpoint);
		hover.Invoke(surface, [new Point(geometry.Point(2).X, y)]);
		surface.Cursor.Should().BeSameAs(range);
		hover.Invoke(surface, [new Point(geometry.Point(2).X + 2.01, y)]);
		surface.Cursor.Should().BeSameAs(normal);
		hover.Invoke(surface, [new Point(geometry.Point(3).X, y)]);
		surface.Cursor.Should().BeSameAs(endpoint);

		type.GetField("_dragGuide", privateFlags)!.SetValue(surface, 3);
		hover.Invoke(surface, [new Point(geometry.Point(2).X, y)]);
		surface.Cursor.Should().BeSameAs(endpoint,
			"cursor remains as it was at drag start");
		type.GetMethod("CancelDrag")!.Invoke(surface, []);
		surface.Cursor.Should().BeSameAs(normal);
	}

	[AvaloniaTest]
	public void SustainPreviewMovesCrossingEndpointAndAcceptsInteriorRangeOrigin()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Ranges");
		EnvelopeDocumentEditor.UpdateNodeEnvelope(workspace, envelope,
			envelope.Nodes, 1, 3, EnvelopeSustainLoopMode.Forward);
		NodeEnvelopeGraphControl graph = new(workspace, envelope);
		object surface = typeof(NodeEnvelopeGraphControl)
			.GetField("_surface", BindingFlags.Instance
				| BindingFlags.NonPublic)!.GetValue(graph)!;
		Type type = surface.GetType();
		BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
		NodeEnvelopeGraphGeometry geometry = new(envelope.Nodes,
			440, 250, envelope.Vmin, envelope.Vmax);
		uint revision = workspace.Document.AudioRevision;
		void Set(string field, object value) =>
			type.GetField(field, flags)!.SetValue(surface, value);
		int Preview(string field) =>
			(int)type.GetField(field, flags)!.GetValue(surface)!;
		void Start(int origin)
		{
			Set("_dragGuide", origin);
			Set("_dragNode", -1);
			Set("_originalSustainStart", 1);
			Set("_originalSustainEnd", 3);
			Set("_fixedLayout", geometry);
			Set("_press", new Point(geometry.Point(origin).X,
				geometry.Top + 10));
			Set("_dragMoved", false);
		}
		void Move(int target) => type.GetMethod(
			"UpdateDraggedPosition", flags)!.Invoke(surface,
				[new Point(geometry.Point(target).X, geometry.Top + 10)]);

		Start(1);
		Move(3);
		Preview("_previewSustainStart").Should().Be(3);
		Preview("_previewSustainEnd").Should().Be(3);
		type.GetMethod("CancelDrag")!.Invoke(surface, []);
		Start(1);
		Move(0);
		Preview("_previewSustainStart").Should().Be(0);
		Preview("_previewSustainEnd").Should().Be(3);
		type.GetMethod("CancelDrag")!.Invoke(surface, []);

		// Starting on guide 2 (inside [1,3]) must replace the range.
		Start(2);
		Move(0);
		Preview("_previewSustainStart").Should().Be(0);
		Preview("_previewSustainEnd").Should().Be(2);
		workspace.Document.AudioRevision.Should().Be(revision,
			"previews never commit audio changes");
		type.GetMethod("CancelDrag")!.Invoke(surface, []);
		Preview("_previewSustainStart").Should().Be(1);
		Preview("_previewSustainEnd").Should().Be(3);
	}

	[AvaloniaTest]
	public void CancelledSustainDragRestoresPreviewWithoutDocumentMutation()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Cancel");
		NodeEnvelopeGraphControl graph = new(workspace, envelope);
		object surface = typeof(NodeEnvelopeGraphControl)
			.GetField("_surface", BindingFlags.Instance
				| BindingFlags.NonPublic)!.GetValue(graph)!;
		Type type = surface.GetType();
		BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
		uint revision = workspace.Document.AudioRevision;
		type.GetField("_dragGuide", flags)!.SetValue(surface, 0);
		type.GetField("_previewSustainStart", flags)!.SetValue(surface, 0);
		type.GetField("_previewSustainEnd", flags)!.SetValue(surface, 3);
		type.GetProperty("IsDragging")!.GetValue(surface)
			.Should().Be(true);
		type.GetMethod("CancelDrag")!.Invoke(surface, []);
		type.GetProperty("IsDragging")!.GetValue(surface)
			.Should().Be(false);
		type.GetField("_previewSustainStart", flags)!.GetValue(surface)
			.Should().Be(envelope.SustainStartIndex);
		type.GetField("_previewSustainEnd", flags)!.GetValue(surface)
			.Should().Be(envelope.SustainEndIndex);
		workspace.Document.AudioRevision.Should().Be(revision);
	}

	[AvaloniaTest]
	public void NodeCoordinateHoverTracksPointerWithoutChangingSong()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Hover coordinates");
		NodeEnvelopeGraphControl graph = new(workspace, envelope);
		Control surface = (Control)typeof(NodeEnvelopeGraphControl)
			.GetField("_surface", BindingFlags.Instance
				| BindingFlags.NonPublic)!.GetValue(graph)!;
		Window host = new() { Width = 550, Height = 370, Content = graph };
		host.Show();
		try
		{
			BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
			NodeEnvelopeGraphGeometry geometry =
				(NodeEnvelopeGraphGeometry)surface.GetType()
					.GetMethod("Layout", flags)!.Invoke(surface, [])!;
			uint before = workspace.Document.AudioRevision;
			var (x, y) = geometry.Point(1);
			host.MouseMove(new Point(x, y));
			Point? hovered = (Point?)surface.GetType()
				.GetField("_hoverPointer", flags)!.GetValue(surface);
			Assert.That(hovered, Is.Not.Null);
			Assert.That(geometry.HitNodes(hovered!.Value.X, hovered.Value.Y),
				Does.Contain(1));
			Assert.That(NodeEnvelopeGraphScale.NodeCoordinates(envelope.Nodes[1]),
				Does.Contain("t=0.01"));

			Point elsewhere = new(geometry.Right - 6, geometry.Top + 6);
			host.MouseMove(elsewhere);
			Point? moved = (Point?)surface.GetType()
				.GetField("_hoverPointer", flags)!.GetValue(surface);
			Assert.That(moved, Is.Not.Null);
			Assert.That(geometry.HitNodes(moved!.Value.X, moved.Value.Y),
				Is.Empty, "the overlay has no matching card once pointer leaves a dot");
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(before),
				"hover annotations must never change the Envelope");
		}
		finally { host.Close(); }
	}

	[AvaloniaTest]
	public void HeadlessPointerDragSelectsAndAdjustsSustainBounds()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Pointer");
		NodeEnvelopeGraphControl graph = new(workspace, envelope);
		Control surface = (Control)typeof(NodeEnvelopeGraphControl)
			.GetField("_surface", BindingFlags.Instance
				| BindingFlags.NonPublic)!.GetValue(graph)!;
		Window host = new() { Width = 550, Height = 370, Content = graph };
		host.Show();
		try
		{
			NodeEnvelopeGraphGeometry geometry =
				(NodeEnvelopeGraphGeometry)surface.GetType()
					.GetMethod("Layout", BindingFlags.Instance
						| BindingFlags.NonPublic)!.Invoke(surface, [])!;
			Point GuidePosition(int i)
			{
				var (x, dotY) = geometry.Point(i);
				double y = geometry.Top + 8;
				if (Math.Abs(y - dotY) < 10)
					y = geometry.Bottom - 8;
				return surface.TranslatePoint(new Point(x, y), host)!.Value;
			}
			void Drag(int from, int to)
			{
				Point a = GuidePosition(from);
				Point b = GuidePosition(to);
				host.MouseMove(a);
				host.MouseDown(a, MouseButton.Left);
				host.MouseMove(b);
				host.MouseUp(b, MouseButton.Left);
			}
			uint revision = workspace.Document.AudioRevision;
			Drag(0, 3); // Replace the original one-node sustain.
			envelope.SustainStartIndex.Should().Be(0);
			envelope.SustainEndIndex.Should().Be(3);
			workspace.Document.AudioRevision.Should().Be(revision + 1);
			Drag(3, 2); // Move right boundary first, using a new origin.
			envelope.SustainStartIndex.Should().Be(0);
			envelope.SustainEndIndex.Should().Be(2);
			Drag(0, 1); // Now move left boundary without a same-guide double-click.
			envelope.SustainStartIndex.Should().Be(1);
			envelope.SustainEndIndex.Should().Be(2);
			workspace.Document.AudioRevision.Should().Be(revision + 3);
			Drag(3, 3); // Self drag of an outside guide cannot replace region.
			envelope.SustainStartIndex.Should().Be(1);
			envelope.SustainEndIndex.Should().Be(2);
			workspace.Document.AudioRevision.Should().Be(revision + 3);
		}
		finally { host.Close(); }
	}

	[AvaloniaTest]
	public void NodeDragCtrlTransitionsImmediatelyReprojectWithoutMouseMotion()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Ctrl drag");
		NodeEnvelopeGraphControl graph = new(workspace, envelope);
		Control surface = (Control)typeof(NodeEnvelopeGraphControl)
			.GetField("_surface", BindingFlags.Instance
				| BindingFlags.NonPublic)!.GetValue(graph)!;
		Window host = new() { Width = 550, Height = 370, Content = graph };
		host.Show();
		try
		{
			BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
			Type type = surface.GetType();
			NodeEnvelopeGraphGeometry layout =
				(NodeEnvelopeGraphGeometry)type.GetMethod("Layout", flags)!
					.Invoke(surface, [])!;
			EnvelopeNode[] Preview() => (EnvelopeNode[])type
				.GetField("_previewNodes", flags)!.GetValue(surface)!;
			var (x, y) = layout.Point(2);
			Point start = surface.TranslatePoint(new Point(x, y), host)!.Value;
			Point outside = surface.TranslatePoint(
				new Point(x + 12, layout.Y(1.07)), host)!.Value;
			uint revision = workspace.Document.AudioRevision;
			host.MouseMove(start);
			host.MouseDown(start, MouseButton.Left);
			host.MouseMove(outside);
			Preview()[2].Value.Should().BeApproximately(1, 1e-10,
				"default node dragging clamps to Vmax");
			TimeSpan draggedTime = Preview()[2].Time;
			envelope.Nodes[2].Value.Should().Be(0.7,
				"the pointer preview must not commit the Envelope");

			host.KeyPress(Key.LeftCtrl, RawInputModifiers.Control,
				PhysicalKey.ControlLeft, null);
			Preview()[2].Value.Should().BeApproximately(1.07, 1e-10,
				"pressing Ctrl must reproject the stationary pointer");
			Preview()[2].Time.Should().Be(draggedTime);
			host.KeyRelease(Key.LeftCtrl, RawInputModifiers.None,
				PhysicalKey.ControlLeft, null);
			Preview()[2].Value.Should().BeApproximately(1, 1e-10,
				"releasing Ctrl must snap immediately without a mouse event");
			Preview()[2].Time.Should().Be(draggedTime);
			host.KeyPress(Key.LeftCtrl, RawInputModifiers.Control,
				PhysicalKey.ControlLeft, null);
			Preview()[2].Value.Should().BeApproximately(1.07, 1e-10);
			workspace.Document.AudioRevision.Should().Be(revision,
				"modifier transitions only affect the drag preview");
			host.MouseUp(outside, MouseButton.Left, RawInputModifiers.Control);
			envelope.Nodes[2].Value.Should().BeApproximately(1.07, 1e-10);
			envelope.Nodes[2].Time.Should().Be(draggedTime);
			workspace.Document.AudioRevision.Should().Be(revision + 1,
				"a captured drag is a single atomic edit");
			host.KeyRelease(Key.LeftCtrl, RawInputModifiers.None,
				PhysicalKey.ControlLeft, null);
		}
		finally { host.Close(); }
	}

	[AvaloniaTest]
	public void NodeDragCtrlHeldFromPressAllowsBelowVminAndCancellationRestoresOriginal()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Ctrl start");
		NodeEnvelopeGraphControl graph = new(workspace, envelope);
		Control surface = (Control)typeof(NodeEnvelopeGraphControl)
			.GetField("_surface", BindingFlags.Instance
				| BindingFlags.NonPublic)!.GetValue(graph)!;
		Window host = new() { Width = 550, Height = 370, Content = graph };
		host.Show();
		try
		{
			BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
			Type type = surface.GetType();
			NodeEnvelopeGraphGeometry layout =
				(NodeEnvelopeGraphGeometry)type.GetMethod("Layout", flags)!
					.Invoke(surface, [])!;
			EnvelopeNode[] Preview() => (EnvelopeNode[])type
				.GetField("_previewNodes", flags)!.GetValue(surface)!;
			var (x, y) = layout.Point(2);
			Point start = surface.TranslatePoint(new Point(x, y), host)!.Value;
			Point outside = surface.TranslatePoint(
				new Point(x + 12, layout.Y(-0.07)), host)!.Value;
			uint revision = workspace.Document.AudioRevision;
			host.MouseMove(start, RawInputModifiers.Control);
			host.MouseDown(start, MouseButton.Left, RawInputModifiers.Control);
			host.MouseMove(outside, RawInputModifiers.Control);
			Preview()[2].Value.Should().BeApproximately(-0.07, 1e-10,
				"Ctrl held at drag start bypasses Vmin");
			type.GetMethod("CancelDrag")!.Invoke(surface, []);
			Preview()[2].Should().Be(envelope.Nodes[2]);
			workspace.Document.AudioRevision.Should().Be(revision,
				"lost capture/cancellation must discard the entire preview");
		}
		finally { host.Close(); }
	}

	[AvaloniaTest]
	public void KeyboardNavigationAndNudgesCommitThroughSharedEditor()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition env =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Keyboard");
		EnvelopeDocumentEditor.UpdateNodeEnvelope(workspace, env,
			new EnvelopeNode[]
			{
				new(TimeSpan.Zero, 0),
				new(TimeSpan.FromSeconds(1), 1),
				new(TimeSpan.FromSeconds(2), 0.5),
				new(TimeSpan.FromSeconds(3), 0),
			}, 1, 2, EnvelopeSustainLoopMode.Forward);
		NodeEnvelopeGraphControl graph = new(workspace, env);
		Control surface = (Control)typeof(NodeEnvelopeGraphControl)
			.GetField("_surface", BindingFlags.Instance
				| BindingFlags.NonPublic)!.GetValue(graph)!;
		Button before = new() { Content = "Before" };
		Button after = new() { Content = "After" };
		Window host = new() { Width = 650, Height = 500,
			Content = new StackPanel { Children = { before, graph, after } } };
		host.Show();
		try
		{
			host.UpdateLayout();
			Assert.That(surface.Focus(), Is.True);
			Assert.That(graph.SelectedNodeIndex, Is.EqualTo(0));
			uint revision = workspace.Document.AudioRevision;
			void Press(Key key, RawInputModifiers mods, PhysicalKey physical)
			{
				host.KeyPress(key, mods, physical, null);
				host.KeyRelease(key, mods, physical, null);
			}
			Press(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight);
			Assert.That(graph.SelectedNodeIndex, Is.EqualTo(1));
			Press(Key.PageDown, RawInputModifiers.None, PhysicalKey.NumPad3);
			Assert.That(graph.SelectedNodeIndex, Is.EqualTo(2));
			Press(Key.Home, RawInputModifiers.None, PhysicalKey.NumPad7);
			Assert.That(graph.SelectedNodeIndex, Is.EqualTo(1));
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision));
			var layout = (NodeEnvelopeGraphGeometry)surface.GetType().GetMethod(
				"Layout", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(surface, [])!;
			var expected = layout.NudgePixels(1, 0, -1, 1);
			Press(Key.Up, RawInputModifiers.Alt, PhysicalKey.ArrowUp);
			Assert.That(env.Nodes[1], Is.EqualTo(expected));
			layout = (NodeEnvelopeGraphGeometry)surface.GetType().GetMethod(
				"Layout", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(surface, [])!;
			expected = layout.NudgePixels(1, 1, 1, 25);
			Press(Key.NumPad3, RawInputModifiers.Shift, PhysicalKey.NumPad3);
			Assert.That(env.Nodes[1], Is.EqualTo(expected));
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 2));
			Assert.That(env.SustainStartIndex, Is.EqualTo(1));
			Assert.That(env.SustainEndIndex, Is.EqualTo(2));
			Press(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab);
			Assert.That(surface.IsFocused, Is.False);
			Assert.That(graph.SelectedNodeIndex, Is.EqualTo(1));
			Assert.That(surface.Focus(), Is.True);
			Press(Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab);
			Assert.That(before.IsFocused, Is.True);
		}
		finally { host.Close(); }
	}

	[TestCase(Key.NumPad2, Key.Down, PhysicalKey.NumPad2, 0, 1)]
	[TestCase(Key.NumPad4, Key.Left, PhysicalKey.NumPad4, -1, 0)]
	[TestCase(Key.NumPad6, Key.Right, PhysicalKey.NumPad6, 1, 0)]
	[TestCase(Key.NumPad8, Key.Up, PhysicalKey.NumPad8, 0, -1)]
	public void CardinalKeypadDirectionsAreIndependentOfNumLock(
		Key numeric, Key navigation, PhysicalKey physical, int x, int y)
	{
		MethodInfo direction = typeof(NodeEnvelopeGraphControl).Assembly
			.GetType("Heresy.UserInterface.Views.NodeEnvelopeGraphSurface")!
			.GetMethod("Direction", BindingFlags.Static | BindingFlags.NonPublic)!;
		Assert.That(direction.Invoke(null, [numeric, physical]), Is.EqualTo((x, y)));
		Assert.That(direction.Invoke(null, [navigation, physical]), Is.EqualTo((x, y)));
		Assert.That(direction.Invoke(null, [numeric, default(PhysicalKey)]),
			Is.EqualTo((x, y)));
	}

	[AvaloniaTest]
	public void SharedGraphValueGuidesRefreshAfterChangingDisplayLimitsAndResize()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Limits");
		NodeEnvelopeGraphControl graph = new(workspace, envelope);
		Control surface = (Control)typeof(NodeEnvelopeGraphControl)
			.GetField("_surface", BindingFlags.Instance
				| BindingFlags.NonPublic)!.GetValue(graph)!;
		surface.Measure(new Size(440, 250));
		surface.Arrange(new Rect(0, 0, 440, 250));
		MethodInfo layout = surface.GetType().GetMethod("Layout",
			BindingFlags.Instance | BindingFlags.NonPublic)!;
		NodeEnvelopeGraphGeometry before =
			(NodeEnvelopeGraphGeometry)layout.Invoke(surface, [])!;
		uint audio = workspace.Document.AudioRevision;
		uint document = workspace.Document.DocumentRevision;

		EnvelopeDocumentEditor.UpdateNodeEnvelopeDisplayRange(
			workspace, envelope, -12, 30);
		graph.RefreshFromEnvelope();
		NodeEnvelopeGraphGeometry after =
			(NodeEnvelopeGraphGeometry)layout.Invoke(surface, [])!;
		after.ValueLimitGuideYs.MinY.Should().BeApproximately(after.Y(-12), 1e-10);
		after.ValueLimitGuideYs.MaxY.Should().BeApproximately(after.Y(30), 1e-10);
		after.Y(0).Should().NotBe(before.Y(0),
			"the graph must use the newly committed numerical value transform");
		after.ValueLimitGuideYs.MinY.Should().BeLessThan(after.Bottom);
		after.ValueLimitGuideYs.MaxY.Should().BeGreaterThan(after.Top);
		workspace.Document.AudioRevision.Should().Be(audio,
			"changing the visual value bounds is not a sound edit");
		workspace.Document.DocumentRevision.Should().Be(document + 1);

		// The surface has an explicit default Height=250; update the
		// control's height before arranging a genuinely larger viewport.
		surface.Height = 400;
		surface.Measure(new Size(440, 400));
		surface.Arrange(new Rect(0, 0, 440, 400));
		NodeEnvelopeGraphGeometry taller =
			(NodeEnvelopeGraphGeometry)layout.Invoke(surface, [])!;
		taller.ValueLimitGuideYs.MinY.Should()
			.BeGreaterThan(after.ValueLimitGuideYs.MinY);
		taller.ValueLimitGuideYs.MaxY.Should()
			.BeGreaterThan(after.ValueLimitGuideYs.MaxY);
		workspace.Document.AudioRevision.Should().Be(audio,
			"resizing the viewport cannot affect playback");
	}

	[AvaloniaTest]
	public void ZoomOutTimeDomainPersistsUntilFitButtonIsInvoked()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Sticky time");
		NodeEnvelopeGraphControl graph = new(workspace, envelope);
		graph.Measure(new Avalonia.Size(460, 310));
		graph.Arrange(new Avalonia.Rect(0, 0, 460, 310));
		Type type = typeof(NodeEnvelopeGraphControl);
		BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
		Button fit = (Button)type.GetField("_fit", flags)!.GetValue(graph)!;
		object surface = type.GetField("_surface", flags)!.GetValue(graph)!;
		Control surfaceControl = (Control)surface;
		surfaceControl.Measure(new Avalonia.Size(460, 250));
		surfaceControl.Arrange(new Avalonia.Rect(0, 0, 460, 250));
		Type surfaceType = surface.GetType();
		System.Reflection.FieldInfo domain = surfaceType.GetField(
			"_timeDomainTicks", flags)!;
		long initial = (long)domain.GetValue(surface)!;
		initial.Should().Be(envelope.Nodes[^1].Time.Ticks);
		fit.Content.Should().Be("↔");
		fit.IsVisible.Should().BeFalse();

		EnvelopeNode[] shortened = envelope.Nodes.ToArray();
		shortened[^1] = shortened[^1] with
		{
			Time = TimeSpan.FromMilliseconds(250),
		};
		NodeEnvelopeGraphEdit edit = new(
			shortened, envelope.SustainStartIndex,
			envelope.SustainEndIndex, -1);
		type.GetMethod("Commit", flags)!.Invoke(graph, [edit]);
		((long)domain.GetValue(surface)!).Should().Be(initial,
			"shrinking the final node must retain the zoomed-out time domain");
		fit.IsVisible.Should().BeTrue();
		uint audioBeforeFit = workspace.Document.AudioRevision;
		surfaceType.GetMethod("FitTimeDomain")!.Invoke(surface, []);
		((long)domain.GetValue(surface)!).Should()
			.Be(shortened[^1].Time.Ticks);
		fit.IsVisible.Should().BeFalse();
		workspace.Document.AudioRevision.Should().Be(audioBeforeFit,
			"zoom adjustments never change the actual envelope");

		shortened[^1] = shortened[^1] with
		{
			Time = TimeSpan.FromMilliseconds(750),
		};
		type.GetMethod("Commit", flags)!.Invoke(graph, [new NodeEnvelopeGraphEdit(
			shortened, envelope.SustainStartIndex,
			envelope.SustainEndIndex, -1)]);
		((long)domain.GetValue(surface)!).Should()
			.Be(shortened[^1].Time.Ticks,
				"the domain must expand when the final node passes its edge");
		fit.IsVisible.Should().BeFalse();
	}

	[AvaloniaTest]
	public void DoubleClickInsertFollowedImmediatelyByDragDoesNotDeleteNewNode()
		=> VerifyConsecutiveClickPairs(dragThirdPress: true);

	[AvaloniaTest]
	public void FourConsecutiveClicksInsertThenDeleteWithTwoNonoverlappingPairs()
		=> VerifyConsecutiveClickPairs(dragThirdPress: false);

	private static void VerifyConsecutiveClickPairs(bool dragThirdPress)
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Click pairs");
		EnvelopeEditorControl editor = new(workspace, envelope, () => { }, _ => { });
		BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
		var child = (NodeEnvelopeEditorControl)typeof(EnvelopeEditorControl)
			.GetField("_editor", flags)!.GetValue(editor)!;
		var graph = (NodeEnvelopeGraphControl)typeof(NodeEnvelopeEditorControl)
			.GetField("_graph", flags)!.GetValue(child)!;
		Control surface = (Control)typeof(NodeEnvelopeGraphControl)
			.GetField("_surface", flags)!.GetValue(graph)!;
		Window host = new() { Width = 900, Height = 850, Content = editor };
		host.Show();
		try
		{
			host.UpdateLayout();
			var geometry = (NodeEnvelopeGraphGeometry)surface.GetType()
				.GetMethod("Layout", flags)!.Invoke(surface, [])!;
			var (x0, y0) = geometry.Point(2);
			var (x1, y1) = geometry.Point(3);
			double x = (x0 + x1) / 2, y = (y0 + y1) / 2;
			Point at = surface.TranslatePoint(new Point(x, y), host)!.Value;
			Point finish = surface.TranslatePoint(new Point(x, y - 20), host)!.Value;
			EnvelopeNode[] original = envelope.Nodes.ToArray();
			uint revision = workspace.Document.AudioRevision;
			void Click()
			{
				host.MouseDown(at, MouseButton.Left);
				host.MouseUp(at, MouseButton.Left);
			}
			host.MouseMove(at);
			Click();
			Assert.That(envelope.Nodes, Has.Count.EqualTo(4));
			Click();
			Assert.That(envelope.Nodes, Has.Count.EqualTo(5));
			EnvelopeNode[] inserted = envelope.Nodes.ToArray();
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 1));
			host.MouseDown(at, MouseButton.Left);
			Assert.That(envelope.Nodes, Is.EqualTo(inserted),
				"the third press belongs to a new click pair");
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 1));
			if (dragThirdPress)
			{
				host.MouseMove(finish);
				Assert.That(envelope.Nodes, Is.EqualTo(inserted), "drag only previews");
				host.MouseUp(finish, MouseButton.Left);
				Assert.That(envelope.Nodes, Has.Count.EqualTo(5));
				Assert.That(envelope.Nodes[3].Value, Is.Not.EqualTo(inserted[3].Value));
			}
			else
			{
				host.MouseUp(at, MouseButton.Left);
				Click();
				Assert.That(envelope.Nodes, Is.EqualTo(original),
					"the fourth press completes the second double-click");
			}
			Assert.That(workspace.Document.AudioRevision, Is.EqualTo(revision + 2));
			editor.ReplayHistory(false);
			Assert.That(envelope.Nodes, Is.EqualTo(inserted));
			editor.ReplayHistory(false);
			Assert.That(envelope.Nodes, Is.EqualTo(original));
			Assert.That(editor.CanUndo, Is.False);
		}
		finally { host.Close(); }
	}

	[AvaloniaTest]
	public void GraphDeletionOfSelectedNodePreservesSustainIndicesAndRevision()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Curve");
		NodeEnvelopeGraphControl graph = new(workspace, envelope);
		uint revision = workspace.Document.AudioRevision;
		NodeEnvelopeGraphEdit deletion = NodeEnvelopeGraphGeometry.Delete(
			envelope.Nodes, 2, envelope.SustainStartIndex,
			envelope.SustainEndIndex)!;

		typeof(NodeEnvelopeGraphControl).GetMethod(
			"Commit", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(graph, [deletion]);
		envelope.Nodes.Should().HaveCount(3);
		envelope.SustainStartIndex.Should().Be(2);
		envelope.SustainEndIndex.Should().Be(2);
		graph.SelectedNodeIndex.Should().Be(-1);
		workspace.Document.AudioRevision.Should().Be(revision + 1);
	}
}

using System;
using System.Linq;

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

using Heresy.UserInterface.Keyboard;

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
			editor._graph;
		uint revision = workspace.Document.AudioRevision;
		EnvelopeNode[] nodes = envelope.Nodes.ToArray();
		nodes[1] = new EnvelopeNode(
			TimeSpan.FromMilliseconds(20), 2.5);
		NodeEnvelopeGraphEdit request =
			new(nodes, 2, 2, SelectedNodeIndex: 1);
		graph.Commit(request);
		envelope.Nodes[1].Value.Should().Be(2.5);
		envelope.Nodes[1].Time.Should().Be(TimeSpan.FromMilliseconds(20));
		graph.SelectedNodeIndex.Should().Be(1);
		workspace.Document.AudioRevision.Should().Be(revision + 1);
		changed.Should().Contain("Updated envelope");
		TextBox text = editor._nodesInput;
		text.Text.Should().Contain("0.02, 2.5");

		graph.Commit(request);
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
			editor._graph;
		Button match = graph._match;
		var surface = graph._surface;
		match.IsVisible.Should().BeFalse();
		match.IsEnabled.Should().BeFalse();

		surface.Select(1);
		match.IsVisible.Should().BeTrue();
		match.IsEnabled.Should().BeTrue();
		double oldOpposite = envelope.Nodes[2].Value;
		TimeSpan oldTime = envelope.Nodes[1].Time;
		uint revision = workspace.Document.AudioRevision;
		graph.MatchSelected();
		envelope.Nodes[1].Value.Should().Be(oldOpposite);
		envelope.Nodes[1].Time.Should().Be(oldTime);
		envelope.Nodes[2].Value.Should().Be(oldOpposite);
		envelope.SustainStartIndex.Should().Be(1);
		envelope.SustainEndIndex.Should().Be(2);
		envelope.SustainLoopMode.Should().Be(EnvelopeSustainLoopMode.PingPong);
		workspace.Document.AudioRevision.Should().Be(revision + 1);
		match.IsVisible.Should().BeTrue();
		match.IsEnabled.Should().BeFalse();
		graph.MatchSelected();
		workspace.Document.AudioRevision.Should().Be(revision + 1);

		surface.Select(2);
		match.IsVisible.Should().BeTrue();
		match.IsEnabled.Should().BeFalse();
		surface.Select(0);
		match.IsVisible.Should().BeFalse();
		match.IsEnabled.Should().BeFalse();
		surface.Select(-1);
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
		Button match = graph._match;
		var surface = graph._surface;
		surface.Select(2);
		match.IsVisible.Should().BeTrue();
		match.IsEnabled.Should().BeTrue();
		uint revision = workspace.Document.AudioRevision;
		graph.MatchSelected();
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
			editor._graph;
		uint revision = workspace.Document.AudioRevision;
		NodeEnvelopeGraphEdit region = new(envelope.Nodes,
			SustainStartIndex: 0, SustainEndIndex: 3,
			SelectedNodeIndex: -1);
		graph.Commit(region);
		envelope.SustainStartIndex.Should().Be(0);
		envelope.SustainEndIndex.Should().Be(3);
		workspace.Document.AudioRevision.Should().Be(revision + 1);
		editor._sustainStart
			.Text.Should().Be("0");
		editor._sustainEnd
			.Text.Should().Be("3");
		graph.Commit(region);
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
		var surface = graph._surface;
		surface.Measure(new Size(440, 250));
		surface.Arrange(new Rect(0, 0, 440, 250));
		NodeEnvelopeGraphGeometry geometry =
			surface.Layout()!;
		var endpoint = NodeEnvelopeGraphSurface.EndpointCursor;
		var range = NodeEnvelopeGraphSurface.RangeCursor;
		var normal = NodeEnvelopeGraphSurface.NormalCursor;
		// Keep cursor tests away from node dots, which intentionally
		// take precedence over their vertical guide hit regions.
		double y = (geometry.Top + geometry.Bottom) / 2;

		surface.UpdateHoverCursor(new Point(geometry.Point(1).X, y));
		surface.Cursor.Should().BeSameAs(endpoint);
		surface.UpdateHoverCursor(new Point(geometry.Point(2).X, y));
		surface.Cursor.Should().BeSameAs(range);
		surface.UpdateHoverCursor(new Point(geometry.Point(2).X + 2.01, y));
		surface.Cursor.Should().BeSameAs(normal);
		surface.UpdateHoverCursor(new Point(geometry.Point(3).X, y));
		surface.Cursor.Should().BeSameAs(endpoint);

		surface.SetDragGuideForTesting(3);
		surface.UpdateHoverCursor(new Point(geometry.Point(2).X, y));
		surface.Cursor.Should().BeSameAs(endpoint,
			"cursor remains as it was at drag start");
		surface.CancelDrag();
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
		var surface = graph._surface;
		NodeEnvelopeGraphGeometry geometry = new(envelope.Nodes,
			440, 250, envelope.Vmin, envelope.Vmax);
		uint revision = workspace.Document.AudioRevision;
		void Start(int origin) => surface.SetSustainDragOriginForTesting(
			origin, 1, 3, geometry, new Point(geometry.Point(origin).X, geometry.Top + 10));
		void Move(int target) => surface.UpdateDraggedPosition(
			new Point(geometry.Point(target).X, geometry.Top + 10));

		Start(1);
		Move(3);
		surface.PreviewSustainStartForTesting.Should().Be(3);
		surface.PreviewSustainEndForTesting.Should().Be(3);
		surface.CancelDrag();
		Start(1);
		Move(0);
		surface.PreviewSustainStartForTesting.Should().Be(0);
		surface.PreviewSustainEndForTesting.Should().Be(3);
		surface.CancelDrag();

		// Starting on guide 2 (inside [1,3]) must replace the range.
		Start(2);
		Move(0);
		surface.PreviewSustainStartForTesting.Should().Be(0);
		surface.PreviewSustainEndForTesting.Should().Be(2);
		workspace.Document.AudioRevision.Should().Be(revision,
			"previews never commit audio changes");
		surface.CancelDrag();
		surface.PreviewSustainStartForTesting.Should().Be(1);
		surface.PreviewSustainEndForTesting.Should().Be(3);
	}

	[AvaloniaTest]
	public void CancelledSustainDragRestoresPreviewWithoutDocumentMutation()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Cancel");
		NodeEnvelopeGraphControl graph = new(workspace, envelope);
		var surface = graph._surface;
		uint revision = workspace.Document.AudioRevision;
		surface.SetDragGuideForTesting(0);
		surface.SetSustainPreviewForTesting(0, 3);
		surface.IsDragging
			.Should().Be(true);
		surface.CancelDrag();
		surface.IsDragging
			.Should().Be(false);
		surface.PreviewSustainStartForTesting
			.Should().Be(envelope.SustainStartIndex);
		surface.PreviewSustainEndForTesting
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
		var surface = graph._surface;
		Window host = new() { Width = 550, Height = 370, Content = graph };
		host.Show();
		try
		{
			NodeEnvelopeGraphGeometry geometry =
				surface.Layout()!;
			uint before = workspace.Document.AudioRevision;
			var (x, y) = geometry.Point(1);
			host.MouseMove(new Point(x, y));
			Point? hovered = surface.HoverPointerForTesting;
			Assert.That(hovered, Is.Not.Null);
			Assert.That(geometry.HitNodes(hovered!.Value.X, hovered.Value.Y),
				Does.Contain(1));
			Assert.That(NodeEnvelopeGraphScale.NodeCoordinates(envelope.Nodes[1]),
				Does.Contain("t=0.01"));

			Point elsewhere = new(geometry.Right - 6, geometry.Top + 6);
			host.MouseMove(elsewhere);
			Point? moved = surface.HoverPointerForTesting;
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
		var surface = graph._surface;
		Window host = new() { Width = 550, Height = 370, Content = graph };
		host.Show();
		try
		{
			NodeEnvelopeGraphGeometry geometry =
				surface.Layout()!;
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
		var surface = graph._surface;
		Window host = new() { Width = 550, Height = 370, Content = graph };
		host.Show();
		try
		{
			NodeEnvelopeGraphGeometry layout =
				surface.Layout()!;
			System.Collections.Generic.IReadOnlyList<EnvelopeNode> Preview() => surface.PreviewNodesForTesting;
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

			host.KeyPress((OperatingSystem.IsMacOS() ? Key.LWin : Key.LeftCtrl), (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier,
				(OperatingSystem.IsMacOS() ? PhysicalKey.MetaLeft : PhysicalKey.ControlLeft), null);
			Preview()[2].Value.Should().BeApproximately(1.07, 1e-10,
				"pressing Ctrl must reproject the stationary pointer");
			Preview()[2].Time.Should().Be(draggedTime);
			host.KeyRelease((OperatingSystem.IsMacOS() ? Key.LWin : Key.LeftCtrl), RawInputModifiers.None,
				(OperatingSystem.IsMacOS() ? PhysicalKey.MetaLeft : PhysicalKey.ControlLeft), null);
			Preview()[2].Value.Should().BeApproximately(1, 1e-10,
				"releasing Ctrl must snap immediately without a mouse event");
			Preview()[2].Time.Should().Be(draggedTime);
			host.KeyPress((OperatingSystem.IsMacOS() ? Key.LWin : Key.LeftCtrl), (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier,
				(OperatingSystem.IsMacOS() ? PhysicalKey.MetaLeft : PhysicalKey.ControlLeft), null);
			Preview()[2].Value.Should().BeApproximately(1.07, 1e-10);
			workspace.Document.AudioRevision.Should().Be(revision,
				"modifier transitions only affect the drag preview");
			host.MouseUp(outside, MouseButton.Left, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier);
			envelope.Nodes[2].Value.Should().BeApproximately(1.07, 1e-10);
			envelope.Nodes[2].Time.Should().Be(draggedTime);
			workspace.Document.AudioRevision.Should().Be(revision + 1,
				"a captured drag is a single atomic edit");
			host.KeyRelease((OperatingSystem.IsMacOS() ? Key.LWin : Key.LeftCtrl), RawInputModifiers.None,
				(OperatingSystem.IsMacOS() ? PhysicalKey.MetaLeft : PhysicalKey.ControlLeft), null);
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
		var surface = graph._surface;
		Window host = new() { Width = 550, Height = 370, Content = graph };
		host.Show();
		try
		{
			NodeEnvelopeGraphGeometry layout =
				surface.Layout()!;
			System.Collections.Generic.IReadOnlyList<EnvelopeNode> Preview() => surface.PreviewNodesForTesting;
			var (x, y) = layout.Point(2);
			Point start = surface.TranslatePoint(new Point(x, y), host)!.Value;
			Point outside = surface.TranslatePoint(
				new Point(x + 12, layout.Y(-0.07)), host)!.Value;
			uint revision = workspace.Document.AudioRevision;
			host.MouseMove(start, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier);
			host.MouseDown(start, MouseButton.Left, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier);
			host.MouseMove(outside, (RawInputModifiers)ApplicationShortcutKeys.PrimaryModifier);
			Preview()[2].Value.Should().BeApproximately(-0.07, 1e-10,
				"Ctrl held at drag start bypasses Vmin");
			surface.CancelDrag();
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
		var surface = graph._surface;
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
			var layout = surface.Layout()!;
			var expected = layout.NudgePixels(1, 0, -1, 1);
			Press(Key.Up, RawInputModifiers.Alt, PhysicalKey.ArrowUp);
			Assert.That(env.Nodes[1], Is.EqualTo(expected));
			layout = surface.Layout()!;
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
		Assert.That(NodeEnvelopeGraphSurface.Direction(numeric, physical), Is.EqualTo((x, y)));
		Assert.That(NodeEnvelopeGraphSurface.Direction(navigation, physical), Is.EqualTo((x, y)));
		Assert.That(NodeEnvelopeGraphSurface.Direction(numeric, default(PhysicalKey)),
			Is.EqualTo((x, y)));
	}

	[AvaloniaTest]
	public void SharedGraphValueGuidesRefreshAfterChangingDisplayLimitsAndResize()
	{
		DocumentWorkspace workspace = new();
		NodeEnvelopeDefinition envelope =
			EnvelopeDocumentEditor.CreateNodeEnvelope(workspace, "Limits");
		NodeEnvelopeGraphControl graph = new(workspace, envelope);
		var surface = graph._surface;
		surface.Measure(new Size(440, 250));
		surface.Arrange(new Rect(0, 0, 440, 250));
		NodeEnvelopeGraphGeometry before =
			surface.Layout()!;
		uint audio = workspace.Document.AudioRevision;
		uint document = workspace.Document.DocumentRevision;

		EnvelopeDocumentEditor.UpdateNodeEnvelopeDisplayRange(
			workspace, envelope, -12, 30);
		graph.RefreshFromEnvelope();
		NodeEnvelopeGraphGeometry after =
			surface.Layout()!;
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
			surface.Layout()!;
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
		Button fit = graph._fit;
		var surface = graph._surface;
		Control surfaceControl = (Control)surface;
		surfaceControl.Measure(new Avalonia.Size(460, 250));
		surfaceControl.Arrange(new Avalonia.Rect(0, 0, 460, 250));
		long initial = surface.TimeDomainTicksForTesting;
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
		graph.Commit(edit);
		surface.TimeDomainTicksForTesting.Should().Be(initial,
			"shrinking the final node must retain the zoomed-out time domain");
		fit.IsVisible.Should().BeTrue();
		uint audioBeforeFit = workspace.Document.AudioRevision;
		surface.FitTimeDomain();
		surface.TimeDomainTicksForTesting.Should()
			.Be(shortened[^1].Time.Ticks);
		fit.IsVisible.Should().BeFalse();
		workspace.Document.AudioRevision.Should().Be(audioBeforeFit,
			"zoom adjustments never change the actual envelope");

		shortened[^1] = shortened[^1] with
		{
			Time = TimeSpan.FromMilliseconds(750),
		};
		graph.Commit(new NodeEnvelopeGraphEdit(
			shortened, envelope.SustainStartIndex,
			envelope.SustainEndIndex, -1));
		surface.TimeDomainTicksForTesting.Should()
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
		var child = editor._editor;
		var graph = child._graph;
		var surface = graph._surface;
		Window host = new() { Width = 900, Height = 850, Content = editor };
		host.Show();
		try
		{
			host.UpdateLayout();
			var geometry = surface.Layout()!;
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

		graph.Commit(deletion);
		envelope.Nodes.Should().HaveCount(3);
		envelope.SustainStartIndex.Should().Be(2);
		envelope.SustainEndIndex.Should().Be(2);
		graph.SelectedNodeIndex.Should().Be(-1);
		workspace.Document.AudioRevision.Should().Be(revision + 1);
	}
}

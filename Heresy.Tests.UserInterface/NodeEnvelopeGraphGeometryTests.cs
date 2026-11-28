using System;
using System.Linq;

using Heresy.Core.Envelopes;
using Heresy.UserInterface.EnvelopeEditing;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class NodeEnvelopeGraphGeometryTests
{
	private static EnvelopeNode[] Nodes() =>
	[
		new(TimeSpan.Zero, 0),
		new(TimeSpan.FromSeconds(1), 1),
		new(TimeSpan.FromSeconds(2), 0.5),
		new(TimeSpan.FromSeconds(3), 0),
	];

	private static NodeEnvelopeGraphGeometry Layout(EnvelopeNode[]? nodes = null)
		=> new(nodes ?? Nodes(), 440, 250);

	[Test]
	public void ExplicitRangeUsesFivePercentMarginsAndNeverNormalizesNodeAmplitude()
	{
		EnvelopeNode[] quiet =
		[
			new(TimeSpan.Zero, 0.001),
			new(TimeSpan.FromSeconds(1), 0.002),
		];
		EnvelopeNode[] loud =
		[
			new(TimeSpan.Zero, 0.1),
			new(TimeSpan.FromSeconds(1), 0.2),
		];
		NodeEnvelopeGraphGeometry q = new(quiet, 440, 250, 0, 1);
		NodeEnvelopeGraphGeometry l = new(loud, 440, 250, 0, 1);
		Assert.That(q.Point(1).Y, Is.GreaterThan(l.Point(1).Y));
		Assert.That(q.Y(1.05), Is.EqualTo(q.Top).Within(1e-9));
		Assert.That(q.Y(-0.05), Is.EqualTo(q.Bottom).Within(1e-9));
		Assert.That(q.Value(q.Y(2.5)), Is.EqualTo(2.5).Within(1e-10),
			"values outside Vmin/Vmax are never clamped");
		NodeEnvelopeGraphGeometry wider = new(quiet, 440, 250, -10, 10);
		Assert.That(wider.Value(wider.Y(-3)), Is.EqualTo(-3).Within(1e-10));
	}

	[TestCase(0, 1, "0.000", "1.000")]
	[TestCase(0.0045, 0.007, "0.00450", "0.00700")]
	[TestCase(-0.0045, 0.007, "-0.00450", "0.00700")]
	[TestCase(-2, 6, "-2.000", "6.000")]
	[TestCase(-0.12, 0.345, "-0.120", "0.345")]
	public void ValueLabelsShareDecimalPlacesAndNeverUseExponents(
		double min, double max, string expectedMin, string expectedMax)
	{
		(string actualMin, string actualMax) =
			NodeEnvelopeGraphScale.ValueLabels(min, max);
		Assert.That(actualMin, Is.EqualTo(expectedMin));
		Assert.That(actualMax, Is.EqualTo(expectedMax));
		Assert.That(actualMin + actualMax, Does.Not.Contain("E"));
	}

	[TestCase(0.29, 0.01, 2, 0.3, "0.30")]
	[TestCase(0.32, 0.1, 1, 0.3, "0.3")]
	[TestCase(3.1, 0.1, 1, 0.3, "0.3")]
	[TestCase(3.2, 1, 0, 3.0, "3")]
	[TestCase(0.029, 0.001, 3, 0.03, "0.030")]
	public void TimeGridStepUsesLastNodeOverSquareRootTen(
		double finalSeconds, double expectedStep, int expectedDecimals,
		double labelValue, string expectedLabel)
	{
		(double interval, int decimals) =
			NodeEnvelopeGraphScale.TimeStep(TimeSpan.FromSeconds(finalSeconds));
		Assert.That(interval, Is.EqualTo(expectedStep).Within(1e-12));
		Assert.That(decimals, Is.EqualTo(expectedDecimals));
		Assert.That(NodeEnvelopeGraphScale.TimeLabel(labelValue, decimals),
			Is.EqualTo(expectedLabel));
	}

	[Test]
	public void NumericalZeroAxisIsNotTheBottomEdgeAndGreenLimitMayCoincide()
	{
		NodeEnvelopeGraphGeometry normal = new(Nodes(), 440, 250, -2, 6,
			leftPadding: 76, bottomPadding: 54);
		Assert.That(normal.ZeroAxisY, Is.Not.Null);
		Assert.That(normal.ZeroAxisY!.Value,
			Is.EqualTo(normal.Y(0)).Within(1e-10));
		Assert.That(normal.ZeroAxisY.Value, Is.LessThan(normal.Bottom));
		Assert.That(normal.Left, Is.EqualTo(76));
		Assert.That(normal.Bottom, Is.EqualTo(196));
		NodeEnvelopeGraphGeometry zeroMin =
			new(Nodes(), 440, 250, 0, 1);
		Assert.That(zeroMin.ZeroAxisY!.Value,
			Is.EqualTo(zeroMin.ValueLimitGuideYs.MinY).Within(1e-10));
		NodeEnvelopeGraphGeometry belowZero =
			new(Nodes(), 440, 250, 2, 4);
		Assert.That(belowZero.ZeroAxisY, Is.Null);
		NodeEnvelopeGraphGeometry aboveZero =
			new(Nodes(), 440, 250, -4, -1);
		Assert.That(aboveZero.ZeroAxisY, Is.Null);
	}

	[Test]
	public void HoverReportsEveryOverlappingNodeDotButNotOutsideDragRadius()
	{
		EnvelopeNode[] near =
		[
			new(TimeSpan.Zero, 0.5),
			new(TimeSpan.FromTicks(1), 0.5),
			new(TimeSpan.FromTicks(2), 0.50001),
			new(TimeSpan.FromSeconds(1), 0.8),
		];
		NodeEnvelopeGraphGeometry graph = new(near, 440, 250);
		(double x, double y) = graph.Point(1);
		Assert.That(graph.HitNodes(x, y), Is.EqualTo(new[] { 0, 1, 2 }));
		Assert.That(graph.HitNodes(x + NodeEnvelopeGraphGeometry.NodeHitRadius + 1, y),
			Is.Empty);
		Assert.That(graph.HitNodes(double.NaN, y), Is.Empty);
		Assert.That(graph.HitNodes(x, double.PositiveInfinity), Is.Empty);
		Assert.That(NodeEnvelopeGraphScale.NodeCoordinates(near[2]),
			Does.Contain("t=0.0000002"));
	}

	[Test]
	public void ValueLimitGuidesUseActualVminVmaxRatherThanNodeBaseline()
	{
		// The bottom X axis is the *edge of the viewport*, not the zero
		// value line. Vmin/Vmax each have their own interior horizontal guide.
		NodeEnvelopeGraphGeometry geometry = new(Nodes(), 440, 250, -2, 6);
		(double minY, double maxY) = geometry.ValueLimitGuideYs;
		Assert.That(minY, Is.EqualTo(geometry.Y(-2)).Within(1e-10));
		Assert.That(maxY, Is.EqualTo(geometry.Y(6)).Within(1e-10));
		Assert.That(maxY, Is.GreaterThan(geometry.Top));
		Assert.That(minY, Is.LessThan(geometry.Bottom));
		Assert.That(minY, Is.GreaterThan(maxY));
		Assert.That(minY, Is.Not.EqualTo(geometry.Bottom),
			"Vmin must not be identified with the bottom X baseline");
		Assert.That(maxY, Is.Not.EqualTo(geometry.Top),
			"Vmax must not be identified with the top frame");
		Assert.That(geometry.Y(0), Is.Not.EqualTo(minY).And.Not.EqualTo(maxY),
			"zero is a separate transform coordinate, not either guide");
	}

	[Test]
	public void ValueLimitGuidesReflowWithRangeViewportAndLiveNodePreviews()
	{
		EnvelopeNode[] lowNodes =
		[
			new(TimeSpan.Zero, -0.5),
			new(TimeSpan.FromSeconds(1), 0.5),
		];
		EnvelopeNode[] highNodes =
		[
			new(TimeSpan.Zero, 12.0),
			new(TimeSpan.FromSeconds(1), 18.0),
		];
		NodeEnvelopeGraphGeometry small =
			new(lowNodes, 440, 250, -4, 8);
		NodeEnvelopeGraphGeometry large =
			new(lowNodes, 440, 410, -4, 8);
		(double smallMin, double smallMax) = small.ValueLimitGuideYs;
		(double bigMin, double bigMax) = large.ValueLimitGuideYs;
		Assert.That(bigMin, Is.GreaterThan(smallMin));
		Assert.That(bigMax, Is.GreaterThan(smallMax));
		Assert.That((bigMin - bigMax) / (large.Bottom - large.Top),
			Is.EqualTo((smallMin - smallMax) / (small.Bottom - small.Top))
				.Within(1e-12));
		Assert.That(small.WithNodes(highNodes).ValueLimitGuideYs,
			Is.EqualTo(small.ValueLimitGuideYs),
			"outside-range node previews cannot normalize the guide coordinates");

		NodeEnvelopeGraphGeometry shifted =
			new(highNodes, 440, 250, 10, 20);
		Assert.That(shifted.ValueLimitGuideYs.MinY,
			Is.EqualTo(shifted.Y(10)).Within(1e-10));
		Assert.That(shifted.ValueLimitGuideYs.MaxY,
			Is.EqualTo(shifted.Y(20)).Within(1e-10));
		Assert.That(shifted.ValueLimitGuideYs,
			Is.EqualTo(new NodeEnvelopeGraphGeometry(lowNodes, 440, 250,
				10, 20).ValueLimitGuideYs),
			"configured limits outside the node-data span must still draw");
		Assert.That(small.ValueLimitGuideYs.MinY,
			Is.EqualTo(shifted.ValueLimitGuideYs.MinY).Within(1e-10),
			"the 5% margins keep Vmin at the same relative height");
		Assert.That(small.ValueLimitGuideYs.MaxY,
			Is.EqualTo(shifted.ValueLimitGuideYs.MaxY).Within(1e-10),
			"the 5% margins keep Vmax at the same relative height");
		Assert.That(small.Y(0), Is.Not.EqualTo(shifted.Y(0)),
			"the numerical zero axis must change when the authored limits change");
	}

	[Test]
	public void DragGeometryRendersUpdatedPointsWithoutChangingItsFixedAxes()
	{
		EnvelopeNode[] before = Nodes();
		NodeEnvelopeGraphGeometry initial =
			new(before, 440, 250, -1, 1);
		EnvelopeNode[] after = Nodes();
		after[1] = new(after[1].Time, -0.8);
		NodeEnvelopeGraphGeometry preview = initial.WithNodes(after);
		Assert.That(preview.Point(1).Y, Is.Not.EqualTo(initial.Point(1).Y));
		Assert.That(preview.Point(0), Is.EqualTo(initial.Point(0)));
		Assert.That(preview.Y(0.5), Is.EqualTo(initial.Y(0.5)));
		Assert.That(preview.X(TimeSpan.FromSeconds(2).Ticks),
			Is.EqualTo(initial.X(TimeSpan.FromSeconds(2).Ticks)));
	}

	[Test]
	public void GuideHitTestingUsesFivePixelDraggableStripAndNearestSnap()
	{
		NodeEnvelopeGraphGeometry geometry = Layout();
		(double x, double y) = geometry.Point(2);
		Assert.That(geometry.HitGuide(x, geometry.Top), Is.EqualTo(2));
		Assert.That(geometry.HitGuide(x + 2, geometry.Bottom), Is.EqualTo(2));
		Assert.That(geometry.HitGuide(x + 2.01, y), Is.EqualTo(-1));
		Assert.That(geometry.HitGuide(x, geometry.Top - 0.01), Is.EqualTo(-1));
		Assert.That(geometry.HitGuide(x, geometry.Bottom + 0.01),
			Is.EqualTo(-1));
		Assert.That(geometry.HitGuide(double.NaN, y), Is.EqualTo(-1));
		Assert.That(geometry.HitGuide(x, double.PositiveInfinity),
			Is.EqualTo(-1));
		Assert.That(geometry.ClosestGuide(x - 0.01), Is.EqualTo(2));
		Assert.That(geometry.ClosestGuide(-10000), Is.Zero);
		Assert.That(geometry.ClosestGuide(10000), Is.EqualTo(3));
		Assert.That(geometry.ClosestGuide(double.NaN), Is.EqualTo(-1));
	}

	[Test]
	public void SustainBoundaryDragsCrossAndSwapOrderingWithoutMovingOtherBoundary()
	{
		Assert.That(NodeEnvelopeGraphGeometry.MoveSustainBoundary(
			1, 3, boundary: 1, target: 2), Is.EqualTo((2, 3)));
		Assert.That(NodeEnvelopeGraphGeometry.MoveSustainBoundary(
			1, 3, boundary: 1, target: 99), Is.EqualTo((3, 99)));
		Assert.That(NodeEnvelopeGraphGeometry.MoveSustainBoundary(
			1, 3, boundary: 3, target: 2), Is.EqualTo((1, 2)));
		Assert.That(NodeEnvelopeGraphGeometry.MoveSustainBoundary(
			1, 3, boundary: 3, target: 0), Is.EqualTo((0, 1)));
		Assert.That(NodeEnvelopeGraphGeometry.MoveSustainBoundary(
			1, 3, boundary: 1, target: 1), Is.EqualTo((1, 3)));
		Assert.That(NodeEnvelopeGraphGeometry.MoveSustainBoundary(
			1, 3, boundary: 3, target: 3), Is.EqualTo((1, 3)));
		Assert.That(NodeEnvelopeGraphGeometry.MoveSustainBoundary(
			1, 2, boundary: 2, target: 3), Is.EqualTo((1, 3)),
			"moving the end does not move the start");
		Assert.That(NodeEnvelopeGraphGeometry.MoveSustainBoundary(
			1, 2, boundary: 1, target: 0), Is.EqualTo((0, 2)),
			"moving the start does not move the end");
		Assert.That(NodeEnvelopeGraphGeometry.MoveSustainBoundary(
			1, 3, boundary: 1, target: 4), Is.EqualTo((3, 4)),
			"moving the start beyond the end flips their ordering");
		Assert.That(NodeEnvelopeGraphGeometry.MoveSustainBoundary(
			1, 3, boundary: 3, target: 0), Is.EqualTo((0, 1)),
			"moving the end past start flips their ordering");
		Assert.Throws<ArgumentException>(() =>
			NodeEnvelopeGraphGeometry.MoveSustainBoundary(1, 3, 2, 3));
	}

	[Test]
	public void SingleNodeSustainCanExpandEitherBoundaryAndSelfDragIsNoOp()
	{
		Assert.That(NodeEnvelopeGraphGeometry.MoveSustainBoundary(
			2, 2, 2, 0), Is.EqualTo((0, 2)));
		Assert.That(NodeEnvelopeGraphGeometry.MoveSustainBoundary(
			2, 2, 2, 3), Is.EqualTo((2, 3)));
		Assert.That(NodeEnvelopeGraphGeometry.MoveSustainBoundary(
			2, 2, 2, 2), Is.EqualTo((2, 2)));
	}

	[Test]
	public void UnhighlightedGuideDragReplacesRegionSymmetrically()
	{
		Assert.That(NodeEnvelopeGraphGeometry.SelectSustainRegion(0, 3, 1, 2),
			Is.EqualTo((0, 3)));
		Assert.That(NodeEnvelopeGraphGeometry.SelectSustainRegion(3, 0, 1, 2),
			Is.EqualTo((0, 3)));
		Assert.That(NodeEnvelopeGraphGeometry.SelectSustainRegion(3, 2, 0, 1),
			Is.EqualTo((2, 3)));
		Assert.That(NodeEnvelopeGraphGeometry.SelectSustainRegion(2, 0, 1, 3),
			Is.EqualTo((0, 2)),
			"an interior non-endpoint guide replaces the whole old region");
		Assert.That(NodeEnvelopeGraphGeometry.SelectSustainRegion(0, 0, 1, 2),
			Is.EqualTo((1, 2)),
			"self drags leave the previous range intact; double-click creates single-node sustain");
	}

	[Test]
	public void DomainUsesExplicitTimeLimitWithoutImplicitTrailingPadding()
	{
		EnvelopeNode[] nodes = Nodes();
		NodeEnvelopeGraphGeometry fitted = Layout(nodes);
		Assert.That(fitted.UnusedRightPixels, Is.EqualTo(0).Within(1e-8));
		Assert.That(fitted.Point(3).X, Is.EqualTo(fitted.Right).Within(1e-8));

		NodeEnvelopeGraphGeometry expanded = new(
			nodes, 440, 250, domainTicks: TimeSpan.FromSeconds(6).Ticks);
		Assert.That(expanded.DomainTicks,
			Is.EqualTo(TimeSpan.FromSeconds(6).Ticks));
		Assert.That(expanded.UnusedRightPixels,
			Is.GreaterThan(1.0));
		Assert.That(expanded.Point(3).X,
			Is.LessThan(fitted.Point(3).X));

		NodeEnvelopeGraphGeometry withMovedNodes =
			expanded.WithNodes(
				[new EnvelopeNode(TimeSpan.Zero, 0.0),
				 new EnvelopeNode(TimeSpan.FromSeconds(1), 1.0),
				 new EnvelopeNode(TimeSpan.FromSeconds(2), 0.0)]);
		Assert.That(withMovedNodes.DomainTicks, Is.EqualTo(expanded.DomainTicks));
		Assert.That(withMovedNodes.UnusedRightPixels,
			Is.GreaterThan(expanded.UnusedRightPixels));
		Assert.That(new NodeEnvelopeGraphGeometry(
			[new EnvelopeNode(TimeSpan.Zero, 0)], 440, 250)
			.UnusedRightPixels, Is.Zero);
	}

	[Test]
	public void SelectionUsesClosestNodeAndExactlyFourPixelCircle()
	{
		NodeEnvelopeGraphGeometry geometry = Layout();
		(double x, double y) = geometry.Point(1);
		Assert.That(geometry.HitNode(x, y), Is.EqualTo(1));
		Assert.That(geometry.HitNode(x + 4, y), Is.EqualTo(1));
		Assert.That(geometry.HitNode(x + 4.01, y), Is.EqualTo(-1));
		Assert.That(geometry.HitNode(x + 3, y + 3), Is.EqualTo(-1));
		Assert.That(geometry.HitNode(double.NaN, y), Is.EqualTo(-1));
		Assert.That(geometry.HitNode(x, double.PositiveInfinity),
			Is.EqualTo(-1));
	}

	[Test]
	public void DoubleClickOnLineInsertsAtProjectedPointNotMouseX()
	{
		EnvelopeNode[] nodes = Nodes();
		NodeEnvelopeGraphGeometry g = Layout(nodes);
		(double ax, double ay) = g.Point(1);
		(double bx, double by) = g.Point(2);
		double xm = (ax + bx) / 2;
		double ym = (ay + by) / 2;
		int segment = g.HitSegment(xm, ym + 3, out EnvelopeNode? projected);
		Assert.That(segment, Is.EqualTo(1));
		Assert.That(projected, Is.Not.Null);
		// Projection is perpendicular in pixel space, not just time
		// at pointer X; the nonhorizontal slope alters the time.
		Assert.That(projected!.Time,
			Is.GreaterThan(nodes[1].Time)
				.And.LessThan(nodes[2].Time));
		Assert.That(projected.Time.Ticks,
			Is.EqualTo((long)Math.Round(g.TimeTicks(
				g.X(projected.Time.Ticks)))).Within(1));
		NodeEnvelopeGraphEdit inserted = NodeEnvelopeGraphGeometry.Insert(
			nodes, segment, projected, 2, 3);
		Assert.That(inserted.Nodes.Count, Is.EqualTo(5));
		Assert.That(inserted.SelectedNodeIndex, Is.EqualTo(2));
		Assert.That(inserted.SustainStartIndex, Is.EqualTo(3));
		Assert.That(inserted.SustainEndIndex, Is.EqualTo(4));
		Assert.That(inserted.Nodes[2], Is.EqualTo(projected));
	}

	[Test]
	public void SegmentDetectionAvoidsEmptySpaceAndDuplicateTimeInsertion()
	{
		EnvelopeNode[] nodes = Nodes();
		NodeEnvelopeGraphGeometry g = Layout(nodes);
		Assert.That(g.HitSegment(350, 20, out _), Is.EqualTo(-1));
		Assert.Throws<ArgumentException>(() => NodeEnvelopeGraphGeometry.Insert(
			nodes, 0, new EnvelopeNode(nodes[0].Time, 0.1), 1, 2));
		Assert.Throws<ArgumentException>(() => NodeEnvelopeGraphGeometry.Insert(
			nodes, 1, new EnvelopeNode(nodes[2].Time, 0.1), 1, 2));

		EnvelopeNode[] tiny =
		[
			new(TimeSpan.Zero, 0),
			new(TimeSpan.FromTicks(1), 1),
		];
		NodeEnvelopeGraphGeometry tinyLayout = Layout(tiny);
		(double x0, double y0) = tinyLayout.Point(0);
		(double x1, double y1) = tinyLayout.Point(1);
		Assert.That(tinyLayout.HitSegment(
			(x0 + x1) / 2, (y0 + y1) / 2, out _), Is.EqualTo(-1),
			"there is no valid tick strictly between adjacent ticks");
	}

	[Test]
	public void DeleteFirstNodeRebasesTimesAndSustainReferences()
	{
		NodeEnvelopeGraphEdit? result = NodeEnvelopeGraphGeometry.Delete(
			Nodes(), 0, 1, 3);
		Assert.That(result, Is.Not.Null);
		Assert.That(result!.Nodes.Select(x => x.Time),
			Is.EqualTo(new[]
			{
				TimeSpan.Zero, TimeSpan.FromSeconds(1),
				TimeSpan.FromSeconds(2),
			}));
		Assert.That(result.SustainStartIndex, Is.EqualTo(0));
		Assert.That(result.SustainEndIndex, Is.EqualTo(2));
		Assert.That(result.SelectedNodeIndex, Is.EqualTo(-1));
	}

	[Test]
	public void DeleteSustainEndpointRetargetsAndKeepsOrderedIndices()
	{
		NodeEnvelopeGraphEdit? start = NodeEnvelopeGraphGeometry.Delete(
			Nodes(), 1, 1, 2);
		Assert.That(start!.SustainStartIndex, Is.EqualTo(1));
		Assert.That(start.SustainEndIndex, Is.EqualTo(1));

		NodeEnvelopeGraphEdit? end = NodeEnvelopeGraphGeometry.Delete(
			Nodes(), 3, 2, 3);
		Assert.That(end!.SustainStartIndex, Is.EqualTo(2));
		Assert.That(end.SustainEndIndex, Is.EqualTo(2));

		NodeEnvelopeGraphEdit? one = NodeEnvelopeGraphGeometry.Delete(
			[new EnvelopeNode(TimeSpan.Zero, 3)], 0, 0, 0);
		Assert.That(one, Is.Null);
	}

	[Test]
	public void DragClampsValueToConfiguredLimitsUnlessCtrlBypassesThem()
	{
		EnvelopeNode[] nodes = Nodes();
		NodeEnvelopeGraphGeometry g = new(nodes, 440, 250, -2, 3);
		EnvelopeNode farRight = NodeEnvelopeGraphGeometry.Move(
			nodes, 1, g, g.Right + 1000, g.Y(5.25));
		Assert.That(farRight.Time.Ticks,
			Is.EqualTo(nodes[2].Time.Ticks - 1));
		Assert.That(farRight.Value, Is.EqualTo(3).Within(1e-10));
		EnvelopeNode ctrlRight = NodeEnvelopeGraphGeometry.Move(
			nodes, 1, g, g.Right + 1000, g.Y(5.25),
			bypassValueClamp: true);
		Assert.That(ctrlRight.Time, Is.EqualTo(farRight.Time));
		Assert.That(ctrlRight.Value, Is.EqualTo(5.25).Within(1e-10));

		EnvelopeNode farLeft = NodeEnvelopeGraphGeometry.Move(
			nodes, 1, g, -1000, g.Y(-4.5));
		Assert.That(farLeft.Time.Ticks,
			Is.EqualTo(nodes[0].Time.Ticks + 1));
		Assert.That(farLeft.Value, Is.EqualTo(-2).Within(1e-10));
		EnvelopeNode ctrlLeft = NodeEnvelopeGraphGeometry.Move(
			nodes, 1, g, -1000, g.Y(-4.5),
			bypassValueClamp: true);
		Assert.That(ctrlLeft.Time, Is.EqualTo(farLeft.Time));
		Assert.That(ctrlLeft.Value, Is.EqualTo(-4.5).Within(1e-10));

		EnvelopeNode first = NodeEnvelopeGraphGeometry.Move(
			nodes, 0, g, g.Right, g.Y(7));
		Assert.That(first.Time, Is.EqualTo(TimeSpan.Zero));
		Assert.That(first.Value, Is.EqualTo(3).Within(1e-10));
		EnvelopeNode ctrlFirst = NodeEnvelopeGraphGeometry.Move(
			nodes, 0, g, g.Right, g.Y(7), bypassValueClamp: true);
		Assert.That(ctrlFirst.Time, Is.EqualTo(TimeSpan.Zero));
		Assert.That(ctrlFirst.Value, Is.EqualTo(7).Within(1e-10));
	}

	[Test]
	public void KeyboardPixelNudgesRespectScaleAndDoNotCrossNeighboursOrClampValues()
	{
		EnvelopeNode[] nodes = Nodes();
		var g = new NodeEnvelopeGraphGeometry(nodes, 440, 250, -10, 10);
		EnvelopeNode left = g.NudgePixels(1, -1, 0, 1);
		Assert.That(g.X(left.Time.Ticks), Is.EqualTo(g.Point(1).X - 1).Within(0.001));
		Assert.That(left.Value, Is.EqualTo(nodes[1].Value));
		EnvelopeNode diagonal = g.NudgePixels(1, 1, -1, 25);
		Assert.That(g.X(diagonal.Time.Ticks), Is.EqualTo(g.Point(1).X + 25).Within(0.001));
		Assert.That(g.Y(diagonal.Value), Is.EqualTo(g.Point(1).Y - 25).Within(1e-10));
		EnvelopeNode zero = g.NudgePixels(0, 1, 1, 25);
		Assert.That(zero.Time, Is.EqualTo(TimeSpan.Zero));
		Assert.That(zero.Value, Is.LessThan(0));
		var tight = new NodeEnvelopeGraphGeometry(new EnvelopeNode[]
		{
			new(TimeSpan.Zero, 0),
			new(TimeSpan.FromTicks(2), 5),
			new(TimeSpan.FromTicks(3), 0),
		}, 440, 250);
		Assert.That(tight.NudgePixels(1, 1, 0, 25).Time.Ticks, Is.EqualTo(2));
		Assert.That(tight.NudgePixels(1, 0, -1, 25).Value, Is.GreaterThan(5));
		var wide = new NodeEnvelopeGraphGeometry(nodes, 840, 250, -10, 10);
		Assert.That(wide.NudgePixels(1, 1, 0, 1).Time - nodes[1].Time,
			Is.LessThan(g.NudgePixels(1, 1, 0, 1).Time - nodes[1].Time));
	}

	[Test]
	public void DirectionalSelectionUsesScreenGeometryAndStopsAtEdges()
	{
		var g = Layout();
		Assert.That(g.DirectionalNeighbor(1, 1, 0), Is.EqualTo(2));
		Assert.That(g.DirectionalNeighbor(2, -1, -1), Is.EqualTo(1));
		Assert.That(g.DirectionalNeighbor(1, 1, 1), Is.EqualTo(2));
		Assert.That(g.DirectionalNeighbor(1, -1, 1), Is.EqualTo(0));
		Assert.That(g.DirectionalNeighbor(0, -1, 0), Is.EqualTo(-1));
		Assert.That(g.DirectionalNeighbor(1, 0, -1), Is.EqualTo(-1));
		Assert.That(g.DirectionalNeighbor(3, 1, 0), Is.EqualTo(-1));
	}

	[Test]
	public void ValidLayoutPreservesUnboundedValueCoordinates()
	{
		EnvelopeNode[] nodes =
		[
			new(TimeSpan.Zero, -20.0),
			new(TimeSpan.FromMilliseconds(100), 12.0),
			new(TimeSpan.FromMilliseconds(200), 0.0),
		];
		NodeEnvelopeGraphGeometry g = Layout(nodes);
		for (int i = 0; i < nodes.Length; i++)
		{
			(double x, double y) = g.Point(i);
			Assert.That(g.Value(y), Is.EqualTo(nodes[i].Value).Within(1e-10));
			Assert.That(g.TimeTicks(x),
				Is.EqualTo(nodes[i].Time.Ticks).Within(1));
		}
	}
}

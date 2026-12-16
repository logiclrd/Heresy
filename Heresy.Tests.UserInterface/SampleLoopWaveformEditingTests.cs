using System;

using AwesomeAssertions;

using Heresy.Core.Samples;
using Heresy.UserInterface.SampleEditing;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class SampleLoopWaveformEditingTests
{
	[TestCase(20, false, false, SampleLoopBoundary.Start)]
	[TestCase(20, true, true, SampleLoopBoundary.Start)]
	[TestCase(60, false, true, SampleLoopBoundary.End)]
	[TestCase(60, true, true, SampleLoopBoundary.End)]
	[TestCase(80, true, false, SampleLoopBoundary.End)]
	public void RegionAndLoopBoundaryPriority(int x, bool shift, bool loop, SampleLoopBoundary boundary)
	{
		var hit = SampleRegionWaveformEditing.Hit(new SampleRegion(20, 80),
			new SampleLoop(SampleLoopMode.Forward, 20, 60), 100, 100, x, 3, shift);
		Assert.That(hit, Is.EqualTo((loop, (SampleLoopBoundary?)boundary)));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void NewRangeUsesShiftOnlyWhenNoBoundaryHit(bool shift)
	{
		var hit = SampleRegionWaveformEditing.Hit(new SampleRegion(20, 80),
			new SampleLoop(SampleLoopMode.Forward, 10, 15), 100, 100, 50, 3, shift);
		Assert.That(hit, Is.EqualTo((shift, (SampleLoopBoundary?)null)));
		var result = SampleRegionWaveformEditing.Edit(new SampleRegion(20, 80), null, 70, 30, 100);
		Assert.That(result, Is.EqualTo(new SampleRegion(30, 70)));
	}

	[TestCase(SampleLoopBoundary.Start, 90, 80, 90, SampleLoopBoundary.End)]
	[TestCase(SampleLoopBoundary.Start, 80, 79, 80, SampleLoopBoundary.Start)]
	[TestCase(SampleLoopBoundary.Start, 70, 70, 80, SampleLoopBoundary.Start)]
	[TestCase(SampleLoopBoundary.End, 10, 10, 20, SampleLoopBoundary.Start)]
	[TestCase(SampleLoopBoundary.End, 20, 20, 21, SampleLoopBoundary.End)]
	[TestCase(SampleLoopBoundary.End, 40, 20, 40, SampleLoopBoundary.End)]
	public void DragBoundaryInvertsAroundOriginalStationaryEndpoint(
		SampleLoopBoundary grabbed, long pointer, long start, long end, SampleLoopBoundary moving)
	{
		var loop = new SampleLoop(SampleLoopMode.PingPong, 20, 80);
		var edited = SampleLoopWaveformEditing.DragBoundary(loop, grabbed, pointer, 100, out var side);
		Assert.That(edited, Is.EqualTo(new SampleLoop(SampleLoopMode.PingPong, start, end)));
		Assert.That(side, Is.EqualTo(moving));
		var region = SampleRegionWaveformEditing.Edit(new SampleRegion(20, 80),
			grabbed, 0, pointer, 100, out var regionSide);
		Assert.That(region, Is.EqualTo(new SampleRegion(start, end)));
		Assert.That(regionSide, Is.EqualTo(moving));
	}

	[TestCase(SampleLoopBoundary.Start, 100, 99, 100)]
	[TestCase(SampleLoopBoundary.End, 0, 0, 1)]
	public void DragAtAssetEdgeKeepsOneFrame(SampleLoopBoundary grabbed, long pointer, long start, long end)
	{
		var loop = new SampleLoop(SampleLoopMode.Forward, 0, 100);
		Assert.That(SampleLoopWaveformEditing.DragBoundary(loop, grabbed, pointer, 100, out _),
			Is.EqualTo(new SampleLoop(SampleLoopMode.Forward, start, end)));
	}

	[TestCase(10L, 90L, 10L, 90L)]
	[TestCase(90L, 10L, 10L, 90L)]
	[TestCase(-20L, 250L, 0L, 100L)]
	[TestCase(100L, 100L, 99L, 100L)]
	public void RangeSelectionIsDirectionIndependentAndClampsToPcm(
		long anchor, long end, long expectedStart, long expectedEnd)
	{
		SampleLoop result = SampleLoopWaveformEditing.SelectRange(
			new SampleLoop(SampleLoopMode.None, 0, 0),
			anchor, end, frameCount: 100);
		result.Should().Be(new SampleLoop(SampleLoopMode.Forward,
			expectedStart, expectedEnd));
	}

	[Test]
	public void RangeSelectionPreservesExistingPingPongLoopMode()
	{
		SampleLoopWaveformEditing.SelectRange(
			new SampleLoop(SampleLoopMode.PingPong, 10, 50),
			72, 25, frameCount: 100)
			.Should().Be(new SampleLoop(SampleLoopMode.PingPong, 25, 72));
	}

	[Test]
	public void MovingStartClampsBeforeExclusiveEnd()
	{
		SampleLoop loop =
			new(
				SampleLoopMode.Forward,
				20,
				80);

		SampleLoop moved =
			SampleLoopWaveformEditing.MoveBoundary(
				loop,
				SampleLoopBoundary.Start,
				requestedFrame: 100,
				frameCount: 120);

		moved.Should().Be(
			new SampleLoop(
				SampleLoopMode.Forward,
				79,
				80));
	}

	[Test]
	public void MovingEndClampsAfterStartAndAtSampleEnd()
	{
		SampleLoop loop =
			new(
				SampleLoopMode.PingPong,
				20,
				80);

		SampleLoopWaveformEditing.MoveBoundary(
				loop,
				SampleLoopBoundary.End,
				requestedFrame: 0,
				frameCount: 120)
			.Should().Be(
				new SampleLoop(
					SampleLoopMode.PingPong,
					20,
					21));

		SampleLoopWaveformEditing.MoveBoundary(
				loop,
				SampleLoopBoundary.End,
				requestedFrame: 999,
				frameCount: 120)
			.Should().Be(
				new SampleLoop(
					SampleLoopMode.PingPong,
					20,
					120));
	}

	[Test]
	public void DraggingNormalizesExistingActiveLoopIntoDecodedRange()
	{
		SampleLoop loop =
			new(
				SampleLoopMode.Forward,
				50,
				200);

		SampleLoop moved =
			SampleLoopWaveformEditing.MoveBoundary(
				loop,
				SampleLoopBoundary.Start,
				requestedFrame: 40,
				frameCount: 100);

		moved.Should().Be(
			new SampleLoop(
				SampleLoopMode.Forward,
				40,
				100));
	}

	[Test]
	public void InactiveLoopHasNoInteractiveHandles()
	{
		SampleLoop loop =
			new(
				SampleLoopMode.None,
				20,
				80);

		SampleLoopWaveformEditing.TryHitBoundary(
				loop,
				frameCount: 100,
				width: 200,
				x: 40,
				tolerance: 8,
				out _)
			.Should().BeFalse();
	}

	[Test]
	public void HitTestChoosesNearestLoopHandle()
	{
		SampleLoop loop =
			new(
				SampleLoopMode.Forward,
				25,
				75);

		SampleLoopWaveformEditing.TryHitBoundary(
				loop,
				frameCount: 100,
				width: 200,
				x: 52,
				tolerance: 8,
				out SampleLoopBoundary start)
			.Should().BeTrue();
		start.Should().Be(SampleLoopBoundary.Start);

		SampleLoopWaveformEditing.TryHitBoundary(
				loop,
				frameCount: 100,
				width: 200,
				x: 147,
				tolerance: 8,
				out SampleLoopBoundary end)
			.Should().BeTrue();
		end.Should().Be(SampleLoopBoundary.End);
	}

	[TestCase(-10.0, 0L)]
	[TestCase(0.0, 0L)]
	[TestCase(50.0, 25L)]
	[TestCase(200.0, 100L)]
	[TestCase(250.0, 100L)]
	public void HorizontalPositionMapsToClampedFrameBoundary(
		double x,
		long expected)
	{
		SampleLoopWaveformEditing.XToFrame(
				x,
				width: 200,
				frameCount: 100)
			.Should().Be(expected);
	}

	[Test]
	public void ActiveLoopRequiresDecodedFrames()
	{
		Action action =
			() => SampleLoopWaveformEditing.MoveBoundary(
				new SampleLoop(
					SampleLoopMode.Forward,
					0,
					1),
				SampleLoopBoundary.End,
				requestedFrame: 1,
				frameCount: 0);

		action.Should().Throw<InvalidOperationException>();
	}
}

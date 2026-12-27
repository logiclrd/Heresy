using System;
using System.Collections.Generic;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Playback;
using Heresy.Render.Realtime;

using NUnit.Framework;

namespace Heresy.Tests.Playback;

[TestFixture]
public sealed class RecordingVisitHistoryTests
{
	private static RootRowVisit Visit(long ordinal, int row, long startTicks,
		bool editable = true, int occurrence = 0)
		=> new(1, 2, ordinal, (ObjectId)3U, (ObjectId)4U, occurrence,
			row, 16, 5, editable, TimeSpan.FromTicks(startTicks), null);

	[Test]
	public void ExactMidpointAndSuccessorAreActualVisitCoordinates()
	{
		RecordingVisitHistory history = new();
		const long generation = 1;
		RootRowVisit a = Visit(1, 5, 0);
		RootRowVisit b = Visit(2, 1, 100, occurrence: 1);
		history.Commit(generation, a);
		Assert.That(history.LookupTime(generation, TimeSpan.FromTicks(50)).Availability,
			Is.EqualTo(RecordingTargetAvailability.Pending));
		history.End(generation, a, b.StartTime);
		Assert.That(history.LookupTime(generation, TimeSpan.FromTicks(49)),
			Is.EqualTo(new RecordingTarget(RecordingTargetAvailability.Editable, generation, a, false, false)));
		Assert.That(history.LookupTime(generation, TimeSpan.FromTicks(50)).Availability,
			Is.EqualTo(RecordingTargetAvailability.Pending));
		history.Commit(generation, b);
		Assert.That(history.LookupTime(generation, TimeSpan.FromTicks(50)),
			Is.EqualTo(new RecordingTarget(RecordingTargetAvailability.Editable, generation, b, true, false)));
		history.End(generation, b, TimeSpan.FromTicks(200));
		Assert.That(history.LookupTime(generation, b.StartTime),
			Is.EqualTo(new RecordingTarget(RecordingTargetAvailability.Editable, generation, b, false, false)));
		Assert.That(history.LookupTime(generation, TimeSpan.FromTicks(199)).Availability,
			Is.EqualTo(RecordingTargetAvailability.Pending));
		history.Finish(new(generation, 1, RecordingHeadEndReason.ForeignFlow,
			TimeSpan.FromTicks(200), b, PatternFlowControl.None, null));
		Assert.That(history.LookupTime(generation, TimeSpan.FromTicks(199)),
			Is.EqualTo(new RecordingTarget(RecordingTargetAvailability.Editable, generation, b, false, true)));
		Assert.That(history.LookupTime(generation, TimeSpan.FromTicks(200)).Availability,
			Is.EqualTo(RecordingTargetAvailability.Unavailable));
	}

	[Test]
	public void InitialTimingReferenceIsImmutableAndActualBoundariesStillDetermineContainment()
	{
		var history = new RecordingVisitHistory();
		var visit = Visit(1, 0, 100);
		history.Commit(7, visit);
		history.PublishRenderedThrough(7, TimeSpan.FromTicks(140));
		Assert.That(history.LookupTime(7, TimeSpan.FromTicks(129)).Availability,
			Is.EqualTo(RecordingTargetAvailability.Pending));
		history.ProjectTiming(7, visit, TimeSpan.FromTicks(160));
		Assert.That(history.LookupTime(7, TimeSpan.FromTicks(129)),
			Is.EqualTo(new RecordingTarget(RecordingTargetAvailability.Editable, 7, visit, false, false)));
		Assert.That(history.LookupTime(7, TimeSpan.FromTicks(130)).Availability,
			Is.EqualTo(RecordingTargetAvailability.Pending), "projected midpoint ties forward, actual successor not yet acquired");
		Assert.That(history.GetSnapshot(7).EndTime, Is.Null, "not actual row completion");
		// Later timing lengthens the actual visit. Its projected end
		// still fixes the reference, neither containing row nor successor.
		history.End(7, visit, TimeSpan.FromTicks(200));
		var next = Visit(2, 1, 200);
		history.Commit(7, next);
		Assert.That(history.LookupTime(7, TimeSpan.FromTicks(129)).Visit, Is.EqualTo(visit));
		Assert.That(history.LookupTime(7, TimeSpan.FromTicks(130)).Visit, Is.EqualTo(next));
		Assert.That(history.LookupTime(7, TimeSpan.FromTicks(130)).Forward, Is.True);
		Assert.That(history.LookupTime(7, TimeSpan.FromTicks(199)).Visit, Is.EqualTo(next));
		Assert.That(history.LookupTime(7, TimeSpan.FromTicks(201)).Availability,
			Is.EqualTo(RecordingTargetAvailability.Pending), "no projection or bound from a prior visit");
	}

	[Test]
	public void AFrameIsComparedToTrueMusicalMidpointWithoutRoundingRowStarts()
	{
		RecordingVisitHistory history = new();
		// At 3Hz, frame 1 is 3,333,333 + 1/3 TimeSpan ticks.
		// The real midpoint is 3,333,333.5 ticks: frame 1 is before it.
		RootRowVisit a = Visit(1, 0, 0);
		RootRowVisit b = Visit(2, 1, 6_666_667);
		history.Commit(1, a);
		history.End(1, a, b.StartTime);
		history.Commit(1, b);
		history.End(1, b, TimeSpan.FromTicks(10_000_000));
		Assert.That(history.LookupFrame(1, 1, 3).Visit, Is.EqualTo(a));
		Assert.That(history.LookupFrame(1, 1, 3).Forward, Is.False);
		Assert.That(history.LookupFrame(1, 2, 3).Visit, Is.EqualTo(b));
		Assert.That(history.LookupFrame(1, 2, 3).Forward, Is.True);
	}

	[Test]
	public void RationalPresentationFramePreservesFractionalMidpointTie()
	{
		var history = new RecordingVisitHistory();
		var a = Visit(1, 0, 0);
		var b = Visit(2, 1, 3_000_000);
		history.Commit(1, a);
		history.End(1, a, b.StartTime);
		history.Commit(1, b);
		history.End(1, b, TimeSpan.FromTicks(6_000_000));
		// 10 Hz: midpoint is exactly 1.5 frames, not frame 2.
		var before = history.LookupPresentation(1,
			new(AudioPresentationAvailability.Available, 1, 49, 100), 10);
		var tie = history.LookupPresentation(1,
			new(AudioPresentationAvailability.Available, 1, 50, 100), 10);
		Assert.That(before.Visit, Is.EqualTo(a));
		Assert.That(before.Forward, Is.False);
		Assert.That(tie.Visit, Is.EqualTo(b));
		Assert.That(tie.Forward, Is.True);
	}

	[Test]
	public void ScriptIsNeverAnEditableTargetAndForwardDoesNotSkipIt()
	{
		RecordingVisitHistory history = new();
		RootRowVisit a = Visit(1, 5, 0);
		RootRowVisit script = Visit(2, 0, 100, editable: false, occurrence: 1);
		RootRowVisit b = Visit(3, 1, 200, occurrence: 2);
		history.Commit(1, a);
		history.End(1, a, script.StartTime);
		history.Commit(1, script);
		history.End(1, script, b.StartTime);
		history.Commit(1, b);
		history.End(1, b, TimeSpan.FromTicks(300));
		Assert.That(history.LookupTime(1, TimeSpan.FromTicks(50)),
			Is.EqualTo(new RecordingTarget(RecordingTargetAvailability.NonEditable, 1, script, true, false)));
		Assert.That(history.LookupTime(1, TimeSpan.FromTicks(199)),
			Is.EqualTo(new RecordingTarget(RecordingTargetAvailability.NonEditable, 1, script, false, false)));
		Assert.That(history.LookupTime(1, b.StartTime).Visit, Is.EqualTo(b));
		Assert.That(history.LookupTime(1, b.StartTime).Availability, Is.EqualTo(RecordingTargetAvailability.Editable));
	}

	[Test]
	public void BoundedHistoryDoesNotAdmitEarlierGenerationOrEvictedVisit()
	{
		RecordingVisitHistory history = new(capacity: 3);
		List<RootRowVisit> visits = [];
		for (int i = 0; i < 1000; i++)
		{
			RootRowVisit visit = Visit(i, 5, i * 100L);
			history.Commit(7, visit);
			history.End(7, visit, TimeSpan.FromTicks(i * 100L + 100));
			visits.Add(visit);
		}
		Assert.That(history.LookupTime(7, visits[996].StartTime).Availability,
			Is.EqualTo(RecordingTargetAvailability.Unavailable));
		Assert.That(history.LookupTime(7, visits[997].StartTime).Visit, Is.EqualTo(visits[997]));
		Assert.That(history.LookupTime(7, visits[999].StartTime).Visit, Is.EqualTo(visits[999]));
		var newer = Visit(1000, 5, 100_000);
		history.Commit(8, newer);
		history.End(8, newer, TimeSpan.FromTicks(100_100));
		Assert.That(history.LookupTime(7, visits[999].StartTime).Availability,
			Is.EqualTo(RecordingTargetAvailability.Unavailable));
		history.Invalidate();
		Assert.That(history.LookupTime(8, newer.StartTime).Availability,
			Is.EqualTo(RecordingTargetAvailability.Unavailable));
	}

	[Test]
	public void CorrectionUsesOnlyActualNaturalEditablePredecessor()
	{
		var history = new RecordingVisitHistory(capacity: 8);
		var a = Visit(1, 14, 0);
		var b = Visit(8, 15, 100); // descendant visits can consume ordinals
		var c = Visit(9, 5, 200, occurrence: 1) with { PatternCursorId = 11, PatternId = (ObjectId)5U };
		var jump = Visit(10, 6, 300, occurrence: 1) with
		{
			PatternCursorId = 11, PatternId = (ObjectId)5U, IsNavigationDestination = true,
		};
		var flow = jump with { Ordinal = 11, Row = 7, StartTime = TimeSpan.FromTicks(400),
			IsNavigationDestination = false, IsAuthoredFlowDestination = true };
		var script = Visit(12, 0, 500, editable: false, occurrence: 2);
		var afterScript = Visit(13, 5, 600, occurrence: 3);
		var wrap = afterScript with { Ordinal = 14, RootInvocationId = 99,
			StartTime = TimeSpan.FromTicks(700) };
		foreach (var visit in new[] { a, b, c, jump, flow, script, afterScript, wrap })
		{
			history.Commit(1, visit);
			history.End(1, visit, visit.StartTime + TimeSpan.FromTicks(100));
		}
		Assert.That(history.GetNaturalPredecessor(1, a), Is.Null);
		Assert.That(history.GetNaturalPredecessor(1, b), Is.EqualTo(a));
		Assert.That(history.GetNaturalPredecessor(1, c), Is.EqualTo(b));
		Assert.That(history.GetNaturalPredecessor(1, jump), Is.Null);
		Assert.That(history.GetNaturalPredecessor(1, flow), Is.Null);
		Assert.That(history.GetNaturalPredecessor(1, script), Is.Null);
		Assert.That(history.GetNaturalPredecessor(1, afterScript), Is.Null);
		Assert.That(history.GetNaturalPredecessor(1, wrap), Is.Null);
		Assert.That(history.GetNaturalPredecessor(2, c), Is.Null);
	}
}

using System;
using System.Threading;
using System.Threading.Tasks;

using Heresy.Core.Objects;
using Heresy.Core.Sequences;
using Heresy.Playback;
using Heresy.Render.Realtime;

using NUnit.Framework;

namespace Heresy.Tests.Playback;

[TestFixture]
public sealed class RecordingTargetDecisionTests
{
	[Test]
	public void PinnedIngressPositionSurvivesLaterObservationEvictionWithoutRecalculation()
	{
		var handle = new RecordingHeadHandle(1, 2, 3);
		var visit = new RootRowVisit(3, 4, 5, (ObjectId)6U, null, null,
			2, 8, null, true, TimeSpan.FromMilliseconds(120), null);
		var position = new AudioPresentationPosition(AudioPresentationAvailability.Available, 60, 1, 3);
		var target = new RecordingTarget(RecordingTargetAvailability.Editable, handle.Generation, visit, true, false);
		int clockCalls = 0, visitCalls = 0;
		bool visitKnown = false, admitted = true;
		var decision = new RecordingTargetDecision(handle, 123,
			() => ++clockCalls == 1 ? new(AudioPresentationAvailability.Pending)
				: clockCalls == 2 ? position : new(AudioPresentationAvailability.Unavailable),
			p =>
			{
				Assert.That(p, Is.EqualTo(position));
				visitCalls++;
				return visitKnown ? target : new(RecordingTargetAvailability.Pending,
					handle.Generation, null, false, false);
			}, () => admitted);
		Assert.That(decision.ResolveFromEditor().Availability, Is.EqualTo(RecordingTargetAvailability.Pending));
		Assert.That(decision.HasPresentationEvidence, Is.False);
		Assert.That(visitCalls, Is.Zero);
		Assert.That(decision.ResolveFromProducer().Availability, Is.EqualTo(RecordingTargetAvailability.Pending));
		Assert.That(decision.HasPresentationEvidence, Is.True);
		Assert.That(decision.ResolveFromEditor().Availability, Is.EqualTo(RecordingTargetAvailability.Pending));
		visitKnown = true;
		Assert.That(decision.ResolveFromProducer(), Is.EqualTo(target));
		Assert.That(decision.ResolveFromEditor(), Is.EqualTo(target));
		Assert.That(clockCalls, Is.EqualTo(2));
		Assert.That(visitCalls, Is.EqualTo(3));
		admitted = false;
		Assert.That(decision.HasPresentationEvidence, Is.False);
		Assert.That(decision.Result.Availability, Is.EqualTo(RecordingTargetAvailability.Unavailable));
	}

	[Test]
	public async Task ConcurrentResolutionPublishesOneImmutableVisitAndFencesRetiredAdmission()
	{
		var handle = new RecordingHeadHandle(1, 2, 3);
		var visit = new RootRowVisit(3, 4, 5, (ObjectId)6U, null, null,
			2, 8, null, true, TimeSpan.FromMilliseconds(120), null);
		var target = new RecordingTarget(RecordingTargetAvailability.Editable, handle.Generation, visit, true, false);
		using ManualResetEventSlim entered = new(), release = new();
		int calls = 0, admitted = 1;
		var decision = new RecordingTargetDecision(handle, 123, () =>
		{
			if (Interlocked.Increment(ref calls) == 1)
			{
				entered.Set();
				if (!release.Wait(TimeSpan.FromSeconds(5)))
					throw new TimeoutException();
			}
			return target;
		}, () => Volatile.Read(ref admitted) != 0);
		Task<RecordingTarget> editor = Task.Run(decision.ResolveFromEditor);
		try
		{
			Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
			Assert.That(decision.ResolveFromProducer(), Is.EqualTo(target));
		}
		finally { release.Set(); }
		Assert.That(await editor, Is.EqualTo(target));
		Assert.That(decision.Result, Is.EqualTo(target));
		Assert.That(decision.ResolveFromEditor(), Is.EqualTo(target));
		Assert.That(calls, Is.EqualTo(2), "neither caller recalculates after the winning publication");
		Volatile.Write(ref admitted, 0);
		Assert.That(decision.Result.Availability, Is.EqualTo(RecordingTargetAvailability.Unavailable));
		Assert.That(decision.ResolveFromProducer().Availability, Is.EqualTo(RecordingTargetAvailability.Unavailable));
	}
}

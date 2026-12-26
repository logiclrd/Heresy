using System;
using System.Diagnostics;
using System.Threading;

using Heresy.Render.Realtime;

using NUnit.Framework;

namespace Heresy.Tests.Render;

[TestFixture]
public sealed class OutputPresentationClockTests
{
	private sealed class Source : IAudioPresentationClockSource
	{
		private long _frames;
		public long Frames => Interlocked.Read(ref _frames);
		public AudioOutputFormat Format => new(1000, 1);
		public void Render(int frames, Span<float> pcm)
		{
			pcm.Clear();
			Interlocked.Add(ref _frames, frames);
		}
	}

	[Test]
	public void ActualQueueFrontierUsesAttachmentOffsetAndExactFraction()
	{
		var source = new Source();
		var clock = new OutputPresentationClock(1000);
		clock.Attach(source, 100);
		clock.Observe(100, 160, 70, 0, true); // old PCM still ahead
		clock.Observe(110, 165, 60, 0, true); // new source at frame 5
		Assert.That(clock.Lookup(source, 100).Availability, Is.EqualTo(AudioPresentationAvailability.Unavailable));
		Assert.That(clock.Lookup(source, 108), Is.EqualTo(new AudioPresentationPosition(
			AudioPresentationAvailability.Available, 2, 0, 10)));
		Assert.That(clock.Lookup(source, 109), Is.EqualTo(new AudioPresentationPosition(
			AudioPresentationAvailability.Available, 3, 5, 10)));
		Assert.That(clock.Lookup(source, 111).Availability, Is.EqualTo(AudioPresentationAvailability.Pending));
		clock.Observe(120, 180, 65, 0, true);
		Assert.That(clock.Lookup(source, 109), Is.EqualTo(new AudioPresentationPosition(
			AudioPresentationAvailability.Available, 3, 5, 10)),
			"delayed dispatch must resolve the same ingress evidence");
	}

	[Test]
	public void LatestPresentationDoesNotExtrapolateOrUseDetachedFrontiers()
	{
		var source = new Source();
		var clock = new OutputPresentationClock(1000);
		clock.Attach(source, 100);
		Assert.That(clock.LookupLatest(source).Availability, Is.EqualTo(AudioPresentationAvailability.Pending));
		clock.Observe(100, 160, 70, 0, true);
		Assert.That(clock.LookupLatest(source).Availability, Is.EqualTo(AudioPresentationAvailability.Unavailable));
		clock.Observe(110, 165, 60, 0, true);
		Assert.That(clock.LookupLatest(source), Is.EqualTo(new AudioPresentationPosition(
			AudioPresentationAvailability.Available, 5)));
		Assert.That(clock.Lookup(source, 111).Availability, Is.EqualTo(AudioPresentationAvailability.Pending));
		clock.Observe(120, 165, 60, 2, false);
		Assert.That(clock.LookupLatest(source).Availability, Is.EqualTo(AudioPresentationAvailability.Unavailable));
		clock.Attach(new Source(), 165);
		Assert.That(clock.LookupLatest(source).Availability, Is.EqualTo(AudioPresentationAvailability.Unavailable));
	}

	[Test]
	public void PausesEmptyQueuesLongStallsAndEvictionDoNotInventContinuity()
	{
		var source = new Source();
		var clock = new OutputPresentationClock(1000, capacity: 5);
		clock.Attach(source, 0);
		clock.Observe(0, 20, 20, 0, true);
		clock.Observe(10, 30, 20, 0, true);
		Assert.That(clock.Lookup(source, 5).SourceFrame, Is.EqualTo(5));
		clock.Observe(20, 30, 20, 2, false);
		clock.Observe(30, 30, 20, 4, true);
		Assert.That(clock.Lookup(source, 15).Availability, Is.EqualTo(AudioPresentationAvailability.Unavailable));
		Assert.That(clock.Lookup(source, 25).Availability, Is.EqualTo(AudioPresentationAvailability.Unavailable));
		clock.Observe(40, 40, 20, 4, true);
		Assert.That(clock.Lookup(source, 35).SourceFrame, Is.EqualTo(15));
		clock.Observe(50, 40, 0, 4, true);
		clock.Observe(60, 60, 15, 4, true);
		Assert.That(clock.Lookup(source, 45).Availability, Is.EqualTo(AudioPresentationAvailability.Unavailable));
		Assert.That(clock.Lookup(source, 55).Availability, Is.EqualTo(AudioPresentationAvailability.Unavailable));
		clock.Observe(1000, 70, 15, 4, true);
		Assert.That(clock.Lookup(source, 900).Availability, Is.EqualTo(AudioPresentationAvailability.Unavailable));
		clock.Observe(1010, 80, 15, 4, true);
		Assert.That(clock.Lookup(source, 1005).SourceFrame, Is.EqualTo(60));
		Assert.That(clock.Lookup(source, 5).Availability, Is.EqualTo(AudioPresentationAvailability.Unavailable));
		clock.Attach(new Source(), 80);
		Assert.That(clock.Lookup(source, 1010).Availability, Is.EqualTo(AudioPresentationAvailability.Unavailable));
	}

	// The simulated native queue owns the deterministic observation time;
	// no tests wait for wall-clock interpolation or assume render timing.
	private sealed class Queue : IQueuedPcmDestination
	{
		private readonly object _gate = new();
		private long _time, _observed;
		private int _queued;
		public long ObservedTime => Interlocked.Read(ref _observed);
		public void Advance(long time, int consume)
		{
			lock (_gate)
			{
				if (consume > _queued) throw new InvalidOperationException();
				_queued -= consume;
				_time = time;
			}
		}
		public int ObserveQueuedFrames()
		{
			lock (_gate)
			{
				Interlocked.Exchange(ref _observed, _time);
				return _queued;
			}
		}
		public void Submit(ReadOnlySpan<float> pcm)
		{
			lock (_gate) _queued += pcm.Length;
		}
		public void ChangeSource(bool attached, bool preserveBufferedAudio)
		{
			if (!preserveBufferedAudio) throw new InvalidOperationException();
		}
	}

	[Test]
	public void CommittedProducerMapsQueueLeadAndNewSourceDuringOverlap()
	{
		var queue = new Queue();
		var first = new Source();
		using var producer = new BufferedAudioOutputSource(first, 12, 4,
			destination: queue, transitionFadeFrames: 2,
			presentationTimestamp: () => queue.ObservedTime);
		long tick = Math.Max(1, Stopwatch.Frequency / 100);
		void Wait(Func<bool> condition)
		{
			Assert.That(SpinWait.SpinUntil(() => producer.RenderingFault is not null || condition(),
				TimeSpan.FromSeconds(5)), Is.True);
			Assert.That(producer.RenderingFault, Is.Null);
		}
		Wait(() => producer.BufferedFrames == 12);
		queue.Advance(tick, 0);
		Wait(() => producer.LookupPresentation(first, tick).Availability == AudioPresentationAvailability.Available);
		queue.Advance(tick * 2, 8);
		Wait(() => producer.BufferedFrames == 12 && first.Frames == 20
			&& producer.LookupPresentation(first, tick * 2).Availability == AudioPresentationAvailability.Available);
		long midpoint = tick + tick / 2;
		var mapped = producer.LookupPresentation(first, midpoint);
		Assert.That(mapped.Availability, Is.EqualTo(AudioPresentationAvailability.Available));
		Assert.That(mapped.SourceFrame, Is.EqualTo((8 * (tick / 2)) / tick));
		Assert.That(first.Frames, Is.EqualTo(20), "the renderer is well ahead");
		var second = new Source();
		producer.ReplaceSource(second);
		Assert.That(producer.LookupPresentation(first, midpoint).Availability,
			Is.EqualTo(AudioPresentationAvailability.Unavailable));
		queue.Advance(tick * 3, 8);
		Wait(() => producer.BufferedFrames == 12 && second.Frames == 8);
		queue.Advance(tick * 4, 8);
		Wait(() => producer.BufferedFrames == 12 && second.Frames == 16
			&& producer.LookupPresentation(second, tick * 4).Availability == AudioPresentationAvailability.Available);
		Assert.That(producer.LookupPresentation(second, tick * 4).SourceFrame, Is.EqualTo(4));
		Assert.That(producer.LookupPresentation(second, tick * 3).Availability,
			Is.EqualTo(AudioPresentationAvailability.Unavailable), "previous source PCM still precedes new source frame zero");
	}
}

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Heresy.Render.Realtime;

using NUnit.Framework;

namespace Heresy.Tests.Render;

[TestFixture]
public sealed class QueuedPcmDestinationTests
{
	[Test]
	public void DirectProducerFillsBoundedQueueAndResumesContiguousFramesAfterDrain()
	{
		var queue = new FakeQueue(12);
		var source = new SequenceSource(1);
		using var producer = new BufferedAudioOutputSource(source, 12, 4,
			profileProducerRender: true, destination: queue);
		WaitFull(producer, 12);
		Assert.That(queue.Submitter, Is.EqualTo(source.ThreadId));
		Assert.That(queue.Submitter, Is.Not.EqualTo(Environment.CurrentManagedThreadId));
		Assert.That(source.Frames, Is.EqualTo(12));
		Assert.That(queue.Drain(8), Is.EqualTo(new float[] { 1, 2, 3, 4, 5, 6, 7, 8 }));
		WaitFull(producer, 12, expectedRenderedFrames: 20);
		Assert.That(queue.Drain(12), Is.EqualTo(new float[] {
			9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20 }));
		Assert.That(producer.UnderrunCount, Is.Zero);
		Assert.That(producer.RenderingFault, Is.Null);
		Assert.Throws<InvalidOperationException>(() => producer.Render(1, new float[1]));
	}

	[Test]
	public void FullQueueReplacementDiscardsOldPcmAndNaturalDetachPreservesFinalPcm()
	{
		var queue = new FakeQueue(12);
		var first = new SequenceSource(1);
		var second = new SequenceSource(101);
		using var producer = new BufferedAudioOutputSource(first, 12, 4,
			profileProducerRender: true, destination: queue);
		WaitFull(producer, 12);
		producer.ReplaceSource(second);
		WaitFull(producer, 12);
		Assert.That(first.Frames, Is.EqualTo(12));
		Assert.That(queue.ClearCount, Is.EqualTo(1));
		producer.ReplaceSource(null, preserveBufferedAudio: true);
		Assert.That(queue.ClearCount, Is.EqualTo(1));
		Assert.That(queue.Drain(12), Is.EqualTo(new float[] {
			101, 102, 103, 104, 105, 106, 107, 108, 109, 110, 111, 112 }));
		WaitFull(producer, 12, expectedRenderedFrames: 36);
		Assert.That(queue.Drain(12), Is.All.Zero);
		Assert.That(second.Frames, Is.EqualTo(12));
	}

	[Test]
	public void FailedNativeClearAcknowledgesInsteadOfStrandingControlThread()
	{
		var queue = new FakeQueue(12);
		using var producer = new BufferedAudioOutputSource(new SequenceSource(1), 12, 4,
			profileProducerRender: true, destination: queue);
		WaitFull(producer, 12);
		queue.FailClear = true;
		Assert.Throws<InvalidOperationException>(() => producer.ReplaceSource(null));
		Assert.That(producer.RenderingFault, Is.Not.Null);
		Assert.That(producer.HasAttachedSource, Is.False);
	}

	[Test]
	public void IdleAttachmentResetsThresholdWithoutInventingConsumedFrames()
	{
		var clock = new AudioOutputIdleClock(100);
		Assert.That(clock.ObserveRequest(1000, false), Is.True);
		clock.ObserveAttachment();
		Assert.That(clock.IsPauseDue, Is.False);
		Assert.That(clock.RequestedFrames, Is.EqualTo(1000));
		Assert.That(clock.ObserveRequest(999, false), Is.False);
		Assert.That(clock.ObserveRequest(1, false), Is.True);
	}

	[Test]
	public async Task NestedReservationsIncreaseTargetAndDrainWithoutDiscard()
	{
		var queue = new FakeQueue(32);
		using var producer = new BufferedAudioOutputSource(new SequenceSource(1), 12, 4,
			profileProducerRender: true, destination: queue);
		WaitFull(producer, 12);
		using var lower = producer.ReserveFrames(20, () => true)!;
		using var higher = producer.ReserveFrames(32, () => true)!;
		Assert.That(await higher.WaitUntilFilledAsync(TimeSpan.FromSeconds(5)), Is.True);
		WaitFull(producer, 32);
		Assert.That(producer.TargetFrames, Is.EqualTo(32));
		higher.Dispose();
		Assert.That(producer.TargetFrames, Is.EqualTo(20));
		Assert.That(queue.ClearCount, Is.Zero);
		Assert.That(queue.Drain(12), Is.EqualTo(new float[] {
			1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }));
		lower.Dispose();
		Assert.That(producer.TargetFrames, Is.EqualTo(12));
		Assert.That(queue.Drain(20), Is.EqualTo(new float[] {
			13, 14, 15, 16, 17, 18, 19, 20, 21, 22,
			23, 24, 25, 26, 27, 28, 29, 30, 31, 32 }));
		WaitFull(producer, 12, expectedRenderedFrames: 44);
		Assert.That(queue.Drain(12), Is.EqualTo(new float[] {
			33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44 }));
		Assert.That(queue.ClearCount, Is.Zero);
		Assert.That(producer.RenderingFault, Is.Null);
	}

	[Test]
	public async Task ReservationBecomesInactiveAfterDisposal()
	{
		var queue = new FakeQueue(24);
		var producer = new BufferedAudioOutputSource(new SequenceSource(1), 12, 4,
			destination: queue);
		using var reserve = producer.ReserveFrames(24, () => true)!;
		producer.Dispose();
		Assert.That(reserve.IsActive, Is.False);
		Assert.That(await reserve.WaitUntilFilledAsync(TimeSpan.FromSeconds(1)), Is.False);
		Assert.DoesNotThrow(reserve.Dispose);
	}

	[Test]
	public async Task ReservationWaitTimesOutWhenRenderingCannotFill()
	{
		using var entered = new ManualResetEventSlim(false);
		using var release = new ManualResetEventSlim(false);
		var source = new BlockedSource(entered, release);
		using var producer = new BufferedAudioOutputSource(source, 12, 4,
			destination: new FakeQueue(24));
		try
		{
			Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
			using var reserve = producer.ReserveFrames(24, () => true)!;
			Assert.That(await reserve.WaitUntilFilledAsync(TimeSpan.FromMilliseconds(20)), Is.False);
			Assert.That(producer.TargetFrames, Is.EqualTo(24));
		}
		finally { release.Set(); }
	}

	private sealed class BlockedSource(ManualResetEventSlim entered,
		ManualResetEventSlim release) : IAudioOutputSource
	{
		public AudioOutputFormat Format => new(48000, 1);
		public void Render(int frameCount, Span<float> destination)
		{
			entered.Set();
			release.Wait();
			destination.Clear();
		}
	}

	private static void WaitFull(BufferedAudioOutputSource producer, int frames,
		long expectedRenderedFrames = 0)
	{
		Assert.That(SpinWait.SpinUntil(() => producer.RenderingFault is not null
			|| (producer.BufferedFrames == frames
				&& producer.ProducerRenderedFrames >= expectedRenderedFrames),
			TimeSpan.FromSeconds(5)), Is.True);
		Assert.That(producer.RenderingFault, Is.Null);
	}

	private sealed class SequenceSource(int start) : IAudioOutputSource
	{
		private int _frames, _threadId;
		public AudioOutputFormat Format => new(48000, 1);
		public int Frames => Volatile.Read(ref _frames);
		public int ThreadId => Volatile.Read(ref _threadId);
		public void Render(int frameCount, Span<float> destination)
		{
			Volatile.Write(ref _threadId, Environment.CurrentManagedThreadId);
			for (int i = 0; i < frameCount; i++)
				destination[i] = start + _frames + i;
			Interlocked.Add(ref _frames, frameCount);
		}
	}

	private sealed class FakeQueue(int capacity) : IQueuedPcmDestination
	{
		private readonly object _gate = new();
		private readonly Queue<float> _pcm = new();
		public int Submitter { get; private set; }
		public int ClearCount { get; private set; }
		public bool FailClear { get; set; }
		public int ObserveQueuedFrames() { lock (_gate) return _pcm.Count; }
		public void Submit(ReadOnlySpan<float> pcm)
		{
			lock (_gate)
			{
				if (_pcm.Count + pcm.Length > capacity)
					throw new InvalidOperationException("Queue capacity exceeded.");
				Submitter = Environment.CurrentManagedThreadId;
				foreach (float sample in pcm) _pcm.Enqueue(sample);
			}
		}
		public void ChangeSource(bool attached, bool preserveBufferedAudio)
		{
			lock (_gate)
			{
				if (preserveBufferedAudio) return;
				if (FailClear) throw new InvalidOperationException("Simulated clear failure.");
				_pcm.Clear();
				ClearCount++;
			}
		}
		public float[] Drain(int frames)
		{
			lock (_gate)
			{
				float[] result = new float[frames];
				for (int i = 0; i < frames; i++) result[i] = _pcm.Dequeue();
				return result;
			}
		}
	}
}

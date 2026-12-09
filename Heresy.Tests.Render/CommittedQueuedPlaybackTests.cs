using System;
using System.Collections.Generic;
using System.Threading;

using Heresy.Core.Sequencing;
using Heresy.Render.Realtime;
using NUnit.Framework;

namespace Heresy.Tests.Render;

[TestFixture]
public sealed class CommittedQueuedPlaybackTests
{
	[Test]
	public void FullQueueReplacementPreservesPcmAndRetiresOnlyAfterActualFade()
	{
		var queue = new FakeQueue(12);
		var a = new Source(1);
		var b = new Source(100);
		using var producer = Create(a, queue);
		WaitFull(producer, 12, 12);
		producer.ReplaceSource(b);
		Assert.That(a.Frames, Is.EqualTo(12));
		Assert.That(a.Disposals, Is.Zero);
		Assert.That(a.Stops, Is.Zero);
		Assert.That(a.Retirements, Is.EqualTo(1));
		Assert.That(b.Commits, Is.EqualTo(1));
		Assert.That(queue.Drain(12), Is.EqualTo(new float[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }));
		WaitFull(producer, 12, 24);
		float[] mixed = queue.Drain(12);
		for (int i = 0; i < mixed.Length; i++)
		{
			double gain = i < 5 ? 0.5 * (1 + Math.Cos(Math.PI * i / 4)) : 0;
			Assert.That(mixed[i], Is.EqualTo(100 + i + (13 + i) * gain).Within(0.0001));
		}
		Assert.That(a.Frames, Is.EqualTo(17));
		Assert.That(a.Disposals, Is.Zero, "No disposal on PCM producer.");
		int controlThread = Environment.CurrentManagedThreadId;
		producer.DrainRetiredSources();
		Assert.That(a.Disposals, Is.EqualTo(1));
		Assert.That(a.DisposalThread, Is.EqualTo(controlThread));
		Assert.That(b.Disposals, Is.Zero);
		Assert.That(queue.ClearCount, Is.Zero);
		producer.Dispose();
		Assert.That(a.Disposals, Is.EqualTo(1));
		Assert.That(b.Disposals, Is.EqualTo(1));
	}

	[Test]
	public void MultipleFullQueueReplacementsDoNotGrowQueueAndStopFadesAllRetirements()
	{
		var queue = new FakeQueue(12);
		var a = new Source(1);
		var b = new Source(100);
		var c = new Source(200);
		using var producer = Create(a, queue);
		WaitFull(producer, 12, 12);
		producer.ReplaceSource(b);
		producer.ReplaceSource(c);
		producer.ReplaceSource(null);
		producer.ReplaceSource(null);
		Assert.That(producer.HasAttachedSource, Is.False);
		Assert.That(queue.Attached, Is.True, "Fading graph remains attached until silence.");
		Assert.That(queue.Count, Is.EqualTo(12));
		Assert.That(queue.Drain(12), Is.EqualTo(new float[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }));
		WaitFull(producer, 12, 24);
		float[] mixed = queue.Drain(12);
		for (int i = 0; i < mixed.Length; i++)
		{
			double gain = i < 5 ? 0.5 * (1 + Math.Cos(Math.PI * i / 4)) : 0;
			Assert.That(mixed[i], Is.EqualTo((13 + i + 100 + i + 200 + i) * gain).Within(0.0001));
		}
		Assert.That(a.Frames, Is.EqualTo(17));
		Assert.That(b.Frames, Is.EqualTo(5));
		Assert.That(c.Frames, Is.EqualTo(5));
		Assert.That(queue.Attached, Is.False);
		producer.DrainRetiredSources();
		Assert.That(a.Disposals + b.Disposals + c.Disposals, Is.EqualTo(3));
		Assert.That(queue.ClearCount, Is.Zero);
	}

	[Test]
	public void NaturalDetachPreservesQueueWithoutAdditionalSourceRendering()
	{
		var queue = new FakeQueue(12);
		var a = new Source(1);
		using var producer = Create(a, queue);
		WaitFull(producer, 12, 12);
		producer.ReplaceSource(null, preserveBufferedAudio: true);
		producer.DrainRetiredSources();
		Assert.That(a.Disposals, Is.EqualTo(1));
		Assert.That(a.Retirements, Is.Zero);
		Assert.That(queue.Drain(12), Is.EqualTo(new float[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }));
		WaitFull(producer, 12, 24);
		Assert.That(queue.Drain(12), Is.All.Zero);
		Assert.That(a.Frames, Is.EqualTo(12));
		Assert.That(queue.Attached, Is.False);
	}

	[Test]
	public void FailedNativeTransitionDoesNotTakeOwnershipOfIncomingSource()
	{
		var queue = new FakeQueue(12);
		var a = new Source(1);
		var b = new Source(100);
		using var producer = Create(a, queue);
		WaitFull(producer, 12, 12);
		queue.FailChange = true;
		Assert.Throws<InvalidOperationException>(() => producer.ReplaceSource(b));
		Assert.That(producer.RenderingFault, Is.Not.Null);
		Assert.That(b.Commits, Is.Zero);
		producer.Dispose();
		Assert.That(a.Disposals, Is.EqualTo(1));
		Assert.That(b.Disposals, Is.Zero);
		b.Dispose();
	}

	[Test]
	public void StalledRendererIsCooperativelyInterruptedBeforeEmergencyReplacement()
	{
		var queue = new FakeQueue(12);
		using var entered = new ManualResetEventSlim();
		using var stopped = new ManualResetEventSlim();
		var a = new Source(1, entered, stopped);
		var b = new Source(100);
		using var producer = Create(a, queue);
		Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
		producer.ReplaceSource(b);
		WaitFull(producer, 12, 12);
		Assert.That(a.Stops, Is.EqualTo(1));
		Assert.That(a.Retirements, Is.Zero);
		Assert.That(queue.Drain(12), Is.EqualTo(new float[] { 100, 101, 102, 103, 104, 105, 106, 107, 108, 109, 110, 111 }));
		producer.DrainRetiredSources();
		Assert.That(a.Disposals, Is.EqualTo(1));
		Assert.That(producer.RenderingFault, Is.Null);
	}

	[Test]
	public void InputEpochCanDetachWithoutDisablingEmergencyCancellation()
	{
		using var epoch = new CancellationTokenSource();
		var lifetime = new SequencingCancellation(epoch.Token);
		lifetime.DetachExternalCancellation();
		epoch.Cancel();
		Assert.That(lifetime.IsCancellationRequested, Is.False);
		Assert.DoesNotThrow(lifetime.ThrowIfCancellationRequested);
		lifetime.RequestStop();
		Assert.Throws<OperationCanceledException>(lifetime.ThrowIfCancellationRequested);
	}

	private static BufferedAudioOutputSource Create(Source source, FakeQueue queue)
		=> new(source, 12, 4, profileProducerRender: true, destination: queue,
			transitionFadeFrames: 5);

	private static void WaitFull(BufferedAudioOutputSource producer, int frames, long rendered)
	{
		Assert.That(SpinWait.SpinUntil(() => producer.RenderingFault is not null
			|| (producer.BufferedFrames == frames && producer.ProducerRenderedFrames >= rendered),
			TimeSpan.FromSeconds(5)), Is.True);
		Assert.That(producer.RenderingFault, Is.Null);
	}

	private sealed class Source(int initial, ManualResetEventSlim? entered = null,
		ManualResetEventSlim? stopped = null)
		: IAudioOutputSource, ICommittedPlaybackSource, ICooperativeRenderStop, IDisposable
	{
		private int _frames, _stops, _retirements, _commits, _disposals;
		public AudioOutputFormat Format => new(48000, 1);
		public int Frames => Volatile.Read(ref _frames);
		public int Stops => Volatile.Read(ref _stops);
		public int Retirements => Volatile.Read(ref _retirements);
		public int Commits => Volatile.Read(ref _commits);
		public int Disposals => Volatile.Read(ref _disposals);
		public int DisposalThread { get; private set; }
		public void CommitForBufferedPlayback() => Interlocked.Increment(ref _commits);
		public void BeginRetirement() => Interlocked.Increment(ref _retirements);
		public void RequestStop()
		{
			Interlocked.Increment(ref _stops);
			stopped?.Set();
		}
		public void Render(int frameCount, Span<float> destination)
		{
			if (entered is not null)
			{
				entered.Set();
				stopped!.Wait();
				throw new OperationCanceledException();
			}
			for (int i = 0; i < frameCount; i++)
				destination[i] = initial + _frames + i;
			Interlocked.Add(ref _frames, frameCount);
		}
		public void Dispose()
		{
			DisposalThread = Environment.CurrentManagedThreadId;
			Interlocked.Increment(ref _disposals);
		}
	}

	private sealed class FakeQueue(int capacity) : IQueuedPcmDestination
	{
		private readonly object _gate = new();
		private readonly Queue<float> _pcm = new();
		private int _attached = 1;
		public bool Attached => Volatile.Read(ref _attached) != 0;
		public bool FailChange { get; set; }
		public int ClearCount { get; private set; }
		public int Count => ObserveQueuedFrames();
		public int ObserveQueuedFrames() { lock (_gate) return _pcm.Count; }
		public void Submit(ReadOnlySpan<float> pcm)
		{
			lock (_gate)
			{
				if (_pcm.Count + pcm.Length > capacity)
					throw new InvalidOperationException("Queue capacity exceeded.");
				foreach (float sample in pcm) _pcm.Enqueue(sample);
			}
		}
		public void ChangeSource(bool attached, bool preserveBufferedAudio)
		{
			if (FailChange) throw new InvalidOperationException("Native transition failure.");
			if (!preserveBufferedAudio)
			{
				lock (_gate) { _pcm.Clear(); ClearCount++; }
			}
			Volatile.Write(ref _attached, attached ? 1 : 0);
		}
		public void EndAttachment() => Volatile.Write(ref _attached, 0);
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

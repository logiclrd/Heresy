using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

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

	[Test]
	public void QuiescentAttachedSourceRetainsLogicalIdentityAndInputWakeAcknowledgesFullQueue()
	{
		var queue = new FakeQueue(12);
		var source = new InteractiveSource();
		using var producer = new BufferedAudioOutputSource(source, 12, 4,
			profileProducerRender: true, destination: queue, transitionFadeFrames: 5);
		WaitFull(producer, 12, 12);
		Assert.That(producer.HasAttachedSource, Is.True);
		Assert.That(queue.Attached, Is.False);
		source.Enqueue();
		producer.NotifyInput();
		Assert.That(SpinWait.SpinUntil(() => !producer.HasPendingInputWake,
			TimeSpan.FromSeconds(5)), Is.True);
		Assert.That(queue.InputWakes, Is.EqualTo(1));
		Assert.That(queue.Count, Is.EqualTo(12));
		Assert.That(queue.Drain(12), Is.All.Zero);
		WaitFull(producer, 12, 24);
		Assert.That(queue.Drain(12), Is.EqualTo(new float[] { 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0 }));
		Assert.That(queue.Attached, Is.False);
		Assert.That(source.Disposed, Is.False);
		Assert.That(producer.HasAttachedSource, Is.True);
		WaitFull(producer, 12, 36);
		producer.ReplaceSource(null);
		producer.DrainRetiredSources();
		Assert.That(source.Disposed, Is.True, "Idle source needs no fade of silence.");
		Assert.That(queue.Attached, Is.False);
		Assert.That(queue.ClearCount, Is.Zero);
	}

	[Test]
	public void CompositeKeepsFadesActiveThenAdoptsQuiescentSurvivor()
	{
		var queue = new FakeQueue(12);
		var outgoing = new Source(1);
		var incoming = new InteractiveSource();
		using var producer = Create(outgoing, queue);
		WaitFull(producer, 12, 12);
		producer.ReplaceSource(incoming);
		queue.Drain(4);
		WaitFull(producer, 12, 16);
		Assert.That(queue.Attached, Is.True, "Incoming idle member cannot end a retiring fade.");
		queue.Drain(4);
		WaitFull(producer, 12, 20);
		Assert.That(queue.Attached, Is.False, "Collapse recognizes quiescent survivor.");
		Assert.That(producer.HasAttachedSource, Is.True);
		Assert.That(incoming.Disposed, Is.False);
	}

	private sealed class InteractiveSource : IAudioOutputSource, IRenderQuiescenceSource, IDisposable
	{
		private IRenderActivityObserver? _observer;
		private int _pending;
		public AudioOutputFormat Format => new(48000, 1);
		public bool IsRenderQuiescent { get; private set; }
		public bool Disposed { get; private set; }
		public void SetRenderActivityObserver(IRenderActivityObserver observer) => _observer = observer;
		public void Enqueue() => Interlocked.Exchange(ref _pending, 1);
		public void Render(int frames, Span<float> output)
		{
			if (Interlocked.Exchange(ref _pending, 0) != 0)
			{
				IsRenderQuiescent = false;
				_observer!.RenderActivityChanged(this, false);
				output.Fill(1);
			}
			if (!IsRenderQuiescent)
			{
				IsRenderQuiescent = true;
				_observer!.RenderActivityChanged(this, true);
			}
		}
		public void Dispose() => Disposed = true;
	}

	[Test]
	public void PausedFullQueueStopsPollingAndResumeRestoresTimedObservation()
	{
		var queue = new FakeQueue(12) { IsConsumptionRunning = false };
		using var producer = Create(new Source(1), queue);
		WaitForPausedQueue(producer, 12);
		long observations = producer.ProducerQueueObservations;
		long timeouts = producer.ProducerTimedQueueTimeouts;
		Thread.Sleep(75);
		Assert.That(producer.ProducerQueueObservations, Is.EqualTo(observations));
		Assert.That(producer.ProducerTimedQueueTimeouts, Is.EqualTo(timeouts));
		Assert.That(producer.IsProducerWaitingForPausedQueue, Is.True);

		queue.IsConsumptionRunning = true;
		producer.NotifyConsumptionChanged();
		queue.Drain(4);
		WaitFull(producer, 12, 16);
		Assert.That(SpinWait.SpinUntil(() => producer.ProducerTimedQueueTimeouts > timeouts,
			TimeSpan.FromSeconds(5)), Is.True);
		queue.IsConsumptionRunning = false;
		producer.NotifyConsumptionChanged();
		WaitForPausedQueue(producer, 12);
	}

	[Test]
	public async Task PausedProducerFillsLargerReservationAndAnswersFreshReadinessRequests()
	{
		var queue = new FakeQueue(24) { IsConsumptionRunning = false };
		using var producer = Create(new Source(1), queue);
		WaitForPausedQueue(producer, 12);
		using (var reserve = producer.ReserveFrames(24, () => true)!)
		{
			Assert.That(await reserve.WaitUntilFilledAsync(TimeSpan.FromSeconds(5)), Is.True);
			WaitForPausedQueue(producer, 24);
			long observations = producer.ProducerQueueObservations;
			Assert.That(await reserve.WaitUntilFilledAsync(TimeSpan.FromSeconds(5)), Is.True,
				"An already-full paused queue must still report a fresh observation.");
			Assert.That(producer.ProducerQueueObservations, Is.GreaterThan(observations));
			WaitForPausedQueue(producer, 24);
		}
		Assert.That(producer.TargetFrames, Is.EqualTo(12));
		Assert.That(queue.Count, Is.EqualTo(24), "Releasing a reserve never clears PCM.");
		queue.IsConsumptionRunning = true;
		producer.NotifyConsumptionChanged();
		queue.Drain(16);
		WaitFull(producer, 12, 28);
		Assert.That(queue.ClearCount, Is.Zero);
	}

	[Test]
	public void SourceSwitchAndInputWakeAreAcknowledgedWhilePausedAndFull()
	{
		var queue = new FakeQueue(12) { IsConsumptionRunning = false };
		var outgoing = new InteractiveSource();
		var incoming = new InteractiveSource();
		using var producer = new BufferedAudioOutputSource(outgoing, 12, 4,
			profileProducerRender: true, destination: queue, transitionFadeFrames: 5);
		WaitForPausedQueue(producer, 12);
		outgoing.Enqueue();
		producer.NotifyInput();
		Assert.That(SpinWait.SpinUntil(() => !producer.HasPendingInputWake,
			TimeSpan.FromSeconds(5)), Is.True);
		Assert.That(queue.InputWakes, Is.EqualTo(1));
		Assert.That(queue.Count, Is.EqualTo(12));
		producer.ReplaceSource(incoming);
		producer.DrainRetiredSources();
		Assert.That(outgoing.Disposed, Is.True);
		WaitForPausedQueue(producer, 12);
		Assert.That(queue.Count, Is.EqualTo(12));
		Assert.That(queue.IsConsumptionRunning, Is.False);
		incoming.Enqueue();
		producer.NotifyInput();
		queue.IsConsumptionRunning = true;
		producer.NotifyConsumptionChanged();
		queue.Drain(12);
		WaitFull(producer, 12, 24);
		Assert.That(queue.Drain(12), Is.EqualTo(new float[] { 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0 }));
		Assert.That(queue.ClearCount, Is.Zero);
	}

	[Test]
	public void DisposeWakesAndJoinsPausedProducerWithoutResumingDevice()
	{
		var queue = new FakeQueue(12) { IsConsumptionRunning = false };
		var source = new Source(1);
		using var producer = Create(source, queue);
		WaitForPausedQueue(producer, 12);
		producer.Dispose();
		Assert.That(source.Disposals, Is.EqualTo(1));
		Assert.That(producer.IsProducerWaitingForPausedQueue, Is.False);
		Assert.That(queue.IsConsumptionRunning, Is.False);
	}

	private static void WaitForPausedQueue(BufferedAudioOutputSource producer, int frames)
	{
		Assert.That(SpinWait.SpinUntil(() => producer.RenderingFault is not null
			|| (producer.BufferedFrames == frames && producer.IsProducerWaitingForPausedQueue),
			TimeSpan.FromSeconds(5)), Is.True);
		Assert.That(producer.RenderingFault, Is.Null);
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
		private int _running = 1;
		public bool IsConsumptionRunning
		{
			get => Volatile.Read(ref _running) != 0;
			set => Volatile.Write(ref _running, value ? 1 : 0);
		}
		public bool Attached => Volatile.Read(ref _attached) != 0;
		public bool FailChange { get; set; }
		public int ClearCount { get; private set; }
		private int _inputWakes;
		public int InputWakes => Volatile.Read(ref _inputWakes);
		public void ObserveInputWake() => Interlocked.Increment(ref _inputWakes);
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

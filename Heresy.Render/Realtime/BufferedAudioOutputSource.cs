using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

using Heresy.Core.Sequencing;
using Heresy.Render.Filters;

namespace Heresy.Render.Realtime;

/// <summary>Optional direct PCM queue, exclusively owned by the rendering
/// worker. Submit must copy the span synchronously, never wait for drain.</summary>
public interface IQueuedPcmDestination
{
	int ObserveQueuedFrames();
	void Submit(ReadOnlySpan<float> pcm);
	void ChangeSource(bool attached, bool preserveBufferedAudio);
}

/// <summary>
/// Single-producer/single-consumer bounded PCM ring. A dedicated worker owns
/// sequencing, scripts, recursive instruments and all source.Render calls.
/// System audio callbacks only copy already rendered interleaved float PCM.
/// Silence on underrun never advances the rendering source's musical clock.
/// </summary>
public sealed class BufferedAudioOutputSource : ILiveAudioOutputSource, IDisposable
{
	private IAudioOutputSource? _source;
	private readonly object _controlGate = new();
	private sealed record SourceSwitch(IAudioOutputSource? Source, FirPreparationScheduler? Scheduler,
		bool PreserveBufferedAudio);
	private SourceSwitch? _pendingSwitch;
	private readonly AutoResetEvent _switched = new(false);
	// Producer publishes the exclusive end of obsolete PCM; only the
	// consumer advances the read cursor. Never overwrite unread storage.
	private long _discardBefore;
	private readonly int _fadeFrames;
	private readonly float[] _samples;
	private readonly IQueuedPcmDestination? _destination;
	private long _observedQueuedFrames;
	private Exception? _switchFault;
	private readonly int _capacityFrames;
	private readonly int _blockFrames;
	private readonly bool _profileProducerRender;
	private long _producerBlockCount;
	private long _producerRenderedFrames;
	private long _producerRenderTicks;
	private long _peakProducerRenderTicks;
	private long _producerBlocksOverBudget;
	private readonly AutoResetEvent _wake = new(false);
	private readonly Thread _worker;
    private FirPreparationScheduler? _firScheduler;
	// Device-lifetime qualification totals include retired source workers.
	// Read/merge only on non-PCM threads under the source-control gate.
	private long _retiredCompletedMulti, _retiredCancelledMulti,
		_retiredConstituents, _retiredAllocated, _retiredAbandoned, _retiredTicks;
	private int _retiredPeakQueue;
	private long _readFrames;
	private long _writtenFrames;
	private long _underruns;
	private Exception? _fault;
	private int _disposed;

	public BufferedAudioOutputSource(
		IAudioOutputSource source,
		int capacityFrames = 2048,
		int blockFrames = 256,
		bool profileProducerRender = false,
		IQueuedPcmDestination? destination = null)
	{
		_source = source ?? throw new ArgumentNullException(nameof(source));
		if (capacityFrames <= 0)
			throw new ArgumentOutOfRangeException(nameof(capacityFrames));
		if (blockFrames <= 0 || blockFrames > capacityFrames)
			throw new ArgumentOutOfRangeException(nameof(blockFrames));
		Format = source.Format;
		_fadeFrames = Math.Max(1, Format.SampleRate / 500); // 2 ms
		_capacityFrames = capacityFrames;
		_blockFrames = blockFrames;
		_profileProducerRender = profileProducerRender;
		_destination = destination;
		_samples = new float[checked((destination is null ? capacityFrames : blockFrames) * Format.ChannelCount)];
        _firScheduler = source is IFirPreparationAudioSource
            ? new FirPreparationScheduler() : null;
		_worker = new Thread(Produce)
		{
			IsBackground = true,
			Name = "Heresy PCM rendering",
		};
		_worker.Start();
	}

	public AudioOutputFormat Format { get; }
	public bool HasAttachedSource => Volatile.Read(ref _source) is not null;
	public int CapacityFrames => _capacityFrames;
	public int RenderBlockFrames => _blockFrames;
	public long BufferedFrames => _destination is null
		? Volatile.Read(ref _writtenFrames) - Volatile.Read(ref _readFrames)
		: Volatile.Read(ref _observedQueuedFrames);
	public long UnderrunCount => Interlocked.Read(ref _underruns);
	/// <summary>Optional wall-time profile of source.Render on the PCM
	/// producer, disabled by default to avoid timestamp overhead in ordinary
	/// playback. The measurements include OS scheduling preemption and
	/// exclude the separate FIR/Multi preparation worker.</summary>
	public long ProducerRenderBlockCount => Interlocked.Read(ref _producerBlockCount);
	public long ProducerRenderedFrames => Interlocked.Read(ref _producerRenderedFrames);
	public long ProducerBlocksOverBudget => Interlocked.Read(ref _producerBlocksOverBudget);
	public TimeSpan ProducerRenderElapsedTime => TimeSpan.FromSeconds(
		(double)Interlocked.Read(ref _producerRenderTicks)
		/ Stopwatch.Frequency);
	public TimeSpan PeakProducerRenderBlockTime => TimeSpan.FromSeconds(
		(double)Interlocked.Read(ref _peakProducerRenderTicks)
		/ Stopwatch.Frequency);
	/// <summary>Read-only, allocation-free diagnostics sampled from the
	/// off-PCM preparation worker. They do not affect callback deadlines.</summary>
	public long CompletedMultiExpansions
	{
		get { lock (_controlGate) return _retiredCompletedMulti + (_firScheduler?.CompletedMultiExpansionCount ?? 0); }
	}
	public long CancelledMultiExpansions
	{
		get { lock (_controlGate) return _retiredCancelledMulti + (_firScheduler?.CancelledMultiExpansionCount ?? 0); }
	}
	public long PreparedMultiConstituents
	{
		get { lock (_controlGate) return _retiredConstituents + (_firScheduler?.PreparedMultiConstituentCount ?? 0); }
	}
	public long MultiPreparationAllocatedBytes
	{
		get { lock (_controlGate) return _retiredAllocated + (_firScheduler?.MultiPreparationAllocatedBytes ?? 0); }
	}
	public long AbandonedMultiPreparationAllocatedBytes
	{
		get { lock (_controlGate) return _retiredAbandoned + (_firScheduler?.AbandonedMultiPreparationAllocatedBytes ?? 0); }
	}
	public int PeakPreparationQueueDepth
	{
		get { lock (_controlGate) return Math.Max(_retiredPeakQueue, _firScheduler?.PeakQueuedWorkItems ?? 0); }
	}
	public TimeSpan MultiPreparationElapsedTime
	{
		get { lock (_controlGate) return TimeSpan.FromTicks(_retiredTicks) + (_firScheduler?.MultiPreparationElapsedTime ?? TimeSpan.Zero); }
	}
	private void RetireScheduler(FirPreparationScheduler? scheduler)
	{
		if (scheduler is null) return;
		scheduler.Dispose();
		_retiredCompletedMulti += scheduler.CompletedMultiExpansionCount;
		_retiredCancelledMulti += scheduler.CancelledMultiExpansionCount;
		_retiredConstituents += scheduler.PreparedMultiConstituentCount;
		_retiredAllocated += scheduler.MultiPreparationAllocatedBytes;
		_retiredAbandoned += scheduler.AbandonedMultiPreparationAllocatedBytes;
		_retiredPeakQueue = Math.Max(_retiredPeakQueue, scheduler.PeakQueuedWorkItems);
		_retiredTicks += scheduler.MultiPreparationElapsedTime.Ticks;
	}

	public Exception? RenderingFault => Volatile.Read(ref _fault)
        ?? Volatile.Read(ref _firScheduler)?.Fault;

	/// <summary>
	/// The source's own live-event input must be a thread-safe command queue.
	/// The queued commands are applied by its rendering worker, never here.
	/// </summary>
	public void EnqueueLiveEvent(
		ChannelTarget target,
		IReadOnlyList<NoteCommand> commands)
	{
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		if (Volatile.Read(ref _source) is not ILiveAudioOutputSource live)
			throw new InvalidOperationException("The underlying playback source does not support live events.");
		ArgumentNullException.ThrowIfNull(commands);
		live.EnqueueLiveEvent(target, commands.ToArray());
		_wake.Set();
	}

	/// <summary>
	/// Callback-only path: copy available PCM, pad a short read with silence
	/// and report an underrun. No wait, lock, allocation, script or synthesis.
	/// A short read consumes only the frames that actually existed.
	/// </summary>
	public void Render(int frameCount, Span<float> destination)
	{
		if (_destination is not null)
			throw new InvalidOperationException("A direct PCM destination has no pull consumer.");
		if (frameCount < 0)
			throw new ArgumentOutOfRangeException(nameof(frameCount));
		if (destination.Length != checked(frameCount * Format.ChannelCount))
			throw new ArgumentException(
				"Destination length must match interleaved frame count.",
				nameof(destination));
		if (frameCount == 0)
			return;
		if (Volatile.Read(ref _disposed) != 0)
		{
			destination.Clear();
			return;
		}

		long read = Volatile.Read(ref _readFrames);
		// Read the cut before the write cursor; publication of a cut follows
		// publication of all its preceding PCM. A concurrent transition can
		// affect the next callback, not PCM already being copied/submitted.
		long discard = Volatile.Read(ref _discardBefore);
		long written = Volatile.Read(ref _writtenFrames);
		int channels = Format.ChannelCount;
		int fade = 0;
		bool transitioned = read < discard;
		if (transitioned)
		{
			// Fade the first unread old frames, not the producer's future
			// playhead. Short requests shorten the fade; discard the rest.
			fade = (int)Math.Min(Math.Min(frameCount, _fadeFrames), discard - read);
			CopyFrames(read, fade, destination);
			for (int frame = 0; frame < fade; frame++)
			{
				float gain = (float)(fade - frame - 1) / fade;
				for (int channel = 0; channel < channels; channel++)
					destination[frame * channels + channel] *= gain;
			}
			read = discard;
		}
		int available = checked((int)Math.Min(frameCount - fade, written - read));
		CopyFrames(read, available, destination.Slice(fade * channels));
		int supplied = fade + available;
		if (supplied < frameCount)
		{
			destination.Slice(supplied * channels).Clear();
			// Dropping stale lookahead is deliberate, not a producer underrun.
			if (!transitioned)
				Interlocked.Increment(ref _underruns);
		}
		Volatile.Write(ref _readFrames, read + available);
		_wake.Set();
	}

	private void CopyFrames(long read, int count, Span<float> destination)
	{
		int channels = Format.ChannelCount;
		int first = (int)(read % _capacityFrames);
		int firstFrames = Math.Min(count, _capacityFrames - first);
		if (firstFrames > 0)
			_samples.AsSpan(first * channels, firstFrames * channels).CopyTo(destination);
		if (count > firstFrames)
			_samples.AsSpan(0, (count - firstFrames) * channels)
				.CopyTo(destination.Slice(firstFrames * channels));
	}

	/// <summary>Serialized non-PCM control operation. The old source remains
	/// owned by the caller. A producer acknowledgement is independent of
	/// consumer progress, including when the ring is completely full.</summary>
	public void ReplaceSource(IAudioOutputSource? source, bool preserveBufferedAudio = false)
	{
		if (preserveBufferedAudio && source is not null)
			throw new ArgumentException("Only natural detachment can preserve the final PCM.", nameof(source));
		if (source is not null && source.Format != Format)
			throw new ArgumentException("Replacement must match the output format.", nameof(source));
		lock (_controlGate)
		{
			ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
			if (ReferenceEquals(source, _source)) return;
			FirPreparationScheduler? oldScheduler = _firScheduler;
			var next = new SourceSwitch(source,
				source is IFirPreparationAudioSource ? new FirPreparationScheduler() : null,
				preserveBufferedAudio);
			var oldSource = _source;
			_switchFault = null;
			Volatile.Write(ref _pendingSwitch, next);
			try
			{
				// A suspended recursive script must be allowed to leave Render.
				if (oldSource is ICooperativeRenderStop stop) stop.RequestStop();
			}
			finally
			{
				_wake.Set();
				_switched.WaitOne();
				// Producer cannot access old scheduler/source after acknowledgement.
				RetireScheduler(oldScheduler);
			}
			if (_switchFault is { } failure)
				throw new InvalidOperationException("Could not change the queued PCM source.", failure);
		}
	}

	private void Produce()
	{
		while (Volatile.Read(ref _disposed) == 0)
		{
			if (Volatile.Read(ref _pendingSwitch) is { } next)
			{
				Exception? switchFault = null;
				if (_destination is { } destination)
				{
					try
					{
						destination.ChangeSource(next.Source is not null, next.PreserveBufferedAudio);
						if (!next.PreserveBufferedAudio)
							Volatile.Write(ref _observedQueuedFrames, 0);
					}
					catch (Exception error) { switchFault = error; }
				}
				else if (!next.PreserveBufferedAudio)
					Volatile.Write(ref _discardBefore, Volatile.Read(ref _writtenFrames));
				Volatile.Write(ref _source, next.Source);
				Volatile.Write(ref _firScheduler, next.Scheduler);
				_switchFault = switchFault;
				Volatile.Write(ref _fault, switchFault);
				Volatile.Write(ref _pendingSwitch, null);
				_switched.Set();
			}
			if (Volatile.Read(ref _fault) is not null)
			{
				// Remain available for a control-side detach/recovery.
				_wake.WaitOne();
				continue;
			}
			long read = Volatile.Read(ref _readFrames);
			long written = Volatile.Read(ref _writtenFrames);
			long queued = written - read;
			if (_destination is { } queue)
			{
				try
				{
					queued = queue.ObserveQueuedFrames();
					if (queued < 0 || queued > _capacityFrames)
						throw new InvalidOperationException("Invalid native PCM queue depth.");
					Volatile.Write(ref _observedQueuedFrames, queued);
				}
				catch (Exception error)
				{
					Volatile.Write(ref _fault, error);
					continue;
				}
			}
			long free = _capacityFrames - queued;
			if (free == 0 || (_destination is not null && free < _blockFrames
				&& queued >= _blockFrames))
			{
				// Native consumption is asynchronous; only the wait is timed.
				// Observed depth, not elapsed time, governs rendering.
				if (_destination is null) _wake.WaitOne();
				else _wake.WaitOne(5);
				continue;
			}
			int position = _destination is null ? (int)(written % _capacityFrames) : 0;
			int count = (int)Math.Min(_blockFrames,
				Math.Min(free, _capacityFrames - position));
			try
			{
				// The ring reuses physical storage. Every source must receive a
				// clean destination even when it renders additively.
				Span<float> output = _samples.AsSpan(
					position * Format.ChannelCount, count * Format.ChannelCount);
				output.Clear();
                if (_firScheduler is { } scheduler
                    && _source is IFirPreparationAudioSource preparing)
                    preparing.AdoptPreparedFirControls();
				long started = _profileProducerRender
					? Stopwatch.GetTimestamp() : 0;
				_source?.Render(count, output);
				if (_profileProducerRender)
				{
					long ticks = Stopwatch.GetTimestamp() - started;
					Interlocked.Increment(ref _producerBlockCount);
					Interlocked.Add(ref _producerRenderedFrames, count);
					Interlocked.Add(ref _producerRenderTicks, ticks);
					long prior;
					while ((prior = Interlocked.Read(ref _peakProducerRenderTicks))
						< ticks
						&& Interlocked.CompareExchange(
							ref _peakProducerRenderTicks, ticks, prior) != prior)
					{
					}
					if ((double)ticks / Stopwatch.Frequency
						> (double)count / Format.SampleRate)
						Interlocked.Increment(ref _producerBlocksOverBudget);
				}
                if (_firScheduler is { } worker
                    && _source is IFirPreparationAudioSource controls)
                    controls.QueuePendingFirControls(worker);
				if (_destination is { } sink)
				{
					// The producer is the only submitter. A control request
					// cannot acknowledge until this submission has finished.
					sink.Submit(output);
				}
			}
			catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0
				|| Volatile.Read(ref _pendingSwitch) is not null)
			{
				continue;
			}
			catch (Exception error)
			{
				Volatile.Write(ref _fault, error);
				continue;
			}
			if (_destination is null)
				Volatile.Write(ref _writtenFrames, written + count);
		}
	}

	public void Dispose()
	{
		if (Thread.CurrentThread == _worker)
			throw new InvalidOperationException("A PCM rendering worker cannot dispose itself.");
		lock (_controlGate)
		{
			if (Interlocked.Exchange(ref _disposed, 1) != 0)
				return;
			_wake.Set();
			if (_source is ICooperativeRenderStop stop)
				stop.RequestStop();
			_worker.Join();
			RetireScheduler(_firScheduler);
			Volatile.Write(ref _firScheduler, null);
			_switched.Dispose();
			_wake.Dispose();
		}
	}
}

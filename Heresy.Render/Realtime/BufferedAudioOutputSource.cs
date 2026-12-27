using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Heresy.Core.Sequencing;
using Heresy.Render.Filters;

namespace Heresy.Render.Realtime;

/// <summary>Optional direct PCM queue, exclusively owned by the rendering
/// worker. Submit must copy the span synchronously, never wait for drain.</summary>
public interface IQueuedPcmDestination
{
	// True by default for destinations without a physical consumption
	// state notification. A destination that returns false MUST notify
	// its producer on both transitions, after publishing the new state.
	bool IsConsumptionRunning => true;
	int ObserveQueuedFrames();
	void Submit(ReadOnlySpan<float> pcm);
	void ChangeSource(bool attached, bool preserveBufferedAudio);
	// Only the exceptional render-graph collapse to silence calls this.
	// Native implementations must update producer-local attachment state
	// without device I/O or waiting.
	void EndAttachment() => ChangeSource(false, preserveBufferedAudio: true);
	// Producer consumes a control-side input notification even if the queue
	// is full. Reset stale idle readiness without discarding committed PCM.
	void ObserveInputWake() { }
}

/// <summary>
/// Single-producer/single-consumer bounded PCM ring. A dedicated worker owns
/// sequencing, scripts, recursive instruments and all source.Render calls.
/// System audio callbacks only copy already rendered interleaved float PCM.
/// Silence on underrun never advances the rendering source's musical clock.
/// </summary>
public sealed class BufferedAudioOutputSource : ILiveAudioOutputSource, IDisposable, IRenderSourceOwner, IRenderActivityObserver
{
	private IAudioOutputSource? _source; // producer-owned render slot
	private IAudioOutputSource? _logicalSource; // current logical input target
	private FirPreparationScheduler? _logicalScheduler;
	private readonly int _transitionFadeFrames;
	private readonly Action? _retirementReady;
	// Nodes are allocated on the control side, once per installed source.
	// Producer dictionary is only mutated at source transitions/retirement.
	// Control list is only accessed under _controlGate.
	private sealed class OwnedRender(IAudioOutputSource source, FirPreparationScheduler? scheduler)
	{
		public readonly IAudioOutputSource Source = source;
		public readonly FirPreparationScheduler? Scheduler = scheduler;
		public OwnedRender? NextRetired;
	}
	private readonly Dictionary<IAudioOutputSource, OwnedRender> _renderMembers =
		new(ReferenceEqualityComparer.Instance);
	private readonly List<OwnedRender> _ownedMembers = new();
	private OwnedRender? _retiredHead;
	private bool _abandoningRenderGraph;
	private long _inputWakeRequested, _inputWakeObserved;
	public bool HasPendingInputWake => Volatile.Read(ref _inputWakeRequested) != Volatile.Read(ref _inputWakeObserved);

	/// <summary>Called after accepted input is enqueued by the serialized
	/// control worker. The producer acknowledges even with a full native
	/// queue; the controller must suppress stale idle pause until then.</summary>
	public void NotifyInput()
	{
		if (!OwnsPlaybackSources) return;
		Interlocked.Increment(ref _inputWakeRequested);
		_wake.Set();
	}
	private readonly object _controlGate = new();
	private sealed record SourceSwitch(IAudioOutputSource? Source, FirPreparationScheduler? Scheduler,
		bool PreserveBufferedAudio, OwnedRender? Owned = null)
	{
		// 0 pending, 1 emergency cancellation requested, 2 claimed by producer
		public int State;
	}
	private SourceSwitch? _pendingSwitch;
	private readonly AutoResetEvent _switched = new(false);
	// Producer publishes the exclusive end of obsolete PCM; only the
	// consumer advances the read cursor. Never overwrite unread storage.
	private long _discardBefore;
	private readonly int _fadeFrames;
	private readonly float[] _samples;
	private readonly IQueuedPcmDestination? _destination;
	private long _observedQueuedFrames;
	private long _nativeSubmittedFrames;
	private readonly OutputPresentationClock _presentation = new(Stopwatch.Frequency);
	private readonly Func<long> _presentationTimestamp;
	private long _consumptionChange;
	private int _pullConsumptionRunning;
	private Exception? _switchFault;
	private readonly int _capacityFrames;
	private readonly object _reserveGate = new();
	private readonly Dictionary<long, int> _reserves = new();
	private long _nextReserve;
	private int _targetFrames;
	private long _queueObservation;
	private long _producerPausedQueueWaits, _producerTimedQueueTimeouts;
	private int _producerWaitingForPausedQueue;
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
		IQueuedPcmDestination? destination = null,
		int transitionFadeFrames = 0, Action? retirementReady = null,
		Func<long>? presentationTimestamp = null, bool initialPullConsumptionRunning = true)
	{
		_source = source ?? throw new ArgumentNullException(nameof(source));
		if (capacityFrames <= 0)
			throw new ArgumentOutOfRangeException(nameof(capacityFrames));
		if (blockFrames <= 0 || blockFrames > capacityFrames)
			throw new ArgumentOutOfRangeException(nameof(blockFrames));
		Format = source.Format;
		_fadeFrames = Math.Max(1, Format.SampleRate / 500); // 2 ms
		_capacityFrames = capacityFrames;
		_targetFrames = capacityFrames;
		_blockFrames = blockFrames;
		_profileProducerRender = profileProducerRender;
		if (transitionFadeFrames != 0 && (destination is null || transitionFadeFrames < 2))
			throw new ArgumentOutOfRangeException(nameof(transitionFadeFrames));
		_destination = destination;
		_presentationTimestamp = presentationTimestamp ?? Stopwatch.GetTimestamp;
		_pullConsumptionRunning = initialPullConsumptionRunning ? 1 : 0;
		_presentation.Attach(source, 0);
		_transitionFadeFrames = transitionFadeFrames;
		_retirementReady = retirementReady;
		_logicalSource = source;
		_samples = new float[checked((destination is null ? capacityFrames : blockFrames) * Format.ChannelCount)];
        _firScheduler = source is IFirPreparationAudioSource
            ? new FirPreparationScheduler() : null;
		_logicalScheduler = _firScheduler;
		if (_transitionFadeFrames != 0)
		{
			(source as ICommittedPlaybackSource)?.CommitForBufferedPlayback();
			(source as IRenderQuiescenceSource)?.SetRenderActivityObserver(this);
			var member = new OwnedRender(source, _firScheduler);
			_ownedMembers.Add(member);
			_renderMembers.Add(source, member);
		}
		_worker = new Thread(Produce)
		{
			IsBackground = true,
			Name = "Heresy PCM rendering",
		};
		_worker.Start();
	}

	public AudioOutputFormat Format { get; }
	public bool HasAttachedSource => Volatile.Read(ref _logicalSource) is not null;
	public bool OwnsPlaybackSources => _transitionFadeFrames != 0;
	public int CapacityFrames => _capacityFrames;
	public int TargetFrames => Volatile.Read(ref _targetFrames);

	/// <summary>Destination consumption state was published after a
	/// successful physical transition. Called by the owning session,
	/// serialized with destination lifetime. AutoResetEvent retains the
	/// signal if the producer is between checking state and waiting.</summary>
	public void NotifyConsumptionChanged()
	{
		Interlocked.Add(ref _consumptionChange, 2);
		_wake.Set();
	}

	// Bracket actual device pause/resume. A producer observation made
	// during the native operation cannot establish a continuous interval.
	public void BeginConsumptionChange() => Interlocked.Increment(ref _consumptionChange);
	public void EndConsumptionChange(bool running)
	{
		Volatile.Write(ref _pullConsumptionRunning, running ? 1 : 0);
		Interlocked.Increment(ref _consumptionChange);
		_wake.Set();
	}

	public AudioPresentationPosition LookupPresentation(IAudioOutputSource source, long timestamp)
		=> Volatile.Read(ref _disposed) != 0 || RenderingFault is not null
			? default : _presentation.Lookup(source, timestamp);

	public AudioPresentationPosition LookupLatestPresentation(IAudioOutputSource source)
		=> Volatile.Read(ref _disposed) != 0 || RenderingFault is not null
			? default : _presentation.LookupLatest(source);

	// Reservation requests for a fresh observation may arrive while the
	// producer is already sleeping with a full, paused queue. Coordinate
	// with disposal, without calling back into the physical device gate.
	private void RequestQueueObservation()
	{
		lock (_reserveGate)
			if (Volatile.Read(ref _disposed) == 0) _wake.Set();
	}

	/// <summary>Raise the native queue's soft target until the last matching
	/// lease is released. A decrease never discards already-rendered PCM.
	/// No device call or producer/control-thread wait on the caller.</summary>
	public IAudioBufferReservation? ReserveFrames(int frames, Func<bool> isActive)
	{
		ArgumentNullException.ThrowIfNull(isActive);
		if (frames <= 0) throw new ArgumentOutOfRangeException(nameof(frames));
		if (_destination is null) return null;
		lock (_reserveGate)
		{
			if (Volatile.Read(ref _disposed) != 0 || !isActive()) return null;
			long id = ++_nextReserve;
			_reserves.Add(id, frames);
			UpdateTarget();
			return new QueueReservation(this, id, frames, isActive);
		}
	}

	private void UpdateTarget()
	{
		int target = _capacityFrames;
		foreach (int frames in _reserves.Values) target = Math.Max(target, frames);
		Volatile.Write(ref _targetFrames, target);
		_wake.Set();
	}

	private sealed class QueueReservation(BufferedAudioOutputSource owner, long id,
		int frames, Func<bool> isActive) : IAudioBufferReservation
	{
		private int _released;
		public bool IsActive => Volatile.Read(ref _released) == 0
			&& Volatile.Read(ref owner._disposed) == 0 && isActive()
			&& owner.RenderingFault is null;

		public async Task<bool> WaitUntilFilledAsync(TimeSpan timeout,
			CancellationToken cancellation = default)
		{
			// Require a NEW producer observation on every call, especially
			// before/after a GC. Sampled depth is not a hardware deadline.
			long observation = Interlocked.Read(ref owner._queueObservation);
			owner.RequestQueueObservation();
			long began = Stopwatch.GetTimestamp();
			int threshold = Math.Max(1, frames - owner._blockFrames + 1);
			while (IsActive)
			{
				cancellation.ThrowIfCancellationRequested();
				if (Interlocked.Read(ref owner._queueObservation) != observation
					&& owner.BufferedFrames >= threshold)
					return true;
				if (Stopwatch.GetElapsedTime(began) >= timeout) break;
				await Task.Delay(2, cancellation).ConfigureAwait(false);
			}
			return false;
		}

		public void Dispose()
		{
			if (Interlocked.Exchange(ref _released, 1) != 0) return;
			lock (owner._reserveGate)
			{
				owner._reserves.Remove(id);
				if (Volatile.Read(ref owner._disposed) == 0) owner.UpdateTarget();
			}
		}
	}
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
	public long ProducerQueueObservations => Interlocked.Read(ref _queueObservation);
	// Additional wait instrumentation is enabled only by the existing
	// opt-in producer profile. State is a sampled hint, not a barrier.
	public long ProducerPausedQueueWaits => Interlocked.Read(ref _producerPausedQueueWaits);
	public long ProducerTimedQueueTimeouts => Interlocked.Read(ref _producerTimedQueueTimeouts);
	public bool IsProducerWaitingForPausedQueue => Volatile.Read(ref _producerWaitingForPausedQueue) != 0;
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
		get { lock (_controlGate) return _retiredCompletedMulti + (OwnsPlaybackSources ? _ownedMembers.Sum(member => member.Scheduler?.CompletedMultiExpansionCount ?? 0) : (_firScheduler?.CompletedMultiExpansionCount ?? 0)); }
	}
	public long CancelledMultiExpansions
	{
		get { lock (_controlGate) return _retiredCancelledMulti + (OwnsPlaybackSources ? _ownedMembers.Sum(member => member.Scheduler?.CancelledMultiExpansionCount ?? 0) : (_firScheduler?.CancelledMultiExpansionCount ?? 0)); }
	}
	public long PreparedMultiConstituents
	{
		get { lock (_controlGate) return _retiredConstituents + (OwnsPlaybackSources ? _ownedMembers.Sum(member => member.Scheduler?.PreparedMultiConstituentCount ?? 0) : (_firScheduler?.PreparedMultiConstituentCount ?? 0)); }
	}
	public long MultiPreparationAllocatedBytes
	{
		get { lock (_controlGate) return _retiredAllocated + (OwnsPlaybackSources ? _ownedMembers.Sum(member => member.Scheduler?.MultiPreparationAllocatedBytes ?? 0) : (_firScheduler?.MultiPreparationAllocatedBytes ?? 0)); }
	}
	public long AbandonedMultiPreparationAllocatedBytes
	{
		get { lock (_controlGate) return _retiredAbandoned + (OwnsPlaybackSources ? _ownedMembers.Sum(member => member.Scheduler?.AbandonedMultiPreparationAllocatedBytes ?? 0) : (_firScheduler?.AbandonedMultiPreparationAllocatedBytes ?? 0)); }
	}
	public int PeakPreparationQueueDepth
	{
		get { lock (_controlGate) return Math.Max(_retiredPeakQueue, OwnsPlaybackSources ? _ownedMembers.Select(member => member.Scheduler?.PeakQueuedWorkItems ?? 0).DefaultIfEmpty(0).Max() : (_firScheduler?.PeakQueuedWorkItems ?? 0)); }
	}
	public TimeSpan MultiPreparationElapsedTime
	{
		get { lock (_controlGate) return TimeSpan.FromTicks(_retiredTicks + (OwnsPlaybackSources ? _ownedMembers.Sum(member => member.Scheduler?.MultiPreparationElapsedTime.Ticks ?? 0) : (_firScheduler?.MultiPreparationElapsedTime.Ticks ?? 0))); }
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
        ?? Volatile.Read(ref _logicalScheduler)?.Fault;

	/// <summary>
	/// The source's own live-event input must be a thread-safe command queue.
	/// The queued commands are applied by its rendering worker, never here.
	/// </summary>
	public void EnqueueLiveEvent(
		ChannelTarget target,
		IReadOnlyList<NoteCommand> commands)
	{
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		if (Volatile.Read(ref _logicalSource) is not ILiveAudioOutputSource live)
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

	/// <summary>Serialized non-PCM control operation. Legacy delivery leaves
	/// the old source with its caller. Committed delivery owns installed
	/// sources and may fade them after logical acknowledgment. Acknowledgment
	/// never waits for native queue consumption.</summary>
	public void ReplaceSource(IAudioOutputSource? source, bool preserveBufferedAudio = false)
	{
		if (preserveBufferedAudio && source is not null)
			throw new ArgumentException("Only natural detachment can preserve the final PCM.", nameof(source));
		if (source is not null && source.Format != Format)
			throw new ArgumentException("Replacement must match the output format.", nameof(source));
		lock (_controlGate)
		{
			ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
			if (ReferenceEquals(source, _logicalSource)) return;
			if (OwnsPlaybackSources)
			{
				ReplaceCommittedSource(source, preserveBufferedAudio);
				return;
			}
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

	// Control-thread side: acknowledgment means the new logical source is
	// installed, NOT that the prior renderer has finished its fade.
	private void ReplaceCommittedSource(IAudioOutputSource? source, bool naturallyCompleted)
	{
		DrainRetiredSources();
		if (source is not null && _ownedMembers.Exists(member => ReferenceEquals(member.Source, source)))
			throw new ArgumentException("Cannot reattach a retiring source.", nameof(source));
		var scheduler = source is IFirPreparationAudioSource ? new FirPreparationScheduler() : null;
		OwnedRender? owned = source is null ? null : new OwnedRender(source, scheduler);
		var next = new SourceSwitch(source, scheduler, naturallyCompleted, owned);
		if (owned is not null) _ownedMembers.Add(owned);
		_switchFault = null;
		Volatile.Write(ref _pendingSwitch, next);
		_wake.Set();
		// Normal transitions never cancel the outgoing waveform. If its
		// producer cannot reach a boundary promptly, request emergency stop
		// on all old members, including a potentially stalled fading child.
		if (!_switched.WaitOne(100))
		{
			if (Interlocked.CompareExchange(ref next.State, 1, 0) == 0)
				RequestOwnedStops(except: owned);
			_wake.Set();
			_switched.WaitOne();
		}
		if (_switchFault is { } failure)
		{
			if (owned is not null) _ownedMembers.Remove(owned);
			scheduler?.Dispose(); // failed switch never acquired new source
			throw new InvalidOperationException("Could not replace committed playback.", failure);
		}
	}

	private void RequestOwnedStops(OwnedRender? except = null)
	{
		foreach (OwnedRender member in _ownedMembers)
			if (!ReferenceEquals(member, except) && member.Source is ICooperativeRenderStop stop)
			{
				try { stop.RequestStop(); }
				catch (Exception error) { Console.Error.WriteLine("Render cancellation failed: " + error.Message); }
			}
	}

	// Producer boundary only. A failed native observation precedes graph
	// mutation, so a rejected installation leaves ownership with its caller.
	private void ApplyCommittedSwitch(SourceSwitch next)
	{
		bool emergency = Interlocked.Exchange(ref next.State, 2) == 1
			|| RenderingFault is not null;
		bool previousQuiescent = _logicalSource is IRenderQuiescenceSource { IsRenderQuiescent: true };
		bool willRender = next.Source is not null
			|| (!emergency && (_source is CompositeAudioOutputSource
				|| (!next.PreserveBufferedAudio && _source is not null && !previousQuiescent)));
		_destination!.ChangeSource(willRender, preserveBufferedAudio: true);
		if (next.Owned is { } incoming)
		{
			// Do all potentially throwing preparation before transferring
			// ownership into the graph. No allocation on member retirement.
			_renderMembers.EnsureCapacity(_renderMembers.Count + 1);
			(incoming.Source as ICommittedPlaybackSource)?.CommitForBufferedPlayback();
			(incoming.Source as IRenderQuiescenceSource)?.SetRenderActivityObserver(this);
		}
		if (emergency)
		{
			AbandonRenderGraph();
			_source = next.Source;
			_firScheduler = next.Scheduler;
		}
		else if (_source is CompositeAudioOutputSource composite)
		{
			if (!next.PreserveBufferedAudio)
				(_logicalSource as ICommittedPlaybackSource)?.BeginRetirement();
			// A silent parked active member has no waveform to fade. Existing
			// retiring members must still finish independently.
			composite.ReplaceActive(next.Source, next.Scheduler,
				next.PreserveBufferedAudio || (previousQuiescent && next.Source is null));
		}
		else if (_source is { } previous)
		{
			if (next.PreserveBufferedAudio || previousQuiescent)
			{
				if (!next.PreserveBufferedAudio)
					(previous as ICommittedPlaybackSource)?.BeginRetirement();
				((IRenderSourceOwner)this).RetireRenderSource(previous, _firScheduler);
				_source = next.Source;
				_firScheduler = next.Scheduler;
			}
			else
			{
				(previous as ICommittedPlaybackSource)?.BeginRetirement();
				var overlap = new CompositeAudioOutputSource(this, previous, _firScheduler,
					_blockFrames, _transitionFadeFrames);
				_source = overlap;
				_firScheduler = null; // composite owns all constituent schedulers
				overlap.ReplaceActive(next.Source, next.Scheduler);
			}
		}
		else
		{
			_source = next.Source;
			_firScheduler = next.Scheduler;
		}
		if (next.Owned is { } installed)
			_renderMembers.Add(installed.Source, installed);
		Volatile.Write(ref _logicalSource, next.Source);
		Volatile.Write(ref _logicalScheduler, next.Scheduler);
		// A switch supersedes any input wake for its previous logical source.
		Volatile.Write(ref _inputWakeObserved, Volatile.Read(ref _inputWakeRequested));
	}

	void IRenderSourceOwner.ReplaceRenderSource(IAudioOutputSource expected,
		IAudioOutputSource? replacement, FirPreparationScheduler? scheduler)
	{
		if (!ReferenceEquals(_source, expected))
			throw new InvalidOperationException("The composite no longer owns this render slot.");
		_source = replacement;
		_firScheduler = scheduler;
		// No extra check in the direct render loop. A fade to silence
		// hands the native attachment clock back at this exceptional boundary.
		if ((replacement is null || replacement is IRenderQuiescenceSource { IsRenderQuiescent: true })
			&& !_abandoningRenderGraph && Volatile.Read(ref _disposed) == 0)
			_destination!.EndAttachment();
	}

	void IRenderActivityObserver.RenderActivityChanged(IAudioOutputSource source, bool quiescent)
	{
		// Composite remains active while it has retiring members; the
		// collapse callback considers the surviving member's state.
		if (!ReferenceEquals(_source, source)) return;
		if (quiescent) _destination!.EndAttachment();
		else _destination!.ChangeSource(true, preserveBufferedAudio: true);
	}

	void IRenderSourceOwner.RetireRenderSource(IAudioOutputSource source,
		FirPreparationScheduler? scheduler)
	{
		if (!_renderMembers.Remove(source, out OwnedRender? node)
			|| !ReferenceEquals(node.Scheduler, scheduler))
			throw new InvalidOperationException("Invalid render retirement ownership.");
		OwnedRender? head;
		do
		{
			head = Volatile.Read(ref _retiredHead);
			node.NextRetired = head;
		}
		while (Interlocked.CompareExchange(ref _retiredHead, node, head) != head);
		if (Volatile.Read(ref _disposed) == 0)
			_retirementReady?.Invoke(); // wake existing control worker, no new thread
	}

	private void AbandonRenderGraph()
	{
		_abandoningRenderGraph = true;
		try
		{
			if (_source is CompositeAudioOutputSource composite)
				composite.Abandon();
			else if (_source is { } source)
				((IRenderSourceOwner)this).RetireRenderSource(source, _firScheduler);
			_source = null;
			_firScheduler = null;
		}
		finally { _abandoningRenderGraph = false; }
	}

	/// <summary>Control thread only; the producer transfers preallocated
	/// nodes without locking or allocating. Scheduler is joined before its
	/// source's resources are released. Shutdown drains after producer join.</summary>
	public void DrainRetiredSources()
	{
		lock (_controlGate)
		{
			OwnedRender? node = Interlocked.Exchange(ref _retiredHead, null);
			while (node is not null)
			{
				OwnedRender retired = node;
				node = retired.NextRetired;
				retired.NextRetired = null;
				_ownedMembers.Remove(retired);
				try { RetireScheduler(retired.Scheduler); }
				catch (Exception error) { Console.Error.WriteLine("FIR retirement failed: " + error.Message); }
				try { (retired.Source as IDisposable)?.Dispose(); }
				catch (Exception error) { Console.Error.WriteLine("Audio source retirement failed: " + error.Message); }
			}
		}
	}

	private void Produce()
	{
		while (Volatile.Read(ref _disposed) == 0)
		{
			if (Volatile.Read(ref _pendingSwitch) is { } next)
			{
				Exception? switchFault = null;
				if (OwnsPlaybackSources)
				{
					try { ApplyCommittedSwitch(next); }
					catch (Exception error) { switchFault = error; }
				}
				else if (_destination is { } destination)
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
				if (!OwnsPlaybackSources)
				{
					Volatile.Write(ref _source, next.Source);
					Volatile.Write(ref _firScheduler, next.Scheduler);
					Volatile.Write(ref _logicalSource, next.Source);
					Volatile.Write(ref _logicalScheduler, next.Scheduler);
				}
				_presentation.Attach(switchFault is null ? next.Source : null,
					_destination is null ? Volatile.Read(ref _writtenFrames) : _nativeSubmittedFrames);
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
			// This is control work, independent of native queue capacity.
			// Publish acknowledgment only after invalidating the old idle
			// clock; a newer input cannot be lost by this acknowledgment.
			long inputWake = Volatile.Read(ref _inputWakeRequested);
			if (inputWake != _inputWakeObserved)
			{
				try
				{
					if (_logicalSource is not null) _destination!.ObserveInputWake();
					Volatile.Write(ref _inputWakeObserved, inputWake);
				}
				catch (Exception error)
				{
					Volatile.Write(ref _fault, error);
					continue;
				}
			}
			bool trackPresentation = _presentation.HasAttachment;
			long continuity = trackPresentation ? Volatile.Read(ref _consumptionChange) : 0;
			long underruns = trackPresentation ? Interlocked.Read(ref _underruns) : 0;
			bool running = trackPresentation && (_destination?.IsConsumptionRunning
				?? Volatile.Read(ref _pullConsumptionRunning) != 0);
			long read = Volatile.Read(ref _readFrames);
			long written = Volatile.Read(ref _writtenFrames);
			long queued = written - read;
			if (_destination is { } queue)
			{
				try
				{
					queued = queue.ObserveQueuedFrames();
					if (queued < 0)
						throw new InvalidOperationException("Invalid native PCM queue depth.");
					Volatile.Write(ref _observedQueuedFrames, queued);
					Interlocked.Increment(ref _queueObservation);
				}
				catch (Exception error)
				{
					Volatile.Write(ref _fault, error);
					continue;
				}
			}
			if (trackPresentation)
			{
				// Native submit counts advance only after successful submission.
				// The pull path counts only callback-consumed actual PCM.
				long timestamp = _presentationTimestamp();
				bool stable = (continuity & 1) == 0
					&& continuity == Volatile.Read(ref _consumptionChange)
					&& underruns == Interlocked.Read(ref _underruns)
					&& (_destination is not null || read >= Volatile.Read(ref _discardBefore))
					&& running == (_destination?.IsConsumptionRunning
						?? Volatile.Read(ref _pullConsumptionRunning) != 0);
				_presentation.Observe(timestamp,
					_destination is null ? written : _nativeSubmittedFrames, queued,
					continuity + underruns * 2, running && stable);
			}
			long free = TargetFrames - queued;
			if (free <= 0 || (_destination is not null && free < _blockFrames
				&& queued >= _blockFrames))
			{
				// No production work remains at this target. A physically
				// paused destination cannot create space until notified.
				// While running, SDL consumption still needs timed observation.
				// Never wait before processing pending switch/input work.
				if (_destination is null) _wake.WaitOne();
				else if (!_destination.IsConsumptionRunning)
				{
					if (_profileProducerRender)
					{
						Interlocked.Increment(ref _producerPausedQueueWaits);
						Volatile.Write(ref _producerWaitingForPausedQueue, 1);
					}
					_wake.WaitOne();
					if (_profileProducerRender)
						Volatile.Write(ref _producerWaitingForPausedQueue, 0);
				}
				else if (!_wake.WaitOne(5) && _profileProducerRender)
					Interlocked.Increment(ref _producerTimedQueueTimeouts);
				continue;
			}
			int position = _destination is null ? (int)(written % _capacityFrames) : 0;
			int count = (int)Math.Min(_blockFrames,
				Math.Min(free, _destination is null ? _capacityFrames - position : _blockFrames));
			try
			{
				// The ring reuses physical storage. Every source must receive a
				// clean destination even when it renders additively.
				Span<float> output = _samples.AsSpan(
					position * Format.ChannelCount, count * Format.ChannelCount);
				output.Clear();
                // A composite may replace the slot from inside Render.
                // The before/after FIR operations must use the same member.
                IAudioOutputSource? renderSource = _source;
                FirPreparationScheduler? renderScheduler = _firScheduler;
                if (renderScheduler is { } scheduler
                    && renderSource is IFirPreparationAudioSource preparing)
                    preparing.AdoptPreparedFirControls();
				long started = _profileProducerRender
					? Stopwatch.GetTimestamp() : 0;
				renderSource?.Render(count, output);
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
                if (renderScheduler is { } worker
                    && renderSource is IFirPreparationAudioSource controls)
                    controls.QueuePendingFirControls(worker);
				if (_destination is { } sink)
				{
					// The producer is the only submitter. A control request
					// cannot acknowledge until this submission has finished.
					sink.Submit(output);
					_nativeSubmittedFrames = checked(_nativeSubmittedFrames + count);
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
			lock (_reserveGate)
			{
				if (Interlocked.Exchange(ref _disposed, 1) != 0)
					return;
				_reserves.Clear();
				_wake.Set();
			}
			if (OwnsPlaybackSources) RequestOwnedStops();
			else if (_source is ICooperativeRenderStop stop) stop.RequestStop();
			_worker.Join();
			if (OwnsPlaybackSources)
			{
				AbandonRenderGraph();
				DrainRetiredSources();
			}
			else RetireScheduler(_firScheduler);
			Volatile.Write(ref _logicalSource, null);
			Volatile.Write(ref _logicalScheduler, null);
			Volatile.Write(ref _firScheduler, null);
			_switched.Dispose();
			_wake.Dispose();
		}
	}
}

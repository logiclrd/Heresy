using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Heresy.Core.Sequencing;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Render.Filters;
using Heresy.Render.Playback;

namespace Heresy.Render.Realtime;

public readonly record struct AudioOutputFormat
{
	public AudioOutputFormat(
		int sampleRate,
		int channelCount)
	{
		if (sampleRate <= 0)
			throw new ArgumentOutOfRangeException(nameof(sampleRate));
		if (channelCount <= 0)
			throw new ArgumentOutOfRangeException(nameof(channelCount));

		SampleRate = sampleRate;
		ChannelCount = channelCount;
	}

	public int SampleRate { get; }
	public int ChannelCount { get; }
	public int SamplesPerFrame => ChannelCount;
}

/// <summary>Thread-safe stop signal only; the rendering worker owns its state and cleanup.</summary>
public interface ICooperativeRenderStop
{
	void RequestStop();
}

/// <summary>Optional producer-boundary lifecycle for committed playback.
/// Input epochs must not cancel the installed renderer's fade; emergency
/// ICooperativeRenderStop remains separate. No new live input after retirement.</summary>
public interface ICommittedPlaybackSource
{
	void CommitForBufferedPlayback();
	void BeginRetirement();
}

/// <summary>Producer-only transition notification. The receiving render
/// owner may ignore a member's quiescence while another member is fading.
/// No allocation, managed locking, or control-thread wait in the notification.
/// Native queue observation at a reactivation boundary is permitted.</summary>
public interface IRenderActivityObserver
{
	void RenderActivityChanged(IAudioOutputSource source, bool quiescent);
}

/// <summary>Optional interactive source that can retain its logical state
/// while idle. Quiescence means no autonomous note events or future
/// nonzero output without external input, not merely a silent block.
/// Read and configure only on the producer (or before its first render).</summary>
public interface IRenderQuiescenceSource
{
	bool IsRenderQuiescent { get; }
	void SetRenderActivityObserver(IRenderActivityObserver observer);
}

public interface IAudioOutputSource
{
	AudioOutputFormat Format { get; }

	void Render(
		int frameCount,
		Span<float> destination);
}

/// <summary>
/// A finite arrangement is generated incrementally rather than compiled
/// up front. Offline renderers request the remaining logical frames, then
/// drain the exposed session's existing release tails.
/// </summary>
/// <summary>Optional realtime control side of a live audio source. The PCM
/// producer calls these methods only at its block boundaries. Kernel design
/// is delegated to the separate FIR scheduler, never to Render or SDL.</summary>
public interface IFirPreparationAudioSource
{
    void AdoptPreparedFirControls();
    void QueuePendingFirControls(FirPreparationScheduler scheduler);
}

public interface IIncrementalArrangementSource : IAudioOutputSource
{
	PlaybackSession Session { get; }
	bool IsComplete { get; }
	TimeSpan LogicalDuration { get; }
	int RenderLogical(int frameCount, Span<float> destination);
}

public sealed record LivePlaybackEvent(
	ChannelTarget Target,
	IReadOnlyList<NoteCommand> Commands)
{
	/// <summary>Optional input-gesture timestamp in Stopwatch ticks.
	/// Programmatic events without a timestamp retain immediate semantics.</summary>
	public long? InputTimestamp { get; init; }
	public CancellationToken AdmissionCancellation { get; init; }
	/// <summary>Logical destination of a Pause-only MIDI note entry, not
	/// the virtual voice address. Preview-only gestures leave this unset.</summary>
	public int? PatternEntryChannel { get; init; }
}

public interface ILiveAudioOutputSource : IAudioOutputSource
{
	void EnqueueLiveEvent(
		ChannelTarget target,
		IReadOnlyList<NoteCommand> commands);
}

/// <summary>
/// Input time on Stopwatch's monotonic clock, captured before transport
/// preparation. Cancellation invalidates old input without a callback or
/// registration on the PCM producer.
/// </summary>
public readonly record struct LiveEventTiming(
	long InputTimestamp, CancellationToken Cancellation, bool PreserveSpacing = true,
    CancellationToken AdmissionCancellation = default)
{
    public bool IsCancelled => Cancellation.IsCancellationRequested || AdmissionCancellation.IsCancellationRequested;
}

/// <summary>
/// Optional timestamped input path. Untimed callers retain the existing
/// next-render-boundary semantics, including intentional simultaneous batches.
/// </summary>
public interface ITimedLiveAudioOutputSource : ILiveAudioOutputSource
{
	void EnqueueTimedLiveEvent(ChannelTarget target,
		IReadOnlyList<NoteCommand> commands, LiveEventTiming timing);
}

/// <summary>Thread-safe input to a manual Pattern's sole PCM producer.
	/// Enqueueing does not interpret a row or mutate its playback state.
	/// Untimed input applies at the next producer boundary; timestamped
	/// input can preserve spacing within a queued input cohort.</summary>
public interface IManualPatternAudioOutputSource : IAudioOutputSource
{
	void EnqueueManualRow(int row, LiveEventTiming? timing = null, int? selectedChannel = null,
		ObjectId? patternId = null, int? sequenceEntryIndex = null,
		DataPatternDefinition.CapturedRow? capture = null);
}

/// <summary>Revision-aware row input. The captured row and exact song
/// view remain a single ordered delivery; never substitute the latest HEAD.
/// The sender must prepare derived resources before enqueueing.</summary>
public interface IRevisionManualPatternAudioOutputSource : IManualPatternAudioOutputSource
{
	void EnqueueRevisionRow(ManualPatternRowCapture gesture, LiveEventTiming? timing = null);
}

/// <summary>Independent Hold input to an interactive manual source.
/// A new onset carries its exact prepared revision; release/retune
/// carry no new revision and must never open a source.</summary>
public interface IPatternHoldAudioOutputSource : IAudioOutputSource
{
	void EnqueuePatternHold(ChannelTarget target, IReadOnlyList<NoteCommand> commands,
		ManualPatternRowCapture? onset, LiveEventTiming? timing = null, int? patternEntryChannel = null);
}

/// <summary>Optional lock-free counter exposed by a realtime output session.</summary>
public interface IAudioOutputUnderrunCounter
{
	long UnderrunCount { get; }
}

/// <summary>
/// Stable snapshot of device health. A persistent device retains its ID
/// and counters across musical source replacement and silence; reopening
/// a device advances the ID. Legacy nonpersistent sessions retain their
/// original stop/replacement behavior.
/// </summary>
public readonly record struct PlaybackAudioHealthSnapshot(
	long SessionId,
	bool IsActive,
	long UnderrunCount,
	Exception? Fault);

/// <summary>Physical delivery state, independent of logical playback and
/// device lifetime. Notifications are change-only, may arrive on a
/// non-UI control thread, and must not block or call back into the device.
/// Consumers should reread IsActive when applying a queued notification.</summary>
public interface IAudioOutputActivity
{
	bool IsActive { get; }
	event EventHandler? IsActiveChanged;
}

public interface IAudioOutputSession : IDisposable
{
	AudioOutputFormat Format { get; }
	bool IsRunning { get; }
	Exception? Fault { get; }

	void Start();
	void Stop();
}

/// <summary>Optional event-driven physical state of an output session.</summary>
public interface IObservableAudioOutputSession : IAudioOutputSession, IAudioOutputActivity { }

/// <summary>Optional persistent device contract. A serialized control
/// worker may install or detach a same-format musical source without
/// stopping the device. Return only after logical replacement is acknowledged.
/// Without IPlaybackSourceRetirementSession ownership, the old source and
/// its preparation worker must no longer be accessed and the caller may
/// dispose it. With ownership, old renderers can continue their fades and
/// the session alone retires them. Null means detach logical playback;
/// committed tails may still drain.</summary>
public interface IReplaceableAudioOutputSession : IAudioOutputSession
{
	void ReplaceSource(IAudioOutputSource? source, bool preserveBufferedAudio = false);
}

/// <summary>Opt-in ownership transfer: successful Open/ReplaceSource
/// transfers the source to the session. Failed installation leaves the new
/// source with the caller. Session owns retirement and final disposal.
/// DrainRetiredSources runs on the serialized playback control worker.</summary>
public interface IPlaybackSourceRetirementSession
{
	bool OwnsPlaybackSources { get; }
	void DrainRetiredSources();
}

/// <summary>Optional producer-published natural completion signal. An
/// attached live source or repeating arrangement never completes merely
/// because it is silent. Completion includes all renderer-owned tails.</summary>
public interface INaturalPlaybackCompletion
{
	bool CanCompleteNaturally { get; }
	bool IsPlaybackComplete { get; }
}

/// <summary>Consumer-clock idle signal. The delivery-path writer publishes
/// readiness and wakes the serialized worker, which rechecks eligibility
/// before pausing. Legacy pull counts callback requests; native delivery
/// counts observed consumed source frames.</summary>
public interface IIdleAudioOutputSession : IReplaceableAudioOutputSession
{
	bool IsIdlePauseDue { get; }
	Action? IdleThresholdReached { set; }
}

/// <summary>Optional elastic queue reservation on an already active device.
/// Readiness means a fresh producer observation within one render quantum
/// of the requested depth; it is not a guarantee against future stalls.</summary>
public interface IAudioBufferReservation : IDisposable
{
	bool IsActive { get; }
	Task<bool> WaitUntilFilledAsync(TimeSpan timeout, CancellationToken cancellation = default);
	/// <summary>Temporarily suspend consumption, retaining the source and PCM.
	/// Null if this reservation has no longer-active device to pause.</summary>
	IDisposable? PauseScope() => null;
}

/// <summary>Optional device sleep with an attached interactive source.
/// NotifyInput is serialized with accepted live/manual input and idle
/// pause on the playback control worker. The session must invalidate
/// stale idle readiness and resume its existing device if necessary.
/// When SupportsAttachedIdle is true, Stop must also cancel any outstanding
/// requested resume from a temporary pause, even if IsRunning is false.
/// Stopping an already idle device is safe and idempotent physically.</summary>
public interface IAttachedIdleAudioOutputSession : IIdleAudioOutputSession
{
	bool SupportsAttachedIdle { get; }
	void NotifyInput();
}

public interface IElasticAudioOutputSession
{
	IAudioBufferReservation? ReserveBuffer(int milliseconds);
}

public interface IAudioOutputBackend : IDisposable
{
	IAudioOutputSession Open(
		AudioOutputFormat format,
		IAudioOutputSource source);
}

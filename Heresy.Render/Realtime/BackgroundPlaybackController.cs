using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;

namespace Heresy.Render.Realtime;

/// <summary>
/// Serializes transport changes on a dedicated background thread. Playback
/// requests already own isolated SongDocument snapshots when they enter this
/// controller, so source construction cannot observe later authoring edits.
/// </summary>
public sealed class BackgroundPlaybackController
	: IDisposable, IAudioOutputActivity
{
	private abstract record Command(
		TaskCompletionSource Completion);

	private sealed record PlayCommand(
		PlaybackRequest Request,
		TaskCompletionSource Completion)
		: Command(Completion);

	private sealed record LiveEventCommand(
		ChannelTarget Target,
		IReadOnlyList<NoteCommand> Commands,
		LiveEventTiming? Timing,
		TaskCompletionSource Completion)
		: Command(Completion);

	private sealed record ManualRowCommand(
		PlaybackRequest Request, int Row, LiveEventTiming? Timing,
		int? SelectedChannel, ObjectId? PatternId, int? SequenceEntryIndex,
		DataPatternDefinition.CapturedRow? Capture, TaskCompletionSource Completion,
		ManualPatternRowCapture? Gesture = null) : Command(Completion);

	private sealed record PatternHoldCommand(PlaybackRequest Request,
		ChannelTarget Target, IReadOnlyList<NoteCommand> Commands, LiveEventTiming Timing,
		ManualPatternRowCapture? Onset, int? PatternEntryChannel, TaskCompletionSource Completion) : Command(Completion);

	private sealed record RecordingCommand(PlaybackRequest Request,
		RecordingHeadCommand Input, TaskCompletionSource Completion) : Command(Completion);

	private sealed record PublishSynthCommand(
		SongDocumentSnapshot Snapshot, ObjectId SourceId,
		bool ApplyToExistingVoices, TaskCompletionSource Completion)
		: Command(Completion);

	private sealed record StopCommand(
		TaskCompletionSource Completion)
		: Command(Completion);

	private sealed record ShutdownCommand(
		TaskCompletionSource Completion)
		: Command(Completion);

	private sealed record AudioSession(long Id, IAudioOutputSession? Session);

	private readonly object _gate = new();
	private readonly IAudioOutputBackend _backend;
	private readonly IBackgroundPlaybackSourceFactory _sourceFactory;
	private readonly ConcurrentQueue<Command> _commands = new();
	private readonly AutoResetEvent _workAvailable = new(false);
	private readonly Thread _worker;

	private IAudioOutputSession? _session;
	private AudioSession _audioSession = new(0, null);
	private long _nextAudioSessionId;
	private readonly object _activityGate = new();
	private int _audioActive;
	public bool IsActive => Volatile.Read(ref _audioActive) != 0;
	public event EventHandler? IsActiveChanged;

	private void OnSessionActivityChanged(object? sender, EventArgs args) => RefreshAudioActivity();

	private void RefreshAudioActivity()
	{
		lock (_activityGate)
		{
			IAudioOutputSession? session = Volatile.Read(ref _audioSession).Session;
			bool active = session is IAudioOutputActivity activity ? activity.IsActive : session?.IsRunning == true;
			int value = active ? 1 : 0;
			if (Interlocked.Exchange(ref _audioActive, value) == value) return;
			try { IsActiveChanged?.Invoke(this, EventArgs.Empty); }
			catch (Exception error)
			{
				Console.Error.WriteLine("Audio activity observer failed: " + error.Message);
			}
		}
	}
	private IAudioOutputSource? _source;
	private bool _disposed;
	private bool _idlePauseAttempted;
	private PlaybackRequest? _activeRequest;
	private PlaybackRequest? _lastCompletedRequest;

	public BackgroundPlaybackController(
		IAudioOutputBackend backend,
		IBackgroundPlaybackSourceFactory sourceFactory)
	{
		_backend =
			backend
				?? throw new ArgumentNullException(nameof(backend));
		_sourceFactory =
			sourceFactory
				?? throw new ArgumentNullException(nameof(sourceFactory));

		_worker =
			new Thread(WorkerLoop)
			{
				IsBackground = true,
				Name = "Heresy Playback",
			};
		_worker.Start();
	}

	/// <summary>
	/// Readable on a transport timer thread. The SDL callback only updates
	/// atomic counters/faults; subscribers and UI are never invoked there.
	/// </summary>
	public PlaybackAudioHealthSnapshot GetAudioHealth()
	{
		AudioSession state = Volatile.Read(ref _audioSession);
		IAudioOutputSession? session = state.Session;
		return new PlaybackAudioHealthSnapshot(
			state.Id,
			session is not null,
			session is IAudioOutputUnderrunCounter counter
				? counter.UnderrunCount : 0,
			session?.Fault);
	}

	public IAudioBufferReservation? ReserveBuffer(int milliseconds)
		=> (Volatile.Read(ref _audioSession).Session as IElasticAudioOutputSession)
			?.ReserveBuffer(milliseconds);

	/// <summary>The currently committed musical attachment. A persistent
	/// device may remain open and retiring sources may still render tails
	/// after this identity has been withdrawn.</summary>
	public PlaybackRequest? ActiveRequest => Volatile.Read(ref _activeRequest);
	public PlaybackRequest? LastCompletedRequest => Volatile.Read(ref _lastCompletedRequest);

	public Task PlayAsync(PlaybackRequest request)
	{
		ArgumentNullException.ThrowIfNull(request);

		TaskCompletionSource completion =
			NewCompletion();
		Enqueue(
			new PlayCommand(
				request,
				completion));
		return completion.Task;
	}

	public Task SendLiveEventAsync(
		ChannelTarget target,
		IReadOnlyList<NoteCommand> commands,
		LiveEventTiming? timing = null)
	{
		ArgumentNullException.ThrowIfNull(commands);

		TaskCompletionSource completion =
			NewCompletion();
		Enqueue(
			new LiveEventCommand(
				target,
				commands,
				timing,
				completion));
		return completion.Task;
	}

	/// <summary>Deliver to the exact installed manual request. Superseded
	/// requests and cancelled input are ignored; never redirect a stale
	/// row to a different source or rebuild a plan to process it.</summary>
	public Task SendManualRowAsync(ManualPatternPlaybackRequest request,
		int row, LiveEventTiming? timing = null, int? selectedChannel = null,
		ObjectId? patternId = null, int? sequenceEntryIndex = null,
		DataPatternDefinition.CapturedRow? capture = null)
	{
		ArgumentNullException.ThrowIfNull(request);
		if (row < 0)
			throw new ArgumentOutOfRangeException(nameof(row));
		TaskCompletionSource completion = NewCompletion();
		if (selectedChannel is < 0)
			throw new ArgumentOutOfRangeException(nameof(selectedChannel));
		Enqueue(new ManualRowCommand(request, row, timing, selectedChannel, patternId, sequenceEntryIndex, capture, completion));
		return completion.Task;
	}

	/// <summary>Send a prepared captured row and revision to the exact
	/// installed request. Superseded requests and canceled input are ignored.</summary>
	public Task SendManualRowAsync(PlaybackRequest request,
		ManualPatternRowCapture gesture, LiveEventTiming? timing = null)
	{
		ArgumentNullException.ThrowIfNull(request);
		ArgumentNullException.ThrowIfNull(gesture);
		TaskCompletionSource completion = NewCompletion();
		var row = gesture.Row;
		Enqueue(new ManualRowCommand(request, row.Row, timing, row.SelectedChannel,
			row.PatternId, gesture.SequenceEntryIndex, row, completion, gesture));
		return completion.Task;
	}

	/// <summary>Deliver to the exact installed interactive source's Hold
	/// renderer, never to the manual row renderer or a replacement session.</summary>
	public Task SendPatternHoldAsync(PlaybackRequest request,
		ChannelTarget target, IReadOnlyList<NoteCommand> commands,
		LiveEventTiming timing, ManualPatternRowCapture? onset = null, int? patternEntryChannel = null)
	{
		TaskCompletionSource completion = NewCompletion();
		Enqueue(new PatternHoldCommand(request, target, commands, timing, onset, patternEntryChannel, completion));
		return completion.Task;
	}

	/// <summary>Queue on the exact committed request, then observe the
	/// producer's acknowledgement off the PCM worker. A full/paused queue
	/// may defer acquisition; cancellation or replacement ends the wait.
	/// No completion continuation is scheduled by the PCM producer.</summary>
	public async Task<RecordingHeadCommandResult> SendRecordingCommandAsync(
		PlaybackRequest request, RecordingHeadCommand input)
	{
		ArgumentNullException.ThrowIfNull(request);
		ArgumentNullException.ThrowIfNull(input);
		TaskCompletionSource queued = NewCompletion();
		Enqueue(new RecordingCommand(request, input, queued));
		await queued.Task.ConfigureAwait(false);
		RecordingHeadCommandResult result;
		while (!input.TryRead(out result))
		{
			if (input.Cancellation.IsCancellationRequested
				|| !ReferenceEquals(Volatile.Read(ref _activeRequest), request)
				|| GetAudioHealth() is { IsActive: false } or { Fault: not null })
				return default;
			await Task.Delay(1).ConfigureAwait(false);
		}
		return result;
	}

	public AudioPresentationPosition LookupPresentation(PlaybackRequest request, long timestamp)
		=> LookupPresentationCore(request, timestamp);

	/// <summary>Distinguish a backend without presentation tracking from a
	/// tracked source whose observations are temporarily unavailable.</summary>
	public bool HasPresentationClock(PlaybackRequest request)
		=> ReferenceEquals(Volatile.Read(ref _activeRequest), request)
			&& Volatile.Read(ref _audioSession).Session is IAudioPresentationClockSession;

	public AudioPresentationPosition LookupLatestPresentation(PlaybackRequest request)
		=> LookupPresentationCore(request, null);

	private AudioPresentationPosition LookupPresentationCore(PlaybackRequest request, long? timestamp)
	{
		AudioSession session = Volatile.Read(ref _audioSession);
		IAudioOutputSource? source = Volatile.Read(ref _source);
		if (!ReferenceEquals(Volatile.Read(ref _activeRequest), request)
			|| source is null || session.Session is not IAudioPresentationClockSession clock
			|| session.Session.Fault is not null)
			return default;
		var position = timestamp is long ingress ? clock.LookupPresentation(source, ingress)
			: clock.LookupLatestPresentation(source);
		return ReferenceEquals(session, Volatile.Read(ref _audioSession))
			&& ReferenceEquals(source, Volatile.Read(ref _source))
			&& ReferenceEquals(request, Volatile.Read(ref _activeRequest)) ? position : default;
	}

	/// <summary>True only when source preparation is supported. The live
	/// output still validates publication when the worker executes it.</summary>
	public bool SupportsLiveSynthPublication =>
		_sourceFactory is ILiveSynthSourcePreparationFactory;

	/// <summary>Enqueue a detached authoring revision for worker-side Synth
	/// preparation, followed by ordered publication to the live PCM producer.
	/// Neither preparation nor graph traversal occurs in the audio callback.</summary>
	public Task PublishLiveSynthAsync(
		SongDocumentSnapshot snapshot, ObjectId sourceId)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		if (sourceId.IsNone)
			throw new ArgumentOutOfRangeException(nameof(sourceId));
		TaskCompletionSource completion = NewCompletion();
		Enqueue(new PublishSynthCommand(snapshot, sourceId, false, completion));
		return completion.Task;
	}

	/// <summary>Off-thread preparation, ordered with all pending note events,
	/// followed by active-voice adoption at the PCM producer boundary.</summary>
	public Task PublishLiveSynthParametersAsync(
		SongDocumentSnapshot snapshot, ObjectId sourceId)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		if (sourceId.IsNone)
			throw new ArgumentOutOfRangeException(nameof(sourceId));
		TaskCompletionSource completion = NewCompletion();
		Enqueue(new PublishSynthCommand(snapshot, sourceId, true, completion));
		return completion.Task;
	}

	public Task StopAsync()
	{
		TaskCompletionSource completion =
			NewCompletion();
		Enqueue(
			new StopCommand(completion));
		return completion.Task;
	}

	public void Dispose()
	{
		TaskCompletionSource completion;
		lock (_gate)
		{
			if (_disposed)
				return;

			_disposed = true;
			completion = NewCompletion();
			_commands.Enqueue(new ShutdownCommand(completion));
			_workAvailable.Set();
		}

		completion.Task.GetAwaiter().GetResult();
		_worker.Join();
		_workAvailable.Dispose();
		GC.SuppressFinalize(this);
	}

	private void Enqueue(Command command)
	{
		lock (_gate)
		{
			if (_disposed)
				throw new ObjectDisposedException(
					nameof(BackgroundPlaybackController));

			_commands.Enqueue(command);
			_workAvailable.Set();
		}
	}

	private void WorkerLoop()
	{
		while (true)
		{
			if (!_commands.TryDequeue(out Command? command))
			{
				MaintainOutput();
				_workAvailable.WaitOne(GetMaintenanceWaitMilliseconds());
				continue;
			}
			try
			{
				switch (command)
				{
					case PlayCommand play:
						Volatile.Write(ref _lastCompletedRequest, null);
						ReplacePlayback(play.Request);
						Volatile.Write(ref _activeRequest, play.Request);
						command.Completion.SetResult();
						break;

					case LiveEventCommand live:
						if (live.Timing?.IsCancelled != true)
							SendLiveEvent(live.Target, live.Commands, live.Timing);
						command.Completion.SetResult();
						break;

					case ManualRowCommand row:
						if (ReferenceEquals(_activeRequest, row.Request)
							&& row.Timing?.IsCancelled != true)
						{
							if (_source is not IManualPatternAudioOutputSource manual)
								throw new InvalidOperationException("The active source does not accept manual rows.");
							if (row.Gesture is { } gesture)
							{
								if (manual is not IRevisionManualPatternAudioOutputSource versioned)
									throw new InvalidOperationException("The active source does not accept revision-aware rows.");
								versioned.EnqueueRevisionRow(gesture, row.Timing);
							}
							else
								manual.EnqueueManualRow(row.Row, row.Timing, row.SelectedChannel, row.PatternId, row.SequenceEntryIndex, row.Capture);
							NotifyAcceptedInput();
						}
						command.Completion.SetResult();
						break;

					case PatternHoldCommand hold:
						if (ReferenceEquals(_activeRequest, hold.Request) && !hold.Timing.IsCancelled)
						{
							if (_source is not IPatternHoldAudioOutputSource independent)
								throw new InvalidOperationException("The active source has no independent Hold renderer.");
							independent.EnqueuePatternHold(hold.Target, hold.Commands, hold.Onset, hold.Timing, hold.PatternEntryChannel);
							NotifyAcceptedInput();
						}
						command.Completion.SetResult();
						break;

					case RecordingCommand recording:
						if (ReferenceEquals(_activeRequest, recording.Request)
							&& !recording.Input.Cancellation.IsCancellationRequested
							&& _source is IRecordingHeadAudioOutputSource head)
						{
							head.EnqueueRecordingCommand(recording.Input);
							NotifyAcceptedInput();
						}
						else recording.Input.Complete(default);
						command.Completion.SetResult();
						break;

					case PublishSynthCommand revision:
						PublishSynthRevision(revision.Snapshot, revision.SourceId,
							revision.ApplyToExistingVoices);
						command.Completion.SetResult();
						break;

					case StopCommand:
						Volatile.Write(ref _lastCompletedRequest, null);
						StopCurrent();
						command.Completion.SetResult();
						break;

					case ShutdownCommand:
						try { CloseDevice(); }
						finally { _backend.Dispose(); }
						command.Completion.SetResult();
						return;

					default:
						throw new InvalidOperationException(
							$"Unsupported playback command {command.GetType().Name}.");
				}
			}
			catch (Exception ex)
			{
				command.Completion.SetException(ex);
				if (command is ShutdownCommand)
					return;
			}
		}
	}

	// Only natural completion needs periodic observation. Idle pause is
	// driven entirely by the consumer frame threshold and its wake signal.
	private int GetMaintenanceWaitMilliseconds()
		=> _session is IReplaceableAudioOutputSession
			&& _source is INaturalPlaybackCompletion { CanCompleteNaturally: true }
				? 100 : Timeout.Infinite;

	private void WakeForIdleThreshold() => _workAvailable.Set();

	// Runs only on the same serialized worker as Play/Stop/Shutdown.
	// No timer callback can race a newer attachment or pause a live source.
	private void MaintainOutput()
	{
		(_session as IPlaybackSourceRetirementSession)?.DrainRetiredSources();
		if (_session is not IReplaceableAudioOutputSession session) return;
		if (_source is INaturalPlaybackCompletion
			{ CanCompleteNaturally: true, IsPlaybackComplete: true })
		{
			var completed = _activeRequest;
			try
			{
				StopCurrent(preserveBufferedAudio: true);
				Volatile.Write(ref _lastCompletedRequest, completed);
			}
			catch (Exception error)
			{
				Console.Error.WriteLine("Could not retire completed playback: " + error.Message);
			}
		}

		if ((_source is not null && session is not IAttachedIdleAudioOutputSession { SupportsAttachedIdle: true })
			|| _idlePauseAttempted
			|| _session is not IIdleAudioOutputSession idle
			|| !ReferenceEquals(session, idle) || !idle.IsIdlePauseDue)
			return;
		_idlePauseAttempted = true;
		try
		{
			// In push mode a physically paused device can still be requested
			// to run by a temporary editor scope. If idle readiness won the
			// race with that scope's acquisition, revoke the request even
			// while paused; disposing the scope must not resume idle PCM.
			if (session is IAttachedIdleAudioOutputSession { SupportsAttachedIdle: true }
				|| session.IsRunning)
				session.Stop();
		}
		catch (Exception error)
		{
			// A pause failure must not kill the command worker. Keep the
			// session available; a faulted device will reopen on next play.
			Console.Error.WriteLine("Could not pause idle audio: " + error.Message);
		}
		finally { RefreshAudioActivity(); }
	}

	private void ReplacePlayback(
		PlaybackRequest request)
	{
		StopCurrent();

		IAudioOutputSource source = _sourceFactory.Create(request);

		// A healthy persistent stream stays open between musical sources.
		// Legacy backends still use the original per-session contract.
		if (_session is IReplaceableAudioOutputSession replaceable
			&& _session.Format == source.Format && _session.Fault is null)
		{
			try
			{
				replaceable.ReplaceSource(source);
				Volatile.Write(ref _source, source);
				_idlePauseAttempted = false;
				if (!replaceable.IsRunning)
				{
					replaceable.Start();
				}
				RefreshAudioActivity();
				return;
			}
			catch
			{
				// A failed switch cannot leave an unowned source in use.
				bool alreadyOwned = ReferenceEquals(_source, source);
				try { CloseDevice(); }
				finally { if (!alreadyOwned) (source as IDisposable)?.Dispose(); }
				throw;
			}
		}

		try { CloseDevice(); }
		catch
		{
			(source as IDisposable)?.Dispose();
			throw;
		}
		IAudioOutputSession session;
		try
		{
			session = _backend.Open(source.Format, source);
		}
		catch
		{
			(source as IDisposable)?.Dispose();
			throw;
		}

		try
		{
			if (session is IIdleAudioOutputSession idle)
				idle.IdleThresholdReached = WakeForIdleThreshold;
			session.Start();
			Volatile.Write(ref _source, source);
			_session = session;
			if (session is IAudioOutputActivity activity)
				activity.IsActiveChanged += OnSessionActivityChanged;
			Volatile.Write(ref _audioSession, new AudioSession(
				Interlocked.Increment(ref _nextAudioSessionId), session));
			RefreshAudioActivity();
		}
		catch
		{
			try { session.Dispose(); }
			finally
			{
				if (session is not IPlaybackSourceRetirementSession { OwnsPlaybackSources: true })
					(source as IDisposable)?.Dispose();
			}
			throw;
		}
	}

	private void PublishSynthRevision(
		SongDocumentSnapshot snapshot, ObjectId sourceId,
		bool applyToExistingVoices)
	{
		if (_sourceFactory is not ILiveSynthSourcePreparationFactory factory
			|| _source is not ILiveSynthSourceRevisionOutput live)
			throw new NotSupportedException(
				"The active live audio source does not support prepared Synth revisions.");

		// All potentially expensive work stays on this background control
		// worker. The fully prepared sound is then queued before any later
		// NoteOn from this same serialized command stream.
		var prepared = factory.PrepareLiveSynthSource(snapshot, sourceId);
		if (applyToExistingVoices)
			live.EnqueueLiveSynthParameters(sourceId, prepared);
		else
			live.EnqueueLiveSynthSource(sourceId, prepared);
		NotifyAcceptedInput();
	}

	private void SendLiveEvent(
		ChannelTarget target,
		IReadOnlyList<NoteCommand> commands,
		LiveEventTiming? timing)
	{
		if (_source is not ILiveAudioOutputSource liveSource)
		{
			throw new InvalidOperationException(
				"The active playback source does not accept live events.");
		}

		if (timing is LiveEventTiming timestamp
			&& liveSource is ITimedLiveAudioOutputSource timed)
			timed.EnqueueTimedLiveEvent(target, commands, timestamp);
		else
			liveSource.EnqueueLiveEvent(target, commands);
		NotifyAcceptedInput();
	}

	private void NotifyAcceptedInput()
	{
		if (_session is not IAttachedIdleAudioOutputSession { SupportsAttachedIdle: true } session) return;
		_idlePauseAttempted = false;
		session.NotifyInput();
		RefreshAudioActivity();
	}

	private void StopCurrent(bool preserveBufferedAudio = false)
	{
		Volatile.Write(ref _activeRequest, null);
		if (_session is IReplaceableAudioOutputSession replaceable)
		{
			if (_source is not { } old) return;
			try { replaceable.ReplaceSource(null, preserveBufferedAudio); }
			catch
			{
				CloseDevice();
				throw;
			}
			Volatile.Write(ref _source, null);
			_idlePauseAttempted = false;
			if (replaceable is not IPlaybackSourceRetirementSession { OwnsPlaybackSources: true })
				(old as IDisposable)?.Dispose();
			return;
		}
		CloseDevice();
	}

	private void CloseDevice()
	{
		if (_session is null && _source is null) return;
		// Withdraw the session before disposal so transport observers cannot
		// confuse a stopped/replaced session with the next one.
		Volatile.Write(ref _audioSession, new AudioSession(
			Interlocked.Increment(ref _nextAudioSessionId), null));
		IAudioOutputSession? session = _session;
		IAudioOutputSource? source = _source;
		_session = null;
		Volatile.Write(ref _source, null);
		_idlePauseAttempted = false;
		Volatile.Write(ref _activeRequest, null);
		try
		{
			if (session is not null)
			{
				if (session is IAudioOutputActivity activity)
					activity.IsActiveChanged -= OnSessionActivityChanged;
				if (session is IIdleAudioOutputSession idle)
					idle.IdleThresholdReached = null;
				try { session.Stop(); }
				finally { session.Dispose(); }
			}
		}
		finally
		{
			RefreshAudioActivity();
			if (session is not IPlaybackSourceRetirementSession { OwnsPlaybackSources: true })
				(source as IDisposable)?.Dispose();
		}
	}

	private static TaskCompletionSource NewCompletion()
		=> new(
			TaskCreationOptions.RunContinuationsAsynchronously);
}

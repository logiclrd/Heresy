using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Heresy.Core.Objects;
using Heresy.Core.Sequencing;

namespace Heresy.Render.Realtime;

/// <summary>
/// Serializes transport changes on a dedicated background thread. Playback
/// requests already own isolated SongDocument snapshots when they enter this
/// controller, so source construction cannot observe later authoring edits.
/// </summary>
public sealed class BackgroundPlaybackController
	: IDisposable
{
	private abstract record Command(
		TaskCompletionSource Completion)
	{
		public long TraceId { get; set; }
	}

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
	private IAudioOutputSource? _source;
	private bool _disposed;
	private bool _idlePauseAttempted;
	private PlaybackRequest? _activeRequest;
	private PlaybackRequest? _lastCompletedRequest;
	private long _sourceTraceId;
	private long _deviceOpeningTraceId;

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
			using var trace = AuditionLatencyTrace.Begin("worker.shutdown.submit");
			_commands.Enqueue(new ShutdownCommand(completion)
			{
				TraceId = AuditionLatencyTrace.CurrentId,
			});
			AuditionLatencyTrace.Mark("worker.enqueue");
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

			// Public controller APIs may be called without a transport/UI
			// scope. Guarantee an ID for every command in opt-in traces.
			using var trace = AuditionLatencyTrace.Begin("worker.submit", command switch
			{
				PlayCommand => 1,
				LiveEventCommand => 2,
				PublishSynthCommand => 3,
				StopCommand => 4,
				_ => 0,
			});
			command.TraceId = AuditionLatencyTrace.CurrentId;
			AuditionLatencyTrace.Mark("worker.enqueue");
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
			using var latency = AuditionLatencyTrace.Attach(command.TraceId);
			AuditionLatencyTrace.Mark("worker.begin");
			try
			{
				switch (command)
				{
					case PlayCommand play:
						Volatile.Write(ref _lastCompletedRequest, null);
						ReplacePlayback(play.Request);
						_activeRequest = play.Request;
						command.Completion.SetResult();
						break;

					case LiveEventCommand live:
						if (live.Timing?.Cancellation.IsCancellationRequested != true)
							SendLiveEvent(live.Target, live.Commands, live.Timing);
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
						AuditionLatencyTrace.Mark("worker.shutdown.end");
						command.Completion.SetResult();
						return;

					default:
						throw new InvalidOperationException(
							$"Unsupported playback command {command.GetType().Name}.");
				}
				AuditionLatencyTrace.Mark("worker.command.end");
			}
			catch (Exception ex)
			{
				AuditionLatencyTrace.Mark("worker.command.failed");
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
		if (_session is not IReplaceableAudioOutputSession session) return;
		if (_source is INaturalPlaybackCompletion
			{ CanCompleteNaturally: true, IsPlaybackComplete: true })
		{
			using var trace = AuditionLatencyTrace.Begin("worker.source.complete",
				_audioSession.Id, _sourceTraceId);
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

		if (_source is not null || _idlePauseAttempted
			|| _session is not IIdleAudioOutputSession idle
			|| !ReferenceEquals(session, idle) || !idle.IsIdlePauseDue)
			return;
		_idlePauseAttempted = true;
		using var latency = AuditionLatencyTrace.Begin("worker.device.idle.pause.begin",
			_audioSession.Id, _deviceOpeningTraceId);
		try
		{
			if (session.IsRunning) session.Stop();
			AuditionLatencyTrace.Mark("worker.device.idle.pause.end", _audioSession.Id, _deviceOpeningTraceId);
		}
		catch (Exception error)
		{
			// A pause failure must not kill the command worker. Keep the
			// session available; a faulted device will reopen on next play.
			AuditionLatencyTrace.Mark("worker.device.idle.pause.failed", _audioSession.Id, _deviceOpeningTraceId);
			Console.Error.WriteLine("Could not pause idle audio: " + error.Message);
		}
	}

	private void ReplacePlayback(
		PlaybackRequest request)
	{
		AuditionLatencyTrace.Mark("worker.stop.begin");
		StopCurrent();
		AuditionLatencyTrace.Mark("worker.stop.end");

		AuditionLatencyTrace.Mark("worker.prepare.begin");
		IAudioOutputSource source = _sourceFactory.Create(request);
		AuditionLatencyTrace.Mark("worker.prepare.end");

		// A healthy persistent stream stays open between musical sources.
		// Legacy backends still use the original per-session contract.
		if (_session is IReplaceableAudioOutputSession replaceable
			&& _session.Format == source.Format && _session.Fault is null)
		{
			try
			{
				AuditionLatencyTrace.Mark("worker.source.attach.begin", _audioSession.Id, AuditionLatencyTrace.CurrentId);
				replaceable.ReplaceSource(source);
				_source = source;
				_sourceTraceId = AuditionLatencyTrace.CurrentId;
				_idlePauseAttempted = false;
				AuditionLatencyTrace.Mark("worker.source.attach.end", _audioSession.Id, _sourceTraceId);
				if (!replaceable.IsRunning)
				{
					AuditionLatencyTrace.Mark("worker.device.idle.resume.begin", _audioSession.Id, _deviceOpeningTraceId);
					replaceable.Start();
					AuditionLatencyTrace.Mark("worker.device.idle.resume.end", _audioSession.Id, _deviceOpeningTraceId);
				}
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
			AuditionLatencyTrace.Mark("worker.device.open.begin", _nextAudioSessionId + 1,
				source.Format.SampleRate, source.Format.ChannelCount);
			session = _backend.Open(source.Format, source);
			AuditionLatencyTrace.Mark("worker.device.open.end", _nextAudioSessionId + 1,
				source.Format.SampleRate, source.Format.ChannelCount);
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
			AuditionLatencyTrace.Mark("worker.device.start.begin", _nextAudioSessionId + 1);
			session.Start();
			_source = source;
			_session = session;
			_sourceTraceId = _deviceOpeningTraceId = AuditionLatencyTrace.CurrentId;
			Volatile.Write(ref _audioSession, new AudioSession(
				Interlocked.Increment(ref _nextAudioSessionId), session));
			AuditionLatencyTrace.Mark("worker.device.start.end", _audioSession.Id, _sourceTraceId);
		}
		catch
		{
			AuditionLatencyTrace.Mark("worker.device.start.failed", _nextAudioSessionId + 1);
			session.Dispose();
			(source as IDisposable)?.Dispose();
			AuditionLatencyTrace.Mark("worker.device.unstarted.disposed", _nextAudioSessionId + 1);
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
		AuditionLatencyTrace.Mark("worker.synth.prepare.begin", sourceId.Value);
		var prepared = factory.PrepareLiveSynthSource(snapshot, sourceId);
		AuditionLatencyTrace.Mark("worker.synth.prepare.end", sourceId.Value);
		if (applyToExistingVoices)
			live.EnqueueLiveSynthParameters(sourceId, prepared);
		else
			live.EnqueueLiveSynthSource(sourceId, prepared);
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
		AuditionLatencyTrace.Mark("worker.live.enqueued");
	}

	private void StopCurrent(bool preserveBufferedAudio = false)
	{
		_activeRequest = null;
		if (_session is IReplaceableAudioOutputSession replaceable)
		{
			if (_source is not { } old) return;
			long oldTraceId = _sourceTraceId;
			AuditionLatencyTrace.Mark("worker.source.detach.begin", _audioSession.Id, oldTraceId,
				preserveBufferedAudio ? 1 : 0);
			try { replaceable.ReplaceSource(null, preserveBufferedAudio); }
			catch
			{
				CloseDevice();
				throw;
			}
			_source = null;
			_sourceTraceId = 0;
			_idlePauseAttempted = false;
			(old as IDisposable)?.Dispose();
			AuditionLatencyTrace.Mark("worker.source.detach.end", _audioSession.Id, oldTraceId,
				preserveBufferedAudio ? 1 : 0);
			return;
		}
		CloseDevice();
	}

	private void CloseDevice()
	{
		if (_session is null && _source is null) return;
		long closingId = _audioSession.Id;
		long openingTraceId = _deviceOpeningTraceId;
		AuditionLatencyTrace.Mark("worker.device.close.begin", closingId, openingTraceId);
		// Withdraw the session before disposal so transport observers cannot
		// confuse a stopped/replaced session with the next one.
		Volatile.Write(ref _audioSession, new AudioSession(
			Interlocked.Increment(ref _nextAudioSessionId), null));
		IAudioOutputSession? session = _session;
		IAudioOutputSource? source = _source;
		_session = null;
		_source = null;
		_sourceTraceId = _deviceOpeningTraceId = 0;
		_idlePauseAttempted = false;
		_activeRequest = null;
		try
		{
			if (session is not null)
			{
				if (session is IIdleAudioOutputSession idle)
					idle.IdleThresholdReached = null;
				try { session.Stop(); }
				finally { session.Dispose(); }
			}
		}
		finally
		{
			(source as IDisposable)?.Dispose();
			AuditionLatencyTrace.Mark("worker.device.close.end", closingId, openingTraceId);
		}
	}

	private static TaskCompletionSource NewCompletion()
		=> new(
			TaskCreationOptions.RunContinuationsAsynchronously);
}

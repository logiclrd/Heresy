using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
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
	private readonly BlockingCollection<Command> _commands = new();
	private readonly Thread _worker;

	private IAudioOutputSession? _session;
	private AudioSession _audioSession = new(0, null);
	private long _nextAudioSessionId;
	private IAudioOutputSource? _source;
	private bool _disposed;
	private readonly TimeSpan _idleTimeout;
	private long? _idleSince;
	private bool _idlePauseAttempted;
	private PlaybackRequest? _activeRequest;
	private PlaybackRequest? _lastCompletedRequest;

	public BackgroundPlaybackController(
		IAudioOutputBackend backend,
		IBackgroundPlaybackSourceFactory sourceFactory, TimeSpan? idleTimeout = null)
	{
		_idleTimeout = idleTimeout ?? TimeSpan.FromSeconds(10);
		if (_idleTimeout <= TimeSpan.Zero || _idleTimeout.TotalMilliseconds > int.MaxValue)
			throw new ArgumentOutOfRangeException(nameof(idleTimeout));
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
		IReadOnlyList<NoteCommand> commands)
	{
		ArgumentNullException.ThrowIfNull(commands);

		TaskCompletionSource completion =
			NewCompletion();
		Enqueue(
			new LiveEventCommand(
				target,
				commands,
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
			_commands.Add(
				new ShutdownCommand(completion));
		}

		completion.Task.GetAwaiter().GetResult();
		_worker.Join();
		_commands.Dispose();
		GC.SuppressFinalize(this);
	}

	private void Enqueue(Command command)
	{
		lock (_gate)
		{
			if (_disposed)
				throw new ObjectDisposedException(
					nameof(BackgroundPlaybackController));

			command.TraceId = AuditionLatencyTrace.CurrentId;
			AuditionLatencyTrace.Mark("worker.enqueue");
			_commands.Add(command);
		}
	}

	private void WorkerLoop()
	{
		while (true)
		{
			if (!_commands.TryTake(out Command? command, GetMaintenanceWaitMilliseconds()))
			{
				MaintainOutput();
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
						SendLiveEvent(
							live.Target,
							live.Commands);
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

	private int GetMaintenanceWaitMilliseconds()
	{
		if (_session is not IReplaceableAudioOutputSession) return Timeout.Infinite;
		if (_source is INaturalPlaybackCompletion { CanCompleteNaturally: true })
			return 100;
		if (_source is not null || _idleSince is not long since || _idlePauseAttempted)
			return Timeout.Infinite;
		return (int)Math.Clamp(Math.Ceiling(
			(_idleTimeout - Stopwatch.GetElapsedTime(since)).TotalMilliseconds), 0, int.MaxValue);
	}

	// Runs only on the same serialized worker as Play/Stop/Shutdown.
	// No timer callback can race a newer attachment or pause a live source.
	private void MaintainOutput()
	{
		if (_session is not IReplaceableAudioOutputSession session) return;
		if (_source is INaturalPlaybackCompletion
			{ CanCompleteNaturally: true, IsPlaybackComplete: true })
		{
			using var trace = AuditionLatencyTrace.Begin("worker.source.complete");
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

		if (_source is not null || _idleSince is not long since
			|| _idlePauseAttempted || Stopwatch.GetElapsedTime(since) < _idleTimeout)
			return;
		_idlePauseAttempted = true;
		using var latency = AuditionLatencyTrace.Begin("worker.device.idle.pause.begin");
		try
		{
			if (session.IsRunning) session.Stop();
			AuditionLatencyTrace.Mark("worker.device.idle.pause.end");
		}
		catch (Exception error)
		{
			// A pause failure must not kill the command worker. Keep the
			// session available; a faulted device will reopen on next play.
			AuditionLatencyTrace.Mark("worker.device.idle.pause.failed");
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
				AuditionLatencyTrace.Mark("worker.source.attach.begin");
				replaceable.ReplaceSource(source);
				_source = source;
				_idleSince = null;
				_idlePauseAttempted = false;
				AuditionLatencyTrace.Mark("worker.source.attach.end");
				if (!replaceable.IsRunning)
				{
					AuditionLatencyTrace.Mark("worker.device.idle.resume.begin");
					replaceable.Start();
					AuditionLatencyTrace.Mark("worker.device.idle.resume.end");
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
			AuditionLatencyTrace.Mark("worker.device.open.begin");
			session = _backend.Open(source.Format, source);
			AuditionLatencyTrace.Mark("worker.device.open.end");
		}
		catch
		{
			(source as IDisposable)?.Dispose();
			throw;
		}

		try
		{
			AuditionLatencyTrace.Mark("worker.device.start.begin");
			session.Start();
			AuditionLatencyTrace.Mark("worker.device.start.end");
			_source = source;
			_session = session;
			Volatile.Write(ref _audioSession, new AudioSession(
				Interlocked.Increment(ref _nextAudioSessionId), session));
		}
		catch
		{
			session.Dispose();
			(source as IDisposable)?.Dispose();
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
		IReadOnlyList<NoteCommand> commands)
	{
		if (_source is not ILiveAudioOutputSource liveSource)
		{
			throw new InvalidOperationException(
				"The active playback source does not accept live events.");
		}

		liveSource.EnqueueLiveEvent(
			target,
			commands);
		AuditionLatencyTrace.Mark("worker.live.enqueued");
	}

	private void StopCurrent(bool preserveBufferedAudio = false)
	{
		_activeRequest = null;
		if (_session is IReplaceableAudioOutputSession replaceable)
		{
			if (_source is not { } old) return;
			AuditionLatencyTrace.Mark("worker.source.detach.begin");
			try { replaceable.ReplaceSource(null, preserveBufferedAudio); }
			catch
			{
				CloseDevice();
				throw;
			}
			_source = null;
			_idleSince = Stopwatch.GetTimestamp();
			_idlePauseAttempted = false;
			(old as IDisposable)?.Dispose();
			AuditionLatencyTrace.Mark("worker.source.detach.end");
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
		_source = null;
		_idleSince = null;
		_idlePauseAttempted = false;
		_activeRequest = null;
		try
		{
			if (session is not null)
			{
				try { session.Stop(); }
				finally { session.Dispose(); }
			}
		}
		finally
		{
			(source as IDisposable)?.Dispose();
		}
	}

	private static TaskCompletionSource NewCompletion()
		=> new(
			TaskCreationOptions.RunContinuationsAsynchronously);
}

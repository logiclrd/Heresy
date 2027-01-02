using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;
using Heresy.Core.Sequences;
using Heresy.Render.Realtime;

namespace Heresy.Playback;

/// <summary>
/// Defers construction of the platform playback stack until the first command
/// which actually requires audio. Stop remains a no-op before initialization.
/// </summary>
public sealed class LazySongPlaybackTransport
	: ISongPlaybackTransport,
		IPlaybackPositionTransport,
		IPlaybackCursorStartTransport,
		IPlaybackRuntimeDiagnosticsTransport,
		IPlaybackAudioHealthTransport,
		IPlaybackSnapshotTransport,
		ILiveSynthEditTransport,
		IEditorSequencePlaybackTransport,
		IEditorPatternPlaybackTransport,
		IEditorCallsiteTraceLifecycleTransport,
		IPlaybackPreparationTransport,
		IManualPatternPlaybackTransport,
		IRecordingHeadTransport,
		IPlaybackBufferReservationTransport,
		IAudioOutputActivity
{
	private readonly object _activityGate = new();
	private int _audioActive;
	public bool IsActive => Volatile.Read(ref _audioActive) != 0;
	public bool IsSchedulingAutomaticRows
		=> Volatile.Read(ref _inner)?.IsSchedulingAutomaticRows == true;
	public event EventHandler? IsActiveChanged;

	private void OnInnerActivityChanged(object? sender, EventArgs args) => RefreshActivity();

	private void RefreshActivity()
	{
		lock (_activityGate)
		{
			bool active = Volatile.Read(ref _inner) is IAudioOutputActivity { IsActive: true };
			int value = active ? 1 : 0;
			if (Interlocked.Exchange(ref _audioActive, value) == value) return;
			try { IsActiveChanged?.Invoke(this, EventArgs.Empty); }
			catch (Exception error)
			{
				Console.Error.WriteLine("Audio activity observer failed: " + error.Message);
			}
		}
	}

	public IAudioBufferReservation? ReserveBuffer(int milliseconds)
	{
		lock (_gate)
			return _disposed ? null : (_inner as IPlaybackBufferReservationTransport)?.ReserveBuffer(milliseconds);
	}

	public PlaybackPreparationStatus? CompletedPreparation
	{
		get
		{
			lock (_gate)
				return (_inner as IPlaybackPreparationTransport)?.CompletedPreparation;
		}
	}

	public PlaybackPreparationStatus? CurrentPreparation
	{
		get
		{
			lock (_gate)
				return (_inner as IPlaybackPreparationTransport)?.CurrentPreparation;
		}
	}
	private readonly object _gate = new();
	private readonly Func<ISongPlaybackTransport> _factory;
	private ISongPlaybackTransport? _inner;
	private EventHandler<PlaybackPositionChangedEventArgs>? _positionChanged;
	private EventHandler? _presentationInvalidated;
	private EventHandler<PlaybackRuntimeDiagnosticsEventArgs>? _runtimeDiagnostics;
	private EventHandler<PlaybackAudioHealthChangedEventArgs>? _audioHealthChanged;
	private EventHandler<PlaybackSnapshotChangedEventArgs>? _playbackSnapshotChanged;
	private bool _disposed;

	public LazySongPlaybackTransport(
		Func<ISongPlaybackTransport> factory)
	{
		_factory =
			factory
				?? throw new ArgumentNullException(nameof(factory));
	}

	public event EventHandler<PlaybackPositionChangedEventArgs>?
		PlaybackPositionChanged
	{
		add
		{
			lock (_gate)
			{
				ThrowIfDisposed();
				_positionChanged += value;
				if (_inner is IPlaybackPositionTransport positions)
					positions.PlaybackPositionChanged += value;
			}
		}
		remove
		{
			lock (_gate)
			{
				if (_disposed)
					return;

				_positionChanged -= value;
				if (_inner is IPlaybackPositionTransport positions)
					positions.PlaybackPositionChanged -= value;
			}
		}
	}

	public event EventHandler? PlaybackPresentationInvalidated
	{
		add
		{
			lock (_gate)
			{
				ThrowIfDisposed();
				_presentationInvalidated += value;
				if (_inner is IPlaybackPositionTransport positions)
					positions.PlaybackPresentationInvalidated += value;
			}
		}
		remove
		{
			lock (_gate)
			{
				if (_disposed) return;
				_presentationInvalidated -= value;
				if (_inner is IPlaybackPositionTransport positions)
					positions.PlaybackPresentationInvalidated -= value;
			}
		}
	}

	public PlaybackPresentationState CurrentPlaybackPresentation
	{
		get
		{
			lock (_gate)
			{
				ThrowIfDisposed();
				return (_inner as IPlaybackPositionTransport)?.CurrentPlaybackPresentation ?? default;
			}
		}
	}

	// An alternative inner transport which cannot identify the cursor
	// start still plays it, but never claims a provenance-bound reveal.
	public Task PlayFromCursorAsync(SongDocument document, PlaybackStartLocation start,
		long cursorStartId)
	{
		var inner = GetInner();
		if (inner is IPlaybackCursorStartTransport tracked)
			return tracked.PlayFromCursorAsync(document, start, cursorStartId);
		return start switch
		{
			SequencePlaybackStartLocation sequence => inner.PlaySequenceAsync(document,
				sequence.SequenceId, new SequencePlaybackPosition(sequence.Order, sequence.Row)),
			PatternPlaybackStartLocation pattern => inner.PlayPatternAsync(document,
				pattern.PatternId, pattern.Row, repeat: false),
			_ => throw new ArgumentException("Unsupported cursor start.", nameof(start)),
		};
	}

	public event EventHandler<PlaybackRuntimeDiagnosticsEventArgs>?
		RuntimeDiagnostics
	{
		add
		{
			lock (_gate)
			{
				ThrowIfDisposed();
				_runtimeDiagnostics += value;
				if (_inner is IPlaybackRuntimeDiagnosticsTransport diagnostics)
					diagnostics.RuntimeDiagnostics += value;
			}
		}
		remove
		{
			lock (_gate)
			{
				if (_disposed)
					return;
				_runtimeDiagnostics -= value;
				if (_inner is IPlaybackRuntimeDiagnosticsTransport diagnostics)
					diagnostics.RuntimeDiagnostics -= value;
			}
		}
	}

	public event EventHandler<PlaybackAudioHealthChangedEventArgs>?
		AudioHealthChanged
	{
		add
		{
			lock (_gate)
			{
				ThrowIfDisposed();
				_audioHealthChanged += value;
				if (_inner is IPlaybackAudioHealthTransport health)
					health.AudioHealthChanged += value;
			}
		}
		remove
		{
			lock (_gate)
			{
				if (_disposed)
					return;
				_audioHealthChanged -= value;
				if (_inner is IPlaybackAudioHealthTransport health)
					health.AudioHealthChanged -= value;
			}
		}
	}

	public event EventHandler<PlaybackSnapshotChangedEventArgs>?
		PlaybackSnapshotChanged
	{
		add
		{
			lock (_gate)
			{
				ThrowIfDisposed();
				_playbackSnapshotChanged += value;
				if (_inner is IPlaybackSnapshotTransport snapshot)
					snapshot.PlaybackSnapshotChanged += value;
			}
		}
		remove
		{
			lock (_gate)
			{
				if (_disposed)
					return;
				_playbackSnapshotChanged -= value;
				if (_inner is IPlaybackSnapshotTransport snapshot)
					snapshot.PlaybackSnapshotChanged -= value;
			}
		}
	}

	public PlaybackSnapshotInfo CurrentPlaybackSnapshot
	{
		get
		{
			lock (_gate)
			{
				ThrowIfDisposed();
				return (_inner as IPlaybackSnapshotTransport)?
					.CurrentPlaybackSnapshot ?? new PlaybackSnapshotInfo(0, null, 0);
			}
		}
	}

	public PlaybackPatternPosition? CurrentPlaybackPosition
	{
		get
		{
			lock (_gate)
			{
				ThrowIfDisposed();
				return (_inner as IPlaybackPositionTransport)
					?.CurrentPlaybackPosition;
			}
		}
	}

	public Task PlaySongAsync(
		SongDocument document)
		=> GetInner().PlaySongAsync(document);

	public Task<bool> TryContinueSongAsync(SongDocument document)
	{
		lock (_gate)
		{
			ThrowIfDisposed();
			return _inner?.TryContinueSongAsync(document) ?? Task.FromResult(false);
		}
	}
	public Task RestartSongAsync(SongDocument document) => GetInner().RestartSongAsync(document);


	public Task PlaySequenceAsync(
		SongDocument document,
		ObjectId sequenceId,
		SequencePlaybackPosition? startPosition = null)
		=> GetInner().PlaySequenceAsync(
			document,
			sequenceId,
			startPosition);

	/// <summary>
	/// Preserve editor-only provenance through the production lazy facade.
	/// Silently falling back to ordinary PlaySequenceAsync loses the trace.
	/// </summary>
	public Task PlayEditorSequenceAsync(
		SongDocument document, ObjectId sequenceId, long editorCallsiteSession)
	{
		if (editorCallsiteSession <= 0)
			throw new ArgumentException("Editor trace ID must be positive.",
				nameof(editorCallsiteSession));
		return (GetInner() as IEditorSequencePlaybackTransport
			?? throw new NotSupportedException(
					"The playback transport does not support editor Sequence tracing."))
			.PlayEditorSequenceAsync(document, sequenceId, editorCallsiteSession);
	}

	/// <summary>Never create an audio backend solely to stop visual
	/// tracing. Forward only if the lazy transport is already active.</summary>
	public bool DeactivateEditorCallsiteTrace(long session)
	{
		lock (_gate)
		{
			ThrowIfDisposed();
			return (_inner as IEditorCallsiteTraceLifecycleTransport)
				?.DeactivateEditorCallsiteTrace(session) == true;
		}
	}

	public Task PlayEditorPatternAsync(
		SongDocument document, ObjectId patternId, long editorCallsiteSession)
	{
		if (editorCallsiteSession <= 0)
			throw new ArgumentException("Editor trace ID must be positive.",
				nameof(editorCallsiteSession));
		return (GetInner() as IEditorPatternPlaybackTransport
			?? throw new NotSupportedException(
				"The playback transport does not support editor Pattern tracing."))
			.PlayEditorPatternAsync(document, patternId, editorCallsiteSession);
	}

	public Task PlayPatternAsync(
		SongDocument document,
		ObjectId patternId,
		int startRow = 0,
		bool repeat = false)
		=> GetInner().PlayPatternAsync(
			document,
			patternId,
			startRow,
			repeat);

	public Task AuditionPatternRowAsync(SongDocument document, ObjectId patternId, int row,
		ObjectId? sequenceId = null, int? sequenceEntryIndex = null,
		long? inputTimestamp = null, int? selectedChannel = null,
		DataPatternDefinition.CapturedRow? capture = null)
		=> (GetInner() as IManualPatternPlaybackTransport
			?? throw new NotSupportedException("The playback transport does not support manual Pattern audition."))
			.AuditionPatternRowAsync(document, patternId, row, sequenceId,
				sequenceEntryIndex, inputTimestamp, selectedChannel, capture);

	public Task SendPatternHoldEventAsync(SongDocument document, ObjectId patternId, int row,
		ObjectId? sequenceId, int? sequenceEntryIndex, LivePlaybackEvent evt)
	{
		if (evt.AdmissionCancellation.IsCancellationRequested) return Task.CompletedTask;
		foreach (var command in evt.Commands)
			if (command is StartNoteCommand or StartDirectPreviewCommand or StartSamplePreviewCommand)
				return (GetInner() as IManualPatternPlaybackTransport
					?? throw new NotSupportedException("Independent Pattern Hold is unavailable."))
					.SendPatternHoldEventAsync(document, patternId, row, sequenceId, sequenceEntryIndex, evt);
		return (Volatile.Read(ref _inner) as IManualPatternPlaybackTransport)
			?.SendPatternHoldEventAsync(document, patternId, row, sequenceId, sequenceEntryIndex, evt)
			?? Task.CompletedTask;
	}

	public bool TryReadManualChannelVolume(SongDocument document, ObjectId patternId,
		ObjectId? sequenceId, int channel, out double volume)
	{
		// Observation must not initialize the audio device.
		if (Volatile.Read(ref _inner) is IManualPatternPlaybackTransport manual)
			return manual.TryReadManualChannelVolume(document, patternId, sequenceId, channel, out volume);
		volume = 1.0;
		return false;
	}

	public bool TryReadManualChannelSource(SongDocument document, ObjectId patternId,
		ObjectId? sequenceId, int channel, out ObjectId source)
	{
		if (Volatile.Read(ref _inner) is IManualPatternPlaybackTransport manual)
			return manual.TryReadManualChannelSource(document, patternId, sequenceId, channel, out source);
		source = ObjectId.None;
		return false;
	}

	public Task<RecordingHeadHandle?> StartRecordingAsync(SongDocument document, ObjectId patternId, int row,
		ObjectId? sequenceId = null, int? sequenceEntryIndex = null,
		RecordingTraversal traversal = RecordingTraversal.PatternRepeat, bool backingAudible = true)
		=> (GetInner() as IRecordingHeadTransport
			?? throw new NotSupportedException("Recording head is unavailable."))
			.StartRecordingAsync(document, patternId, row, sequenceId, sequenceEntryIndex, traversal, backingAudible);

	private IRecordingHeadTransport? RecordingInner => Volatile.Read(ref _inner) as IRecordingHeadTransport;

	public Task<RecordingPause?> PauseRecordingAsync(RecordingHeadHandle handle)
		=> RecordingInner?.PauseRecordingAsync(handle) ?? Task.FromResult<RecordingPause?>(null);

	public Task<RecordingPause?> PauseOrdinaryAsync(SongDocument document, ObjectId patternId,
		ObjectId? sequenceId = null, int? sequenceEntryIndex = null)
		=> RecordingInner?.PauseOrdinaryAsync(document, patternId, sequenceId, sequenceEntryIndex)
			?? Task.FromResult<RecordingPause?>(null);

	public Task<bool> DisarmRecordingAsync(RecordingHeadHandle handle, RecordingTraversal traversal,
		ObjectId? arrangement = null, bool standaloneCurrentPattern = false, int? occurrence = null)
		=> RecordingInner?.DisarmRecordingAsync(handle, traversal, arrangement, standaloneCurrentPattern, occurrence)
			?? Task.FromResult(false);

	public Task InvalidateRecordingAsync(RecordingHeadHandle handle)
		=> RecordingInner?.InvalidateRecordingAsync(handle) ?? Task.CompletedTask;

	public Task<bool> SetRecordingBackingAudibleAsync(RecordingHeadHandle handle, bool audible)
		=> RecordingInner?.SetRecordingBackingAudibleAsync(handle, audible) ?? Task.FromResult(false);

	public Task<bool> SetRecordingTraversalAsync(RecordingHeadHandle handle, RecordingTraversal traversal)
		=> RecordingInner?.SetRecordingTraversalAsync(handle, traversal) ?? Task.FromResult(false);

	public Task<bool> RequestRecordingJumpAsync(RecordingHeadHandle handle, ObjectId patternId, int row,
		int? sequenceEntryIndex = null)
		=> RecordingInner?.RequestRecordingJumpAsync(handle, patternId, row, sequenceEntryIndex)
			?? Task.FromResult(false);

	public Task<RecordingRevisionPublication> PublishRecordingRevisionAsync(RecordingHeadHandle handle, SongDocument document)
		=> RecordingInner?.PublishRecordingRevisionAsync(handle, document) ?? Task.FromResult(RecordingRevisionPublication.Stale);

	public RecordingHeadSnapshot GetRecordingHeadSnapshot(RecordingHeadHandle handle)
		=> RecordingInner?.GetRecordingHeadSnapshot(handle) ?? default;

	public RecordingPresentationVisit LookupRecordingPosition(RecordingHeadHandle handle, long timestamp)
		=> RecordingInner?.LookupRecordingPosition(handle, timestamp) ?? default;

	public RecordingPresentationVisit GetLatestRecordingPosition(RecordingHeadHandle handle)
		=> RecordingInner?.GetLatestRecordingPosition(handle) ?? default;

	public RootRowVisit? GetNaturalRecordingPredecessor(RecordingHeadHandle handle, RootRowVisit destination)
		=> RecordingInner?.GetNaturalRecordingPredecessor(handle, destination);

	public RecordingTarget LookupRecordingTarget(RecordingHeadHandle handle, long ingressTimestamp)
		=> RecordingInner?.LookupRecordingTarget(handle, ingressTimestamp)
			?? new(RecordingTargetAvailability.Unavailable, handle.Generation, null, false, false);

	public RecordingTargetDecision AdmitRecordingTarget(RecordingHeadHandle handle, long ingressTimestamp)
		=> RecordingInner?.AdmitRecordingTarget(handle, ingressTimestamp) ?? new(handle, ingressTimestamp);

	public RecordingPerformedNote? StartPerformedRecordingNote(RecordingTargetDecision decision,
		int channel, StartNoteCommand start, bool selectSource = true, bool enableBend = false)
		=> RecordingInner?.StartPerformedRecordingNote(decision, channel, start, selectSource, enableBend);

	public bool PerformRecordingLifecycle(RecordingTargetDecision decision, int channel, NoteDisplacementAction action)
		=> RecordingInner?.PerformRecordingLifecycle(decision, channel, action) == true;

	public Task PlayAdHocAsync(
		SongDocument document,
		NoteSchedule schedule)
		=> GetInner().PlayAdHocAsync(
			document,
			schedule);

	public Task SendLiveEventAsync(
		SongDocument document,
		ChannelTarget target,
		IReadOnlyList<NoteCommand> commands)
		=> GetInner().SendLiveEventAsync(
			document,
			target,
			commands);

	public Task SendLiveEventAsync(SongDocument document, ChannelTarget target,
		IReadOnlyList<NoteCommand> commands, long inputTimestamp)
		=> GetInner().SendLiveEventAsync(document, target, commands, inputTimestamp);

	public Task SendLiveEventAsync(SongDocument document, LivePlaybackEvent evt)
        => evt.AdmissionCancellation.IsCancellationRequested ? Task.CompletedTask : GetInner().SendLiveEventAsync(document, evt);

    public Task PublishSynthEditAsync(SongDocument document, ObjectId sourceId)
	{
		lock (_gate)
		{
			ThrowIfDisposed();
			return (_inner as ILiveSynthEditTransport)?.PublishSynthEditAsync(
				document, sourceId) ?? Task.CompletedTask;
		}
	}

	/// <summary>Never instantiate the inner audio transport solely to
	/// publish a shared Envelope/Filter authoring edit. If an audition is
	/// already running, forward it through the inner command gate.</summary>
	public Task PublishSharedObjectEditAsync(SongDocument document, ObjectId objectId)
	{
		lock (_gate)
		{
			ThrowIfDisposed();
			return (_inner as ILiveSynthEditTransport)?.PublishSharedObjectEditAsync(
				document, objectId) ?? Task.CompletedTask;
		}
	}

	public Task StopAsync()
	{
		lock (_gate)
		{
			ThrowIfDisposed();
			return _inner?.StopAsync()
				?? Task.CompletedTask;
		}
	}

	public void Dispose()
	{
		ISongPlaybackTransport? inner;
		lock (_gate)
		{
			if (_disposed)
				return;

			_disposed = true;
			inner = _inner;
			_inner = null;
		}

		try { inner?.Dispose(); }
		finally
		{
			if (inner is IAudioOutputActivity activity)
				activity.IsActiveChanged -= OnInnerActivityChanged;
			RefreshActivity();
		}
		GC.SuppressFinalize(this);
	}

	private ISongPlaybackTransport GetInner()
	{
		lock (_gate)
		{
			ThrowIfDisposed();
			if (_inner is null)
			{
				_inner =
					_factory()
						?? throw new InvalidOperationException(
							"The playback transport factory returned null.");
				if (_inner is IAudioOutputActivity activity)
				{
					activity.IsActiveChanged += OnInnerActivityChanged;
					RefreshActivity();
				}
				if (_inner is IPlaybackPositionTransport positions
					&& _positionChanged is not null)
				{
					positions.PlaybackPositionChanged +=
						_positionChanged;
				}
				if (_inner is IPlaybackPositionTransport presentation
					&& _presentationInvalidated is not null)
					presentation.PlaybackPresentationInvalidated += _presentationInvalidated;
				if (_inner is IPlaybackRuntimeDiagnosticsTransport diagnostics
					&& _runtimeDiagnostics is not null)
					diagnostics.RuntimeDiagnostics += _runtimeDiagnostics;
				if (_inner is IPlaybackAudioHealthTransport health
					&& _audioHealthChanged is not null)
					health.AudioHealthChanged += _audioHealthChanged;
				if (_inner is IPlaybackSnapshotTransport snapshot
					&& _playbackSnapshotChanged is not null)
					snapshot.PlaybackSnapshotChanged += _playbackSnapshotChanged;
			}
			return _inner;
		}
	}

	private void ThrowIfDisposed()
	{
		if (_disposed)
			throw new ObjectDisposedException(nameof(LazySongPlaybackTransport));
	}
}

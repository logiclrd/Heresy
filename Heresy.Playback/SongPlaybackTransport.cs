using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Heresy.Core.Envelopes;
using Heresy.Core.Filters;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Instruments;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Samples;
using Heresy.Core.Sequencing;
using Heresy.Render.Realtime;

using ManualCatalog = Heresy.Core.Objects.SongRevision<
	Heresy.Core.Patterns.DataPatternDefinition.FrozenContent,
	Heresy.Core.Objects.ManualSongRevisionBase>;

namespace Heresy.Playback;

public interface ISongPlaybackTransport
	: IDisposable
{
	Task PlaySongAsync(
		SongDocument document);

	// Older/test transports can retain their explicit restart semantics;
	// querying continuation must never open a lazy audio backend.
	Task<bool> TryContinueSongAsync(SongDocument document) => Task.FromResult(false);
	Task RestartSongAsync(SongDocument document) => PlaySongAsync(document);

	/// <summary>Observe automatic root row scheduling, not audio activity
	/// or the compatibility of the currently displayed editor. No audio
	/// activation or producer command is needed to read this state.</summary>
	bool IsSchedulingAutomaticRows => false;


	Task PlaySequenceAsync(
		SongDocument document,
		ObjectId sequenceId,
		SequencePlaybackPosition? startPosition = null);

	Task PlayPatternAsync(
		SongDocument document,
		ObjectId patternId,
		int startRow = 0,
		bool repeat = false);

	Task PlayAdHocAsync(
		SongDocument document,
		NoteSchedule schedule);

	Task SendLiveEventAsync(
		SongDocument document,
		ChannelTarget target,
		IReadOnlyList<NoteCommand> commands);

	// Existing transport implementations need not implement timed input.
	Task SendLiveEventAsync(SongDocument document, ChannelTarget target,
		IReadOnlyList<NoteCommand> commands, long inputTimestamp)
		=> SendLiveEventAsync(document, target, commands);

    Task SendLiveEventAsync(SongDocument document, LivePlaybackEvent evt)
        => evt.AdmissionCancellation.IsCancellationRequested ? Task.CompletedTask
            : evt.InputTimestamp is long timestamp
                ? SendLiveEventAsync(document, evt.Target, evt.Commands, timestamp)
                : SendLiveEventAsync(document, evt.Target, evt.Commands);

	Task StopAsync();
}

/// <summary>Explicit manual Data Pattern row delivery. Sequence identity
/// and occurrence distinguish repeated appearances of the same Pattern.
/// A real gesture timestamp preserves input spacing across cold preparation.
/// A null selected channel means all channels; a selected channel retains
/// its complete cell, including effects, without replacing the session.</summary>
public interface IManualPatternPlaybackTransport
{
	Task AuditionPatternRowAsync(SongDocument document, ObjectId patternId, int row,
		ObjectId? sequenceId = null, int? sequenceEntryIndex = null,
		long? inputTimestamp = null, int? selectedChannel = null,
		DataPatternDefinition.CapturedRow? capture = null);

	/// <summary>Send an independently held preview to the manual context.
	/// Onset captures its revision synchronously; non-onset controls do not
	/// inspect the row, prepare audio, or replace a session.</summary>
	Task SendPatternHoldEventAsync(SongDocument document, ObjectId patternId, int row,
		ObjectId? sequenceId, int? sequenceEntryIndex, LivePlaybackEvent evt)
		=> throw new NotSupportedException("Independent Pattern Hold is not supported by this transport.");

	/// <summary>Read the most recently rendered note Volume, if there is a
	/// compatible live manual session for this editor's root. An absent
	/// session/channel has the renderer's normal initial value (unity).
	/// No request, wait, lookback or authoring-state inspection is required.</summary>
	bool TryReadManualChannelVolume(SongDocument document, ObjectId patternId,
		ObjectId? sequenceId, int channel, out double volume)
	{
		volume = 1.0;
		return false;
	}
	bool TryReadManualChannelSource(SongDocument document, ObjectId patternId,
		ObjectId? sequenceId, int channel, out ObjectId source)
	{
		source = ObjectId.None;
		return false;
	}

}

/// <summary>Explicit opt-in for an editor-F6 Script Sequence trace.
	/// Normal ISongPlaybackTransport requests keep their current behavior.</summary>
public interface IEditorSequencePlaybackTransport
{
	Task PlayEditorSequenceAsync(SongDocument document,
		ObjectId sequenceId, long editorCallsiteSession);
}

/// <summary>Independent opt-in F6 tracing for a Script Pattern audition.</summary>
public interface IEditorPatternPlaybackTransport
{
	Task PlayEditorPatternAsync(SongDocument document,
		ObjectId patternId, long editorCallsiteSession);
}

/// <summary>Optional one-way control for an editor-F6 audition whose
/// originating editor has left the visible document view. The audio
/// continues normally; only source-call provenance is deactivated.</summary>
public interface IEditorCallsiteTraceLifecycleTransport
{
	bool DeactivateEditorCallsiteTrace(long session);
}

/// <summary>Optional committed Synth editor update. No playback session is
/// created if no audition is already active.</summary>
public interface ILiveSynthEditTransport
{
	Task PublishSynthEditAsync(SongDocument document, ObjectId sourceId);

	/// <summary>Publish all Synths referencing a successfully edited shared
	/// Envelope/Filter, then their transitive Synth Source parents.</summary>
	Task PublishSharedObjectEditAsync(SongDocument document, ObjectId objectId);
}

public interface IPlaybackPositionTransport
{
	event EventHandler<PlaybackPositionChangedEventArgs>? PlaybackPositionChanged;

	PlaybackPatternPosition? CurrentPlaybackPosition { get; }

	// Visual invalidation includes lifetime/trace changes even when the
	// position is equal or null. No UI subscriber should consume historical
	// EventArgs.Position. Snapshot notifications retain their own semantics.
	// If a transport has no separate IPlaybackSnapshotTransport notification,
	// it must invalidate here whenever its coherent snapshot changes.
	event EventHandler? PlaybackPresentationInvalidated;
	PlaybackPresentationState CurrentPlaybackPresentation { get; }
}

/// <summary>Optional exact identity for an explicit cursor-start request.
/// A host without this capability still plays F7, but cannot grant its
/// provenance-dependent initial Follow exception.</summary>
public interface IPlaybackCursorStartTransport
{
	Task PlayFromCursorAsync(SongDocument document, PlaybackStartLocation start,
		long cursorStartId);
}

/// <summary>Optional reservation on existing playback only; never creates
/// a device or starts audio merely to protect UI activity.</summary>
public interface IPlaybackBufferReservationTransport
{
	IAudioBufferReservation? ReserveBuffer(int milliseconds);
}

public sealed partial class SongPlaybackTransport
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
	public bool IsActive => _controller.IsActive;

	public bool IsSchedulingAutomaticRows => _sourceFactory is PlaybackRequestAudioSourceFactory factory
		&& _controller.ActiveRequest is { } request
		&& _controller.GetAudioHealth() is { IsActive: true, Fault: null }
		&& factory.IsSchedulingAutomaticRows(request)
		&& ReferenceEquals(request, _controller.ActiveRequest);
	public event EventHandler? IsActiveChanged
	{
		add => _controller.IsActiveChanged += value;
		remove => _controller.IsActiveChanged -= value;
	}

	public IAudioBufferReservation? ReserveBuffer(int milliseconds)
		=> _controller.ReserveBuffer(milliseconds);

	private sealed record PreparationOwner(SongDocument Document, SongDocumentSnapshot Snapshot,
		PlaybackPreparationStatus? Completed = null);
	private PreparationOwner? _preparationOwner;

	public PlaybackPreparationStatus? CurrentPreparation
	{
		get
		{
			var owner = Volatile.Read(ref _preparationOwner);
			var state = (_sourceFactory as IPlaybackPreparationSource)?.CurrentPreparation;
			return owner is not null && state is not null
				&& ReferenceEquals(owner.Snapshot, state.Snapshot)
				&& ReferenceEquals(owner, Volatile.Read(ref _preparationOwner))
				? new(owner.Document, state) : null;
		}
	}

	public PlaybackPreparationStatus? CompletedPreparation
		=> Volatile.Read(ref _preparationOwner)?.Completed;

	private void InvalidatePreparation() => Volatile.Write(ref _preparationOwner, null);

	private async Task PrepareAsync(SongDocument document, SongDocumentSnapshot snapshot,
		Func<Task> prepare)
	{
		PreparationOwner owner = new(document, snapshot);
		Volatile.Write(ref _preparationOwner, owner);
		PreparationOwner? terminal = null;
		try
		{
			await prepare().ConfigureAwait(false);
			var completed = (_sourceFactory as IPlaybackPreparationSource)?.CompletedPreparation;
			if (completed is not null && ReferenceEquals(completed.Snapshot, snapshot))
				terminal = owner with { Completed = new(document, completed) };
		}
		finally { Interlocked.CompareExchange(ref _preparationOwner, terminal, owner); }
	}
	private readonly BackgroundPlaybackController _controller;
	private readonly IBackgroundPlaybackSourceFactory _sourceFactory;
	private readonly SemaphoreSlim _commandGate = new(1, 1);
	// No cancellation registrations or WaitHandles: the producer only
	// reads the token. Retired epochs can be collected with their events.
	private CancellationTokenSource _liveInputEpoch = new();

	private void InvalidateLiveInput()
		=> Interlocked.Exchange(ref _liveInputEpoch, new CancellationTokenSource()).Cancel();
	private readonly object _positionGate = new();
	private readonly Stopwatch _positionStopwatch = new();
	private TimeSpan _positionOffset;
	private PlaybackSnapshotInfo _currentPlaybackSnapshot = new(0, null, 0);
	private long _lastAudioSessionId = -1;
	private long _lastAudioUnderruns;
	private Exception? _lastAudioFault;
	private readonly Timer _positionTimer;

	private PlaybackPositionTimeline? _positionTimeline;
	private PlaybackRequest? _diagnosticRequest;
	private PlaybackPatternPosition? _currentPlaybackPosition;
	private long _positionTimelineId, _positionVersion, _positionTimestamp;
	private long? _cursorStartId;
	// Captured with the installed timeline. A replacement owner can be
	// published before StopPositionTracking gets the position gate.
	private AutomaticOwner? _positionAutomaticOwner;
	// Owned by the serialized command gate. The linked input token
	// also observes Stop/explicit playback invalidation before the gate
	// becomes available, including during cold source preparation.
	private sealed class ManualAuditionOwner(SongDocument document,
		PlaybackRequest request, CancellationTokenSource input)
	{
		public SongDocument Document { get; } = document;
		public PlaybackRequest Request { get; } = request;
		public CancellationTokenSource Input { get; } = input;
		public ManualCatalog? InitialRevision { get; } = request.AutomaticRevision
			?? (request as ManualPatternPlaybackRequest)?.InitialGesture?.Revision;
		public ObjectId PatternId = (request as ManualPatternPlaybackRequest)?.PatternId ?? ObjectId.None;
		public ObjectId? SequenceId = (request as ManualPatternPlaybackRequest)?.SequenceId;
		public bool IndependentHold { get; } = request.AutomaticRevision is not null
			|| request is ManualPatternPlaybackRequest { IndependentHold: true };
		public volatile bool ManualAvailable = true;
		public PreparedManualSongRevision? LastPrepared { get; set; }
		public long ContextId { get; } = Interlocked.Increment(ref _nextRecordingContext);
		public RecordingAdmission? Recording;
	}
	private ManualAuditionOwner? _manualAudition;

	private void ResetManualAudition()
	{
		ResetAutomaticOwner();
		if (_manualAudition is not { } owner)
			return;
		Volatile.Write(ref _manualAudition, null);
		owner.Input.Cancel();
		owner.Input.Dispose();
	}

	private bool _liveAuditionActive;
	private SongDocument? _liveAuditionDocument;
	private uint _liveAuditionAudioRevision;
	private uint _liveAuditionPreparationRevision;
	// Do not advance the session's frozen base revision for a partial
	// Synth publication: other direct Sounds still use that snapshot.
	private readonly Dictionary<ObjectId, uint> _preparedSynthRevisions = [];

	public SongPlaybackTransport(
		IAudioOutputBackend backend,
		IBackgroundPlaybackSourceFactory sourceFactory)
	{
		_sourceFactory =
			sourceFactory
				?? throw new ArgumentNullException(nameof(sourceFactory));
		_controller =
			new BackgroundPlaybackController(
				backend
					?? throw new ArgumentNullException(nameof(backend)),
				_sourceFactory);
		_positionTimer =
			new Timer(
				_ =>
				{
					PollPlaybackPosition();
					PollRuntimeDiagnostics();
					PollAudioHealth();
					PollOlderAudioVoices();
					PollNaturalCompletion();
				},
				null,
				Timeout.Infinite,
				Timeout.Infinite);
	}

	public event EventHandler<PlaybackPositionChangedEventArgs>?
		PlaybackPositionChanged;
	public event EventHandler? PlaybackPresentationInvalidated;

	public PlaybackPresentationState CurrentPlaybackPresentation
	{
		get
		{
			lock (_positionGate)
				return new(_currentPlaybackSnapshot, _currentPlaybackPosition,
					_positionTimelineId, _cursorStartId,
					_positionTimeline is { EditorCallsiteTracingEnabled: true } timeline
						? timeline.EditorCallsiteSession : null,
					_positionVersion, _positionTimestamp);
		}
	}
	public event EventHandler<PlaybackRuntimeDiagnosticsEventArgs>?
		RuntimeDiagnostics;

	public event EventHandler<PlaybackAudioHealthChangedEventArgs>?
		AudioHealthChanged;
	public event EventHandler<PlaybackSnapshotChangedEventArgs>?
		PlaybackSnapshotChanged;

	public PlaybackSnapshotInfo CurrentPlaybackSnapshot
	{
		get
		{
			lock (_positionGate)
				return _currentPlaybackSnapshot;
		}
	}

	public PlaybackPatternPosition? CurrentPlaybackPosition
	{
		get
		{
			lock (_positionGate)
				return _currentPlaybackPosition;
		}
	}

	/// <summary>One-way, session-matched trace deactivation when
	/// the owning Script editor is replaced. Never stops musical playback.</summary>
	public bool DeactivateEditorCallsiteTrace(long session)
	{
		lock (_positionGate)
		{
			if (_positionTimeline?.DisableEditorCallsiteTracing(session) != true)
				return false;
			InvalidatePresentationLocked();
			return true;
		}
	}

	public async Task PlaySongAsync(SongDocument document)
	{
		var intentEpoch = Volatile.Read(ref _liveInputEpoch);
		if (!await TryContinueSongAsync(document).ConfigureAwait(false)
			&& !intentEpoch.IsCancellationRequested)
			await RestartSongAsync(document).ConfigureAwait(false);
	}

	public Task RestartSongAsync(
		SongDocument document)
	{
		ArgumentNullException.ThrowIfNull(document);
		if (document.RootSequenceId.IsNone)
		{
			throw new InvalidOperationException(
				"The song does not have a root sequence.");
		}

		return PlaySequenceAsync(
			document,
			document.RootSequenceId);
	}

	public Task PlaySequenceAsync(
		SongDocument document,
		ObjectId sequenceId,
		SequencePlaybackPosition? startPosition = null)
	{
		var request = SequencePlaybackRequest.Create(document, sequenceId, startPosition);
		return PlayRequestAsync(request, document);
	}

	public Task PlayEditorSequenceAsync(
		SongDocument document,
		ObjectId sequenceId,
		long editorCallsiteSession)
	{
		if (editorCallsiteSession <= 0)
			throw new ArgumentException("Editor trace ID must be positive.",
				nameof(editorCallsiteSession));
		var request = SequencePlaybackRequest.Create(document, sequenceId) with
		{
			EditorCallsiteSession = editorCallsiteSession,
		};
		return PlayRequestAsync(request, document);
	}

	public Task PlayEditorPatternAsync(
		SongDocument document, ObjectId patternId, long editorCallsiteSession)
	{
		if (editorCallsiteSession <= 0)
			throw new ArgumentException("Editor trace ID must be positive.",
				nameof(editorCallsiteSession));
		var request = PatternPlaybackRequest.Create(document, patternId,
			startRow: 0, repeat: true) with
		{
			EditorCallsiteSession = editorCallsiteSession,
		};
		return PlayRequestAsync(request, document);
	}

	public Task PlayPatternAsync(
		SongDocument document,
		ObjectId patternId,
		int startRow = 0,
		bool repeat = false)
	{
		var request = PatternPlaybackRequest.Create(document, patternId, startRow, repeat);
		return PlayRequestAsync(request, document);
	}

	public Task PlayFromCursorAsync(SongDocument document, PlaybackStartLocation start,
		long cursorStartId)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cursorStartId);
		PlaybackRequest request = start switch
		{
			SequencePlaybackStartLocation sequence => SequencePlaybackRequest.Create(
				document, sequence.SequenceId, new SequencePlaybackPosition(sequence.Order, sequence.Row)),
			PatternPlaybackStartLocation pattern => PatternPlaybackRequest.Create(
				document, pattern.PatternId, pattern.Row, repeat: false),
			_ => throw new ArgumentException("Unsupported cursor start.", nameof(start)),
		};
		return PlayRequestAsync(request, document, cursorStartId);
	}

	public Task PlayAdHocAsync(
		SongDocument document,
		NoteSchedule schedule)
	{
		var request = AdHocPlaybackRequest.Create(document, schedule);
		return PlayRequestAsync(request, document);
	}

	public bool TryReadManualChannelVolume(SongDocument document, ObjectId patternId,
		ObjectId? sequenceId, int channel, out double volume)
	{
		var owner = Volatile.Read(ref _manualAudition);
		if (owner is { ManualAvailable: true } && ReferenceEquals(owner.Document, document)
			&& owner.SequenceId == sequenceId
			&& (sequenceId.HasValue || owner.PatternId == patternId)
			&& !owner.Input.IsCancellationRequested
			&& _sourceFactory is PlaybackRequestAudioSourceFactory factory
			&& factory.TryReadManualChannelVolume(owner.Request, channel, out volume)
			&& ReferenceEquals(owner, Volatile.Read(ref _manualAudition))
			&& !owner.Input.IsCancellationRequested)
			return true;
		return TryReadOrdinaryChannel(document, patternId, sequenceId, channel, out volume, out _);
	}

	public bool TryReadManualChannelSource(SongDocument document, ObjectId patternId,
		ObjectId? sequenceId, int channel, out ObjectId source)
	{
		var owner = Volatile.Read(ref _manualAudition);
		if (owner is { ManualAvailable: true } && ReferenceEquals(owner.Document, document)
			&& owner.SequenceId == sequenceId
			&& (sequenceId.HasValue || owner.PatternId == patternId)
			&& !owner.Input.IsCancellationRequested
			&& _sourceFactory is PlaybackRequestAudioSourceFactory factory
			&& factory.TryReadManualChannelSource(owner.Request, channel, out source)
			&& ReferenceEquals(owner, Volatile.Read(ref _manualAudition))
			&& !owner.Input.IsCancellationRequested)
			return true;
		return TryReadOrdinaryChannel(document, patternId, sequenceId, channel, out _, out source);
	}

	/// <summary>Keep one snapshot and musical source for arbitrary
	/// authored row deliveries within one direct Pattern or Data Sequence.
	/// Navigation, including occurrence changes and repeats, selects input.
	/// Pattern edits change captured input, not preparation compatibility.
	/// A different editor source or preparation revision establishes a fresh
	/// context. No automatic playback-follow is started.</summary>
	public Task AuditionPatternRowAsync(SongDocument document, ObjectId patternId, int row,
		ObjectId? sequenceId = null, int? sequenceEntryIndex = null,
		long? inputTimestamp = null, int? selectedChannel = null,
		DataPatternDefinition.CapturedRow? capture = null)
		=> AuditionPatternCoreAsync(document, patternId, row, sequenceId, sequenceEntryIndex,
			inputTimestamp, selectedChannel, capture, null);

	public Task SendPatternHoldEventAsync(SongDocument document, ObjectId patternId, int row,
		ObjectId? sequenceId, int? sequenceEntryIndex, LivePlaybackEvent evt)
	{
		ArgumentNullException.ThrowIfNull(evt);
		if (evt.Target.Kind != ChannelTargetKind.Virtual)
			throw new ArgumentException("Pattern Hold requires an individually owned virtual note.", nameof(evt));
		if (evt.AdmissionCancellation.IsCancellationRequested) return Task.CompletedTask;
		foreach (var command in evt.Commands)
			if (command is StartNoteCommand or StartDirectPreviewCommand or StartSamplePreviewCommand)
				return AuditionPatternCoreAsync(document, patternId, row, sequenceId, sequenceEntryIndex,
					evt.InputTimestamp, null, null, evt);
		return SendPatternHoldControlAsync(document, patternId, sequenceId, evt);
	}

	private async Task SendPatternHoldControlAsync(SongDocument document, ObjectId patternId,
		ObjectId? sequenceId, LivePlaybackEvent evt)
	{
		LiveEventTiming timing = new(evt.InputTimestamp ?? Stopwatch.GetTimestamp(),
			Volatile.Read(ref _liveInputEpoch).Token, evt.InputTimestamp.HasValue, evt.AdmissionCancellation);
		await _commandGate.WaitAsync().ConfigureAwait(false);
		try
		{
			if (!timing.IsCancelled && Volatile.Read(ref _automaticOwner) is { } automatic
				&& ReferenceEquals(automatic.Document, document)
				&& evt.Commands is { Count: 1 } controls && controls[0] is ManualAuthoredNoteControlCommand)
			{
				// Release/bend is exact-token control, not a new editor
				// mapping. Allow release even after structural invalidation.
				using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(automatic.Epoch, evt.AdmissionCancellation);
				await _controller.SendRecordingCommandAsync(automatic.Request,
					new(RecordingHeadCommandKind.OrdinaryAuthoredControl, cancellation.Token)
					{
						Generation = automatic.Generation, AuthoredControl = controls, ControlTarget = evt.Target,
					}).ConfigureAwait(false);
				return;
			}
			if (!timing.IsCancelled && Volatile.Read(ref _automaticOwner) is { } ordinary
				&& ReferenceEquals(ordinary.Document, document))
			{
				// Release/retune addresses only the previously installed
				// independent Hold lane; no latest-row mapping or preparation.
				await _controller.SendPatternHoldAsync(ordinary.Request, evt.Target,
					evt.Commands, timing).ConfigureAwait(false);
				return;
			}
			if (!timing.IsCancelled && _manualAudition is { } active
				&& ReferenceEquals(active.Document, document)
				&& evt.Commands is { Count: 1 } ownedControls && ownedControls[0] is ManualAuthoredNoteControlCommand
				&& _sourceFactory is PlaybackRequestAudioSourceFactory controlFactory
				&& controlFactory.TryGetAutomaticHead(active.Request, out long head, out _))
			{
				await _controller.SendRecordingCommandAsync(active.Request,
					new(RecordingHeadCommandKind.OrdinaryAuthoredControl, active.Input.Token)
					{
						Generation = head, AuthoredControl = ownedControls, ControlTarget = evt.Target,
					}).ConfigureAwait(false);
				return;
			}
			if (!timing.IsCancelled && _manualAudition is { } owner
				&& owner.IndependentHold && !owner.Input.IsCancellationRequested
				&& ReferenceEquals(owner.Document, document)
				&& owner.SequenceId == sequenceId
				&& (sequenceId.HasValue || owner.PatternId == patternId))
				await _controller.SendPatternHoldAsync(owner.Request, evt.Target, evt.Commands, timing)
					.ConfigureAwait(false);
		}
		finally { _commandGate.Release(); }
	}

	private async Task AuditionPatternCoreAsync(SongDocument document, ObjectId patternId, int row,
		ObjectId? sequenceId, int? sequenceEntryIndex, long? inputTimestamp,
		int? selectedChannel, DataPatternDefinition.CapturedRow? capture, LivePlaybackEvent? holdEvent)
	{
		if (holdEvent is null && capture is null && IsSchedulingAutomaticRows)
			return;
		ManualPatternPlaybackRequest.ValidateDelivery(document, patternId, row, selectedChannel,
			sequenceId, sequenceEntryIndex, capture);
		// Capture both row and complete view before the asynchronous gate.
		// The gesture may await cold preparation while any Pattern changes.
		ManualPatternRowCapture gesture = document.CaptureManualPatternRow(patternId, row,
			selectedChannel, sequenceId, sequenceEntryIndex, capture, allowBeforeStartRow: true);
		uint revision = gesture.Revision.Metadata.ManualPreparationRevision;
		CancellationToken epoch = Volatile.Read(ref _liveInputEpoch).Token;
		long timestamp = inputTimestamp ?? Stopwatch.GetTimestamp();
		CancellationToken admission = holdEvent?.AdmissionCancellation ?? gesture.Row.AuthoredAdmissionCancellation;
		bool retainManualOnHoldFailure = false;
		bool retainOrdinaryOnEntryFailure = false;
		await _commandGate.WaitAsync().ConfigureAwait(false);
		try
		{
			if (epoch.IsCancellationRequested || admission.IsCancellationRequested
				|| revision != document.ManualPreparationRevision)
				return;
			// 4/8 explicit stationary delivery must never retire the moving
			// head. Repeat the editor's ingress check under the command gate:
			// an automatic Start may have committed while the gesture waited.
			if (holdEvent is null && capture is null && IsSchedulingAutomaticRows)
				return;
			if (holdEvent is not null && Volatile.Read(ref _automaticOwner) is { } holdOwner)
			{
				retainOrdinaryOnEntryFailure = true;
				await AuditionOrdinaryHoldAsync(holdOwner, document, gesture, holdEvent, timestamp,
					admission).ConfigureAwait(false);
				return;
			}
			if (holdEvent is null && capture is not null
				&& Volatile.Read(ref _automaticOwner) is { } automatic)
			{
				retainOrdinaryOnEntryFailure = true;
				await AuditionOrdinaryEntriesAsync(automatic, document, gesture, admission).ConfigureAwait(false);
				return;
			}
			var health = _controller.GetAudioHealth();
			if (_manualAudition is { ManualAvailable: true } existing
				&& ReferenceEquals(existing.Document, document)
				&& existing.SequenceId == sequenceId
				&& (sequenceId.HasValue || existing.PatternId == patternId)
				&& existing.Request.Snapshot.ManualPreparationRevision == revision
				&& ReferenceEquals(existing.InitialRevision?.Metadata, gesture.Revision.Metadata)
				&& !existing.Input.IsCancellationRequested
				&& (holdEvent is null || existing.IndependentHold)
				&& health.IsActive && health.Fault is null)
			{
				retainManualOnHoldFailure = holdEvent is not null;
				// The command gate preserves gesture order even if a new
				// expression takes time to compile. No producer compilation.
				var prepared = gesture.Revision.GetPreparedResource<PreparedManualSongRevision>();
				if (prepared is null)
				{
					var previous = existing.LastPrepared
						?? existing.InitialRevision.GetPreparedResource<PreparedManualSongRevision>();
					await PrepareAsync(document, existing.Request.Snapshot, async () =>
					{
						prepared = await Task.Run(() => _sourceFactory is PlaybackRequestAudioSourceFactory factory
							? factory.PrepareManualRevision(existing.Request, gesture, previous)
							: PreparedManualSongRevision.Prepare(gesture.Revision, previous))
							.ConfigureAwait(false);
					}).ConfigureAwait(false);
				}
				if (epoch.IsCancellationRequested || existing.Input.IsCancellationRequested
					|| admission.IsCancellationRequested || revision != document.ManualPreparationRevision)
					return;
				existing.LastPrepared = prepared;
				var timing = new LiveEventTiming(timestamp, existing.Input.Token,
					inputTimestamp.HasValue, admission);
				if (holdEvent is null)
				{
					Volatile.Read(ref existing.Recording)?.Close(Stopwatch.GetTimestamp());
					await _controller.SendManualRowAsync(existing.Request, gesture, timing)
						.ConfigureAwait(false);
				}
				else
					await _controller.SendPatternHoldAsync(existing.Request, holdEvent.Target,
						holdEvent.Commands, timing, gesture, holdEvent.PatternEntryChannel).ConfigureAwait(false);
				return;
			}

			ResetManualAudition();
			_liveAuditionActive = false;
			_liveAuditionDocument = null;
			_preparedSynthRevisions.Clear();
			InvalidatePreparation();
			StopPositionTracking();
			var input = CancellationTokenSource.CreateLinkedTokenSource(epoch);
			try
			{
				var request = ManualPatternPlaybackRequest.CreateRevisionAware(gesture,
					new LiveEventTiming(timestamp, input.Token, inputTimestamp.HasValue, admission)) with
				{
					IndependentHold = true,
					DeliverInitialRow = holdEvent is null,
				};
				Volatile.Write(ref _manualAudition, new ManualAuditionOwner(document, request, input));
				await PrepareAsync(document, request.Snapshot,
					() => _controller.PlayAsync(request)).ConfigureAwait(false);
				if (epoch.IsCancellationRequested)
				{
					ResetManualAudition();
					return;
				}
				if (_manualAudition is { } installed)
					installed.LastPrepared = gesture.Revision.GetPreparedResource<PreparedManualSongRevision>();
				if (holdEvent is not null && !admission.IsCancellationRequested
					&& revision == document.ManualPreparationRevision)
					await _controller.SendPatternHoldAsync(request, holdEvent.Target, holdEvent.Commands,
						new LiveEventTiming(timestamp, input.Token, inputTimestamp.HasValue, admission), gesture, holdEvent.PatternEntryChannel)
						.ConfigureAwait(false);
				PublishPlaybackSnapshot(document, request.Snapshot.AudioRevision);
				lock (_positionGate)
					_diagnosticRequest = request;
				_positionTimer.Change(dueTime: 5, period: 20);
				PollAudioHealth();
				PollRuntimeDiagnostics();
			}
			catch
			{
				// If request construction failed the input has not yet
				// acquired an owner. Otherwise reset owns its retirement.
				if (_manualAudition is null)
					input.Dispose();
				throw;
			}
		}
		catch
		{
			if (retainManualOnHoldFailure || retainOrdinaryOnEntryFailure)
				throw; // the independent lane must not retire a healthy manual context
			// A rejected delivery is not necessarily a controller/device
			// fault. Retiring just the request would leave its audio source
			// attached and its queued siblings able to start another session.
			InvalidateLiveInput();
			InvalidatePreparation();
			ResetManualAudition();
			StopPositionTracking();
			try { await _controller.StopAsync().ConfigureAwait(false); }
			catch (Exception cleanupError)
			{
				// Report cleanup failure without replacing the original error.
				Console.Error.WriteLine("Could not retire failed manual audition: " + cleanupError.Message);
			}
			PollAudioHealth();
			PublishPlaybackSnapshot(null, 0);
			throw;
		}
		finally { _commandGate.Release(); }
	}

	public Task SendLiveEventAsync(
		SongDocument document, ChannelTarget target, IReadOnlyList<NoteCommand> commands)
		=> SendLiveEventCoreAsync(document, target, commands, null);

	public Task SendLiveEventAsync(SongDocument document, ChannelTarget target,
		IReadOnlyList<NoteCommand> commands, long inputTimestamp)
		=> SendLiveEventCoreAsync(document, target, commands, inputTimestamp);

	public Task SendLiveEventAsync(SongDocument document, LivePlaybackEvent evt)
        => SendLiveEventCoreAsync(document, evt.Target, evt.Commands, evt.InputTimestamp, evt.AdmissionCancellation);

    private async Task SendLiveEventCoreAsync(
		SongDocument document,
		ChannelTarget target,
		IReadOnlyList<NoteCommand> commands, long? inputTimestamp, CancellationToken admission = default)
	{
		ArgumentNullException.ThrowIfNull(document);
		ArgumentNullException.ThrowIfNull(commands);

		// Only callers with a real gesture timestamp request musical
		// spacing. Explicit/programmatic commands retain immediate semantics
		// but still participate in input epoch cancellation.
		LiveEventTiming timing = new(inputTimestamp ?? Stopwatch.GetTimestamp(),
			Volatile.Read(ref _liveInputEpoch).Token, inputTimestamp.HasValue, admission);
		await _commandGate.WaitAsync().ConfigureAwait(false);
		try
		{
			if (timing.IsCancelled)
				return;
			// Existing-preview controls are no-ops without the matching live
			// session. A stale retune must never start or replace playback.
			if (commands.Count == 1 && (commands[0] is UpdateSamplePreviewCommand
				or ReplaceSamplePreviewPcmCommand or SetExternalPreviewPitchCommand
                || (target.Kind == ChannelTargetKind.Virtual && (commands[0] is NoteOffCommand or NoteCutCommand)))
                && (!_liveAuditionActive || !ReferenceEquals(_liveAuditionDocument, document)))
				return;
			ResetManualAudition();
			StopPositionTracking(keepAudioMonitoring: true);
			await EnsureLiveAuditionCoreAsync(document, commands)
				.ConfigureAwait(false);
			if (timing.IsCancelled)
				return;
			await _controller.SendLiveEventAsync(
					target,
					commands, timing)
				.ConfigureAwait(false);
		}
		catch
		{
			_liveAuditionActive = false;
			_liveAuditionDocument = null;
			_preparedSynthRevisions.Clear();
			throw;
		}
		finally
		{
			_commandGate.Release();
		}
	}

	/// <summary>Prepare and publish a committed Synth edit without waiting
	/// for a new NoteOn, including its transitive Synth Source parents.</summary>
	public Task PublishSynthEditAsync(SongDocument document, ObjectId sourceId)
		=> PublishAffectedSynthEditsAsync(document, sourceId);

	/// <summary>Notify every Synth that references this shared Envelope or
	/// Filter. No playback is opened if no live audition is active.</summary>
	public Task PublishSharedObjectEditAsync(SongDocument document, ObjectId objectId)
	{
		ArgumentNullException.ThrowIfNull(document);
		if (!document.TryGet(objectId, out SongObject? shared)
			|| shared is not (EnvelopeDefinition or FilterDefinition))
			return Task.CompletedTask;
		return PublishAffectedSynthEditsAsync(document, objectId);
	}

	private async Task PublishAffectedSynthEditsAsync(
		SongDocument document, ObjectId sourceId)
	{
		ArgumentNullException.ThrowIfNull(document);
		if (sourceId.IsNone)
			throw new ArgumentOutOfRangeException(nameof(sourceId));
		await _commandGate.WaitAsync().ConfigureAwait(false);
		try
		{
			if (!_liveAuditionActive
				|| !ReferenceEquals(_liveAuditionDocument, document)
				|| !_controller.SupportsLiveSynthPublication)
				return;
			// A changed Synth, shared Filter or shared Envelope can affect
			// several Synth definitions. Resolve all direct dependencies plus
			// transitive Source parents from one detached revision, then publish
			// them in child-before-parent order through the ordered live queue.
			IReadOnlyList<ObjectId> affected =
				GetDependentSynths(document, sourceId);
			SongDocumentSnapshot? snapshot = null;
			foreach (ObjectId affectedId in affected)
			{
				if (_preparedSynthRevisions.TryGetValue(affectedId,
					out uint revision)
					&& revision == document.AudioRevision)
					continue;
				if (snapshot is null)
				{
					snapshot = SongDocumentSnapshot.Create(document);
				}
				var preparedSnapshot = snapshot;
				await PrepareAsync(document, preparedSnapshot,
					() => _controller.PublishLiveSynthParametersAsync(preparedSnapshot, affectedId))
					.ConfigureAwait(false);
				_preparedSynthRevisions[affectedId] = snapshot.AudioRevision;
			}
		}
		finally
		{
			_commandGate.Release();
		}
	}

	/// <summary>Follow reverse Source, shared Envelope and Filter edges
	/// through Synths and *both* Instrument kinds. Instruments are
	/// intermediate dependents, not publishable Synth definitions; every
	/// declared tone is inspected, including ones not selected by the
	/// current held note. Only Synths actually reachable from the edit
	/// are published. All graph discovery and ordering is on the command
	/// thread, never on PCM.</summary>
	private static IReadOnlyList<ObjectId> GetDependentSynths(
		SongDocument document, ObjectId changedSourceId)
	{
		List<ObjectId> discoveredSynths = [];
		List<ObjectId> frontier = [changedSourceId];
		HashSet<ObjectId> reached = [changedSourceId];
		if (document.TryGet(changedSourceId, out SongObject? changed)
			&& changed is FmSynthDefinition)
			discoveredSynths.Add(changedSourceId);

		for (int i = 0; i < frontier.Count; i++)
		{
			ObjectId affected = frontier[i];
			foreach (SongObject candidate in document.Objects.Values)
			{
				if (reached.Contains(candidate.Id))
					continue;
				bool dependsOnAffected = candidate switch
				{
					FmSynthDefinition synth => SynthReferences(synth, affected),
					InstrumentDefinition instrument =>
						ToneReferences(instrument.ToneSpecifications, affected),
					ScriptInstrumentDefinition instrument =>
						ToneReferences(instrument.ToneSpecifications, affected),
					_ => false,
				};
				if (!dependsOnAffected)
					continue;
				reached.Add(candidate.Id);
				frontier.Add(candidate.Id);
				if (candidate is FmSynthDefinition)
					discoveredSynths.Add(candidate.Id);
			}
		}

		// The same parent Synth may refer directly to the edited object
		// AND indirectly through a nested Instrument/Synth. Discovery
		// order alone would then publish that parent before its child.
		// Walk only reached Source dependencies before emitting each Synth,
		// so a parent's frozen replacement always follows any affected
		// child revision it may resolve. Never publish Instruments.
		List<ObjectId> ordered = [];
		HashSet<ObjectId> inspected = [];
		foreach (ObjectId synthId in discoveredSynths)
			AppendDependenciesFirst(synthId);
		return ordered;

		void AppendDependenciesFirst(ObjectId id)
		{
			if (!reached.Contains(id) || !inspected.Add(id)
				|| !document.TryGet(id, out SongObject? obj))
				return;
			switch (obj)
			{
				case FmSynthDefinition synth:
					foreach (FmSynthNode node in synth.Graph.Nodes)
						if (node is FmSoundSourceNode source)
							AppendDependenciesFirst(source.SourceId);
					ordered.Add(synth.Id);
					break;
				case InstrumentDefinition instrument:
					foreach (ToneSpecification tone in instrument.ToneSpecifications)
						AppendDependenciesFirst(tone.SourceId);
					break;
				case ScriptInstrumentDefinition instrument:
					foreach (ToneSpecification tone in instrument.ToneSpecifications)
						AppendDependenciesFirst(tone.SourceId);
					break;
			}
		}

		static bool SynthReferences(FmSynthDefinition synth, ObjectId affected)
		{
			foreach (FmSynthNode node in synth.Graph.Nodes)
			{
				if (node is FmSoundSourceNode source
						&& source.SourceId == affected
					|| node is FmEnvelopeNode envelope
						&& envelope.EnvelopeId == affected
					|| node is FmFilterNode filter
						&& filter.Configuration?.DefinitionId == affected)
					return true;
			}
			return false;
		}

		static bool ToneReferences(
			IEnumerable<ToneSpecification> tones, ObjectId affected)
		{
			foreach (ToneSpecification tone in tones)
				if (tone.SourceId == affected
					|| tone.VolumeEnvelopeId == affected
					|| tone.PitchEnvelopeId == affected
					|| tone.PanningEnvelopeId == affected
					|| tone.FilterEnvelopeId == affected
					|| tone.FilterConfiguration?.DefinitionId == affected)
					return true;
			return false;
		}
	}

	public async Task StopAsync()
	{
		InvalidateLiveInput();
		InvalidatePreparation();
		await _commandGate.WaitAsync().ConfigureAwait(false);
		try
		{
			ResetManualAudition();
			_liveAuditionActive = false;
			_liveAuditionDocument = null;
			_preparedSynthRevisions.Clear();
			StopPositionTracking();
			await _controller.StopAsync().ConfigureAwait(false);
			PollAudioHealth();
			PublishPlaybackSnapshot(null, 0);
		}
		finally
		{
			_commandGate.Release();
		}
	}

	private async Task PlayRequestAsync(
		PlaybackRequest request,
		SongDocument sourceDocument, long? cursorStartId = null)
	{
		ArgumentNullException.ThrowIfNull(request);
		InvalidateLiveInput();
		InvalidatePreparation();
		var automatic = CaptureAutomaticOwner(ref request, sourceDocument);

		await _commandGate.WaitAsync().ConfigureAwait(false);
		try
		{
			ResetManualAudition();
			Volatile.Write(ref _automaticOwner, automatic);
			_liveAuditionActive = false;
			_liveAuditionDocument = null;
			_preparedSynthRevisions.Clear();
			StopPositionTracking();
			await PrepareAsync(sourceDocument, request.Snapshot,
				() => _controller.PlayAsync(request)).ConfigureAwait(false);
			PublishPlaybackSnapshot(sourceDocument, request.Snapshot.AudioRevision);
			if (automatic is not null)
				automatic.UsesPresentationClock = _controller.HasPresentationClock(request);
			PollAudioHealth();

			lock (_positionGate)
				_diagnosticRequest = request;
			PollRuntimeDiagnostics();

			if (_sourceFactory is IPlaybackPositionTimelineProvider provider
				&& provider.TryTakePlaybackPositionTimeline(
					request,
					out PlaybackPositionTimeline? timeline)
				&& timeline is not null)
			{
				StartPositionTracking(timeline, cursorStartId: cursorStartId);
			}
			else
				_positionTimer.Change(dueTime: 5, period: 20);
			if (automatic is not null) ActivateAutomaticOwner(automatic);
		}
		catch
		{
			ResetAutomaticOwner(request);
			if (automatic is not null) RetireAutomaticOwner(automatic);
			StopPositionTracking();
			PublishPlaybackSnapshot(null, 0);
			throw;
		}
		finally
		{
			_commandGate.Release();
		}
	}

	private async Task EnsureLiveAuditionCoreAsync(
		SongDocument document,
		IReadOnlyList<NoteCommand> commands)
	{
		// Editor-owned prepared Sample starts bypass a stale frozen resolver
		// without refreshing the session or affecting its unrelated voices.
		if (commands.Count == 1 && commands[0] is StartSamplePreviewCommand
			&& _liveAuditionActive && ReferenceEquals(_liveAuditionDocument, document)) return;
		bool newNote = false;
		foreach (NoteCommand command in commands)
		{
			if (command is StartNoteCommand or StartSamplePreviewCommand or StartDirectPreviewCommand)
			{
				newNote = true;
				break;
			}
		}

		// A held note must be released in its existing session even when
		// an edit has changed the document meanwhile. The NEXT note start
		// reconstructs the playback snapshot from the current audio model.
		if (_liveAuditionActive
			&& (!newNote
				|| (ReferenceEquals(_liveAuditionDocument, document)
					&& _liveAuditionAudioRevision == document.AudioRevision)))
		{
			return;
		}

		// Ordinary tracker note entry changes the full song revision but
		// does not change any prepared Sample, Filter, envelope, or script.
		// Reuse the existing frozen direct Sample resolver for plain starts
		// in that case. Do not advance the full frozen snapshot revision:
		// recursive sources still require their current Pattern contents.
		if (_liveAuditionActive
			&& ReferenceEquals(_liveAuditionDocument, document)
			&& _liveAuditionPreparationRevision == document.AuditionPreparationRevision
			&& IsPlainSampleStart(document, commands))
		{
			return;
		}

		// A direct Synth NoteOn can use a newer prepared graph without
		// tearing down the running session. Previously started voices
		// retain their existing ISound/SoundState; new starts resolve through
		// an audio-boundary-published overlay. Other sources still take the
		// established conservative full-session refresh path.
		if (_liveAuditionActive
			&& ReferenceEquals(_liveAuditionDocument, document)
			&& _controller.SupportsLiveSynthPublication
			&& TryGetDirectSynthStarts(document, commands,
				out IReadOnlyList<ObjectId> synthStarts))
		{
			SongDocumentSnapshot? snapshot = null;
			foreach (ObjectId sourceId in synthStarts)
			{
				if (_preparedSynthRevisions.TryGetValue(sourceId,
					out uint publishedRevision)
					&& publishedRevision == document.AudioRevision)
					continue;
				if (snapshot is null)
				{
					snapshot = SongDocumentSnapshot.Create(document);
				}
				var preparedSnapshot = snapshot;
				await PrepareAsync(document, preparedSnapshot,
					() => _controller.PublishLiveSynthAsync(preparedSnapshot, sourceId))
					.ConfigureAwait(false);
				_preparedSynthRevisions[sourceId] = snapshot.AudioRevision;
			}
			return;
		}

		try
		{
			PlaybackRequest request = AdHocPlaybackRequest.Create(
				document, new NoteScheduleBuilder().Freeze(),
				reserveSynthMultiHeadroom: true);
			await PrepareAsync(document, request.Snapshot,
				() => _controller.PlayAsync(request)).ConfigureAwait(false);
			PublishPlaybackSnapshot(document, request.Snapshot.AudioRevision);
			lock (_positionGate)
				_diagnosticRequest = request;
			_positionTimer.Change(dueTime: 5, period: 50);
			PollAudioHealth();
			_liveAuditionActive = true;
			_liveAuditionDocument = document;
			_liveAuditionAudioRevision = request.Snapshot.AudioRevision;
			_liveAuditionPreparationRevision = request.Snapshot.AuditionPreparationRevision;
			_preparedSynthRevisions.Clear();
		}
		catch
		{
			_liveAuditionActive = false;
			_liveAuditionDocument = null;
			_preparedSynthRevisions.Clear();
			PublishPlaybackSnapshot(null, 0);
			throw;
		}
	}

	/// <summary>Conservative fast path for direct Sample starts and their
	/// monophonic entry lifecycle commands. Unknown commands, event Filters,
	/// and nested starts retain the existing full-revision refresh policy.</summary>
	private static bool IsPlainSampleStart(SongDocument document,
		IReadOnlyList<NoteCommand> commands)
	{
		bool found = false;
		foreach (NoteCommand command in commands)
		{
			switch (command is StartDirectPreviewCommand direct ? direct.Start : command)
			{
				case NoteOffCommand:
				case NoteCutCommand:
					break;
				case StartNoteCommand start when !start.Mixdown
					&& start.EventFilterDefinitionId is null
					&& start.EventFilterConfiguration is null
					&& start.ParentOverallChannels is null
					&& start.ParentSourceScopes is null
					&& document.TryGet(start.SourceId, out SongObject? source)
					&& source is SampleDefinition:
					found = true;
					break;
				default:
					return false;
			}
		}
		return found;
	}

	/// <summary>Only allow direct Synth NoteOn updates through the current
	/// proof-of-concept version-aware route. Mixed starts, Instruments and
	/// recursive Pattern/Sequence sources require more preparation semantics
	/// and retain the existing session-refresh behavior.</summary>
	private static bool TryGetDirectSynthStarts(
		SongDocument document,
		IReadOnlyList<NoteCommand> commands,
		out IReadOnlyList<ObjectId> sourceIds)
	{
		List<ObjectId> found = [];
		foreach (NoteCommand command in commands)
		{
			if ((command is StartDirectPreviewCommand direct ? direct.Start : command)
				is not StartNoteCommand start)
				continue;
			if (start.Mixdown
				|| !document.TryGet(start.SourceId, out SongObject? source)
				|| source is not FmSynthDefinition)
			{
				sourceIds = [];
				return false;
			}
			if (!found.Contains(start.SourceId))
				found.Add(start.SourceId);
		}
		sourceIds = found;
		return found.Count > 0;
	}

	/// <summary>Publish the revision frozen by the successful request,
	/// not the author's potentially changed revision after compilation.</summary>
	private void PublishPlaybackSnapshot(
		SongDocument? document,
		uint audioRevision)
	{
		PlaybackSnapshotInfo state;
		lock (_positionGate)
		{
			state = new PlaybackSnapshotInfo(
				_currentPlaybackSnapshot.Generation + 1, document, audioRevision);
			_currentPlaybackSnapshot = state;
		}

		NotifyPlaybackSnapshotChanged(state);
	}

	/// <summary>Inspect the producer's last published aggregate on the
	/// transport timer, never the mutable voice graph on PCM or SDL.
	/// A missed update is owned by its voice and disappears upon retirement.
	/// A session's original snapshot revision is deliberately unchanged.</summary>
	internal void PollOlderAudioVoices()
	{
		if (_sourceFactory is not IPlaybackOlderAudioReportProvider provider)
			return;
		PlaybackRequest? request;
		lock (_positionGate)
			request = _diagnosticRequest;
		if (request is null
			|| !provider.TryGetOlderAudioVoiceCount(request, out int count))
			return;
		PlaybackSnapshotInfo state;
		lock (_positionGate)
		{
			if (!ReferenceEquals(_diagnosticRequest, request)
				|| !_currentPlaybackSnapshot.IsActive
				|| _currentPlaybackSnapshot.OlderAudioVoiceCount == count)
				return;
			state = _currentPlaybackSnapshot with
			{
				Generation = _currentPlaybackSnapshot.Generation + 1,
				OlderAudioVoiceCount = count,
			};
			_currentPlaybackSnapshot = state;
		}
		NotifyPlaybackSnapshotChanged(state);
	}

	private void NotifyPlaybackSnapshotChanged(PlaybackSnapshotInfo state)
	{
		if (PlaybackSnapshotChanged is not { } observers)
			return;
		PlaybackSnapshotChangedEventArgs args = new(state);
		foreach (EventHandler<PlaybackSnapshotChangedEventArgs> observer
			in observers.GetInvocationList())
		{
			try { observer(this, args); }
			catch (Exception)
			{
				// UI subscribers must never interrupt playback.
			}
		}
	}

	private void StartPositionTracking(
		PlaybackPositionTimeline timeline, TimeSpan offset = default, long? cursorStartId = null)
	{
		ArgumentNullException.ThrowIfNull(timeline);

		lock (_positionGate)
		{
			_positionTimeline = timeline;
			_positionTimelineId++;
			_cursorStartId = cursorStartId;
			_positionAutomaticOwner = Volatile.Read(ref _automaticOwner);
			_positionOffset = offset;
			_positionStopwatch.Restart();
			SetCurrentPlaybackPositionLocked(
				_positionAutomaticOwner?.UsesPresentationClock == true
						? null : timeline.GetPositionAt(offset), lifetimeChanged: true);
			_positionTimer.Change(
				dueTime: 5,
				period: 5);
		}
	}

	private void StopPositionTracking(bool keepAudioMonitoring = false)
	{
		lock (_positionGate)
		{
			if (!keepAudioMonitoring)
				_positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
			_positionStopwatch.Reset();
			bool retired = RetirePositionTimelineLocked();
			if (!keepAudioMonitoring)
				_diagnosticRequest = null;
			SetCurrentPlaybackPositionLocked(null, lifetimeChanged: retired);
		}
	}

	// Caller holds the position gate. In particular, an unavailable lookup
	// is NOT retirement: only a detached/finished timeline loses its start ID.
	private bool RetirePositionTimelineLocked()
	{
		if (_positionTimeline is null) return false;
		_positionTimeline = null;
		_positionAutomaticOwner = null;
		_cursorStartId = null;
		_positionTimelineId++;
		return true;
	}

	private void PollRuntimeDiagnostics()
	{
		PlaybackRequest? request;
		lock (_positionGate)
			request = _diagnosticRequest;
		if (request is null
			|| _sourceFactory is not IPlaybackRuntimeDiagnosticReportProvider provider
			|| !provider.TryTakeRuntimeDiagnostics(request, out var messages)
			|| messages.Length == 0)
			return;
		PlaybackRuntimeDiagnosticsEventArgs args = new(messages);
		if (RuntimeDiagnostics is not { } observers)
			return;
		foreach (EventHandler<PlaybackRuntimeDiagnosticsEventArgs> observer
			in observers.GetInvocationList())
		{
			try { observer(this, args); }
			catch (Exception)
			{
				// Faulty UI/logging subscribers are never allowed to stop audio.
			}
		}
	}

	/// <summary>Sample session health without executing code in SDL's callback.</summary>
	private void PollAudioHealth()
	{
		PlaybackAudioHealthSnapshot health = _controller.GetAudioHealth();
		PlaybackAudioHealthChangedEventArgs? args;
		lock (_positionGate)
		{
			if (health.SessionId < _lastAudioSessionId)
				return;
			bool changed = health.SessionId != _lastAudioSessionId;
			if (changed)
			{
				_lastAudioSessionId = health.SessionId;
				_lastAudioUnderruns = 0;
				_lastAudioFault = null;
			}
			// Renderer faults can clear on a musical source change without
			// opening a new physical device. Observe recovery and subsequent
			// distinct faults within the same device lifetime.
			bool faultChanged = !ReferenceEquals(health.Fault, _lastAudioFault);
			bool newFault = faultChanged && health.Fault is not null;
			if (!changed && !faultChanged
				&& health.UnderrunCount == _lastAudioUnderruns)
				return;
			_lastAudioUnderruns = health.UnderrunCount;
			_lastAudioFault = health.Fault;
			args = new PlaybackAudioHealthChangedEventArgs(health, newFault);
		}
		if (AudioHealthChanged is not { } observers)
			return;
		foreach (EventHandler<PlaybackAudioHealthChangedEventArgs> observer
			in observers.GetInvocationList())
		{
			try { observer(this, args); }
			catch (Exception)
			{
				// UI/logging subscribers must never interrupt transport polling.
			}
		}
	}

	// The control worker retires the completed source while its final PCM
	// drains. Match the exact request before clearing transport metadata,
	// and let the existing position presentation reach its logical end.
	private void PollNaturalCompletion()
	{
		var completed = _controller.LastCompletedRequest;
		if (completed is null) return;
		PlaybackSnapshotInfo state;
		lock (_positionGate)
		{
			if (!ReferenceEquals(_diagnosticRequest, completed)
				|| _positionTimeline is not null)
				return;
			_diagnosticRequest = null;
			state = new PlaybackSnapshotInfo(_currentPlaybackSnapshot.Generation + 1, null, 0);
			_currentPlaybackSnapshot = state;
			_positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
		}
		ResetAutomaticOwner(completed);
		if (Volatile.Read(ref _manualAudition) is { ManualAvailable: false } manual
			&& ReferenceEquals(manual.Request, completed)
			&& ReferenceEquals(Interlocked.CompareExchange(ref _manualAudition, null, manual), manual))
		{
			manual.Input.Cancel();
			manual.Input.Dispose();
		}
		NotifyPlaybackSnapshotChanged(state);
	}

	private void PollPlaybackPosition()
	{
		lock (_positionGate)
		{
			PlaybackPositionTimeline? timeline =
				_positionTimeline;
			if (timeline is null)
				return;

			TimeSpan elapsed = _positionStopwatch.Elapsed + _positionOffset;
			if (_diagnosticRequest is { } request && _positionAutomaticOwner is { } owner)
			{
				// Do not sample a retiring timeline against a replacement head,
				// nor fall back to the stopwatch during the ownership handoff.
				if (!ReferenceEquals(owner, Volatile.Read(ref _automaticOwner)))
					return;
				if (ReferenceEquals(_controller.LastCompletedRequest, request))
				{
					bool retired = RetirePositionTimelineLocked();
					_positionStopwatch.Stop();
					SetCurrentPlaybackPositionLocked(null, lifetimeChanged: retired);
					return;
				}
				if (owner.UsesPresentationClock)
				{
					var presentation = _controller.LookupLatestPresentation(request);
					int rate = owner.SampleRate;
					if (presentation.Availability != AudioPresentationAvailability.Available || rate <= 0)
					{
						SetCurrentPlaybackPositionLocked(null);
						return;
					}
					elapsed = TimeSpan.FromSeconds((presentation.SourceFrame
						+ presentation.FractionNumerator / (double)presentation.FractionDenominator) / rate);
				}
			}
			if (timeline.IsComplete(elapsed))
			{
				bool retired = RetirePositionTimelineLocked();
				SetCurrentPlaybackPositionLocked(null, lifetimeChanged: retired);
				_positionStopwatch.Stop();
				// Musical position is finished, but an output worker may
				// still render tails, fault or underrun before Stop.
				_positionTimer.Change(dueTime: 100, period: 100);
			}
			else
				SetCurrentPlaybackPositionLocked(timeline.GetPositionAt(elapsed));
		}
	}

	private void SetCurrentPlaybackPositionLocked(
		PlaybackPatternPosition? position, bool lifetimeChanged = false)
	{
		bool changed = _currentPlaybackPosition != position;
		if (!changed && !lifetimeChanged) return;

		_currentPlaybackPosition = position;
		InvalidatePresentationLocked();
		// Preserve the existing position event for non-visual observers.
		if (changed)
			PlaybackPositionChanged?.Invoke(this, new PlaybackPositionChangedEventArgs(position));
	}

	private void InvalidatePresentationLocked()
	{
		_positionVersion++;
		_positionTimestamp = Stopwatch.GetTimestamp();
		// Subscribers may only mark invalidation and schedule non-inline
		// dispatcher work. Neither UI reconciliation nor reading the lazy
		// facade is allowed here (the transport lock is held).
		try { PlaybackPresentationInvalidated?.Invoke(this, EventArgs.Empty); }
		catch (Exception)
		{
			// A rejecting/shutting-down UI scheduler retires its obligation.
			// Do not turn visual notification failure into a timer/audio fault.
		}
	}

	public void Dispose()
	{
		InvalidateLiveInput();
		InvalidatePreparation();
		StopPositionTracking();
		_controller.Dispose();
		ResetManualAudition();
		_positionTimer.Dispose();
		_commandGate.Dispose();
	}
}

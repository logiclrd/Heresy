using System;
using System.Collections.Generic;

using Heresy.Core.Patterns;
using Heresy.Core.Objects;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;
using Heresy.Render.Playback;
using Heresy.Render.Realtime;
using Heresy.Render.Timing;

using ManualCatalog = Heresy.Core.Objects.SongRevision<
	Heresy.Core.Patterns.DataPatternDefinition.FrozenContent,
	Heresy.Core.Objects.ManualSongRevisionBase>;

namespace Heresy.Playback;

/// <summary>
/// Single-owner incremental recursive sequencing and PCM rendering.
/// The dedicated PCM worker executes the generator and immediately applies
/// its events to the same PlaybackSession. The only lookahead is one cursor
/// step, never an event queue, a replay journal or a second producer.
/// This source MUST NOT be called by a device audio callback.
/// </summary>
public sealed class PreparedIncrementalAudioSource : IIncrementalArrangementSource, ICooperativeRenderStop, IDisposable
{
	private const int MaximumStepsPerRender = 1_000_000;
	internal sealed record PendingEvent(long Frame, long Owner, NoteEvent Note,
		ManualCatalog? Revision, RootRowEmission? RootEmission, ObjectId? ArrangementRootSource = null);

	private readonly IncrementalRecursiveTimeline _timeline;
	private readonly SequencingCancellation? _cancellation;
	private readonly PlaybackSession _session;
	private readonly Action<NoteEvent>? _validateNote;
	private readonly bool _endInputAtNaturalCompletion;
	private readonly Action? _repeatRoot;
	private readonly Func<NoteEvent, long, long, NoteEvent>? _transform;
	private readonly Func<NoteEvent, long, long, ManualCatalog?, NoteEvent>? _revisionTransform;
	private readonly Func<NoteEvent, long, long, ManualCatalog?, ObjectId?, NoteEvent>? _acquiredTransform;
	private readonly Action? _afterRender;
	private long? _manualRoot;
	private readonly bool _producerBoundAcquisition;
	public RecordingVisitHistory? RecordingVisits { get; }
	/// <summary>Exact root event identity at renderer delivery, including
	/// flattened-source begin and delayed onset. A producer-only observer;
	/// consumers must not dispatch to the UI or allocate at this boundary.</summary>
	public event Action<RootRowEmission, long, NoteEvent>? RootRowEventApplied;
	// Performed Note-column operations reserve only exact scheduler visits, never row
	// coordinates. This bounded producer array retains reservations only
	// while a decision or its actual scheduled visit is outstanding.
	private const int MaximumRecordingReservations = 512;
	private struct RecordingReservation
	{
		public RecordingTargetDecision? Decision;
		public ManualAuthoredNote? Authorship;
		public int Channel;
		public bool Reconciled;
		public RootRowVisit? ReassignedVisit;
		public RootRowVisit? ResolvedVisit;
	}
	private readonly RecordingReservation[]? _recordingReservations;
	private int _recordingReservationCount;

	private Action<long>? _editorTraceBoundary;
	private Func<bool>? _editorTraceOriginCollectionEnabled;
	// F6-only backpressure. The source's pending UI row is a PCM segment
	// boundary, not a prefetched musical event or an early publication.
	private Func<long?>? _editorNextPositionBoundaryFrame;
	// Only one event may be prefetched. Cancellation invalidates it by
	// actual Pattern cursor ID rather than retaining a growing tombstone set.
	// The timeline can retire a just-started child while it is still
	// transforming the same NoteEvent (Start followed by Cut/Off).
	// The renderer must apply the event's Begin command *before* retiring
	// its controller, rather than losing retirement and leaking the lookup.
	private readonly List<long> _pendingRetiredScopes = [];
	private List<(long Owner, VirtualChannelIdentity Identity)>? _pendingVirtualFinalUses;
	private bool _applyingEvent;
	private IncrementalPatternTimelineStep? _deferredStep;
	private PendingEvent? _pendingEvent;
	private long _lastEventFrame = -1;
	private bool _complete;
	private bool _inputStopped;
	private bool _disposed;


	public PreparedIncrementalAudioSource(
		IncrementalRecursiveTimeline timeline, PlaybackSession session,
		Action<NoteEvent>? validatePreparedNote = null,
		Func<NoteEvent, long, long, NoteEvent>? prepareEvent = null,
		bool endInputAtNaturalCompletion = false,
		Action? repeatRoot = null,
		Action? afterRender = null,
		SequencingCancellation? cancellation = null,
		long? manualRoot = null,
		Func<NoteEvent, long, long, ManualCatalog?, NoteEvent>? prepareRevisionEvent = null,
		bool automaticHead = false,
		Func<NoteEvent, long, long, ManualCatalog?, ObjectId?, NoteEvent>? prepareAcquiredEvent = null)
	{
		_timeline = timeline ?? throw new ArgumentNullException(nameof(timeline));
		_session = session ?? throw new ArgumentNullException(nameof(session));
		_validateNote = validatePreparedNote;
		_endInputAtNaturalCompletion = endInputAtNaturalCompletion;
		_repeatRoot = repeatRoot;
		if (prepareEvent is not null && (prepareRevisionEvent is not null || prepareAcquiredEvent is not null)
			|| prepareRevisionEvent is not null && prepareAcquiredEvent is not null)
			throw new ArgumentException("Specify only one event transformation callback.", nameof(prepareRevisionEvent));
		_transform = prepareEvent;
		_revisionTransform = prepareRevisionEvent;
		_acquiredTransform = prepareAcquiredEvent;
		_afterRender = afterRender;
		_cancellation = cancellation;
		_manualRoot = manualRoot;
		_producerBoundAcquisition = manualRoot.HasValue || automaticHead;
		if (_producerBoundAcquisition)
		{
			RecordingVisitHistory history = new();
			RecordingVisits = history;
			_recordingReservations = new RecordingReservation[MaximumRecordingReservations];
			_timeline.ClaimRecordingRootNote = ClaimReservedRootNote;
			_timeline.RecordingVisitBegan += history.Commit;
			_timeline.RecordingVisitTimingProjected += history.ProjectTiming;
			_timeline.RecordingVisitEnded += history.End;
			_timeline.RecordingHeadEnded += history.Finish;
		}
		_timeline.ScopeRetired += OnScopeRetired;
		_timeline.VirtualChannelFinalUse += OnVirtualChannelFinalUse;
		_timeline.ScopeCanceled += OnScopeCanceled;
		_timeline.RootPatternRowsEnded += OnRootPatternRowsEnded;
		_session.FlattenedCompletionStoppedProducer += OnFlattenedCompletionStoppedProducer;
		if (session.NextFrame != 0)
			throw new ArgumentException(
				"The incremental renderer requires a fresh playback session.",
				nameof(session));
		Format = new AudioOutputFormat(
			session.SampleRate, session.OutputChannelCount);
	}

	public void RequestStop() => _cancellation?.RequestStop();

	internal void CheckCancellation() => _cancellation?.ThrowIfCancellationRequested();

	public AudioOutputFormat Format { get; }
	public long NextFrame => _session.NextFrame;
	public PlaybackSession Session => _session;
	public bool IsComplete => _complete || _inputStopped;
	public TimeSpan LogicalDuration => _timeline.Elapsed;

	/// <summary>Producer-owned semantic quiescence. A parked manual root
	/// may still have child invocations, delayed events or row deadlines.
	/// A finite source may have prefetched work or an unrendered logical
	/// interval. Do not inspect PCM values or end the session to sleep.</summary>
	public bool IsAwaitingExternalInput
	{
		get
		{
			if (_pendingEvent is not null || _deferredStep is not null
				|| _applyingEvent || _pendingRetiredScopes.Count != 0
				|| _pendingVirtualFinalUses is { Count: > 0 })
				return false;
			if (!_inputStopped)
			{
				if (_repeatRoot is not null) return false;
				if (_producerBoundAcquisition)
				{
					if (_timeline.NextDeadline.HasValue) return false;
				}
				else if (!_complete || NextFrame < FrameTime.Ceiling(LogicalDuration, Format.SampleRate))
					return false;
			}
			return _session.IsAudioQuiescent;
		}
	}

	/// <summary>Only F6 editor-pattern audition installs a trace observer.
	/// The same PCM worker reports post-event and post-render boundaries
	/// in source-frame order, allowing very short notes inside one client
	/// buffer to have distinct lifetimes. No tracing during normal playback.</summary>
	internal void SetEditorTraceBoundary(Action<long> observer,
		Func<bool>? editorOriginCollectionEnabled = null,
		Func<long?>? nextPositionBoundaryFrame = null)
	{
		_editorTraceBoundary = observer
			?? throw new ArgumentNullException(nameof(observer));
		_editorTraceOriginCollectionEnabled = editorOriginCollectionEnabled;
		_editorNextPositionBoundaryFrame = nextPositionBoundaryFrame;
	}

	/// <summary>Produce at most the remaining logical arrangement frames.
	/// On reaching the natural end, return a short frame count so the
	/// offline renderer can transition directly to envelope tails.</summary>
	public int RenderLogical(int frameCount, Span<float> destination)
		=> RenderCore(frameCount, destination, stopAtLogicalEnd: true);

	/// <summary>Stop this session's event production before its own
	/// end-of-input release/tail processing. Not a parent voice control.</summary>
	private void StopProducing()
	{
		if (_inputStopped)
			return;
		_inputStopped = true;
		RecordingVisits?.Invalidate();
		ClearRecordingReservations();
		_pendingEvent = null;
		_deferredStep = null;
		_timeline.StopAllProducing();
		// One prefetched event may already have retired a source scope.
		// Discarding that event must still complete its retirement.
		FlushRetiredScopes();
	}

	public void EndInput()
	{
		if (_session.InputEnded)
			return;
		StopProducing();
		_session.EndInput();
		_session.CutIndefiniteActiveVoicesAfterEndInput();
	}

	/// <summary>Reconstruct the events due at the selected PCM boundary
	/// without rendering or advancing a sample. Later events remain pending
	/// until the caller either resumes playback or stops the producer.</summary>
	internal void ApplyEventsAtCurrentFrame(bool advanceManualClock = false)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		long now = _session.NextFrame;
		for (int i = 0; i < MaximumStepsPerRender; i++)
		{
			CheckCancellation();
			FindNextEventCore(now == long.MaxValue ? now : now + 1, advanceManualClock);
			RefreshRecordingReservations();
			if (_pendingEvent is not { } next || next.Frame != now)
				return;
			ApplyPendingEvent(next, now);
		}
		throw new InvalidOperationException("Recursive boundary exceeded the event budget.");
	}

	/// <summary>Deliver one authored row at the current PCM producer
	/// boundary. On-time delivery shares the natural musical endpoint;
	/// otherwise previously due work through the boundary is applied first.
	/// No future command is prefetched. The incoming row is interpreted
	/// before rendering another sample. Owner thread
	/// only; this is not a UI or device-callback entry point.</summary>
	public void DeliverManualRow(int row, int? selectedChannel = null,
		ObjectId? patternId = null, int? sequenceEntryIndex = null,
		DataPatternDefinition.CapturedRow? capture = null, ManualCatalog? revision = null)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (_manualRoot is not long root || _inputStopped || _complete
			|| !_timeline.IsInvocationActive(root))
			throw new InvalidOperationException("No active manual Pattern root.");
		_timeline.ValidateManualRow(root, row, selectedChannel, patternId, sequenceEntryIndex, capture, revision);
		// An actual manual row delivery, unlike cursor navigation alone,
		// interrupts the resumable session.
		if (_timeline.PausedRecording.HasValue)
			RecordingVisits?.Invalidate();
		_timeline.DiscardRecordingPause();
		SetBackingAudibility(audible: true);
		long frame = _session.NextFrame;
		// If the natural boundary falls in this frame's ceiling interval,
		// accept the delivery at that exact musical timestamp. Rounding
		// the start of every row up to a sample would accumulate drift.
		// The offer is made BEFORE processing coincident events so the
		// next row participates in the normal shared-clock arbitration.
		bool offered = frame > 0 && _timeline.OfferManualRowAtBoundary(root, row,
			FrameTime.FrameStartTime(frame - 1, Format.SampleRate),
			FrameTime.FrameStartTime(frame, Format.SampleRate), selectedChannel, patternId, sequenceEntryIndex, capture, revision);
		if (offered)
		{
			bool unused;
			try { ApplyEventsAtCurrentFrame(advanceManualClock: false); }
			finally { unused = _timeline.WithdrawManualRowOffer(root); }
			if (!unused)
				return;
		}
		ApplyEventsAtCurrentFrame(advanceManualClock: true);
		_timeline.DeliverManualRow(root, row, selectedChannel, patternId, sequenceEntryIndex, capture, revision);
		ApplyEventsAtCurrentFrame(advanceManualClock: false);
	}

	/// <summary>Producer-only primitive for starting ordinary automatic
	/// acquisition while retaining the existing manual source/session.
	/// The record-head controller will layer traversal/terminal policy,
	/// revision publication and transport identity over this transition.
	/// </summary>
	internal long StartAutomaticRootFromManual(int row, ObjectId? patternId = null,
		int? sequenceEntryIndex = null, ManualCatalog? revision = null,
		RecordingTraversal traversal = RecordingTraversal.SequenceOneShot,
		bool backingAudible = true)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (_manualRoot is not long root || _inputStopped || _complete
			|| !_timeline.IsInvocationActive(root))
			throw new InvalidOperationException("No active manual Pattern root.");
		if (revision is not null)
			_ = PreparedManualSongRevision.Require(revision);
		// A cold parked source may already have produced many silent
		// queue frames before the Start command arrives. Do not fade in
		// a newly acquired backing note for Record-only merely because
		// frame zero has passed. If prior backing is actually sounding,
		// preserve the existing click-suppression transition.
		bool backingWasQuiescent = _session.IsAudioQuiescent;
		if (_timeline.PausedRecording.HasValue)
		{
			ApplyEventsAtCurrentFrame(advanceManualClock: true);
			bool sameGeometry = CanResumeRecordingPause(row, patternId, sequenceEntryIndex, revision);
			if (sameGeometry && _timeline.TryResumeRecordingPause(root, row, patternId, sequenceEntryIndex,
				revision, traversal, out long resumed))
			{
				SetBackingAudibility(backingAudible, immediate: backingWasQuiescent);
				return resumed;
			}
			_timeline.ValidateManualAutomaticStart(root, row, patternId, sequenceEntryIndex, revision);
			_timeline.DiscardRecordingPause();
		}
		else _timeline.ValidateManualAutomaticStart(root, row, patternId, sequenceEntryIndex, revision);
		long frame = _session.NextFrame;
		bool offered = frame > 0 && _timeline.OfferManualAutomaticStart(root,
			row, patternId, sequenceEntryIndex,
			FrameTime.FrameStartTime(frame - 1, Format.SampleRate),
			FrameTime.FrameStartTime(frame, Format.SampleRate), revision, traversal);
		if (offered)
		{
			bool unused;
			try { ApplyEventsAtCurrentFrame(advanceManualClock: false); }
			finally { unused = _timeline.WithdrawManualAutomaticStart(); }
			if (!unused)
			{
				SetBackingAudibility(backingAudible, immediate: backingWasQuiescent);
				return _timeline.TakeStartedAutomaticRoot();
			}
		}
		ApplyEventsAtCurrentFrame(advanceManualClock: true);
		_timeline.BeginManualAutomaticStart(root, row, patternId, sequenceEntryIndex, revision, traversal);
		ApplyEventsAtCurrentFrame(advanceManualClock: false);
		SetBackingAudibility(backingAudible, immediate: backingWasQuiescent);
		return _timeline.TakeStartedAutomaticRoot();
	}

	internal bool CanResumeRecordingPause(int row, ObjectId? patternId, int? sequenceEntryIndex, ManualCatalog? revision)
	{
		if (_timeline.PausedRecording is not RecordingPause pause
			|| row != pause.Visit.Row || sequenceEntryIndex != pause.Visit.SequenceEntryIndex
			|| (patternId.HasValue && patternId.Value != pause.Visit.PatternId)
			|| !ReferenceEquals(revision?.Metadata, pause.Visit.Revision?.Metadata))
			return false;
		return revision is null || pause.Visit.Revision is { } old
			&& PreparedManualSongRevision.Require(old).HasSameRecordingGeometry(
				PreparedManualSongRevision.Require(revision));
	}

	internal void InvalidateRecording()
	{
		_timeline.InvalidateRecording(FrameTime.FrameStartTime(_session.NextFrame, Format.SampleRate));
		RecordingVisits?.Invalidate();
		ClearRecordingReservations();
	}

	private void ClearRecordingReservations()
	{
		if (_recordingReservationCount == 0) return;
		Array.Clear(_recordingReservations!, 0, _recordingReservationCount);
		_recordingReservationCount = 0;
	}

	/// <summary>Apply an already prepared immutable catalog only to future
	/// row acquisitions of this generation. Incompatible shape/base must
	/// retire the transport context, not replace a live cursor in place.</summary>
	internal RecordingRevisionPublication PublishRecordingRevision(long generation,
		long publication, ManualCatalog revision)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (_inputStopped || _timeline.ActiveRecordingGeneration != generation)
			return RecordingRevisionPublication.Stale;
		if (revision.GetPreparedResource<PreparedManualSongRevision>() is not { } prepared)
			return RecordingRevisionPublication.NotPrepared;
		bool sameGeometry = _timeline.CurrentRecordingRevision is { } current
			&& PreparedManualSongRevision.Require(current).HasSameRecordingGeometry(prepared);
		var result = _timeline.PublishRecordingRevision(generation, publication, revision, sameGeometry);
		if (result == RecordingRevisionPublication.Incompatible)
		{
			_timeline.RetireIncompatibleRecording(
				FrameTime.FrameStartTime(_session.NextFrame, Format.SampleRate));
			RecordingVisits?.Invalidate();
			ClearRecordingReservations();
		}
		return result;
	}

	/// <summary>Publish an ordinary automatic head's next compatible catalog
	/// without invalidating its last valid pinned structure on mismatch.
	/// No recording ingress is admitted by this operation.</summary>
	internal RecordingRevisionPublication PublishAutomaticRevision(long generation,
		long publication, ManualCatalog revision)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (_inputStopped || _timeline.ActiveAutomaticGeneration != generation
			|| _timeline.ActiveRecordingGeneration.HasValue)
			return RecordingRevisionPublication.Stale;
		if (revision.GetPreparedResource<PreparedManualSongRevision>() is not { } prepared)
			return RecordingRevisionPublication.NotPrepared;
		bool sameGeometry = _timeline.CurrentRecordingRevision is { } current
			&& PreparedManualSongRevision.Require(current).HasSameRecordingGeometry(prepared);
		return _timeline.PublishAutomaticRevision(generation, publication, revision, sameGeometry);
	}

	/// <summary>Use actual due producer work to resolve the continuation
	/// boundary, then change traversal without replacing this PCM source.</summary>
	internal bool TryRetargetOrdinaryRoot(long headGeneration, ObjectId arrangement, int? occurrence,
		RecordingTraversal traversal, out RootRowVisit associated)
	{
		associated = default;
		if (_inputStopped || _complete || _timeline.ActiveAutomaticGeneration != headGeneration
			|| _timeline.ActiveRecordingGeneration.HasValue)
			return false;
		ApplyEventsAtCurrentFrame(advanceManualClock: true);
		if (!_timeline.TryRetargetOrdinaryRoot(headGeneration, arrangement, occurrence, traversal)
			|| _timeline.ActiveAutomaticVisit is not { } visit)
			return false;
		associated = visit;
		// Flush prior due editor metadata before the command's own
		// presentation association is appended by the source wrapper.
		_editorTraceBoundary?.Invoke(_session.NextFrame);
		return true;
	}

	/// <summary>Continuous disengagement within the current arrangement.
	/// Do not clear valid forward claims or exact performed press ownership;
	/// the same row and its natural successor still belong to this head.</summary>
	internal bool DisarmRecording(long generation, RecordingTraversal traversal,
		ObjectId? arrangement = null, int? occurrence = null, bool standaloneCurrentPattern = false)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (_inputStopped) return false;
		ApplyEventsAtCurrentFrame(advanceManualClock: true);
		if (standaloneCurrentPattern)
		{
			if (_timeline.ActiveAutomaticVisit is not { } actual) return false;
			arrangement = actual.PatternId;
		}
		if (!_timeline.DisarmRecording(generation, traversal, arrangement, occurrence))
			return false;
		_manualRoot = null;
		_editorTraceBoundary?.Invoke(_session.NextFrame);
		SetBackingAudibility(true);
		return true;
	}

	/// <summary>Same-context ordinary-to-recording admission at the actual
	/// currently acquired Data row. Source creation, queue and voice state
	/// are untouched. A missing exact context returns false for explicit
	/// fallback by the caller; this is not a restart hidden as adoption.</summary>
	internal bool TryArmRecording(long headGeneration, ObjectId arrangement,
		RecordingTraversal traversal, bool backingAudible, out long generation,
		ObjectId? selectedPattern = null, int? selectedOccurrence = null)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		generation = 0;
		if (_inputStopped || _complete || !_producerBoundAcquisition)
			return false;
		// Preserve any exact still-outstanding old claim before the visit
		// history generation advances. The caller must first settle or
		// retire any genuinely unresolved old authoring admission.
		ApplyEventsAtCurrentFrame(advanceManualClock: true);
		RefreshRecordingReservations();
		if (!_timeline.TryArmRecording(headGeneration, arrangement, _manualRoot,
			traversal, out generation, out long parkedRoot, selectedPattern, selectedOccurrence))
			return false;
		_manualRoot = parkedRoot;
		// Adoption seeds a fresh history generation with the exact
		// current visit and its projection. Restore evidence of the PCM
		// already rendered in that visit as well, without treating a
		// not-yet-rendered boundary frame as committed. History ignores
		// a frame preceding (or at the start of) the newly adopted visit.
		if (_session.NextFrame > 0)
			RecordingVisits?.PublishRenderedThrough(generation,
				FrameTime.FrameStartTime(_session.NextFrame - 1, Format.SampleRate));
		SetBackingAudibility(backingAudible);
		return true;
	}

	/// <summary>Park the ordinary head in a compatible editor without
	/// temporarily enabling recording ingress. The acquired row still
	/// runs to its endpoint and supports the same catch-up on later Record.</summary>
	internal RecordingPause? TryPauseOrdinary(long headGeneration, ObjectId arrangement,
		ObjectId selectedPattern, int? occurrence)
	{
		if (_inputStopped || _complete || !_producerBoundAcquisition) return null;
		ApplyEventsAtCurrentFrame(advanceManualClock: true);
		RefreshRecordingReservations();
		if (!_timeline.TryArmRecording(headGeneration, arrangement, _manualRoot,
			RecordingTraversal.SequenceOneShot, out _, out long parked,
			selectedPattern, occurrence, admitRecording: false))
			return null;
		_manualRoot = parked;
		return _timeline.RequestOrdinaryPause(
			FrameTime.FrameStartTime(_session.NextFrame, Format.SampleRate));
	}

	/// <summary>Switch the backing contribution at this producer boundary,
	/// without changing acquisition, live channel memory, or the Hold lane.
	/// A stale generation cannot switch a replacement head. A fresh silent
	/// start has zero gain immediately; transitions on an existing PCM
	/// stream use a five-millisecond linear ramp to avoid discontinuities.</summary>
	internal bool SetRecordingBackingAudible(long generation, bool audible)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (_inputStopped || _timeline.ActiveRecordingGeneration != generation)
			return false;
		SetBackingAudibility(audible);
		return true;
	}

	private void SetBackingAudibility(bool audible, bool immediate = false)
		=> _session.SetRecordingBackingAudibility(audible, immediate);

	/// <summary>Choose the actual producer-owned visit, before draining
	/// the boundary into a successor. The returned identity is the
	/// authoritative cursor resting position; row completion may follow.
	/// Owner thread only.</summary>
	internal RecordingPause RequestRecordingPause()
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (!_manualRoot.HasValue || _inputStopped || _complete)
			throw new InvalidOperationException("No active manual playback session.");
		return _timeline.RequestRecordingPause(
			FrameTime.FrameStartTime(_session.NextFrame, Format.SampleRate));
	}

	/// <summary>
	/// Live-preview commands enter on the same PCM worker and pass through the
	/// identical recursive-source transformation as scripted note starts.
	/// </summary>
	public void ApplyLiveEvent(ChannelTarget target,
		IReadOnlyList<NoteCommand> commands, ManualCatalog? revision = null)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentNullException.ThrowIfNull(commands);
		if (commands.Count == 1 && commands[0] is ManualAuthoredNoteControlCommand control)
		{
			control.Note.ApplyControl(control.Action, control.PitchRatio);
			if (_session.FindManualAuthoredArticulation(control.Note, priorCell: false) is { } owned)
			{
				if (control.Action is { } action) ApplyRecordingArticulationAction(owned, action);
				if (control.PitchRatio is double ratio) _session.SetRootArticulationPitch(owned, ratio);
			}
			return;
		}
		if (commands.Count == 1 && commands[0] is StartSamplePreviewCommand
			or UpdateSamplePreviewCommand or StartDirectPreviewCommand
			or SetExternalPreviewPitchCommand)
		{
			_session.ApplyLiveEvent(target, commands);
			return;
		}
		long frame = _session.NextFrame;
		NoteEvent raw = new(
			new Heresy.Core.Timing.MusicalTime(
				FrameTime.FrameStartTime(frame, Format.SampleRate), 0),
			target, commands);
		NoteEvent prepared = TransformEvent(raw, frame, -1, revision);
		_session.ApplyLiveEvent(prepared.Target, prepared.Commands);
	}

	/// <summary>Admit a performed score-note onset with the shared timing
	/// decision. A pending row decision is safe once presentation evidence
	/// is pinned; missing queue evidence must be retried at a later PCM
	/// observation. The caller retains the exact returned articulation for
	/// release. False means no onset was admitted by this route.</summary>
	public bool TryApplyRecordingRootStart(RecordingTargetDecision decision, int channel,
		StartNoteCommand start, out PlaybackSession.RootArticulation? articulation,
		bool selectSource = true, ManualAuthoredNote? authorship = null)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		articulation = null;
		if (_inputStopped || _recordingReservations is null
			|| _timeline.ActiveRecordingGeneration != decision.Handle.Generation)
			return false;
		RecordingTarget target = decision.ResolveFromProducer();
		if (target.Availability is not (RecordingTargetAvailability.Editable or RecordingTargetAvailability.Pending)
			|| !decision.HasPresentationEvidence || start.SourceId.IsNone || channel < 0)
			return false;
		RefreshRecordingReservations();
		if (_recordingReservationCount == _recordingReservations.Length)
			return false;
		_recordingReservations[_recordingReservationCount++] = new()
		{
			Decision = decision,
			Channel = channel,
			Authorship = authorship,
		};
		// Install before due work is drained. A conflicting start at
		// this frontier can consume the reservation, including when the
		// editor has not yet observed the visit decision.
		RefreshRecordingReservations();
		articulation = ApplyRecordingRootStart(decision.Handle.Generation, channel, start, selectSource);
		if (articulation is { } performed)
		{
			if (authorship is not null)
			{
				_session.MarkManualAuthorship(performed, authorship);
				authorship.HasStarted = true;
			}
			return true;
		}
		// A root can become noneditable/terminal as due work is drained.
		// A failed onset never leaves a claim for a later scheduled note.
		for (int i = 0; i < _recordingReservationCount; i++)
		{
			ref RecordingReservation reservation = ref _recordingReservations[i];
			if (!ReferenceEquals(reservation.Decision, decision) || reservation.Channel != channel)
				continue;
			Array.Copy(_recordingReservations, i + 1, _recordingReservations,
				i, --_recordingReservationCount - i);
			_recordingReservations[_recordingReservationCount] = default;
			break;
		}
		return false;
	}

	/// <summary>Perform an explicitly entered Cut/Off now, reserving its
	/// exact authored visit against duplicate (or stale-score) Note-column
	/// delivery. Never turn an Off into the pitched replacement's
	/// supplantation Cut. A silent channel is a successful no-op.</summary>
	public bool TryApplyRecordingRootLifecycle(RecordingTargetDecision decision, int channel,
		NoteDisplacementAction action)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (action is not (NoteDisplacementAction.Off or NoteDisplacementAction.Cut))
			throw new ArgumentOutOfRangeException(nameof(action));
		if (_inputStopped || _recordingReservations is null || channel < 0
			|| _timeline.ActiveRecordingGeneration != decision.Handle.Generation)
			return false;
		RecordingTarget target = decision.ResolveFromProducer();
		if (target.Availability == RecordingTargetAvailability.Unavailable || !decision.HasPresentationEvidence)
			return false;
		RefreshRecordingReservations();
		if (target.Availability is RecordingTargetAvailability.Editable or RecordingTargetAvailability.Pending)
		{
			if (_recordingReservationCount == _recordingReservations.Length)
				return false;
			_recordingReservations[_recordingReservationCount++] = new()
			{
				Decision = decision, Channel = channel,
				// Lifecycle responds to the currently attached note,
				// not an additional older articulation of that visit.
				Reconciled = true,
			};
		}
		// First drain legitimate due work with the claim installed.
		// The current articulation at the producer frontier is precisely
		// the ordinary physical root channel's lifecycle recipient.
		ApplyEventsAtCurrentFrame(advanceManualClock: true);
		if (_session.CaptureRootArticulation(channel) is { } current)
			ApplyRecordingArticulationAction(current, action);
		return true;
	}

	private static bool MatchesReservedVisit(RootRowEmission emission, RootRowVisit visit)
		=> emission.RootInvocationId == visit.RootInvocationId
			&& emission.PatternCursorId == visit.PatternCursorId && emission.VisitOrdinal == visit.Ordinal;

	private bool ClaimReservedRootNote(RootRowEmission emission, ChannelTarget target, NoteCommand command)
	{
		// This callback executes inside the recursive transform, before
		// its displacement/instantiation. Resolve only; do not mutate
		// the renderer or retire another cursor reentrantly here.
		for (int i = 0; i < _recordingReservationCount; i++)
		{
			ref RecordingReservation reservation = ref _recordingReservations![i];
			if (reservation.Channel != target.PhysicalChannel) continue;
			RecordingTarget decision = ResolveReservation(reservation);
			if (decision.Availability == RecordingTargetAvailability.Editable
				&& decision.Visit is { } visit)
			{
				if (MatchesReservedVisit(emission, visit)) return true;
			}
		}
		return false;
	}

	private static RecordingTarget ResolveReservation(RecordingReservation reservation)
		=> (reservation.ReassignedVisit ?? reservation.ResolvedVisit) is { } visit
			? new(RecordingTargetAvailability.Editable, reservation.Decision!.Handle.Generation, visit, false, false)
			: reservation.Decision!.ResolveFromProducer();

	/// <summary>Producer-only transfer of outstanding exact-visit
	/// suppression. Corrected score never replays or cuts that performance.</summary>
	internal bool MoveRecordingReservation(RecordingTargetDecision decision, int channel, RootRowVisit destination,
		ManualAuthoredNote? authorship = null)
	{
		if (_recordingReservations is null || RecordingVisits is null
			|| (_timeline.ActiveAutomaticVisitGeneration != decision.Handle.Generation
				&& (_timeline.ActiveAutomaticVisitGeneration.HasValue
					|| (_timeline.PausedRecording?.Generation != decision.Handle.Generation
						&& _timeline.LastRecordingTermination?.Generation != decision.Handle.Generation)))
			|| decision.ResolveFromProducer().Visit is not { } original
			|| RecordingVisits.GetNaturalPredecessor(decision.Handle.Generation, original) is not { } prior
			|| prior.Ordinal != destination.Ordinal || prior.RootInvocationId != destination.RootInvocationId
			|| prior.PatternCursorId != destination.PatternCursorId)
			return false;
		RefreshRecordingReservations();
		authorship?.AssociateRecordingVisit(prior);
		for (int i = 0; i < _recordingReservationCount; i++)
		{
			ref RecordingReservation reserved = ref _recordingReservations[i];
			if (!ReferenceEquals(reserved.Decision, decision) || reserved.Channel != channel) continue;
			reserved.ReassignedVisit = prior;
			reserved.Authorship = authorship ?? reserved.Authorship;
			reserved.Reconciled = true;
			RefreshRecordingReservations();
			return true;
		}
		if (_recordingReservationCount >= _recordingReservations.Length) return false;
		_recordingReservations[_recordingReservationCount++] = new()
		{
			Decision = decision, Channel = channel, Authorship = authorship, ReassignedVisit = prior, Reconciled = true,
		};
		RefreshRecordingReservations();
		return true;
	}

	private void RefreshRecordingReservations()
	{
		if (_recordingReservationCount == 0) return;
		int retained = 0;
		for (int i = 0; i < _recordingReservationCount; i++)
		{
			RecordingReservation reservation = _recordingReservations![i];
			RecordingTarget target = ResolveReservation(reservation);
			if (target.Availability == RecordingTargetAvailability.Pending)
			{
				_recordingReservations[retained++] = reservation;
				continue;
			}
			if (target.Availability != RecordingTargetAvailability.Editable || target.Visit is not { } visit)
				continue;
			if (_timeline.ActiveRecordingGeneration != reservation.Decision!.Handle.Generation)
				reservation.ResolvedVisit = visit;
			reservation.Authorship?.AssociateRecordingVisit(visit);
			if (!reservation.Reconciled)
			{
				// The score onset may already have been delivered before
				// the input or its decision arrived. Cut the exact old
				// articulation, never the just-performed current voice.
				CutScheduledRecordingArticulation(visit, reservation.Channel);
				if (reservation.Authorship is { } authored
					&& _session.FindEarlierRecordingArticulation(authored, visit) is { } earlier)
					ApplyRecordingArticulationAction(earlier, NoteDisplacementAction.Cut);
				reservation.Reconciled = true;
			}
			if (_timeline.HasOutstandingRecordingVisit(visit)
				|| (_pendingEvent?.RootEmission is { } pending && MatchesReservedVisit(pending, visit))
				|| (_deferredStep is IncrementalPatternTimelineStep.Emit { RootEmission: { } deferred }
					&& MatchesReservedVisit(deferred, visit)))
				_recordingReservations[retained++] = reservation;
		}
		Array.Clear(_recordingReservations!, retained, _recordingReservationCount - retained);
		_recordingReservationCount = retained;
	}

	/// <summary>Producer-only performed onset in the ordinary recursive
	/// root. Resolve any applicable scheduled-start claims before calling:
	/// due work is applied through this PCM frontier so that a flattened
	/// child starts at the actual current shared musical tick.</summary>
	public PlaybackSession.RootArticulation? ApplyRecordingRootStart(
		long generation, int channel, StartNoteCommand start, bool selectSource = true)
		=> _timeline.ActiveRecordingGeneration == generation
			&& _timeline.ActiveAutomaticGeneration is long head
			? ApplyAutomaticRootStart(head, channel, start, selectSource)
			: null;

	/// <summary>Non-recording performed onset. This path never installs a
	/// visit reservation, associates a score cell or delivers a manual row.
	/// The caller must already have established document/base compatibility;
	/// the producer rechecks the actual channel after draining due work.</summary>
	internal PlaybackSession.RootArticulation? ApplyOrdinaryRootStart(
		long generation, int channel, StartNoteCommand start, bool selectSource = true)
		=> !_timeline.ActiveRecordingGeneration.HasValue
			? ApplyAutomaticRootStart(generation, channel, start, selectSource)
			: null;

	/// <summary>Only the live Data-root of the exact compatible editor
	/// geometry can receive ordinary Note-column entries. No score visit
	/// reservation is acquired, even when the cursor equals the actual row.</summary>
	internal bool ApplyOrdinaryEntries(long generation, ObjectId pattern, ObjectId? sequence,
		int channelCount, IReadOnlyList<DataPatternDefinition.OrdinaryNoteEntry> entries)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (_inputStopped || _timeline.ActiveAutomaticGeneration != generation)
			return false;
		ApplyEventsAtCurrentFrame(advanceManualClock: true);
		if (!_timeline.TryGetOrdinaryRootGeometry(generation, out var livePattern, out var liveSequence,
			out int liveChannels) || channelCount != liveChannels || liveSequence != sequence
			|| (!sequence.HasValue && pattern != livePattern))
			return false;
		bool accepted = false;
		for (int i = 0; i < entries.Count; i++)
		{
			var entry = entries[i];
			if ((uint)entry.Channel >= (uint)liveChannels) continue;
			if (entry.Start is { } start)
			{
				bool explicitSource = !start.SourceId.IsNone;
				ObjectId source = explicitSource ? start.SourceId : _timeline.ReadOrdinaryRootSource(generation, entry.Channel);
				if (source.IsNone) continue;
				var owned = ApplyOrdinaryRootStart(generation, entry.Channel,
					start with { SourceId = source }, selectSource: explicitSource);
				if (owned is not { } articulation) continue;
				accepted = true;
				if (start.ManualAuthorship is { } authored)
				{
					_session.MarkManualAuthorship(articulation, authored);
					authored.HasStarted = true;
					if (authored.EnableBend && _session.EnableRootArticulationPitch(articulation))
						_session.SetRootArticulationPitch(articulation, authored.PitchRatio);
					if (authored.Release is { } release)
						ApplyRecordingArticulationAction(articulation, release);
				}
			}
			else if (entry.Lifecycle is { } lifecycle)
				accepted |= ApplyOrdinaryRootLifecycle(generation, entry.Channel, lifecycle);
		}
		return accepted || entries.Count == 0;
	}

	private PlaybackSession.RootArticulation? ApplyAutomaticRootStart(
		long generation, int channel, StartNoteCommand start, bool selectSource)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (_inputStopped || _timeline.ActiveAutomaticGeneration != generation)
			return null;
		ApplyEventsAtCurrentFrame(advanceManualClock: true);
		long now = _session.NextFrame;
		// A scheduled transition may have completed or changed to a
		// narrower/Script root since the caller queued an ordinary onset.
		if (!_timeline.ActiveRecordingGeneration.HasValue
			&& !_timeline.HasAutomaticDataRootChannel(generation, channel))
			return null;
		var previous = _session.CaptureRootArticulation(channel);
		_applyingEvent = true;
		try
		{
			var emit = _timeline.PrepareAutomaticRootStart(generation, channel, start,
				FrameTime.FrameStartTime(now, Format.SampleRate), selectSource);
			if (emit is null)
				return null;
			_validateNote?.Invoke(emit.Note);
			NoteEvent prepared = TransformEvent(emit.Note, now, emit.InvocationId, emit.Revision, emit.ArrangementRootSource);
			_session.ApplyScopedEvent(emit.InvocationId, prepared.Target,
				prepared.Commands, prepared.PhysicalPlaybackOwner);
			var current = _session.CaptureRootArticulation(channel);
			return current.HasValue && !current.Equals(previous) ? current : null;
		}
		finally
		{
			_applyingEvent = false;
			FlushRetiredScopes();
		}
	}

	/// <summary>Explicit non-recording Cut/Off targets the actual live
	/// channel once, without reserving a future authored occurrence.</summary>
	internal bool ApplyOrdinaryRootLifecycle(long generation, int channel, NoteDisplacementAction action)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (action is not (NoteDisplacementAction.Off or NoteDisplacementAction.Cut))
			throw new ArgumentOutOfRangeException(nameof(action));
		if (_inputStopped || _timeline.ActiveRecordingGeneration.HasValue
			|| _timeline.ActiveAutomaticGeneration != generation)
			return false;
		ApplyEventsAtCurrentFrame(advanceManualClock: true);
		if (!_timeline.HasAutomaticDataRootChannel(generation, channel))
			return false;
		if (_session.CaptureRootArticulation(channel) is { } current)
			ApplyRecordingArticulationAction(current, action);
		return true;
	}

	/// <summary>Apply Off or Cut to the exact performed or scheduled
	/// articulation, not the current channel. Stop only the owned
	/// flattened producer and discard any prefetched child emission.</summary>
	public bool ApplyRecordingArticulationAction(PlaybackSession.RootArticulation articulation,
		NoteDisplacementAction action)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (action is not (NoteDisplacementAction.Off or NoteDisplacementAction.Cut))
			throw new ArgumentOutOfRangeException(nameof(action));
		if (!_session.OwnsRootArticulation(articulation))
			return false;
		if (articulation.FlattenedScopeId is > 0)
		{
			OnFlattenedCompletionStoppedProducer(articulation.FlattenedScopeId, _session.NextFrame);
			if (action == NoteDisplacementAction.Cut)
				_timeline.ForgetCutRecordingRootScope(articulation.Channel, articulation.FlattenedScopeId);
		}
		bool applied = _session.ApplyRootArticulationAction(articulation, action);
		// A precomputed event can contain Begin followed by Cut/Off;
		// retire its controllers only after the complete event arrives.
		if (!_applyingEvent && _pendingEvent is null
			&& _deferredStep is not IncrementalPatternTimelineStep.Emit)
			FlushRetiredScopes();
		return applied;
	}

	/// <summary>Reconcile a score onset already delivered before a
	/// same-visit authoring decision became conclusive. A different visit,
	/// including another pass of the same underlying cell, is not cut.</summary>
	public bool CutScheduledRecordingArticulation(RootRowVisit visit, int channel)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		return visit.IsDataPattern
			&& _session.FindScheduledRootArticulation(channel, visit) is { } articulation
			&& ApplyRecordingArticulationAction(articulation, NoteDisplacementAction.Cut);
	}

	private void OnRootPatternRowsEnded(long invocationId, TimeSpan time)
	{
		// F6 loops the source rows, not its still-sounding notes or
		// recursively active children. Add the next invocation at this
		// same shared-clock boundary; all existing voices remain owned
		// by the uninterrupted PlaybackSession.
		if (!_inputStopped)
			_repeatRoot?.Invoke();
	}

	private void OnFlattenedCompletionStoppedProducer(long scopeId, long frame)
	{
		// Stop future notes on the same PCM worker. One already-prefetched
		// event can belong to the stopped subtree: invalidate it by its
		// Pattern cursor identity, not by physical output channel.
		List<long> stoppedCursors = [];
		_timeline.StopFlattenedSourceProducer(scopeId, stoppedCursors);
		if (_pendingEvent is { } pending && stoppedCursors.Contains(pending.Owner))
		{
			_pendingEvent = null;
			_lastEventFrame = Math.Min(_lastEventFrame, frame);
		}
		if (StepOwnedBy(_deferredStep, stoppedCursors))
			_deferredStep = null;
	}

	private static bool StepOwnedBy(IncrementalPatternTimelineStep? step,
		List<long> cursors)
		=> step switch
		{
			IncrementalPatternTimelineStep.Emit emit => cursors.Contains(emit.InvocationId),
			IncrementalPatternTimelineStep.Cooperate cooperation => cursors.Contains(cooperation.InvocationId),
			IncrementalPatternTimelineStep.Flow flow => cursors.Contains(flow.InvocationId),
			_ => false,
		};

	private void OnVirtualChannelFinalUse(long owner, VirtualChannelIdentity identity)
		=> (_pendingVirtualFinalUses ??= []).Add((owner, identity));

	private void FlushVirtualFinalUses()
	{
		// The timeline can relinquish its last reference while handing
		// the Emit to this source. Its renderer command must run first.
		// Editor backpressure may hold an Emit in _deferredStep instead.
		if (_applyingEvent || _pendingEvent is not null
			|| _deferredStep is IncrementalPatternTimelineStep.Emit
			|| _pendingVirtualFinalUses is not { Count: > 0 } pending)
			return;
		foreach (var item in pending)
			_session.RetireScopedVirtualChannel(item.Owner, item.Identity);
		pending.Clear();
	}

	private void OnScopeCanceled(long scopeId)
		=> _session.ApplyFlattenedScopeAction(
			scopeId, NoteDisplacementAction.Cut);

	private void OnScopeRetired(long scopeId)
		=> _pendingRetiredScopes.Add(scopeId);

	private void FlushRetiredScopes()
	{
		foreach (long scopeId in _pendingRetiredScopes)
			_session.RetirePhysicalScope(scopeId);
		_pendingRetiredScopes.Clear();
		FlushVirtualFinalUses();
	}

	public bool Cancel(long invocationId)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (!_timeline.IsInvocationActive(invocationId))
			return false;
		bool recordingOwner = invocationId == _manualRoot
			|| invocationId == _timeline.ActiveAutomaticRootInvocation
			|| invocationId == _timeline.PausedRecording?.Visit.RootInvocationId;
		List<long> canceledCursors = [];
		if (!_timeline.Cancel(invocationId, null, canceledCursors))
			return false;
		if (recordingOwner)
		{
			RecordingVisits?.Invalidate();
			ClearRecordingReservations();
		}
		foreach (long cursor in canceledCursors)
			_session.CancelScopedVoices(cursor);
		// PendingEvent.Owner and scoped virtual channels both refer to
		// Pattern cursor IDs, not recursively nested invocation frame IDs.
		// Once a cursor is canceled, its sole prefetched event must never
		// be delivered, even when other roots remain active at that frame.
		if (_pendingEvent is { } pending
			&& canceledCursors.Contains(pending.Owner))
		{
			_pendingEvent = null;
			_lastEventFrame = Math.Min(_lastEventFrame, _session.NextFrame);
		}
		if (StepOwnedBy(_deferredStep, canceledCursors))
			_deferredStep = null;
		FlushRetiredScopes();
		return true;
	}

	// Read-only inspection of the producer-owned lookahead slots.
	internal PendingEvent? PendingEventForTesting => _pendingEvent;
	internal IncrementalPatternTimelineStep? DeferredStepForTesting => _deferredStep;

	// Deliberately set only the boundary callback; do not install an observer
	// or modify any other editor-trace state.
	internal void SetEditorNextPositionBoundaryFrameForTesting(Func<long?>? boundary)
		=> _editorNextPositionBoundaryFrame = boundary;

	// The normal render loop and cancellation/prefetch regressions use this
	// entry point with manual clock advancement disabled.
	internal void FindNextEvent(long exclusiveFrame)
		=> FindNextEventCore(exclusiveFrame, advanceManualClock: false);

	private void FindNextEventCore(long exclusiveFrame, bool advanceManualClock)
	{
		if (_pendingEvent is not null || _complete || _inputStopped)
			return;

		for (int i = 0; i < MaximumStepsPerRender; i++)
		{
			IncrementalPatternTimelineStep? step = _deferredStep;
			_deferredStep = null;
			if (step is null && (_producerBoundAcquisition
				? !_timeline.TryStepThrough(
					FrameTime.FrameStartTime(_session.NextFrame, Format.SampleRate),
					out step, advanceManualClock)
				: !_timeline.TryStep(out step)))
			{
				FlushRetiredScopes();
				// No due work through this frame is not completion.
				if (_producerBoundAcquisition && !_timeline.IsComplete)
					return;
				if (_repeatRoot is not null)
				{
					_repeatRoot();
					continue;
				}
				_complete = true;
				return;
			}
			if (step is null)
				throw new InvalidOperationException(
					"Recursive timeline returned a null step.");

			// Script-editor F6 row positions must not accumulate for every
			// silent row inside a very large output buffer. Defer a generated
			// step ONLY if its own timestamp is at/after the next editor
			// presentation boundary. This applies to Flow/Cooperate as well as
			// Emit: deferring an earlier structural step could prevent an
			// audio event it enables from being discovered before rendering.
			if (_editorNextPositionBoundaryFrame?.Invoke() is long positionFrame
				&& positionFrame > _session.NextFrame
				&& positionFrame < exclusiveFrame
				&& FrameTime.Ceiling(step.Time, Format.SampleRate)
					>= positionFrame)
			{
				_deferredStep = step;
				return;
			}

			if (step is IncrementalPatternTimelineStep.Emit emit)
			{
				long frame = FrameTime.Ceiling(emit.Time, Format.SampleRate);
				if (frame < _lastEventFrame)
					throw new InvalidOperationException(
						"Incremental events must have nondecreasing timestamps.");
				if (frame < _session.NextFrame)
					throw new InvalidOperationException(
						"The recursive event fell behind the PCM render head.");
				_lastEventFrame = frame;
				_pendingEvent = new PendingEvent(
					frame, emit.InvocationId, emit.Note, emit.Revision, emit.RootEmission, emit.ArrangementRootSource);
				return;
			}
			// An Emit can contain both Begin and Cut, and the timeline
			// may have retired the scope during transformation. Delay
			// retirement until that entire event has been applied. For
			// silent/flow steps there is no event to wait for.
			FlushRetiredScopes();

			// A cooperative/no-op step in the future is one bounded cursor
			// lookahead. Do not execute an unbounded silent script to reach
			// an event that lies past this output block.
			if (FrameTime.Ceiling(step.Time, Format.SampleRate) >= exclusiveFrame)
			{
				_deferredStep = step;
				return;
			}
		}
		throw new InvalidOperationException(
			"Recursive generation exceeded the per-render step budget.");
	}

	// Revision-aware consumers receive the pin stored with the event.
	// A legacy callback retains its original signature and behavior.
	private NoteEvent TransformEvent(NoteEvent note, long frame, long owner, ManualCatalog? revision,
		ObjectId? arrangementRootSource = null)
		=> _acquiredTransform is not null
			? _acquiredTransform(note, frame, owner, revision, arrangementRootSource)
			: _revisionTransform is not null
				? _revisionTransform(note, frame, owner, revision)
				: _transform?.Invoke(note, frame, owner) ?? note;

	private void ApplyPendingEvent(PendingEvent next, long now)
	{
		_pendingEvent = null;
		_applyingEvent = true;
		try
		{
			_validateNote?.Invoke(next.Note);
			NoteEvent note = TransformEvent(next.Note, now, next.Owner, next.Revision, next.ArrangementRootSource);
			ManualAuthoredNote? authored = null;
			PlaybackSession.RootArticulation? previous = null;
			if (note.PhysicalPlaybackOwner == 0 && note.Target.Kind == ChannelTargetKind.Physical)
			{
				for (int i = 0; i < note.Commands.Count && authored is null; i++)
					authored = note.Commands[i] switch
					{
						StartNoteCommand start => start.ManualAuthorship,
						BeginFlattenedSourceVolumeCommand begin => begin.ManualAuthorship,
						_ => null,
					};
				if (authored is not null)
				{
					previous = _session.CaptureRootArticulation(authored.Channel);
					// Only true stationary-cell replacement overrides NNA.
					// Do not cut prior gestures when an intentional repeated
					// onset belongs to this same capture. Recursive setup has
					// not yet reached the renderer or committed a PCM sample.
					if (!authored.HasStarted && _session.FindManualAuthoredArticulation(authored,
						priorCell: true) is { } supplanted)
						ApplyRecordingArticulationAction(supplanted, NoteDisplacementAction.Cut);
				}
			}
			_session.ApplyScopedEvent(
				next.Owner, note.Target, note.Commands,
				note.PhysicalPlaybackOwner);
			if (authored is not null
				&& _session.CaptureRootArticulation(authored.Channel) is { } articulation
				&& !articulation.Equals(previous))
			{
				_session.MarkManualAuthorship(articulation, authored);
				authored.HasStarted = true;
				if (authored.EnableBend && _session.EnableRootArticulationPitch(articulation))
					_session.SetRootArticulationPitch(articulation, authored.PitchRatio);
				if (authored.Release is { } release)
					ApplyRecordingArticulationAction(articulation, release);
			}
			if (next.RootEmission is RootRowEmission emission)
			{
				// Tag only a retained physical root start after real delivery,
				// not a suppressed onset or its recursively generated children.
				if (RecordingVisits is not null && note.PhysicalPlaybackOwner == 0
					&& note.Target.Kind == ChannelTargetKind.Physical)
					for (int i = 0; i < note.Commands.Count; i++)
						if (note.Commands[i] is StartNoteCommand or BeginFlattenedSourceVolumeCommand)
						{
							_session.MarkScheduledRootArticulation(note.Target.PhysicalChannel, emission);
							break;
						}
				RootRowEventApplied?.Invoke(emission, now, note);
			}
		}
		finally
		{
			_applyingEvent = false;
			FlushRetiredScopes();
		}
		// This event can start or end a voice before the next PCM
		// block boundary. Retain its real sample-frame deadline.
		_editorTraceBoundary?.Invoke(now);
	}

	public void Render(int frameCount, Span<float> destination)
		=> RenderCore(frameCount, destination, stopAtLogicalEnd: false);

	private int RenderCore(int frameCount, Span<float> destination,
		bool stopAtLogicalEnd)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (frameCount < 0)
			throw new ArgumentOutOfRangeException(nameof(frameCount));
		int channels = Format.ChannelCount;
		if (destination.Length != checked(frameCount * channels))
			throw new ArgumentException(
				"Destination must match the requested interleaved frames.",
				nameof(destination));
		long end = checked(_session.NextFrame + frameCount);
		int written = 0;
		while (_session.NextFrame < end)
		{
			long now = _session.NextFrame;
			if (!_producerBoundAcquisition)
				FindNextEvent(end);
			else if (!_complete && !_inputStopped)
			{
				CheckCancellation();
				if (_timeline.IsComplete || (_timeline.NextDeadline is TimeSpan due
					&& FrameTime.Ceiling(due, Format.SampleRate) <= now))
					FindNextEvent(now == long.MaxValue ? now : now + 1);
			}
			RefreshRecordingReservations();
			if (stopAtLogicalEnd && _complete)
			{
				long logicalEnd = FrameTime.Ceiling(
					_timeline.Elapsed, Format.SampleRate);
				if (logicalEnd <= now)
					break;
				end = Math.Min(end, logicalEnd);
			}

			if (_pendingEvent is { } next && next.Frame == now)
			{
				ApplyPendingEvent(next, now);
				continue;
			}

			if (_endInputAtNaturalCompletion && _complete && !_inputStopped && !_session.InputEnded
				&& FrameTime.Ceiling(_timeline.Elapsed, Format.SampleRate) <= now)
				EndInput();

			long boundary = end;
			if (_pendingEvent is { } future)
				boundary = Math.Min(boundary, future.Frame);
			if (_producerBoundAcquisition && !_complete && !_inputStopped
				&& _timeline.NextDeadline is TimeSpan manualDue)
				boundary = Math.Min(boundary, FrameTime.Ceiling(manualDue, Format.SampleRate));
			// F6-only presentation backpressure: render to the upcoming
			// due row/action boundary before looking ahead through more
			// silent rows. Unlike the audio event queue, this is metadata.
			if (_editorNextPositionBoundaryFrame?.Invoke() is long positionFrame
				&& positionFrame > now)
				boundary = Math.Min(boundary, positionFrame);
			if (_endInputAtNaturalCompletion && _complete && !_session.InputEnded && !_inputStopped)
				boundary = Math.Min(boundary,
					FrameTime.Ceiling(_timeline.Elapsed, Format.SampleRate));
			if (_editorTraceBoundary is not null
				&& (_editorTraceOriginCollectionEnabled?.Invoke() ?? true)
				&& _session.GetNextEditorOriginCompletionFrameExclusive(now)
					is long naturalEnd)
			{
				// Only editor-F6 rendering splits at a known actual
				// voice end. Ordinary PCM work stays on the original fast
				// path. The existing post-segment callback records the
				// transition at this precise sample-frame boundary.
				boundary = Math.Min(boundary, naturalEnd);
			}
			if (boundary <= now)
				throw new InvalidOperationException(
					"Incremental rendering could not advance its musical clock.");
			int count = checked((int)(boundary - now));
			// This is the first PCM segment of a newly acquired visit
			// only after all its due initial work (including recursive
			// tick-zero timing) has been processed at this frontier.
			if (RecordingVisits is not null)
				_timeline.PublishRecordingInitialTiming();
			_session.Render(now, count,
				destination.Slice(written * channels, count * channels));
			written += count;
			// We rendered up to (but not including) the next event's
			// ceiling frame. The last frame start, rounded down, is
			// therefore a real lower bound on the current visit's end.
			// Do not use NextFrame: a fractional row boundary can lie
			// strictly before that frame's mathematical start.
			if (RecordingVisits is { } history && _timeline.ActiveAutomaticVisitGeneration is long generation)
				history.PublishRenderedThrough(generation,
					FrameTime.FrameStartTime(_session.NextFrame - 1, Format.SampleRate));
			FlushVirtualFinalUses();
			// Detect natural voice retirement, completion of a flattened
			// producer, and release/fade, not just explicit Note commands.
			_editorTraceBoundary?.Invoke(_session.NextFrame);
		}
		_afterRender?.Invoke();
		return written;
	}

	/// <summary>The enclosing playback plan owns the timeline and session.</summary>
	public void Dispose()
	{
		if (_disposed)
			return;
		_disposed = true;
		ClearRecordingReservations();
		if (RecordingVisits is { } history)
		{
			history.Invalidate();
			_timeline.RecordingVisitBegan -= history.Commit;
			_timeline.RecordingVisitTimingProjected -= history.ProjectTiming;
			_timeline.RecordingVisitEnded -= history.End;
			_timeline.RecordingHeadEnded -= history.Finish;
		}
		_pendingEvent = null;
		_deferredStep = null;
		_timeline.ScopeRetired -= OnScopeRetired;
		_timeline.VirtualChannelFinalUse -= OnVirtualChannelFinalUse;
		_timeline.ScopeCanceled -= OnScopeCanceled;
		_timeline.RootPatternRowsEnded -= OnRootPatternRowsEnded;
		_session.FlattenedCompletionStoppedProducer -= OnFlattenedCompletionStoppedProducer;
	}
}

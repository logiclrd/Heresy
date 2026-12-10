using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

using Heresy.Core.Diagnostics;
using Heresy.Core.FmSynthesis;
using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;
using Heresy.Render.Configuration;
using Heresy.Render.Filters;
using Heresy.Render.Realtime;
using Heresy.Render.Playback;
using Heresy.Render.FmSynthesis;
using Heresy.Render.Samples;
using Heresy.Render.Sounds;
using Heresy.Render.Timing;
using Heresy.Scripting.Analysis;

namespace Heresy.Playback;

public sealed class PlaybackSourceCompilationException : InvalidOperationException
{
	public PlaybackSourceCompilationException(
		string message, IReadOnlyList<ScriptAnalysisDiagnostic> diagnostics)
		: base(message)
	{
		Diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
	}
	public IReadOnlyList<ScriptAnalysisDiagnostic> Diagnostics { get; }
}

/// <summary>
/// The realtime transport now uses exactly the same coroutine recursion
/// as offline rendering. All script execution, timing and PCM synthesis
/// happen on the SDL-owned dedicated PCM worker, not during Create().
/// </summary>
public sealed class PlaybackRequestAudioSourceFactory :
	IBackgroundPlaybackSourceFactory,
	IPlaybackPositionTimelineProvider,
	IPlaybackRuntimeDiagnosticReportProvider,
	IPlaybackOlderAudioReportProvider,
	ILiveSynthSourcePreparationFactory,
	IPlaybackPreparationSource
{
	private PlaybackPreparationState? _preparation;
	private PlaybackPreparationState? _completedPreparation;
	public PlaybackPreparationState? CompletedPreparation => Volatile.Read(ref _completedPreparation);
	private long _preparationGeneration;
	public PlaybackPreparationState? CurrentPreparation => Volatile.Read(ref _preparation);

	private PlaybackPreparationReporter BeginPreparation(SongDocumentSnapshot snapshot,
		bool includeSequencing, ObjectId? instrumentedSequence = null,
		ObjectId? instrumentedPattern = null)
	{
		Volatile.Write(ref _completedPreparation, null);
		return new(snapshot, Interlocked.Increment(ref _preparationGeneration),
			includeSequencing, instrumentedSequence, instrumentedPattern,
			state => Volatile.Write(ref _preparation, state),
			state => Volatile.Write(ref _completedPreparation, state));
	}
	// Called on a background preparation task while the transport owns
	// the command gate. Never called by Render or the native callback.
	internal PreparedManualSongRevision PrepareManualRevision(
		ManualPatternPlaybackRequest request, ManualPatternRowCapture gesture,
		PreparedManualSongRevision? previous)
	{
		using var progress = BeginPreparation(request.Snapshot, includeSequencing: false);
		var prepared = PreparedManualSongRevision.Prepare(gesture.Revision, previous,
			progress.ExpressionPreparation);
		progress.Complete();
		return prepared;
	}

	// F6-only presentation metadata. Enqueue values, not per-row/per-call
	// closures, while the incremental cursor is looking ahead.
	private readonly record struct QueuedEditorPatternPosition(
		TimeSpan At,
		ObjectId PatternId,
		int Row,
		ObjectId? SequenceId,
		int? SequenceEntryIndex,
		SequenceCallsite? ActionCallsite);

	private readonly Func<RenderConfiguration> _configurationSource;
	private readonly ISampleDataProvider _samples;
	private readonly object _gate = new();
	private readonly Dictionary<PlaybackRequest, LiveRecursiveSource>
		_active = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<PlaybackRequest, PlaybackPositionTimeline>
		_positions = new(ReferenceEqualityComparer.Instance);

	public PlaybackRequestAudioSourceFactory(RenderConfiguration configuration)
		: this(configuration, new InMemorySampleDataProvider()) { }

	public PlaybackRequestAudioSourceFactory(RenderConfiguration configuration,
		ISampleDataProvider sampleDataProvider)
		: this(() => configuration
			?? throw new ArgumentNullException(nameof(configuration)),
			sampleDataProvider) { }

	/// <summary>Capture the current render configuration independently for
	/// each new request, after the transport has stopped the previous audio
	/// session. A change never mutates a running snapshot.</summary>
	public PlaybackRequestAudioSourceFactory(Func<RenderConfiguration> configurationSource)
		: this(configurationSource, new InMemorySampleDataProvider()) { }

	public PlaybackRequestAudioSourceFactory(
		Func<RenderConfiguration> configurationSource,
		ISampleDataProvider sampleDataProvider)
	{
		_configurationSource = configurationSource
			?? throw new ArgumentNullException(nameof(configurationSource));
		_samples = sampleDataProvider ?? throw new ArgumentNullException(nameof(sampleDataProvider));
	}

	/// <summary>Compile a replacement Synth from a detached song revision.
	/// Run only on the playback control worker, never the PCM producer or SDL
	/// callback. The immutable sound owns nested prepared resources.</summary>
	public ISound PrepareLiveSynthSource(
		SongDocumentSnapshot snapshot, ObjectId sourceId)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		using var progress = BeginPreparation(snapshot, includeSequencing: false);
		if (!snapshot.Document.TryGet(sourceId, out SongObject? node)
			|| node is not FmSynthDefinition)
			throw new ArgumentException(
				"Live Synth publication requires an existing Synth source.",
				nameof(sourceId));
		RenderConfiguration configuration = _configurationSource()
			?? throw new InvalidOperationException(
				"The playback output configuration source returned null.");
		// Replacement Synth generations are prepared for live editing.
		// They must retain headroom for subsequent audition revisions.
		PlaybackSnapshotSoundResolver sounds = new(
			SongDocumentSnapshot.Create(snapshot.Document).Document,
			_samples, configuration.SampleRate,
			reserveSynthMultiHeadroom: true);
		sounds.PrepareDirectSources(progress.SlotPrepared, progress.ExpressionPreparation);
		if (!sounds.TryResolve(sourceId, mixdown: false, out ISound? result)
			|| result is not FmSynthSound)
			throw new InvalidOperationException(
				"Could not prepare the requested Synth revision.");
		progress.Complete();
		return result;
	}

	public IAudioOutputSource Create(PlaybackRequest request)
	{
		ArgumentNullException.ThrowIfNull(request);
		using var progress = BeginPreparation(request.Snapshot, includeSequencing: true,
			request is SequencePlaybackRequest sequenceRequest && sequenceRequest.EditorCallsiteSession.HasValue
				? sequenceRequest.SequenceId : null,
			request is PatternPlaybackRequest patternRequest && patternRequest.EditorCallsiteSession.HasValue
				? patternRequest.PatternId : null);
		RenderConfiguration configuration = _configurationSource()
			?? throw new InvalidOperationException(
				"The playback output configuration source returned null.");
		PreparedIncrementalPlaybackFactory factory = new(configuration, _samples)
		{
			SlotPrepared = progress.SlotPrepared,
			ExpressionPreparation = progress.ExpressionPreparation,
		};
		PreparedIncrementalPlaybackPlan plan;
		try
		{
			plan = request switch
			{
				SequencePlaybackRequest sequence => factory.Create(
					sequence.Snapshot, sequence.SequenceId,
					startOrder: sequence.StartPosition?.Order ?? 0,
					startRow: sequence.StartPosition?.Row,
					instrumentedSequenceId: sequence.EditorCallsiteSession.HasValue
						? sequence.SequenceId : null),
				PatternPlaybackRequest pattern => factory.Create(
					pattern.Snapshot, pattern.PatternId,
					startRow: pattern.StartRow,
					repeatPattern: pattern.Repeat,
					instrumentedPatternId: pattern.EditorCallsiteSession.HasValue
						? pattern.PatternId : null),
				ManualPatternPlaybackRequest { InitialGesture: { } gesture } manual =>
					factory.CreateRevisionAware(gesture.Revision, manual.SequenceId ?? manual.PatternId,
						manual.InitialSequenceEntryIndex, manual.InitialTiming?.Cancellation ?? default),
				ManualPatternPlaybackRequest manual => factory.Create(
					manual.Snapshot, manual.SequenceId ?? manual.PatternId, manualPattern: true,
					manualSequenceEntryIndex: manual.InitialSequenceEntryIndex),
				AdHocPlaybackRequest adHoc =>
					factory.CreateAdHoc(adHoc.Snapshot, adHoc.Schedule,
						reserveSynthMultiHeadroom: adHoc.ReserveSynthMultiHeadroom),
				_ => throw new NotSupportedException(
					$"Unsupported playback request: {request.GetType().Name}"),
			};
		}
		catch (ArgumentException error)
		{
			throw new PlaybackSourceCompilationException(
				$"Could not prepare recursive playback: {error.Message}",
				[new ScriptAnalysisDiagnostic(
					"HRS3001", ScriptDiagnosticSeverity.Error,
					error.Message, new ScriptSourceSpan(0, 0))]);
		}
		PlaybackPositionTimeline? positions = request is AdHocPlaybackRequest or ManualPatternPlaybackRequest
			? null : new PlaybackPositionTimeline(request switch
			{
				PatternPlaybackRequest pattern => pattern.EditorCallsiteSession,
				SequencePlaybackRequest sequence => sequence.EditorCallsiteSession,
				_ => null,
			});
		// Only editor-traced Script Patterns install this callback. Row
		// boundaries and scheduled actions must inherit the latest *actual*
		// voice snapshot rather than temporarily clearing the blue overlay.
		Action<HashSet<SequenceCallsite>, TimeSpan>? updateActiveEditorNotes = null;
		Func<long?>? nextEditorPositionBoundaryFrame = null;
		if (positions is not null)
		{
			if (request is SequencePlaybackRequest
				{ EditorCallsiteSession: long session })
			{
				// Keep source metadata with the actual order's row
				// activation, not the earlier Roslyn Play evaluation.
				plan.Timeline.EditorRowBegan +=
					(id, row, sequence, order, at, callsite) =>
						positions.Append(new PlaybackPositionTimelineEntry(at,
							new PlaybackPatternPosition(id, row, sequence, order)
							{
								EditorCallsiteSession =
									positions.EditorCallsiteTracingEnabled ? session : null,
								EditorPlayCallsite =
									positions.EditorCallsiteTracingEnabled ? callsite : null,
							}));
			}
			else if (request is PatternPlaybackRequest
				{ EditorCallsiteSession: long patternSession } patternTrace)
			{
				// Preserve all actions, not only the last emission on a row.
				// RowBegan is called again when a repeating Pattern loops;
				// no previous-cycle callsite must leak into the next cycle.
				List<SequenceCallsite> activeActions = [];
				// Published arrays are immutable; repeated activations from the
				// same authored callsite must not clone unchanged snapshots.
				SequenceCallsite[] actionSnapshot = [];
				SequenceCallsite[] activeNotes = [];
				int? activeRow = null;

				// Incremental cursor lookahead may report a future row or
				// delayed authored action before the PCM head reaches it.
				// Publishing that future timestamp immediately causes a
				// later post-event blue-note snapshot (at an earlier frame)
				// to violate the streamed timeline's chronological contract.
				// Keep only editor position changes pending; never defer the
				// audio events or alter their musical scheduling.
				PriorityQueue<QueuedEditorPatternPosition,
					(long Ticks, long Order)> pendingPositions = new();
				long nextPositionOrder = 0;
				// The first future due row acts as a soft render boundary.
				// Do not let a large PCM buffer accumulate all its silent rows.
				long nextPendingPositionFrame = long.MaxValue;
				int traceSampleRate = plan.Source.Format.SampleRate;
				void QueuePosition(QueuedEditorPatternPosition position)
				{
					// After leaving the Script editor, keep only musical
					// row-position tracking. No new authored action metadata.
					if (position.ActionCallsite is not null
						&& !positions.EditorCallsiteTracingEnabled)
						return;
					pendingPositions.Enqueue(position,
						(position.At.Ticks, nextPositionOrder++));
					long dueFrame = FrameTime.Ceiling(position.At, traceSampleRate);
					if (dueFrame > plan.Source.NextFrame
						&& dueFrame < nextPendingPositionFrame)
						nextPendingPositionFrame = dueFrame;
					// F6-only diagnostic; capture the burst/lookahead peak
					// before any due events are flushed. No retained journal.
					positions.RecordEditorPendingPositionCount(pendingPositions.Count);
				}
				void PublishPositionsThrough(TimeSpan when)
				{
					while (pendingPositions.TryPeek(out _, out var key)
						&& key.Ticks <= when.Ticks)
					{
						QueuedEditorPatternPosition pending =
							pendingPositions.Dequeue();
						if (!positions.EditorCallsiteTracingEnabled)
						{
							// A due row still updates transport position after the
							// editor has gone away; previously queued F6 action
							// spans are discarded without touching musical events.
							if (pending.ActionCallsite is null)
								positions.Append(new PlaybackPositionTimelineEntry(
									pending.At,
									new PlaybackPatternPosition(pending.PatternId,
										pending.Row, pending.SequenceId,
										pending.SequenceEntryIndex)));
							continue;
						}
						if (pending.ActionCallsite is { } callsite)
						{
							// Delayed authored actions activate on their
							// actual PCM deadline, potentially on a later row.
							int displayRow = activeRow ?? pending.Row;
							activeRow ??= displayRow;
							if (!activeActions.Contains(callsite))
							{
								activeActions.Add(callsite);
								actionSnapshot = activeActions.ToArray();
							}
							// Preserve an entry for every due activation, including
							// repeats from loops, but share the frozen membership
							// array with earlier entries when nothing has changed.
							positions.Append(new PlaybackPositionTimelineEntry(
								pending.At,
								new PlaybackPatternPosition(pending.PatternId,
									displayRow, null, null)
								{
									EditorCallsiteSession = patternSession,
									EditorPatternCallsite = callsite,
									EditorPatternCallsites = actionSnapshot,
									EditorActiveNoteCallsites = activeNotes,
								}));
						}
						else
						{
							activeRow = pending.Row;
							activeActions.Clear();
							actionSnapshot = [];
							positions.Append(new PlaybackPositionTimelineEntry(
								pending.At,
								new PlaybackPatternPosition(pending.PatternId,
									pending.Row, pending.SequenceId,
									pending.SequenceEntryIndex)
								{
									EditorCallsiteSession = patternSession,
									EditorActiveNoteCallsites = activeNotes,
								}));
						}
					}
					// The earliest entry has either been published or is
					// still due at this PCM boundary. Further queued rows
					// can establish their own future boundary on enqueue.
					nextPendingPositionFrame = long.MaxValue;
					if (pendingPositions.TryPeek(out _, out var nextPriority))
					{
						long frame = FrameTime.Ceiling(
							TimeSpan.FromTicks(nextPriority.Ticks), traceSampleRate);
						if (frame > plan.Source.NextFrame)
							nextPendingPositionFrame = frame;
					}
				}
				nextEditorPositionBoundaryFrame = () =>
					nextPendingPositionFrame == long.MaxValue
						? null : nextPendingPositionFrame;
				updateActiveEditorNotes = (next, at) =>
				{
					// Row/action metadata is visible only once the PCM clock
					// reaches it, and always before the voice-state update
					// at the same sample-frame boundary.
					PublishPositionsThrough(at);
					if (!positions.EditorCallsiteTracingEnabled)
						return;
					// Only a changed voice set allocates a frozen array and
					// appends a new position. Row/action entries share it.
					if (activeNotes.Length == next.Count
						&& next.SetEquals(activeNotes))
						return;
					activeNotes = next.Count == 0
						? [] : next.OrderBy(x => x.Start).ToArray();
					PlaybackPatternPosition? current = positions.GetPositionAt(at);
					if (current?.PatternId == patternTrace.PatternId)
						positions.Append(new PlaybackPositionTimelineEntry(at,
							current with { EditorActiveNoteCallsites = activeNotes }));
				};
				plan.Timeline.RowBegan += (id, row, sequence, order, at) =>
				{
					if (id != patternTrace.PatternId)
						return;
					QueuePosition(new QueuedEditorPatternPosition(
						at, id, row, sequence, order, null));
				};
				plan.Timeline.EditorPatternActionBegan += (id, row, at, callsite) =>
				{
					if (id != patternTrace.PatternId)
						return;
					QueuePosition(new QueuedEditorPatternPosition(
						at, id, row, null, null, callsite));
				};
			}
			else
			{
				plan.Timeline.RowBegan += (id, row, sequence, order, at) =>
					positions.Append(new PlaybackPositionTimelineEntry(at,
						new PlaybackPatternPosition(id, row, sequence, order)));
			}
		}
		if (updateActiveEditorNotes is not null)
		{
			// One scratch set per traced producer, reused at every exact
			// sample-frame boundary. The update callback publishes a new
			// immutable array only when the origins actually change.
			// Ordinary playback never installs this observer or set.
			HashSet<SequenceCallsite> scratch = [];
			plan.Source.SetEditorTraceBoundary(frame =>
			{
				if (positions?.EditorCallsiteTracingEnabled == true)
					plan.Source.Session.CollectActiveEditorNoteCallsites(scratch);
				// The producer still flushes due plain row positions after
				// the originating editor is gone, but it neither collects
				// expensive blue-voice snapshots nor records green spans.
				updateActiveEditorNotes(scratch, TimeSpan.FromSeconds(
					frame / (double)plan.Source.Format.SampleRate));
			}, () => positions?.EditorCallsiteTracingEnabled == true,
				nextEditorPositionBoundaryFrame);
		}
		// Empty ad-hoc requests are used as open-ended live event inputs.
		// Finite arrangements and nonempty scheduled auditions may retire
		// after the logical end AND all natural voice/filter tails finish.
		bool canCompleteNaturally = request switch
		{
			PatternPlaybackRequest pattern => !pattern.Repeat,
			SequencePlaybackRequest => true,
			AdHocPlaybackRequest adHoc => !adHoc.ReserveSynthMultiHeadroom && adHoc.Schedule.Count > 0,
			_ => false,
		};
		// Only open-ended interactive sources can remain attached while
		// sleeping. Finite arrangements use natural completion, and a
		// repeating Pattern is active even during authored silence.
		bool canBecomeIdle = request is ManualPatternPlaybackRequest
			|| (request is AdHocPlaybackRequest && !canCompleteNaturally);
		LiveRecursiveSource live = new(plan, positions, canCompleteNaturally, canBecomeIdle,
			request as ManualPatternPlaybackRequest,
			request is ManualPatternPlaybackRequest ? retired => RetireManualSource(request, retired) : null);
		try
		{
			if (request is ManualPatternPlaybackRequest initial)
			{
				if (initial.InitialGesture is { } gesture)
					live.EnqueueRevisionRow(gesture, initial.InitialTiming);
				else
					live.EnqueueManualRow(initial.InitialRow, initial.InitialTiming, initial.InitialSelectedChannel,
						initial.PatternId, initial.InitialSequenceEntryIndex, initial.InitialCapture);
			}
		}
		catch
		{
			live.Dispose();
			throw;
		}
		lock (_gate)
		{
			_active.Clear();
			_active[request] = live;
			_positions.Clear();
			if (positions is not null)
				_positions[request] = positions;
		}
		progress.Complete();
		return live;
	}

	// Manual requests have no final position timeline or natural completion
	// diagnostics to retain. Stop/dispose must not leave the initial
	// gesture and its forward revision chain rooted in this lookup.
	private void RetireManualSource(PlaybackRequest request, LiveRecursiveSource retired)
	{
		lock (_gate)
			if (_active.TryGetValue(request, out var current) && ReferenceEquals(current, retired))
				_active.Remove(request);
	}

	public bool TryTakePlaybackPositionTimeline(PlaybackRequest request,
		out PlaybackPositionTimeline? timeline)
	{
		lock (_gate)
			return _positions.Remove(request, out timeline);
	}

	/// <summary>Read a single producer-published count, not its mutable
	/// collection of PlaybackVoice objects, from the transport poll thread.</summary>
	public bool TryGetOlderAudioVoiceCount(PlaybackRequest request, out int count)
	{
		lock (_gate)
		{
			if (_active.TryGetValue(request, out LiveRecursiveSource? live))
			{
				count = live.OlderAudioVoiceCount;
				return true;
			}
		}
		count = 0;
		return false;
	}

	public bool TryTakeRuntimeDiagnostics(PlaybackRequest request,
		out SequencingDiagnostic[] diagnostics)
	{
		LiveRecursiveSource? live;
		lock (_gate)
			_active.TryGetValue(request, out live);
		if (live is not null)
		{
			diagnostics = live.DrainRuntimeDiagnostics();
			return diagnostics.Length > 0;
		}
		diagnostics = [];
		return false;
	}

	private sealed class LiveRecursiveSource(
		PreparedIncrementalPlaybackPlan plan,
		PlaybackPositionTimeline? positions, bool canCompleteNaturally, bool canBecomeIdle,
		ManualPatternPlaybackRequest? manualRequest, Action<LiveRecursiveSource>? onRetired) : ITimedLiveAudioOutputSource, IRevisionManualPatternAudioOutputSource, ILiveSynthSourceRevisionOutput,
		IFirPreparationAudioSource, ICooperativeRenderStop, ICommittedPlaybackSource, IRenderQuiescenceSource, INaturalPlaybackCompletion, IPlaybackCollectionDiagnostics, IDisposable
	{
		// Publication and note messages share FIFO ordering on the producer.
		private abstract record LiveAction;
		private sealed record NoteAction(LivePlaybackEvent Event,
			LiveEventTiming? Timing) : LiveAction;
		private sealed record RowAction(int Row, LiveEventTiming? Timing, int? SelectedChannel,
			ObjectId PatternId, int? SequenceEntryIndex, DataPatternDefinition.CapturedRow? Capture,
			ManualPatternRowCapture? Gesture = null) : LiveAction;

		private static LiveEventTiming? InputTiming(LiveAction action) => action switch
		{
			NoteAction note => note.Timing,
			RowAction row => row.Timing,
			_ => null,
		};
		private sealed record SynthAction(ObjectId Id, ISound Sound,
			bool ApplyToExistingVoices) : LiveAction;
		private readonly ConcurrentQueue<LiveAction> _commands = new();
		private readonly LiveEventFrameClock _liveClock = new();
		// One producer-owned pending command. Keep it across render calls;
		// never reorder a Synth publication around a future note.
		private LiveAction? _pendingAction;
		private long _pendingFrame;
		private readonly ConcurrentQueue<SequencingDiagnostic> _warnings = new();
		private int _olderAudioVoiceCount;
		private int _playbackComplete;
		private IRenderActivityObserver? _activityObserver;
		private bool _renderQuiescent;
		public bool IsRenderQuiescent => _renderQuiescent;

		public void SetRenderActivityObserver(IRenderActivityObserver observer)
		{
			if (canBecomeIdle) _activityObserver = observer;
		}

		private void SetQuiescent(bool quiescent)
		{
			if (_renderQuiescent == quiescent) return;
			_renderQuiescent = quiescent;
			_activityObserver?.RenderActivityChanged(this, quiescent);
		}
		public bool CanCompleteNaturally => canCompleteNaturally;
		public bool IsPlaybackComplete => Volatile.Read(ref _playbackComplete) != 0;
		public int OlderAudioVoiceCount => Volatile.Read(ref _olderAudioVoiceCount);
		public SequencingDiagnostic[] DrainRuntimeDiagnostics()
		{
			List<SequencingDiagnostic> messages = [];
			while (_warnings.TryDequeue(out SequencingDiagnostic? next))
				messages.Add(next);
			return [.. messages];
		}
		public AudioOutputFormat Format => plan.Source.Format;
		public PlaybackCollectionCounts GetCollectionCounts() => plan.Source.Session.GetCollectionCounts();

        public void AdoptPreparedFirControls()
            => plan.Source.Session.AdoptPreparedFirControls();

        public void QueuePendingFirControls(FirPreparationScheduler scheduler)
            => plan.Source.Session.QueuePendingFirControls(scheduler);

		public void EnqueueLiveEvent(ChannelTarget target,
			IReadOnlyList<NoteCommand> commands)
			=> EnqueueNote(target, commands, null);

		public void EnqueueTimedLiveEvent(ChannelTarget target,
			IReadOnlyList<NoteCommand> commands, LiveEventTiming timing)
			=> EnqueueNote(target, commands, timing);

		private void EnqueueNote(ChannelTarget target,
			IReadOnlyList<NoteCommand> commands, LiveEventTiming? timing)
		{
			ArgumentNullException.ThrowIfNull(commands);
			_commands.Enqueue(new NoteAction(
				new LivePlaybackEvent(target, commands.ToArray()),
				timing));
		}
		public void EnqueueManualRow(int row, LiveEventTiming? timing = null, int? selectedChannel = null,
			ObjectId? patternId = null, int? sequenceEntryIndex = null,
			DataPatternDefinition.CapturedRow? capture = null)
		{
			if (manualRequest is not { } request)
				throw new InvalidOperationException("The playback request is not a manual Pattern.");
			if (request.InitialGesture is not null)
				throw new InvalidOperationException("A revision-aware request requires a captured revision with every row.");
			if (request.SequenceId.HasValue && !patternId.HasValue)
				throw new ArgumentException("A Sequence delivery requires explicit Pattern identity.", nameof(patternId));
			ObjectId pattern = patternId ?? request.PatternId;
			if (!request.SequenceId.HasValue && pattern != request.PatternId)
				throw new ArgumentException("Delivery must belong to the original Pattern.", nameof(patternId));
			// This detached catalog is private to the live source. Do not
			// consult the producer's mutable cursor from the enqueue thread.
			ManualPatternPlaybackRequest.ValidateDelivery(plan.Snapshot.Document, pattern, row,
				selectedChannel, request.SequenceId, sequenceEntryIndex, capture);
			_commands.Enqueue(new RowAction(row, timing, selectedChannel, pattern, sequenceEntryIndex, capture));
		}

		public void EnqueueRevisionRow(ManualPatternRowCapture gesture, LiveEventTiming? timing = null)
		{
			ArgumentNullException.ThrowIfNull(gesture);
			if (manualRequest is not { InitialGesture: { } initial } request)
				throw new InvalidOperationException("The playback request is not a revision-aware manual Pattern.");
			if (!ReferenceEquals(initial.Revision.Metadata, gesture.Revision.Metadata)
				|| request.SequenceId != gesture.SequenceId
				|| (!request.SequenceId.HasValue && request.PatternId != gesture.Row.PatternId))
				throw new ArgumentException("Row does not belong to the installed compatible manual request.", nameof(gesture));
			// This is the enqueue thread, not the PCM producer. Reject
			// missing preparation before the gesture becomes a FIFO entry.
			_ = PreparedManualSongRevision.Require(gesture.Revision);
			var row = gesture.Row;
			ManualPatternPlaybackRequest.ValidateDelivery(plan.Snapshot.Document,
				row.PatternId, row.Row, row.SelectedChannel, gesture.SequenceId,
				gesture.SequenceEntryIndex, row);
			_commands.Enqueue(new RowAction(row.Row, timing, row.SelectedChannel,
				row.PatternId, gesture.SequenceEntryIndex, row, gesture));
		}

		public void EnqueueLiveSynthSource(ObjectId sourceId, ISound preparedSound)
		{
			ArgumentNullException.ThrowIfNull(preparedSound);
			_commands.Enqueue(new SynthAction(sourceId, preparedSound, false));
		}
		public void EnqueueLiveSynthParameters(ObjectId sourceId, ISound preparedSound)
		{
			ArgumentNullException.ThrowIfNull(preparedSound);
			_commands.Enqueue(new SynthAction(sourceId, preparedSound, true));
		}
		public void Render(int frameCount, Span<float> destination)
		{
			RenderLiveCommands(frameCount, destination);
			// The note list is owned by this producer. Publish only the
			// scalar aggregate, never expose mutable PCM-owned voice objects.
			Volatile.Write(ref _olderAudioVoiceCount,
				plan.Source.Session.CountOlderAudioVoices());
			// Drain in the same worker that owns sequencing diagnostics.
			// Transport/UI readers see only immutable queued records.
			while (plan.SequencingContext.Diagnostics.TryDequeue(
				out SequencingDiagnostic? message))
				_warnings.Enqueue(message);
			if (plan.Source.IsComplete && positions is not null)
				positions.Finish(plan.Source.LogicalDuration);
			if (canCompleteNaturally && plan.Source.IsComplete
				&& plan.Source.NextFrame >= FrameTime.Ceiling(plan.Source.LogicalDuration, Format.SampleRate)
				&& plan.Source.Session.IsAudioQuiescent)
				Volatile.Write(ref _playbackComplete, 1);
			// Only committed interactive sources install this observer. No
			// graph scan on ordinary playback or legacy pull. Once quiescent,
			// only an accepted command can make this source active again.
			if (_activityObserver is not null && !_renderQuiescent
				&& _pendingAction is null && _commands.IsEmpty
				&& plan.Source.IsAwaitingExternalInput)
				SetQuiescent(true);
		}
		private void RenderLiveCommands(int frameCount, Span<float> destination)
		{
			if (frameCount < 0 || destination.Length != checked(frameCount * Format.ChannelCount))
				throw new ArgumentException("Destination must match the requested interleaved frames.");
			int written = 0;
			while (written < frameCount)
			{
				long now = plan.Source.NextFrame;
				if (_pendingAction is null)
				{
					if (!_commands.TryDequeue(out _pendingAction))
					{
						plan.Source.Render(frameCount - written,
							destination[(written * Format.ChannelCount)..]);
						return;
					}
					_pendingFrame = now;
					if (InputTiming(_pendingAction) is LiveEventTiming timing)
					{
						if (timing.PreserveSpacing && !timing.Cancellation.IsCancellationRequested)
							_pendingFrame = _liveClock.Schedule(timing.InputTimestamp,
								Stopwatch.GetTimestamp(), now, Format.SampleRate);
					}
				}
				if (InputTiming(_pendingAction!) is LiveEventTiming pending
					&& pending.Cancellation.IsCancellationRequested)
				{
					_pendingAction = null;
					_liveClock.Reset();
					continue;
				}
				// A real accepted command makes a parked source active before
				// rendering any of its newly scheduled PCM. Cancelled actions
				// above never restart it. Existing timestamp cohorts retain
				// their relative deadlines; a later cohort anchors normally.
				if (_renderQuiescent) SetQuiescent(false);
				if (_pendingFrame > now)
				{
					int count = (int)Math.Min(frameCount - written, _pendingFrame - now);
					plan.Source.Render(count, destination.Slice(
						written * Format.ChannelCount, count * Format.ChannelCount));
					written += count;
					continue;
				}
				LiveAction action = _pendingAction!;
				_pendingAction = null;
				switch (action)
				{
					case NoteAction note:
						if (note.Timing is not LiveEventTiming { PreserveSpacing: true })
							_liveClock.Reset();
						plan.Source.ApplyLiveEvent(note.Event.Target, note.Event.Commands);
						break;
					case RowAction row:
						if (row.Timing is not LiveEventTiming { PreserveSpacing: true })
							_liveClock.Reset();
						plan.Source.DeliverManualRow(row.Row, row.SelectedChannel, row.PatternId,
							row.SequenceEntryIndex, row.Capture, row.Gesture?.Revision);
						break;
					case SynthAction synth:
						plan.AdoptPreparedLiveSynth(synth.Id, synth.Sound,
							synth.ApplyToExistingVoices);
						break;
				}
			}
		}

		public void CommitForBufferedPlayback()
			=> plan.SequencingContext.Cancellation.DetachExternalCancellation();

		public void BeginRetirement()
		{
			// Producer boundary; the serialized logical transport will no
			// longer send this source input. Leave existing voices and
			// authored sequencing intact, but drop pending live gestures.
			_pendingAction = null;
			_commands.Clear();
			_activityObserver = null;
			if (positions?.EditorCallsiteSession is long traceSession)
				positions.DisableEditorCallsiteTracing(traceSession);
		}

		public void RequestStop() => plan.Source.RequestStop();
		public void Dispose()
		{
			try { plan.Dispose(); }
			finally
			{
				_pendingAction = null;
				_commands.Clear();
				onRetired?.Invoke(this);
			}
		}
	}
}

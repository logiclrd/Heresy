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

using ManualCatalog = Heresy.Core.Objects.SongRevision<
	Heresy.Core.Patterns.DataPatternDefinition.FrozenContent,
	Heresy.Core.Objects.ManualSongRevisionBase>;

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
		PlaybackRequest request, ManualPatternRowCapture gesture,
		PreparedManualSongRevision? previous)
		=> PrepareManualRevision(request, gesture.Revision, previous);

	internal PreparedManualSongRevision PrepareManualRevision(
		PlaybackRequest request, ManualCatalog revision,
		PreparedManualSongRevision? previous)
	{
		using var progress = BeginPreparation(request.Snapshot, includeSequencing: false);
		var prepared = PreparedManualSongRevision.Prepare(revision, previous,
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
		if (request is ManualPatternPlaybackRequest { IndependentHold: true, InitialGesture: null })
			throw new ArgumentException("Independent Hold requires a revision-aware manual context.", nameof(request));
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
				SequencePlaybackRequest { AutomaticRevision: { } revision } sequence =>
					factory.CreateRevisionAwareAutomatic(revision, sequence.SequenceId,
						startOrder: sequence.StartPosition?.Order ?? 0,
						startRow: sequence.StartPosition?.Row,
						instrumentedSequenceId: sequence.EditorCallsiteSession.HasValue ? sequence.SequenceId : null),
				PatternPlaybackRequest { AutomaticRevision: { } revision } pattern =>
					factory.CreateRevisionAwareAutomatic(revision, pattern.PatternId,
						startRow: pattern.StartRow, repeatPattern: pattern.Repeat,
						instrumentedPatternId: pattern.EditorCallsiteSession.HasValue ? pattern.PatternId : null),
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
		PlaybackPositionTimeline? positions = request is AdHocPlaybackRequest or ManualPatternPlaybackRequest { InitialGesture: null }
			? null : new PlaybackPositionTimeline(request switch
			{
				PatternPlaybackRequest pattern => pattern.EditorCallsiteSession,
				SequencePlaybackRequest sequence => sequence.EditorCallsiteSession,
				_ => null,
			});
		if (positions is not null && request is ManualPatternPlaybackRequest)
			positions.PublishOrdinaryRows = false;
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
								ScriptRowCount = plan.Timeline.ActiveAutomaticVisit is { IsDataPattern: false } scriptVisit
									? scriptVisit.RowCount : null,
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
					if (id != patternTrace.PatternId && positions.EditorCallsiteTracingEnabled)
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
			else if (request.AutomaticRevision is not null || request is ManualPatternPlaybackRequest)
			{
				plan.Timeline.RootRowVisitBegan += visit =>
				{
					if (positions.PublishOrdinaryRows)
						positions.Append(new PlaybackPositionTimelineEntry(visit.StartTime,
							new PlaybackPatternPosition(visit.PatternId, visit.Row, visit.SequenceId, visit.SequenceEntryIndex)
							{ ScriptRowCount = visit.IsDataPattern ? null : visit.RowCount }));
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
		// Reserve the root-channel publication before the source is attached.
		// Geometry is part of manual preparation compatibility; a wider
		// Pattern in the same Sequence must not require producer allocation.
		double[]? manualVolumes = null;
		uint[]? manualSources = null;
		if (request is ManualPatternPlaybackRequest || request.AutomaticRevision is not null)
		{
			int channelCapacity = request.Snapshot.Document.Objects.Values
				.OfType<DataPatternDefinition>().Select(p => p.ChannelCount).DefaultIfEmpty().Max();
			manualVolumes = new double[channelCapacity];
			manualSources = new uint[channelCapacity];
			Array.Fill(manualVolumes, 1.0);
		}
		LiveRecursiveSource live = new(plan, positions, canCompleteNaturally, canBecomeIdle,
			request as ManualPatternPlaybackRequest,
			request is ManualPatternPlaybackRequest ? retired => RetireManualSource(request, retired) : null,
			manualVolumes, manualSources, automaticHead: request.AutomaticRevision is not null,
			initialRevision: request.AutomaticRevision ?? (request as ManualPatternPlaybackRequest)?.InitialGesture?.Revision);
		IAudioOutputSource output = live;
		try
		{
			live.InstallRecordingTargetResolution();
			if (request is ManualPatternPlaybackRequest { DeliverInitialRow: true } initial)
			{
				if (initial.InitialGesture is { } gesture)
					live.EnqueueRevisionRow(gesture, initial.InitialTiming);
				else
					live.EnqueueManualRow(initial.InitialRow, initial.InitialTiming, initial.InitialSelectedChannel,
						initial.PatternId, initial.InitialSequenceEntryIndex, initial.InitialCapture);
			}
			var holdRevision = request is ManualPatternPlaybackRequest { IndependentHold: true, InitialGesture: { } initialHold }
				? initialHold.Revision : request.AutomaticRevision;
			if (holdRevision is not null)
			{
				// Use a distinct recursive playback plan, not merely a virtual
				// ID in the manual renderer: authored virtual broadcasts, NNA,
				// global parameters and clock changes must not reach Hold.
				// Cold preparation of the second plan is deferred until the
				// first Hold onset on the control worker; no primary source
				// pays duplicate Source/script preparation until then.
				output = new IndependentPatternAuditionSource(live, holdRevision,
					() =>
				{
					var previewFactory = new PreparedIncrementalPlaybackFactory(configuration, _samples);
					var previewPlan = previewFactory.CreateAdHoc(request.Snapshot,
						new NoteScheduleBuilder().Freeze(), reserveSynthMultiHeadroom: true);
					return new LiveRecursiveSource(previewPlan, null, false, true, null, null, null, null);
				});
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
			if (positions is not null && request is not ManualPatternPlaybackRequest)
				_positions[request] = positions;
		}
		progress.Complete();
		return output;
	}

	// A prepared or retiring source can still be held in this catalogue.
	// Ask about the controller's exact attached request, and read only
	// that source's producer-published scheduling scalar.
	internal bool IsSchedulingAutomaticRows(PlaybackRequest request)
	{
		lock (_gate)
			return _active.TryGetValue(request, out var source) && source.IsSchedulingAutomaticRows;
	}

	// Read immutable source identity/configuration, never mutable timeline state.
	internal bool TryGetAutomaticHead(PlaybackRequest request, out long generation, out int sampleRate)
	{
		lock (_gate)
		{
			if (_active.TryGetValue(request, out var live) && live.AutomaticHeadGeneration is long head)
			{
				generation = head;
				sampleRate = live.Format.SampleRate;
				return true;
			}
		}
		generation = 0;
		sampleRate = 0;
		return false;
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

	internal PlaybackPositionTimeline? GetActivePositionTimeline(PlaybackRequest request)
	{
		lock (_gate)
			return _active.TryGetValue(request, out var source) ? source.Positions : null;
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

	/// <summary>Read the latest producer-published root note Volume of this
	/// exact manual request. This never enters mutable renderer state, primes
	/// authored rows, or waits for queued input to be applied.</summary>
	public bool TryReadManualChannelVolume(PlaybackRequest request,
		int channel, out double volume)
	{
		lock (_gate)
			if (_active.TryGetValue(request, out LiveRecursiveSource? live))
				return live.TryReadManualChannelVolume(channel, out volume);
		volume = 1.0;
		return false;
	}

	internal bool TryReadOrdinaryChannel(PlaybackRequest request, ObjectId pattern, ObjectId? sequence,
		int width, int channel, out double volume, out ObjectId source)
	{
		lock (_gate)
			if (_active.TryGetValue(request, out var live))
				return live.TryReadOrdinaryChannel(pattern, sequence, width, channel, out volume, out source);
		volume = 1.0;
		source = ObjectId.None;
		return false;
	}

	/// <summary>Published Source selection from the same root sequencing
	/// context that delivers ordinary manual rows; no mutable map access
	/// from the UI.</summary>
	internal bool TryGetRecordingHistory(PlaybackRequest request,
		out RecordingVisitHistory? history, out int sampleRate)
	{
		lock (_gate)
			if (_active.TryGetValue(request, out LiveRecursiveSource? live))
			{
				history = live.RecordingHistory;
				sampleRate = live.Format.SampleRate;
				return history is not null;
			}
		history = null;
		sampleRate = 0;
		return false;
	}

	internal bool TryTrackRecordingTarget(PlaybackRequest request, RecordingTargetDecision decision)
	{
		lock (_gate)
			return _active.TryGetValue(request, out LiveRecursiveSource? live)
				&& live.TryTrackRecordingTarget(decision);
	}

	internal RecordingPerformedNote? TryStartPerformedRecordingNote(
		PlaybackRequest request, RecordingTargetDecision decision,
		int channel, StartNoteCommand start, bool selectSource, bool enableBend)
	{
		lock (_gate)
			return _active.TryGetValue(request, out LiveRecursiveSource? live)
				? live.TryStartPerformedRecordingNote(decision, channel, start, selectSource, enableBend) : null;
	}

	internal bool TryPerformRecordingLifecycle(PlaybackRequest request,
		RecordingTargetDecision decision, int channel, NoteDisplacementAction action)
	{
		lock (_gate)
			return _active.TryGetValue(request, out LiveRecursiveSource? live)
				&& live.TryPerformRecordingLifecycle(decision, channel, action);
	}

	public bool TryReadManualChannelSource(PlaybackRequest request,
		int channel, out ObjectId source)
	{
		lock (_gate)
			if (_active.TryGetValue(request, out LiveRecursiveSource? live))
				return live.TryReadManualChannelSource(channel, out source);
		source = ObjectId.None;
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

	/// <summary>Two distinct musical authorities under one committed output
	/// attachment. The control thread queues input into its selected lane;
	/// the PCM owner alone renders/observes them. A successful Pause MIDI
	/// onset contributes its actual renderer volume to logical channel
	/// capture, without changing the manual lane's voice or effects.</summary>
	private sealed class IndependentPatternAuditionSource(
		LiveRecursiveSource manual, ManualCatalog initial,
		Func<LiveRecursiveSource> createHold) :
		IRevisionManualPatternAudioOutputSource, IPatternHoldAudioOutputSource, IRecordingHeadAudioOutputSource,
		IFirPreparationAudioSource, ICooperativeRenderStop, ICommittedPlaybackSource,
		IRenderQuiescenceSource, IRenderActivityObserver, IPlaybackCollectionDiagnostics,
		INaturalPlaybackCompletion, ITimedLiveAudioOutputSource, ILiveSynthSourceRevisionOutput, IDisposable
	{
		private const int ScratchFrames = 1024;
		private readonly float[] _scratch = new float[checked(ScratchFrames * manual.Format.ChannelCount)];
		// Installed by the serialized non-render control owner. The PCM
		// owner observes the completely prepared lane at a block boundary.
		private LiveRecursiveSource? _hold;
		private LiveRecursiveSource? _observedHold;
		private IRenderActivityObserver? _observer;
		private bool _quiescent;
		private int _holdSubmission, _renderedHoldSubmission;
		public AudioOutputFormat Format => manual.Format;
		public bool IsRenderQuiescent => _quiescent;

		// Preserve finite ordinary completion, but do not truncate a
		// still-sounding independent preview merely because the score ended.
		public bool CanCompleteNaturally => manual.CanCompleteNaturally;
		public bool IsPlaybackComplete => manual.IsPlaybackComplete
			&& (Volatile.Read(ref _hold) is not { } hold
				|| Volatile.Read(ref _holdSubmission) == Volatile.Read(ref _renderedHoldSubmission)
				&& hold.IsRenderQuiescent);

		// Preserve the primary source's previously available interfaces.
		// Explicit Pattern Hold alone targets the separate preview lane.
		public void EnqueueLiveEvent(ChannelTarget target, IReadOnlyList<NoteCommand> commands)
			=> manual.EnqueueLiveEvent(target, commands);
		public void EnqueueTimedLiveEvent(ChannelTarget target, IReadOnlyList<NoteCommand> commands, LiveEventTiming timing)
			=> manual.EnqueueTimedLiveEvent(target, commands, timing);
		public void EnqueueLiveSynthSource(ObjectId sourceId, ISound sound)
			=> manual.EnqueueLiveSynthSource(sourceId, sound);
		public void EnqueueLiveSynthParameters(ObjectId sourceId, ISound sound)
			=> manual.EnqueueLiveSynthParameters(sourceId, sound);

		public void EnqueueManualRow(int row, LiveEventTiming? timing = null,
			int? selectedChannel = null, ObjectId? patternId = null,
			int? sequenceEntryIndex = null, DataPatternDefinition.CapturedRow? capture = null)
			=> manual.EnqueueManualRow(row, timing, selectedChannel, patternId, sequenceEntryIndex, capture);

		public void EnqueueRevisionRow(ManualPatternRowCapture gesture, LiveEventTiming? timing = null)
			=> manual.EnqueueRevisionRow(gesture, timing);

		public void EnqueueRecordingCommand(RecordingHeadCommand command)
			=> manual.EnqueueRecordingCommand(command);

		public void EnqueuePatternHold(ChannelTarget target, IReadOnlyList<NoteCommand> commands,
			ManualPatternRowCapture? onset, LiveEventTiming? timing = null, int? patternEntryChannel = null)
		{
			if (target.Kind != ChannelTargetKind.Virtual)
				throw new ArgumentException("Hold requires an individually owned virtual note.", nameof(target));
			if (onset is not null)
			{
				if (!ReferenceEquals(initial.Metadata, onset.Revision.Metadata))
					throw new ArgumentException("Hold onset belongs to an incompatible revision.", nameof(onset));
				_ = PreparedManualSongRevision.Require(onset.Revision);
			}
			if (timing?.IsCancelled == true) return;
			if (commands.Count == 1 && commands[0] is ManualAuthoredNoteControlCommand)
			{
				// These gestures share the root row FIFO. They never enter
				// the separately prepared independent Hold renderer.
				manual.EnqueueNote(target, commands, timing);
				return;
			}
			var hold = Volatile.Read(ref _hold);
			if (hold is null)
			{
				if (onset is null) return;
				hold = createHold();
				if (timing?.IsCancelled == true)
				{
					hold.Dispose();
					return;
				}
				hold.CommitForBufferedPlayback();
				// Queue the initial event before publishing so the first
				// render cannot observe an apparently empty lane.
				hold.EnqueueNote(target, commands, timing, onset, patternEntryChannel);
				Interlocked.Increment(ref _holdSubmission);
				Volatile.Write(ref _hold, hold);
			}
			else
			{
				hold.EnqueueNote(target, commands, timing, onset, patternEntryChannel);
				Interlocked.Increment(ref _holdSubmission);
			}
		}

		public void Render(int frameCount, Span<float> destination)
		{
			if (frameCount < 0 || destination.Length != checked(frameCount * Format.ChannelCount))
				throw new ArgumentException("Destination must match the requested interleaved frames.");
			var hold = Volatile.Read(ref _hold);
			if (!ReferenceEquals(hold, _observedHold))
			{
				_observedHold = hold;
				if (_observer is not null && hold is not null)
				{
					hold.SetRenderActivityObserver(this);
					SetQuiescent(false);
				}
			}
			if (hold is null)
			{
				manual.Render(frameCount, destination);
				SetQuiescent(manual.IsRenderQuiescent);
				return;
			}
			// Snapshot before render. A concurrent submission is not
			// acknowledged as rendered until the next block, even if it
			// arrived immediately before the current block's final sample.
			int submitted = Volatile.Read(ref _holdSubmission);
			int channels = Format.ChannelCount;
			for (int offset = 0; offset < frameCount;)
			{
				int frames = Math.Min(ScratchFrames, frameCount - offset);
				Span<float> result = destination.Slice(offset * channels, frames * channels);
				Span<float> scratch = _scratch.AsSpan(0, result.Length);
				// The second lane may have been created later, so its
				// local frame zero is not the manual lane's frame zero.
				long holdFrameOffset = manual.NextFrame - hold.NextFrame;
				manual.Render(frames, result, publishManualState: false);
				scratch.Clear();
				hold.Render(frames, scratch, volumeOwner: manual.HasManualArrangement ? manual : null, frameOffset: holdFrameOffset);
				manual.PublishManualState();
				for (int i = 0; i < result.Length; i++)
					result[i] += scratch[i];
				offset += frames;
			}
			Volatile.Write(ref _renderedHoldSubmission, submitted);
			SetQuiescent(manual.IsRenderQuiescent && hold.IsRenderQuiescent);
		}

		public void AdoptPreparedFirControls()
		{
			manual.AdoptPreparedFirControls();
			Volatile.Read(ref _hold)?.AdoptPreparedFirControls();
		}
		public void QueuePendingFirControls(FirPreparationScheduler scheduler)
		{
			manual.QueuePendingFirControls(scheduler);
			Volatile.Read(ref _hold)?.QueuePendingFirControls(scheduler);
		}
		public void CommitForBufferedPlayback()
		{
			manual.CommitForBufferedPlayback();
			Volatile.Read(ref _hold)?.CommitForBufferedPlayback();
		}
		public void BeginRetirement()
		{
			_observer = null;
			manual.BeginRetirement();
			Volatile.Read(ref _hold)?.BeginRetirement();
		}
		public void SetRenderActivityObserver(IRenderActivityObserver observer)
		{
			_observer = observer;
			manual.SetRenderActivityObserver(this);
			_observedHold = Volatile.Read(ref _hold);
			_observedHold?.SetRenderActivityObserver(this);
		}
		public void RenderActivityChanged(IAudioOutputSource source, bool quiescent)
		{
			// Reactivate before rendering accepted input, but defer idle
			// notification until both lanes have rendered this block.
			if (!quiescent) SetQuiescent(false);
		}
		private void SetQuiescent(bool quiescent)
		{
			if (_quiescent == quiescent) return;
			_quiescent = quiescent;
			_observer?.RenderActivityChanged(this, quiescent);
		}
		public PlaybackCollectionCounts GetCollectionCounts()
		{
			var a = manual.GetCollectionCounts();
			var b = Volatile.Read(ref _hold)?.GetCollectionCounts() ?? default;
			return new(a.PhysicalChannels + b.PhysicalChannels,
				a.TargetedVirtualChannels + b.TargetedVirtualChannels,
				a.ScopedVirtualChannels + b.ScopedVirtualChannels,
				a.PhysicalFilters + b.PhysicalFilters,
				a.TargetedVirtualFilters + b.TargetedVirtualFilters,
				a.ScopedVirtualFilters + b.ScopedVirtualFilters,
				a.GlobalVolumeSlides + b.GlobalVolumeSlides);
		}

		public void RequestStop()
		{
			manual.RequestStop();
			Volatile.Read(ref _hold)?.RequestStop();
		}
		public void Dispose()
		{
			try { manual.Dispose(); }
			finally { Volatile.Read(ref _hold)?.Dispose(); }
		}
	}

	private sealed class LiveRecursiveSource(
		PreparedIncrementalPlaybackPlan plan,
		PlaybackPositionTimeline? positions, bool canCompleteNaturally, bool canBecomeIdle,
		ManualPatternPlaybackRequest? manualRequest, Action<LiveRecursiveSource>? onRetired,
		double[]? manualVolumes, uint[]? manualSources, bool automaticHead = false, ManualCatalog? initialRevision = null) : ITimedLiveAudioOutputSource, IRevisionManualPatternAudioOutputSource, ILiveSynthSourceRevisionOutput, IRecordingHeadAudioOutputSource,
		IFirPreparationAudioSource, ICooperativeRenderStop, ICommittedPlaybackSource, IRenderQuiescenceSource, INaturalPlaybackCompletion, IPlaybackCollectionDiagnostics, IDisposable
	{
		// Publication and note messages share FIFO ordering on the producer.
		private abstract record LiveAction;
		private sealed record NoteAction(LivePlaybackEvent Event,
			LiveEventTiming? Timing, ManualPatternRowCapture? Onset = null, int? PatternEntryChannel = null) : LiveAction;
		private sealed record RowAction(int Row, LiveEventTiming? Timing, int? SelectedChannel,
			ObjectId PatternId, int? SequenceEntryIndex, DataPatternDefinition.CapturedRow? Capture,
			ManualPatternRowCapture? Gesture = null) : LiveAction;

		private static LiveEventTiming? InputTiming(LiveAction action) => action switch
		{
			NoteAction note => note.Timing,
			RowAction row => row.Timing,
			_ => null,
		};
		private sealed record RecordingAction(RecordingHeadCommand Command) : LiveAction;
		private sealed record RecordingTargetAction(RecordingTargetDecision Decision) : LiveAction;
		private sealed record PerformedStartAction(RecordingPerformedNote Note) : LiveAction;
		private sealed record PerformedLifecycleAction(RecordingTargetDecision Decision,
			int Channel, NoteDisplacementAction Action) : LiveAction;
		private sealed record PerformedSupplantAction(RecordingPerformedNote Note, bool RequiresGeneration) : LiveAction;
		private sealed record PerformedMoveAction(RecordingPerformedNote Note, RootRowVisit Destination) : LiveAction;
		private sealed record PerformedPitchAction(RecordingPerformedNote Note) : LiveAction;
		private sealed record PerformedReleaseAction(RecordingPerformedNote Note,
			NoteDisplacementAction Action) : LiveAction;
		private sealed record SynthAction(ObjectId Id, ISound Sound,
			bool ApplyToExistingVoices) : LiveAction;
		private readonly ConcurrentQueue<LiveAction> _commands = new();
		private readonly LiveEventFrameClock _liveClock = new();
		// Actual admitted Hold note volume, retained even after Note Off.
		// Allocated with the manual context, owned exclusively by the PCM
		// producer. Not document history and not a UI-side velocity cache.
		private readonly record struct HeldVolume(long Frame, double Value);
		private readonly HeldVolume?[]? _heldVolumes = manualVolumes is null ? null : new HeldVolume?[manualVolumes.Length];

		public bool TracksPresentation => manualRequest is not null || AutomaticHeadGeneration.HasValue;
		private long _automaticHeadGeneration = automaticHead ? plan.Timeline.ActiveAutomaticGeneration ?? 0 : 0;
		internal long? AutomaticHeadGeneration
		{
			get
			{
				long head = Volatile.Read(ref _automaticHeadGeneration);
				return head == 0 ? null : head;
			}
		}
		private uint _manualArrangement = (manualRequest?.SequenceId ?? manualRequest?.PatternId ?? ObjectId.None).Value;
		internal bool HasManualArrangement => Volatile.Read(ref _manualArrangement) != 0;
		internal long NextFrame => plan.Source.NextFrame;
		internal PlaybackPositionTimeline? Positions => positions;

		// Initialize before attachment; subsequently only the PCM owner
		// publishes changes. Unlike completion this becomes false as soon
		// as automatic traversal ends/parks, even with audible tails.
		private int _schedulingAutomaticRows = plan.Timeline.ActiveAutomaticGeneration.HasValue ? 1 : 0;
		internal bool IsSchedulingAutomaticRows => Volatile.Read(ref _schedulingAutomaticRows) != 0;
		private void PublishRowSchedulingState()
			{
			if (plan.Timeline.ActiveAutomaticGeneration is long head)
				Volatile.Write(ref _automaticHeadGeneration, head);
			Volatile.Write(ref _schedulingAutomaticRows, plan.Timeline.ActiveAutomaticGeneration.HasValue ? 1 : 0);
		}
		internal RecordingVisitHistory? RecordingHistory => plan.Source.RecordingVisits;

		// Only unresolved decisions need producer tracking. All storage
		// belongs to the prepared manual source; a bounded admission count
		// covers both the FIFO and the producer's pending array.
		private const int MaximumPendingRecordingTargets = 512;
		private readonly RecordingTargetDecision?[]? _recordingTargets = initialRevision is null
			? null : new RecordingTargetDecision?[MaximumPendingRecordingTargets];
		private int _recordingTargetCount, _recordingTargetsInFlight, _recordingTargetsRetired;

		// Exact press tokens span the input FIFO and producer-owned active
		// press array. The limit covers both queued and actual presses;
		// each token can queue at most one release.
		private const int MaximumPerformedPresses = 512;
		private readonly RecordingPerformedNote?[]? _performedPresses = initialRevision is null
			? null : new RecordingPerformedNote?[MaximumPerformedPresses];
		private int _performedCount, _performedInFlight, _lifecycleInFlight;

		internal RecordingPerformedNote? TryStartPerformedRecordingNote(RecordingTargetDecision decision,
			int channel, StartNoteCommand start, bool selectSource, bool enableBend)
		{
			if (_performedPresses is null || Volatile.Read(ref _recordingTargetsRetired) != 0
				|| decision.Result.Availability == RecordingTargetAvailability.Unavailable)
				return null;
			if (Interlocked.Increment(ref _performedInFlight) > MaximumPerformedPresses)
			{
				Interlocked.Decrement(ref _performedInFlight);
				return null;
			}
			RecordingPerformedNote note = new(decision, channel, start, selectSource, EnqueuePerformedRelease, EnqueuePerformedSupplant, EnqueuePerformedMove, enableBend, EnqueuePerformedPitch);
			_commands.Enqueue(new PerformedStartAction(note));
			if (Volatile.Read(ref _recordingTargetsRetired) != 0)
			{
				note.SetStatus(RecordingPerformedNoteStatus.Retired);
				return null;
			}
			return note;
		}

		internal bool TryPerformRecordingLifecycle(RecordingTargetDecision decision,
			int channel, NoteDisplacementAction action)
		{
			if (_performedPresses is null || Volatile.Read(ref _recordingTargetsRetired) != 0
				|| decision.Result.Availability == RecordingTargetAvailability.Unavailable)
				return false;
			if (Interlocked.Increment(ref _lifecycleInFlight) > MaximumPerformedPresses)
			{
				Interlocked.Decrement(ref _lifecycleInFlight);
				return false;
			}
			_commands.Enqueue(new PerformedLifecycleAction(decision, channel, action));
			return Volatile.Read(ref _recordingTargetsRetired) == 0;
		}

		private void EnqueuePerformedRelease(RecordingPerformedNote note, NoteDisplacementAction action)
		{
			if (Volatile.Read(ref _recordingTargetsRetired) == 0)
				_commands.Enqueue(new PerformedReleaseAction(note, action));
		}

		private void EnqueuePerformedSupplant(RecordingPerformedNote note, bool requiresGeneration)
		{
			if (Volatile.Read(ref _recordingTargetsRetired) == 0)
				_commands.Enqueue(new PerformedSupplantAction(note, requiresGeneration));
		}

		private void EnqueuePerformedMove(RecordingPerformedNote note, RootRowVisit destination)
		{
			if (Volatile.Read(ref _recordingTargetsRetired) == 0)
				_commands.Enqueue(new PerformedMoveAction(note, destination));
		}

		private void EnqueuePerformedPitch(RecordingPerformedNote note)
		{
			if (Volatile.Read(ref _recordingTargetsRetired) == 0)
				_commands.Enqueue(new PerformedPitchAction(note));
		}

		private void ApplyPerformedPitch(RecordingPerformedNote note)
		{
			double ratio = note.ConsumePitchRatio();
			if (note.Articulation is { } articulation)
				plan.Source.Session.SetRootArticulationPitch(articulation, ratio);
		}

		private void ApplyPerformedSupplant(RecordingPerformedNote note, bool requiresGeneration)
		{
			// Unlike physical release, score replacement requires the
			// original admission's retained visit history. Disarming
			// alone does not retire already admitted correction rights.
			if (requiresGeneration && plan.Timeline.ActiveAutomaticVisitGeneration != note.Decision.Handle.Generation
				&& (plan.Timeline.ActiveAutomaticVisitGeneration.HasValue
					|| (plan.Timeline.PausedRecording?.Generation != note.Decision.Handle.Generation
						&& plan.Timeline.LastRecordingTermination?.Generation != note.Decision.Handle.Generation)))
				return;
			if (note.Articulation is { } articulation)
				plan.Source.ApplyRecordingArticulationAction(articulation, NoteDisplacementAction.Cut);
			note.Articulation = null;
			for (int i = 0; i < _performedCount; i++)
				if (ReferenceEquals(_performedPresses![i], note))
				{
					_performedPresses[i] = _performedPresses[--_performedCount];
					_performedPresses[_performedCount] = null;
					note.SetStatus(RecordingPerformedNoteStatus.Released);
					Interlocked.Decrement(ref _performedInFlight);
					break;
				}
		}

		private void ApplyPerformedStart(RecordingPerformedNote note)
		{
			try
			{
				if (!plan.Source.TryApplyRecordingRootStart(note.Decision, note.Channel, note.Start,
					out var articulation, note.SelectSource, note.Authorship))
				{
					note.SetStatus(RecordingPerformedNoteStatus.Rejected);
					Interlocked.Decrement(ref _performedInFlight);
					return;
				}
				note.Articulation = articulation;
				if (note.EnableBend && articulation is { } bendable)
					plan.Source.Session.EnableRootArticulationPitch(bendable);
				_performedPresses![_performedCount++] = note;
				note.SetStatus(RecordingPerformedNoteStatus.Started);
			}
			catch
			{
				AbandonPerformedStart(note);
				throw;
			}
		}

		private void ApplyPerformedRelease(RecordingPerformedNote note, NoteDisplacementAction action)
		{
			for (int i = 0; i < _performedCount; i++)
			{
				if (!ReferenceEquals(_performedPresses![i], note)) continue;
				if (note.Articulation is { } articulation)
					plan.Source.ApplyRecordingArticulationAction(articulation, action);
				// Retain the exact address on the bounded editor-owned
				// token after Off: a later conclusive same-visit Cut may
				// still have to address the displaced release tail.
				if (action == NoteDisplacementAction.Cut) note.Articulation = null;
				_performedPresses[i] = _performedPresses[--_performedCount];
				_performedPresses[_performedCount] = null;
				note.SetStatus(RecordingPerformedNoteStatus.Released);
				Interlocked.Decrement(ref _performedInFlight);
				return;
			}
		}

		private void RetirePerformedPresses(bool cut)
		{
			for (int i = 0; i < _performedCount; i++)
			{
				RecordingPerformedNote note = _performedPresses![i]!;
				if (cut && note.Articulation is { } articulation)
					plan.Source.ApplyRecordingArticulationAction(articulation, NoteDisplacementAction.Cut);
				note.Articulation = null;
				note.SetStatus(RecordingPerformedNoteStatus.Retired);
				_performedPresses[i] = null;
				Interlocked.Decrement(ref _performedInFlight);
			}
			_performedCount = 0;
		}

		private void AbandonPerformedStart(RecordingPerformedNote note)
		{
			note.SetStatus(RecordingPerformedNoteStatus.Retired);
			Interlocked.Decrement(ref _performedInFlight);
		}

		internal void InstallRecordingTargetResolution()
		{
			if (RecordingHistory is not null)
			{
				// The history was subscribed during plan preparation, so
				// each Begin/End is published before these callbacks run.
				// This is before the recursive scheduler emits the new row.
				plan.Timeline.RecordingVisitBegan += ResolveRecordingTargetsAtVisit;
				plan.Timeline.RecordingVisitEnded += ResolveRecordingTargetsAtVisitEnd;
				plan.Timeline.RecordingHeadEnded += ResolveRecordingTargetsAtTermination;
			}
		}

		internal bool TryTrackRecordingTarget(RecordingTargetDecision decision)
		{
			if (RecordingHistory is null || Volatile.Read(ref _recordingTargetsRetired) != 0)
				return false;
			if (Interlocked.Increment(ref _recordingTargetsInFlight) > MaximumPendingRecordingTargets)
			{
				Interlocked.Decrement(ref _recordingTargetsInFlight);
				return false;
			}
			_commands.Enqueue(new RecordingTargetAction(decision));
			// Retirement can race a control-thread enqueue. Never leave
			// an admitted result pending on an abandoned render graph.
			return Volatile.Read(ref _recordingTargetsRetired) == 0;
		}

		private void ResolveRecordingTargetsAtVisit(long generation, RootRowVisit visit) => ResolveRecordingTargets();
		private void ResolveRecordingTargetsAtVisitEnd(long generation, RootRowVisit visit, TimeSpan time)
			=> ResolveRecordingTargets();
		private void ResolveRecordingTargetsAtTermination(RecordingHeadTermination termination) => ResolveRecordingTargets();

		private void TrackRecordingTarget(RecordingTargetDecision decision)
		{
			if (decision.ResolveFromProducer().Availability == RecordingTargetAvailability.Pending)
				_recordingTargets![_recordingTargetCount++] = decision;
			else
				Interlocked.Decrement(ref _recordingTargetsInFlight);
		}

		private void ResolveRecordingTargets()
		{
			if (_recordingTargetCount == 0) return;
			int retained = 0;
			for (int i = 0; i < _recordingTargetCount; i++)
			{
				var decision = _recordingTargets![i]!;
				if (decision.ResolveFromProducer().Availability == RecordingTargetAvailability.Pending)
					_recordingTargets![retained++] = decision;
				else
					Interlocked.Decrement(ref _recordingTargetsInFlight);
			}
			Array.Clear(_recordingTargets!, retained, _recordingTargetCount - retained);
			_recordingTargetCount = retained;
		}

		private void AbandonRecordingTarget(RecordingTargetDecision decision)
		{
			decision.Abandon();
			Interlocked.Decrement(ref _recordingTargetsInFlight);
		}

		public void EnqueueRecordingCommand(RecordingHeadCommand command)
		{
			if (initialRevision is null
				|| command.IsOrdinaryCommand && !AutomaticHeadGeneration.HasValue
				|| command.Cancellation.IsCancellationRequested)
			{
				command.Complete(default);
				return;
			}
			if (command.Kind is RecordingHeadCommandKind.Start or RecordingHeadCommandKind.PublishRevision or RecordingHeadCommandKind.PublishAutomaticRevision
				&& (command.Revision is null || command.Revision.GetPreparedResource<PreparedManualSongRevision>() is null))
			{
				command.Complete(new(RecordingHeadCommandStatus.Rejected,
					Revision: RecordingRevisionPublication.NotPrepared));
				return;
			}
			_commands.Enqueue(new RecordingAction(command));
		}

		private void ApplyRecordingCommand(RecordingHeadCommand command)
		{
			if (command.Cancellation.IsCancellationRequested)
			{
				command.Complete(default);
				return;
			}
			if (!command.IsOrdinaryCommand
				&& (command.Kind != RecordingHeadCommandKind.Start
				&& plan.Timeline.ActiveRecordingGeneration != command.Generation
					&& !(command.Kind == RecordingHeadCommandKind.Invalidate
						&& (plan.Timeline.PausedRecording?.Generation == command.Generation
							|| plan.Timeline.ActiveRecordingGeneration is null
							&& plan.Timeline.LastRecordingTermination?.Generation == command.Generation))
				|| command.Kind == RecordingHeadCommandKind.Start
					&& plan.Timeline.ActiveRecordingGeneration.HasValue))
			{
				command.Complete(new(RecordingHeadCommandStatus.Stale));
				return;
			}
			try
			{
				switch (command.Kind)
				{
					case RecordingHeadCommandKind.ArmRecording:
						if (!plan.Source.TryArmRecording(command.Generation, command.ArrangementId,
							command.Traversal, command.Audible, out long armed,
							command.PatternId.IsNone ? null : command.PatternId, command.SequenceEntryIndex))
						{
							command.Complete(new(RecordingHeadCommandStatus.Rejected));
							break;
						}
						Volatile.Write(ref _manualArrangement, command.ArrangementId.Value);
						Volatile.Write(ref _canCompleteNaturally, 0);
						PublishRowSchedulingState();
						command.Complete(new(RecordingHeadCommandStatus.Accepted, armed,
							plan.Timeline.ActiveAutomaticRootInvocation!.Value, Visit: plan.Timeline.ActiveAutomaticVisit));
						break;
					case RecordingHeadCommandKind.PauseOrdinary:
						var parked = plan.Source.TryPauseOrdinary(command.Generation, command.ArrangementId,
							command.PatternId, command.SequenceEntryIndex);
						if (parked is not { } ordinaryPause)
						{
							command.Complete(new(RecordingHeadCommandStatus.Rejected));
							break;
						}
						Volatile.Write(ref _manualArrangement, command.ArrangementId.Value);
						Volatile.Write(ref _canCompleteNaturally, 0);
						PublishRowSchedulingState();
						if (positions is not null) positions.PublishOrdinaryRows = false;
						if (positions?.EditorCallsiteSession is long pauseTrace)
							positions.DisableEditorCallsiteTracing(pauseTrace);
						command.Complete(new(RecordingHeadCommandStatus.Accepted, ordinaryPause.Generation,
							ordinaryPause.Visit.RootInvocationId, ordinaryPause));
						break;
					case RecordingHeadCommandKind.DisarmRecording:
						if (!plan.Source.DisarmRecording(command.Generation, command.Traversal,
							command.ArrangementId.IsNone ? null : command.ArrangementId,
							command.SequenceEntryIndex, command.StandaloneCurrentPattern))
						{
							command.Complete(new(RecordingHeadCommandStatus.Rejected));
							break;
						}
						Volatile.Write(ref _manualArrangement, 0);
						Volatile.Write(ref _canCompleteNaturally, command.Traversal == RecordingTraversal.SequenceOneShot ? 1 : 0);
						PublishRowSchedulingState();
						if (positions is not null) positions.PublishOrdinaryRows = true;
						if (positions?.EditorCallsiteSession is long disarmTrace)
							positions.DisableEditorCallsiteTracing(disarmTrace);
						if (plan.Timeline.ActiveAutomaticVisit is { } disarmed)
							positions?.Append(new PlaybackPositionTimelineEntry(
								FrameTime.FrameStartTime(plan.Source.NextFrame, plan.Source.Format.SampleRate),
								new PlaybackPatternPosition(disarmed.PatternId, disarmed.Row, disarmed.SequenceId, disarmed.SequenceEntryIndex)
								{ ScriptRowCount = disarmed.IsDataPattern ? null : disarmed.RowCount }));
						command.Complete(new(RecordingHeadCommandStatus.Accepted, AutomaticHeadGeneration ?? 0,
							plan.Timeline.ActiveAutomaticRootInvocation!.Value, Visit: plan.Timeline.ActiveAutomaticVisit,
							SourceFrame: plan.Source.NextFrame));
						break;
					case RecordingHeadCommandKind.RetargetOrdinaryRoot:
						if (!plan.Source.TryRetargetOrdinaryRoot(command.Generation, command.ArrangementId,
							command.SequenceEntryIndex, command.Traversal, out var associated))
						{
							command.Complete(new(RecordingHeadCommandStatus.Rejected));
							break;
						}
						Volatile.Write(ref _canCompleteNaturally, command.Traversal == RecordingTraversal.SequenceOneShot ? 1 : 0);
						if (positions?.EditorCallsiteSession is long trace)
							positions.DisableEditorCallsiteTracing(trace);
						positions?.Append(new PlaybackPositionTimelineEntry(
							FrameTime.FrameStartTime(plan.Source.NextFrame, plan.Source.Format.SampleRate),
							new PlaybackPatternPosition(associated.PatternId, associated.Row,
								associated.SequenceId, associated.SequenceEntryIndex)
								{ ScriptRowCount = associated.IsDataPattern ? null : associated.RowCount }));
						command.Complete(new(RecordingHeadCommandStatus.Accepted, command.Generation,
							plan.Timeline.ActiveAutomaticRootInvocation!.Value));
						break;
					case RecordingHeadCommandKind.PublishAutomaticRevision:
						var automaticPublished = plan.Source.PublishAutomaticRevision(command.Generation,
							command.Publication, command.Revision!);
						command.Complete(new(automaticPublished == RecordingRevisionPublication.Accepted
							? RecordingHeadCommandStatus.Accepted : RecordingHeadCommandStatus.Rejected,
							command.Generation, Revision: automaticPublished));
						break;
					case RecordingHeadCommandKind.OrdinaryEntries:
						command.Complete(new(plan.Source.ApplyOrdinaryEntries(command.Generation, command.PatternId,
							command.ArrangementId.IsNone ? null : command.ArrangementId, command.ChannelCount,
							command.OrdinaryEntries!)
							? RecordingHeadCommandStatus.Accepted : RecordingHeadCommandStatus.Rejected,
							command.Generation));
						break;
					case RecordingHeadCommandKind.OrdinaryAuthoredControl:
						if (command.Generation != AutomaticHeadGeneration
							|| command.AuthoredControl is not { Count: 1 } controls
							|| controls[0] is not ManualAuthoredNoteControlCommand)
						{
							command.Complete(new(RecordingHeadCommandStatus.Stale));
							break;
						}
						plan.Source.ApplyLiveEvent(command.ControlTarget, controls);
						command.Complete(new(RecordingHeadCommandStatus.Accepted, command.Generation));
						break;
					case RecordingHeadCommandKind.Start:
						long root = plan.Source.StartAutomaticRootFromManual(command.Row,
							command.PatternId, command.SequenceEntryIndex, command.Revision,
							command.Traversal, command.Audible);
						Volatile.Write(ref _canCompleteNaturally, 0);
						PublishRowSchedulingState();
						long generation = plan.Timeline.ActiveRecordingGeneration
							?? plan.Timeline.LastRecordingTermination?.Generation
							?? throw new InvalidOperationException("Recording did not acquire a generation.");
						command.Complete(new(RecordingHeadCommandStatus.Accepted, generation, root));
						break;
					case RecordingHeadCommandKind.Pause:
						var pause = plan.Source.RequestRecordingPause();
						PublishRowSchedulingState();
						command.Complete(new(RecordingHeadCommandStatus.Accepted, command.Generation,
							pause.Visit.RootInvocationId, pause));
						break;
					case RecordingHeadCommandKind.Invalidate:
						RetirePerformedPresses(cut: true);
						plan.Source.InvalidateRecording();
						PublishRowSchedulingState();
						command.Complete(new(RecordingHeadCommandStatus.Accepted, command.Generation));
						break;
					case RecordingHeadCommandKind.Audibility:
						command.Complete(new(plan.Source.SetRecordingBackingAudible(command.Generation, command.Audible)
							? RecordingHeadCommandStatus.Accepted : RecordingHeadCommandStatus.Stale,
							command.Generation));
						break;
					case RecordingHeadCommandKind.Traversal:
						command.Complete(new(plan.Timeline.SetRecordingTraversal(command.Generation, command.Traversal)
							? RecordingHeadCommandStatus.Accepted : RecordingHeadCommandStatus.Stale,
							command.Generation));
						break;
					case RecordingHeadCommandKind.Jump:
						command.Complete(new(plan.Timeline.RequestRecordingJump(command.Generation,
							command.PatternId, command.Row, command.SequenceEntryIndex)
							? RecordingHeadCommandStatus.Accepted : RecordingHeadCommandStatus.Stale,
							command.Generation));
						break;
					case RecordingHeadCommandKind.PublishRevision:
						var published = plan.Source.PublishRecordingRevision(command.Generation,
							command.Publication, command.Revision!);
						PublishRowSchedulingState();
						if (published == RecordingRevisionPublication.Incompatible)
							RetirePerformedPresses(cut: true);
						command.Complete(new(published == RecordingRevisionPublication.Accepted
							? RecordingHeadCommandStatus.Accepted : RecordingHeadCommandStatus.Rejected,
							command.Generation, Revision: published));
						break;
					default:
						command.Complete(new(RecordingHeadCommandStatus.Rejected));
						break;
				}
			}
			catch (ArgumentException error)
			{
				command.Complete(new(RecordingHeadCommandStatus.Rejected, Error: error));
			}
			catch (Exception error)
			{
				// A real sequencer/renderer fault must also retire the
				// output, not masquerade as an unsuccessful edit.
				command.Complete(new(RecordingHeadCommandStatus.Rejected, Error: error));
				throw;
			}
		}

		// A deliberate different-row start or ordinary manual delivery
		// interrupts the resumable latch, but must not early-retire the
		// automatic row which is still executing to its natural boundary.
		private bool NeedsPauseBoundary(LiveAction action)
		{
			if (action is RowAction && plan.Timeline.ActiveRecordingGeneration.HasValue)
				plan.Source.RequestRecordingPause();
			if (!plan.Timeline.RecordingPauseBoundaryPending)
				return false;
			return action is RowAction || action is RecordingAction
				{ Command: { Kind: RecordingHeadCommandKind.Start } start }
				&& !plan.Source.CanResumeRecordingPause(start.Row, start.PatternId,
					start.SequenceEntryIndex, start.Revision);
		}

		private void AbandonPendingCommands(bool cutPerformed = false)
		{
			Volatile.Write(ref _recordingTargetsRetired, 1);
			if (_pendingAction is RecordingAction pending)
				pending.Command.Complete(default);
			else if (_pendingAction is RecordingTargetAction pendingTarget)
				AbandonRecordingTarget(pendingTarget.Decision);
			else if (_pendingAction is PerformedStartAction pendingNote)
				AbandonPerformedStart(pendingNote.Note);
			else if (_pendingAction is PerformedLifecycleAction)
				Interlocked.Decrement(ref _lifecycleInFlight);
			_pendingAction = null;
			while (_commands.TryDequeue(out LiveAction? action))
				if (action is RecordingAction recording)
					recording.Command.Complete(default);
				else if (action is RecordingTargetAction target)
					AbandonRecordingTarget(target.Decision);
				else if (action is PerformedStartAction performed)
					AbandonPerformedStart(performed.Note);
				else if (action is PerformedLifecycleAction)
					Interlocked.Decrement(ref _lifecycleInFlight);
			RetirePerformedPresses(cutPerformed);
			for (int i = 0; i < _recordingTargetCount; i++)
				AbandonRecordingTarget(_recordingTargets![i]!);
			if (_recordingTargetCount != 0)
				Array.Clear(_recordingTargets!, 0, _recordingTargetCount);
			_recordingTargetCount = 0;
		}

		internal void RememberHeldVolume(int channel, long frame, double volume)
		{
			if (_heldVolumes is not null && (uint)channel < (uint)_heldVolumes.Length)
				_heldVolumes[channel] = new(frame, volume);
		}
		// One producer-owned pending command. Keep it across render calls;
		// never reorder a Synth publication around a future note.
		private LiveAction? _pendingAction;
		private long _pendingFrame;
		private readonly ConcurrentQueue<SequencingDiagnostic> _warnings = new();
		private int _olderAudioVoiceCount;
		private int _playbackComplete;
		private IRenderActivityObserver? _activityObserver;
		private bool _renderQuiescent;
		public bool IsRenderQuiescent => Volatile.Read(ref _renderQuiescent);

		public void SetRenderActivityObserver(IRenderActivityObserver observer)
		{
			if (canBecomeIdle || initialRevision is not null) _activityObserver = observer;
		}

		private void SetQuiescent(bool quiescent)
		{
			if (_renderQuiescent == quiescent) return;
			Volatile.Write(ref _renderQuiescent, quiescent);
			_activityObserver?.RenderActivityChanged(this, quiescent);
		}
		private int _canCompleteNaturally = canCompleteNaturally ? 1 : 0;
		public bool CanCompleteNaturally => Volatile.Read(ref _canCompleteNaturally) != 0;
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

		internal void EnqueueNote(ChannelTarget target,
			IReadOnlyList<NoteCommand> commands, LiveEventTiming? timing,
			ManualPatternRowCapture? onset = null, int? patternEntryChannel = null)
		{
			ArgumentNullException.ThrowIfNull(commands);
			_commands.Enqueue(new NoteAction(
				new LivePlaybackEvent(target, commands.ToArray()),
				timing, onset, patternEntryChannel));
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
			if (initialRevision is null)
				throw new InvalidOperationException("The playback request is not revision-aware.");
			if (!ReferenceEquals(initialRevision.Metadata, gesture.Revision.Metadata)
				|| Volatile.Read(ref _manualArrangement) != (gesture.SequenceId ?? gesture.Row.PatternId).Value)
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
		public bool TryReadManualChannelVolume(int channel, out double volume)
		{
			if (manualVolumes is not null && (uint)channel < (uint)manualVolumes.Length)
			{
				volume = Volatile.Read(ref manualVolumes[channel]);
				return true;
			}
			volume = 1.0;
			return false;
		}

		public bool TryReadManualChannelSource(int channel, out ObjectId source)
		{
			if (manualSources is not null && (uint)channel < (uint)manualSources.Length)
			{
				source = new(Volatile.Read(ref manualSources[channel]));
				return true;
			}
			source = ObjectId.None;
			return false;
		}

		// Bounded producer publication. Geometry and scalar channel state
		// are one observation, so a concurrent order change cannot expose
		// a value from a different Pattern width or arrangement.
		private int _ordinaryStateVersion, _ordinaryWidth;
		private uint _ordinaryPattern, _ordinarySequence;

		internal bool TryReadOrdinaryChannel(ObjectId pattern, ObjectId? sequence, int width, int channel,
			out double volume, out ObjectId source)
		{
			if (manualVolumes is not null && manualSources is not null
				&& (uint)channel < (uint)manualVolumes.Length && (uint)channel < (uint)width)
			{
				for (int attempt = 0; attempt < 3; attempt++)
				{
					int version = Volatile.Read(ref _ordinaryStateVersion);
					if ((version & 1) != 0) continue;
					int actualWidth = Volatile.Read(ref _ordinaryWidth);
					uint actualPattern = Volatile.Read(ref _ordinaryPattern);
					uint actualSequence = Volatile.Read(ref _ordinarySequence);
					double level = Volatile.Read(ref manualVolumes[channel]);
					uint selection = Volatile.Read(ref manualSources[channel]);
					if (version != Volatile.Read(ref _ordinaryStateVersion)) continue;
					if (actualWidth == width && actualSequence == (sequence ?? ObjectId.None).Value
						&& (sequence.HasValue || actualPattern == pattern.Value))
					{
						volume = level;
						source = new(selection);
						return true;
					}
					break;
				}
			}
			volume = 1.0;
			source = ObjectId.None;
			return false;
		}

		internal void PublishManualState()
		{
			if (AutomaticHeadGeneration is long head && plan.Timeline.ActiveAutomaticGeneration.HasValue
				&& !plan.Timeline.ActiveRecordingGeneration.HasValue && manualVolumes is not null && manualSources is not null)
			{
				Interlocked.Increment(ref _ordinaryStateVersion);
				try
				{
					if (!plan.Timeline.TryGetOrdinaryRootGeometry(head, out var pattern, out var sequence,
						out int width) || width > manualVolumes.Length)
					{
						Volatile.Write(ref _ordinaryWidth, 0);
						return;
					}
					Volatile.Write(ref _ordinaryWidth, width);
					Volatile.Write(ref _ordinaryPattern, pattern.Value);
					Volatile.Write(ref _ordinarySequence, (sequence ?? ObjectId.None).Value);
					for (int channel = 0; channel < width; channel++)
					{
						Volatile.Write(ref manualVolumes[channel], plan.Source.Session.ReadRootNoteVolume(channel, out _));
						Volatile.Write(ref manualSources[channel], plan.SequencingContext.ChannelStates.TryGetPhysical(channel, out var state)
							? state!.CurrentSourceId.Value : 0U);
					}
				}
				finally { Interlocked.Increment(ref _ordinaryStateVersion); }
				return;
			}
			if (manualVolumes is not null)
				for (int channel = 0; channel < manualVolumes.Length; channel++)
				{
					double volume = plan.Source.Session.ReadRootNoteVolume(channel, out long manualFrame);
					if (_heldVolumes?[channel] is { } held)
					{
						// Later actual manual volume operations regain the
						// logical channel. Simultaneous events resolve in
						// the render order (manual then Hold).
						if (manualFrame > held.Frame)
							_heldVolumes![channel] = null;
						else
							volume = held.Value;
					}
					Volatile.Write(ref manualVolumes[channel], volume);
					if (manualSources is not null)
						Volatile.Write(ref manualSources[channel],
							plan.SequencingContext.ChannelStates.TryGetPhysical(channel, out var state)
								? state!.CurrentSourceId.Value : 0U);
				}
		}

		public void Render(int frameCount, Span<float> destination)
			=> Render(frameCount, destination, publishManualState: true);

		internal void Render(int frameCount, Span<float> destination, bool publishManualState = true,
			LiveRecursiveSource? volumeOwner = null, long frameOffset = 0)
		{
			ResolveRecordingTargets();
			RenderLiveCommands(frameCount, destination, volumeOwner, frameOffset);
			PublishRowSchedulingState();
			if (publishManualState) PublishManualState();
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
			if (CanCompleteNaturally && plan.Source.IsComplete
				&& plan.Source.NextFrame >= FrameTime.Ceiling(plan.Source.LogicalDuration, Format.SampleRate)
				&& plan.Source.Session.IsAudioQuiescent)
				Volatile.Write(ref _playbackComplete, 1);
			// Only committed interactive sources install this observer. No
			// graph scan on ordinary playback or legacy pull. Once quiescent,
			// only an accepted command can make this source active again.
			if ((canBecomeIdle || initialRevision is not null && !CanCompleteNaturally && !IsSchedulingAutomaticRows) && !_renderQuiescent
				&& _pendingAction is null && _commands.IsEmpty
				&& plan.Source.IsAwaitingExternalInput)
				SetQuiescent(true);
		}
		private void RenderLiveCommands(int frameCount, Span<float> destination,
			LiveRecursiveSource? volumeOwner, long frameOffset)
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
						if (timing.PreserveSpacing && !timing.IsCancelled)
							_pendingFrame = _liveClock.Schedule(timing.InputTimestamp,
								Stopwatch.GetTimestamp(), now, Format.SampleRate);
					}
				}
				if (InputTiming(_pendingAction!) is LiveEventTiming pending
					&& pending.IsCancelled)
				{
					_pendingAction = null;
					_liveClock.Reset();
					continue;
				}
				if (_pendingAction is RecordingAction canceled && canceled.Command.Cancellation.IsCancellationRequested)
				{
					canceled.Command.Complete(default);
					_pendingAction = null;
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
				if (NeedsPauseBoundary(_pendingAction!))
				{
					if (plan.Timeline.NextDeadline is not TimeSpan due)
						throw new InvalidOperationException("A pending recording pause has no row deadline.");
					long boundary = FrameTime.Ceiling(due, Format.SampleRate);
					if (boundary <= now)
					{
						plan.Source.ApplyEventsAtCurrentFrame();
						continue;
					}
					int count = (int)Math.Min(frameCount - written, boundary - now);
					plan.Source.Render(count, destination.Slice(
						written * Format.ChannelCount, count * Format.ChannelCount));
					written += count;
					continue;
				}
				var awaitingDecision = _pendingAction switch
				{
					PerformedStartAction awaiting => awaiting.Note.Decision,
					PerformedLifecycleAction awaiting => awaiting.Decision,
					_ => null,
				};
				if (awaitingDecision is not null
					&& awaitingDecision.ResolveFromProducer().Availability == RecordingTargetAvailability.Pending
					&& !awaitingDecision.HasPresentationEvidence)
				{
					// Keep FIFO press/release ordering while a new output
					// observation is required. No wait or UI round trip on
					// the PCM owner, and no wait for row/revision evidence.
					plan.Source.Render(frameCount - written,
						destination[(written * Format.ChannelCount)..]);
					return;
				}
				LiveAction action = _pendingAction!;
				_pendingAction = null;
				switch (action)
				{
					case NoteAction note:
						if (note.Timing is not LiveEventTiming { PreserveSpacing: true })
							_liveClock.Reset();
						plan.Source.ApplyLiveEvent(note.Event.Target, note.Event.Commands,
							note.Onset?.Revision);
						if (volumeOwner is not null && note.Onset is not null
							&& note.PatternEntryChannel is int logicalChannel
							&& plan.Source.Session.TryReadVirtualOnsetVolume(note.Event.Target, out double volume))
							volumeOwner.RememberHeldVolume(logicalChannel, now + frameOffset, volume);
						break;
					case RowAction row:
						if (row.Timing is not LiveEventTiming { PreserveSpacing: true })
							_liveClock.Reset();
						plan.Source.DeliverManualRow(row.Row, row.SelectedChannel, row.PatternId,
							row.SequenceEntryIndex, row.Capture, row.Gesture?.Revision);
						break;
					case PerformedStartAction performed:
						ApplyPerformedStart(performed.Note);
						break;
					case PerformedLifecycleAction lifecycle:
						try
						{
							plan.Source.TryApplyRecordingRootLifecycle(lifecycle.Decision,
								lifecycle.Channel, lifecycle.Action);
						}
						finally { Interlocked.Decrement(ref _lifecycleInFlight); }
						break;
					case PerformedReleaseAction release:
						ApplyPerformedRelease(release.Note, release.Action);
						break;
					case PerformedSupplantAction supplant:
						ApplyPerformedSupplant(supplant.Note, supplant.RequiresGeneration);
						break;
					case PerformedMoveAction move:
						plan.Source.MoveRecordingReservation(move.Note.Decision, move.Note.Channel, move.Destination, move.Note.Authorship);
						break;
					case PerformedPitchAction pitch:
						ApplyPerformedPitch(pitch.Note);
						break;
					case RecordingTargetAction target:
						TrackRecordingTarget(target.Decision);
						break;
					case RecordingAction recording:
						if (!recording.Command.IsOrdinaryCommand)
							_liveClock.Reset();
						ApplyRecordingCommand(recording.Command);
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
			AbandonPendingCommands(cutPerformed: true);
			if (manualRequest is not null)
				plan.Source.InvalidateRecording();
			_activityObserver = null;
			if (positions?.EditorCallsiteSession is long traceSession)
				positions.DisableEditorCallsiteTracing(traceSession);
		}

		public void RequestStop() => plan.Source.RequestStop();
		public void Dispose()
		{
			if (RecordingHistory is not null)
			{
				plan.Timeline.RecordingVisitBegan -= ResolveRecordingTargetsAtVisit;
				plan.Timeline.RecordingVisitEnded -= ResolveRecordingTargetsAtVisitEnd;
				plan.Timeline.RecordingHeadEnded -= ResolveRecordingTargetsAtTermination;
			}
			Volatile.Write(ref _schedulingAutomaticRows, 0);
			try { plan.Dispose(); }
			finally
			{
				AbandonPendingCommands();
				onRetired?.Invoke(this);
			}
		}
	}
}

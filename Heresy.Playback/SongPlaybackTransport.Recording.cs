using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;
using Heresy.Render.Realtime;

using ManualCatalog = Heresy.Core.Objects.SongRevision<
	Heresy.Core.Patterns.DataPatternDefinition.FrozenContent,
	Heresy.Core.Objects.ManualSongRevisionBase>;

namespace Heresy.Playback;

public sealed partial class SongPlaybackTransport
{
	private static long _nextRecordingContext;
	private long _recordingPublication;

	// An intent timestamp and an exclusive ingress cutoff are independent
	// of the producer's (possibly ahead-of-presentation) row acknowledgement.
	// The old history remains queryable for inputs admitted before normal
	// pause until replacement; a new handle never admits old timestamps.
	private sealed class RecordingAdmission(RecordingHeadHandle handle, long start)
	{
		public RecordingHeadHandle Handle { get; } = handle;
		private long _cutoff = long.MaxValue;
		public bool IsInvalidated => Volatile.Read(ref _cutoff) == long.MinValue;
		public bool Includes(long timestamp) => timestamp >= start && timestamp < Volatile.Read(ref _cutoff);
		public void Close(long timestamp)
		{
			long previous;
			do
			{
				previous = Volatile.Read(ref _cutoff);
				if (timestamp >= previous) return;
			} while (Interlocked.CompareExchange(ref _cutoff, timestamp, previous) != previous);
		}
	}

	private bool TryGetRecordingOwner(RecordingHeadHandle handle, out ManualAuditionOwner owner,
		out RecordingAdmission admission)
	{
		owner = Volatile.Read(ref _manualAudition)!;
		admission = owner is null ? null! : Volatile.Read(ref owner.Recording)!;
		return owner is not null && !owner.Input.IsCancellationRequested
			&& admission is not null && !admission.IsInvalidated && admission.Handle == handle
			&& ReferenceEquals(owner, Volatile.Read(ref _manualAudition));
	}

	private bool StillOwnsRecording(ManualAuditionOwner owner, RecordingAdmission admission)
		=> !owner.Input.IsCancellationRequested
			&& ReferenceEquals(owner, Volatile.Read(ref _manualAudition))
			&& ReferenceEquals(admission, Volatile.Read(ref owner.Recording));

	public async Task<RecordingHeadHandle?> StartRecordingAsync(SongDocument document, ObjectId patternId, int row,
		ObjectId? sequenceId = null, int? sequenceEntryIndex = null,
		RecordingTraversal traversal = RecordingTraversal.PatternRepeat, bool backingAudible = true)
	{
		ArgumentNullException.ThrowIfNull(document);
		long intent = Stopwatch.GetTimestamp();
		CancellationToken epoch = Volatile.Read(ref _liveInputEpoch).Token;
		// Pin the complete authoring revision before waiting for any async gate.
		// Script is not a cold start address, but may be an exact paused visit.
		ManualPatternRowCapture? gesture = null;
		ManualCatalog revision = document.CaptureManualSongRevision();
		if (revision.TryGet(patternId, out _))
		{
			gesture = document.CaptureManualPatternRow(patternId, row,
				sequenceId: sequenceId, sequenceEntryIndex: sequenceEntryIndex, allowBeforeStartRow: true);
			revision = gesture.Revision;
		}
		else if (!sequenceId.HasValue || !sequenceEntryIndex.HasValue || row < 0
			|| !revision.Metadata.TryGetObjectKind(patternId, out SongObjectKind kind)
			|| kind != SongObjectKind.Pattern)
			throw new ArgumentException("A valid Data row or a retained scripted occurrence is required.", nameof(patternId));

		await _commandGate.WaitAsync().ConfigureAwait(false);
		bool created = false;
		try
		{
			if (epoch.IsCancellationRequested || revision.Metadata.ManualPreparationRevision != document.ManualPreparationRevision)
				return null;
			if (_sourceFactory is not PlaybackRequestAudioSourceFactory factory)
				throw new NotSupportedException("The playback source factory does not expose recording visits.");
			var health = _controller.GetAudioHealth();
			if (_automaticOwner is { } ordinary && ReferenceEquals(ordinary.Document, document)
				&& health.IsActive && health.Fault is null
				&& ordinary.Ready && ordinary.State != AutomaticRevisionState.Incompatible
				&& CompatibleAutomaticGeometry(ordinary.Initial, revision))
			{
				// Publish the latest complete compatible catalog before
				// enabling admission. No ordinary worker can race this gate.
				var prepared = factory.PrepareManualRevision(ordinary.Request, revision, ordinary.LastPrepared);
				var published = await _controller.SendRecordingCommandAsync(ordinary.Request,
					new(RecordingHeadCommandKind.PublishAutomaticRevision, ordinary.Epoch)
					{
						Generation = ordinary.Generation, Publication = Interlocked.Increment(ref _recordingPublication),
						Revision = revision,
					}).ConfigureAwait(false);
				if (published.Status == RecordingHeadCommandStatus.Accepted
					&& !epoch.IsCancellationRequested
					&& revision.Metadata.ManualPreparationRevision == document.ManualPreparationRevision)
				{
					var armed = await _controller.SendRecordingCommandAsync(ordinary.Request,
						new(RecordingHeadCommandKind.ArmRecording, ordinary.Epoch)
						{
							Generation = ordinary.Generation, ArrangementId = sequenceId ?? patternId,
							PatternId = patternId, SequenceEntryIndex = sequenceEntryIndex,
							Traversal = traversal, Audible = backingAudible,
						}).ConfigureAwait(false);
					if (armed.Error is { } armError) throw armError;
					if (armed.Status == RecordingHeadCommandStatus.Accepted && !epoch.IsCancellationRequested)
					{
						var adopted = _manualAudition is { } retained && ReferenceEquals(retained.Request, ordinary.Request)
							? retained : new ManualAuditionOwner(document, ordinary.Request,
								CancellationTokenSource.CreateLinkedTokenSource(epoch));
						adopted.PatternId = patternId;
						adopted.SequenceId = sequenceId;
						adopted.LastPrepared = prepared;
						adopted.ManualAvailable = true;
						var adoptedHandle = new RecordingHeadHandle(adopted.ContextId, armed.Generation, armed.RootInvocationId);
						Volatile.Write(ref adopted.Recording, new RecordingAdmission(adoptedHandle, intent));
						Volatile.Write(ref _manualAudition, adopted);
						ResetAutomaticOwner(ordinary.Request);
						StopPositionTracking(keepAudioMonitoring: true);
						return adoptedHandle;
					}
				}
			}
			ManualAuditionOwner? compatible = null;
			if (_manualAudition is { ManualAvailable: true } existing && ReferenceEquals(existing.Document, document)
				&& existing.SequenceId == sequenceId
				&& (sequenceId.HasValue || existing.PatternId == patternId)
				&& ReferenceEquals(existing.InitialRevision?.Metadata, revision.Metadata)
				&& existing.IndependentHold && !existing.Input.IsCancellationRequested
				&& health.IsActive && health.Fault is null)
			{
				await PrepareRecordingRevisionAsync(existing, revision, factory).ConfigureAwait(false);
				if (PreparedManualSongRevision.Require(existing.InitialRevision!)
					.HasSameRecordingGeometry(PreparedManualSongRevision.Require(revision)))
					compatible = existing;
			}
			ManualAuditionOwner owner;
			if (compatible is not null)
				owner = compatible;
			else
			{
				if (gesture is null || epoch.IsCancellationRequested) return null;
				ResetManualAudition();
				_liveAuditionActive = false;
				_liveAuditionDocument = null;
				_preparedSynthRevisions.Clear();
				InvalidatePreparation();
				StopPositionTracking();
				var input = CancellationTokenSource.CreateLinkedTokenSource(epoch);
				var request = ManualPatternPlaybackRequest.CreateRevisionAware(gesture,
					new LiveEventTiming(intent, input.Token, false)) with
				{
					IndependentHold = true,
					DeliverInitialRow = false,
				};
				owner = new(document, request, input);
				Volatile.Write(ref _manualAudition, owner);
				created = true;
				await PrepareAsync(document, request.Snapshot,
					() => _controller.PlayAsync(request)).ConfigureAwait(false);
				owner.LastPrepared = revision.GetPreparedResource<PreparedManualSongRevision>();
				if (!epoch.IsCancellationRequested)
				{
					PublishPlaybackSnapshot(document, request.Snapshot.AudioRevision);
					lock (_positionGate) _diagnosticRequest = request;
					_positionTimer.Change(dueTime: 5, period: 20);
					PollAudioHealth();
					PollRuntimeDiagnostics();
				}
			}

			if (epoch.IsCancellationRequested || owner.Input.IsCancellationRequested
				|| revision.Metadata.ManualPreparationRevision != document.ManualPreparationRevision)
				return null;
			var result = await _controller.SendRecordingCommandAsync(owner.Request,
				new RecordingHeadCommand(RecordingHeadCommandKind.Start, owner.Input.Token)
				{
					PatternId = patternId, Row = row, SequenceEntryIndex = sequenceEntryIndex,
					Revision = revision, Traversal = traversal, Audible = backingAudible,
				}).ConfigureAwait(false);
			if (epoch.IsCancellationRequested || owner.Input.IsCancellationRequested) return null;
			if (result.Error is { } error) throw error;
			if (result.Status != RecordingHeadCommandStatus.Accepted) return null;
			RecordingHeadHandle handle = new(owner.ContextId, result.Generation, result.RootInvocationId);
			Volatile.Write(ref owner.Recording, new RecordingAdmission(handle, intent));
			return handle;
		}
		catch
		{
			// Do not retire an otherwise healthy compatible context for
			// rejected input; cold preparation failure does need retirement.
			if (created)
			{
				InvalidateLiveInput();
				InvalidatePreparation();
				ResetManualAudition();
				StopPositionTracking();
				try { await _controller.StopAsync().ConfigureAwait(false); }
				catch (Exception error) { Console.Error.WriteLine("Could not retire failed recording: " + error.Message); }
				PublishPlaybackSnapshot(null, 0);
				PollAudioHealth();
			}
			throw;
		}
		finally { _commandGate.Release(); }
	}

	private async Task PrepareRecordingRevisionAsync(ManualAuditionOwner owner, ManualCatalog revision,
		PlaybackRequestAudioSourceFactory factory)
	{
		var prepared = revision.GetPreparedResource<PreparedManualSongRevision>();
		if (prepared is null)
		{
			var previous = owner.LastPrepared;
			await PrepareAsync(owner.Document, owner.Request.Snapshot, async () =>
			{
				prepared = await Task.Run(() => factory.PrepareManualRevision(owner.Request, revision, previous))
					.ConfigureAwait(false);
			}).ConfigureAwait(false);
		}
		owner.LastPrepared = prepared;
	}

	public async Task<RecordingPause?> PauseRecordingAsync(RecordingHeadHandle handle)
	{
		long cutoff = Stopwatch.GetTimestamp();
		if (!TryGetRecordingOwner(handle, out var owner, out var admission)) return null;
		admission.Close(cutoff);
		await _commandGate.WaitAsync().ConfigureAwait(false);
		try
		{
			if (!StillOwnsRecording(owner, admission) || admission.IsInvalidated) return null;
			var result = await _controller.SendRecordingCommandAsync(owner.Request,
				new RecordingHeadCommand(RecordingHeadCommandKind.Pause, owner.Input.Token)
					{ Generation = handle.Generation }).ConfigureAwait(false);
			if (result.Error is { } error) throw error;
			return StillOwnsRecording(owner, admission) && !admission.IsInvalidated ? result.Pause : null;
		}
		finally { _commandGate.Release(); }
	}

	public async Task<RecordingPause?> PauseOrdinaryAsync(SongDocument document, ObjectId patternId,
		ObjectId? sequenceId = null, int? sequenceEntryIndex = null)
	{
		if (Volatile.Read(ref _automaticOwner) is not { } ordinary
			|| !ReferenceEquals(ordinary.Document, document)) return null;
		var revision = document.CaptureManualSongRevision();
		await _commandGate.WaitAsync().ConfigureAwait(false);
		try
		{
			if (!ReferenceEquals(_automaticOwner, ordinary) || ordinary.Epoch.IsCancellationRequested
				|| !ordinary.Ready || ordinary.State == AutomaticRevisionState.Incompatible
				|| !CompatibleAutomaticGeometry(ordinary.Initial, revision)
				|| _sourceFactory is not PlaybackRequestAudioSourceFactory factory) return null;
			var prepared = factory.PrepareManualRevision(ordinary.Request, revision, ordinary.LastPrepared);
			var published = await _controller.SendRecordingCommandAsync(ordinary.Request,
				new(RecordingHeadCommandKind.PublishAutomaticRevision, ordinary.Epoch)
				{
					Generation = ordinary.Generation, Publication = Interlocked.Increment(ref _recordingPublication),
					Revision = revision,
				}).ConfigureAwait(false);
			if (published.Status != RecordingHeadCommandStatus.Accepted || ordinary.Epoch.IsCancellationRequested)
				return null;
			var result = await _controller.SendRecordingCommandAsync(ordinary.Request,
				new(RecordingHeadCommandKind.PauseOrdinary, ordinary.Epoch)
				{
					Generation = ordinary.Generation, PatternId = patternId,
					ArrangementId = sequenceId ?? patternId, SequenceEntryIndex = sequenceEntryIndex,
				}).ConfigureAwait(false);
			if (result.Error is { } error) throw error;
			if (result.Pause is not { } pause || ordinary.Epoch.IsCancellationRequested) return null;
			var owner = _manualAudition is { } retained && ReferenceEquals(retained.Request, ordinary.Request)
				? retained : new ManualAuditionOwner(document, ordinary.Request,
					CancellationTokenSource.CreateLinkedTokenSource(ordinary.Epoch));
			owner.PatternId = patternId;
			owner.SequenceId = sequenceId;
			owner.LastPrepared = prepared;
			owner.ManualAvailable = true;
			Volatile.Write(ref _manualAudition, owner);
			ResetAutomaticOwner(ordinary.Request);
			StopPositionTracking(keepAudioMonitoring: true);
			return pause;
		}
		finally { _commandGate.Release(); }
	}

	public async Task<bool> DisarmRecordingAsync(RecordingHeadHandle handle, RecordingTraversal traversal,
		ObjectId? arrangement = null, bool standaloneCurrentPattern = false, int? occurrence = null)
	{
		long cutoff = Stopwatch.GetTimestamp();
		if (!TryGetRecordingOwner(handle, out var owner, out var admission)
			|| owner.InitialRevision is not { } initial) return false;
		admission.Close(cutoff);
		// Subscribe and capture on the initiating authoring thread, before
		// awaiting either preparation or PCM. Edits during the handoff are
		// coalesced while the ordinary owner is not yet ready.
		var ordinary = new AutomaticOwner(this, owner.Document, owner.Request, initial, owner.Input.Token);
		owner.Document.Changed += ordinary.Changed;
		CaptureAutomaticChange(ordinary, owner.Document.AudioRevision);
		bool installed = false;
		await _commandGate.WaitAsync().ConfigureAwait(false);
		try
		{
			if (!StillOwnsRecording(owner, admission) || admission.IsInvalidated
				|| !owner.ManualAvailable
				|| ordinary.State == AutomaticRevisionState.Incompatible
				|| _sourceFactory is not PlaybackRequestAudioSourceFactory factory)
				return false;
			var result = await _controller.SendRecordingCommandAsync(owner.Request,
				new(RecordingHeadCommandKind.DisarmRecording, owner.Input.Token)
				{
					Generation = handle.Generation, Traversal = traversal,
					ArrangementId = arrangement ?? ObjectId.None,
					StandaloneCurrentPattern = standaloneCurrentPattern, SequenceEntryIndex = occurrence,
				}).ConfigureAwait(false);
			if (result.Error is { } error) throw error;
			if (!StillOwnsRecording(owner, admission) || result.Status != RecordingHeadCommandStatus.Accepted)
				return false;
			owner.ManualAvailable = false;
			ordinary.UsesPresentationClock = _controller.HasPresentationClock(owner.Request);
			Volatile.Write(ref _automaticOwner, ordinary);
			installed = true;
			ActivateAutomaticOwner(ordinary);
			if (ordinary.State != AutomaticRevisionState.Incompatible
				&& factory.GetActivePositionTimeline(owner.Request) is { } timeline)
				StartPositionTracking(timeline, ordinary.SampleRate > 0
					? TimeSpan.FromSeconds(result.SourceFrame / (double)ordinary.SampleRate) : TimeSpan.Zero);
			return true;
		}
		finally
		{
			if (!installed) RetireAutomaticOwner(ordinary);
			_commandGate.Release();
		}
	}

	public async Task InvalidateRecordingAsync(RecordingHeadHandle handle)
	{
		if (!TryGetRecordingOwner(handle, out var owner, out var admission)) return;
		admission.Close(long.MinValue); // no historical ingress survives editor invalidation
		await _commandGate.WaitAsync().ConfigureAwait(false);
		try
		{
			if (!StillOwnsRecording(owner, admission)) return;
			await _controller.SendRecordingCommandAsync(owner.Request,
				new RecordingHeadCommand(RecordingHeadCommandKind.Invalidate, owner.Input.Token)
					{ Generation = handle.Generation }).ConfigureAwait(false);
			Volatile.Write(ref owner.Recording, null);
		}
		finally { _commandGate.Release(); }
	}

	public async Task<bool> SetRecordingBackingAudibleAsync(RecordingHeadHandle handle, bool audible)
	{
		await _commandGate.WaitAsync().ConfigureAwait(false);
		try
		{
			if (!TryGetRecordingOwner(handle, out var owner, out var admission)) return false;
			var result = await _controller.SendRecordingCommandAsync(owner.Request,
				new RecordingHeadCommand(RecordingHeadCommandKind.Audibility, owner.Input.Token)
					{ Generation = handle.Generation, Audible = audible }).ConfigureAwait(false);
			if (result.Error is { } error) throw error;
			return StillOwnsRecording(owner, admission) && !admission.IsInvalidated
				&& result.Status == RecordingHeadCommandStatus.Accepted;
		}
		finally { _commandGate.Release(); }
	}

	public async Task<bool> SetRecordingTraversalAsync(RecordingHeadHandle handle, RecordingTraversal traversal)
	{
		await _commandGate.WaitAsync().ConfigureAwait(false);
		try
		{
			if (!TryGetRecordingOwner(handle, out var owner, out var admission)) return false;
			var result = await _controller.SendRecordingCommandAsync(owner.Request,
				new RecordingHeadCommand(RecordingHeadCommandKind.Traversal, owner.Input.Token)
					{ Generation = handle.Generation, Traversal = traversal }).ConfigureAwait(false);
			return StillOwnsRecording(owner, admission) && !admission.IsInvalidated
				&& result.Status == RecordingHeadCommandStatus.Accepted;
		}
		finally { _commandGate.Release(); }
	}

	public async Task<bool> RequestRecordingJumpAsync(RecordingHeadHandle handle, ObjectId patternId,
		int row, int? sequenceEntryIndex = null)
	{
		await _commandGate.WaitAsync().ConfigureAwait(false);
		try
		{
			if (!TryGetRecordingOwner(handle, out var owner, out var admission)) return false;
			var result = await _controller.SendRecordingCommandAsync(owner.Request,
				new RecordingHeadCommand(RecordingHeadCommandKind.Jump, owner.Input.Token)
				{
					Generation = handle.Generation, PatternId = patternId,
					Row = row, SequenceEntryIndex = sequenceEntryIndex,
				}).ConfigureAwait(false);
			if (result.Error is { } error) throw error;
			return StillOwnsRecording(owner, admission) && !admission.IsInvalidated
				&& result.Status == RecordingHeadCommandStatus.Accepted;
		}
		finally { _commandGate.Release(); }
	}

	public async Task<RecordingRevisionPublication> PublishRecordingRevisionAsync(RecordingHeadHandle handle,
		SongDocument document)
	{
		if (!TryGetRecordingOwner(handle, out var owner, out var admission)
			|| !ReferenceEquals(owner.Document, document)) return RecordingRevisionPublication.Stale;
		ManualCatalog revision = document.CaptureManualSongRevision();
		long publication = Interlocked.Increment(ref _recordingPublication);
		await _commandGate.WaitAsync().ConfigureAwait(false);
		try
		{
			if (!StillOwnsRecording(owner, admission) || admission.IsInvalidated) return RecordingRevisionPublication.Stale;
			if (!ReferenceEquals(owner.InitialRevision?.Metadata, revision.Metadata))
			{
				admission.Close(long.MinValue);
				var retired = await _controller.SendRecordingCommandAsync(owner.Request,
					new RecordingHeadCommand(RecordingHeadCommandKind.Invalidate, owner.Input.Token)
						{ Generation = handle.Generation }).ConfigureAwait(false);
				return StillOwnsRecording(owner, admission) && retired.Status == RecordingHeadCommandStatus.Accepted
					? RecordingRevisionPublication.Incompatible : RecordingRevisionPublication.Stale;
			}
			if (_sourceFactory is not PlaybackRequestAudioSourceFactory factory) return RecordingRevisionPublication.NotPrepared;
			await PrepareRecordingRevisionAsync(owner, revision, factory).ConfigureAwait(false);
			if (!StillOwnsRecording(owner, admission) || admission.IsInvalidated) return RecordingRevisionPublication.Stale;
			var result = await _controller.SendRecordingCommandAsync(owner.Request,
				new RecordingHeadCommand(RecordingHeadCommandKind.PublishRevision, owner.Input.Token)
				{
					Generation = handle.Generation, Revision = revision, Publication = publication,
				}).ConfigureAwait(false);
			if (result.Error is { } error) throw error;
			if (result.Revision == RecordingRevisionPublication.Incompatible) admission.Close(long.MinValue);
			return StillOwnsRecording(owner, admission)
				&& (!admission.IsInvalidated || result.Revision == RecordingRevisionPublication.Incompatible)
				? result.Revision ?? RecordingRevisionPublication.Stale : RecordingRevisionPublication.Stale;
		}
		finally { _commandGate.Release(); }
	}

	private bool TryGetRecordingHistory(RecordingHeadHandle handle, out ManualAuditionOwner owner,
		out RecordingAdmission admission, out RecordingVisitHistory history, out int sampleRate)
	{
		history = null!;
		sampleRate = 0;
		if (!TryGetRecordingOwner(handle, out owner, out admission)
			|| _controller.GetAudioHealth() is { IsActive: false } or { Fault: not null }
			|| _sourceFactory is not PlaybackRequestAudioSourceFactory factory
			|| !factory.TryGetRecordingHistory(owner.Request, out var found, out sampleRate))
			return false;
		history = found!;
		return true;
	}

	public RecordingHeadSnapshot GetRecordingHeadSnapshot(RecordingHeadHandle handle)
	{
		if (!TryGetRecordingHistory(handle, out var owner, out var admission, out var history, out _))
			return default;
		var result = history.GetSnapshot(handle.Generation);
		return StillOwnsRecording(owner, admission) && !admission.IsInvalidated ? result : default;
	}

	public RecordingPresentationVisit LookupRecordingPosition(RecordingHeadHandle handle, long timestamp)
	{
		if (!TryGetRecordingHistory(handle, out var owner, out var admission, out var history, out int rate))
			return default;
		var result = history.LookupPosition(handle.Generation, _controller.LookupPresentation(owner.Request, timestamp), rate);
		return StillOwnsRecording(owner, admission) && !admission.IsInvalidated ? result : default;
	}

	public RecordingPresentationVisit GetLatestRecordingPosition(RecordingHeadHandle handle)
	{
		if (!TryGetRecordingHistory(handle, out var owner, out var admission, out var history, out int rate))
			return default;
		var result = history.LookupPosition(handle.Generation,
			_controller.LookupLatestPresentation(owner.Request), rate);
		return StillOwnsRecording(owner, admission) && !admission.IsInvalidated ? result : default;
	}

	public RootRowVisit? GetNaturalRecordingPredecessor(RecordingHeadHandle handle, RootRowVisit destination)
	{
		if (!TryGetRecordingHistory(handle, out var owner, out var admission, out var history, out _))
			return null;
		var result = history.GetNaturalPredecessor(handle.Generation, destination);
		return StillOwnsRecording(owner, admission) && !admission.IsInvalidated ? result : null;
	}

	public RecordingTarget LookupRecordingTarget(RecordingHeadHandle handle, long ingressTimestamp)
	{
		RecordingTarget unavailable = new(RecordingTargetAvailability.Unavailable, handle.Generation, null, false, false);
		if (!TryGetRecordingHistory(handle, out var owner, out var admission, out var history, out int rate)
			|| !admission.Includes(ingressTimestamp)) return unavailable;
		return LookupRecordingTarget(owner, admission, history, rate, ingressTimestamp);
	}

	// The pinned history and output ledger are the same authorities for
	// both callers. No source-factory lock or transport command gate here.
	private RecordingTarget LookupRecordingTarget(ManualAuditionOwner owner, RecordingAdmission admission,
		RecordingVisitHistory history, int rate, long ingressTimestamp)
	{
		var result = history.LookupPresentation(admission.Handle.Generation,
			_controller.LookupPresentation(owner.Request, ingressTimestamp), rate);
		return StillOwnsRecording(owner, admission) && admission.Includes(ingressTimestamp) ? result
			: new(RecordingTargetAvailability.Unavailable, admission.Handle.Generation, null, false, false);
	}

	public RecordingTargetDecision AdmitRecordingTarget(RecordingHeadHandle handle, long ingressTimestamp)
	{
		if (!TryGetRecordingHistory(handle, out var owner, out var admission, out var history, out int rate)
			|| !admission.Includes(ingressTimestamp))
			return new(handle, ingressTimestamp);
		var decision = new RecordingTargetDecision(handle, ingressTimestamp,
			() => _controller.LookupPresentation(owner.Request, ingressTimestamp),
			position => history.LookupPresentation(handle.Generation, position, rate),
			() => StillOwnsRecording(owner, admission) && admission.Includes(ingressTimestamp)
				&& _controller.GetAudioHealth() is { IsActive: true, Fault: null });
		if (decision.ResolveFromEditor().Availability == RecordingTargetAvailability.Pending
			&& (_sourceFactory is not PlaybackRequestAudioSourceFactory factory
				|| !factory.TryTrackRecordingTarget(owner.Request, decision)))
			decision.Abandon();
		return decision;
	}
	public RecordingPerformedNote? StartPerformedRecordingNote(RecordingTargetDecision decision,
		int channel, StartNoteCommand start, bool selectSource = true, bool enableBend = false)
	{
		ArgumentNullException.ThrowIfNull(decision);
		ArgumentNullException.ThrowIfNull(start);
		if (channel < 0 || start.SourceId.IsNone
			|| !TryGetRecordingOwner(decision.Handle, out var owner, out var admission)
			|| !admission.Includes(decision.IngressTimestamp)
			|| _sourceFactory is not PlaybackRequestAudioSourceFactory factory)
			return null;
		return factory.TryStartPerformedRecordingNote(owner.Request, decision, channel, start, selectSource, enableBend);
	}

	public bool PerformRecordingLifecycle(RecordingTargetDecision decision, int channel, NoteDisplacementAction action)
	{
		ArgumentNullException.ThrowIfNull(decision);
		if (channel < 0 || action is not (NoteDisplacementAction.Off or NoteDisplacementAction.Cut)
			|| !TryGetRecordingOwner(decision.Handle, out var owner, out var admission)
			|| !admission.Includes(decision.IngressTimestamp)
			|| _sourceFactory is not PlaybackRequestAudioSourceFactory factory)
			return false;
		return factory.TryPerformRecordingLifecycle(owner.Request, decision, channel, action);
	}

}

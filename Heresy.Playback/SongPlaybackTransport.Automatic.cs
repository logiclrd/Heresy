using System;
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
	private AutomaticOwner? _automaticOwner;

	/// <summary>Continue only an exact, compatible ordinary request. The
	/// producer, not the editor's presentation position, resolves F5.</summary>
	public async Task<bool> TryContinueSongAsync(SongDocument document)
	{
		ArgumentNullException.ThrowIfNull(document);
		if (!document.RootSequenceId.IsNone && _manualAudition is { ManualAvailable: true } manual
			&& ReferenceEquals(manual.Document, document)
			&& Volatile.Read(ref manual.Recording) is { } admission)
			return await DisarmRecordingAsync(admission.Handle, RecordingTraversal.SequenceOneShot,
				document.RootSequenceId).ConfigureAwait(false);
		if (document.RootSequenceId.IsNone || Volatile.Read(ref _automaticOwner) is not { } owner
			|| !ReferenceEquals(document, owner.Document))
			return false;
		ObjectId arrangement = document.RootSequenceId;
		try
		{
			await _commandGate.WaitAsync(owner.Epoch).ConfigureAwait(false);
			try
			{
				CancellationToken cancellation;
				lock (owner.Gate)
				{
					if (!owner.Ready || owner.Retired || owner.Epoch.IsCancellationRequested
						|| owner.State == AutomaticRevisionState.Incompatible
						|| !ReferenceEquals(Volatile.Read(ref _automaticOwner), owner))
						return false;
					cancellation = owner.PublicationCancellation.Token;
				}
				var result = await _controller.SendRecordingCommandAsync(owner.Request,
					new(RecordingHeadCommandKind.RetargetOrdinaryRoot, cancellation)
					{
						Generation = owner.Generation, ArrangementId = arrangement,
						Traversal = RecordingTraversal.SequenceOneShot,
					}).ConfigureAwait(false);
				return result.Status == RecordingHeadCommandStatus.Accepted
					&& !cancellation.IsCancellationRequested;
			}
			finally { _commandGate.Release(); }
		}
		catch (OperationCanceledException) when (owner.Epoch.IsCancellationRequested) { return false; }
	}


	// Called with the same control gate as row delivery/publication.
	// Never fall through to creating a manual root while an ordinary head
	// is active, even when the editor's mapping must be rejected.
	private async Task AuditionOrdinaryEntriesAsync(AutomaticOwner owner, SongDocument document,
		ManualPatternRowCapture gesture, CancellationToken admission)
	{
		CancellationToken publication;
		lock (owner.Gate)
		{
			if (!ReferenceEquals(owner.Document, document) || !owner.Ready || owner.Retired
				|| owner.State == AutomaticRevisionState.Incompatible
				|| !CompatibleAutomaticGeometry(owner.Initial, gesture.Revision))
				throw new InvalidOperationException("No compatible live root channel for the entered note.");
			publication = owner.PublicationCancellation.Token;
		}
		using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(publication, admission);
		var row = gesture.Row;
		var entries = row.CaptureOrdinaryNoteEntries();
		var result = await _controller.SendRecordingCommandAsync(owner.Request,
			new(RecordingHeadCommandKind.OrdinaryEntries, cancellation.Token)
			{
				Generation = owner.Generation, PatternId = row.PatternId,
				ArrangementId = gesture.SequenceId ?? ObjectId.None, ChannelCount = row.ChannelCount,
				OrdinaryEntries = entries,
			}).ConfigureAwait(false);
		if (result.Error is { } error) throw error;
		if (result.Status != RecordingHeadCommandStatus.Accepted && !cancellation.IsCancellationRequested)
			throw new InvalidOperationException("No compatible live root channel or Source for the entered note.");
	}

	// A nonauthoring Hold can use any compatible editor Pattern's
	// prepared Source, independent of the actual root's current occurrence.
	// It must never deliver rows, select a root channel or replace backing.
	private async Task AuditionOrdinaryHoldAsync(AutomaticOwner owner, SongDocument document,
		ManualPatternRowCapture gesture, LivePlaybackEvent evt, long timestamp, CancellationToken admission)
	{
		CancellationToken publication;
		PreparedManualSongRevision? previous;
		lock (owner.Gate)
		{
			if (!ReferenceEquals(owner.Document, document) || !owner.Ready || owner.Retired
				|| owner.State == AutomaticRevisionState.Incompatible
				|| !CompatibleAutomaticGeometry(owner.Initial, gesture.Revision))
				throw new InvalidOperationException("No compatible independent Hold Source for the current playback.");
			publication = owner.PublicationCancellation.Token;
			previous = owner.LastPrepared;
		}
		if (gesture.Revision.GetPreparedResource<PreparedManualSongRevision>() is null)
		{
			var factory = (PlaybackRequestAudioSourceFactory)_sourceFactory;
			await PrepareAsync(document, owner.Request.Snapshot, () => Task.Run(() =>
			{
				factory.PrepareManualRevision(owner.Request, gesture.Revision, previous);
			})).ConfigureAwait(false);
		}
		if (publication.IsCancellationRequested || admission.IsCancellationRequested)
			return;
		// Non-authoring Hold does not take over the ordinary root's live
		// channel volume/source memory, even if a logical channel was supplied.
		await _controller.SendPatternHoldAsync(owner.Request, evt.Target, evt.Commands,
			new LiveEventTiming(timestamp, publication, evt.InputTimestamp.HasValue, admission),
			gesture).ConfigureAwait(false);
	}

	private bool TryReadOrdinaryChannel(SongDocument document, ObjectId pattern, ObjectId? sequence,
		int channel, out double volume, out ObjectId source)
	{
		if (Volatile.Read(ref _automaticOwner) is { } owner && ReferenceEquals(owner.Document, document)
			&& _sourceFactory is PlaybackRequestAudioSourceFactory factory)
			lock (owner.Gate)
				if (owner.Ready && !owner.Retired && owner.State != AutomaticRevisionState.Incompatible
					&& !owner.Epoch.IsCancellationRequested && owner.Initial.TryGet(pattern, out var shape)
					&& factory.TryReadOrdinaryChannel(owner.Request, pattern, sequence, shape.ChannelCount,
						channel, out volume, out source)
					&& ReferenceEquals(owner, Volatile.Read(ref _automaticOwner)))
					return true;
		volume = 1.0;
		source = ObjectId.None;
		return false;
	}

	private sealed record AutomaticCandidate(ManualCatalog Revision, uint AudioRevision, long Publication);

	/// <summary>One ordinary head's exact authoring subscription. At most one
	/// candidate is pending and one is being prepared. Capture takes place
	/// at completed document mutations, not on a preparation/PCM worker.</summary>
	private sealed class AutomaticOwner(SongPlaybackTransport transport,
		SongDocument document, PlaybackRequest request, ManualCatalog initial,
		CancellationToken epoch)
	{
		public readonly object Gate = new();
		public SongDocument Document { get; } = document;
		public PlaybackRequest Request { get; } = request;
		public ManualCatalog Initial { get; } = initial;
		public CancellationToken Epoch { get; } = epoch;
		public CancellationTokenSource PublicationCancellation { get; } =
			CancellationTokenSource.CreateLinkedTokenSource(epoch);
		public AutomaticCandidate? Pending;
		public PreparedManualSongRevision? LastPrepared;
		public long Generation;
		public int SampleRate;
		public bool Ready, Retired, WorkerRunning;
		public bool UsesPresentationClock;
		public AutomaticRevisionState State;
		public uint AudioRevision = request.Snapshot.AudioRevision;

		public void Changed(object? sender, SongDocumentChangedEventArgs e)
			=> transport.CaptureAutomaticChange(this, e);
	}

	private AutomaticOwner? CaptureAutomaticOwner(ref PlaybackRequest request, SongDocument document)
	{
		if (_sourceFactory is not PlaybackRequestAudioSourceFactory
			|| request is not (PatternPlaybackRequest or SequencePlaybackRequest))
			return null;
		var initial = document.CaptureManualSongRevision();
		request = request with { AutomaticRevision = initial };
		var owner = new AutomaticOwner(this, document, request, initial, _liveInputEpoch.Token);
		document.Changed += owner.Changed;
		return owner;
	}

	private static bool CompatibleAutomaticGeometry(ManualCatalog initial, ManualCatalog next)
	{
		if (!ReferenceEquals(initial.Metadata, next.Metadata)
			|| initial.Objects.Count != next.Objects.Count)
			return false;
		foreach (var (id, item) in initial.Objects)
			if (!next.TryGet(id, out var shape)
				|| shape.RowCount != item.Value.RowCount || shape.ChannelCount != item.Value.ChannelCount)
				return false;
		return true;
	}

	private void CaptureAutomaticChange(AutomaticOwner owner, SongDocumentChangedEventArgs change)
		=> CaptureAutomaticChange(owner, change.AudioRevision);

	private void CaptureAutomaticChange(AutomaticOwner owner, uint audioRevision)
	{
		lock (owner.Gate)
		{
			if (owner.Retired || owner.Epoch.IsCancellationRequested
				|| owner.State == AutomaticRevisionState.Incompatible)
				return;
			try
			{
				var revision = owner.Document.CaptureManualSongRevision();
				if (!CompatibleAutomaticGeometry(owner.Initial, revision))
				{
					MarkAutomaticIncompatible(owner);
					return;
				}
				if (ReferenceEquals(revision, owner.Pending?.Revision)
					|| owner.Pending is null && ReferenceEquals(revision, owner.LastPrepared?.Revision)
					&& owner.State == AutomaticRevisionState.Current)
					return;
				owner.Pending = new(revision, audioRevision, Interlocked.Increment(ref _recordingPublication));
				owner.State = AutomaticRevisionState.Preparing;
			}
			catch (Exception)
			{
				// If capture itself fails we have no proof of structural
				// compatibility. Keep the old audio but withdraw its mapping.
				MarkAutomaticIncompatible(owner);
				return;
			}
			PublishAutomaticStatus(owner);
			ScheduleAutomaticWorker(owner);
		}
	}

	private void MarkAutomaticIncompatible(AutomaticOwner owner)
	{
		owner.State = AutomaticRevisionState.Incompatible;
		owner.Pending = null;
		owner.PublicationCancellation.Cancel();
		PublishAutomaticStatus(owner);
	}

	private void ActivateAutomaticOwner(AutomaticOwner owner)
	{
		lock (owner.Gate)
		{
			if (owner.Retired || owner.Epoch.IsCancellationRequested
				|| _sourceFactory is not PlaybackRequestAudioSourceFactory factory
				|| !factory.TryGetAutomaticHead(owner.Request, out owner.Generation, out owner.SampleRate))
				return;
			owner.LastPrepared = PreparedManualSongRevision.Require(owner.Initial);
			owner.Ready = true;
			PublishAutomaticStatus(owner);
			ScheduleAutomaticWorker(owner);
		}
	}

	// Owner.Gate held. Never hold it while waiting on preparation or PCM.
	private void ScheduleAutomaticWorker(AutomaticOwner owner)
	{
		if (!owner.Ready || owner.Retired || owner.WorkerRunning || owner.Pending is null
			|| owner.PublicationCancellation.IsCancellationRequested)
			return;
		owner.WorkerRunning = true;
		_ = Task.Run(() => PublishAutomaticChangesAsync(owner));
	}

	private async Task PublishAutomaticChangesAsync(AutomaticOwner owner)
	{
		try
		{
			while (true)
			{
				await _commandGate.WaitAsync(owner.PublicationCancellation.Token).ConfigureAwait(false);
				try
				{
					AutomaticCandidate candidate;
					lock (owner.Gate)
					{
						if (owner.Retired || owner.PublicationCancellation.IsCancellationRequested
							|| !ReferenceEquals(Volatile.Read(ref _automaticOwner), owner)
							|| owner.Pending is not { } pending)
							return;
						candidate = pending;
					}
					var factory = (PlaybackRequestAudioSourceFactory)_sourceFactory;
					PreparedManualSongRevision prepared;
					try
					{
						prepared = factory.PrepareManualRevision(owner.Request, candidate.Revision, owner.LastPrepared);
					}
					catch (Exception)
					{
						lock (owner.Gate)
						{
							if (owner.Retired || owner.PublicationCancellation.IsCancellationRequested)
								return;
							if (ReferenceEquals(owner.Pending, candidate))
							{
								owner.Pending = null;
								owner.State = AutomaticRevisionState.PreparationFailed;
								PublishAutomaticStatus(owner);
							}
						}
						continue;
					}
					lock (owner.Gate)
					{
						if (owner.Retired || owner.PublicationCancellation.IsCancellationRequested)
							return;
						if (!ReferenceEquals(owner.Pending, candidate))
							continue; // do not enqueue a superseded preparation
					}
					var result = await _controller.SendRecordingCommandAsync(owner.Request,
						new(RecordingHeadCommandKind.PublishAutomaticRevision, owner.PublicationCancellation.Token)
						{
							Generation = owner.Generation, Publication = candidate.Publication,
							Revision = candidate.Revision,
						}).ConfigureAwait(false);
					lock (owner.Gate)
					{
						if (owner.Retired || owner.PublicationCancellation.IsCancellationRequested)
							return;
						if (result.Revision == RecordingRevisionPublication.Incompatible)
						{
							MarkAutomaticIncompatible(owner);
							return;
						}
						if (result.Status == RecordingHeadCommandStatus.Accepted)
						{
							owner.LastPrepared = prepared;
							owner.AudioRevision = candidate.AudioRevision;
						}
						if (ReferenceEquals(owner.Pending, candidate))
						{
							owner.Pending = null;
							owner.State = result.Status == RecordingHeadCommandStatus.Accepted
								? AutomaticRevisionState.Current : AutomaticRevisionState.PreparationFailed;
						}
						PublishAutomaticStatus(owner);
					}
				}
				finally { _commandGate.Release(); }
			}
		}
		catch (OperationCanceledException) when (owner.PublicationCancellation.IsCancellationRequested) { }
		catch (Exception)
		{
			lock (owner.Gate)
			{
				if (!owner.Retired && !owner.PublicationCancellation.IsCancellationRequested)
				{
					owner.State = AutomaticRevisionState.PreparationFailed;
					owner.Pending = null;
					PublishAutomaticStatus(owner);
				}
			}
		}
		finally
		{
			lock (owner.Gate)
			{
				owner.WorkerRunning = false;
				if (owner.Retired)
					owner.PublicationCancellation.Dispose();
				else ScheduleAutomaticWorker(owner);
			}
		}
	}

	// Owner.Gate held; snapshots/position have their own lock. No caller
	// acquires Owner.Gate while holding _positionGate.
	private void PublishAutomaticStatus(AutomaticOwner owner)
	{
		if (!owner.Ready || owner.Retired || owner.Epoch.IsCancellationRequested)
			return;
		PlaybackSnapshotInfo state;
		lock (_positionGate)
		{
			if (!ReferenceEquals(_diagnosticRequest, owner.Request)
				|| !ReferenceEquals(Volatile.Read(ref _automaticOwner), owner)
				|| !ReferenceEquals(_currentPlaybackSnapshot.SourceDocument, owner.Document))
				return;
			state = _currentPlaybackSnapshot with
			{
				Generation = _currentPlaybackSnapshot.Generation + 1,
				AudioRevision = owner.AudioRevision,
				AutomaticRevision = owner.State,
			};
			_currentPlaybackSnapshot = state;
			if (owner.State == AutomaticRevisionState.Incompatible)
			{
				if (_positionTimeline?.EditorCallsiteSession is long trace)
					_positionTimeline.DisableEditorCallsiteTracing(trace);
				bool retired = RetirePositionTimelineLocked();
				_positionStopwatch.Stop();
				SetCurrentPlaybackPositionLocked(null, lifetimeChanged: retired);
				_positionTimer.Change(dueTime: 100, period: 100);
			}
		}
		NotifyPlaybackSnapshotChanged(state);
	}

	private void ResetAutomaticOwner(PlaybackRequest? expected = null)
	{
		var owner = Volatile.Read(ref _automaticOwner);
		if (owner is null || expected is not null && !ReferenceEquals(expected, owner.Request)
			|| !ReferenceEquals(Interlocked.CompareExchange(ref _automaticOwner, null, owner), owner))
			return;
		RetireAutomaticOwner(owner);
	}

	private static void RetireAutomaticOwner(AutomaticOwner owner)
	{
		lock (owner.Gate)
		{
			if (owner.Retired) return;
			owner.Retired = true;
			owner.Document.Changed -= owner.Changed;
			owner.Pending = null;
			owner.PublicationCancellation.Cancel();
			if (!owner.WorkerRunning)
				owner.PublicationCancellation.Dispose();
		}
	}
}

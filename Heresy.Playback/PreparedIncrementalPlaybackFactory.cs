using System;
using System.Threading;
using System.Collections.Generic;
using System.Linq;

using Heresy.Core.Diagnostics;
using Heresy.Core.Objects;
using Heresy.Core.Instruments;
using Heresy.Core.Filters;
using Heresy.Render.Instruments;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;
using Heresy.Core.Timing;
using Heresy.Render.Configuration;
using Heresy.Render.Playback;
using Heresy.Render.Samples;
using Heresy.Render.Realtime;
using Heresy.Render.Sounds;
using Heresy.Render.Timing;
using Heresy.Scripting.Compilation;

using ManualCatalog = Heresy.Core.Objects.SongRevision<
	Heresy.Core.Patterns.DataPatternDefinition.FrozenContent,
	Heresy.Core.Objects.ManualSongRevisionBase>;

namespace Heresy.Playback;

/// <summary>
/// Owns the snapshot-isolated recursive timeline, renderer and nested voices.
/// The same plan now powers production realtime transport and offline export.
/// </summary>
public sealed class PreparedIncrementalPlaybackPlan : IDisposable
{
	private bool _disposed;
	private BufferedAudioOutputSource? _renderingWorker;
	private readonly Action _disposePrivateMixdowns;
	private readonly PublishedLiveSynthResolver? _liveSynthResolver;

	internal PreparedIncrementalPlaybackPlan(
		SongDocumentSnapshot snapshot, IncrementalRecursiveTimeline timeline,
		PlaybackSession session, PreparedIncrementalAudioSource source,
		long rootInvocationId, Action disposePrivateMixdowns,
		SequencingContext sequencingContext,
		PublishedLiveSynthResolver? liveSynthResolver = null)
	{
		Snapshot = snapshot;
		Timeline = timeline;
		Session = session;
		Source = source;
		RootInvocationId = rootInvocationId;
		_disposePrivateMixdowns = disposePrivateMixdowns;
		SequencingContext = sequencingContext;
		_liveSynthResolver = liveSynthResolver;
	}

	/// <summary>Called only from the live PCM producer between events,
	/// never from the document UI or the native audio callback.</summary>
	internal void AdoptPreparedLiveSynth(ObjectId sourceId, ISound preparedSound,
		bool applyToExistingVoices = false)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (_liveSynthResolver is null)
			throw new InvalidOperationException(
				"This playback plan does not allow Synth publication.");
		if (applyToExistingVoices
			&& _liveSynthResolver.TryResolve(sourceId, mixdown: false,
				out ISound? previousSound)
			&& previousSound is not null)
			Session.AdoptLiveSynthParameters(sourceId, previousSound, preparedSound);
		_liveSynthResolver.Publish(sourceId, preparedSound);
	}

	public SongDocumentSnapshot Snapshot { get; }
	public IncrementalRecursiveTimeline Timeline { get; }
	public PlaybackSession Session { get; }
	public PreparedIncrementalAudioSource Source { get; }
	public long RootInvocationId { get; }
	public SequencingContext SequencingContext { get; }

	/// <summary>
	/// Start the dedicated worker that both generates notes and renders
	/// recursive PCM, publishing into a bounded callback-consumed ring.
	/// Stop audio callbacks before disposing the plan.
	/// </summary>
	public BufferedAudioOutputSource StartRendering(
		int capacityFrames, int blockFrames = 256)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (_renderingWorker is not null)
			throw new InvalidOperationException(
				"A recursive playback plan already has a PCM worker.");
		return _renderingWorker = new BufferedAudioOutputSource(
			Source, capacityFrames, Math.Min(blockFrames, capacityFrames));
	}

	public void Dispose()
	{
		if (_disposed)
			return;
		_disposed = true;
		// The buffered owner marks itself disposed before signaling the source,
		// so expected stop cancellation is not published as a worker fault.
		_renderingWorker?.Dispose();
		SequencingContext.Cancellation.RequestStop();
		Source.Dispose();
		Timeline.Dispose();
		_disposePrivateMixdowns();
	}
}

/// <summary>
/// Production recursive Pattern/Sequence execution as sample-accurate PCM,
/// using immutable song definitions, prepared scripts and decoded samples.
/// The coroutine advances on the dedicated rendering worker or export thread.
/// </summary>
public sealed class PreparedIncrementalPlaybackFactory
{
	/// <summary>
	/// An ad-hoc note schedule is already an ordered set of resolved commands;
	/// feed it into the ordinary incremental resolver as a temporary raw
	/// Pattern, rather than expanding nested sources greedily.
	/// </summary>
	private sealed class AdHocPattern : PatternDefinition,
		IIncrementalRawPatternNoteGenerator
	{
		private readonly NoteSchedule _schedule;
		public AdHocPattern(ObjectId id, NoteSchedule schedule)
			: base(id, "Live audition")
		{
			_schedule = schedule;
			RowCount = Math.Max(1, schedule.Count == 0 ? 1
				: (int)Math.Ceiling(schedule.Max(note => note.Offset.RowOffset)) + 1);
			ChannelCount = 64;
		}
		public IEnumerable<RawPatternStep> EnumerateRawSteps(SequencingContext context)
		{
			foreach (NoteEvent note in _schedule)
				yield return new RawPatternStep.Emit(note);
		}
	}

	private sealed class AdHocResolver(
		PreparedRoslynIncrementalScriptSources scripts, AdHocPattern transient)
		: IIncrementalInvocationResolver
	{
		public bool TryResolve(ObjectId id, out SongObject? source)
		{
			if (id == transient.Id)
			{
				source = transient;
				return true;
			}
			return scripts.TryResolve(id, out source);
		}
	}

	/// <summary>Bind an instrument's tone graph for one musical note.
	/// No mutable, shared resolver state or eager audio is retained.</summary>
	private sealed class InstrumentToneSoundResolver(
		Func<ObjectId, ISound?> resolve) : ISoundResolver
	{
		public bool TryResolve(ObjectId id, bool mixdown, out ISound? sound)
		{
			// An Instrument selects a single terminal voice: recursive
			// Pattern/Sequence tones are rendered as private mixdowns.
			sound = resolve(id);
			return sound is not null;
		}
	}

	/// <summary>Keep the exact sound/state/envelope snapshot selected while
	/// walking an Instrument tone graph at a particular event frame.</summary>
	private sealed class BoundInstrumentInvocationSound(
		SoundInvocation invocation) : ISound
	{
		public NoteConfigurationSnapshot SnapshotNoteConfiguration()
			=> invocation.Configuration;
		public SoundState CreateState() => invocation.State;
		public SoundInvocation CreateInvocation(
			double pitchMultiplier, double playbackSpeedMultiplier)
			=> invocation;
		public long? GetEndFrameExclusive(
			RenderContext context, SoundState state)
			=> invocation.Sound.GetEndFrameExclusive(context, state);
		public void Render(RenderContext context, SoundState state,
			long startFrame, int frameCount, Span<float> destination)
			=> invocation.Sound.Render(context, state, startFrame,
				frameCount, destination);
	}

	private sealed class TrackedMixdown(
		PreparedRecursiveMixdownSound sound, long startFrame,
		int physicalChannel, long physicalPlaybackOwner,
		VirtualChannelIdentity? virtualChannelId, long? virtualOwner,
		IReadOnlyList<long>? enclosingSourceScopes)
	{
		public PreparedRecursiveMixdownSound Sound { get; } = sound;
		public long StartFrame { get; } = startFrame;
		public int PhysicalChannel { get; } = physicalChannel;
		public long PhysicalPlaybackOwner { get; } = physicalPlaybackOwner;
		public VirtualChannelIdentity? VirtualIdentity { get; } = virtualChannelId;
		public long? VirtualOwner { get; } = virtualOwner;
		// An indirect Instrument leaf remains a child of every flattened
		// instigator, even when its independent renderer has a private clock.
		public IReadOnlyList<long> EnclosingSourceScopes { get; } =
			enclosingSourceScopes?.ToArray() ?? [];
		public NoteDisplacementAction Displacement { get; set; } =
			NoteDisplacementAction.Cut;
	}

	private readonly RenderConfiguration _configuration;
	private readonly ISampleDataProvider _samples;
	// Set only by the realtime request factory, never retained by a plan.
	internal Action<object>? SlotPrepared { get; init; }
	internal Action<bool>? ExpressionPreparation { get; init; }

	public PreparedIncrementalPlaybackFactory(RenderConfiguration configuration)
		: this(configuration, new InMemorySampleDataProvider()) { }

	public PreparedIncrementalPlaybackFactory(
		RenderConfiguration configuration, ISampleDataProvider samples)
	{
		_configuration = configuration
			?? throw new ArgumentNullException(nameof(configuration));
		_samples = samples ?? throw new ArgumentNullException(nameof(samples));
	}

	public PreparedIncrementalPlaybackPlan Create(
		SongDocument document, ObjectId? rootSourceId = null)
	{
		ArgumentNullException.ThrowIfNull(document);
		return Create(SongDocumentSnapshot.Create(document), rootSourceId);
	}

	/// <summary>
	/// Opt-in revision-aware manual playback. The resolver and compiler
	/// are built from the same detached compatible base as the row views.
	/// Initial expression preparation runs here on the preparation caller.
	/// Later compatible revisions must be prepared before row delivery.
	/// </summary>
	public PreparedIncrementalPlaybackPlan CreateRevisionAware(
		ManualCatalog revision, ObjectId rootSourceId, int? manualSequenceEntryIndex = null,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(revision);
		_ = PreparedManualSongRevision.Prepare(revision, expressionPreparation: ExpressionPreparation);
		return CreateCore(revision.Metadata.CreateDetachedBaseSnapshot(), rootSourceId,
			cancellationToken: cancellationToken, manualPattern: true,
			manualSequenceEntryIndex: manualSequenceEntryIndex, revision: revision);
	}

	/// <summary>Cold realtime automatic head. Reuse the compatible audio,
	/// script and immutable Data Pattern base; no parked manual row is
	/// necessary to start ordinary Data or Script execution.</summary>
	public PreparedIncrementalPlaybackPlan CreateRevisionAwareAutomatic(
		ManualCatalog revision, ObjectId rootSourceId, int startOrder = 0,
		int? startRow = null, bool repeatPattern = false,
		ObjectId? instrumentedSequenceId = null, ObjectId? instrumentedPatternId = null,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(revision);
		_ = PreparedManualSongRevision.Prepare(revision, expressionPreparation: ExpressionPreparation);
		return CreateCore(revision.Metadata.CreateDetachedBaseSnapshot(), rootSourceId,
			startOrder: startOrder, startRow: startRow, repeatPattern: repeatPattern,
			instrumentedSequenceId: instrumentedSequenceId, instrumentedPatternId: instrumentedPatternId,
			cancellationToken: cancellationToken, revision: revision, automaticHead: true);
	}

	public PreparedIncrementalPlaybackPlan Create(
		SongDocumentSnapshot snapshot, ObjectId? rootSourceId = null,
		int startOrder = 0, int? startRow = null,
		Func<SequenceOrderJumpEncounter, bool>? shouldFollowOrderJump = null,
		bool repeatPattern = false,
		ObjectId? instrumentedSequenceId = null,
		ObjectId? instrumentedPatternId = null,
		CancellationToken cancellationToken = default,
		bool manualPattern = false, int? manualSequenceEntryIndex = null)
		=> CreateCore(snapshot, rootSourceId, startOrder, startRow, shouldFollowOrderJump,
			repeatPattern, instrumentedSequenceId, instrumentedPatternId, cancellationToken,
			manualPattern, manualSequenceEntryIndex);

	private PreparedIncrementalPlaybackPlan CreateCore(
		SongDocumentSnapshot snapshot, ObjectId? rootSourceId = null,
		int startOrder = 0, int? startRow = null,
		Func<SequenceOrderJumpEncounter, bool>? shouldFollowOrderJump = null,
		bool repeatPattern = false,
		ObjectId? instrumentedSequenceId = null,
		ObjectId? instrumentedPatternId = null,
		CancellationToken cancellationToken = default,
		bool manualPattern = false, int? manualSequenceEntryIndex = null,
		ManualCatalog? revision = null, bool automaticHead = false)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		if (manualSequenceEntryIndex.HasValue && !manualPattern)
			throw new ArgumentException("An explicit occurrence requires manual playback.", nameof(manualSequenceEntryIndex));
		if (manualPattern && (repeatPattern || startOrder != 0 || startRow.HasValue
			|| shouldFollowOrderJump is not null))
			throw new ArgumentException("A manual Pattern receives rows explicitly.", nameof(manualPattern));

		// Never give the producer or renderer the caller's mutable snapshot.
		// Cloning shares immutable PCM but captures editable source parameters.
		SongDocumentSnapshot frozen = SongDocumentSnapshot.Create(snapshot.Document);
		ObjectId root = rootSourceId ?? frozen.Document.RootSequenceId;
		if (root.IsNone)
			throw new InvalidOperationException(
				"The prepared recursive source needs a root sequence or Pattern ID.");

		// Restricted Roslyn compilation happens here, before any playback.
		// The script resolver separately owns the same frozen definitions.
		PreparedRoslynIncrementalScriptSources scripts =
			new(frozen, instrumentedSequenceId, instrumentedPatternId, SlotPrepared);
		if (!scripts.TryResolve(root, out SongObject? selected)
			|| selected is not (PatternDefinition or SequenceDefinition))
			throw new ArgumentException(
				"Root source must resolve to a prepared Pattern or Sequence.",
				nameof(rootSourceId));

		// Keep the renderer's object graph private too: the plan exposes its
		// descriptive snapshot, but callers may mutate that document. The
		// additional clone shares immutable PCM and does not decode assets.
		SongDocumentSnapshot rendererSnapshot =
			SongDocumentSnapshot.Create(frozen.Document);
		PlaybackSnapshotSoundResolver sounds =
			new(rendererSnapshot.Document, _samples,
				_configuration.SampleRate);
		// Resolve every direct sample/synth/instrument and envelope now so
		// injected providers and codec-dependent work cannot run in Render.
		sounds.PrepareDirectSources(SlotPrepared, ExpressionPreparation,
			preparePatternExpressions: revision is null);

		SequencingContext sequencingContext = new(cancellation: new SequencingCancellation(cancellationToken));
		IncrementalRecursiveTimeline timeline =
			scripts.CreateTimeline(sequencingContext);
		try
		{
			long invocationId = manualPattern
				? manualSequenceEntryIndex is int order
					? timeline.AddManualSequenceRoot(root, order, revision)
					: timeline.AddManualRoot(root, revision)
				: automaticHead
					? timeline.AddAutomaticRoot(root, revision!, startOrder, startRow, repeatPattern)
					: timeline.AddRoot(root, startOrder, startRow, shouldFollowOrderJump);
			PlaybackSession session = new(
				new RenderContext(_configuration),
				new NoteScheduleBuilder().Freeze(), sounds);
			// Prepared singleton paths allow root arrangement retargeting
			// without allocating new ancestry arrays in event transformation.
			var arrangementPaths = revision is null ? null : frozen.Document.Objects.Values
				.Where(value => value is PatternDefinition or SequenceDefinition)
				.ToDictionary(value => value.Id, value => (IReadOnlyList<ObjectId>)new[] { value.Id });
			PreparedIncrementalAudioSource source = CreatePrivateMixdownAwareSource(
				timeline, session, scripts, sounds, [root],
				out Action disposePrivateMixdowns,
				sequencingContext.Diagnostics, sequencingContext.Cancellation,
				repeatSourceId: repeatPattern && !automaticHead ? root : null,
				repeatStartRow: startRow,
				manualRoot: manualPattern ? invocationId : null, automaticHead: automaticHead,
				arrangementPaths: arrangementPaths);
			return new PreparedIncrementalPlaybackPlan(
				frozen, timeline, session, source, invocationId,
				disposePrivateMixdowns, sequencingContext);
		}
		catch
		{
			timeline.Dispose();
			throw;
		}
	}


	/// <summary>
	/// Realtime live-preview and row-audition schedules use the same coroutine
	/// renderer; only the supplied already-resolved NoteSchedule is transient.
	/// </summary>
	public PreparedIncrementalPlaybackPlan CreateAdHoc(
		SongDocumentSnapshot snapshot, NoteSchedule schedule,
		bool reserveSynthMultiHeadroom = false)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		ArgumentNullException.ThrowIfNull(schedule);
		SongDocumentSnapshot frozen =
			SongDocumentSnapshot.Create(snapshot.Document);
		PreparedRoslynIncrementalScriptSources scripts = new(frozen, slotPrepared: SlotPrepared);
		PlaybackSnapshotSoundResolver sounds = new(
			SongDocumentSnapshot.Create(frozen.Document).Document, _samples,
			_configuration.SampleRate, reserveSynthMultiHeadroom);
		sounds.PrepareDirectSources(SlotPrepared, ExpressionPreparation);
		AdHocPattern transient = new(frozen.Document.AllocateObjectId(), schedule);
		SequencingContext context = new();
		IncrementalRecursiveTimeline timeline =
			new(context, new AdHocResolver(scripts, transient), scripts);
		try
		{
			long invocation = timeline.AddRoot(transient.Id);
			// The initial resolver remains frozen. New Synth definitions are
			// separately prepared and adopted only on the PCM producer.
			PublishedLiveSynthResolver liveSynthResolver = new(sounds);
			PlaybackSession session = new(
				new RenderContext(_configuration),
				new NoteScheduleBuilder().Freeze(), liveSynthResolver);
			PreparedIncrementalAudioSource source =
				CreatePrivateMixdownAwareSource(
					timeline, session, scripts, sounds, [transient.Id],
					out Action disposeChildren,
					context.Diagnostics, context.Cancellation);
			return new PreparedIncrementalPlaybackPlan(
				frozen, timeline, session, source,
				invocation, disposeChildren, context, liveSynthResolver);
		}
		catch
		{
			timeline.Dispose();
			throw;
		}
	}


	/// <summary>
	/// Each physical mixdown start gets a new private recursive clock and
	/// renderer. The parent receives an invocation-unique sound ID.
	/// The same PCM worker advances each child generator and renderer
	/// synchronously. Rewinds reconstruct both; no prepared event journals,
	/// separate preparation threads or cooked PCM buffers are retained.
	/// </summary>
	private PreparedIncrementalAudioSource CreatePrivateMixdownAwareSource(
		IncrementalRecursiveTimeline timeline,
		PlaybackSession session,
		PreparedRoslynIncrementalScriptSources scripts,
		PlaybackSnapshotSoundResolver sounds,
		IReadOnlyList<ObjectId> ancestry,
		out Action disposePrivateMixdowns,
		SequencingDiagnosticLog diagnostics,
		SequencingCancellation cancellation,
		bool isPrivateChild = false,
		double privateClockRate = 1.0,
		ObjectId? repeatSourceId = null,
		int? repeatStartRow = null,
		long? manualRoot = null, bool automaticHead = false,
		IReadOnlyDictionary<ObjectId, IReadOnlyList<ObjectId>>? arrangementPaths = null)
	{
		// The same bounded diagnostic sink is shared by root and nested
		// private mixdowns. Never invoke the UI from audio rendering.
		session.ReplayRequiredSeekObserved =
			(effect, nativeFrame) =>
				diagnostics.ReportExpensiveSourceSeek(effect, nativeFrame);
		session.NoteFilterCommandRejected =
			diagnostics.ReportNoteFilterCommandIssue;
		session.NoteFilterEnvelopeResolver = sounds;
		session.FilterAssignmentNames = sounds.FilterAssignmentNames;
		session.ChannelFilterCommandRejected =
			diagnostics.ReportChannelFilterCommandIssue;

		timeline.ReadRememberedNoteVolume = (owner, host, time) =>
			session.GetRememberedNoteVolume(host, owner,
				FrameTime.Ceiling(time, session.SampleRate));

		List<PreparedRecursiveMixdownSound> privateVoices = [];
		Dictionary<ObjectId, ISound> registeredVoices = [];
		Dictionary<(long Owner, int Host), TrackedMixdown> physicalVoices = [];
		Dictionary<(long Owner, VirtualChannelIdentity Id), TrackedMixdown> scopedVoices = [];
		List<TrackedMixdown> displacedVoices = [];
		disposePrivateMixdowns = () =>
		{
			foreach (ObjectId id in registeredVoices.Keys)
				sounds.UnregisterPreparedMixdown(id);
			registeredVoices.Clear();
			timeline.ScopeCanceled -= CancelPrivateScope;
			session.FlattenedPastApplied -= ApplyPrivatePastScope;
			foreach (PreparedRecursiveMixdownSound voice in privateVoices)
				voice.Dispose();
			privateVoices.Clear();
			physicalVoices.Clear();
			scopedVoices.Clear();
			displacedVoices.Clear();
		};

		// Run only after a PCM block has detached its finished rendered voices.
		// Release tails and displaced NNA voices remain present in the session,
		// while detached anti-click residue is independent of the sound.
		void RetireFinished()
		{
			// The overwhelmingly common audition path has no private PCM
			// invocations. Do not build snapshots or a predicate on it.
			if (registeredVoices.Count == 0 && privateVoices.Count == 0
				&& physicalVoices.Count == 0 && scopedVoices.Count == 0
				&& displacedVoices.Count == 0)
				return;
			foreach (var pair in registeredVoices.ToArray())
			{
				if (session.HasActiveSound(pair.Value))
					continue;
				sounds.UnregisterPreparedMixdown(pair.Key);
				registeredVoices.Remove(pair.Key);
			}
			for (int i = privateVoices.Count - 1; i >= 0; i--)
			{
				PreparedRecursiveMixdownSound voice = privateVoices[i];
				if (session.HasActiveSound(voice))
					continue;
				voice.Dispose();
				privateVoices.RemoveAt(i);
			}
			foreach (var pair in physicalVoices.ToArray())
				if (!session.HasActiveSound(pair.Value.Sound))
					physicalVoices.Remove(pair.Key);
			foreach (var pair in scopedVoices.ToArray())
				if (!session.HasActiveSound(pair.Value.Sound))
					scopedVoices.Remove(pair.Key);
			displacedVoices.RemoveAll(
				voice => !session.HasActiveSound(voice.Sound));
		}


		void ReplacePhysical(int channel, long playbackOwner, long frame)
		{
			if (!physicalVoices.Remove((playbackOwner, channel), out TrackedMixdown? old))
				return;
			if (old.Displacement == NoteDisplacementAction.Cut)
				old.Sound.ScheduleCut(frame);
			else
				displacedVoices.Add(old);
		}

		void ReplaceVirtual(long owner, VirtualChannelIdentity id, long frame)
		{
			if (!scopedVoices.Remove((owner, id), out TrackedMixdown? old))
				return;
			if (old.Displacement == NoteDisplacementAction.Cut)
				old.Sound.ScheduleCut(frame);
			else
				displacedVoices.Add(old);
		}

		void ApplyPrivateScopeControl(long scopeId, long frame,
			NoteDisplacementAction action)
		{
			// The flattened logical note can contain private PCM voices.
			// Only Cut retires their production. Off and Fade remain
			// renderer-owned and must not alter the internal timeline.
			if (action != NoteDisplacementAction.Cut)
				return;
			TrackedMixdown[] affected = physicalVoices.Values
				.Concat(scopedVoices.Values).Concat(displacedVoices)
				.Where(v => v.EnclosingSourceScopes.Contains(scopeId))
				.Distinct().ToArray();
			foreach (TrackedMixdown voice in affected)
				voice.Sound.ScheduleCut(frame);
			foreach (var pair in physicalVoices.ToArray())
				if (pair.Value.EnclosingSourceScopes.Contains(scopeId))
					physicalVoices.Remove(pair.Key);
			foreach (var pair in scopedVoices.ToArray())
				if (pair.Value.EnclosingSourceScopes.Contains(scopeId))
					scopedVoices.Remove(pair.Key);
			displacedVoices.RemoveAll(
				v => v.EnclosingSourceScopes.Contains(scopeId));
		}

		void CancelPrivateScope(long scopeId)
			=> ApplyPrivateScopeControl(scopeId, session.NextFrame,
				NoteDisplacementAction.Cut);
		timeline.ScopeCanceled += CancelPrivateScope;

		void ApplyPrivatePastScope(long scopeId, long frame, NoteDisplacementAction action)
			=> ApplyPrivateScopeControl(scopeId, frame, action);
		session.FlattenedPastApplied += ApplyPrivatePastScope;

		void ProcessControl(ChannelTarget target, long owner,
			long playbackOwner, long frame, NoteCommand command)
		{
			if (command is ControlFlattenedSourceCommand sourceControl)
			{
				ApplyPrivateScopeControl(sourceControl.ChildScopeId,
					frame, sourceControl.Action);
				return;
			}
			if (target.Kind == ChannelTargetKind.Physical)
			{
				int channel = target.PhysicalChannel;
				if (command is BeginFlattenedSourceVolumeCommand)
				{
					// A flattened logical start replaces a private outer
					// voice just as a direct or mixed-down start does.
					ReplacePhysical(channel, playbackOwner, frame);
					return;
				}
				if (command is ApplyPastNoteActionCommand { Action: TrackerPastNoteAction.Cut })
				{
					for (int p = displacedVoices.Count - 1; p >= 0; p--)
					{
						TrackedMixdown prior = displacedVoices[p];
						if (prior.VirtualIdentity.HasValue
							|| prior.PhysicalChannel != channel
							|| prior.PhysicalPlaybackOwner != playbackOwner)
							continue;
						prior.Sound.ScheduleCut(frame);
						displacedVoices.RemoveAt(p);
					}
				}
				if (!physicalVoices.TryGetValue((playbackOwner, channel),
					out TrackedMixdown? active))
					return;
				switch (command)
				{
					case NoteCutCommand:
						active.Sound.ScheduleCut(frame);
						physicalVoices.Remove((playbackOwner, channel));
						break;
					case SetCurrentVoiceDisplacementActionCommand nna:
						active.Displacement = nna.Action;
						break;
				}
				return;
			}

			if (target.Kind == ChannelTargetKind.Virtual)
			{
				var key = (owner, target.VirtualIdentity);
				if (command is ApplyPastNoteActionCommand { Action: TrackerPastNoteAction.Cut })
				{
					for (int p = displacedVoices.Count - 1; p >= 0; p--)
					{
						TrackedMixdown prior = displacedVoices[p];
						if (prior.VirtualIdentity != target.VirtualIdentity
							|| prior.VirtualOwner != owner)
							continue;
						prior.Sound.ScheduleCut(frame);
						displacedVoices.RemoveAt(p);
					}
				}
				if (!scopedVoices.TryGetValue(key, out TrackedMixdown? active))
					return;
				switch (command)
				{
					case NoteCutCommand:
						active.Sound.ScheduleCut(frame);
						scopedVoices.Remove(key);
						break;
					case SetCurrentVoiceDisplacementActionCommand nna:
						active.Displacement = nna.Action;
						break;
				}
				return;
			}

			if ((target.Kind is ChannelTargetKind.AllVirtual
				or ChannelTargetKind.AllVirtualInScope)
				&& command is NoteCutCommand)
			{
				foreach (var pair in scopedVoices.ToArray())
				{
					if (target.Kind == ChannelTargetKind.AllVirtualInScope
						&& pair.Key.Owner != owner
						|| pair.Value.StartFrame >= frame)
						continue;
					pair.Value.Sound.ScheduleCut(frame);
					scopedVoices.Remove(pair.Key);
				}
				// AllVirtual includes migrated NNA voices, whereas
				// AllVirtualInScope intentionally does not.
				if (target.Kind == ChannelTargetKind.AllVirtual)
					for (int p = displacedVoices.Count - 1; p >= 0; p--)
					{
						TrackedMixdown previous = displacedVoices[p];
						if (previous.VirtualIdentity is null
							|| previous.StartFrame >= frame)
							continue;
						previous.Sound.ScheduleCut(frame);
						displacedVoices.RemoveAt(p);
					}
			}
		}

		PreparedRecursiveMixdownSound CreatePrivateSound(
			ObjectId childSource, IReadOnlyList<ObjectId> path, long parentFrame,
			ManualCatalog? revision)
		{
			if (path.Contains(childSource))
				throw new InvalidOperationException(
					$"Recursive source cycle includes object {childSource.Value}.");
			ObjectId[] childAncestry = new ObjectId[path.Count + 1];
			for (int i = 0; i < path.Count; i++)
				childAncestry[i] = path[i];
			childAncestry[^1] = childSource;

			PrivateRecursivePlayback CreateChildPlayback(
				double pitchMultiplier, double playbackSpeedMultiplier)
			{
				IncrementalRecursiveTimeline childTimeline =
					scripts.CreateTimeline(new SequencingContext(
						pitchMultiplier: pitchMultiplier,
						playbackSpeedMultiplier: playbackSpeedMultiplier,
						diagnostics: diagnostics, cancellation: cancellation));
				try
				{
					// The replay factory closes over this exact event revision,
					// never the manual root's subsequently delivered row.
					childTimeline.AddRoot(childSource, revision: revision);
					double effectiveTempo =
						SequencingConstants.DefaultTempo * playbackSpeedMultiplier;
					if (!double.IsFinite(effectiveTempo))
						throw new InvalidOperationException(
							"Private playback rate produced a non-finite Tempo.");
					PlaybackSession childSession = new(
						new RenderContext(_configuration),
						new NoteScheduleBuilder().Freeze(), sounds,
						initialTempo: effectiveTempo,
						applyFinalSpeakerFilters: false);
					PreparedIncrementalAudioSource childSourceStream =
						CreatePrivateMixdownAwareSource(
							childTimeline, childSession, scripts, sounds,
							childAncestry, out Action disposeDescendants,
							diagnostics, cancellation,
							isPrivateChild: true,
							privateClockRate: playbackSpeedMultiplier);
					return new PrivateRecursivePlayback(childTimeline,
						childSession, childSourceStream, disposeDescendants);
				}
				catch
				{
					childTimeline.Dispose();
					throw;
				}
			}
			PreparedRecursiveMixdownSound voice = new(
				CreateChildPlayback(1.0, 1.0), parentFrame, CreateChildPlayback);
			privateVoices.Add(voice);
			return voice;
		}

		void Track(PreparedRecursiveMixdownSound sound,
			ChannelTarget target, long owner, long playbackOwner, long frame,
			IReadOnlyList<long>? enclosingSourceScopes)
		{
			TrackedMixdown tracked = new(sound, frame,
				target.Kind == ChannelTargetKind.Physical
					? target.PhysicalChannel : -1, playbackOwner,
				target.Kind == ChannelTargetKind.Virtual
					? target.VirtualIdentity : null,
				target.Kind == ChannelTargetKind.Virtual ? owner : null,
				enclosingSourceScopes);
			if (target.Kind == ChannelTargetKind.Physical)
				physicalVoices[(playbackOwner, target.PhysicalChannel)] = tracked;
			else if (target.Kind == ChannelTargetKind.Virtual)
				scopedVoices[(owner, target.VirtualIdentity)] = tracked;
		}

		// Ordinary sample/FM Instruments keep the existing immutable cached
		// resolver; only a tone chain actually selecting a Pattern/Sequence
		// requires a unique bound invocation/private recursive clock.
		bool SelectsRecursiveTone(ObjectId id, double pitch,
			IReadOnlyList<ObjectId> path)
		{
			if (!scripts.TryResolve(id, out SongObject? definition)
				|| definition is not (InstrumentDefinition
					or ScriptInstrumentDefinition))
				return false;
			if (path.Contains(id))
				throw new InvalidOperationException(
					$"Recursive instrument source cycle includes object {id.Value}.");
			ToneSpecification? tone = sounds.SelectTone(
				definition, pitch);
			if (tone is null)
				return false;
			if (scripts.TryResolve(tone.SourceId, out SongObject? child)
				&& child is PatternDefinition or SequenceDefinition)
				return true;
			ObjectId[] nextPath = new ObjectId[path.Count + 1];
			for (int i = 0; i < path.Count; i++)
				nextPath[i] = path[i];
			nextPath[^1] = id;
		return SelectsRecursiveTone(tone.SourceId,
			checked(pitch * tone.PitchMultiplier), nextPath);
		}

		// Only a selected tone is visited, so unused instrument branches
		// cannot cause cycles or unnecessarily instantiate private timelines.
		ISound? ResolveTone(ObjectId id, IReadOnlyList<ObjectId> path,
			ChannelTarget target, long owner, long playbackOwner, long frame,
			IReadOnlyList<long>? enclosingSourceScopes, ManualCatalog? revision)
		{
			if (scripts.TryResolve(id, out SongObject? definition))
			{
				if (definition is PatternDefinition or SequenceDefinition)
				{
					PreparedRecursiveMixdownSound voice =
						CreatePrivateSound(id, path, frame, revision);
					Track(voice, target, owner, playbackOwner, frame,
						enclosingSourceScopes);
					return voice;
				}
				if (definition is InstrumentDefinition
					or ScriptInstrumentDefinition)
				{
					if (path.Contains(id))
						throw new InvalidOperationException(
							$"Recursive instrument source cycle includes object {id.Value}.");
					ObjectId[] nextPath = new ObjectId[path.Count + 1];
					for (int p = 0; p < path.Count; p++)
						nextPath[p] = path[p];
					nextPath[^1] = id;
					return new InstrumentSound(
                        pitch => sounds.SelectTone(definition, pitch),
                        new InstrumentToneSoundResolver(child =>
                            ResolveTone(child, nextPath, target, owner, playbackOwner,
                                frame, enclosingSourceScopes, revision)),
                        sounds,
                        (pitch, tone) => sounds.SelectNna(definition, pitch, tone),
                        tone => (definition as InstrumentDefinitionBase)?.ResolveReleaseFadeDuration(tone));
				}
			}
			return sounds.TryResolve(id, mixdown: false, out ISound? direct)
				? direct : null;
		}

		NoteEvent Transform(NoteEvent note, long parentFrame, long owner, ManualCatalog? revision,
			ObjectId? acquiredArrangement)
		{
			// Private children retain their existing captured ancestry. A
			// new top-level acquisition instead uses its pinned arrangement
			// (including a previously queued event after a root retarget).
			IReadOnlyList<ObjectId> eventPath = acquiredArrangement is ObjectId arrangement
				&& arrangementPaths is not null && arrangementPaths.TryGetValue(arrangement, out var path)
				? path : ancestry;
			NoteCommand[] commands = new NoteCommand[note.Commands.Count];
			for (int i = 0; i < commands.Length; i++)
			{
				NoteCommand command = note.Commands[i];
				if (command is StartParametricEffectCommand parametric)
				{
					commands[i] = parametric with
					{
						CompiledEvaluator =
							revision is null
								? sounds.GetParametricEvaluator(parametric.Expression)
								: PreparedManualSongRevision.Require(revision)
									.GetParametricEvaluator(parametric.Expression),
					};
					continue;
				}
				if (command is not StartNoteCommand start)
				{
					if (command is SetChannelFilterCommand channelSelection
						&& channelSelection.FilterDefinitionId is ObjectId channelId)
					{
						if (scripts.TryResolve(channelId, out SongObject? channelCandidate)
							&& channelCandidate is FilterDefinition channelDefinition)
							command = channelSelection with
							{
								Configuration = new FilterInstance(channelDefinition),
							};
						// Invalid/deleted/wrong-type definitions reach the
						// renderer as a diagnosed, non-mutating no-op.
					}
					if (command is SetNoteFilterCommand selection
						&& selection.FilterDefinitionId is ObjectId selectedId)
					{
						if (scripts.TryResolve(selectedId, out SongObject? candidate)
							&& candidate is FilterDefinition selectedFilterDefinition)
							command = selection with
							{
								Configuration = new FilterInstance(selectedFilterDefinition),
							};
						// Missing IDs remain unresolved: the PlaybackSession
						// produces a rate-limited no-op diagnostic.
					}
					if (command is BeginFlattenedSourceVolumeCommand begin
						&& begin.EventFilterDefinitionId is ObjectId beginFilterId)
					{
						if (!scripts.TryResolve(beginFilterId,
							out SongObject? beginFilterObject)
							|| beginFilterObject is not FilterDefinition beginDefinition)
							throw new InvalidOperationException(
								$"Flattened note selects unavailable Filter {beginFilterId.Value}.");
						command = begin with
						{
							EventFilterConfiguration = new FilterInstance(beginDefinition),
						};
					}
					ProcessControl(note.Target, owner,
						note.PhysicalPlaybackOwner, parentFrame, command);
					// Scale only renderer-facing Tempo, leaving the source
					// shared musical state and effect memory unchanged.
					commands[i] = command switch
					{
						SetTempoCommand tempo when privateClockRate != 1.0 =>
							new SetTempoCommand(tempo.TicksPerDiachron * privateClockRate),
						SetTempoRampCommand ramp when privateClockRate != 1.0 =>
							new SetTempoRampCommand(ramp.EndingTempo * privateClockRate,
								ramp.TrackerTicks),
						_ => command,
					};
					continue;
				}
				// Bind the script/data note's Filter definition through the frozen
				// prepared song snapshot. This is once per note *outside* the
				// audio-device callback, before the later voice constructor
				// prepares its private DSP state.
				if (start.EventFilterDefinitionId is ObjectId eventFilterId)
				{
					if (!scripts.TryResolve(eventFilterId,
						out SongObject? filterObject)
						|| filterObject is not FilterDefinition filter)
						throw new InvalidOperationException(
							$"Note event selects unavailable Filter {eventFilterId.Value}.");
					start = start with
					{
						EventFilterConfiguration = new FilterInstance(filter),
					};
				}
				// An instrument's selected ToneSpecification may lead to
				// another instrument or a private Pattern/Sequence voice.
				// Bind the complete invocation now so its recursive leaf is
				// tracked before subsequent same-frame lifecycle commands.
				// A private parent's live pitch is sampled at this child-note
				// boundary for Instrument tone selection. The child voice's
				// continuous curve applies only later relative changes.
				double inheritedPitch =
					session.InheritedPitchAtFrame?.Invoke(parentFrame) ?? 1.0;
				if (!(inheritedPitch > 0.0) || !double.IsFinite(inheritedPitch))
					throw new InvalidOperationException(
						"Private pitch modulation must be positive and finite.");
				double selectedPitch = start.PitchMultiplier * inheritedPitch;
				if (scripts.TryResolve(start.SourceId, out SongObject? selected)
					&& selected is (InstrumentDefinition or ScriptInstrumentDefinition)
					&& SelectsRecursiveTone(start.SourceId,
						selectedPitch, eventPath))
				{
					if (note.Target.Kind == ChannelTargetKind.Physical)
						ReplacePhysical(note.Target.PhysicalChannel,
							note.PhysicalPlaybackOwner, parentFrame);
					else if (note.Target.Kind == ChannelTargetKind.Virtual)
					{
						ReplaceVirtual(owner, note.Target.VirtualIdentity,
							parentFrame);
					}
					ISound instrument = ResolveTone(start.SourceId, eventPath,
						note.Target, owner, note.PhysicalPlaybackOwner, parentFrame,
						start.ParentSourceScopes, revision)!;
					SoundInvocation? bound = instrument.CreateInvocation(
						selectedPitch,
						start.PlaybackSpeedMultiplier * privateClockRate);
					if (bound is not null)
					{
						// The private producer must follow the same note-start
						// NNA policy as the renderer. Previously Track defaulted
						// to Cut even for an Instrument-bound Continue/Off/Fade.
						TrackedMixdown? tracked = note.Target.Kind switch
						{
							ChannelTargetKind.Physical => physicalVoices.GetValueOrDefault(
								(note.PhysicalPlaybackOwner, note.Target.PhysicalChannel)),
							ChannelTargetKind.Virtual => scopedVoices.GetValueOrDefault(
								(owner, note.Target.VirtualIdentity)),
							_ => null,
						};
						if (tracked is not null && ReferenceEquals(tracked.Sound, bound.Sound))
							tracked.Displacement = bound.Configuration.NewNotePolicy.Action switch
							{
								NewNoteAction.Cut => NoteDisplacementAction.Cut,
								NewNoteAction.Continue => NoteDisplacementAction.Continue,
								NewNoteAction.Off => NoteDisplacementAction.Off,
								NewNoteAction.Fade => NoteDisplacementAction.Fade,
								_ => throw new InvalidOperationException("Unknown bound NNA action."),
							};
						ObjectId boundId = sounds.RegisterPreparedMixdown(
							new BoundInstrumentInvocationSound(bound));
						registeredVoices.Add(boundId, bound.Sound);
						commands[i] = start with
						{
							SourceId = boundId, Mixdown = false,
							PitchMultiplier = 1, PlaybackSpeedMultiplier = 1,
						};
					}
					else
						commands[i] = start;
					continue;
				}
				// Live audition commands arrive outside the recursive Pattern
				// timeline (owner -1), so they cannot create a flattened child
				// there. Give a direct Pattern/Sequence preview a private
				// invocation instead, without changing its saved Mixdown flag.
				// Ordinary scheduled notes retain their flattened semantics.
				bool nested = (start.Mixdown || owner == -1)
					&& scripts.TryResolve(start.SourceId, out SongObject? definition)
					&& definition is PatternDefinition or SequenceDefinition;
				if (!nested)
				{
					// An unresolved note does not displace the existing
					// renderer voice. Known direct sounds do.
					if (sounds.TryResolve(start.SourceId, start.Mixdown, out _))
					{
						if (note.Target.Kind == ChannelTargetKind.Physical)
							ReplacePhysical(note.Target.PhysicalChannel,
								note.PhysicalPlaybackOwner, parentFrame);
						else if (note.Target.Kind == ChannelTargetKind.Virtual)
						{
							ReplaceVirtual(owner, note.Target.VirtualIdentity,
								parentFrame);
						}
					}
					// Forward the newly bound Filter configuration, not the
					// original raw command lacking its prepared event layer.
					commands[i] = start;
					continue;
				}
				if (note.Target.Kind == ChannelTargetKind.Physical)
					ReplacePhysical(note.Target.PhysicalChannel,
						note.PhysicalPlaybackOwner, parentFrame);
				else if (note.Target.Kind == ChannelTargetKind.Virtual)
				{
					ReplaceVirtual(owner, note.Target.VirtualIdentity,
						parentFrame);
				}
 				PreparedRecursiveMixdownSound privateVoice =
					CreatePrivateSound(start.SourceId, eventPath, parentFrame, revision);
				ObjectId preparedId = sounds.RegisterPreparedMixdown(privateVoice);
			registeredVoices.Add(preparedId, privateVoice);
				Track(privateVoice, note.Target, owner,
					note.PhysicalPlaybackOwner, parentFrame,
					start.ParentSourceScopes);
				commands[i] = start with
				{
					SourceId = preparedId,
					Mixdown = false,
					PlaybackSpeedMultiplier =
						start.PlaybackSpeedMultiplier * privateClockRate,
				};
			}
			return note with { Commands = commands };
		}

		return new PreparedIncrementalAudioSource(
			timeline, session, prepareAcquiredEvent: Transform,
			endInputAtNaturalCompletion: isPrivateChild,
			repeatRoot: repeatSourceId is ObjectId repeated
				? () => timeline.AddRoot(repeated, startRow: repeatStartRow)
				: null,
			afterRender: RetireFinished, cancellation: cancellation,
			manualRoot: manualRoot, automaticHead: automaticHead);
	}
}

using System;
using System.Collections.Generic;
using System.Linq;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequencing;

using ManualCatalog = Heresy.Core.Objects.SongRevision<
	Heresy.Core.Patterns.DataPatternDefinition.FrozenContent,
	Heresy.Core.Objects.ManualSongRevisionBase>;

namespace Heresy.Core.Sequences;

/// <summary>
/// Exact authored position committed by the existing recursive scheduler.
/// Ordinal is unique within a timeline, even when position repeats. Root
/// and cursor distinguish arrangement ownership from the individual
/// Pattern invocation. StartRow is the normal Sequence entry offset, not
/// a lower bound on an otherwise valid authored visit. This observation
/// is producer time, not a device presentation estimate.
/// </summary>
public readonly record struct RootRowVisit(
	long RootInvocationId, long PatternCursorId, long Ordinal,
	ObjectId PatternId, ObjectId? SequenceId, int? SequenceEntryIndex,
	int Row, int RowCount, int? StartRow, bool IsDataPattern,
	TimeSpan StartTime, ManualCatalog? Revision)
{
	// Catch-up is a recording interval for the already acquired visit,
	// not another acquisition of its authored commands. The original
	// ordinal deliberately remains the backing-onset identity.
	public bool IsCatchUp { get; init; }
	// A deliberate navigation boundary is never traversable by automatic
	// backward correction, even if the authored coordinates are adjacent.
	public bool IsNavigationDestination { get; init; }
	// Authored flow control is also a correction barrier, even when it
	// happens to resolve to the immediately adjacent authored row.
	public bool IsAuthoredFlowDestination { get; init; }
}


/// <summary>One actual root row emission, with a unique timeline ordinal
/// independent of authored coordinate, and stable event emission order.
/// A catch-up interval intentionally uses the original visit ordinal.
/// A delayed wall onset retains the ordinal of its acquisition.</summary>
public readonly record struct RootRowEmission(long RootInvocationId,
	long PatternCursorId, long VisitOrdinal, long EmissionOrder);


/// <summary>Root musical acquisition scope, independent of audibility.</summary>
public enum RecordingTraversal { PatternRepeat, SequenceOneShot }

public enum RecordingHeadEndReason { NaturalEnd, ForeignFlow, ResumablePause, IncompatibleRevision, Invalidated }

public enum RecordingRevisionPublication { Accepted, Stale, Incompatible, NotPrepared }

/// <summary>The exact producer-acknowledged resting row. EndTime becomes
/// available when the ordinary acquired row completes naturally.</summary>
public readonly record struct RecordingPause(
	long Generation, RootRowVisit Visit, TimeSpan RequestedAt, TimeSpan? EndTime);

public readonly record struct RecordingFlowDestination(
	ObjectId SequenceId, int SequenceEntryIndex, ObjectId PatternId, int Row,
	int RowCount, bool IsDataPattern);

/// <summary>Exact root end, not the lifetime of its already-started
/// voices or recursive descendants. A foreign destination is supplied
/// only if the ordinary flow resolves to a real authored row.</summary>
public readonly record struct RecordingHeadTermination(
	long Generation, long RootInvocationId, RecordingHeadEndReason Reason,
	TimeSpan Time, RootRowVisit? Origin, PatternFlowControl Flow,
	RecordingFlowDestination? Destination);

/// <summary>
/// Streaming flattened Pattern/Sequence invocation coordinator. All
/// invocations share exactly one incremental musical clock. A nested
/// StartNote is consumed only if it resolves to a Pattern or Sequence;
/// ordinary and mixdown starts stay with the renderer. No eager recursion.
/// </summary>
public sealed class IncrementalRecursiveTimeline : IDisposable
{
	private const int MaximumCooperationPerStep = 8192;
	private const int MaximumDepth = 128;

	// An invocation itself serves as its immutable acquisition ancestry.
	// Only a retargeted root needs a new path node; already started
	// descendants and delayed root events retain their previous path.
	private abstract class CyclePath
	{
		public abstract ObjectId CycleObjectId { get; }
		public abstract CyclePath? CycleParent { get; }
	}

	private sealed class RetargetedCyclePath(ObjectId source, CyclePath? parent) : CyclePath
	{
		public override ObjectId CycleObjectId => source;
		public override CyclePath? CycleParent => parent;
	}

	private sealed class Invocation(
		long id, ObjectId sourceId, SequencingContext context, long? parentId) : CyclePath
	{
		public long Id { get; } = id;
		public ObjectId SourceId { get; } = sourceId;
		public SequencingContext Context { get; } = context;
		public long? ParentId { get; set; } = parentId;
		public CyclePath? AcquisitionParent { get; init; }
		public override ObjectId CycleObjectId => SourceId;
		public override CyclePath? CycleParent => AcquisitionParent;
		public CyclePath? RetargetedPath { get; set; }
		public CyclePath CurrentCyclePath => RetargetedPath ?? this;
		public ManualCatalog? Revision { get; init; }
		public bool RevisionAwareManual { get; init; }
		public bool IsManualRoot { get; init; }
		public bool IsDataPattern { get; init; }
		public RootRowVisit? ActiveRootVisit { get; set; }
		public HashSet<long> Children { get; } = [];

		// Pattern frames own one timeline cursor; Sequence frames own an
		// ordered list of child Pattern frames, created one at a time.
		public long? PatternId { get; set; }
		public DataSequenceDefinition? ManualSequence { get; set; }
		public ISequenceEntryProvider? EntrySource { get; set; }
		public int AbsoluteIndex { get; set; }
		public int PreviousSequenceIndex { get; set; } = -1;
		public SequenceEntry? ActiveEntry { get; set; }
		public int Order { get; set; }
		public int? StartRowOverride { get; set; }
		public PatternFlowControl PendingFlow { get; set; } = PatternFlowControl.None;
		public bool OrdersEnded { get; set; }
		public long? OrderFrameId { get; set; }
		public Func<SequenceOrderJumpEncounter, bool>? FollowJump { get; set; }
		public int Depth { get; set; }
		public bool IsSequence => EntrySource is not null;
	}

	private readonly SequencingContext _root;
	private readonly IIncrementalInvocationResolver _resolver;
	private readonly IIncrementalScriptSourceCompiler? _scripts;
	private readonly IncrementalPatternTimeline _timeline;
	private readonly Dictionary<long, Invocation> _frames = [];
	private readonly Dictionary<long, long> _patternOwners = [];
	// Only displaced flattened sources with unfinished production belong
	// here. The renderer independently owns their audible lifetime.
	private readonly Dictionary<long, (long Owner, int Host)> _displacedSourceProducers = [];
	public int RetainedDisplacedSourceProducerCount => _displacedSourceProducers.Count;
	private long _nextFrameId;
	private ManualSongRevisionBase? _revisionBase;
	// One producer-owned manual-to-ordinary acquisition transition, not
	// a second sequencer. The previous manual invocation remains parked
	// and continues to own any already-started flattened descendants.
	private readonly record struct AutomaticTransition(
		long? ManualRoot, ObjectId Source, int Order, int Row, ManualCatalog? Revision,
		TimeSpan? After, TimeSpan? Through, RecordingTraversal Traversal);

	private AutomaticTransition? _automaticTransition;
	private bool _automaticTransitionReady;
	private long? _completedAutomaticRoot;
	private sealed class AutomaticRun(long generation, long root, AutomaticTransition start,
		bool recording = true)
	{
		// Stable for an uninterrupted automatic run; a new recording
		// admission gets a fresh visit-history generation.
		public long HeadGeneration { get; } = generation;
		public long Generation { get; set; } = generation;
		public bool Recording { get; set; } = recording;
		public int RepeatRow { get; set; } = recording ? 0 : start.Row;
		public long Root { get; set; } = root;
		public AutomaticTransition Start { get; set; } = start;
		public RecordingTraversal Traversal { get; set; } = start.Traversal;
		public ManualCatalog? CurrentRevision { get; set; } = start.Revision;
		public long RevisionPublication { get; set; }
		public RootRowVisit? LastVisit { get; set; }
		public TimeSpan? LastProjectedEnd { get; set; }
		public PatternFlowControl LastFlow { get; set; }
		public bool RepeatPending { get; set; }
		public AutomaticTransition? PendingJump { get; set; }
		public bool JumpArmed { get; set; }
		public bool JumpReady { get; set; }
		public bool MarkNavigationDestination { get; set; }
	}

	private long _nextRecordingGeneration;
	private AutomaticRun? _automaticRun;
	private RecordingHeadTermination? _lastRecordingTermination;
	private Func<ManualCatalog?>? _recordingRevisionProvider;

	public ManualCatalog? CurrentRecordingRevision => _automaticRun?.CurrentRevision;
	public long? ActiveAutomaticGeneration => _automaticRun?.HeadGeneration;
	public long? ActiveAutomaticVisitGeneration => _automaticRun?.Generation;
	public long? ActiveAutomaticRootInvocation => _automaticRun?.Root;
	public RootRowVisit? ActiveAutomaticVisit => _automaticRun?.LastVisit;

	/// <summary>Change the traversal association of the actual acquired
	/// root cursor. The visit, cursor, voices, clocks, and pending emissions
	/// are not recreated. Data Sequence selection is explicit or the first
	/// eligible declared occurrence; a Script Sequence is only continuable
	/// when it is the actual existing arrangement.</summary>
	public bool TryRetargetOrdinaryRoot(long headGeneration, ObjectId arrangement,
		int? occurrence, RecordingTraversal traversal)
		=> TryRetargetRoot(headGeneration, arrangement, occurrence, traversal, recording: false);

	private bool TryRetargetRoot(long headGeneration, ObjectId arrangement,
		int? occurrence, RecordingTraversal traversal, bool recording)
	{
		if (_automaticRun is not { } run || run.Recording != recording || run.HeadGeneration != headGeneration
			|| run.LastVisit is not { } visit || _pause is not null
			|| run.PendingJump.HasValue || run.RepeatPending
			|| !_patternOwners.TryGetValue(visit.PatternCursorId, out long frameId)
			|| !_frames.TryGetValue(frameId, out Invocation? pattern)
			|| pattern.ActiveRootVisit is not { } acquired || acquired.Ordinal != visit.Ordinal
			|| traversal is not (RecordingTraversal.PatternRepeat or RecordingTraversal.SequenceOneShot))
			return false;

		Invocation? oldSequence = pattern.ParentId is long oldParent ? _frames[oldParent] : null;
		if (!_resolver.TryResolve(arrangement, out SongObject? target))
			return false;
		SequenceEntry? selected = null;
		int order = 0;
		if (target is SequenceDefinition)
		{
			if (traversal != RecordingTraversal.SequenceOneShot)
				return false;
			if (oldSequence is { } exact && exact.SourceId == arrangement
				&& (!occurrence.HasValue || occurrence.Value == exact.Order))
			{
				// Exact actual occurrence wins, even before StartRow
				// after authored flow or deliberate navigation.
				run.Traversal = traversal;
				run.RepeatRow = 0;
				return true;
			}
			if (target is not DataSequenceDefinition data)
				return false; // never evaluate generated orders speculatively
			if (occurrence is int requested)
			{
				if ((uint)requested >= (uint)data.Entries.Count
					|| data.Entries[requested].PatternId != visit.PatternId)
					return false;
				order = requested;
				selected = data.Entries[order];
			}
			else
			{
				for (int index = 0; index < data.Entries.Count; index++)
				{
					SequenceEntry entry = data.Entries[index];
					if (entry.PatternId == visit.PatternId && entry.StartRow <= visit.Row)
					{
						order = index;
						selected = entry;
						break;
					}
				}
				if (selected is null) return false;
			}
		}
		else if (target is not PatternDefinition || arrangement != visit.PatternId || occurrence.HasValue)
			return false;

		Invocation? newSequence = null;
		if (selected is not null)
		{
			newSequence = oldSequence is { } existing && existing.SourceId == arrangement ? existing
				: _frames[AddRoot(arrangement, startOrder: order, revision: run.CurrentRevision)];
			newSequence.Order = order;
			newSequence.ActiveEntry = selected;
			newSequence.StartRowOverride = null;
			newSequence.PreviousSequenceIndex = order;
			newSequence.AbsoluteIndex = Math.Max(1, newSequence.AbsoluteIndex);
			newSequence.OrdersEnded = false;
			newSequence.OrderFrameId = pattern.Id;
		}
		if (!ReferenceEquals(oldSequence, newSequence))
		{
			if (oldSequence is not null)
			{
				// Its other completed-order producers and their delayed
				// descendants remain alive, but it may not enter more orders.
				oldSequence.Children.Remove(pattern.Id);
				oldSequence.OrderFrameId = null;
				oldSequence.OrdersEnded = true;
			}
			if (newSequence is not null)
				newSequence.Children.Add(pattern.Id);
			pattern.ParentId = newSequence?.Id;
			SetInvocationDepth(pattern, newSequence is null ? 0 : newSequence.Depth + 1);
			pattern.RetargetedPath = new RetargetedCyclePath(pattern.SourceId, newSequence?.CurrentCyclePath);
		}

		run.Root = newSequence?.Id ?? pattern.Id;
		run.Start = run.Start with { Source = arrangement, Order = order, Row = visit.Row };
		run.Traversal = traversal;
		run.RepeatRow = 0;
		// The authoring association changes, not the original acquisition
		// identity. Exact claims and delayed emissions still name that visit.
		run.LastVisit = visit with
		{
			SequenceId = newSequence?.SourceId,
			SequenceEntryIndex = newSequence is null ? null : order,
			StartRow = selected?.StartRow,
		};
		return true;
	}

	private void SetInvocationDepth(Invocation invocation, int depth)
	{
		invocation.Depth = depth;
		foreach (long id in invocation.Children)
			SetInvocationDepth(_frames[id], depth + 1);
	}

	/// <summary>Change only the next undecided traversal boundary of the
	/// active exact generation. The current occurrence is already the P
	/// repeat scope; a previously committed repeat remains irrevocable.</summary>
	public bool SetRecordingTraversal(long generation, RecordingTraversal traversal)
	{
		if (_automaticRun is not { Recording: true } run || run.Generation != generation
			|| traversal is not (RecordingTraversal.PatternRepeat or RecordingTraversal.SequenceOneShot))
			return false;
		run.Traversal = traversal;
		return true;
	}

	/// <summary>Disarm without parking or ending the acquired row. Keep its
	/// actual visit and history generation for already-admitted gestures
	/// and reservations. The transport must close the admission cutoff
	/// before sending this producer command. This primitive handles the
	/// unchanged arrangement context; cross-context promotion is separate.</summary>
	public bool DisarmRecording(long generation, RecordingTraversal traversal,
		ObjectId? arrangement = null, int? occurrence = null)
	{
		if (_automaticRun is not { Recording: true } run || run.Generation != generation
			|| _pause is not null
			|| traversal is not (RecordingTraversal.PatternRepeat or RecordingTraversal.SequenceOneShot)
			|| !_frames.TryGetValue(run.Root, out Invocation? root)
			|| (arrangement is null && root.IsSequence && traversal == RecordingTraversal.PatternRepeat))
			return false;
		// The dormant manual acquisition lane is not an audible tail.
		// It must not keep the now finite ordinary head alive forever;
		// preserve all its already committed delayed/recursive work.
		long? parkedCursor = null;
		if (run.Start.ManualRoot is long manualRoot)
		{
			if (!_frames.TryGetValue(manualRoot, out Invocation? manual)
				|| manual.PatternId is not long cursor || !_timeline.IsAwaitingManualRow(cursor))
				return false;
			parkedCursor = cursor;
		}
		if (arrangement is { } target
			&& !TryRetargetRoot(run.HeadGeneration, target, occurrence, traversal, recording: true))
			return false;
		if (parkedCursor is long retire)
		{
			_timeline.RetireParkedManual(retire);
			run.Start = run.Start with { ManualRoot = null };
		}
		run.Recording = false;
		run.Traversal = traversal;
		run.RepeatRow = 0;
		return true;
	}

	/// <summary>Prepare a fresh recording admission on a compatible active
	/// ordinary Data row in exactly the same arrangement. The active
	/// acquired row and its original projection/provenance remain intact.
	/// A parked manual root is only needed for subsequent Pause/editing,
	/// not to produce this moving take. No automatic cursor is recreated.</summary>
	public bool TryArmRecording(long headGeneration, ObjectId arrangement,
		long? manualRoot, RecordingTraversal traversal, out long generation, out long parkedRoot,
		ObjectId? selectedPattern = null, int? selectedOccurrence = null, bool admitRecording = true)
	{
		generation = 0;
		parkedRoot = 0;
		if (_automaticRun is not { Recording: false } run || run.HeadGeneration != headGeneration
			|| run.LastVisit is not { } visit
			|| traversal is not (RecordingTraversal.PatternRepeat or RecordingTraversal.SequenceOneShot)
			|| run.PendingJump.HasValue || run.RepeatPending || _pause is not null
			|| !_patternOwners.TryGetValue(visit.PatternCursorId, out long frameId)
			|| !_frames.TryGetValue(frameId, out var frame)
			|| frame.ActiveRootVisit is not { } acquired || acquired.Ordinal != visit.Ordinal)
			return false;
		bool sameArrangement = (visit.SequenceId ?? visit.PatternId) == arrangement;
		if (!sameArrangement && (selectedPattern != visit.PatternId || manualRoot.HasValue))
			return false;
		if (!_resolver.TryResolve(arrangement, out var source))
			return false;
		int? parkOrder = null;
		if (source is DataSequenceDefinition sequence)
		{
			int preferred = (sameArrangement ? visit.SequenceEntryIndex : selectedOccurrence) ?? -1;
			if ((uint)preferred < (uint)sequence.Entries.Count
				&& _resolver.TryResolve(sequence.Entries[preferred].PatternId, out var preferredSource)
				&& preferredSource is DataPatternDefinition)
				parkOrder = preferred;
			else
				for (int i = 0; i < sequence.Entries.Count; i++)
					if (_resolver.TryResolve(sequence.Entries[i].PatternId, out var candidate)
						&& candidate is DataPatternDefinition)
					{
						parkOrder = i;
						break;
					}
			if (!parkOrder.HasValue) return false;
		}
		else if (source is not DataPatternDefinition || arrangement != visit.PatternId)
			return false;
		if (manualRoot is long existing)
		{
			if (!_frames.TryGetValue(existing, out Invocation? manual)
				|| !manual.IsManualRoot || manual.SourceId != arrangement)
				return false;
			parkedRoot = existing;
		}
		if (!sameArrangement && (!TryRetargetOrdinaryRoot(headGeneration, arrangement,
			selectedOccurrence, RecordingTraversal.SequenceOneShot) || run.LastVisit is not { }))
			return false;
		visit = run.LastVisit!.Value;
		if (!manualRoot.HasValue)
			parkedRoot = parkOrder is int order
				? AddManualSequenceRoot(arrangement, order, run.CurrentRevision)
				: AddManualRoot(arrangement, run.CurrentRevision);
		run.Start = run.Start with { ManualRoot = parkedRoot };
		if (!admitRecording)
		{
			// A non-recording Pause requires the same parked acquisition
			// authority, but creates no recording ingress generation.
			generation = run.Generation;
			return true;
		}
		run.Generation = generation = checked(++_nextRecordingGeneration);
		run.Recording = true;
		run.Traversal = traversal;
		run.RepeatRow = 0;
		_lastRecordingTermination = null;
		RecordingVisitBegan?.Invoke(generation, visit);
		if (run.LastProjectedEnd is TimeSpan projected)
			RecordingVisitTimingProjected?.Invoke(generation, visit, projected);
		return true;
	}

	/// <summary>Accept a deliberate destination for the next uncommitted
	/// natural row boundary. Only the newest uncommitted request survives.
	/// The current row continues normally, including its cleanup and actual
	/// duration; neither a UI cursor move nor early manual row delivery.</summary>
	public bool RequestRecordingJump(long generation, ObjectId patternId, int row,
		int? sequenceEntryIndex)
	{
		if (_automaticRun is not { Recording: true } run || run.Generation != generation
			|| run.Start.ManualRoot is not long manualRoot || run.LastVisit is not { } visit)
			return false;
		// Validate the exact editable occurrence against the active prepared
		// geometry, including a deliberate destination before StartRow.
		AutomaticTransition target = ResolveManualAutomaticStart(manualRoot,
			row, patternId, sequenceEntryIndex, run.CurrentRevision);
		run.PendingJump = target;
		if (_pause is null && !run.JumpArmed && !run.JumpReady)
			run.JumpArmed = _timeline.TryRequestAutomaticPause(visit.PatternCursorId);
		return true;
	}

	// Compatibility of immutable row geometry is established from
	// off-producer preparation before this generation-fenced exchange.
	public RecordingRevisionPublication PublishRecordingRevision(long generation,
		long publication, ManualCatalog revision, bool sameGeometry)
		=> _automaticRun is { Recording: true } run && run.Generation == generation
			? PublishAutomaticRevision(run.HeadGeneration, publication, revision, sameGeometry)
			: RecordingRevisionPublication.Stale;

	/// <summary>One compatible catalog exchange for both automatic policies.
	/// The caller owns the differing incompatible-publication policy.</summary>
	public RecordingRevisionPublication PublishAutomaticRevision(long generation,
		long publication, ManualCatalog revision, bool sameGeometry)
	{
		if (_automaticRun is not { } run || run.HeadGeneration != generation
			|| publication <= run.RevisionPublication)
			return RecordingRevisionPublication.Stale;
		if (run.CurrentRevision is not { } current || !sameGeometry
			|| !ReferenceEquals(current.Metadata, revision.Metadata))
			return RecordingRevisionPublication.Incompatible;
		run.CurrentRevision = revision;
		run.RevisionPublication = publication;
		return RecordingRevisionPublication.Accepted;
	}

	private ManualCatalog? GetRecordingRevision() => _automaticRun?.CurrentRevision;

	private void ConfigureRecordingCursor(long invocation, ManualCatalog? revision)
	{
		if (revision is not null && _frames[invocation].PatternId is long cursor)
			_timeline.SetRecordingRevisionProvider(cursor,
				_recordingRevisionProvider ??= GetRecordingRevision);
	}

	private sealed class PauseLatch(AutomaticRun originalRun, RootRowVisit original,
		TimeSpan requestedAt)
	{
		public AutomaticRun OriginalRun { get; } = originalRun;
		public RootRowVisit Original { get; } = original;
		public long PausedGeneration { get; set; } = originalRun.Generation;
		public TimeSpan RequestedAt { get; set; } = requestedAt;
		public TimeSpan? EndTime { get; set; }
		public PatternFlowControl Flow { get; set; }
		public bool DiscardOnEnd { get; set; }
		public RootRowVisit? CatchUp { get; set; }
		public long CatchUpGeneration { get; set; }
		public TimeSpan? CatchUpEnd => CatchUp is RootRowVisit visit && EndTime is TimeSpan end
			? visit.StartTime + (end - Original.StartTime) : null;
	}

	private PauseLatch? _pause;
	public bool RecordingPauseBoundaryPending => _pause is { EndTime: null };

	public RecordingPause? PausedRecording => _pause is { DiscardOnEnd: false } pause
		? new(pause.PausedGeneration, pause.Original, pause.RequestedAt, pause.EndTime)
		: null;

	// Recording intervals include catch-up; actual RootRowVisit callbacks
	// remain exclusively ordinary scheduler acquisition/completion.
	public event Action<long, RootRowVisit>? RecordingVisitBegan;
	// One immutable quantization reference per acquired visit, distinct
	// from its actual traversal end. Published after initial due work.
	public event Action<long, RootRowVisit, TimeSpan>? RecordingVisitTimingProjected;
	public event Action<long, RootRowVisit, TimeSpan>? RecordingVisitEnded;

	/// <summary>Producer-owned recording acquisition generation, separate
	/// from individual ordinary invocations across natural repeat.</summary>
	public long? ActiveRecordingGeneration => _automaticRun is { Recording: true } run
		? run.Generation : null;
	public long? ActiveRecordingRootInvocation => _automaticRun is { Recording: true } run
		? run.Root : null;
	public RecordingHeadTermination? LastRecordingTermination => _lastRecordingTermination;
	public event Action<RecordingHeadTermination>? RecordingHeadEnded;

	/// <summary>Producer-only root event provenance, before recursive
	/// source instantiation/transformation. No descendant emission is
	/// reported here. M5b may use this boundary to reconcile a precisely
	/// identified authored start with a pre-admitted live articulation.</summary>
	public event Action<RootRowEmission, NoteEvent>? RootRowEventEmitting;

	/// <summary>Optional recording-owner claim of the authored root
	/// Note-column operation. Called on the producer before displacement,
	/// recursive instantiation or application. A claim excludes independent
	/// SCx, retrigger, intentional SEy repeats, other row fields/effects,
	/// Script and descendant events. Match only the actual visit/channel.</summary>
	public Func<RootRowEmission, ChannelTarget, NoteCommand, bool>? ClaimRecordingRootNote { get; set; }

	private bool _disposed;

	public IncrementalRecursiveTimeline(
		SequencingContext root,
		IIncrementalInvocationResolver resolver,
		IIncrementalScriptSourceCompiler? scripts = null)
	{
		_root = root ?? throw new ArgumentNullException(nameof(root));
		_resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
		_scripts = scripts;
		_root.IsFlattenedSource = sourceId =>
			_resolver.TryResolve(sourceId, out SongObject? definition)
			&& definition is PatternDefinition or SequenceDefinition;
		_timeline = new IncrementalPatternTimeline(root);
		_timeline.RowVisitBegan += ReportRowVisitBegan;
		_timeline.RowVisitEnded += ReportRowVisitEnded;
		_timeline.RowsEnded += ReportRowsEnded;
	}

	/// <summary>Realtime playback-follow reports rows of the requested
	/// root Pattern or the direct Pattern orders of a requested root Sequence.
	/// Flattened child Pattern/Sequence notes run on the same clock, but must
	/// not replace the position of the Pattern being played in the editor.
	/// No future orders are traversed to construct this feed.</summary>
	public event Action<ObjectId, int, ObjectId?, int?, TimeSpan>? RowBegan;

	/// <summary>Optional, editor-only positions with the source span of the
	/// Play invocation whose returned SequenceEntry became the active order.
	/// The ordinary RowBegan event remains unchanged.</summary>
	public event Action<ObjectId, int, ObjectId?, int?, TimeSpan,
		SequenceCallsite?>? EditorRowBegan;

	/// <summary>Editor-only root Script Pattern action observed at its
	/// resolved musical deadline, never at Roslyn helper evaluation time.</summary>
	public event Action<ObjectId, int, TimeSpan, SequenceCallsite>?
		EditorPatternActionBegan;

	/// <summary>Playback-loop boundary for a directly played root Pattern.
	/// A flattened child completing its rows cannot restart its parent;
	/// a child remaining active cannot postpone the root's boundary.</summary>
	public event Action<long, TimeSpan>? RootPatternRowsEnded;

	private void ReportRowsEnded(long cursorId, TimeSpan time)
	{
		if (_patternOwners.TryGetValue(cursorId, out long frameId)
			&& _frames.TryGetValue(frameId, out Invocation? frame)
			&& frame.ParentId is null)
		{
			if (_automaticRun is { } run && run.Root == frameId)
			{
				if (run.Recording && run.LastFlow.HasControl)
					EndAutomaticRun(run, RecordingHeadEndReason.ForeignFlow, time, run.LastFlow);
				else if (run.Traversal == RecordingTraversal.PatternRepeat)
					run.RepeatPending = true;
				else
					EndAutomaticRun(run, RecordingHeadEndReason.NaturalEnd, time, run.LastFlow);
			}
			RootPatternRowsEnded?.Invoke(frameId, time);
		}
	}

	/// <summary>Producer-only row commitment and natural row completion.
	/// Includes empty rows and revisits; excludes flattened descendants.
	/// Completion reports the real shared-clock boundary and the effective
	/// flow command. Cancellation is not a fabricated natural completion.
	/// Subscribers must not block or modify the scheduler from these callbacks.
	/// </summary>
	public event Action<RootRowVisit>? RootRowVisitBegan;
	public event Action<RootRowVisit, TimeSpan, PatternFlowControl>? RootRowVisitEnded;

	private void ReportRowVisitBegan(PatternRowVisit visit)
	{
		if (!_patternOwners.TryGetValue(visit.CursorId, out long owner)
			|| !_frames.TryGetValue(owner, out Invocation? frame))
			return;
		ObjectId? sequenceId = null;
		int? order = null;
		int? startRow = null;
		SequenceCallsite? callsite = null;
		long root = frame.Id;
		if (frame.ParentId is long parent)
		{
			// Only a direct order of a root Sequence is part of the
			// arrangement being followed. A flattened child (including an
			// order of a nested Sequence) is a sound source, not a new
			// playback cursor in the parent editor.
			if (!_frames.TryGetValue(parent, out Invocation? ancestor)
				|| !ancestor.IsSequence || ancestor.ParentId is not null)
				return;
			root = ancestor.Id;
			sequenceId = ancestor.SourceId;
			order = ancestor.Order;
			startRow = ancestor.ActiveEntry?.StartRow;
			callsite = ancestor.ActiveEntry?.EditorCallsite;
		}
		ObjectId patternSource = frame.SourceId;
		if (frame.ManualSequence is { } manualSequence
			&& visit.ManualOccurrence is { } occurrence)
		{
			patternSource = occurrence.PatternId;
			sequenceId = manualSequence.Id;
			order = occurrence.Order;
			if (order is int index)
				startRow = manualSequence.Entries[index].StartRow;
		}
		_timeline.SetRootRowOrigin(visit.CursorId, visit.Ordinal, root, frame.CurrentCyclePath);
		RootRowVisit rootVisit = new(root, visit.CursorId, visit.Ordinal,
			patternSource, sequenceId, order, visit.Row, visit.RowCount,
			startRow, frame.IsDataPattern, visit.StartTime,
			visit.Revision ?? frame.Revision);
		if (_automaticRun is { } run && run.Root == rootVisit.RootInvocationId)
		{
			if (run.LastFlow.HasControl)
				rootVisit = rootVisit with { IsAuthoredFlowDestination = true };
			if (run.MarkNavigationDestination)
			{
				rootVisit = rootVisit with { IsNavigationDestination = true };
				run.MarkNavigationDestination = false;
			}
			run.LastVisit = rootVisit;
			run.LastProjectedEnd = null;
			// A request at an already committed transition belongs to
			// the next acquired row's natural boundary.
			if (run.PendingJump.HasValue && !run.JumpArmed && !run.JumpReady)
				run.JumpArmed = _timeline.TryRequestAutomaticPause(visit.CursorId);
			frame.ActiveRootVisit = rootVisit;
			RecordingVisitBegan?.Invoke(run.Generation, rootVisit);
		}
		else frame.ActiveRootVisit = rootVisit;
		RootRowVisitBegan?.Invoke(rootVisit);
		RowBegan?.Invoke(patternSource, visit.Row, sequenceId, order, visit.StartTime);
		EditorRowBegan?.Invoke(patternSource, visit.Row, sequenceId, order,
			visit.StartTime, callsite);
	}

	private void ReportRowVisitEnded(PatternRowVisit visit, TimeSpan time,
		PatternFlowControl flow)
	{
		if (!_patternOwners.TryGetValue(visit.CursorId, out long owner)
			|| !_frames.TryGetValue(owner, out Invocation? frame)
			|| frame.ActiveRootVisit is not RootRowVisit rootVisit
			|| rootVisit.Ordinal != visit.Ordinal)
			return;
		frame.ActiveRootVisit = null;
		if (_pause is { } pause && pause.Original.Ordinal == rootVisit.Ordinal)
		{
			pause.EndTime = time;
			pause.Flow = flow;
			RecordingVisitEnded?.Invoke(pause.OriginalRun.Generation, rootVisit, time);
			if (_automaticRun is { } resumed && resumed.LastVisit?.Ordinal == rootVisit.Ordinal)
				resumed.LastFlow = flow;
			// A catch-up stopped before the original duration became known
			// can now resolve previously admitted timestamps. Newer history
			// generations ignore this completion.
			if (_automaticRun is null && pause.CatchUp is RootRowVisit stopped
				&& pause.CatchUpEnd is TimeSpan stoppedEnd)
			{
				RecordingVisitEnded?.Invoke(pause.CatchUpGeneration, stopped, stoppedEnd);
				pause.CatchUp = null;
			}
			if (pause.DiscardOnEnd)
				DiscardRecordingPause();
		}
		else if (_automaticRun is { } run && run.LastVisit is { } associated && associated.Ordinal == rootVisit.Ordinal)
		{
			run.LastFlow = flow;
			RecordingVisitEnded?.Invoke(run.Generation, associated, time);
			if (run.PendingJump.HasValue && run.JumpArmed)
				run.JumpReady = true;
		}
		if (_automaticTransition is { } transition
			&& transition.ManualRoot == rootVisit.RootInvocationId
			&& _timeline.IsAwaitingManualRow(visit.CursorId)
			&& (!transition.After.HasValue
				|| time > transition.After.Value && time <= transition.Through!.Value))
			_automaticTransitionReady = true;
		RootRowVisitEnded?.Invoke(rootVisit, time, flow);
	}

	/// <summary>Optional live playback source of remembered note volume.
	/// The renderer includes note-volume slides and NNA, which cannot be
	/// inferred from raw sequencing effect memory alone.</summary>
	public Func<long, int, TimeSpan, double>? ReadRememberedNoteVolume { get; set; }

	public event Action<long, VirtualChannelIdentity>? VirtualChannelFinalUse
	{
		add => _timeline.VirtualChannelFinalUse += value;
		remove => _timeline.VirtualChannelFinalUse -= value;
	}

	public event Action<long>? ScopeRetired;
	/// <summary>Explicit subtree cancellation (as opposed to natural
	/// completion) cuts voices belonging to the cancelled scope.</summary>
	public event Action<long>? ScopeCanceled;

	public TimeSpan Elapsed => _timeline.Elapsed;
	public double Tick => _timeline.Tick;
	public bool IsComplete => _frames.Count == 0 && _timeline.IsComplete;

	/// <summary>
	/// Begin a top-level Pattern or data Sequence at the current shared
	/// musical position. A root may be added while another root is running.
	/// Optional revision pins Data Pattern content for the entire subtree.
	/// The resolver/compiler must have been prepared from that revision's
	/// compatible base; different base epochs require separate timelines.
	/// Legacy callers retain their existing snapshot behavior.
	/// </summary>
	public long AddRoot(ObjectId sourceId, int startOrder = 0,
		int? startRow = null,
		Func<SequenceOrderJumpEncounter, bool>? shouldFollowOrderJump = null,
		ManualCatalog? revision = null)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (startOrder < 0 || startRow < 0)
			throw new ArgumentOutOfRangeException(nameof(startOrder));
		if (!_resolver.TryResolve(sourceId, out SongObject? source) || source is null)
			throw new ArgumentException("Root source could not be resolved.", nameof(sourceId));
		if (revision is not null && _revisionBase is not null
			&& !ReferenceEquals(_revisionBase, revision.Metadata))
			throw new ArgumentException("A timeline cannot mix incompatible song revision bases.", nameof(revision));
		long invocation = AddInvocation(source, _root, null, startOrder, startRow,
			shouldFollowOrderJump, revision: revision);
		if (revision is not null)
			_revisionBase = revision.Metadata;
		return invocation;
	}

	/// <summary>Cold ordinary realtime start on the same automatic acquisition
	/// run as manual-to-recording start. No manual row, ingress admission or
	/// separate repeat callback. A frozen/offline AddRoot remains independent.
	/// The catalog must already have been prepared by the playback factory.</summary>
	public long AddAutomaticRoot(ObjectId sourceId, ManualCatalog revision,
		int startOrder = 0, int? startRow = null, bool repeatPattern = false)
	{
		ArgumentNullException.ThrowIfNull(revision);
		EnsureNoAutomaticTransition();
		if (repeatPattern && (!_resolver.TryResolve(sourceId, out SongObject? source)
			|| source is not PatternDefinition))
			throw new ArgumentException("Only a standalone Pattern may repeat.", nameof(sourceId));
		long root = AddRoot(sourceId, startOrder, startRow, revision: revision);
		AutomaticTransition transition = new(null, sourceId, startOrder, startRow ?? 0,
			revision, null, null, repeatPattern ? RecordingTraversal.PatternRepeat : RecordingTraversal.SequenceOneShot);
		_automaticRun = new(checked(++_nextRecordingGeneration), root, transition, recording: false);
		_lastRecordingTermination = null;
		ConfigureRecordingCursor(root, revision);
		return root;
	}

	/// <summary>Start an explicitly supplied Data Pattern root, using the
	/// same recursive invocation ownership as ordinary playback.</summary>
	public long AddManualRoot(ObjectId sourceId, ManualCatalog? revision = null)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (!_resolver.TryResolve(sourceId, out SongObject? source)
			|| source is not DataPatternDefinition pattern)
			throw new ArgumentException("A manual root requires a Data Pattern.", nameof(sourceId));
		ValidateRevisionBase(revision);
		long invocation = AddInvocation(pattern, _root, null, manualRoot: true, revision: revision);
		if (revision is not null)
			_revisionBase = revision.Metadata;
		return invocation;
	}

	/// <summary>A manual Data Sequence is one parked Pattern cursor with a
	/// stable Sequence owner. No automatic orders are entered or primed.</summary>
	public long AddManualSequenceRoot(ObjectId sequenceId, int initialOrder, ManualCatalog? revision = null)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (!_resolver.TryResolve(sequenceId, out SongObject? source)
			|| source is not DataSequenceDefinition sequence)
			throw new ArgumentException("Manual Sequence playback requires a Data Sequence.", nameof(sequenceId));
		DataPatternDefinition pattern = ResolveManualOccurrence(sequence, initialOrder, null);
		ValidateRevisionBase(revision);
		long invocation = AddInvocation(pattern, _root, null, manualRoot: true, manualSequence: sequence, revision: revision);
		if (revision is not null)
			_revisionBase = revision.Metadata;
		return invocation;
	}

	private void ValidateRevisionBase(ManualCatalog? revision)
	{
		if (revision is not null && _revisionBase is not null
			&& !ReferenceEquals(_revisionBase, revision.Metadata))
			throw new ArgumentException("A timeline cannot mix incompatible song revision bases.", nameof(revision));
	}

	private DataPatternDefinition ResolveManualOccurrence(DataSequenceDefinition sequence,
		int order, ObjectId? patternId)
	{
		if ((uint)order >= (uint)sequence.Entries.Count)
			throw new ArgumentOutOfRangeException(nameof(order));
		SequenceEntry entry = sequence.Entries[order];
		if ((patternId.HasValue && entry.PatternId != patternId.Value)
			|| !_resolver.TryResolve(entry.PatternId, out SongObject? source)
			|| source is not DataPatternDefinition pattern)
			throw new ArgumentException("Occurrence must resolve to the specified Data Pattern.", nameof(patternId));
		return pattern;
	}

	private DataPatternDefinition ResolveManualRow(long invocationId, int row,
		int? selectedChannel, ObjectId? patternId, int? sequenceEntryIndex,
		DataPatternDefinition.CapturedRow? capture, ManualCatalog? revision = null)
	{
		RequireRootPatternCursor(invocationId);
		Invocation frame = _frames[invocationId];
		if (frame.RevisionAwareManual != (revision is not null))
			throw new ArgumentException("Manual delivery revision must match the root's revision mode.", nameof(revision));
		ValidateRevisionBase(revision);
		DataPatternDefinition pattern;
		if (frame.ManualSequence is { } sequence)
		{
			if (sequenceEntryIndex is not int order || !patternId.HasValue)
				throw new ArgumentException("A Sequence delivery requires Pattern and occurrence identity.");
			pattern = ResolveManualOccurrence(sequence, order, patternId);
			// Explicit delivery does not redefine the natural Sequence entry offset.
		}
		else
		{
			if (sequenceEntryIndex.HasValue || (patternId.HasValue && patternId.Value != frame.SourceId)
				|| !_resolver.TryResolve(frame.SourceId, out SongObject? source)
				|| source is not DataPatternDefinition direct)
				throw new ArgumentException("Delivery must belong to the original Data Pattern.", nameof(patternId));
			pattern = direct;
		}
		if (revision is not null)
		{
			if (capture is null || !revision.TryGet(pattern.Id, out DataPatternDefinition.FrozenContent? frozen))
				throw new ArgumentException("Revision-aware delivery requires its exact captured row.", nameof(capture));
			frozen.ValidateCapture(capture, row, selectedChannel);
		}
		if (capture is not null)
		{
			capture.ValidateIdentity(pattern.Id, row, selectedChannel);
			return pattern;
		}
		if ((uint)row >= (uint)pattern.RowCount)
			throw new ArgumentOutOfRangeException(nameof(row));
		if (selectedChannel is int channel && (uint)channel >= (uint)pattern.ChannelCount)
			throw new ArgumentOutOfRangeException(nameof(selectedChannel));
		return pattern;
	}

	public void ValidateManualRow(long invocationId, int row, int? selectedChannel,
		ObjectId? patternId, int? sequenceEntryIndex, DataPatternDefinition.CapturedRow? capture = null,
		ManualCatalog? revision = null)
		=> ResolveManualRow(invocationId, row, selectedChannel, patternId, sequenceEntryIndex, capture, revision);

	private long RequireRootPatternCursor(long invocationId)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (!_frames.TryGetValue(invocationId, out Invocation? frame)
			|| frame.ParentId is not null || frame.PatternId is not long pattern)
			throw new ArgumentOutOfRangeException(nameof(invocationId));
		return pattern;
	}

	public bool OfferManualRowAtBoundary(long invocationId, int row,
		TimeSpan after, TimeSpan through, int? selectedChannel = null,
		ObjectId? patternId = null, int? sequenceEntryIndex = null,
		DataPatternDefinition.CapturedRow? capture = null, ManualCatalog? revision = null)
		=> _timeline.OfferManualRowAtBoundary(RequireRootPatternCursor(invocationId),
			row, after, through, selectedChannel,
			ResolveManualRow(invocationId, row, selectedChannel, patternId, sequenceEntryIndex, capture, revision),
			sequenceEntryIndex, capture, revision);

	public bool WithdrawManualRowOffer(long invocationId)
		=> _timeline.WithdrawManualRowOffer(RequireRootPatternCursor(invocationId));

	public void DeliverManualRow(long invocationId, int row, int? selectedChannel = null,
		ObjectId? patternId = null, int? sequenceEntryIndex = null,
		DataPatternDefinition.CapturedRow? capture = null, ManualCatalog? revision = null)
		=> _timeline.DeliverManualRow(RequireRootPatternCursor(invocationId), row, selectedChannel,
			ResolveManualRow(invocationId, row, selectedChannel, patternId, sequenceEntryIndex, capture, revision),
			sequenceEntryIndex, capture, revision);

	/// <summary>Validate a deliberate automatic start in the same root
	/// scope as a parked/manual editor. The normal Sequence entry offset
	/// is not a restriction on a real authored start position.</summary>
	public void ValidateManualAutomaticStart(long manualRoot, int row, ObjectId? patternId,
		int? sequenceEntryIndex, ManualCatalog? revision = null)
		=> ResolveManualAutomaticStart(manualRoot, row, patternId, sequenceEntryIndex, revision);

	private AutomaticTransition ResolveManualAutomaticStart(long manualRoot, int row,
		ObjectId? patternId, int? sequenceEntryIndex, ManualCatalog? revision)
	{
		RequireRootPatternCursor(manualRoot);
		Invocation manual = _frames[manualRoot];
		if (!manual.IsManualRoot)
			throw new ArgumentException("A manual root is required.", nameof(manualRoot));
		if (manual.RevisionAwareManual != (revision is not null))
			throw new ArgumentException("Automatic start revision must match the manual root's revision mode.", nameof(revision));
		ValidateRevisionBase(revision);

		DataPatternDefinition definition;
		int order = 0;
		if (manual.ManualSequence is { } sequence)
		{
			if (sequenceEntryIndex is not int index || !patternId.HasValue)
				throw new ArgumentException("A Sequence start requires Pattern and occurrence identity.");
			order = index;
			definition = ResolveManualOccurrence(sequence, order, patternId);
		}
		else
		{
			if (sequenceEntryIndex.HasValue || (patternId.HasValue && patternId.Value != manual.SourceId)
				|| !_resolver.TryResolve(manual.SourceId, out SongObject? source)
				|| source is not DataPatternDefinition direct)
				throw new ArgumentException("Start must belong to the original Data Pattern.", nameof(patternId));
			definition = direct;
		}
		int count = definition.RowCount;
		if (revision is not null)
		{
			if (!revision.TryGet(definition.Id, out DataPatternDefinition.FrozenContent? frozen))
				throw new ArgumentException("Start Pattern is missing from the revision.", nameof(revision));
			count = frozen.RowCount;
		}
		if ((uint)row >= (uint)count)
			throw new ArgumentOutOfRangeException(nameof(row));
		return new(manualRoot, manual.SourceId, order, row, revision, null, null, RecordingTraversal.SequenceOneShot);
	}

	/// <summary>Disarm at the caller's current PCM producer boundary,
	/// selecting the actually acquired cursor visit without draining into
	/// a successor first. Let that row execute to its ordinary endpoint.</summary>
	public RecordingPause RequestRecordingPause(TimeSpan producerTime)
		=> RequestRecordingPauseCore(producerTime, RecordingHeadEndReason.ResumablePause);

	public RecordingPause RequestOrdinaryPause(TimeSpan producerTime)
		=> RequestRecordingPauseCore(producerTime, RecordingHeadEndReason.ResumablePause, recording: false);

	public void RetireIncompatibleRecording(TimeSpan producerTime)
		=> RetireRecording(producerTime, RecordingHeadEndReason.IncompatibleRevision);

	public void InvalidateRecording(TimeSpan producerTime)
		=> RetireRecording(producerTime, RecordingHeadEndReason.Invalidated);

	private void RetireRecording(TimeSpan producerTime, RecordingHeadEndReason reason)
	{
		if (_automaticRun is { Recording: true })
			_ = RequestRecordingPauseCore(producerTime, reason);
		if (_pause is not { } pause)
			return;
		if (pause.EndTime.HasValue)
			DiscardRecordingPause();
		else
			pause.DiscardOnEnd = true;
	}

	private RecordingPause RequestRecordingPauseCore(TimeSpan producerTime,
		RecordingHeadEndReason reason, bool recording = true)
	{
		AutomaticRun run = _automaticRun is { } active && active.Recording == recording
			? active : throw new InvalidOperationException("No matching active automatic head.");
		RootRowVisit visit = run.LastVisit
			?? throw new InvalidOperationException("No committed recording visit.");
		if (producerTime < Elapsed || producerTime < visit.StartTime)
			throw new ArgumentOutOfRangeException(nameof(producerTime));
		if (_pause is { } existing)
		{
			// Repeatedly stopping catch-up never rewinds or re-executes
			// the interrupted ordinary row.
			if (existing.CatchUpEnd is TimeSpan end)
			{
				RecordingVisitEnded?.Invoke(run.Generation, visit, end);
				existing.CatchUp = null;
			}
			existing.PausedGeneration = run.Generation;
			existing.RequestedAt = producerTime;
			run.PendingJump = null;
			EndAutomaticRun(run, reason, producerTime,
				existing.Flow);
			return PausedRecording!.Value;
		}
		// A requested jump parks the same automatic cursor at its
		// natural boundary. Explicit pause supersedes an uncommitted
		// jump without requesting a second park operation.
		if (!run.JumpArmed)
			_timeline.RequestAutomaticPause(visit.PatternCursorId);
		_pause = new(run, visit, producerTime);
		if (run.JumpReady)
		{
			_pause.EndTime = Elapsed;
			_pause.Flow = run.LastFlow;
		}
		run.PendingJump = null;
		EndAutomaticRun(run, reason, producerTime,
			PatternFlowControl.None);
		return PausedRecording!.Value;
	}

	/// <summary>Resume only the exact selected authored occurrence in the
	/// same retained session. Start a new recording generation immediately;
	/// even if the old row is still finishing, no backing is replayed. Its
	/// real duration determines the catch-up deadline when it becomes known.</summary>
	public bool TryResumeRecordingPause(long manualRoot, int row, ObjectId? patternId,
		int? sequenceEntryIndex, ManualCatalog? revision, RecordingTraversal traversal,
		out long root)
	{
		root = 0;
		if (_pause is not { DiscardOnEnd: false } pause || _automaticRun is not null)
			return false;
		RootRowVisit original = pause.Original;
		if (manualRoot != pause.OriginalRun.Start.ManualRoot || row != original.Row
			|| sequenceEntryIndex != original.SequenceEntryIndex
			|| (patternId ?? pause.OriginalRun.Start.Source) != original.PatternId
			|| !ReferenceEquals(revision?.Metadata, original.Revision?.Metadata))
			return false;
		// A paused scripted order can be resumed, but never started as
		// a fresh editable Data row. Its already-acquired script cursor
		// and exact occurrence are retained, as for a Data row.
		AutomaticTransition start = original.IsDataPattern
			? ResolveManualAutomaticStart(manualRoot, row, patternId, sequenceEntryIndex, revision)
			: pause.OriginalRun.Start with { Order = sequenceEntryIndex!.Value, Row = row, Revision = revision };
		AutomaticRun run = new(checked(++_nextRecordingGeneration), pause.OriginalRun.Root,
			start with { Traversal = traversal });
		RootRowVisit visit = original with { StartTime = Elapsed, IsCatchUp = true };
		pause.CatchUp = visit;
		pause.CatchUpGeneration = run.Generation;
		run.LastVisit = visit;
		run.LastFlow = pause.Flow;
		_automaticRun = run;
		_lastRecordingTermination = null;
		RecordingVisitBegan?.Invoke(run.Generation, visit);
		root = run.Root;
		return true;
	}

	/// <summary>Discard a completed latch, retaining all existing voices,
	/// wall deadlines and descendant producers; a different manual/record
	/// row may then acquire ordinary backing in the same source.</summary>
	public void DiscardRecordingPause()
	{
		if (_pause is not { } pause)
			return;
		if (_automaticRun is not null || !pause.EndTime.HasValue)
			throw new InvalidOperationException("Finish or explicitly invalidate the pending recording pause first.");
		if (_frames.TryGetValue(pause.OriginalRun.Root, out Invocation? frame)
			&& frame.IsSequence)
		{
			frame.OrdersEnded = true;
			frame.OrderFrameId = null;
		}
		_timeline.DiscardParkedAutomatic(pause.Original.PatternCursorId);
		_pause = null;
	}

	private TimeSpan? CatchUpDeadline => _automaticRun is not null
		? _pause?.CatchUpEnd : null;

	private void CompleteCatchUp()
	{
		PauseLatch pause = _pause ?? throw new InvalidOperationException("Missing catch-up latch.");
		AutomaticRun run = _automaticRun ?? throw new InvalidOperationException("No resumed recording.");
		RootRowVisit visit = pause.CatchUp!.Value;
		RecordingVisitEnded?.Invoke(run.Generation, visit, Elapsed);
		_pause = null;
		if (run.PendingJump.HasValue)
		{
			// Catch-up reaches its own natural boundary; the ordinary
			// cursor is already parked, so do not replay or unpark it.
			run.JumpReady = true;
			run.JumpArmed = true;
			return;
		}
		// Ordinary FinishRow already advanced the cursor's internal flow
		// and loop state. Unpark it at the current shared clock, without
		// reinterpreting any of the interrupted visit.
		_timeline.ResumeAutomatic(pause.Original.PatternCursorId);
	}

	private void EnsureNoAutomaticTransition()
	{
		if (_automaticTransition.HasValue || _completedAutomaticRoot.HasValue
			|| _automaticRun is not null || _pause is not null)
			throw new InvalidOperationException("An automatic acquisition transition is already outstanding.");
	}

	/// <summary>Offer a natural manual row boundary in the producer's
	/// ceiling-frame interval. Starting the successor is deferred until
	/// the real outgoing row has retired, before another clock operation.
	/// Withdraw an unused offer before requesting an early transition.</summary>
	public bool OfferManualAutomaticStart(long manualRoot, int row, ObjectId? patternId,
		int? sequenceEntryIndex, TimeSpan after, TimeSpan through, ManualCatalog? revision = null,
		RecordingTraversal traversal = RecordingTraversal.SequenceOneShot)
	{
		EnsureNoAutomaticTransition();
		AutomaticTransition transition = ResolveManualAutomaticStart(manualRoot, row,
			patternId, sequenceEntryIndex, revision);
		if (through <= after)
			throw new ArgumentOutOfRangeException(nameof(through));
		if (_timeline.IsAwaitingManualRow(RequireRootPatternCursor(manualRoot)))
			return false;
		_automaticTransition = transition with { After = after, Through = through, Traversal = traversal };
		return true;
	}

	public bool WithdrawManualAutomaticStart()
	{
		if (_automaticTransitionReady)
			throw new InvalidOperationException("The automatic successor is already committed.");
		bool unused = _automaticTransition.HasValue;
		_automaticTransition = null;
		return unused;
	}

	/// <summary>Start from the current producer time, retiring any active
	/// manual row by the existing early-delivery cleanup and Tempo policy.
	/// The same timeline and SequencingContext are retained. The ordinary
	/// root scheduler owns all successor rows, effects and child producers.</summary>
	public void BeginManualAutomaticStart(long manualRoot, int row, ObjectId? patternId,
		int? sequenceEntryIndex, ManualCatalog? revision = null,
		RecordingTraversal traversal = RecordingTraversal.SequenceOneShot)
	{
		EnsureNoAutomaticTransition();
		AutomaticTransition transition = ResolveManualAutomaticStart(manualRoot, row,
			patternId, sequenceEntryIndex, revision);
		long cursor = RequireRootPatternCursor(manualRoot);
		_timeline.ParkManualRowAtCurrentTime(cursor);
		_automaticTransition = transition with { Traversal = traversal };
		_automaticTransitionReady = _timeline.IsAwaitingManualRow(cursor);
	}

	private void ActivateAutomaticTransition()
	{
		if (!_automaticTransitionReady || _automaticTransition is not AutomaticTransition transition)
			return;
		_automaticTransition = null;
		_automaticTransitionReady = false;
		long root = AddRoot(transition.Source, transition.Order,
			transition.Row, revision: transition.Revision);
		_completedAutomaticRoot = root;
		_lastRecordingTermination = null;
		_automaticRun = new(checked(++_nextRecordingGeneration), root, transition);
		ConfigureRecordingCursor(root, transition.Revision);
	}

	private void ActivateRecordingJump()
	{
		if (_automaticRun is not { JumpReady: true, PendingJump: { } target } run
			|| run.LastVisit is not { } previous)
			return;
		run.PendingJump = null;
		run.JumpArmed = false;
		run.JumpReady = false;
		run.MarkNavigationDestination = true;
		run.LastFlow = PatternFlowControl.None;
		run.RepeatPending = false;
		// Retire only the unacquired source suffix. Independently
		// sounding voices, previously scheduled wall events, and
		// flattened descendant producers remain on this timeline.
		_timeline.DiscardParkedAutomatic(previous.PatternCursorId);
		if (_frames[run.Root] is { IsSequence: true } sequence)
		{
			// The requested editable occurrence becomes P's exact
			// current scope, or S's actual next order.
			sequence.OrderFrameId = null;
			sequence.Order = target.Order;
			sequence.StartRowOverride = target.Row;
			sequence.PendingFlow = PatternFlowControl.None;
			sequence.OrdersEnded = false;
		}
		else
		{
			run.Root = AddRoot(target.Source, startRow: target.Row,
				revision: run.CurrentRevision);
			ConfigureRecordingCursor(run.Root, run.CurrentRevision);
		}
	}

	private void ActivateRecordingRepeat()
	{
		if (_automaticRun is not { RepeatPending: true } run)
			return;
		run.RepeatPending = false;
		// Standalone P wraps to its natural beginning, not the row
		// selected when the recording head was first activated.
		run.Root = AddRoot(run.Start.Source, startRow: run.RepeatRow,
			revision: run.CurrentRevision);
		ConfigureRecordingCursor(run.Root, run.CurrentRevision);
	}

	private void EndAutomaticRun(AutomaticRun run, RecordingHeadEndReason reason,
		TimeSpan time, PatternFlowControl flow, RecordingFlowDestination? destination = null)
	{
		RecordingHeadTermination end = new(run.Generation, run.Root, reason,
			time, run.LastVisit, flow, destination);
		_automaticRun = null;
		_lastRecordingTermination = end;
		RecordingHeadEnded?.Invoke(end);
	}

	private RecordingFlowDestination? ResolveRecordingFlowDestination(Invocation sequence,
		int targetOrder, PatternFlowControl flow, AutomaticRun run)
	{
		if (sequence.EntrySource is not DataSequenceDefinition orders
			|| (uint)targetOrder >= (uint)orders.Entries.Count)
			return null;
		SequenceEntry entry = orders.Entries[targetOrder];
		if (!_resolver.TryResolve(entry.PatternId, out SongObject? source)
			|| source is not PatternDefinition pattern)
			return null;
		int row = flow.BreakRow ?? entry.StartRow;
		int rowCount = pattern.RowCount;
		if (pattern is DataPatternDefinition && run.CurrentRevision is { } revision)
		{
			if (!revision.TryGet(pattern.Id, out DataPatternDefinition.FrozenContent? frozen))
				return null;
			rowCount = frozen.RowCount;
		}
		return (uint)row < (uint)rowCount
			? new(sequence.SourceId, targetOrder, pattern.Id, row, rowCount, pattern is DataPatternDefinition)
			: null;
	}

	/// <summary>Collect the exact ordinary invocation produced after the
	/// caller has driven the producer through the transition boundary.</summary>
	public long TakeStartedAutomaticRoot()
	{
		long started = _completedAutomaticRoot
			?? throw new InvalidOperationException("No automatic root has been acquired.");
		_completedAutomaticRoot = null;
		return started;
	}

	public bool IsInvocationActive(long invocationId)
		=> _frames.ContainsKey(invocationId);

	/// <summary>
	/// Cancels a subtree immediately. Pending wall deadlines, future orders
	/// and active raw enumerators of descendants are all discarded, while
	/// unrelated sibling invocations continue.
	/// </summary>
	public bool Cancel(long invocationId)
		=> Cancel(invocationId, null);

	/// <summary>
	/// Explicitly cancel a subtree and optionally collect every invocation
	/// removed (including descendants) for renderer-owned voice cancellation.
	/// Natural completion never publishes these cancellation identities.
	/// </summary>
	public bool Cancel(long invocationId, ICollection<long>? canceledInvocations)
		=> Cancel(invocationId, canceledInvocations, null);

	/// <summary>
	/// Also collect Pattern cursor IDs, which are distinct from recursive
	/// frame IDs (especially for Sequence roots and nested orders). The
	/// renderer keys pending events and scoped virtual channels by cursor.
	/// </summary>
	public bool Cancel(long invocationId,
		ICollection<long>? canceledInvocations,
		ICollection<long>? canceledPatternCursors)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (!_frames.ContainsKey(invocationId))
			return false;
		if (_pause is { } pause && pause.OriginalRun.Start.ManualRoot == invocationId
			&& pause.OriginalRun.Root != invocationId)
		{
			long automatic = pause.OriginalRun.Root;
			_pause = null;
			Cancel(automatic, canceledInvocations, canceledPatternCursors);
		}
		if (_automaticRun is { } run && run.Start.ManualRoot == invocationId
			&& run.Root != invocationId)
			Cancel(run.Root, canceledInvocations, canceledPatternCursors);
		if (_automaticRun is { } active && active.Root == invocationId)
			_automaticRun = null;
		if (_pause is { } parked && parked.OriginalRun.Root == invocationId)
			_pause = null;
		if (_automaticTransition?.ManualRoot == invocationId)
		{
			_automaticTransition = null;
			_automaticTransitionReady = false;
		}
		RemoveSubtree(invocationId, canceledInvocations,
			cancelAudible: true,
			canceledPatternCursors: canceledPatternCursors);
		return true;
	}

	/// <summary>Stop all producer work without requesting audible cuts.
	/// Existing voices and their independent release/fade tails remain
	/// owned by the renderer. No new invocation is started by this call.</summary>
	public void StopAllProducing()
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		_automaticTransition = null;
		_automaticTransitionReady = false;
		_completedAutomaticRoot = null;
		_automaticRun = null;
		_pause = null;
		_lastRecordingTermination = null;
		foreach (long id in _frames.Values.Where(f => f.ParentId is null)
			.Select(f => f.Id).ToArray())
			RemoveSubtree(id);
	}

	private void RemoveSubtree(long invocationId,
		ICollection<long>? canceledInvocations = null,
		bool cancelAudible = false,
		ICollection<long>? canceledPatternCursors = null)
	{
		Invocation frame = _frames[invocationId];
		foreach (long child in frame.Children.ToArray())
			RemoveSubtree(child, canceledInvocations, cancelAudible,
				canceledPatternCursors);
		canceledInvocations?.Add(invocationId);
		if (frame.PatternId is long pattern)
		{
			canceledPatternCursors?.Add(pattern);
			_timeline.Cancel(pattern);
			_patternOwners.Remove(pattern);
		}
		_frames.Remove(invocationId);
		bool sharesParentScope = frame.ParentId is long parentId
			&& _frames.TryGetValue(parentId, out Invocation? parent)
			&& ReferenceEquals(parent.Context, frame.Context);
		if (frame.ParentId is long actualParent && _frames.TryGetValue(
			actualParent, out Invocation? parentFrame))
			parentFrame.Children.Remove(invocationId);
		if (frame.Context.ScopeId != 0 && !sharesParentScope
			&& _root.ScopedMemory.ForgetScope(frame.Context.ScopeId))
		{
			_displacedSourceProducers.Remove(frame.Context.ScopeId);
			if (cancelAudible)
				ScopeCanceled?.Invoke(frame.Context.ScopeId);
			ScopeRetired?.Invoke(frame.Context.ScopeId);
		}
	}

	private long AddInvocation(SongObject source,
		SequencingContext context, long? parentId,
		int startOrder = 0, int? startRow = null,
		Func<SequenceOrderJumpEncounter, bool>? followJump = null,
		bool manualRoot = false, DataSequenceDefinition? manualSequence = null,
		ManualCatalog? revision = null, CyclePath? acquisitionParent = null)
	{
		// A flattened start passes the emitting row's exact revision.
		// Sequence order acquisition inherits the Sequence frame's pin.
		int physicalDepth = 0;
		if (parentId is long owner)
		{
			Invocation parentInvocation = _frames[owner];
			revision ??= parentInvocation.Revision;
			acquisitionParent ??= parentInvocation.CurrentCyclePath;
			physicalDepth = parentInvocation.Depth + 1;
		}
		int depth = 0;
		for (CyclePath? ancestor = acquisitionParent; ancestor is not null; ancestor = ancestor.CycleParent)
		{
			if (ancestor.CycleObjectId == source.Id
				|| (ancestor is Invocation { ManualSequence: not null, PatternId: long cursor }
					&& _timeline.GetManualOccurrence(cursor)?.PatternId == source.Id))
				throw new InvalidOperationException(
					$"Flattened sound source cycle includes object {source.Id.Value}.");
			depth++;
		}
		if (depth >= MaximumDepth)
			throw new InvalidOperationException(
				"Flattened invocation nesting exceeded the depth limit.");

		Invocation frame = new(_nextFrameId++, manualSequence?.Id ?? source.Id, context, parentId)
		{
			Depth = physicalDepth,
			AcquisitionParent = acquisitionParent,
			FollowJump = followJump,
			ManualSequence = manualSequence,
			Revision = manualRoot ? null : revision,
			RevisionAwareManual = manualRoot && revision is not null,
			IsManualRoot = manualRoot,
			IsDataPattern = source is DataPatternDefinition,
		};
		switch (source)
		{
			case DataPatternDefinition data when manualRoot:
				frame.PatternId = _timeline.AddManual(data, context);
				break;
			case DataPatternDefinition data when revision is not null:
				if (startOrder != 0)
					throw new ArgumentOutOfRangeException(nameof(startOrder));
				if (!revision.TryGet(data.Id, out DataPatternDefinition.FrozenContent? frozen))
					throw new InvalidOperationException("Data Pattern is missing from the pinned song revision.");
				frame.PatternId = _timeline.Add(
					frozen, frozen.RowCount, context, startRow ?? 0);
				break;
			case ScriptPatternDefinition script:
				if (startOrder != 0)
					throw new ArgumentOutOfRangeException(nameof(startOrder));
				frame.PatternId = _timeline.Add(
					RequireScriptCompiler().CompilePattern(script),
					script.RowCount, context, startRow ?? 0);
				break;
			case PatternDefinition pattern
				when pattern is IIncrementalRawPatternNoteGenerator raw:
				if (startOrder != 0)
					throw new ArgumentOutOfRangeException(nameof(startOrder));
				frame.PatternId = _timeline.Add(
					raw, pattern.RowCount, context, startRow ?? 0);
				break;
			case DataSequenceDefinition sequence:
				frame.EntrySource = sequence;
				frame.Order = startOrder;
				frame.StartRowOverride = startRow;
				frame.OrdersEnded = false;
				break;
			case ScriptSequenceDefinition script:
				frame.EntrySource = RequireScriptCompiler()
					.CompileSequence(script).Create(context);
				frame.Order = startOrder;
				frame.StartRowOverride = startRow;
				break;
			default:
				throw new NotSupportedException(
					$"Source {source.Id.Value} needs an incremental Pattern or Sequence.");
		}
		_frames.Add(frame.Id, frame);
		if (frame.PatternId is long patternId)
			_patternOwners.Add(patternId, frame.Id);
		if (parentId is long parent)
			_frames[parent].Children.Add(frame.Id);
		return frame.Id;
	}

	private IIncrementalScriptSourceCompiler RequireScriptCompiler()
		=> _scripts ?? throw new NotSupportedException(
			"Roslyn scripted sources require an explicitly configured incremental script compiler.");

	private long? EnterNextOrder(Invocation sequence)
	{
		if (sequence.EntrySource is null || sequence.OrdersEnded)
			return null;
		SequenceEntry? entry = sequence.EntrySource.GetSequenceEntry(
			checked(sequence.AbsoluteIndex++),
			sequence.Order, sequence.PreviousSequenceIndex);
		sequence.PreviousSequenceIndex = sequence.Order;
		if (entry is null)
		{
			sequence.OrdersEnded = true;
			if (_automaticRun is { } run && run.Root == sequence.Id)
				EndAutomaticRun(run, RecordingHeadEndReason.NaturalEnd, Elapsed,
					PatternFlowControl.None);
			return null;
		}
		sequence.ActiveEntry = entry;
		int startRow = sequence.StartRowOverride ?? entry.StartRow;
		sequence.StartRowOverride = null;
		if (!_resolver.TryResolve(entry.PatternId, out SongObject? source)
			|| source is null)
		{
			sequence.Order++;
			return null;
		}
		if (source is not PatternDefinition)
			throw new NotSupportedException(
				$"Sequence order {sequence.Order} requires an incremental Pattern.");
		if (_automaticRun is { } recording && recording.Root == sequence.Id)
		{
			long acquired = AddInvocation(source, sequence.Context, sequence.Id,
				startRow: startRow, revision: recording.CurrentRevision);
			ConfigureRecordingCursor(acquired, recording.CurrentRevision);
			return acquired;
		}
		return AddInvocation(source, sequence.Context, sequence.Id,
			startRow: startRow);
	}

	private void CompleteOrder(Invocation sequence)
	{
		PatternFlowControl flow = sequence.PendingFlow;
		sequence.PendingFlow = PatternFlowControl.None;
		SequenceEntry current = sequence.ActiveEntry
			?? throw new InvalidOperationException("Missing active Sequence entry.");
		if (_automaticRun is { } run && run.Root == sequence.Id
			&& run.Traversal == RecordingTraversal.PatternRepeat)
		{
			if (!flow.HasControl)
			{
				// Natural wrap acquires the normal entry StartRow, not
				// the selected or flow-overridden first visit row.
				sequence.StartRowOverride = null;
				return;
			}
			int targetOrder = flow.OrderJump ?? checked(sequence.Order + 1);
			if (targetOrder != sequence.Order)
			{
				sequence.OrdersEnded = true;
				EndAutomaticRun(run, RecordingHeadEndReason.ForeignFlow, Elapsed, flow,
					ResolveRecordingFlowDestination(sequence, targetOrder, flow, run));
				return;
			}
		}
		if (flow.OrderJump.HasValue && flow.SourceRow.HasValue
			&& sequence.FollowJump is not null
			&& !sequence.FollowJump(new SequenceOrderJumpEncounter(
				current.PatternId, flow.SourceRow.Value, flow.OrderJump.Value)))
		{
			sequence.OrdersEnded = true;
			return;
		}
		sequence.Order = flow.OrderJump ?? checked(sequence.Order + 1);
		sequence.StartRowOverride = flow.BreakRow;
		sequence.OrdersEnded = false;
	}

	private void PrepareSequences()
	{
		foreach (Invocation sequence in _frames.Values
			.Where(f => f.IsSequence && !f.OrdersEnded)
			.OrderBy(f => f.Depth).ThenBy(f => f.Id).ToArray())
		{
			Invocation? active = sequence.Children
				.Select(id => _frames[id])
				.FirstOrDefault(f => f.PatternId is long pid
					&& _timeline.HasUnfinishedRows(pid));
			if (active is not null)
				continue;

			if (sequence.OrderFrameId is long orderFrame
				&& sequence.Children.Contains(orderFrame))
			{
				CompleteOrder(sequence);
				sequence.OrderFrameId = null;
			}

			if (!sequence.OrdersEnded)
				sequence.OrderFrameId = EnterNextOrder(sequence);
		}
	}

	/// <summary>
	/// Returns the next shared-clock event or cooperative Advance/Flow.
	/// Nested flattened starts are consumed and replaced by live child
	/// invocations; any unrelated commands in the same event are retained.
	/// </summary>
	private void StopSourceProducer(long scopeId)
		=> StopFlattenedSourceProducer(scopeId);

	/// <summary>Stop only the producer belonging to this flattened logical
	/// note, without cutting audible descendants. Called when its Filter
	/// Envelope completes, possibly while an event has been prefetched.
	/// Collect cursor IDs so the PCM owner can discard that one event.
	/// A naturally retired source is already stopped, so this is idempotent.</summary>
	public void StopFlattenedSourceProducer(long scopeId,
		ICollection<long>? stoppedPatternCursors = null)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (scopeId <= 0)
			throw new ArgumentOutOfRangeException(nameof(scopeId));
		// Sequence order frames reuse this scope. Stop its highest owning
		// invocation rather than just the currently active order.
		Invocation? owner = _frames.Values
			.Where(f => f.Context.ScopeId == scopeId)
			.OrderBy(f => f.Depth).FirstOrDefault();
		if (owner is not null)
			RemoveSubtree(owner.Id,
				canceledPatternCursors: stoppedPatternCursors);
	}

	private void StopPastSourceProducers(long owner, int host)
	{
		if (_displacedSourceProducers.Count == 0)
			return;
		List<long>? matching = null;
		foreach (var pair in _displacedSourceProducers)
			if (pair.Value == (owner, host))
				(matching ??= []).Add(pair.Key);
		if (matching is null)
			return;
		foreach (long scope in matching)
			StopSourceProducer(scope);
	}

	/// <summary>Physical note events can redirect to scope-owned
	/// instigating-note lifecycle actions without changing host notes.</summary>
	private bool HasReadySequence()
	{
		foreach (Invocation sequence in _frames.Values)
		{
			if (!sequence.IsSequence || sequence.OrdersEnded)
				continue;
			bool active = false;
			foreach (long id in sequence.Children)
			{
				if (_frames[id].PatternId is long pattern
					&& _timeline.HasUnfinishedRows(pattern))
				{
					active = true;
					break;
				}
			}
			if (!active)
				return true;
		}
		return false;
	}

	/// <summary>Inspect only scheduling metadata. A ready sequence order
	/// requires work at the current time, not speculative enumeration.</summary>
	public TimeSpan? NextDeadline
	{
		get
		{
			if (_automaticTransitionReady || _automaticRun?.RepeatPending == true
				|| _automaticRun?.JumpReady == true || HasReadySequence())
				return Elapsed;
			TimeSpan? musical = _timeline.NextDeadline;
			return CatchUpDeadline is TimeSpan wake && (!musical.HasValue || wake < musical.Value)
				? wake : musical;
		}
	}

	/// <summary>Called once initial due operations have been drained
	/// at the PCM frontier, immediately before rendering the visit's
	/// first segment. Include tick-zero timing from already-started
	/// descendants; later tempo changes do not revise the reference.</summary>
	public void PublishRecordingInitialTiming()
	{
		if (_automaticRun is not { } run
			|| run.LastVisit is not { IsDataPattern: true } visit
			|| run.LastProjectedEnd.HasValue)
			return;
		TimeSpan? projected;
		if (visit.IsCatchUp && _pause is { } pause)
		{
			// The catch-up's real duration is fixed once the interrupted
			// row ends; before then reuse its original timing projection.
			TimeSpan? originalEnd = pause.EndTime ?? pause.OriginalRun.LastProjectedEnd;
			if (!originalEnd.HasValue)
			{
				originalEnd = _timeline.ProjectActiveRowEnd(
					pause.Original.PatternCursorId, pause.Original.Ordinal);
				pause.OriginalRun.LastProjectedEnd = originalEnd;
			}
			projected = originalEnd is TimeSpan end
				? visit.StartTime + (end - pause.Original.StartTime) : null;
		}
		else projected = _timeline.ProjectActiveRowEnd(visit.PatternCursorId, visit.Ordinal);
		if (projected is not TimeSpan reference || reference < visit.StartTime)
			return;
		run.LastProjectedEnd = reference;
		RecordingVisitTimingProjected?.Invoke(run.Generation, visit, reference);
	}

	public bool TryStep(out IncrementalPatternTimelineStep? result)
		=> TryStepCore(null, out result, advanceClockToDeadline: false);

	public bool TryStepThrough(TimeSpan deadline, out IncrementalPatternTimelineStep? result,
		bool advanceClockToDeadline = true)
	{
		if (deadline < Elapsed)
			throw new ArgumentOutOfRangeException(nameof(deadline));
		return TryStepCore(deadline, out result, advanceClockToDeadline);
	}

	/// <summary>Does the exact acquired visit still own scheduler work?
	/// Delayed wall emissions may outlive their original active root.</summary>
	public bool HasOutstandingRecordingVisit(RootRowVisit visit)
		=> _timeline.HasOutstandingVisit(visit.PatternCursorId, visit.Ordinal);

	/// <summary>Admit one performed start into the currently acquired root
	/// Data Pattern's actual context, at the PCM frontier. The revision is
	/// the latest compatible producer pin; this is not a score emission and
	/// must not consume its own reservation. The caller owns exact visit
	/// decisions independently of the context used to execute the sound.</summary>
	public IncrementalPatternTimelineStep.Emit? PrepareRecordingRootStart(
		long generation, int channel, StartNoteCommand start, TimeSpan time,
		bool selectSource)
		=> _automaticRun is { Recording: true } run && run.Generation == generation
			? PrepareAutomaticRootStart(run.HeadGeneration, channel, start, time, selectSource)
			: null;

	/// <summary>Validate the physical root channel of the actual acquired
	/// Data Pattern (not a flattened descendant nor an arbitrary authoring
	/// cursor). A compatible ordinary editor may inject a note without
	/// acquiring a new row or making a recording claim.</summary>
	public bool HasAutomaticDataRootChannel(long generation, int channel)
	{
		if (_automaticRun is not { } run || run.HeadGeneration != generation
			|| run.LastVisit is not { IsDataPattern: true } visit
			|| !_patternOwners.TryGetValue(visit.PatternCursorId, out long frameId)
			|| !_frames.TryGetValue(frameId, out Invocation? frame)
			|| frame.ActiveRootVisit is not { } active || active.Ordinal != visit.Ordinal)
			return false;
		int channels = run.CurrentRevision is { } revision
			&& revision.TryGet(visit.PatternId, out DataPatternDefinition.FrozenContent? frozen)
			? frozen.ChannelCount
			: _resolver.TryResolve(visit.PatternId, out SongObject? source)
				&& source is DataPatternDefinition data ? data.ChannelCount : 0;
		return (uint)channel < (uint)channels;
	}

	/// <summary>Actual current ordinary Data-root address and width.
	/// Do not infer this from a selected editor occurrence.</summary>
	public bool TryGetOrdinaryRootGeometry(long generation, out ObjectId pattern,
		out ObjectId? sequence, out int channels)
	{
		pattern = ObjectId.None;
		sequence = null;
		channels = 0;
		if (_automaticRun is not { Recording: false } run
			|| run.LastVisit is not { } visit || !HasAutomaticDataRootChannel(generation, 0)
			|| run.CurrentRevision is not { } revision || !revision.TryGet(visit.PatternId, out var shape))
			return false;
		pattern = visit.PatternId;
		sequence = visit.SequenceId;
		channels = shape.ChannelCount;
		return true;
	}

	public ObjectId ReadOrdinaryRootSource(long generation, int channel)
	{
		if (_automaticRun is not { Recording: false } run
			|| run.LastVisit is not { } visit || !HasAutomaticDataRootChannel(generation, channel)
			|| !_patternOwners.TryGetValue(visit.PatternCursorId, out long owner)
			|| !_frames.TryGetValue(owner, out var frame))
			return ObjectId.None;
		return frame.Context.GetPhysicalChannelState(channel).CurrentSourceId;
	}

	public IncrementalPatternTimelineStep.Emit? PrepareAutomaticRootStart(
		long generation, int channel, StartNoteCommand start, TimeSpan time,
		bool selectSource)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (_automaticRun is not { } run || run.HeadGeneration != generation
			|| run.LastVisit is not { IsDataPattern: true } visit
			|| !_patternOwners.TryGetValue(visit.PatternCursorId, out long frameId)
			|| !_frames.TryGetValue(frameId, out Invocation? frame)
			|| channel < 0 || time < Elapsed || start.SourceId.IsNone)
			return null;
		// M5b catch-up can legitimately be associated with the retained
		// original visit after the original cursor is parked. Ordinary
		// playback must instead work on a genuinely acquired live row.
		if (!run.Recording && !HasAutomaticDataRootChannel(generation, channel))
			return null;
		if (selectSource)
			frame.Context.GetPhysicalChannelState(channel).CurrentSourceId = start.SourceId;
		NoteEvent raw = new(new Heresy.Core.Timing.MusicalTime(time, 0),
			ChannelTarget.Physical(frame.Context.MapPhysicalChannel(channel)), [start with { IsPerformed = true }]);
		return PrepareEmission(frame, new IncrementalPatternTimelineStep.Emit(raw, 0, time)
		{
			InvocationId = visit.PatternCursorId,
			Revision = run.CurrentRevision ?? frame.Revision,
		}, null);
	}

	/// <summary>Clear only the exact current logical instigator after
	/// a targeted Cut; an already displaced scope cannot clear the newer
	/// source memory. Off leaves the release addressable for escalation.</summary>
	public void ForgetCutRecordingRootScope(int channel, long scopeId)
	{
		SequencingChannelState state = _root.GetPhysicalChannelState(channel);
		if (state.ActiveFlattenedSourceScopeId != scopeId)
			return;
		state.ActiveFlattenedSourceScopeId = 0;
		state.FlattenedSourceDisplacementAction = null;
	}

	private IncrementalPatternTimelineStep.Emit? PrepareEmission(
		Invocation frame, IncrementalPatternTimelineStep.Emit emit, RootRowEmission? rootEmission)
	{
		ManualCatalog? eventRevision = emit.Revision ?? frame.Revision;
		List<NoteCommand> retained = [];
		foreach (NoteCommand authored in emit.Note.Commands)
		{
			// A performed note or lifecycle action owns only the
			// Note-column operation of its authored visit. A stale
			// revision might contain a different kind of operation.
			if (authored is StartNoteCommand or NoteOffCommand or NoteCutCommand
				&& !emit.IsRepeatedOnset && !emit.IsEffectGeneratedCut
				&& rootEmission is RootRowEmission origin
				&& frame.IsDataPattern
				&& emit.Note.Target.Kind == ChannelTargetKind.Physical
				&& ClaimRecordingRootNote?.Invoke(origin, emit.Note.Target, authored) == true)
				continue;
			NoteCommand command = authored;
			SequencingChannelState? logical = emit.Note.Target.Kind
				== ChannelTargetKind.Physical
					? frame.Context.GetPhysicalChannelState(
						emit.Note.Target.PhysicalChannel -
						frame.Context.PhysicalChannelBase)
					: null;
			if (logical is not null && command is
				SetCurrentVoiceDisplacementActionCommand overrideAction
				&& logical.ActiveFlattenedSourceScopeId > 0)
				logical.FlattenedSourceDisplacementAction =
					overrideAction.Action;
	
			// Past is resolved at this event's deadline, after all
			// earlier replacements. Stop only former logical
			// sources of this channel; retain the Past command
			// for ordinary displaced voices and retired audio tails.
			if (logical is not null && command is ApplyPastNoteActionCommand)
				StopPastSourceProducers(frame.Context.PhysicalPlaybackOwner,
					emit.Note.Target.PhysicalChannel);
	
			// Note Off releases all voices in this logical source.
			// Cut immediately stops them. Both end its future
			// note production, but neither touches host siblings.
			if (logical is not null
				&& logical.ActiveFlattenedSourceScopeId is > 0
				&& command is NoteOffCommand or NoteCutCommand)
			{
				long scopeId = logical.ActiveFlattenedSourceScopeId;
				NoteDisplacementAction action = command is NoteCutCommand
					? NoteDisplacementAction.Cut : NoteDisplacementAction.Off;
				retained.Add(new ControlFlattenedSourceCommand(
					scopeId, action));
				StopSourceProducer(scopeId);
				if (action == NoteDisplacementAction.Cut)
				{
					logical.ActiveFlattenedSourceScopeId = 0;
					logical.FlattenedSourceDisplacementAction = null;
				}
				continue;
			}
	
			// An instigating source is one logical note for NNA
			// displacement. Continue leaves its producer running;
			// Cut/Off/Fade end its future note emission.
			if (logical is not null
				&& logical.ActiveFlattenedSourceScopeId is > 0
				&& command is StartNoteCommand)
			{
				long oldScope = logical.ActiveFlattenedSourceScopeId;
				NoteDisplacementAction action =
					logical.FlattenedSourceDisplacementAction
					?? NoteDisplacementAction.Cut;
				retained.Add(new ControlFlattenedSourceCommand(
					oldScope, action));
				if (action != NoteDisplacementAction.Continue)
					StopSourceProducer(oldScope);
				else if (_frames.Values.Any(f => f.Context.ScopeId == oldScope))
					_displacedSourceProducers[oldScope] =
						(frame.Context.PhysicalPlaybackOwner, emit.Note.Target.PhysicalChannel);
				logical.ActiveFlattenedSourceScopeId = 0;
				logical.FlattenedSourceDisplacementAction = null;
			}
			if (command is SetNoteVolumeCommand noteVolume
				&& emit.Note.Target.Kind == ChannelTargetKind.Physical)
				frame.Context.GetPhysicalChannelState(
					emit.Note.Target.PhysicalChannel -
					frame.Context.PhysicalChannelBase).NoteVolume = noteVolume.Volume;
			// A generated virtual identity is an owned logical
			// channel, never a flattened subtree. Infer private
			// recursion from the frozen source catalog here, at
			// resolution, not by setting Mixdown on direct sounds.
			// Generation zero retains legacy explicit semantics.
			if (command is StartNoteCommand candidate
				&& !candidate.Mixdown
				&& emit.Note.Target.Kind == ChannelTargetKind.Virtual
				&& emit.Note.Target.VirtualIdentity.Generation != 0
				&& _root.IsFlattenedSource!(candidate.SourceId))
				command = candidate with { Mixdown = true };
			if (command is not StartNoteCommand start || start.Mixdown
				|| !_resolver.TryResolve(start.SourceId, out SongObject? source)
				|| source is not (PatternDefinition or SequenceDefinition))
			{
				if (command is StartNoteCommand regularStart)
				{
					// An invocation's initial pitch transposes the
					// actual child notes, not their musical deadlines.
					// Flattened starts below pass the *local* factor
					// into the new child context exactly once.
					double composedPitch = regularStart.PitchMultiplier
						* frame.Context.PitchMultiplier;
					double composedGain = regularStart.GainMultiplier
						* frame.Context.GainMultiplier;
					if (composedGain < 0.0 || !double.IsFinite(composedGain))
						throw new InvalidOperationException(
							"Recursive gain multiplier is negative or non-finite.");
					if (!(composedPitch > 0.0)
						|| !double.IsFinite(composedPitch))
						throw new InvalidOperationException(
							"Recursive pitch multiplier is not positive and finite.");
					if (emit.Note.Target.Kind == ChannelTargetKind.Physical)
					{
						SequencingChannelState state =
							frame.Context.GetPhysicalChannelState(
								emit.Note.Target.PhysicalChannel -
								frame.Context.PhysicalChannelBase);
						state.ActiveFlattenedSourceScopeId = 0;
						state.FlattenedSourceDisplacementAction = null;
						if (regularStart.Volume.HasValue)
							state.NoteVolume = regularStart.Volume.Value;
					}
					retained.Add(regularStart with
					{
						PitchMultiplier = composedPitch,
						GainMultiplier = composedGain,
						IsPerformed = regularStart.IsPerformed || frame.Context.IsPerformedSource,
						ParentOverallChannels =
							frame.Context.ParentOverallChannels.Count == 0
								? null
								: frame.Context.ParentOverallChannels,
						ParentSourceScopes =
							frame.Context.ParentSourceScopes.Count == 0
								? null
								: frame.Context.ParentSourceScopes,
					});
				}
				else
					retained.Add(command is SetPlaybackFrequencyCommand frequency
						? frequency with
						{
							LocalPitchContextMultiplier = frame.Context.PitchMultiplier,
						}
						: command);
				continue;
			}
			if (emit.Note.Target.Kind != ChannelTargetKind.Physical)
				throw new NotSupportedException(
					"Flattened Pattern/Sequence sources require a physical parent channel. Legacy numeric virtual targets must use explicit mixdown.");
			// Starting a flattened source is a *real start*
			// for the caller's remembered volume, but does not
			// create or control one individual playback voice.
			// The child's logical channel memory is fresh and
			// never absorbs the caller's host memory.
			int localChannel = emit.Note.Target.PhysicalChannel -
				frame.Context.PhysicalChannelBase;
			double startingSourceVolume = start.Volume
				?? ReadRememberedNoteVolume?.Invoke(
					frame.Context.PhysicalPlaybackOwner,
					emit.Note.Target.PhysicalChannel, emit.Time)
				?? frame.Context.GetPhysicalChannelState(
					localChannel).NoteVolume;
			if (startingSourceVolume < 0 || !double.IsFinite(startingSourceVolume))
				throw new InvalidOperationException(
					"Recalled flattened source volume is invalid.");
			if (start.Volume.HasValue)
			{
				frame.Context.GetPhysicalChannelState(localChannel)
					.NoteVolume = start.Volume.Value;
				// The begin command below captures this volume
				// without changing an older physical voice.
			}
			// A live source controller owns note volume; only
			// the independent constant gain stays captured.
			double localGain = start.GainMultiplier;
			if (localGain < 0.0 || !double.IsFinite(localGain))
				throw new InvalidOperationException(
					"Flattened source gain is negative or non-finite.");
	
			int physicalOffset = emit.Note.Target.PhysicalChannel
				- frame.Context.PhysicalChannelBase;
			if (physicalOffset < 0)
				throw new InvalidOperationException(
					"Child channels cannot precede parent channel space.");
			SequencingContext child = frame.Context.FlattenedChild(
				pitchMultiplier: start.PitchMultiplier,
				playbackSpeedMultiplier: start.PlaybackSpeedMultiplier,
				physicalChannelOffset: physicalOffset,
				gainMultiplier: localGain);
			child.TimelineOrigin = emit.Time;
			child.IsPerformedSource = start.IsPerformed || frame.Context.IsPerformedSource;
			frame.Context.GetPhysicalChannelState(localChannel)
				.ActiveFlattenedSourceScopeId = child.ScopeId;
			frame.Context.GetPhysicalChannelState(localChannel)
				.FlattenedSourceDisplacementAction = null;
			retained.Add(new BeginFlattenedSourceVolumeCommand(
				child.ScopeId, startingSourceVolume,
				start.EventFilterDefinitionId)
			{
				EventFilterConfiguration =
					start.EventFilterConfiguration?.Clone(),
				InitialPitchMultiplier = start.PitchMultiplier,
				ManualAuthorship = start.ManualAuthorship,
				EditorOriginCallsite = start.EditorOriginCallsite,
			});
			try
			{
				AddInvocation(source, child, frame.Id, revision: eventRevision,
					acquisitionParent: emit.RootCyclePath as CyclePath);
			}
			catch
			{
				_root.ScopedMemory.ForgetScope(child.ScopeId);
				throw;
			}
		}
		if (retained.Count == 0)
			return null;
		CyclePath arrangementPath = emit.RootCyclePath as CyclePath ?? frame.CurrentCyclePath;
		while (arrangementPath.CycleParent is { } parentPath)
			arrangementPath = parentPath;
		return emit with
		{
			ArrangementRootSource = arrangementPath.CycleObjectId,
			Revision = eventRevision,
			RootEmission = rootEmission,
			Note = emit.Note with
			{
				Commands = retained.ToArray(),
				PhysicalPlaybackOwner = frame.Context.PhysicalPlaybackOwner,
			},
		};
	}

	private bool TryStepCore(TimeSpan? limit, out IncrementalPatternTimelineStep? result,
		bool advanceClockToDeadline)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		result = null;
		for (int budget = 0; budget < MaximumCooperationPerStep; budget++)
		{
			ActivateAutomaticTransition();
			ActivateRecordingJump();
			ActivateRecordingRepeat();
			PrepareSequences();
			PruneCompleted();
			// A missing/skipped order must not cause bounded stepping to
			// advance the clock before the next valid order is acquired.
			if (limit.HasValue && HasReadySequence())
				continue;
			IncrementalPatternTimelineStep? step;
			// Catch-up is a deadline on the same shared musical clock.
			// No second scheduler predicts a wall time, and ordinary
			// descendant/voice events continue throughout the interval.
			TimeSpan? wake = CatchUpDeadline;
			bool waking = wake.HasValue && (!limit.HasValue || wake.Value <= limit.Value);
			TimeSpan? effectiveLimit = waking ? wake : limit;
			if (effectiveLimit is TimeSpan deadline
				? _timeline.TryStepThrough(deadline, out step, waking || advanceClockToDeadline)
				: _timeline.TryStep(out step))
			{
				switch (step)
				{
					case IncrementalPatternTimelineStep.Flow flow:
						if (_patternOwners.TryGetValue(flow.InvocationId, out long owner)
							&& _frames[owner].ParentId is long parent
							&& _frames.TryGetValue(parent, out Invocation? sequence)
							&& sequence.IsSequence)
							sequence.PendingFlow = flow.Control;
						result = flow;
						return true;
					case IncrementalPatternTimelineStep.Emit emit:
						if (!_patternOwners.TryGetValue(emit.InvocationId, out long frameId)
							|| !_frames.TryGetValue(frameId, out Invocation? frame))
							throw new InvalidOperationException(
								"Incremental emitted event has no owning invocation.");
						// Only direct root Pattern audition reports authored actions.
						if (frame.ParentId is null
							&& emit.Note.EditorCallsite is SequenceCallsite callsite
							&& emit.Note.EditorPatternRow is int authoredRow)
							EditorPatternActionBegan?.Invoke(frame.SourceId,
								authoredRow,
								emit.Time, callsite);
						RootRowEmission? rootEmission = null;
						if (emit.RowVisitOrdinal is long ordinal && emit.RootOriginId is long rootId)
						{
							rootEmission = new(rootId, emit.InvocationId, ordinal, emit.Note.EmissionOrder);
							RootRowEventEmitting?.Invoke(rootEmission.Value, emit.Note);
						}
						result = PrepareEmission(frame, emit, rootEmission);
						if (result is null)
							continue;
						return true;
					default:
						result = step;
						return true;
				}
			}
			if (waking && wake == Elapsed)
			{
				CompleteCatchUp();
				continue;
			}
			PrepareSequences();
			PruneCompleted();
			if (limit.HasValue || IsComplete)
				return false;
		}
		throw new InvalidOperationException(
			"Recursive timeline exceeded its same-step cooperation budget.");
	}

	private void PruneCompleted()
	{
		bool removed;
		do
		{
			removed = false;
			foreach (Invocation frame in _frames.Values
				.OrderByDescending(f => f.Depth).ThenByDescending(f => f.Id).ToArray())
			{
				if (frame.Children.Count != 0
					|| frame.IsSequence && !frame.OrdersEnded
					|| frame.PatternId is long pattern
						&& _timeline.HasOutstandingWork(pattern)
					|| frame.ParentId is long parent
						&& _frames.TryGetValue(parent, out Invocation? seq)
						&& seq.OrderFrameId == frame.Id)
					continue;
				RemoveSubtree(frame.Id);
				removed = true;
			}
		} while (removed);
	}

	public void Dispose()
	{
		if (_disposed)
			return;
		_disposed = true;
		_timeline.Dispose();
		foreach (long scope in _frames.Values.Select(f => f.Context.ScopeId)
			.Where(id => id != 0).Distinct().ToArray())
			if (_root.ScopedMemory.ForgetScope(scope))
				ScopeRetired?.Invoke(scope);
		_frames.Clear();
		_patternOwners.Clear();
		_displacedSourceProducers.Clear();
	}
}

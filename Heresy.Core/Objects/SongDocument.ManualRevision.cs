using System;
using System.Collections.Generic;

using Heresy.Core.Patterns;
using Heresy.Core.Sequences;

using ManualCatalog = Heresy.Core.Objects.SongRevision<
	Heresy.Core.Patterns.DataPatternDefinition.FrozenContent,
	Heresy.Core.Objects.ManualSongRevisionBase>;

namespace Heresy.Core.Objects;

/// <summary>
/// Shared cold-preparation base for one compatible manual audition epoch.
/// Every Data Pattern lookup uses the enclosing revision catalog; other
/// definitions, membership and audio metadata use this private detached
/// base. No mutable SongObject escapes it. This is a migration bridge.
/// </summary>
public sealed class ManualSongRevisionBase
{
	private readonly SongDocumentSnapshot _snapshot;

	internal ManualSongRevisionBase(SongDocument document)
		=> _snapshot = SongDocumentSnapshot.Create(document);

	public uint ManualPreparationRevision => _snapshot.ManualPreparationRevision;
	public ObjectId RootSequenceId => _snapshot.Document.RootSequenceId;

	public bool TryGetObjectKind(ObjectId id, out SongObjectKind kind)
	{
		if (_snapshot.Document.TryGet(id, out SongObject? value) && value is not null)
		{
			kind = value.Kind;
			return true;
		}
		kind = SongObjectKind.Unknown;
		return false;
	}

	/// <summary>Cold preparation only. Returns a separate mutable copy of
	/// the BASE, not later Data Pattern content. Resolve Data Patterns
	/// through the exact revision, not this legacy copy.</summary>
	public SongDocumentSnapshot CreateDetachedBaseSnapshot()
		=> _snapshot.CreateDetachedCopy();

	internal void ValidateOccurrence(ObjectId patternId, int row,
		ObjectId? sequenceId, int? sequenceEntryIndex, bool allowBeforeStartRow = false)
	{
		if (sequenceId.HasValue != sequenceEntryIndex.HasValue)
			throw new ArgumentException("Supply both Sequence and occurrence identity, or neither.");
		if (sequenceId is not ObjectId id)
			return;
		if (!_snapshot.Document.TryGet(id, out SongObject? source)
			|| source is not DataSequenceDefinition sequence)
			throw new ArgumentException("Manual Sequence playback requires a Data Sequence.", nameof(sequenceId));
		int order = sequenceEntryIndex!.Value;
		if ((uint)order >= (uint)sequence.Entries.Count)
			throw new ArgumentOutOfRangeException(nameof(sequenceEntryIndex));
		SequenceEntry entry = sequence.Entries[order];
		if (entry.PatternId != patternId || (!allowBeforeStartRow && row < entry.StartRow))
			throw new ArgumentException("Row does not match the pinned Sequence occurrence.");
	}
}

/// <summary>One gesture's row and exact complete logical playback view.</summary>
public sealed class ManualPatternRowCapture
{
	internal ManualPatternRowCapture(ManualCatalog revision,
		DataPatternDefinition.CapturedRow row, ObjectId? sequenceId, int? sequenceEntryIndex)
	{
		Revision = revision;
		Row = row;
		SequenceId = sequenceId;
		SequenceEntryIndex = sequenceEntryIndex;
	}

	public ManualCatalog Revision { get; }
	public DataPatternDefinition.CapturedRow Row { get; }
	public ObjectId? SequenceId { get; }
	public int? SequenceEntryIndex { get; }
}

public sealed partial class SongDocument
{
	// Authoring-only membership identity map. No live SongObject or
	// authoring document reference travels into the playback revision.
	private ManualCatalog? _manualRevisionHead;
	private Dictionary<ObjectId, SongObject>? _manualRevisionMembers;

	internal ManualCatalog? ManualRevisionHeadForTesting => _manualRevisionHead;
	internal bool HasManualRevisionMembersForTesting => _manualRevisionMembers is not null;

	/// <summary>
	/// Authoring thread, between completed transactions. Advance all Data
	/// Pattern object HEADs, then the song HEAD. Unchanged compatible
	/// capture scans object references without allocating; compatible
	/// changes do not serialize the song.
	/// </summary>
	public ManualCatalog CaptureManualSongRevision()
	{
		if (_manualRevisionHead is not { } head || !HasCompatibleManualBase(head))
		{
			ManualSongRevisionBase metadata = new(this);
			Dictionary<ObjectId, ObjectRevision<DataPatternDefinition.FrozenContent>> patterns = [];
			foreach ((ObjectId id, SongObject obj) in _objects)
				if (obj is DataPatternDefinition pattern)
					patterns.Add(id, CaptureDataPatternRevision(pattern));
			ManualCatalog next = new(metadata, patterns);
			_manualRevisionMembers = new(_objects);
			_manualRevisionHead = next;
			return next;
		}

		foreach (SongObject obj in _objects.Values)
			if (obj is DataPatternDefinition pattern)
				_ = CaptureDataPatternRevision(pattern);
		_manualRevisionHead = head.AdvanceToHead();
		return _manualRevisionHead;
	}

	// Called at the completed change-notification boundary. Existing
	// playback pins stay valid; only the authoring cache is withdrawn.
	private void ReleaseIncompatibleManualBase()
	{
		if (_manualRevisionHead is { } head && !HasCompatibleManualBase(head))
		{
			_manualRevisionHead = null;
			_manualRevisionMembers = null;
		}
	}

	private bool HasCompatibleManualBase(ManualCatalog head)
	{
		if (head.Metadata.ManualPreparationRevision != ManualPreparationRevision
			|| head.Metadata.RootSequenceId != RootSequenceId
			|| _manualRevisionMembers is not { } members
			|| members.Count != _objects.Count)
			return false;
		foreach ((ObjectId id, SongObject obj) in _objects)
			if (!members.TryGetValue(id, out SongObject? previous) || !ReferenceEquals(previous, obj))
				return false;
		return true;
	}

	/// <summary>Capture row and revision synchronously before any async
	/// gate. Supplied chord captures preserve their mask; reject stale
	/// included cells or dimensions rather than mixing revisions.</summary>
	public ManualPatternRowCapture CaptureManualPatternRow(ObjectId patternId, int row,
		int? selectedChannel = null, ObjectId? sequenceId = null, int? sequenceEntryIndex = null,
		DataPatternDefinition.CapturedRow? capture = null, bool allowBeforeStartRow = false)
	{
		ManualCatalog revision = CaptureManualSongRevision();
		if (!revision.TryGet(patternId, out DataPatternDefinition.FrozenContent? pattern))
			throw new ArgumentException("Manual playback requires a Data Pattern.", nameof(patternId));
		revision.Metadata.ValidateOccurrence(patternId, row, sequenceId, sequenceEntryIndex, allowBeforeStartRow);
		if (capture is null)
			capture = pattern.CaptureRow(row, selectedChannel);
		else
			pattern.ValidateCapture(capture, row, selectedChannel);
		return new(revision, capture, sequenceId, sequenceEntryIndex);
	}
}

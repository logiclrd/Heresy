using System;
using System.Collections.Generic;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Playback;
using Heresy.UserInterface.Documents;

namespace Heresy.UserInterface.PatternEditing;

/// <summary>One transient moving recording session's score ownership.
/// Planning is authoring-thread-only, against exact producer visits. A plan
/// never edits a cell until every affected channel and dependency is known.</summary>
internal sealed class RecordingCorrectionSession
{
	internal readonly record struct Address(ObjectId PatternId, int Row, int Channel);
	internal readonly record struct Fields(PatternNoteEntry? Note, ObjectId Source, double? Volume)
	{
		internal Fields With(PatternEditMask mask, Fields values) => new(
			(mask & PatternEditMask.Note) != 0 ? values.Note : Note,
			(mask & PatternEditMask.Source) != 0 ? values.Source : Source,
			(mask & PatternEditMask.Volume) != 0 ? values.Volume : Volume);
		internal bool Matches(PatternEditMask mask, Fields values) => With(mask, values) == this;
	}
	internal readonly record struct Entry(int Channel, PatternEditMask Mask,
		Fields Values, RecordingPerformedNote? Performed = null);
	internal sealed record Owner(RootRowVisit Visit, PatternEditMask Mask,
		Fields Before, Fields After, bool Forward, RecordingPerformedNote? Performed);
	internal sealed record Change(Address Cell, Fields Before, Fields After,
		PatternEditMask Mask, Owner? NewOwner);
	internal sealed record Move(RecordingPerformedNote? Performed, RootRowVisit From,
		RootRowVisit To, int Channel);
	internal sealed record Plan(long Version, IReadOnlyList<Change> Changes,
		IReadOnlyList<Move> Moves, IReadOnlyList<RecordingPerformedNote> Supplanted);

	// Ownership only aids a bounded backwards search. Losing old eligibility
	// is conservative; it never permits crossing a barrier or replaying audio.
	private const int MaximumOwners = 8192, MaximumChain = 1024;
	private readonly Dictionary<Address, Owner> _owners = [];
	private long _version;
	private readonly SongDocument _document;

	internal RecordingCorrectionSession(SongDocument document) => _document = document;

	internal void Invalidate()
	{
		_owners.Clear();
		_version++;
	}

	private static Address At(RootRowVisit visit, int channel)
		=> new(visit.PatternId, visit.Row, channel);

	private bool TryRead(Address address, out DataPatternDefinition pattern, out Fields fields)
	{
		fields = default;
		pattern = null!;
		if (!_document.TryGet(address.PatternId, out var obj) || obj is not DataPatternDefinition data
			|| (uint)address.Row >= (uint)data.RowCount || (uint)address.Channel >= (uint)data.ChannelCount)
			return false;
		var cell = data.Grid[address.Row, address.Channel];
		if (cell?.IsSharedByGridPositions == true)
			return false;
		pattern = data;
		fields = new(cell?.Note, cell?.SourceId ?? ObjectId.None, cell?.Volume);
		return true;
	}

	private static bool SameVisit(RootRowVisit a, RootRowVisit b)
		=> a.RootInvocationId == b.RootInvocationId && a.PatternCursorId == b.PatternCursorId
			&& a.Ordinal == b.Ordinal;

	private Owner? Eligible(Address key, RootRowVisit visit, Fields current)
		=> _owners.TryGetValue(key, out var owner) && owner.Forward
			&& SameVisit(owner.Visit, visit)
			&& current.Note is StartPatternNote
			&& current.Matches(owner.Mask, owner.After) ? owner : null;

	internal Plan? Prepare(RecordingTarget target, IReadOnlyList<Entry> entries,
		Func<RootRowVisit, RootRowVisit?> predecessor)
	{
		if (target.Availability != RecordingTargetAvailability.Editable || target.Visit is not { } visit
			|| !visit.IsDataPattern)
			return null;
		List<Change> changes = [];
		List<Move> moves = [];
		List<RecordingPerformedNote> supplanted = [];
		HashSet<int> channels = [];
		foreach (var entry in entries)
		{
			if (!channels.Add(entry.Channel)) return null;
			var key = At(visit, entry.Channel);
			if (!TryRead(key, out _, out var current)) return null;
			bool writesNote = (entry.Mask & PatternEditMask.Note) != 0;
			if (entry.Mask == PatternEditMask.None) continue;
			var owner = writesNote && entry.Values.Note is StartPatternNote ? Eligible(key, visit, current) : null;
			if (owner is not null && TryPlanChain(visit, entry, owner, current,
				target.Forward && !target.TerminalFallback, predecessor, changes, moves))
				continue;

			// No completely valid route to an unused Note slot: nothing
			// moves, including when this same authored row was previously
			// visited under a different occurrence or loop iteration.
			// Only an incoming pitched replacement supplants an exact
			// prior articulation by Cut. Explicit lifecycle entry must
			// retain Off semantics and act on the current channel once.
			if (writesNote && entry.Values.Note is StartPatternNote
				&& _owners.TryGetValue(key, out var replaced)
				&& SameVisit(replaced.Visit, visit) && Equals(current.Note, replaced.After.Note)
				&& replaced.Performed is { } performed)
				supplanted.Add(performed);
			var after = current.With(entry.Mask, entry.Values);
			Owner? next = writesNote && after.Note is StartPatternNote
				? new(visit, entry.Mask, current, after, target.Forward && !target.TerminalFallback,
					entry.Performed)
				: null;
			changes.Add(new(key, current, after, entry.Mask, next));
		}
		return new(_version, changes, moves, supplanted);
	}

	private bool TryPlanChain(RootRowVisit destination, Entry incoming, Owner first,
		Fields targetFields, bool incomingForward, Func<RootRowVisit, RootRowVisit?> predecessor,
		List<Change> changes, List<Move> moves)
	{
		// Order is new target, then successively earlier visits. Restore
		// each vacated mask before placing its successor's owned fields.
		List<(RootRowVisit Visit, Fields Current, Owner? Owner)> chain =
			[(destination, targetFields, first)];
		HashSet<Address> seen = [At(destination, incoming.Channel)];
		while (chain.Count < MaximumChain)
		{
			var prior = predecessor(chain[^1].Visit);
			if (prior is not { IsDataPattern: true } visit) return false;
			var key = At(visit, incoming.Channel);
			if (!seen.Add(key) || !TryRead(key, out _, out var fields)) return false;
			var owner = Eligible(key, visit, fields);
			if (fields.Note is null)
			{
				chain.Add((visit, fields, null));
				for (int i = 0; i < chain.Count; i++)
				{
					var slot = chain[i];
					Owner? departing = slot.Owner;
					var restored = departing is null ? slot.Current
						: slot.Current.With(departing.Mask, departing.Before);
					Owner? moved = i == 0 ? null : chain[i - 1].Owner;
					var mask = moved?.Mask ?? incoming.Mask;
					var offered = moved?.After ?? incoming.Values;
					var after = restored.With(mask, offered);
					Owner next = new(slot.Visit, mask, restored, after,
						i == 0 && incomingForward, i == 0 ? incoming.Performed : moved!.Performed);
					changes.Add(new(At(slot.Visit, incoming.Channel), slot.Current,
						after, (departing?.Mask ?? PatternEditMask.None) | mask, next));
					if (moved is not null)
						moves.Add(new(moved.Performed, moved.Visit, slot.Visit, incoming.Channel));
				}
				return true;
			}
			if (owner is null) return false;
			chain.Add((visit, fields, owner));
		}
		return false;
	}

	/// <summary>The conclusive editor path commits the score before
	/// enqueuing a new articulation (so exact superseded notes are cut
	/// first). Bind its newly issued token without recalculating the plan.</summary>
	internal void BindPerformed(RootRowVisit visit, int channel, RecordingPerformedNote performed)
	{
		var address = At(visit, channel);
		if (_owners.TryGetValue(address, out var owner) && SameVisit(owner.Visit, visit))
			_owners[address] = owner with { Performed = performed };
	}

	/// <summary>Call within the editor's single gesture history transaction.
	/// Validate all dependencies before the first legitimate document write;
	/// the caller may publish one coherent revision after this returns.</summary>
	internal bool TryApply(DocumentWorkspace workspace, Plan plan, out bool changed)
	{
		changed = false;
		if (!ReferenceEquals(workspace.Document, _document) || plan.Version != _version)
			return false;
		foreach (var edit in plan.Changes)
		{
			if (!TryRead(edit.Cell, out _, out var actual) || actual != edit.Before)
				return false;
			if ((edit.Mask & PatternEditMask.Source) != 0 && !edit.After.Source.IsNone
				&& (!_document.TryGet(edit.After.Source, out var source) || source is null
					|| !PatternSourceCatalog.IsSoundSource(source.Kind)))
				return false;
		}
		foreach (var edit in plan.Changes)
		{
			TryRead(edit.Cell, out var pattern, out _);
			changed |= PatternDocumentEditor.SetMaskedEntry(workspace, pattern,
				edit.Cell.Row, edit.Cell.Channel, edit.Mask, edit.After.Note,
				edit.After.Source, edit.After.Volume);
			if (edit.NewOwner is { } next)
				_owners[edit.Cell] = next;
			else
				_owners.Remove(edit.Cell);
		}
		if (_owners.Count > MaximumOwners) _owners.Clear();
		_version++;
		return true;
	}
}

using System;
using System.Threading;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.Core.Sequences;
using Heresy.Core.Sequencing;

using ManualCatalog = Heresy.Core.Objects.SongRevision<
	Heresy.Core.Patterns.DataPatternDefinition.FrozenContent,
	Heresy.Core.Objects.ManualSongRevisionBase>;

namespace Heresy.Render.Realtime;

public readonly record struct SequencePlaybackPosition
{
	public SequencePlaybackPosition(
		int order,
		int row)
	{
		if (order < 0)
			throw new ArgumentOutOfRangeException(nameof(order));
		if (row < 0)
			throw new ArgumentOutOfRangeException(nameof(row));

		Order = order;
		Row = row;
	}

	public int Order { get; }
	public int Row { get; }
}

public abstract record PlaybackRequest(
	SongDocumentSnapshot Snapshot)
{
	/// <summary>Exact authoring catalog for a realtime automatic root. Frozen
	/// reference requests and ad-hoc previews do not opt in.</summary>
	public ManualCatalog? AutomaticRevision { get; init; }
}

/// <summary>One process-wide, positive identifier per editor-F6 playback.
/// No ID survives application restart or is stored in a song. Atomically
/// allocate across editors and potential concurrent callers.</summary>
public static class EditorCallsiteSessionIds
{
	private static long _next;

	public static long Next()
	{
		long id = Interlocked.Increment(ref _next);
		if (id <= 0)
			throw new InvalidOperationException(
				"Editor playback session identifiers are exhausted.");
		return id;
	}
}

public sealed record SequencePlaybackRequest(
	SongDocumentSnapshot Snapshot,
	ObjectId SequenceId,
	SequencePlaybackPosition? StartPosition)
	: PlaybackRequest(Snapshot)
{
	/// <summary>Present only for a Script Sequence launched by F6 in its
	/// source editor. Ordinary playback requests never set this property.</summary>
	public long? EditorCallsiteSession { get; init; }

	public static SequencePlaybackRequest Create(
		SongDocument document,
		ObjectId sequenceId,
		SequencePlaybackPosition? startPosition = null)
	{
		ArgumentNullException.ThrowIfNull(document);
		if (sequenceId.IsNone)
			throw new ArgumentException(
				"A playback sequence ID may not be zero.",
				nameof(sequenceId));

		return new SequencePlaybackRequest(
			SongDocumentSnapshot.Create(document),
			sequenceId,
			startPosition);
	}
}

public sealed record PatternPlaybackRequest(
	SongDocumentSnapshot Snapshot,
	ObjectId PatternId,
	int StartRow,
	bool Repeat)
	: PlaybackRequest(Snapshot)
{
	/// <summary>Only a Script Pattern's F6 audition opts into authored
	/// action provenance.</summary>
	public long? EditorCallsiteSession { get; init; }

	public static PatternPlaybackRequest Create(
		SongDocument document,
		ObjectId patternId,
		int startRow = 0,
		bool repeat = false)
	{
		ArgumentNullException.ThrowIfNull(document);
		if (patternId.IsNone)
			throw new ArgumentException(
				"A playback pattern ID may not be zero.",
				nameof(patternId));
		if (startRow < 0)
			throw new ArgumentOutOfRangeException(nameof(startRow));

		return new PatternPlaybackRequest(
			SongDocumentSnapshot.Create(document),
			patternId,
			startRow,
			repeat);
	}
}

/// <summary>One snapshot-isolated, open-ended manual Pattern or Data Sequence session.
	/// The first row is queued before device attachment; later deliveries
	/// target this exact request instance, not merely its Pattern ID.</summary>
public sealed record ManualPatternPlaybackRequest(
	SongDocumentSnapshot Snapshot,
	ObjectId PatternId,
	int InitialRow,
	LiveEventTiming? InitialTiming = null,
	int? InitialSelectedChannel = null,
	ObjectId? SequenceId = null, int? InitialSequenceEntryIndex = null,
	DataPatternDefinition.CapturedRow? InitialCapture = null,
	ManualPatternRowCapture? InitialGesture = null)
	: PlaybackRequest(Snapshot)
{
	/// <summary>Pattern Editor Hold shares the output device but has its
	/// own independent recursive renderer, channel memory and virtual pool.</summary>
	public bool IndependentHold { get; init; }

	/// <summary>A Hold may establish the compatible parked manual root
	/// without delivering (or sounding) its captured row.</summary>
	public bool DeliverInitialRow { get; init; } = true;

	/// <summary>Construct the cold request from a gesture already captured
	/// on the authoring thread. Never re-read the live document after a gate.</summary>
	public static ManualPatternPlaybackRequest CreateRevisionAware(ManualPatternRowCapture gesture,
		LiveEventTiming? initialTiming = null)
	{
		ArgumentNullException.ThrowIfNull(gesture);
		var row = gesture.Row;
		return new(gesture.Revision.Metadata.CreateDetachedBaseSnapshot(), row.PatternId,
			row.Row, initialTiming, row.SelectedChannel, gesture.SequenceId,
			gesture.SequenceEntryIndex, row, gesture);
	}

	public static ManualPatternPlaybackRequest Create(SongDocument document,
		ObjectId patternId, int initialRow, LiveEventTiming? initialTiming = null,
		int? selectedChannel = null, ObjectId? sequenceId = null, int? sequenceEntryIndex = null,
		DataPatternDefinition.CapturedRow? capture = null)
	{
		ValidateDelivery(document, patternId, initialRow, selectedChannel, sequenceId, sequenceEntryIndex, capture);
		return new(SongDocumentSnapshot.Create(document), patternId, initialRow, initialTiming,
			selectedChannel, sequenceId, sequenceEntryIndex, capture);
	}

	/// <summary>Validate a delivered row against its actual authored occurrence.
	/// May be called against authoring state before accepting input or against
	/// a detached frozen catalog before enqueueing. Does not advance playback.</summary>
	public static void ValidateDelivery(SongDocument document, ObjectId patternId, int row,
		int? selectedChannel, ObjectId? sequenceId, int? sequenceEntryIndex,
		DataPatternDefinition.CapturedRow? capture = null)
	{
		ArgumentNullException.ThrowIfNull(document);
		if (!document.Objects.TryGetValue(patternId, out var source)
			|| source is not DataPatternDefinition pattern)
			throw new ArgumentException("Manual playback requires a Data Pattern.", nameof(patternId));
		if (capture is not null)
			capture.ValidateIdentity(patternId, row, selectedChannel);
		else
		{
			if ((uint)row >= (uint)pattern.RowCount)
				throw new ArgumentOutOfRangeException(nameof(row));
			if (selectedChannel is int channel && (uint)channel >= (uint)pattern.ChannelCount)
				throw new ArgumentOutOfRangeException(nameof(selectedChannel));
		}
		if (sequenceId.HasValue != sequenceEntryIndex.HasValue)
			throw new ArgumentException("Supply both Sequence and occurrence identity, or neither.");
		if (sequenceId is ObjectId id)
		{
			if (!document.Objects.TryGetValue(id, out var sequenceSource)
				|| sequenceSource is not DataSequenceDefinition sequence)
				throw new ArgumentException("Manual Sequence playback requires a Data Sequence.", nameof(sequenceId));
			int order = sequenceEntryIndex!.Value;
			if ((uint)order >= (uint)sequence.Entries.Count)
				throw new ArgumentOutOfRangeException(nameof(sequenceEntryIndex));
			SequenceEntry entry = sequence.Entries[order];
			if (entry.PatternId != patternId)
				throw new ArgumentException("Pattern does not match the Sequence occurrence.", nameof(patternId));
			// Explicit manual delivery can select any authored row of this occurrence.
		}
	}
}

public sealed record AdHocPlaybackRequest(
	SongDocumentSnapshot Snapshot,
	NoteSchedule Schedule,
	bool ReserveSynthMultiHeadroom = false)
	: PlaybackRequest(Snapshot)
{
	/// <summary>Only live Synth audition opts into dormant constituent
	/// capacity. Ordinary ad-hoc playback keeps this disabled.</summary>
	public static AdHocPlaybackRequest Create(
		SongDocument document,
		NoteSchedule schedule,
		bool reserveSynthMultiHeadroom = false)
	{
		ArgumentNullException.ThrowIfNull(document);
		ArgumentNullException.ThrowIfNull(schedule);

		return new AdHocPlaybackRequest(
			SongDocumentSnapshot.Create(document),
			schedule,
			reserveSynthMultiHeadroom);
	}
}

public interface IBackgroundPlaybackSourceFactory
{
	IAudioOutputSource Create(
		PlaybackRequest request);
}

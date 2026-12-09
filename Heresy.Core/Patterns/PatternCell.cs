using System;
using System.Collections.Generic;

using Heresy.Core.Objects;

namespace Heresy.Core.Patterns;

/// <summary>
/// One row/channel intersection in a data-driven pattern.
/// </summary>
public sealed class PatternCell
{
	private double? _volume;
	private PatternNoteEntry? _note;

	internal int GridAttachmentCount { get; set; }

	/// <summary>True when editing this mutable cell can change more than one
	/// grid position (possibly in different Patterns). Such an edit requires
	/// a conservative document-wide revision invalidation.</summary>
	public bool IsSharedByGridPositions => GridAttachmentCount > 1;

	/// <summary>Fires whenever the actual Note event changes, so a containing
	/// PatternGrid can invalidate its derived note-event bounds.</summary>
	internal event Action? NoteChanged;

	public PatternNoteEntry? Note
	{
		get => _note;
		set
		{
			if (ReferenceEquals(_note, value))
				return;
			_note = value;
			NoteChanged?.Invoke();
		}
	}

	/// <summary>
	/// Optional explicit sound source in the tracker Source column. ObjectId.None
	/// means omitted; note starts then use the channel's remembered source.
	/// The authored value is retained even when CUT/OFF makes it inactive.
	/// </summary>
	public ObjectId SourceId { get; set; } = ObjectId.None;

	/// <summary>The visible and musically active Source-column value.
	/// Lifecycle events never select a source, even if one is stored.</summary>
	public ObjectId EffectiveSourceColumnId
		=> Note is PatternNoteCut or PatternNoteOff ? ObjectId.None : SourceId;

	/// <summary>Explicit selection before applying channel Source memory.
	/// The Source column takes precedence over a legacy inline start-note ID.</summary>
	public ObjectId EffectiveSourceSelectionId
		=> !EffectiveSourceColumnId.IsNone ? EffectiveSourceColumnId
			: Note is StartPatternNote start ? start.SourceId : ObjectId.None;

	/// <summary>
	/// Optional normalized note volume stored directly in the tracker volume
	/// column. When a row starts a note this is folded into StartNoteCommand;
	/// otherwise the pattern processor emits SetNoteVolumeCommand.
	/// </summary>
	public double? Volume
	{
		get => _volume;
		set
		{
			if (value.HasValue
				&& (double.IsNaN(value.Value)
					|| double.IsInfinity(value.Value)
					|| value.Value < 0.0
					|| value.Value > 1.0))
			{
				throw new ArgumentOutOfRangeException(nameof(value));
			}

			_volume = value;
		}
	}

	/// <summary>
	/// Semantic effects attached to this cell, in application order.
	/// </summary>
	public List<PatternEffect> Effects { get; } = [];

	public bool IsEmpty =>
		Note is null
		&& SourceId.IsNone
		&& Volume is null
		&& Effects.Count == 0;
}

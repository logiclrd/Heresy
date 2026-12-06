using Heresy.Core.Objects;

namespace Heresy.Core.Patterns;

public sealed partial class DataPatternDefinition
{
	// Authoring-only cache. Neither a frozen value nor its revision refers
	// back to this mutable definition. No capture work until first use.
	private ObjectRevision<FrozenContent>? _authoringRevision;
	private bool _authoringRevisionNeedsFullCapture;
	private (int Row, int Channel)? _authoringRevisionChangedCell;

	internal void InvalidateAuthoringRevision((int Row, int Channel)? cell = null)
	{
		if (_authoringRevision is null || _authoringRevisionNeedsFullCapture)
			return;
		// Coalesce repeated edits to one cell without copying the row array
		// on every intermediate edit. Multiple distinct addresses and broad
		// transactions use the existing sharing comparison once at capture.
		if (!cell.HasValue || (_authoringRevisionChangedCell.HasValue
			&& _authoringRevisionChangedCell != cell))
		{
			_authoringRevisionNeedsFullCapture = true;
			_authoringRevisionChangedCell = null;
		}
		else
			_authoringRevisionChangedCell = cell;
	}

	internal ObjectRevision<FrozenContent> CaptureAuthoringRevision()
	{
		if (_authoringRevision is not { } previous)
		{
			_authoringRevision = new(CaptureFrozenContent());
			return _authoringRevision;
		}

		FrozenContent value = previous.Value;
		FrozenContent next;
		if (_authoringRevisionNeedsFullCapture)
			next = CaptureFrozenContent(value);
		else if (_authoringRevisionChangedCell is { } cell)
		{
			// Precise edit notification is only valid for this exact cell;
			// guard against structural/metadata changes before indexing.
			next = value.RowCount == RowCount && value.ChannelCount == ChannelCount
				&& value.Name == Name && value.SourceColourArgb == SourceColourArgb
				&& value.MinorHighlightRows == MinorHighlightRows
				&& value.MajorHighlightRows == MajorHighlightRows
				? value.WithCell(cell.Row, cell.Channel, Grid[cell.Row, cell.Channel])
				: CaptureFrozenContent(value);
		}
		else
			return previous;

		if (!ReferenceEquals(value, next))
			_authoringRevision = previous.Supersede(next);
		_authoringRevisionChangedCell = null;
		_authoringRevisionNeedsFullCapture = false;
		return _authoringRevision;
	}
}

using System;
using System.Linq;

using Heresy.Core.Objects;
using Heresy.Core.Patterns;
using Heresy.UserInterface.PatternEditing;

namespace Heresy.UserInterface.Documents;

/// <summary>
/// Framework-independent pattern authoring operations used by the Avalonia UI.
/// </summary>
public static class PatternDocumentEditor
{
	public static DataPatternDefinition CreateDataPattern(
		DocumentWorkspace workspace,
		string name,
		int rowCount = 64,
		int channelCount = 8,
		SongTreeFolder? destinationFolder = null)
	{
		ArgumentNullException.ThrowIfNull(workspace);
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		ValidateLayout(rowCount, channelCount, 4, 16);

		workspace.Document.ResolveObjectDestination(
			SongTreeSection.Patterns, destinationFolder);
		ObjectId id = workspace.Document.AllocateObjectId();
		DataPatternDefinition pattern =
			new(id, name.Trim())
			{
				RowCount = rowCount,
				ChannelCount = channelCount,
			};
		workspace.Document.Add(pattern, affectsAudio: true,
			destinationFolder: destinationFolder);
		return pattern;
	}

	public static void SetNote(
		DocumentWorkspace workspace,
		DataPatternDefinition pattern,
		int row,
		int channel,
		PatternNoteEntry? note)
	{
		ValidatePattern(workspace, pattern);
		PatternCell? cell = pattern.Grid[row, channel];
		bool sharedCell = cell?.IsSharedByGridPositions == true;

		if (Equals(cell?.Note, note))
			return;

		if (note is null)
		{
			if (cell is null)
				return;

			cell.Note = null;
			if (cell.IsEmpty)
				pattern.Grid.ClearCell(row, channel);
		}
		else
		{
			pattern.Grid.GetOrCreateCell(row, channel).Note = note;
		}

		if (sharedCell)
			workspace.Document.MarkPatternNoteFieldsChanged();
		else
			workspace.Document.MarkPatternNoteFieldsChanged(pattern, row, channel);
	}

	public static void SetSource(
		DocumentWorkspace workspace,
		DataPatternDefinition pattern,
		int row,
		int channel,
		ObjectId sourceId)
	{
		ValidatePattern(workspace, pattern);

		if (!sourceId.IsNone
			&& (!workspace.Document.TryGet(sourceId, out SongObject? source)
				|| source is null
				|| !PatternSourceCatalog.IsSoundSource(source.Kind)))
		{
			throw new InvalidOperationException(
				$"Object {sourceId.Value} is not a live sound source in the active song.");
		}

		PatternCell? cell = pattern.Grid[row, channel];
		bool sharedCell = cell?.IsSharedByGridPositions == true;
		if ((cell?.SourceId ?? ObjectId.None) == sourceId)
			return;

		if (sourceId.IsNone)
		{
			if (cell is null)
				return;
			cell.SourceId = ObjectId.None;
			if (cell.IsEmpty)
				pattern.Grid.ClearCell(row, channel);
		}
		else
		{
			pattern.Grid.GetOrCreateCell(row, channel).SourceId = sourceId;
		}

		if (sharedCell)
			workspace.Document.MarkPatternNoteFieldsChanged();
		else
			workspace.Document.MarkPatternNoteFieldsChanged(pattern, row, channel);
	}

	public static void SetVolume(
		DocumentWorkspace workspace,
		DataPatternDefinition pattern,
		int row,
		int channel,
		double? volume)
	{
		ValidatePattern(workspace, pattern);

		PatternCell? cell = pattern.Grid[row, channel];
		bool sharedCell = cell?.IsSharedByGridPositions == true;
		if (cell?.Volume == volume
			|| (cell is null && volume is null))
		{
			return;
		}

		if (volume is null)
		{
			cell!.Volume = null;
			if (cell.IsEmpty)
				pattern.Grid.ClearCell(row, channel);
		}
		else
		{
			pattern.Grid.GetOrCreateCell(row, channel).Volume = volume;
		}

		if (sharedCell)
			workspace.Document.MarkPatternNoteFieldsChanged();
		else
			workspace.Document.MarkPatternNoteFieldsChanged(pattern, row, channel);
	}

	/// <summary>
	/// Physical QWERTY-period while focused on the Note-name subfield:
	/// always remove the Note and its entire ordered effect stack, but
	/// preserve Source/Volume when their edit-mask bits are disabled.
	/// The Note mask bit does not gate clearing a focused Note field.
	/// This is intentionally distinct from clearing a clipboard region.
	/// </summary>
	public static bool ClearNoteSubfield(
		DocumentWorkspace workspace,
		DataPatternDefinition pattern,
		int row,
		int channel,
		PatternEditMask editMask)
	{
		ValidatePattern(workspace, pattern);
		PatternCell? cell = pattern.Grid[row, channel];
		bool sharedCell = cell?.IsSharedByGridPositions == true;
		if (cell is null)
			return false;

		bool clearSource = (editMask & PatternEditMask.Source) != 0;
		bool clearVolume = (editMask & PatternEditMask.Volume) != 0;
		bool changed =
			cell.Note is not null
				|| cell.Effects.Count != 0
				|| (clearSource && !cell.SourceId.IsNone)
				|| (clearVolume && cell.Volume is not null);
		if (!changed)
			return false;

		cell.Note = null;
		cell.Effects.Clear();
		if (clearSource)
			cell.SourceId = ObjectId.None;
		if (clearVolume)
			cell.Volume = null;

		if (cell.IsEmpty)
			pattern.Grid.ClearCell(row, channel);

		if (sharedCell)
			workspace.Document.MarkDataPatternChanged(affectsAudio: true);
		else
			workspace.Document.MarkDataPatternChanged(pattern, row, channel, affectsAudio: true);
		return true;
	}

	public static bool SetMaskedEntry(
		DocumentWorkspace workspace,
		DataPatternDefinition pattern,
		int row,
		int channel,
		PatternEditMask mask,
		PatternNoteEntry? note,
		ObjectId sourceId,
		double? volume)
	{
		ValidatePattern(workspace, pattern);

		if ((mask & PatternEditMask.Source) != 0
			&& !sourceId.IsNone
			&& (!workspace.Document.TryGet(sourceId, out SongObject? source)
				|| source is null
				|| !PatternSourceCatalog.IsSoundSource(source.Kind)))
		{
			sourceId = ObjectId.None;
		}

		PatternCell? cell = pattern.Grid[row, channel];
		bool sharedCell = cell?.IsSharedByGridPositions == true;
		bool noteChanged =
			(mask & PatternEditMask.Note) != 0
				&& !Equals(cell?.Note, note);
		bool sourceChanged =
			(mask & PatternEditMask.Source) != 0
				&& (cell?.SourceId ?? ObjectId.None) != sourceId;
		bool volumeChanged =
			(mask & PatternEditMask.Volume) != 0
				&& cell?.Volume != volume
				&& !(cell is null && volume is null);

		if (!noteChanged && !sourceChanged && !volumeChanged)
			return false;

		cell ??= pattern.Grid.GetOrCreateCell(row, channel);
		if ((mask & PatternEditMask.Note) != 0)
			cell.Note = note;
		if ((mask & PatternEditMask.Source) != 0)
			cell.SourceId = sourceId;
		if ((mask & PatternEditMask.Volume) != 0)
			cell.Volume = volume;

		if (cell.IsEmpty)
			pattern.Grid.ClearCell(row, channel);

		if (sharedCell)
			workspace.Document.MarkPatternNoteFieldsChanged();
		else
			workspace.Document.MarkPatternNoteFieldsChanged(pattern, row, channel);
		return true;
	}

	public static bool InsertRow(
		DocumentWorkspace workspace,
		DataPatternDefinition pattern,
		int row,
		int? channel)
	{
		ValidatePattern(workspace, pattern);
		bool changed =
			pattern.Grid.InsertRow(
				row,
				channel);
		if (changed)
			workspace.Document.MarkDataPatternChanged(pattern, affectsAudio: true);
		return changed;
	}

	public static bool DeleteRow(
		DocumentWorkspace workspace,
		DataPatternDefinition pattern,
		int row,
		int? channel)
	{
		ValidatePattern(workspace, pattern);
		bool changed =
			pattern.Grid.DeleteRow(
				row,
				channel);
		if (changed)
			workspace.Document.MarkDataPatternChanged(pattern, affectsAudio: true);
		return changed;
	}

	public static void UpdateLayout(
		DocumentWorkspace workspace,
		DataPatternDefinition pattern,
		int rowCount,
		int channelCount,
		int minorHighlightRows,
		int majorHighlightRows)
	{
		ValidatePattern(workspace, pattern);
		ValidateLayout(
			rowCount,
			channelCount,
			minorHighlightRows,
			majorHighlightRows);

		if (pattern.RowCount == rowCount
			&& pattern.ChannelCount == channelCount
			&& pattern.MinorHighlightRows == minorHighlightRows
			&& pattern.MajorHighlightRows == majorHighlightRows)
		{
			return;
		}

		pattern.RowCount = rowCount;
		pattern.ChannelCount = channelCount;
		pattern.MinorHighlightRows = minorHighlightRows;
		pattern.MajorHighlightRows = majorHighlightRows;
		workspace.Document.MarkDataPatternChanged(pattern, affectsAudio: true);
	}

	public static bool WouldDiscardCells(
		DataPatternDefinition pattern,
		int rowCount,
		int channelCount)
	{
		ArgumentNullException.ThrowIfNull(pattern);
		if (rowCount < 0)
			throw new ArgumentOutOfRangeException(nameof(rowCount));
		if (channelCount <= 0)
			throw new ArgumentOutOfRangeException(nameof(channelCount));

		return pattern.Grid
			.EnumerateNonEmptyCells()
			.Any(cell =>
				cell.Row >= rowCount
					|| cell.Channel >= channelCount);
	}

	private static void ValidatePattern(
		DocumentWorkspace workspace,
		DataPatternDefinition pattern)
	{
		ArgumentNullException.ThrowIfNull(workspace);
		ArgumentNullException.ThrowIfNull(pattern);

		if (!workspace.Document.TryGet(pattern.Id, out SongObject? existing)
			|| !ReferenceEquals(existing, pattern))
		{
			throw new InvalidOperationException(
				"The pattern is not part of the active song document.");
		}
	}

	private static void ValidateLayout(
		int rowCount,
		int channelCount,
		int minorHighlightRows,
		int majorHighlightRows)
	{
		if (rowCount < 0)
			throw new ArgumentOutOfRangeException(nameof(rowCount));
		if (channelCount <= 0)
			throw new ArgumentOutOfRangeException(nameof(channelCount));
		if (minorHighlightRows < 0)
			throw new ArgumentOutOfRangeException(nameof(minorHighlightRows));
		if (majorHighlightRows < 0)
			throw new ArgumentOutOfRangeException(nameof(majorHighlightRows));
	}
}

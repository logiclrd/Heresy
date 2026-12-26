using System;
using System.Collections.Generic;

using Heresy.Core.Objects;
using Heresy.Core.Sequencing;

namespace Heresy.Core.Patterns;

public sealed partial class DataPatternDefinition
{
	/// <summary>
	/// Capture a detached, immutable authored value. During migration from
	/// the mutable editor this compares grid content with the prior value;
	/// unchanged rows and cells are shared. No producer reads the live grid.
	/// </summary>
	public FrozenContent CaptureFrozenContent(FrozenContent? previous = null)
		=> FrozenContent.Capture(this, previous);

	/// <summary>
	/// Versionable Data Pattern payload. Rows and copied cells are private,
	/// never exposed or mutated after construction. Built-in note/effect
	/// records are immutable authored values and are shared.
	/// </summary>
	public sealed class FrozenContent : IReplayableRawPatternNoteGenerator
	{
		private readonly PatternCell?[]?[] _rows;

		private FrozenContent(ObjectId id, string name, uint? sourceColourArgb,
			int channelCount, int minorHighlightRows, int majorHighlightRows,
			PatternCell?[]?[] rows)
		{
			Id = id;
			Name = name;
			SourceColourArgb = sourceColourArgb;
			ChannelCount = channelCount;
			MinorHighlightRows = minorHighlightRows;
			MajorHighlightRows = majorHighlightRows;
			_rows = rows;
		}

		public ObjectId Id { get; }
		public string Name { get; }
		public uint? SourceColourArgb { get; }
		public int RowCount => _rows.Length;
		public int ChannelCount { get; }
		public int MinorHighlightRows { get; }
		public int MajorHighlightRows { get; }

		internal static FrozenContent Capture(DataPatternDefinition pattern, FrozenContent? previous)
		{
			if (previous is not null && previous.Id != pattern.Id)
				throw new ArgumentException("Previous content belongs to another Pattern.", nameof(previous));

			bool sameWidth = previous is not null && previous.ChannelCount == pattern.ChannelCount;
			PatternCell?[]?[]? updated = sameWidth && previous!.RowCount == pattern.RowCount
				? null : new PatternCell?[pattern.RowCount][];
			if (updated is not null && sameWidth)
				Array.Copy(previous!._rows, updated, Math.Min(previous.RowCount, updated.Length));

			for (int row = 0; row < pattern.RowCount; row++)
			{
				PatternCell?[]? priorRow = sameWidth && row < previous!.RowCount
					? previous._rows[row] : null;
				PatternCell?[]? changedRow = null;
				bool anyContent = false;
				for (int channel = 0; channel < pattern.ChannelCount; channel++)
				{
					PatternCell? cell = NonEmpty(pattern.Grid[row, channel]);
					anyContent |= cell is not null;
					if (SameCell(priorRow?[channel], cell))
						continue;
					changedRow ??= priorRow is null ? new PatternCell?[pattern.ChannelCount]
						: (PatternCell?[])priorRow.Clone();
					changedRow[channel] = CopyCell(cell);
				}
				if (changedRow is not null)
				{
					updated ??= (PatternCell?[]?[])previous!._rows.Clone();
					updated[row] = anyContent ? changedRow : null;
				}
			}

			if (updated is null && previous is not null
				&& previous.Name == pattern.Name
				&& previous.SourceColourArgb == pattern.SourceColourArgb
				&& previous.MinorHighlightRows == pattern.MinorHighlightRows
				&& previous.MajorHighlightRows == pattern.MajorHighlightRows)
				return previous;

			return new(pattern.Id, pattern.Name, pattern.SourceColourArgb,
				pattern.ChannelCount, pattern.MinorHighlightRows, pattern.MajorHighlightRows,
				updated ?? previous!._rows);
		}

		/// <summary>
		/// Copy-on-edit for a single cell. Copies only the row-reference
		/// array, the changed row and the changed cell. The caller's mutable
		/// cell and effect list are not retained. An equal edit is a no-op.
		/// This does not advance any authoring superseder link by itself.
		/// </summary>
		public FrozenContent WithCell(int row, int channel, PatternCell? cell)
		{
			if ((uint)row >= (uint)RowCount)
				throw new ArgumentOutOfRangeException(nameof(row));
			if ((uint)channel >= (uint)ChannelCount)
				throw new ArgumentOutOfRangeException(nameof(channel));
			cell = NonEmpty(cell);
			PatternCell?[]? oldRow = _rows[row];
			if (SameCell(oldRow?[channel], cell))
				return this;

			PatternCell?[] newRow = oldRow is null ? new PatternCell?[ChannelCount]
				: (PatternCell?[])oldRow.Clone();
			newRow[channel] = CopyCell(cell);
			bool any = false;
			foreach (PatternCell? value in newRow)
				any |= value is not null;
			var rows = (PatternCell?[]?[])_rows.Clone();
			rows[row] = any ? newRow : null;
			return new(Id, Name, SourceColourArgb, ChannelCount,
				MinorHighlightRows, MajorHighlightRows, rows);
		}

		/// <summary>Enumerate with the existing raw translator. The supplied
		/// context, not the frozen payload, owns all sequencing state.</summary>
		public IEnumerable<RawPatternStep> EnumerateRawSteps(SequencingContext context)
			=> EnumerateRawRange(context, 0, RowCount, null, null, null,
				_rows, ChannelCount);

		// Revision replacement discards the previous raw lookahead.
		// Begin directly at the next actual row, not at row zero.
		internal IEnumerable<RawPatternStep> EnumerateRawFrom(SequencingContext context, int row)
			=> EnumerateRawRange(context, row, RowCount, null, null, null, _rows, ChannelCount);

		/// <summary>Capture a row of this exact revision. Share only
		/// privately owned frozen cells; never consult the live grid.</summary>
		public CapturedRow CaptureRow(int row, int? selectedChannel = null)
		{
			if ((uint)row >= (uint)RowCount)
				throw new ArgumentOutOfRangeException(nameof(row));
			if (selectedChannel is int channel && (uint)channel >= (uint)ChannelCount)
				throw new ArgumentOutOfRangeException(nameof(selectedChannel));
			return new CapturedRow(Id, row, RowCount, ChannelCount,
				selectedChannel, _rows[row]);
		}

		internal void ValidateCapture(CapturedRow capture, int row, int? selectedChannel)
		{
			capture.ValidateIdentity(Id, row, selectedChannel);
			if ((uint)row >= (uint)RowCount || capture.RowCount != RowCount
				|| capture.ChannelCount != ChannelCount
				|| !capture.MatchesFrozenRow(_rows[row]))
				throw new InvalidOperationException("Captured row does not match the pinned Pattern revision.");
		}

		/// <summary>All authored expressions, regardless of reachability.</summary>
		public IEnumerable<string> EnumerateParametricExpressions()
		{
			foreach (PatternCell?[]? row in _rows)
				if (row is not null)
					foreach (PatternCell? cell in row)
						if (cell is not null)
							foreach (PatternEffect effect in cell.Effects)
								if (effect is ParametricPatternEffect parametric)
									yield return parametric.Expression;
		}

		private static PatternCell? NonEmpty(PatternCell? cell)
			=> cell is { IsEmpty: false } ? cell : null;

		internal static bool SameCell(PatternCell? left, PatternCell? right)
		{
			if (left is null || right is null)
				return ReferenceEquals(left, right);
			if (!Equals(left.Note, right.Note) || left.SourceId != right.SourceId
				|| left.Volume != right.Volume || left.Effects.Count != right.Effects.Count)
				return false;
			for (int i = 0; i < left.Effects.Count; i++)
				if (!Equals(left.Effects[i], right.Effects[i]))
					return false;
			return true;
		}

		private static PatternCell? CopyCell(PatternCell? cell)
		{
			if (cell is null)
				return null;
			PatternCell result = new()
			{
				Note = cell.Note,
				SourceId = cell.SourceId,
				Volume = cell.Volume,
			};
			result.Effects.AddRange(cell.Effects);
			return result;
		}
	}
}

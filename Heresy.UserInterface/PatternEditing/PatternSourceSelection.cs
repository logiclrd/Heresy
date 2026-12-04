using System;
using System.Collections.Generic;

using Heresy.Core.Patterns;
using Heresy.Core.Objects;

namespace Heresy.UserInterface.PatternEditing;

/// <summary>
/// Resolves explicit tracker Source-column values for editor UI selection.
/// Deliberately does not apply sequencing source memory: an omitted Source cell
/// has nothing to select in the toolbar.
/// </summary>
public static class PatternSourceSelection
{
	/// <summary>One canonical per-cell Source selection shared with the
	/// flattened-source analysis. Source-column selection takes precedence
	/// over a StartNote inline ID; omission means keep channel memory.</summary>
	public static ObjectId ResolveSourceSelection(PatternCell? cell)
		=> cell?.EffectiveSourceSelectionId ?? ObjectId.None;

	/// <summary>Initial selection from the first Start note with a resolvable
	/// explicit Source, in row-major order. Omitted or missing Sources do
	/// not prevent later notes from supplying the initial selection.</summary>
	public static PatternSourceOption? FindInitialSource(
		DataPatternDefinition pattern,
		IReadOnlyList<PatternSourceOption> sources)
	{
		foreach (var (_, _, cell) in pattern.Grid.EnumerateNonEmptyCells())
		{
			if (cell.Note is not StartPatternNote) continue;
			ObjectId id = ResolveSourceSelection(cell);
			if (id.IsNone) continue;
			foreach (PatternSourceOption source in sources)
				if (source.Id == id) return source;
		}
		return null;
	}

	public static PatternSourceOption? FindExplicitSource(
		PatternCell? cell,
		IReadOnlyList<PatternSourceOption> sources)
	{
		ArgumentNullException.ThrowIfNull(sources);

		ObjectId id = cell?.EffectiveSourceColumnId ?? ObjectId.None;
		if (id.IsNone)
			return null;

		for (int i = 0; i < sources.Count; i++)
		{
			if (sources[i].Id == id)
				return sources[i];
		}

		return null;
	}
}

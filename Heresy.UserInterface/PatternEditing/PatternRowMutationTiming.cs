using System;

namespace Heresy.UserInterface.PatternEditing;

/// <summary>
/// Instrumentation for an Insert/Delete from the native Pattern grid.
/// Times include live UI work, not only the underlying sparse data shift.
/// LogicalCellsInvalidated describes the edited occurrence suffixes, not draw
/// submissions. RetainedCellDescriptors is the actual post-invalidation
/// presentation inventory; the same drawing surface remains installed.
/// This transient diagnostic record is never part of song persistence.
/// </summary>
public sealed record PatternRowMutationTiming(
	TimeSpan DocumentMutation,
	TimeSpan CellRefresh,
	TimeSpan Decorations,
	TimeSpan CursorAndFocus,
	TimeSpan Total,
	long LogicalCellsInvalidated,
	int RetainedCellDescriptors);

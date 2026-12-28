using System;
using System.Collections.Generic;

namespace Heresy.UserInterface.PatternEditing;

/// <summary>
/// Moves the current pattern-editor Source selection through the same ordered
/// catalog presented by the toolbar.
/// </summary>
public static class PatternSourceNavigation
{
	// Program Change is an absolute ordinal, never a relative Move.
	internal static int? ProgramIndex(int sourceCount, int program)
		=> sourceCount > 0 && (uint)program <= 127 ? Math.Min(program, sourceCount - 1) : null;

	public static PatternSourceOption? Move(
		IReadOnlyList<PatternSourceOption> sources,
		PatternSourceOption? current,
		int delta)
	{
		ArgumentNullException.ThrowIfNull(sources);
		if (delta == 0)
			return current;

		if (sources.Count == 0)
			return null;

		if (current is null)
			return delta > 0 ? sources[0] : sources[^1];

		int currentIndex = -1;
		for (int i = 0; i < sources.Count; i++)
		{
			if (sources[i].Id == current.Id)
			{
				currentIndex = i;
				break;
			}
		}

		if (currentIndex < 0)
			return delta > 0 ? sources[0] : sources[^1];

		int nextIndex =
			(int)Math.Clamp(
				(long)currentIndex + delta,
				0,
				sources.Count - 1);
		return sources[nextIndex];
	}
}

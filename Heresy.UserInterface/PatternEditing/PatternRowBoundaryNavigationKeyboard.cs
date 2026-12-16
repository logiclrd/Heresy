using System;

using Avalonia.Input;

using Heresy.UserInterface.Keyboard;

namespace Heresy.UserInterface.PatternEditing;

/// <summary>
/// Recognizes the tracker shortcuts that jump to the first or last editable row
/// while preserving the current channel and field.
/// </summary>
public static class PatternRowBoundaryNavigationKeyboard
{
	public static bool TryGetFirst(
		Key key,
		KeyModifiers modifiers,
		out bool first)
		=> TryGetFirst(key, modifiers, OperatingSystem.IsMacOS(), out first);

	internal static bool TryGetFirst(Key key, KeyModifiers modifiers, bool isMacOS,
		out bool first)
	{
		first = false;

		if (modifiers != ApplicationShortcutKeys.PrimaryModifierForPlatform(isMacOS))
		{
			return false;
		}

		switch (key)
		{
			case Key.PageUp:
				first = true;
				return true;

			case Key.PageDown:
				first = false;
				return true;

			default:
				return false;
		}
	}
}

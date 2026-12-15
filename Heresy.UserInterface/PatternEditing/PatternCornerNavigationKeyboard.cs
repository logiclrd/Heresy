using System;

using Avalonia.Input;

using Heresy.UserInterface.Keyboard;

namespace Heresy.UserInterface.PatternEditing;

/// <summary>
/// Recognizes the whole-tracker corner navigation shortcuts.
/// </summary>
public static class PatternCornerNavigationKeyboard
{
	public static bool TryGetTopLeft(
		Key key,
		KeyModifiers modifiers,
		out bool topLeft)
		=> TryGetTopLeft(key, modifiers, OperatingSystem.IsMacOS(), out topLeft);

	internal static bool TryGetTopLeft(Key key, KeyModifiers modifiers, bool isMacOS,
		out bool topLeft)
	{
		topLeft = false;

		if (modifiers != ApplicationShortcutKeys.PrimaryModifierForPlatform(isMacOS))
		{
			return false;
		}

		switch (key)
		{
			case Key.Home:
				topLeft = true;
				return true;

			case Key.End:
				topLeft = false;
				return true;

			default:
				return false;
		}
	}
}

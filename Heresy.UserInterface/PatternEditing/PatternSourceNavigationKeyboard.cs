using System;

using Avalonia.Input;

using Heresy.UserInterface.Keyboard;

namespace Heresy.UserInterface.PatternEditing;

/// <summary>
/// Recognizes tracker shortcuts that move the current Source selection without
/// modifying pattern data.
/// </summary>
public static class PatternSourceNavigationKeyboard
{
	public static bool TryGetDelta(
		char value,
		out int delta)
	{
		delta = value switch
		{
			'<' => -1,
			'>' => 1,
			_ => 0,
		};
		return delta != 0;
	}

	public static bool TryGetDelta(
		Key key,
		KeyModifiers modifiers,
		out int delta)
		=> TryGetDelta(key, modifiers, OperatingSystem.IsMacOS(), out delta);

	internal static bool TryGetDelta(Key key, KeyModifiers modifiers, bool isMacOS,
		out int delta)
	{
		delta = 0;

		if (modifiers != ApplicationShortcutKeys.PrimaryModifierForPlatform(isMacOS))
		{
			return false;
		}

		delta = key switch
		{
			Key.Up => -1,
			Key.Down => 1,
			_ => 0,
		};
		return delta != 0;
	}
}

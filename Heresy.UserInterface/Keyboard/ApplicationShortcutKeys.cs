using System;

using Avalonia.Input;

namespace Heresy.UserInterface.Keyboard;

/// <summary>Conventional application shortcuts use Command on macOS
/// and Control elsewhere. Physical/tracker gestures are separate and
/// must not be globally translated through this policy.</summary>
public static class ApplicationShortcutKeys
{
	public static KeyModifiers PrimaryModifier => PrimaryModifierForPlatform(OperatingSystem.IsMacOS());

	internal static KeyModifiers PrimaryModifierForPlatform(bool isMacOS)
		=> isMacOS ? KeyModifiers.Meta : KeyModifiers.Control;

	public static bool Matches(KeyEventArgs e, Key key)
		=> e.Key == key && e.KeyModifiers == PrimaryModifier;

	public static KeyGesture Gesture(Key key) => new(key, PrimaryModifier);
}

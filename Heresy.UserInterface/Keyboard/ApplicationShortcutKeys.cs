using System;

using Avalonia.Input;

namespace Heresy.UserInterface.Keyboard;

/// <summary>Heresy's Control-letter shortcuts use Command on macOS and
/// Control elsewhere. Non-letter gestures retain literal modifiers.
/// This policy defines shortcuts; it never rewrites incoming events.</summary>
public static class ApplicationShortcutKeys
{
	public static KeyModifiers PrimaryModifier => PrimaryModifierForPlatform(OperatingSystem.IsMacOS());

	internal static KeyModifiers PrimaryModifierForPlatform(bool isMacOS)
		=> isMacOS ? KeyModifiers.Meta : KeyModifiers.Control;

	public static string PrimaryLabel => OperatingSystem.IsMacOS() ? "⌘" : "Ctrl";
	public static string UndoHint => $"{PrimaryLabel}+Z";
	public static string RedoHint => $"{PrimaryLabel}+Y or {PrimaryLabel}+Shift+Z";

	public static bool Matches(KeyEventArgs e, Key key, KeyModifiers additional = KeyModifiers.None)
		=> Matches(e, key, additional, OperatingSystem.IsMacOS());

	internal static bool Matches(KeyEventArgs e, Key key, KeyModifiers additional, bool isMacOS)
		=> e.Key == key && e.KeyModifiers == (PrimaryModifierForPlatform(isMacOS) | additional);

	public static bool IsUndo(KeyEventArgs e) => Matches(e, Key.Z);

	public static bool IsRedo(KeyEventArgs e)
		=> Matches(e, Key.Y) || Matches(e, Key.Z, KeyModifiers.Shift);

	public static KeyGesture Gesture(Key key) => new(key, PrimaryModifier);
}
